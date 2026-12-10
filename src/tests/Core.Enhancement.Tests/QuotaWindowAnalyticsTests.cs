using System.Net;
using System.Text.Json.Nodes;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Tests;

/// <summary>
/// 验证账号配额窗口（5 小时限额 / 7 天限额）分析引擎：
/// 上个窗口用量、当前窗口已用、当前窗口预测、快照过期检测、多账号隔离以及连续多次调用的安全性。
/// </summary>
public class QuotaWindowAnalyticsTests : IDisposable
{
    private readonly string _root = TestSupport.NewTempDirectory();

    public void Dispose() => TestSupport.DeleteDirectory(_root);

    private static JsonObject Req(string model, double timestampMs, double input, double cache, double output, string error = "", string accountEmail = "")
    {
        var obj = new JsonObject
        {
            ["model"] = model,
            ["timestampMs"] = timestampMs,
            ["durationMs"] = 1000,
            ["inputTokens"] = input,
            ["cacheReadTokens"] = cache,
            ["outputTokens"] = output,
            ["error"] = error,
        };
        if (accountEmail.Length > 0) obj["accountEmail"] = accountEmail;
        return obj;
    }

    [Fact]
    public void Builds_five_hour_and_weekly_cards_with_previous_current_and_forecast()
    {
        var now = new DateTimeOffset(2026, 12, 6, 11, 0, 0, TimeSpan.Zero); // UTC
        double nowMs = now.ToUnixTimeMilliseconds();
        var reset5h = now.AddHours(2);     // 当前 5H 窗口：[now - 3h, now + 2h]
        var reset7d = now.AddDays(3);      // 当前 7 天窗口：[now - 4d, now + 3d]

        var tracker = new QuotaTracker(Path.Combine(_root, "q1"), () => nowMs);
        tracker.RecordAccount("alice@example.com", 0, knownAccountCount: 1);

        var requests = new JsonArray
        {
            // 更早一次（12 天前，早于上个 7 天窗口起点 now - 11d，验证 7 天上个窗口不越界拉入更早请求）
            Req("Gemini 4 Hydrogen Medium", now.AddDays(-12).ToUnixTimeMilliseconds(), 200_000, 800_000, 10_000),
            Req("Gemini 4 Hydrogen Medium", now.AddDays(-12).AddHours(1).ToUnixTimeMilliseconds(), 300_000, 700_000, 20_000),

            // 7 天窗口的上个周期（[now - 11d, now - 4d)）：明确放入 2 条请求（1 成功 1 失败，成功率 50%）
            Req("Gemini 4 Carbon High", now.AddDays(-6).ToUnixTimeMilliseconds(), 500_000, 1_500_000, 40_000),
            Req("Gemini 4 Carbon High", now.AddDays(-5).ToUnixTimeMilliseconds(), 400_000, 1_000_000, 30_000, error: "upstream 503"),

            // 当前 5H & 7 天窗口内的 4 条 Gemini 请求（其中 1 条失败，成功率 75%）
            Req("Gemini 4 Hydrogen Medium", now.AddHours(-2).ToUnixTimeMilliseconds(), 100_000, 400_000, 20_000),
            Req("Gemini 4 Hydrogen Medium", now.AddHours(-1.5).ToUnixTimeMilliseconds(), 150_000, 350_000, 25_000),
            Req("Gemini 4 Hydrogen Medium", now.AddHours(-1).ToUnixTimeMilliseconds(), 120_000, 380_000, 15_000),
            Req("Gemini 4 Hydrogen Medium", now.AddMinutes(-30).ToUnixTimeMilliseconds(), 80_000, 220_000, 10_000, error: "rate limit"),

            // Claude 池请求（不应混入 Gemini 窗口）
            Req("Claude Sonnet 5.5", now.AddHours(-1).ToUnixTimeMilliseconds(), 50_000, 100_000, 5_000),
        };

        var buckets = new List<QuotaWindowBucketInput>
        {
            new("gemini", "Gemini 4 / 3.8 配额池", QuotaPoolFamily.Gemini, "gemini-5h", IsWeekly: false, RemainingFraction: 0.60, ResetTimeIso: reset5h.ToString("O"), ObservedAtUnixSec: now.AddMinutes(-5).ToUnixTimeSeconds()),
            new("gemini", "Gemini 4 / 3.8 配额池", QuotaPoolFamily.Gemini, "gemini-weekly", IsWeekly: true, RemainingFraction: 0.80, ResetTimeIso: reset7d.ToString("O"), ObservedAtUnixSec: now.AddMinutes(-5).ToUnixTimeSeconds()),
            new("claude", "Claude 5.5 / GPT 配额池", QuotaPoolFamily.ThirdParty, "claude-5h", IsWeekly: false, RemainingFraction: 0.90, ResetTimeIso: reset5h.ToString("O"), ObservedAtUnixSec: now.AddMinutes(-5).ToUnixTimeSeconds()),
        };

        var cards = QuotaWindowAnalytics.BuildCards(
            accountEmail: "alice@example.com",
            isCurrentActiveAccount: true,
            knownAccountCount: 1,
            buckets: buckets,
            requests: requests,
            rates: Pricing.DefaultRates(),
            pricingMode: "standard",
            quota: tracker,
            nowMs: nowMs);

        Assert.Equal(3, cards.Count);

        // 1. Gemini 5 小时限额
        var g5h = cards[0];
        Assert.False(g5h.IsWeekly);
        Assert.Equal(60, g5h.RemainingPercent);
        Assert.False(g5h.IsExpired);
        Assert.True(g5h.HasExplicitBoundary);

        // 当前 5H 窗口精确聚合 4 条 Gemini 请求
        Assert.True(g5h.CurrentWindow.HasData);
        Assert.Equal(4, g5h.CurrentWindow.RequestCount);
        Assert.Equal(3, g5h.CurrentWindow.SuccessCount);
        Assert.Equal(1, g5h.CurrentWindow.ErrorCount);
        Assert.Equal(75.0, g5h.CurrentWindow.SuccessRatePercent, 2);
        Assert.Equal(1_870_000, g5h.CurrentWindow.TotalTokens);
        Assert.True(g5h.CurrentWindow.CostUsd > 0);

        // 上个 5H 窗口：紧邻前 5 小时无请求，应自动回溯到最近一次历史活跃簇（now - 5d）
        Assert.True(g5h.PreviousWindow.HasData);
        Assert.Equal(1, g5h.PreviousWindow.RequestCount);

        // 预测：已消耗 40% 且有 4 次请求 -> 具备预测依据
        Assert.True(g5h.Forecast.HasForecast);
        Assert.True(g5h.Forecast.RemainingTokens > 0);
        Assert.Equal(6, g5h.Forecast.RemainingRequests); // 用 40% 走了 4 次 -> 剩 60% 约 6 次
        Assert.True(g5h.Forecast.FullWindowUsd > 0);
        Assert.True(g5h.Forecast.EndRemainingPercent is > 0 || g5h.Forecast.ExhaustInMs is > 0);

        // 2. Gemini 7 天限额
        var g7d = cards[1];
        Assert.True(g7d.IsWeekly);
        Assert.Equal(80, g7d.RemainingPercent);
        Assert.Equal(4, g7d.CurrentWindow.RequestCount);
        Assert.True(g7d.PreviousWindow.HasData);
        Assert.Equal(2, g7d.PreviousWindow.RequestCount); // now - 6d 与 now - 5d 两条落在 [now - 11d, now - 4d)
        Assert.Equal(50.0, g7d.PreviousWindow.SuccessRatePercent, 2);

        // 3. Claude 5 小时限额（仅 1 次请求 -> 不足 3 次，暂不预测）
        var c5h = cards[2];
        Assert.Equal(1, c5h.CurrentWindow.RequestCount);
        Assert.Equal(100.0, c5h.CurrentWindow.SuccessRatePercent, 2);
        Assert.False(c5h.Forecast.HasForecast);
        Assert.Equal("暂无可用预测依据，暂不预测", c5h.Forecast.EmptyReason);
    }

    [Fact]
    public void Marks_expired_snapshot_and_isolates_secondary_account_without_local_requests()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        double nowMs = now.ToUnixTimeMilliseconds();
        var expiredReset = now.AddMinutes(-20);

        var tracker = new QuotaTracker(Path.Combine(_root, "q2"), () => nowMs);
        // 多账号且时间线尚未初始化，本机有一批未标邮箱的请求
        var requests = new JsonArray
        {
            Req("Gemini 4 Hydrogen Medium", now.AddHours(-2).ToUnixTimeMilliseconds(), 50_000, 100_000, 10_000),
            Req("Gemini 4 Hydrogen Medium", now.AddHours(-1).ToUnixTimeMilliseconds(), 60_000, 120_000, 12_000),
        };

        var buckets = new List<QuotaWindowBucketInput>
        {
            new("gemini", "Gemini 配额池", QuotaPoolFamily.Gemini, "gemini-5h", IsWeekly: false, RemainingFraction: 0.59, ResetTimeIso: expiredReset.ToString("O"), ObservedAtUnixSec: now.AddMinutes(-40).ToUnixTimeSeconds()),
        };

        // 备用账号（非当前激活账号，且已知多账号）不应误领本机未归属请求
        var secondaryCards = QuotaWindowAnalytics.BuildCards(
            accountEmail: "backup@example.com",
            isCurrentActiveAccount: false,
            knownAccountCount: 3,
            buckets: buckets,
            requests: requests,
            rates: Pricing.DefaultRates(),
            pricingMode: "standard",
            quota: tracker,
            nowMs: nowMs);

        var card = Assert.Single(secondaryCards);
        Assert.True(card.IsExpired);
        Assert.False(card.CurrentWindow.HasData);
        Assert.Equal("窗口统计暂未采集", card.CurrentWindow.EmptyReason);
        Assert.False(card.Forecast.HasForecast);
        Assert.Contains("过期", card.Forecast.EmptyReason);
        // 纯只读：绝不向时间线写入 backup@example.com
        Assert.Empty(tracker.Accounts());

        // 若是当前登录账号且时间线尚未初始化，则能正常看到本机请求
        var activeCards = QuotaWindowAnalytics.BuildCards(
            accountEmail: "active@example.com",
            isCurrentActiveAccount: true,
            knownAccountCount: 3,
            buckets: buckets,
            requests: requests,
            rates: Pricing.DefaultRates(),
            pricingMode: "standard",
            quota: tracker,
            nowMs: nowMs);

        Assert.True(activeCards[0].CurrentWindow.HasData);
        Assert.Equal(2, activeCards[0].CurrentWindow.RequestCount);
        Assert.Empty(tracker.Accounts());
    }

    [Fact]
    public async Task Dispatcher_GetAccountQuotaWindowsAsync_is_safe_across_repeated_calls()
    {
        string appData = Path.Combine(_root, "app");
        string dataDir = Path.Combine(_root, "enh");
        ConversationFixture.Create(appData);

        var now = ConversationFixture.Base.AddHours(2);
        var dispatcher = new EnhancementRpcDispatcher(new EnhancementRpcOptions
        {
            Settings = new InMemoryEnhancementSettingsStore(),
            AntigravityDataDirectory = appData,
            DataDirectory = dataDir,
            KnownAccountCount = () => 1,
            Now = () => now.ToUnixTimeMilliseconds(),
            SendHttp = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
        });

        var inputs = new List<QuotaWindowBucketInput>
        {
            new("gemini", "Gemini 配额池", QuotaPoolFamily.Gemini, "gemini-5h", false, 0.72, now.AddHours(3).ToString("O"), now.ToUnixTimeSeconds()),
            new("gemini", "Gemini 配额池", QuotaPoolFamily.Gemini, "gemini-weekly", true, 0.85, now.AddDays(5).ToString("O"), now.ToUnixTimeSeconds()),
        };

        // 连续调用三次，确保无 JSON 父节点复用冲突且结果稳定
        for (int i = 0; i < 3; i++)
        {
            var result = await dispatcher.GetAccountQuotaWindowsAsync("user@example.com", inputs, isCurrentActiveAccount: true, force: i == 1);
            Assert.Equal(2, result.Count);
            Assert.Equal(3, result[0].CurrentWindow.RequestCount);
            Assert.Equal(3, result[1].CurrentWindow.RequestCount);
        }
    }
}
