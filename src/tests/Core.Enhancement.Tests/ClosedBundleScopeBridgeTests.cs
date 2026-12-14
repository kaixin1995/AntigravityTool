using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement;
using Core.Enhancement.Cdp;
using Core.Enhancement.Injection;
using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

/// <summary>验证 Antigravity 2.39.0+ 外层闭包作用域桥接器及 EnhancementHost 的宿主级拦截。</summary>
public class ClosedBundleScopeBridgeTests
{
    private sealed class FakeScopeCdpConnection : ICdpConnection
    {
        private bool _disposed;
        private TaskCompletionSource<bool>? _probeResumeTcs;

        public string Endpoint { get; } = "ws://127.0.0.1:9222/devtools/page/scope-1";
        public bool IsConnected => !_disposed;
        public event Action<JsonElement>? EventReceived;
        public event Action? Closed { add { } remove { } }

        public bool PauseOnProbe { get; set; } = true;
        public bool FailFirstClosureScopeSetVar { get; set; }
        public TaskCompletionSource<bool>? HoldCallFrameEvalTcs { get; set; }
        public TaskCompletionSource<bool>? CallFrameEvalStartedTcs { get; set; }
        public int HealthEvaluateCount => Volatile.Read(ref _healthEvaluateCount);
        private int _healthEvaluateCount;
        public ConcurrentQueue<string> Methods { get; } = new();
        public ConcurrentQueue<string> CallFrameExpressions { get; } = new();
        public ConcurrentQueue<(int ScopeNumber, string VariableName, string ObjectId)> BoundVariables { get; } = new();
        public ConcurrentQueue<string> CallFunctionOnDeclarations { get; } = new();
        public ConcurrentQueue<string> HostReplies { get; } = new();
        public string BundleSource { get; set; } = "function HC(){}var IC=1;";
        public string Origin { get; set; } = "https://127.0.0.1:44300";

        public async Task<JsonElement> SendAsync(string method, object? parameters = null, CancellationToken ct = default)
        {
            Methods.Enqueue(method);
            JsonObject paramObj = parameters switch
            {
                JsonObject obj => obj,
                null => new JsonObject(),
                _ => JsonSerializer.SerializeToNode(parameters) as JsonObject ?? new JsonObject(),
            };

            switch (method)
            {
                case "Page.getFrameTree":
                    return TestSupport.Json("""{"frameTree":{"frame":{"id":"main-frame"}}}""");

                case "Runtime.enable":
                    RaiseEvent(JsonSerializer.SerializeToElement(new
                    {
                        method = "Runtime.executionContextCreated",
                        @params = new { context = new { id = 7, origin = Origin, auxData = new { isDefault = true, frameId = "main-frame" } } },
                    }));
                    return TestSupport.Json("{}");

                case "Page.addScriptToEvaluateOnNewDocument":
                    return TestSupport.Json("""{"identifier":"script-1"}""");

                case "Runtime.evaluate":
                {
                    string expr = paramObj["expression"]?.GetValue<string>() ?? "";
                    if (expr.StartsWith("globalThis.__agyPowertoolsReceive?.(", StringComparison.Ordinal))
                    {
                        HostReplies.Enqueue(expr);
                        return TestSupport.Json("{}");
                    }
                    if (expr.Contains("typeof globalThis.createFileRoute === \"function\" ? globalThis.createFileRoute : null", StringComparison.Ordinal))
                        return TestSupport.Json("""{"result":{"type":"function","objectId":"fn-cfr"}}""");

                    if (expr.Contains("globalThis.__TSR_ROUTER__", StringComparison.Ordinal))
                        return TestSupport.Json("""{"result":{"type":"function","objectId":"anchor-1"}}""");

                    if (expr.Contains("globalThis.__agyScopeExports = Object.create(null)", StringComparison.Ordinal))
                        return TestSupport.Json("""{"result":{"type":"object","objectId":"target-1"}}""");

                    if (expr.Contains("globalThis.__agyScopeTrampolines ||", StringComparison.Ordinal))
                        return TestSupport.Json("""{"result":{"type":"object","value":{"toInstall":["sjc","Yyc"],"reused":["lHc"]}}}""");

                    if (expr.StartsWith("globalThis.__agyScopeTrampolines[", StringComparison.Ordinal))
                    {
                        string varName = expr.Contains("sjc", StringComparison.Ordinal) ? "sjc" : "Yyc";
                        return JsonSerializer.SerializeToElement(new { result = new { type = "function", objectId = "tramp-" + varName } });
                    }

                    if (expr.StartsWith("globalThis.createFileRoute(", StringComparison.Ordinal))
                    {
                        if (PauseOnProbe)
                        {
                            var resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            _probeResumeTcs = resumeTcs;
                            _ = Task.Run(() => RaiseEvent(TestSupport.Json("""
                                {
                                  "method": "Debugger.paused",
                                  "params": {
                                    "hitBreakpoints": ["bp-1"],
                                    "callFrames": [
                                      {
                                        "callFrameId": "frame-0",
                                        "location": { "scriptId": "42", "lineNumber": 1, "columnNumber": 10 },
                                        "scopeChain": [
                                          { "type": "local" },
                                          { "type": "closure" },
                                          { "type": "closure" }
                                        ]
                                      }
                                    ]
                                  }
                                }
                                """)));
                            await resumeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                        }
                        return TestSupport.Json("""{"result":{"type":"function"}}""");
                    }

                    return TestSupport.Json("""{"result":{"type":"undefined"}}""");
                }

                case "Runtime.getProperties":
                {
                    string objectId = paramObj["objectId"]?.GetValue<string>() ?? "";
                    return objectId switch
                    {
                        "fn-cfr" => TestSupport.Json("""
                            {
                              "result": [],
                              "internalProperties": [
                                { "name": "[[FunctionLocation]]", "value": { "type": "object", "value": { "scriptId": "42", "lineNumber": 1, "columnNumber": 10 } } }
                              ]
                            }
                            """),
                        "anchor-1" => TestSupport.Json("""
                            {
                              "result": [],
                              "internalProperties": [
                                { "name": "[[Scopes]]", "value": { "type": "object", "objectId": "scopes-1" } }
                              ]
                            }
                            """),
                        "scopes-1" => TestSupport.Json("""
                            {
                              "result": [
                                { "name": "0", "value": { "type": "object", "subtype": "internal#scope", "description": "Closure (bundle)", "objectId": "closure-1" } },
                                { "name": "1", "value": { "type": "object", "subtype": "internal#scope", "description": "Global", "objectId": "global-1" } }
                              ]
                            }
                            """),
                        "closure-1" => TestSupport.Json("""
                            {
                              "result": [
                                { "name": "HC", "value": { "type": "function", "objectId": "obj-hc" } },
                                { "name": "PbSchemas", "value": { "type": "object", "objectId": "obj-pb" } },
                                { "name": "ArrSkip", "value": { "type": "object", "subtype": "array", "objectId": "obj-arr" } },
                                { "name": "__agySkip", "value": { "type": "function", "objectId": "obj-skip" } }
                              ]
                            }
                            """),
                        _ => TestSupport.Json("""{"result":[]}"""),
                    };
                }

                case "Debugger.setBreakpoint":
                    return TestSupport.Json("""{"breakpointId":"bp-1"}""");

                case "Debugger.evaluateOnCallFrame":
                {
                    string expr = paramObj["expression"]?.GetValue<string>() ?? "";
                    CallFrameExpressions.Enqueue(expr);
                    CallFrameEvalStartedTcs?.TrySetResult(true);
                    if (HoldCallFrameEvalTcs is { } hold)
                        await hold.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    return TestSupport.Json("""{"result":{"type":"number","value":5}}""");
                }

                case "Debugger.setVariableValue":
                {
                    int scopeNumber = paramObj["scopeNumber"]!.GetValue<int>();
                    string varName = paramObj["variableName"]!.GetValue<string>();
                    string objId = paramObj["newValue"]!["objectId"]!.GetValue<string>();
                    if (FailFirstClosureScopeSetVar && varName == "Yyc" && scopeNumber == 1)
                        throw new CdpException("Could not find variable in scope");
                    BoundVariables.Enqueue((scopeNumber, varName, objId));
                    return TestSupport.Json("{}");
                }

                case "Debugger.resume":
                    _probeResumeTcs?.TrySetResult(true);
                    return TestSupport.Json("{}");

                case "Runtime.callFunctionOn":
                    CallFunctionOnDeclarations.Enqueue(paramObj["functionDeclaration"]?.GetValue<string>() ?? "");
                    return TestSupport.Json("{}");

                default:
                    return TestSupport.Json("{}");
            }
        }

        public Task<EvaluateResult> EvaluateAsync(string expression, bool awaitPromise = false, bool returnByValue = false, long? contextId = null, CancellationToken ct = default)
        {
            if (expression.StartsWith("(async()=>{const ua=", StringComparison.Ordinal))
            {
                return Task.FromResult(new EvaluateResult(TestSupport.Json("""{"ua":"Mozilla/5.0 Antigravity/2.39.0 Chrome/134.0.0.0","isHub":true,"title":"Antigravity"}"""), null));
            }
            if (expression.StartsWith("fetch('/main.js'", StringComparison.Ordinal))
            {
                return Task.FromResult(new EvaluateResult(JsonSerializer.SerializeToElement(new { status = 200, source = BundleSource, headers = new { } }), null));
            }
            if (expression.StartsWith("(()=>{const p=globalThis.__agyPowertools;", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _healthEvaluateCount);
                return Task.FromResult(new EvaluateResult(TestSupport.Json("""{"sameOrigin":true,"present":true,"healthy":true,"healthyRaw":true,"mounted":1,"conversationId":"","compatibilityError":"","pending":false,"loading":false,"clientVersion":"2.39.0"}"""), null));
            }
            return Task.FromResult(new EvaluateResult(null, null));
        }

        public void RaiseBinding(long contextId, string payload) => RaiseEvent(JsonSerializer.SerializeToElement(new
        {
            method = "Runtime.bindingCalled",
            @params = new { name = "__agyPowertoolsHost", executionContextId = contextId, payload },
        }));

        public void RaiseEvent(JsonElement ev) => EventReceived?.Invoke(ev);

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            _probeResumeTcs?.TrySetResult(false);
            HoldCallFrameEvalTcs?.TrySetResult(false);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingRpc : IEnhancementRpcHandler
    {
        public List<JsonElement> Requests { get; } = new();

        public Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true });
        }
    }

    [Fact]
    public async Task ExportClosedBundleScope_uses_callFrame_fast_path_and_cleans_up_debugger()
    {
        var cdp = new FakeScopeCdpConnection { PauseOnProbe = true };
        var declared = new[] { "HC", "IC", "return", "__agyInternal", "JC", "KC", "GC", "HC" };

        JsonObject result = await ClosedBundleScopeBridge.ExportClosedBundleScopeAsync(cdp, declared, contextId: 7, batchSize: 2);

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal(5, result["exported"]!.GetValue<int>());
        Assert.Equal("callFrame", result["mode"]!.GetValue<string>());
        // 5 个有效唯一标识符，每批 2 个 -> 3 批，且每批使用 typeof 零异常守卫避免触发海量 ReferenceError
        Assert.Equal(3, cdp.CallFrameExpressions.Count);
        Assert.All(cdp.CallFrameExpressions, expr => Assert.Contains("typeof ", expr, StringComparison.Ordinal));
        Assert.Contains(cdp.CallFrameExpressions, expr => expr.Contains("typeof HC!=='undefined'", StringComparison.Ordinal));
        Assert.DoesNotContain(cdp.CallFrameExpressions, expr => expr.Contains("\"return\"", StringComparison.Ordinal) || expr.Contains("__agyInternal", StringComparison.Ordinal));

        var methodsList = cdp.Methods.ToList();
        int removeIdx = methodsList.IndexOf("Debugger.removeBreakpoint");
        int resumeIdx = methodsList.IndexOf("Debugger.resume");
        int disableIdx = methodsList.IndexOf("Debugger.disable");
        int releaseIdx = methodsList.IndexOf("Runtime.releaseObjectGroup");
        Assert.True(removeIdx >= 0 && resumeIdx > removeIdx && disableIdx > resumeIdx && releaseIdx > disableIdx);
    }

    [Fact]
    public async Task ExportClosedBundleScope_falls_back_to_closure_scopes_when_pause_times_out()
    {
        var cdp = new FakeScopeCdpConnection { PauseOnProbe = false };

        JsonObject result = await ClosedBundleScopeBridge.ExportClosedBundleScopeAsync(
            cdp,
            new[] { "HC", "IC" },
            contextId: 7,
            pauseTimeout: TimeSpan.FromMilliseconds(120));

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal(2, result["exported"]!.GetValue<int>());
        Assert.Equal(1, result["scopes"]!.GetValue<int>());
        Assert.Equal("scopes", result["mode"]!.GetValue<string>());
        Assert.Contains("Debugger.removeBreakpoint", cdp.Methods);
        Assert.Contains("Debugger.resume", cdp.Methods);
        Assert.Contains("Debugger.disable", cdp.Methods);
        string decl = Assert.Single(cdp.CallFunctionOnDeclarations);
        Assert.Contains("\"HC\"", decl);
        Assert.Contains("\"PbSchemas\"", decl);
        Assert.DoesNotContain("ArrSkip", decl);
        Assert.DoesNotContain("__agySkip", decl);
    }

    [Fact]
    public async Task InstallClosedBundleHooks_binds_trampolines_via_setVariableValue()
    {
        var cdp = new FakeScopeCdpConnection { PauseOnProbe = true, FailFirstClosureScopeSetVar = true };

        JsonObject result = await ClosedBundleScopeBridge.InstallClosedBundleHooksAsync(
            cdp,
            new[] { "sjc", "Yyc", "lHc", "class" },
            contextId: 7);

        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal(["sjc", "Yyc"], result["hooked"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(["lHc"], result["reused"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Empty(result["failed"]!.AsArray());
        Assert.Contains((1, "sjc", "tramp-sjc"), cdp.BoundVariables);
        Assert.Contains((2, "Yyc", "tramp-Yyc"), cdp.BoundVariables);
        Assert.Contains("Debugger.removeBreakpoint", cdp.Methods);
        Assert.Contains("Debugger.resume", cdp.Methods);
        Assert.Contains("Debugger.disable", cdp.Methods);
    }

    [Fact]
    public async Task EnhancementHost_handles_bridgeScope_and_installScopeHooks_intrinsically_even_when_disabled()
    {
        string root = TestSupport.NewTempDirectory();
        try
        {
            string portFile = Path.Combine(root, "DevToolsActivePort");
            File.WriteAllText(portFile, "9222\n/devtools/browser/test\n");

            var settings = new InMemoryEnhancementSettingsStore();
            Assert.NotNull(settings.SetPatch(TestSupport.Json("""{"enabled":false}"""), out _));
            var rpc = new RecordingRpc();
            var cdp = new FakeScopeCdpConnection { PauseOnProbe = true };

            await using var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = settings,
                Rpc = rpc,
                PortFile = portFile,
                DeclarationCacheDirectory = Path.Combine(root, "cache"),
                Connect = (_, _) => Task.FromResult<ICdpConnection>(cdp),
                ListTargets = (_, _) => Task.FromResult<IReadOnlyList<TargetInfo>>(
                    [new TargetInfo("page-1", "page", "Antigravity", "https://127.0.0.1:44300/c/1", cdp.Endpoint)]),
            });

            var logs = new ConcurrentQueue<string>();
            void OnLog(Core.Common.Logging.AppLogEntry entry) => logs.Enqueue($"[{entry.Level}] {entry.Message}");
            Core.Common.Logging.AppLog.EntryAdded += OnLog;
            try
            {
                await host.CheckNowAsync();
                Assert.True(
                    host.Status.State == EnhancementConnectionState.Connected,
                    $"宿主未连接：state={host.Status.State}, msg={host.Status.Message}, methods=[{string.Join(",", cdp.Methods)}]");

                cdp.RaiseBinding(7, """{"id":-101,"method":"native.bridgeScope"}""");
                cdp.RaiseBinding(7, """{"id":-102,"method":"native.installScopeHooks","names":["sjc","Yyc"]}""");

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (cdp.HostReplies.Count < 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(20);
                Assert.True(
                    cdp.HostReplies.Count == 2,
                    $"仅收到 {cdp.HostReplies.Count} 条回复：{string.Join(" | ", cdp.HostReplies)}；logs=[{string.Join(" ; ", logs)}]");
            }
            finally
            {
                Core.Common.Logging.AppLog.EntryAdded -= OnLog;
            }

            Assert.Empty(rpc.Requests);
            Assert.Contains(cdp.HostReplies, reply => reply.StartsWith("globalThis.__agyPowertoolsReceive?.(-101,{", StringComparison.Ordinal) && reply.Contains("\"ok\":true", StringComparison.Ordinal) && reply.Contains("\"mode\":\"callFrame\"", StringComparison.Ordinal));
            Assert.Contains(cdp.HostReplies, reply => reply.StartsWith("globalThis.__agyPowertoolsReceive?.(-102,{", StringComparison.Ordinal) && reply.Contains("\"ok\":true", StringComparison.Ordinal) && reply.Contains("\"sjc\"", StringComparison.Ordinal));
        }
        finally
        {
            TestSupport.DeleteDirectory(root);
        }
    }

    [Fact]
    public async Task EnhancementHost_attaches_http_loopback_hub_and_skips_health_check_while_scope_bridge_paused()
    {
        string root = TestSupport.NewTempDirectory();
        try
        {
            string portFile = Path.Combine(root, "DevToolsActivePort");
            File.WriteAllText(portFile, "9222\n/devtools/browser/test\n");

            var settings = new InMemoryEnhancementSettingsStore();
            var rpc = new RecordingRpc();
            var evalStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseEval = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cdp = new FakeScopeCdpConnection
            {
                Origin = "http://127.0.0.1:51234",
                PauseOnProbe = true,
                CallFrameEvalStartedTcs = evalStarted,
                HoldCallFrameEvalTcs = releaseEval,
            };

            TargetInfo[] currentTargets =
            [
                new TargetInfo("page-http-1", "page", "Antigravity", "http://127.0.0.1:51234/", cdp.Endpoint),
            ];

            await using var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = settings,
                Rpc = rpc,
                PortFile = portFile,
                DeclarationCacheDirectory = Path.Combine(root, "cache"),
                Connect = (_, _) => Task.FromResult<ICdpConnection>(cdp),
                ListTargets = (_, _) => Task.FromResult<IReadOnlyList<TargetInfo>>(currentTargets),
            });

            // 1. 首次轮询识别并接入 2.40.0 回环 http://127.0.0.1 主窗口
            await host.CheckNowAsync();
            Assert.Equal(EnhancementConnectionState.Connected, host.Status.State);
            Assert.Equal(1, host.Status.ConnectedWindows);

            // 2. 页面在同源 http://127.0.0.1 内部跳转到非标准标题路由时仍保持挂载并正常健康检查
            currentTargets =
            [
                new TargetInfo("page-http-1", "page", "Loading", "http://127.0.0.1:51234/other", cdp.Endpoint),
            ];
            await host.CheckNowAsync();
            Assert.Equal(EnhancementConnectionState.Connected, host.Status.State);
            Assert.Equal(1, cdp.HealthEvaluateCount);

            // 3. 触发闭包桥接并在断点评估中挂起：期间执行 CheckNowAsync 必须跳过健康轮询且不掐断连接
            cdp.RaiseBinding(7, """{"id":-201,"method":"native.bridgeScope"}""");
            await evalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await host.CheckNowAsync();
            Assert.Equal(1, cdp.HealthEvaluateCount);
            Assert.True(cdp.IsConnected);
            Assert.Equal(EnhancementConnectionState.Connected, host.Status.State);

            // 4. 放行断点后桥接完成并返回成功结果
            releaseEval.TrySetResult(true);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (cdp.HostReplies.IsEmpty && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.Contains(cdp.HostReplies, reply =>
                reply.StartsWith("globalThis.__agyPowertoolsReceive?.(-201,{", StringComparison.Ordinal)
                && reply.Contains("\"ok\":true", StringComparison.Ordinal));
        }
        finally
        {
            TestSupport.DeleteDirectory(root);
        }
    }
}
