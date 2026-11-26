using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Settings;
using Xunit.Abstractions;

namespace Core.Enhancement.Tests;

/// <summary>
/// 实机冒烟测试：设置环境变量 AGY_LIVE_CDP=1 且 Antigravity 已带调试端口运行时才会执行。
/// 只读地接入并报告健康状态；不会启动、关闭或重启客户端（那一步由人工确认后进行）。
/// </summary>
public class LiveInjectionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Attaches_to_running_Antigravity_and_reports_health()
    {
        if (Environment.GetEnvironmentVariable("AGY_LIVE_CDP") != "1") return;
        string portFile = EnhancementPaths.DevToolsPortFile();
        Assert.True(File.Exists(portFile), $"客户端没有带调试端口运行（缺少 {portFile}）");

        var rpc = new SmokeRpc();
        await using var host = new EnhancementHost(new EnhancementHostOptions
        {
            Settings = new InMemoryEnhancementSettingsStore(),
            Rpc = rpc,
        });
        host.StatusChanged += status => output.WriteLine($"[status] {status.State} | {status.Message} | 窗口 {status.ConnectedWindows} | 客户端 {status.ClientVersion} | {status.CompatibilityError}");

        var deadline = DateTime.UtcNow.AddSeconds(90);
        EnhancementHealth health;
        do
        {
            await host.CheckNowAsync();
            health = await host.GetHealthAsync();
            if (health.Connected && health.Healthy) break;
            await Task.Delay(2000);
        } while (DateTime.UtcNow < deadline);

        output.WriteLine($"[health] healthy={health.Healthy} connected={health.Connected} client={health.ClientVersion} error={health.CompatibilityError}");
        foreach (var window in health.Windows)
            output.WriteLine($"[window] healthy={window.Healthy} mounted={window.Mounted} conversation={window.ConversationId} error={window.CompatibilityError}");
        foreach (var page in health.PageTargets)
            output.WriteLine($"[page] matched={page.Matched} title={page.Title}");
        output.WriteLine($"[rpc] {rpc.Summary}");

        Assert.True(health.Connected, "未接入任何窗口：" + host.Status.Message);
        Assert.True(health.Healthy, "脚本没有达到健康状态：" + health.CompatibilityError);
    }

    /// <summary>冒烟测试用的最小应答：形状正确即可，不读取任何本地会话数据。</summary>
    private sealed class SmokeRpc : IEnhancementRpcHandler
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public string Summary => string.Join(", ", _counts.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Key}×{entry.Value}"));

        public Task<JsonObject> HandleAsync(JsonElement request, CancellationToken ct)
        {
            string method = request.TryGetProperty("method", out var name) ? name.GetString() ?? "" : "";
            lock (_counts) _counts[method] = _counts.GetValueOrDefault(method) + 1;

            JsonObject reply = method switch
            {
                "settings.get" => JsonNode.Parse(new EnhancementSettings().ToJson())!.AsObject(),
                "state" => StateReply(request),
                "proxy.status" => new JsonObject { ["reason"] = "disabled", ["mismatch"] = false, ["canRelaunch"] = false, ["relaunching"] = false },
                "quota.observe" => new JsonObject { ["estimates"] = new JsonArray() },
                "update.status" => new JsonObject { ["status"] = "idle" },
                _ => new JsonObject { ["error"] = "冒烟测试未实现：" + method },
            };
            return Task.FromResult(reply);
        }

        private static JsonObject StateReply(JsonElement request) => new()
        {
            ["conversationId"] = request.TryGetProperty("conversationId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString()! : "",
            ["costUsd"] = null,
            ["contextWindow"] = new JsonObject { ["categories"] = new JsonArray() },
            ["telemetry"] = new JsonObject(),
            ["turns"] = new JsonArray(),
            ["requests"] = new JsonArray(),
            ["errors"] = new JsonArray(),
            ["progress"] = new JsonObject(),
        };
    }
}
