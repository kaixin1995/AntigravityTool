using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Cdp;
using Core.Enhancement.Settings;
using Xunit.Abstractions;

namespace Core.Enhancement.Tests;

/// <summary>
/// 实机诊断（全部需要显式设置环境变量才会执行，默认直接跳过）：
/// AGY_LIVE_CDP=1 接入正在运行的 Antigravity，检查脚本能否达到健康状态；
/// 额外设置 AGY_LIVE_OBSERVE=1 时再持续观察一段时间（AGY_LIVE_OBSERVE_SECONDS，默认 15 秒），
/// 记录页面的调用并截一张图到 %TEMP%\agy-live-shot.jpg。
/// 这些测试只读取页面状态，不会启动、关闭或重启客户端；Antigravity 升级后重新适配时可以用它们判断兼容性。
/// </summary>
public class LiveInjectionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Attaches_to_running_Antigravity_and_reports_health()
    {
        if (Environment.GetEnvironmentVariable("AGY_LIVE_CDP") != "1") return;
        var run = await AttachUntilHealthyAsync();
        try
        {
            Assert.True(run.Health.Connected, "未接入任何窗口：" + run.Host.Status.Message);
            Assert.True(run.Health.Healthy, "脚本没有达到健康状态：" + run.Health.CompatibilityError);
        }
        finally
        {
            await run.Host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Observes_the_injected_page_for_a_while()
    {
        if (Environment.GetEnvironmentVariable("AGY_LIVE_OBSERVE") != "1") return;
        int seconds = int.TryParse(Environment.GetEnvironmentVariable("AGY_LIVE_OBSERVE_SECONDS"), out var parsed) ? Math.Clamp(parsed, 1, 600) : 15;

        var run = await AttachUntilHealthyAsync();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));

            var page = (await ListTargetsAsync()).FirstOrDefault(TargetMatchers.IsHubTarget);
            Assert.NotNull(page);
            await using var cdp = await CdpClient.ConnectAsync(page.WebSocketDebuggerUrl);
            var probe = await cdp.EvaluateAsync(
                "({title:document.title,path:location.pathname,powertoolsEntry:!!document.querySelector('[data-testid=\"agy-management-trigger\"]'),"
                + "ringTriggers:document.querySelectorAll('[data-testid=\"agy-context-ring-trigger\"]').length,"
                + "injectedRoots:document.querySelectorAll('[data-agy-powertools-root]').length,"
                + "compatibilityError:globalThis.__agyCompatibilityError||'',"
                + "sidebarText:(document.querySelector('[data-testid=\"sidebar-navigation-items\"]')?.innerText||'').slice(0,200)})",
                returnByValue: true);
            output.WriteLine("[page] " + probe.Value?.GetRawText());

            var screenshot = await cdp.SendAsync("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = 70 });
            string path = Path.Combine(Path.GetTempPath(), "agy-live-shot.jpg");
            File.WriteAllBytes(path, Convert.FromBase64String(screenshot.GetProperty("data").GetString()!));
            output.WriteLine($"[screenshot] {path}");

            var health = await run.Host.GetHealthAsync();
            output.WriteLine($"[health after {seconds}s] healthy={health.Healthy} error={health.CompatibilityError}");
            output.WriteLine($"[rpc] {run.Rpc.Summary}");
            Assert.True(health.Healthy, "观察期间脚本失去了健康状态：" + health.CompatibilityError);
        }
        finally
        {
            await run.Host.DisposeAsync();
        }
    }

    private async Task<(EnhancementHost Host, SmokeRpc Rpc, EnhancementHealth Health)> AttachUntilHealthyAsync()
    {
        string portFile = EnhancementPaths.DevToolsPortFile();
        Assert.True(File.Exists(portFile), $"客户端没有带调试端口运行（缺少 {portFile}）");

        var rpc = new SmokeRpc();
        var host = new EnhancementHost(new EnhancementHostOptions { Settings = new InMemoryEnhancementSettingsStore(), Rpc = rpc });
        host.StatusChanged += status => output.WriteLine(
            $"[status] {status.State} | {status.Message} | 窗口 {status.ConnectedWindows} | 客户端 {status.ClientVersion} | {status.CompatibilityError}");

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
        foreach (var target in health.PageTargets)
            output.WriteLine($"[page] matched={target.Matched} title={target.Title}");
        return (host, rpc, health);
    }

    private static async Task<IReadOnlyList<TargetInfo>> ListTargetsAsync()
    {
        string[] lines = await File.ReadAllLinesAsync(EnhancementPaths.DevToolsPortFile());
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        string json = await client.GetStringAsync($"http://127.0.0.1:{int.Parse(lines[0].Trim())}/json/list");
        return TargetInfo.ListFromJson(JsonDocument.Parse(json).RootElement);
    }

    /// <summary>诊断用的最小应答：形状正确即可，不读取任何本地会话数据。</summary>
    private sealed class SmokeRpc : IEnhancementRpcHandler
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public string Summary => string.Join(", ", _counts.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Key}×{entry.Value}"));

        public Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct)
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
                _ => new JsonObject { ["error"] = "诊断未实现：" + method },
            };
            return Task.FromResult<JsonObject?>(reply);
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
