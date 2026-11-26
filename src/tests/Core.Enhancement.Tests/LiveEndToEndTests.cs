using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Xunit.Abstractions;

namespace Core.Enhancement.Tests;

/// <summary>
/// 实机端到端（设置 AGY_LIVE_E2E=1 且 Antigravity 已带调试端口运行时才执行）：
/// 用真实的设置存储、分发器和宿主接入正在运行的客户端，确认页面能达到健康状态，
/// 并且页面依赖的每个调用在本机真实数据上都能给出形状正确的回复。数据写进临时目录，测试结束即删除。
/// </summary>
public class LiveEndToEndTests(ITestOutputHelper output)
{
    private static JsonObject Call(string method, params (string Name, string Json)[] fields)
    {
        var request = new JsonObject { ["id"] = 1, ["method"] = method };
        foreach (var (name, json) in fields) request[name] = JsonNode.Parse(json);
        return request;
    }

    private static async Task<JsonObject> Send(EnhancementRpcDispatcher rpc, string method, params (string Name, string Json)[] fields) =>
        (await rpc.HandleAsync(JsonSerializer.SerializeToElement(Call(method, fields)), CancellationToken.None))!;

    [Fact]
    public async Task Full_stack_reaches_healthy_and_serves_every_call_on_real_data()
    {
        if (Environment.GetEnvironmentVariable("AGY_LIVE_E2E") != "1") return;
        string data = TestSupport.NewTempDirectory();
        try
        {
            var settings = new JsonFileEnhancementSettingsStore(data);
            var rpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions { Settings = settings, DataDirectory = data });
            await using var host = new EnhancementHost(new EnhancementHostOptions { Settings = settings, Rpc = rpc });
            var calls = new ConcurrentQueue<string>();
            host.Replied += (method, reply) => calls.Enqueue(reply["error"] is null ? method : $"{method} !!{reply["error"]}");
            host.StatusChanged += status => output.WriteLine($"[status] {status.State} | {status.Message} | 窗口 {status.ConnectedWindows} | 客户端 {status.ClientVersion} | {status.CompatibilityError}");

            var deadline = DateTime.UtcNow.AddSeconds(60);
            EnhancementHealth health;
            do
            {
                await host.CheckNowAsync();
                health = await host.GetHealthAsync();
                if (health.Connected && health.Healthy) break;
                await Task.Delay(1500);
            } while (DateTime.UtcNow < deadline);
            Assert.True(health.Healthy, "脚本没有达到健康状态：" + health.CompatibilityError);

            // 本机最近的会话逐个走 state：回复形状必须是页面能直接渲染的
            var recent = await rpc.GetRecentSessionUsageAsync(12);
            Assert.NotEmpty(recent);
            int withErrors = 0;
            foreach (var row in recent)
            {
                JsonObject state = await Send(rpc, "state", ("conversationId", JsonSerializer.Serialize(row.ConversationId)));
                Assert.Equal(row.ConversationId, state["conversationId"]!.GetValue<string>());
                Assert.Equal(row.RequestCount, state["requests"]!.AsArray().Count);
                Assert.IsType<JsonArray>(state["contextWindow"]!["categories"]);
                Assert.IsType<JsonArray>(state["contextWindow"]!["models"]);
                Assert.IsType<JsonObject>(state["telemetry"]);
                Assert.IsType<JsonObject>(state["progress"]);
                Assert.IsType<JsonArray>(state["progress"]!["tasks"]);
                foreach (var turn in state["turns"]!.AsArray())
                {
                    Assert.IsType<JsonArray>(turn!["toolCalls"]);
                    Assert.IsType<JsonArray>(turn["toolGroups"]);
                }
                Assert.Equal(45, state["settings"]!.AsObject().Count);
                output.WriteLine($"[state] {row.ConversationId[..8]} 请求 {row.RequestCount} 轮次 {row.TurnCount} 费用 {row.CostUsd:0.0000} 速度 {row.Tps?.ToString("0.0") ?? "-"} tok/s");
            }

            JsonObject stats = await Send(rpc, "subagents.stats", ("conversationIds", JsonSerializer.Serialize(recent.Select(row => row.ConversationId).ToList())));
            Assert.IsType<JsonObject>(stats["items"]);
            JsonObject dashboard = await Send(rpc, "dashboard", ("force", "true"));
            Assert.Equal(recent.Max(row => 0) + dashboard["totalRequests"]!.GetValue<int>() > 0, true);
            Assert.All(dashboard["requests"]!.AsArray(), request => Assert.True(request!["costUsd"] is null or JsonValue));
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            JsonObject quota = await Send(rpc, "quota.observe", ("groups", $$"""
                [{"displayName":"Gemini","buckets":[{"bucketId":"gemini-5h","window":"5h","remainingFraction":0.75,"resetTimeMs":{{now + 3600_000}}}]}]
                """), ("accountKey", "\"e2e@example.invalid\""));
            Assert.Equal(1, quota["estimates"]!.AsArray().Count);
            JsonObject search = await Send(rpc, "sessions.search", ("query", "\"the\""), ("scope", "\"all\""));
            Assert.IsType<JsonArray>(search["results"]);
            JsonObject proxy = await Send(rpc, "proxy.status");
            Assert.False(proxy["canRelaunch"]!.GetValue<bool>());

            await Task.Delay(6000);
            await host.CheckNowAsync();
            health = await host.GetHealthAsync();
            output.WriteLine($"[calls] {string.Join(", ", calls.GroupBy(call => call).OrderByDescending(group => group.Count()).Select(group => $"{group.Key}×{group.Count()}"))}");
            output.WriteLine($"[health after] healthy={health.Healthy} error={health.CompatibilityError}");
            Assert.True(health.Healthy, "一轮调用之后脚本失去了健康状态：" + health.CompatibilityError);
            Assert.DoesNotContain(calls, call => call.Contains("!!", StringComparison.Ordinal));

            await host.DisposeAsync();
        }
        finally
        {
            TestSupport.DeleteDirectory(data);
        }
    }
}
