using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Cdp;
using Core.Enhancement.Injection;
using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

/// <summary>用脚本化的假连接验证宿主的状态机：接入、注入、应答、限速重注入、退避、停止清理。</summary>
public class EnhancementHostTests
{
    private const string HubUrl = "https://127.0.0.1:44300/c/conversation-1";
    private const string InjectionPrefix = "if(location.origin===";
    private const string HealthPrefix = "(()=>{const p=globalThis.__agyPowertools;";
    private const string ReplyPrefix = "globalThis.__agyPowertoolsReceive?.(";

    /// <summary>按表达式开头模拟页面的各种应答，并记录宿主发来的一切。</summary>
    private sealed class ScriptedConnection(string url, string endpoint) : ICdpConnection
    {
        private bool _disposed;

        public string Url { get; } = url;
        public string Endpoint { get; } = endpoint;
        public bool IsConnected => !_disposed;
        public event Action<JsonElement>? EventReceived;
        public event Action? Closed;

        public List<string> Methods { get; } = new();
        public Dictionary<string, JsonNode> Parameters { get; } = new();
        public List<string> Expressions { get; } = new();
        public List<long?> ReplyContextIds { get; } = new();
        public List<string> Replies { get; } = new();
        public string UserAgent { get; set; } = "Mozilla/5.0 (Windows NT 10.0) AppleWebKit/537.36 Chrome/130.0.0.0 Electron/33.0.0 Safari/537.36 Antigravity/2.34.0";
        public bool IsHub { get; set; } = true;
        public string BundleSource { get; set; } = "var Alpha=1;const Beta=React;";
        public JsonObject Health { get; set; } = Healthy();
        public int RemainingHealthTimeouts { get; set; }
        public string SwarmLanguage { get; set; } = "zh-CN";
        public bool SwarmReady { get; set; } = true;

        public int Injections => Expressions.Count(expression => expression.StartsWith(InjectionPrefix, StringComparison.Ordinal));
        public int Disposals => Expressions.Count(expression => expression.StartsWith("globalThis.__agyPowertools?.dispose()", StringComparison.Ordinal));
        public int SwarmApplies => Expressions.Count(expression => expression.StartsWith("globalThis.__agyLocalization?.apply(", StringComparison.Ordinal));

        public static JsonObject Healthy() => new()
        {
            ["sameOrigin"] = true, ["present"] = true, ["healthy"] = true, ["healthyRaw"] = true, ["mounted"] = 1,
            ["conversationId"] = "conversation-1", ["compatibilityError"] = "", ["pending"] = false, ["loading"] = false,
            ["clientVersion"] = "2.34.0",
        };

        public static JsonObject HealthWith(params (string Key, JsonNode? Value)[] overrides)
        {
            var health = Healthy();
            foreach (var (key, value) in overrides) health[key] = value;
            return health;
        }

        public Task<JsonElement> SendAsync(string method, object? parameters = null, CancellationToken ct = default)
        {
            Methods.Add(method);
            if (parameters is not null) Parameters[method] = JsonSerializer.SerializeToNode(parameters, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })!;
            // 宿主应答页面、让页面实例自行清理时走的是 SendAsync("Runtime.evaluate")，这里按表达式归类到 EvaluateAsync 的记录里
            if (method == "Runtime.evaluate" && Parameters[method]["expression"] is JsonNode expression)
            {
                return EvaluateAsync(
                    expression.GetValue<string>(),
                    Parameters[method]["awaitPromise"]?.GetValue<bool>() ?? false,
                    Parameters[method]["returnByValue"]?.GetValue<bool>() ?? false,
                    Parameters[method]["contextId"] is JsonNode contextId ? contextId.GetValue<long>() : null,
                    ct).ContinueWith(task => task.Result.Value ?? default, TaskContinuationOptions.ExecuteSynchronously);
            }
            switch (method)
            {
                case "Page.getFrameTree":
                    return Task.FromResult(TestSupport.Json("""{"frameTree":{"frame":{"id":"main-frame"}}}"""));
                case "Runtime.enable":
                    RaiseContext(7, TargetInfo.UrlOrigin(Url), "main-frame");
                    return Task.FromResult(TestSupport.Json("{}"));
                case "Page.addScriptToEvaluateOnNewDocument":
                    return Task.FromResult(TestSupport.Json("""{"identifier":"script-1"}"""));
                default:
                    return Task.FromResult(TestSupport.Json("{}"));
            }
        }

        public Task<EvaluateResult> EvaluateAsync(
            string expression, bool awaitPromise = false, bool returnByValue = false, long? contextId = null, CancellationToken ct = default)
        {
            Expressions.Add(expression);
            JsonNode? value = null;
            if (expression.StartsWith("(async()=>{const ua=", StringComparison.Ordinal))
            {
                value = new JsonObject { ["ua"] = UserAgent, ["isHub"] = IsHub, ["title"] = "Antigravity" };
            }
            else if (expression.StartsWith("fetch('/main.js'", StringComparison.Ordinal))
            {
                value = new JsonObject { ["status"] = 200, ["source"] = BundleSource, ["headers"] = new JsonObject() };
            }
            else if (expression.StartsWith(HealthPrefix, StringComparison.Ordinal))
            {
                if (RemainingHealthTimeouts > 0)
                {
                    RemainingHealthTimeouts--;
                    throw new CdpException("Runtime.evaluate 超时");
                }
                value = Health.DeepClone();
            }
            else if (expression.StartsWith("({ready:Boolean(globalThis.__agyLocalization)", StringComparison.Ordinal))
            {
                value = new JsonObject { ["ready"] = SwarmReady, ["lang"] = SwarmLanguage };
            }
            else if (expression.StartsWith(ReplyPrefix, StringComparison.Ordinal))
            {
                Replies.Add(expression);
                ReplyContextIds.Add(contextId);
            }

            return Task.FromResult(new EvaluateResult(value is null ? default : JsonSerializer.SerializeToElement(value), null));
        }

        public void RaiseContext(long id, string origin, string frameId, bool isDefault = true) => RaiseEvent(JsonSerializer.SerializeToElement(new
        {
            method = "Runtime.executionContextCreated",
            @params = new { context = new { id, origin, auxData = new { isDefault, frameId } } },
        }));

        public void RaiseBinding(long contextId, string payload, string name = "__agyPowertoolsHost") => RaiseEvent(JsonSerializer.SerializeToElement(new
        {
            method = "Runtime.bindingCalled",
            @params = new { name, executionContextId = contextId, payload },
        }));

        public void RaiseEvent(JsonElement message) => EventReceived?.Invoke(message);

        public void SimulateServerClosing()
        {
            _disposed = true;
            Closed?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            Closed = null;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingRpc(Func<JsonElement, Task<JsonObject?>> handler) : IEnhancementRpcHandler
    {
        public List<JsonElement> Requests { get; } = new();

        public async Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct)
        {
            Requests.Add(request);
            return await handler(request) ?? new JsonObject { ["error"] = "不支持的操作" };
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _directory;
        private readonly string _portFile;
        private readonly Dictionary<string, string> _targetUrls = new(StringComparer.Ordinal);

        public InMemoryEnhancementSettingsStore Settings { get; } = new();
        public List<ScriptedConnection> Connections { get; } = new();
        public List<TargetInfo> Targets { get; set; } = new();
        /// <summary>下一次新建的连接在探测时是否自称 Antigravity 主界面。</summary>
        public bool NextIsHub { get; set; } = true;
        public List<EnhancementStatus> Statuses { get; } = new();
        public List<string> MissingPortReasons { get; } = new();
        public List<string> LostPortReasons { get; } = new();
        public List<(string Method, JsonObject Reply)> Replies { get; } = new();
        public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 0, 0, 0, TimeSpan.Zero);
        public RecordingRpc Rpc { get; }
        public EnhancementHost Host { get; }

        public Harness(Func<JsonElement, Task<JsonObject?>>? rpc = null)
        {
            _directory = TestSupport.NewTempDirectory();
            _portFile = Path.Combine(_directory, "DevToolsActivePort");
            File.WriteAllText(_portFile, "9222\n/devtools/browser/abc\n");
            Rpc = new RecordingRpc(rpc ?? (_ => Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true })));
            Host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = Settings,
                Rpc = Rpc,
                PortFile = _portFile,
                DeclarationCacheDirectory = Path.Combine(_directory, "cache"),
                Connect = (endpoint, _) =>
                {
                    var connection = new ScriptedConnection(_targetUrls.GetValueOrDefault(endpoint) ?? HubUrl, endpoint) { IsHub = NextIsHub };
                    NextIsHub = true;
                    Connections.Add(connection);
                    return Task.FromResult<ICdpConnection>(connection);
                },
                ListTargets = (_, _) =>
                {
                    foreach (var target in Targets) _targetUrls[target.WebSocketDebuggerUrl] = target.Url;
                    return Task.FromResult<IReadOnlyList<TargetInfo>>(Targets.ToList());
                },
                Now = () => Now,
            });
            Host.StatusChanged += Statuses.Add;
            Host.DebugPortMissing += MissingPortReasons.Add;
            Host.DebugPortLostAfterConnect += LostPortReasons.Add;
            Host.Replied += (method, reply) => Replies.Add((method, reply));
        }

        public void DeletePortFile() => File.Delete(_portFile);
        public void RestorePortFile() => File.WriteAllText(_portFile, "9222\n/devtools/browser/abc\n");

        public void Dispose()
        {
            Host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            TestSupport.DeleteDirectory(_directory);
        }
    }

    private static TargetInfo Target(string url, string title = "Antigravity", string type = "page", string? id = null)
    {
        // 同一个页面的 ws 地址只由它的 id 决定：页面内跳转时 id 与 ws 地址都不变，只有 url / 标题会变
        string targetId = id ?? "target-" + url + type;
        return new TargetInfo(targetId, type, title, url, "ws://127.0.0.1:9222/devtools/page/" + targetId);
    }

    private static Harness Create(params TargetInfo[] targets)
    {
        var harness = new Harness();
        harness.Targets = targets.ToList();
        return harness;
    }

    [Fact]
    public async Task Attaches_to_hub_windows_and_injects_the_bundle()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();

        var connection = Assert.Single(harness.Connections);
        Assert.Equal(
            new[] { "Page.getFrameTree", "Runtime.enable", "Runtime.addBinding", "Page.enable", "Page.addScriptToEvaluateOnNewDocument" },
            connection.Methods);
        Assert.Equal("""{"name":"__agyPowertoolsHost"}""", connection.Parameters["Runtime.addBinding"].ToJsonString());
        string injected = Assert.Single(connection.Expressions, expression => expression.StartsWith(InjectionPrefix, StringComparison.Ordinal));
        Assert.Contains("\"composerWorkingBeam\":true", injected);
        Assert.Contains("\"overviewQuota\":true", injected);
        Assert.Contains("\"composerQuotaHalo\":false", injected);
        Assert.Contains("\"autoCheckUpdates\":false", injected);
        Assert.Contains("__agyResolveNativeBindings([\"Alpha\",\"Beta\"])", injected);
        Assert.Equal(injected, connection.Parameters["Page.addScriptToEvaluateOnNewDocument"]["source"]!.GetValue<string>());

        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);
        Assert.Equal("已接入原生输入框", harness.Host.Status.Message);
        Assert.Equal("2.34.0", harness.Host.Status.ClientVersion);
        Assert.Equal(InjectionBundle.Version, harness.Host.Status.ScriptVersion);
    }

    [Fact]
    public async Task Binding_calls_are_dispatched_and_answered_in_the_calling_context()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];

        connection.RaiseBinding(7, """{"id":41,"method":"state","conversationId":"conversation-1","execution":{"x":1}}""");
        await TestSupport.WaitUntilAsync(() => connection.Replies.Count == 1);

        var request = Assert.Single(harness.Rpc.Requests);
        Assert.Equal("state", request.GetProperty("method").GetString());
        Assert.Equal("conversation-1", request.GetProperty("conversationId").GetString());
        Assert.Equal(1, request.GetProperty("execution").GetProperty("x").GetInt32());
        string reply = connection.Replies[0];
        Assert.StartsWith("globalThis.__agyPowertoolsReceive?.(41,{", reply);
        Assert.Contains("\"ok\":true", reply);
        Assert.Equal(7, connection.ReplyContextIds[0]);
        Assert.Equal("state", harness.Replies[0].Method);
    }

    [Fact]
    public async Task Binding_calls_from_foreign_contexts_or_with_bad_payloads_are_ignored()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];
        // 另一个来源、非默认上下文、别的 frame 都不算主窗口上下文
        connection.RaiseContext(8, "https://evil.example", "main-frame");
        connection.RaiseContext(9, TargetInfo.UrlOrigin(HubUrl), "main-frame", isDefault: false);
        connection.RaiseContext(10, TargetInfo.UrlOrigin(HubUrl), "other-frame");
        await Task.Delay(50);

        connection.RaiseBinding(8, """{"id":1,"method":"state"}""");
        connection.RaiseBinding(9, """{"id":2,"method":"state"}""");
        connection.RaiseBinding(10, """{"id":3,"method":"state"}""");
        connection.RaiseBinding(99, """{"id":4,"method":"state"}""");
        connection.RaiseBinding(7, "not json");
        connection.RaiseBinding(7, """{"id":"text","method":"state"}""");
        connection.RaiseBinding(7, """{"id":1.5,"method":"state"}""");
        connection.RaiseBinding(7, """{"method":"state"}""");
        connection.RaiseBinding(7, "{\"id\":5,\"method\":\"state\",\"pad\":\"" + new string('a', 70000) + "\"}");
        connection.RaiseBinding(7, """{"id":6,"method":"state"}""", name: "someOtherBinding");
        connection.RaiseEvent(TestSupport.Json("""{"method":"Runtime.bindingCalled","params":{"name":"__agyPowertoolsHost","executionContextId":7}}"""));
        await Task.Delay(100);

        Assert.Empty(harness.Rpc.Requests);
        Assert.Empty(connection.Replies);
    }

    [Fact]
    public async Task Rpc_failures_become_error_replies_and_unknown_methods_are_rejected()
    {
        using var harness = new Harness(request => request.GetProperty("method").GetString() switch
        {
            "boom" => throw new InvalidOperationException("数据读取失败"),
            "nope" => Task.FromResult<JsonObject?>(null),
            _ => Task.FromResult<JsonObject?>(new JsonObject { ["value"] = 1 }),
        });
        harness.Targets = [Target(HubUrl)];
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];

        connection.RaiseBinding(7, """{"id":1,"method":"boom"}""");
        connection.RaiseBinding(7, """{"id":2,"method":"nope"}""");
        connection.RaiseBinding(7, """{"id":3,"method":"state"}""");
        await TestSupport.WaitUntilAsync(() => connection.Replies.Count == 3);

        // 应答是一段脚本：globalThis.__agyPowertoolsReceive?.(id,{...})
        Assert.Contains(connection.Replies, reply => reply.EndsWith("""(1,{"error":"数据读取失败"})""", StringComparison.Ordinal));
        Assert.Contains(connection.Replies, reply => reply.EndsWith("""(2,{"error":"不支持的操作"})""", StringComparison.Ordinal));
        Assert.Contains(connection.Replies, reply => reply.EndsWith("""(3,{"value":1})""", StringComparison.Ordinal));
        Assert.Equal(3, harness.Replies.Count);
    }

    [Fact]
    public async Task Turning_the_switch_off_rejects_everything_except_settings_and_update_calls()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];
        Assert.NotNull(harness.Settings.SetPatch(TestSupport.Json("""{"enabled":false}"""), out _));

        foreach (var (id, method) in new[] { (1L, "state"), (2L, "dashboard"), (3L, "quota.observe"), (4L, "sessions.search") })
            connection.RaiseBinding(7, $$"""{"id":{{id}},"method":"{{method}}"}""");
        foreach (var (id, method) in new[] { (5L, "settings.get"), (6L, "update.status"), (7L, "update.check") })
            connection.RaiseBinding(7, $$"""{"id":{{id}},"method":"{{method}}"}""");
        await TestSupport.WaitUntilAsync(() => connection.Replies.Count == 7);

        Assert.Equal(3, harness.Rpc.Requests.Count);
        Assert.Equal(4, connection.Replies.Count(reply => reply.Contains("""{"error":"Powertools 已关闭"}""", StringComparison.Ordinal)));
        Assert.Equal(3, connection.Replies.Count(reply => reply.Contains("""{"ok":true}""", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Unhealthy_windows_are_reinjected_but_not_faster_than_the_minimum_interval()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];
        Assert.Equal(1, connection.Injections);

        connection.Health = ScriptedConnection.HealthWith(("healthy", JsonValue.Create(false)), ("healthyRaw", JsonValue.Create(false)), ("mounted", JsonValue.Create(0)));
        harness.Now += TimeSpan.FromSeconds(4);
        await harness.Host.CheckNowAsync();
        Assert.Equal(1, connection.Injections);
        Assert.DoesNotContain(connection.Expressions, expression => expression.StartsWith("globalThis.__agyPowertools?.dispose()", StringComparison.Ordinal));

        harness.Now += TimeSpan.FromSeconds(5);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, connection.Injections);
        Assert.Equal("已恢复原生输入框控件", harness.Host.Status.Message);

        // 页面正在启动脚本或还在加载时不打扰它
        connection.Health["pending"] = true;
        harness.Now += TimeSpan.FromSeconds(30);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, connection.Injections);

        // 脚本已正常工作后不再重注入
        connection.Health = ScriptedConnection.Healthy();
        harness.Now += TimeSpan.FromSeconds(30);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, connection.Injections);
        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);
    }

    [Fact]
    public async Task Binding_failures_back_off_instead_of_retrying_every_poll()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];
        connection.Health = ScriptedConnection.HealthWith(
            ("present", JsonValue.Create(false)),
            ("healthy", JsonValue.Create(false)),
            ("healthyRaw", null),
            ("compatibilityError", JsonValue.Create("Antigravity compatibility: HC; IC")));

        harness.Now += TimeSpan.FromSeconds(4);
        await harness.Host.CheckNowAsync();
        Assert.Equal(1, connection.Injections);
        Assert.Equal(EnhancementConnectionState.Incompatible, harness.Host.Status.State);
        Assert.Contains("HC; IC", harness.Host.Status.CompatibilityError);

        harness.Now += TimeSpan.FromSeconds(5);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, connection.Injections);

        harness.Now += TimeSpan.FromSeconds(4);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, connection.Injections);

        harness.Now += TimeSpan.FromSeconds(13);
        await harness.Host.CheckNowAsync();
        Assert.Equal(3, connection.Injections);

        harness.Now += TimeSpan.FromSeconds(29);
        await harness.Host.CheckNowAsync();
        Assert.Equal(3, connection.Injections);
        harness.Now += TimeSpan.FromSeconds(2);
        await harness.Host.CheckNowAsync();
        Assert.Equal(4, connection.Injections);

        // 用户手动"重新注入"不受退避限制，并从头计数
        harness.Now += TimeSpan.FromSeconds(1);
        await harness.Host.ReinjectAllAsync();
        Assert.Equal(1, connection.Disposals);
        Assert.Equal(5, connection.Injections);
        harness.Now += TimeSpan.FromSeconds(4);
        await harness.Host.CheckNowAsync();
        Assert.Equal(5, connection.Injections);
    }

    [Fact]
    public async Task Pages_that_are_not_the_hub_are_left_alone()
    {
        using var harness = Create(
            Target("https://127.0.0.1:44300/other", "New Tab"),
            Target("https://127.0.0.1:44300/agent", ""));
        await harness.Host.CheckNowAsync();
        Assert.Empty(harness.Connections);
        Assert.Equal(EnhancementConnectionState.WaitingForClient, harness.Host.Status.State);
        Assert.Equal("等待 Antigravity 窗口", harness.Host.Status.Message);

        // 能连上但探测发现不是 Antigravity 主界面：接入后立即断开，不注入
        harness.NextIsHub = false;
        harness.Targets = [Target("https://127.0.0.1:44300/powertools", "")];
        await harness.Host.CheckNowAsync();
        var connection = Assert.Single(harness.Connections);
        Assert.False(connection.IsConnected);
        Assert.Equal(0, connection.Injections);
        Assert.DoesNotContain("Page.addScriptToEvaluateOnNewDocument", connection.Methods);

        // 一旦接入过某个来源，同一个页面跳转到别的路径（目标 id 不变）后仍然认它
        var navigable = Target("https://127.0.0.1:44300/c/abc", "");
        harness.Targets = [navigable];
        await harness.Host.CheckNowAsync();
        connection = harness.Connections[^1];
        Assert.Equal(1, connection.Injections);
        harness.Targets = [navigable with { Url = "https://127.0.0.1:44300/other-page", Title = "Loading" }];
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, harness.Connections.Count);
        Assert.True(connection.IsConnected);
        Assert.Equal(1, connection.Injections);
    }

    [Fact]
    public async Task Missing_port_file_reports_MissingDebugPort_once_per_reason()
    {
        using var harness = Create(Target(HubUrl));
        harness.DeletePortFile();
        await harness.Host.CheckNowAsync();
        Assert.Equal(EnhancementConnectionState.MissingDebugPort, harness.Host.Status.State);
        await harness.Host.CheckNowAsync();
        await harness.Host.CheckNowAsync();
        Assert.Single(harness.MissingPortReasons);
        Assert.Empty(harness.Connections);
    }

    [Fact]
    public async Task Stopping_removes_injected_scripts_and_disposes_page_instances()
    {
        using var harness = Create(Target(HubUrl), Target("plugin://swarm--swarm_board-1/en/index.html", "", "iframe"));
        await harness.Host.CheckNowAsync();
        var hub = harness.Connections.First(connection => connection.Url == HubUrl);
        var swarm = harness.Connections.First(connection => connection.Url != HubUrl);
        Assert.Equal(1, swarm.Expressions.Count(expression => expression.StartsWith("if(/^plugin:", StringComparison.Ordinal)));

        await harness.Host.StopAsync();

        Assert.Equal("script-1", hub.Parameters["Page.removeScriptToEvaluateOnNewDocument"]["identifier"]!.GetValue<string>());
        Assert.Contains(hub.Expressions, expression => expression == "globalThis.__agyPowertools?.dispose()");
        Assert.Contains(swarm.Expressions, expression => expression == "globalThis.__agyLocalization?.dispose()");
        Assert.All(harness.Connections, connection => Assert.False(connection.IsConnected));
        Assert.Equal(0, harness.Host.Status.ConnectedWindows);
    }

    [Fact]
    public async Task Swarm_iframes_follow_language_changes()
    {
        using var harness = Create(Target("plugin://swarm--swarm_board-1/en/index.html", "", "iframe"));
        await harness.Host.CheckNowAsync();
        var swarm = harness.Connections[0];
        Assert.Equal(0, swarm.SwarmApplies);
        Assert.Contains("\"language\":\"zh-CN\"", swarm.Parameters["Page.addScriptToEvaluateOnNewDocument"]["source"]!.GetValue<string>());

        Assert.NotNull(harness.Settings.SetPatch(TestSupport.Json("""{"language":"zh-TW"}"""), out _));
        await harness.Host.CheckNowAsync();
        Assert.Equal(1, swarm.SwarmApplies);
        Assert.Contains(swarm.Expressions, expression => expression == "globalThis.__agyLocalization?.apply(\"zh-TW\",false)");

        swarm.SwarmReady = false;
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, swarm.Expressions.Count(expression => expression.StartsWith("if(/^plugin:", StringComparison.Ordinal)));

        Assert.NotNull(harness.Settings.SetPatch(TestSupport.Json("""{"enabled":false}"""), out _));
        swarm.SwarmReady = true;
        swarm.SwarmLanguage = "zh-TW";
        await harness.Host.CheckNowAsync();
        Assert.Contains(swarm.Expressions, expression => expression == "globalThis.__agyLocalization?.apply(\"en\",false)");
    }

    [Fact]
    public async Task GetHealth_summarizes_every_window()
    {
        using var harness = Create(Target(HubUrl), Target("https://127.0.0.1:44300/c/second", "Antigravity (2)"));
        await harness.Host.CheckNowAsync();
        var second = harness.Connections.First(connection => connection.Url != HubUrl);
        second.Health = ScriptedConnection.HealthWith(("healthy", JsonValue.Create(false)), ("healthyRaw", JsonValue.Create(false)), ("compatibilityError", JsonValue.Create("Antigravity compatibility: B")));

        var health = await harness.Host.GetHealthAsync();

        Assert.True(health.Healthy);
        Assert.Equal("", health.CompatibilityError);
        Assert.Equal("2.34.0", health.ClientVersion);
        Assert.Equal(2, health.Windows.Count);
        Assert.Equal(2, health.PageTargets.Count(page => page.Matched));

        harness.Connections[0].Health = ScriptedConnection.HealthWith(("healthy", JsonValue.Create(false)), ("healthyRaw", JsonValue.Create(false)));
        health = await harness.Host.GetHealthAsync();
        Assert.False(health.Healthy);
        Assert.Equal("Antigravity compatibility: B", health.CompatibilityError);
    }

    [Fact]
    public async Task Closed_connections_are_dropped_and_reattached_on_the_next_poll()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var first = harness.Connections[0];
        first.SimulateServerClosing();
        await Task.Delay(50);
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, harness.Connections.Count);
        Assert.False(first.IsConnected);
        Assert.Equal(1, harness.Connections[1].Injections);
        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);
    }

    [Fact]
    public async Task Window_that_moves_to_another_port_is_reattached()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        Assert.Single(harness.Connections);

        harness.Targets = [Target("https://127.0.0.1:44400/c/conversation-1")];
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, harness.Connections.Count);
        Assert.False(harness.Connections[0].IsConnected);
        Assert.Equal(1, harness.Connections[1].Injections);
        string injected = harness.Connections[1].Expressions.Single(expression => expression.StartsWith(InjectionPrefix, StringComparison.Ordinal));
        Assert.StartsWith("if(location.origin===\"https://127.0.0.1:44400\" &&", injected);
    }

    [Fact]
    public async Task Port_file_removed_after_connect_drops_stale_sessions_and_notifies_once()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);
        Assert.Equal(1, harness.Host.Status.ConnectedWindows);
        Assert.Empty(harness.LostPortReasons);

        // 模拟客户端自动更新自重启：新进程删掉了 DevToolsActivePort，且旧 WebSocket 尚未主动触发 Closed
        harness.DeletePortFile();
        await harness.Host.CheckNowAsync();
        Assert.False(harness.Connections[0].IsConnected);
        Assert.Equal(EnhancementConnectionState.MissingDebugPort, harness.Host.Status.State);
        Assert.Equal(0, harness.Host.Status.ConnectedWindows);
        Assert.Single(harness.LostPortReasons);

        // 后续轮询不应重复触发掉线通知刷屏
        await harness.Host.CheckNowAsync();
        Assert.Single(harness.LostPortReasons);

        // 重启恢复连接后，若下次更新再次丢失端口文件仍能正常提醒一次
        harness.RestorePortFile();
        await harness.Host.CheckNowAsync();
        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);
        harness.DeletePortFile();
        await harness.Host.CheckNowAsync();
        Assert.Equal(2, harness.LostPortReasons.Count);
    }

    [Fact]
    public async Task Single_transient_health_timeout_is_tolerated_before_dropping_connected_session()
    {
        using var harness = Create(Target(HubUrl));
        await harness.Host.CheckNowAsync();
        var connection = harness.Connections[0];
        Assert.True(connection.IsConnected);

        // 第 1 次例行健康探测瞬时超时：保留连接待下轮复检
        connection.RemainingHealthTimeouts = 1;
        await harness.Host.CheckNowAsync();
        Assert.True(connection.IsConnected);
        Assert.Equal(EnhancementConnectionState.Connected, harness.Host.Status.State);

        // 恢复正常一次后计数清零
        await harness.Host.CheckNowAsync();
        Assert.True(connection.IsConnected);

        // 连续 2 次健康探测超时：第 1 次保留、第 2 次断开连接
        connection.RemainingHealthTimeouts = 2;
        await harness.Host.CheckNowAsync();
        Assert.True(connection.IsConnected);
        await harness.Host.CheckNowAsync();
        Assert.False(connection.IsConnected);
        Assert.Equal("Runtime.evaluate 超时", harness.Host.Status.Message);
    }
}
