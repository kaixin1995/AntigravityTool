using System.Net;
using System.Text;
using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Xunit;

namespace Core.Accounts.Tests;

public class PerformanceOptimizationTests
{
    [Fact]
    public void AccountStore_WriteThroughCache_AvoidsRedundantDiskReadsAndIsolatesMutations()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "agm-store-cache-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var store = new AccountStore(tmp);
            var a1 = store.Upsert("u1@gmail.com", "User One", new TokenData { RefreshToken = "1//rt1", Email = "u1@gmail.com" });
            var a2 = store.Upsert("u2@gmail.com", "User Two", new TokenData { RefreshToken = "1//rt2", Email = "u2@gmail.com" });

            int readsAfterUpsert = store.DiskReadCount;

            // 连续 ListAll 与 GetById 全部命中写穿缓存，零新增磁盘读取
            var list1 = store.ListAll();
            var list2 = store.ListAll();
            var fetched = store.GetById(a1.Id);
            Assert.Equal(2, list1.Count);
            Assert.Equal(2, list2.Count);
            Assert.NotNull(fetched);
            Assert.Equal(readsAfterUpsert, store.DiskReadCount);

            // 调用方在内存中脏改返回对象但不 Save，绝不能污染缓存
            fetched!.Name = "DIRTY_UNSAVED_NAME";
            fetched.QuotaGroups.Add(new QuotaGroup { DisplayName = "Fake" });
            var fresh = store.GetById(a1.Id)!;
            Assert.Equal("User One", fresh.Name);
            Assert.Empty(fresh.QuotaGroups);
            Assert.Equal(readsAfterUpsert, store.DiskReadCount);

            // 外部直接改写磁盘文件（尺寸与时间戳变化）→ 自动检测失效并从磁盘重载
            var path = Path.Combine(tmp, "accounts", $"{a2.Id}.json");
            var raw = File.ReadAllText(path).Replace("User Two", "External Edited Name");
            File.WriteAllText(path, raw);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));

            var reloaded = store.GetById(a2.Id)!;
            Assert.Equal("External Edited Name", reloaded.Name);
            Assert.True(store.DiskReadCount > readsAfterUpsert);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public async Task QuotaRefresher_ParallelizesModelsAndSummary_AndCachesSummary403WithoutHittingSandbox()
    {
        QuotaRefresher.ClearSummary403Cache();

        var handler = new ParallelQuotaStubHandler();
        using var http = new HttpClient(handler);
        var refresher = new QuotaRefresher(OutboundProxyOptions.DirectOnly, http);

        var acc = new Account
        {
            Id = "acc-perf-" + Guid.NewGuid().ToString("N")[..8],
            Email = "free.user@gmail.com",
            Token = new TokenData
            {
                AccessToken = "ya29.fake",
                RefreshToken = "1//fake",
                ExpiryTimestamp = Account.NowSec() + 3600,
                ProjectId = "proj-1",
            },
        };

        // 第 1 次刷新：fetchAvailableModels 与 retrieveUserQuotaSummary 应并发执行，且 summary 返回 403 后不再打 sandbox
        var outcome1 = await refresher.RefreshAsync(acc);
        Assert.Null(outcome1.Error);
        Assert.Equal("FREE", acc.SubscriptionTier);
        Assert.Single(acc.Models);
        Assert.True(handler.ObservedParallelOverlap, "fetchAvailableModels 与 retrieveUserQuotaSummary 应并行发起");
        Assert.Equal(1, handler.SummaryProdHits);
        Assert.Equal(0, handler.SummarySandboxHits);

        // 第 2 次刷新（相同账号与 tier）：应命中 403 冷却缓存，完全跳过 summary 请求
        var outcome2 = await refresher.RefreshAsync(acc);
        Assert.Null(outcome2.Error);
        Assert.Equal(1, handler.SummaryProdHits);
        Assert.Equal(0, handler.SummarySandboxHits);

        // 账号升级为 PRO（tier 变化）→ summary 缓存键变化，应重新请求摘要并成功拉取双桶
        handler.CurrentTier = "g1-pro-tier";
        handler.SummaryReturns403 = false;
        var outcome3 = await refresher.RefreshAsync(acc);
        Assert.Null(outcome3.Error);
        Assert.Equal("PRO", acc.SubscriptionTier);
        Assert.Equal(2, handler.SummaryProdHits);
        Assert.Single(acc.QuotaGroups);
    }

    [Fact]
    public async Task QuotaRefresher_TemporaryValidation403_DoesNotPoisonSummaryCooldownAfterUnlock()
    {
        QuotaRefresher.ClearSummary403Cache();

        var handler = new ParallelQuotaStubHandler
        {
            CurrentTier = "g1-pro-tier",
            ModelsReturn403Validation = true,
            SummaryReturns403 = true,
        };
        using var http = new HttpClient(handler);
        var refresher = new QuotaRefresher(OutboundProxyOptions.DirectOnly, http);

        var acc = new Account
        {
            Id = "acc-val-" + Guid.NewGuid().ToString("N")[..8],
            Email = "pro.val@gmail.com",
            Token = new TokenData
            {
                AccessToken = "ya29.fake",
                RefreshToken = "1//fake",
                ExpiryTimestamp = Account.NowSec() + 3600,
                ProjectId = "proj-1",
            },
        };

        // 临时验证锁期间：models 与 summary 双 403，不应污染 summary 6 小时冷却
        var locked = await refresher.RefreshAsync(acc);
        Assert.NotNull(locked.Error);
        Assert.True(acc.IsValidationBlocked);
        Assert.Equal(1, handler.SummaryProdHits);

        // 解锁后（同一账号同一 PRO tier）：应立即正常拉取 summary 双桶，不被误跳过
        handler.ModelsReturn403Validation = false;
        handler.SummaryReturns403 = false;
        var unlocked = await refresher.RefreshAsync(acc);
        Assert.Null(unlocked.Error);
        Assert.Equal(2, handler.SummaryProdHits);
        Assert.Single(acc.QuotaGroups);
    }

    private sealed class ParallelQuotaStubHandler : HttpMessageHandler
    {
        private int _inFlightParallel;
        public volatile bool ObservedParallelOverlap;
        public string CurrentTier = "standard-tier";
        public bool ModelsReturn403Validation;
        public bool SummaryReturns403 = true;
        public int SummaryProdHits;
        public int SummarySandboxHits;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";

            if (url.Contains("loadCodeAssist"))
            {
                var json = "{\"cloudaicompanionProject\":\"proj-1\",\"currentTier\":{\"id\":\"" + CurrentTier + "\"}}";
                return JsonResp(HttpStatusCode.OK, json);
            }

            if (url.Contains("fetchAvailableModels"))
            {
                if (Interlocked.Increment(ref _inFlightParallel) >= 2)
                    ObservedParallelOverlap = true;
                try
                {
                    await Task.Delay(80, ct);
                    if (ModelsReturn403Validation)
                        return JsonResp(HttpStatusCode.Forbidden, """{"error":"validation_required: verify your account"}""");
                    const string json = """
                        {
                          "models": {
                            "gemini-3.8-flash-high": {
                              "displayName": "Gemini 3.8 Flash",
                              "quotaInfo": { "remainingFraction": 0.9, "resetTime": "2026-12-01T00:00:00Z" }
                            }
                          }
                        }
                        """;
                    return JsonResp(HttpStatusCode.OK, json);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightParallel);
                }
            }

            if (url.Contains("retrieveUserQuotaSummary"))
            {
                if (url.Contains("sandbox")) Interlocked.Increment(ref SummarySandboxHits);
                else Interlocked.Increment(ref SummaryProdHits);

                if (Interlocked.Increment(ref _inFlightParallel) >= 2)
                    ObservedParallelOverlap = true;
                try
                {
                    await Task.Delay(80, ct);
                    if (SummaryReturns403)
                        return JsonResp(HttpStatusCode.Forbidden, """{"error":"forbidden"}""");

                    const string json = """
                        {
                          "groups": [
                            {
                              "displayName": "Gemini Models",
                              "buckets": [
                                { "bucketId": "gemini-weekly", "window": "weekly", "remainingFraction": 0.9 }
                              ]
                            }
                          ]
                        }
                        """;
                    return JsonResp(HttpStatusCode.OK, json);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlightParallel);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResp(HttpStatusCode code, string json) => new(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
