using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement;
using Core.Enhancement.Cdp;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Xunit.Abstractions;

namespace Core.Enhancement.Tests;

/// <summary>
/// 实机诊断（全部需要显式设置环境变量才会执行，默认直接跳过）：
/// AGY_LIVE_CDP=1 接入正在运行的 Antigravity，检查脚本能否达到健康状态；
/// 额外设置 AGY_LIVE_OBSERVE=1 时再持续观察一段时间（AGY_LIVE_OBSERVE_SECONDS，默认 15 秒），
/// 记录页面的调用并截一张图到 %TEMP%\agy-live-shot.jpg；
/// AGY_LIVE_CONVERSATION=1 时改用真实分发器接入并观察至少 35 秒，探测页面里的增强元素，
/// 确认看板缓存过期后看板与额度观测仍能应答，截图到 %TEMP%\agy-live-conversation.jpg。
/// 这些测试只读取页面状态，不会启动、关闭或重启客户端；Antigravity 升级后重新适配时可以用它们判断兼容性。
/// </summary>
public class LiveInjectionTests(ITestOutputHelper output)
{
    private const string PageProbe =
        "({path:location.pathname,"
        + "ringTriggers:document.querySelectorAll('[data-testid=\"agy-context-ring-trigger\"]').length,"
        + "injectedRoots:document.querySelectorAll('[data-agy-powertools-root]').length,"
        + "compatibilityError:globalThis.__agyCompatibilityError||'',"
        + "scriptStatus:JSON.stringify(globalThis.__agyPowertools?.status||null),"
        + "agyTestIds:Array.from(new Set(Array.from(document.querySelectorAll('[data-testid^=\"agy-\"]')).map(element=>element.getAttribute('data-testid')))),"
        + "composers:document.querySelectorAll('textarea,[contenteditable=\"true\"]').length})";

    /// <summary>窗口没有重绘时默认的截图方式会一直等新一帧；从视图直接截不依赖这个。</summary>
    private static async Task<string> ScreenshotAsync(CdpClient cdp, string fileName)
    {
        try
        {
            var fromView = await cdp.SendAsync("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = 70, ["fromSurface"] = false });
            string path = Path.Combine(Path.GetTempPath(), fileName);
            File.WriteAllBytes(path, Convert.FromBase64String(fromView.GetProperty("data").GetString()!));
            return path;
        }
        catch (CdpException)
        {
            var fromSurface = await cdp.SendAsync("Page.captureScreenshot", new JsonObject { ["format"] = "jpeg", ["quality"] = 70 });
            string path = Path.Combine(Path.GetTempPath(), fileName);
            File.WriteAllBytes(path, Convert.FromBase64String(fromSurface.GetProperty("data").GetString()!));
            return path;
        }
    }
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

            output.WriteLine($"[screenshot] {await ScreenshotAsync(cdp, "agy-live-shot.jpg")}");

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

    [Fact]
    public async Task Probes_the_page_with_the_real_dispatcher_and_repeats_dashboard_calls()
    {
        if (Environment.GetEnvironmentVariable("AGY_LIVE_CONVERSATION") != "1") return;
        // 至少观察 35 秒：看板的结果缓存 30 秒，之后的看板与额度观测才会走"重新生成"这条路
        int seconds = int.TryParse(Environment.GetEnvironmentVariable("AGY_LIVE_OBSERVE_SECONDS"), out var parsed) ? Math.Clamp(parsed, 35, 600) : 35;
        string data = TestSupport.NewTempDirectory();
        try
        {
            var settings = new JsonFileEnhancementSettingsStore(data);
            var rpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions { Settings = settings, DataDirectory = data });
            var recorder = new RecordingHandler(rpc);
            await using var host = new EnhancementHost(new EnhancementHostOptions { Settings = settings, Rpc = recorder });
            host.StatusChanged += status => output.WriteLine(
                $"[status] {status.State} | {status.Message} | 窗口 {status.ConnectedWindows} | 客户端 {status.ClientVersion} | {status.CompatibilityError}");
            host.Start();

            var deadline = DateTime.UtcNow.AddSeconds(90);
            EnhancementHealth health;
            do
            {
                await host.CheckNowAsync();
                health = await host.GetHealthAsync();
                if (health.Connected && health.Healthy) break;
                await Task.Delay(2000);
            } while (DateTime.UtcNow < deadline);
            Assert.True(health.Connected && health.Healthy, "脚本没有达到健康状态：" + health.CompatibilityError);
            output.WriteLine($"[health] healthy={health.Healthy} connected={health.Connected} client={health.ClientVersion} error={health.CompatibilityError}");

            var page = (await ListTargetsAsync()).FirstOrDefault(TargetMatchers.IsHubTarget);
            Assert.NotNull(page);
            if (Environment.GetEnvironmentVariable("AGY_LIVE_CONVERSATION_NAVIGATE") == "1")
            {
                var recent = (await rpc.GetRecentSessionUsageAsync(12)).Where(row => row.RequestCount > 0)
                    .OrderByDescending(row => row.UpdatedAt ?? DateTimeOffset.MinValue).ToList();
                if (recent.Count > 0)
                {
                    string origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
                    await using var cdp = await CdpClient.ConnectAsync(page.WebSocketDebuggerUrl);
                    await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = $"{origin}/c/{recent[0].ConversationId}" });
                    output.WriteLine($"[navigate] 最近更新的会话 {recent[0].ConversationId[..8]}…（请求 {recent[0].RequestCount}）");
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(seconds));

            health = await host.GetHealthAsync();
            output.WriteLine($"[health after {seconds}s] healthy={health.Healthy} error={health.CompatibilityError}");
            foreach (var window in health.Windows)
                output.WriteLine($"[window] healthy={window.Healthy} mounted={window.Mounted} conversation={window.ConversationId} error={window.CompatibilityError}");
            page = (await ListTargetsAsync()).FirstOrDefault(TargetMatchers.IsHubTarget);
            Assert.NotNull(page);
            await using (var cdp = await CdpClient.ConnectAsync(page.WebSocketDebuggerUrl))
            {
                var probe = await cdp.EvaluateAsync(PageProbe, returnByValue: true);
                output.WriteLine("[page] " + probe.Value?.GetRawText());
                output.WriteLine($"[screenshot] {await ScreenshotAsync(cdp, "agy-live-conversation.jpg")}");
                JsonElement probed = probe.Value!.Value;
                Assert.Equal("", probed.GetProperty("compatibilityError").GetString());
                string conversationId = health.Windows.FirstOrDefault()?.ConversationId ?? "";
                // 不在会话里、或会话已归档没有输入框时，圆环不出现是正常的
                if (conversationId.Length > 0 && probed.GetProperty("composers").GetInt32() > 0)
                    Assert.True(probed.GetProperty("ringTriggers").GetInt32() >= 1, "会话里有输入框，但上下文圆环没有出现");
            }

            // 看板缓存已过期：页面打开用量面板、刷新额度时走的就是这两条路，必须照样成功
            if (recorder.LastQuotaRequest is { } quotaRequest)
            {
                JsonObject observed = (await rpc.HandleAsync(quotaRequest, CancellationToken.None))!;
                Assert.IsType<JsonArray>(observed["estimates"]);
                output.WriteLine($"[replay] quota.observe（缓存已过期）成功，estimates={observed["estimates"]!.AsArray().Count}");
            }
            else
            {
                output.WriteLine("[replay] 页面这段时间没有上报额度，跳过 quota.observe 重放");
            }
            JsonObject dashboard = (await rpc.HandleAsync(
                JsonSerializer.SerializeToElement(new JsonObject { ["id"] = 1, ["method"] = "dashboard", ["force"] = true }), CancellationToken.None))!;
            Assert.True(dashboard["totalRequests"]!.GetValue<int>() > 0);
            output.WriteLine($"[replay] dashboard（强制刷新）成功，totalRequests={dashboard["totalRequests"]}");

            output.WriteLine($"[rpc] {recorder.Summary}");
            foreach (string error in recorder.Errors) output.WriteLine("[rpc error] " + error);
            Assert.Empty(recorder.Errors);
            Assert.True(health.Healthy, "观察期间脚本失去了健康状态：" + health.CompatibilityError);
            await host.DisposeAsync();
        }
        finally
        {
            TestSupport.DeleteDirectory(data);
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

    /// <summary>转发给真实分发器，同时记下每次调用、出错的调用，并保留页面最近一次额度上报的原始请求。</summary>
    private sealed class RecordingHandler(EnhancementRpcDispatcher inner) : IEnhancementRpcHandler
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        public List<string> Errors { get; } = new();
        public JsonElement? LastQuotaRequest { get; private set; }

        public string Summary => string.Join(", ", _counts.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Key}×{entry.Value}"));

        public async Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct)
        {
            string method = request.TryGetProperty("method", out var name) ? name.GetString() ?? "" : "";
            lock (_counts) _counts[method] = _counts.GetValueOrDefault(method) + 1;
            if (method == "quota.observe") LastQuotaRequest = request.Clone();
            try
            {
                JsonObject? reply = await inner.HandleAsync(request, ct);
                if (reply?["error"] is not null) lock (Errors) Errors.Add($"{method}: {reply["error"]}");
                return reply;
            }
            catch (Exception error)
            {
                lock (Errors) Errors.Add($"{method}: {error.Message}");
                throw;
            }
        }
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
