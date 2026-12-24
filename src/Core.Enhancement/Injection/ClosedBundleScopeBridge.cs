using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Enhancement.Cdp;

namespace Core.Enhancement.Injection;

/// <summary>
/// Antigravity 2.39.0+ 外层 Closure-Compiler IIFE 闭包作用域桥接器（移植上游 native-scope-bridge.mjs）：
/// 通过 CDP 一次性断点暂停在 <c>globalThis.createFileRoute</c>（失败时回退 <c>[[Scopes]]</c>），
/// 将闭包内声明的内部组件与 Protobuf Schema 导出到 <c>globalThis.__agyScopeExports</c>，
/// 并支持通过 <c>Debugger.setVariableValue</c> 为需要劫持的闭包函数安装跳板。
/// </summary>
public static class ClosedBundleScopeBridge
{
    public const int DefaultBatchSize = 5000;
    public const int DefaultChunkSize = 500;
    public static readonly TimeSpan DefaultPauseTimeout = TimeSpan.FromMilliseconds(2500);

    private static readonly Regex ValidIdentifierPattern = new("^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled);

    private static readonly HashSet<string> ReservedIdentifiers = new(StringComparer.Ordinal)
    {
        "await", "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete",
        "do", "else", "enum", "export", "extends", "false", "finally", "for", "function", "if",
        "implements", "import", "in", "instanceof", "interface", "let", "new", "null", "package",
        "private", "protected", "public", "return", "static", "super", "switch", "this", "throw",
        "true", "try", "typeof", "var", "void", "while", "with", "yield", "arguments", "eval",
    };

    private static readonly HashSet<string> SkipObjectSubtypes = new(StringComparer.Ordinal)
    {
        "null", "node", "array", "regexp", "date", "map", "set", "weakmap", "weakset", "error", "proxy",
        "promise", "typedarray", "arraybuffer", "dataview", "webassemblymemory", "wasmvalue",
    };

    private const string AnchorExpression = """
        (() => {
          if (typeof globalThis.createFileRoute === 'function') return globalThis.createFileRoute;
          if (typeof globalThis.createLazyFileRoute === 'function') return globalThis.createLazyFileRoute;
          const router = globalThis.__TSR_ROUTER__;
          if (typeof router?.options?.routeTree?.options?.component === 'function') return router.options.routeTree.options.component;
          const root = typeof document !== 'undefined' ? document.getElementById('root') : null;
          if (root) {
            const key = Object.keys(root).find(k => k.startsWith('__reactContainer$') || k.startsWith('__reactFiber$'));
            let node = key ? root[key]?.current || root[key] : null;
            for (let i = 0; i < 64 && node; i += 1) {
              if (typeof node.elementType === 'function') return node.elementType;
              node = node.child || node.sibling;
            }
          }
          return null;
        })()
        """;

    private sealed record PauseResult<T>(bool Ok, string Reason, T? Value);

    /// <summary>过滤并去重合法且非保留字的 JS 标识符（排除内部 __agy 前缀）。</summary>
    public static List<string> SanitizeDeclaredNames(IReadOnlyList<string>? declaredNames)
    {
        var unique = new List<string>();
        if (declaredNames is null || declaredNames.Count == 0) return unique;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? raw in declaredNames)
        {
            if (string.IsNullOrEmpty(raw) || seen.Contains(raw)) continue;
            if (!ValidIdentifierPattern.IsMatch(raw) || ReservedIdentifiers.Contains(raw) || raw.StartsWith("__agy", StringComparison.Ordinal))
                continue;
            seen.Add(raw);
            unique.Add(raw);
        }
        return unique;
    }

    /// <summary>
    /// 导出闭包内声明的符号到 <c>globalThis.__agyScopeExports</c>：
    /// 优先通过一次性断点 <c>Debugger.evaluateOnCallFrame</c> 分批求值（零大帧传输），
    /// 若不可用或未导出任何项则回退到 <c>Runtime.getProperties([[Scopes]])</c>。
    /// </summary>
    public static async Task<JsonObject> ExportClosedBundleScopeAsync(
        ICdpConnection client,
        IReadOnlyList<string>? declaredNames,
        long? contextId = null,
        int batchSize = DefaultBatchSize,
        int chunkSize = DefaultChunkSize,
        TimeSpan? pauseTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        TimeSpan effectiveTimeout = pauseTimeout is { TotalMilliseconds: >= 50 } t ? t : DefaultPauseTimeout;
        var names = SanitizeDeclaredNames(declaredNames);

        if (names.Count > 0)
        {
            JsonObject fast = await ExportScopeViaCallFrameAsync(client, names, contextId, batchSize, effectiveTimeout, ct).ConfigureAwait(false);
            if (fast["ok"]?.GetValue<bool>() == true && (fast["exported"]?.GetValue<int>() ?? 0) > 0)
                return fast;
        }

        return await ExportScopeViaScopesFallbackAsync(client, contextId, chunkSize, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 为闭包内需要覆写的函数（如 resolve、segment、menu、sidebarItems）安装跳板，
    /// 并在一次性断点暂停帧中通过 <c>Debugger.setVariableValue</c>（失败则回退求值赋值）写回闭包变量。
    /// </summary>
    public static async Task<JsonObject> InstallClosedBundleHooksAsync(
        ICdpConnection client,
        IReadOnlyList<string>? rawNames,
        long? contextId = null,
        TimeSpan? pauseTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var names = SanitizeDeclaredNames(rawNames);
        if (names.Count == 0)
        {
            return new JsonObject
            {
                ["ok"] = true,
                ["hooked"] = new JsonArray(),
                ["reused"] = new JsonArray(),
            };
        }

        TimeSpan effectiveTimeout = pauseTimeout is { TotalMilliseconds: >= 50 } t ? t : DefaultPauseTimeout;
        string objectGroup = $"__agy_scope_hook_{Guid.NewGuid():N}";
        try
        {
            string namesJson = JsonSerializer.Serialize(names, InjectionBundle.Json);
            string prepExpr = $$"""
                (() => {
                  const names = {{namesJson}};
                  const exportsObj = globalThis.__agyScopeExports;
                  const origs = globalThis.__agyScopeOriginals || (globalThis.__agyScopeOriginals = Object.create(null));
                  const hooks = globalThis.__agyScopeHooks || (globalThis.__agyScopeHooks = Object.create(null));
                  const tramps = globalThis.__agyScopeTrampolines || (globalThis.__agyScopeTrampolines = Object.create(null));
                  const toInstall = [];
                  const reused = [];
                  for (const name of names) {
                    if (Object.hasOwn(tramps, name) && typeof origs[name] === 'function') {
                      hooks[name] = origs[name];
                      reused.push(name);
                      continue;
                    }
                    const fn = (exportsObj && Object.hasOwn(exportsObj, name) && typeof exportsObj[name] === 'function')
                      ? exportsObj[name]
                      : (typeof globalThis[name] === 'function' ? globalThis[name] : undefined);
                    if (typeof fn !== 'function') continue;
                    origs[name] = fn;
                    hooks[name] = fn;
                    tramps[name] = function(...args) {
                      const active = hooks[name];
                      return (typeof active === 'function' ? active : fn).apply(this, args);
                    };
                    toInstall.push(name);
                  }
                  return { toInstall, reused };
                })()
                """;

            JsonElement prep = await client.SendAsync(
                "Runtime.evaluate",
                EvalParams(prepExpr, contextId, returnByValue: true, silent: true),
                ct).ConfigureAwait(false);

            List<string> toInstall = ReadStringArray(prep, "result", "value", "toInstall");
            List<string> reused = ReadStringArray(prep, "result", "value", "reused");
            if (toInstall.Count == 0)
            {
                return new JsonObject
                {
                    ["ok"] = true,
                    ["hooked"] = new JsonArray(),
                    ["reused"] = ToJsonArray(reused),
                };
            }

            // 暂停前预先取得所有跳板函数的 remote objectId
            var trampEntries = new List<(string Name, string ObjectId)>();
            foreach (string name in toInstall)
            {
                JsonElement trRes = await client.SendAsync(
                    "Runtime.evaluate",
                    EvalParams($"globalThis.__agyScopeTrampolines[{InjectionBundle.Quote(name)}]", contextId, returnByValue: false, silent: true, objectGroup: objectGroup),
                    ct).ConfigureAwait(false);
                string? objectId = ReadNestedString(trRes, "result", "objectId");
                if (!string.IsNullOrEmpty(objectId)) trampEntries.Add((name, objectId));
            }

            if (trampEntries.Count == 0)
            {
                await RollbackFailedHooksAsync(client, toInstall, contextId).ConfigureAwait(false);
                return new JsonObject
                {
                    ["ok"] = false,
                    ["hooked"] = new JsonArray(),
                    ["reused"] = ToJsonArray(reused),
                    ["reason"] = "trampolines_missing",
                };
            }

            var hooked = new List<string>();
            PauseResult<bool> paused = await WithCreateFileRoutePauseAsync(
                client,
                contextId,
                "/__agy_scope_hook_probe",
                effectiveTimeout,
                async (topFrame, innerCt) =>
                {
                    string callFrameId = ReadString(topFrame, "callFrameId");
                    var closureIndices = new List<int>();
                    if (topFrame.TryGetProperty("scopeChain", out var chain) && chain.ValueKind == JsonValueKind.Array)
                    {
                        int idx = 0;
                        foreach (JsonElement scope in chain.EnumerateArray())
                        {
                            if (ReadString(scope, "type") == "closure") closureIndices.Add(idx);
                            idx++;
                        }
                    }

                    foreach (var (name, objectId) in trampEntries)
                    {
                        bool bound = false;
                        foreach (int scopeNumber in closureIndices)
                        {
                            try
                            {
                                await client.SendAsync("Debugger.setVariableValue", new JsonObject
                                {
                                    ["scopeNumber"] = scopeNumber,
                                    ["variableName"] = name,
                                    ["newValue"] = new JsonObject { ["objectId"] = objectId },
                                    ["callFrameId"] = callFrameId,
                                }, innerCt).ConfigureAwait(false);
                                bound = true;
                                break;
                            }
                            catch (CdpException)
                            {
                                // 该层闭包里不含此变量，继续尝试下一层闭包
                            }
                        }

                        if (!bound)
                        {
                            try
                            {
                                string quoted = InjectionBundle.Quote(name);
                                JsonElement assignRes = await client.SendAsync("Debugger.evaluateOnCallFrame", new JsonObject
                                {
                                    ["callFrameId"] = callFrameId,
                                    ["expression"] = $"(()=>{{{name}=globalThis.__agyScopeTrampolines[{quoted}];return {name}===globalThis.__agyScopeTrampolines[{quoted}];}})()",
                                    ["returnByValue"] = true,
                                    ["silent"] = true,
                                }, innerCt).ConfigureAwait(false);
                                if (ReadNestedBool(assignRes, "result", "value")) bound = true;
                            }
                            catch (CdpException)
                            {
                                // 交由后续回滚清理
                            }
                        }

                        if (bound) hooked.Add(name);
                    }

                    return true;
                },
                ct).ConfigureAwait(false);

            var hookedSet = new HashSet<string>(hooked, StringComparer.Ordinal);
            var notHooked = toInstall.Where(name => !hookedSet.Contains(name)).ToList();
            if (notHooked.Count > 0)
            {
                await RollbackFailedHooksAsync(client, notHooked, contextId).ConfigureAwait(false);
            }

            if (!paused.Ok && hooked.Count == 0)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["hooked"] = new JsonArray(),
                    ["reused"] = ToJsonArray(reused),
                    ["failed"] = ToJsonArray(notHooked),
                    ["reason"] = paused.Reason,
                };
            }

            return new JsonObject
            {
                ["ok"] = hooked.Count > 0 || reused.Count > 0,
                ["hooked"] = ToJsonArray(hooked),
                ["reused"] = ToJsonArray(reused),
                ["failed"] = ToJsonArray(notHooked),
            };
        }
        finally
        {
            await ReleaseObjectGroupQuietlyAsync(client, objectGroup).ConfigureAwait(false);
        }
    }

    private static async Task<JsonObject> ExportScopeViaCallFrameAsync(
        ICdpConnection client,
        List<string> names,
        long? contextId,
        int batchSize,
        TimeSpan pauseTimeout,
        CancellationToken ct)
    {
        int step = batchSize > 0 ? batchSize : DefaultBatchSize;
        PauseResult<int> paused = await WithCreateFileRoutePauseAsync(
            client,
            contextId,
            "/__agy_scope_export_probe",
            pauseTimeout,
            async (topFrame, innerCt) =>
            {
                string callFrameId = ReadString(topFrame, "callFrameId");
                int exported = 0;
                for (int i = 0; i < names.Count; i += step)
                {
                    int count = Math.Min(step, names.Count - i);
                    var sb = new StringBuilder(count * 64 + 256);
                    sb.Append("(()=>{");
                    sb.Append(i == 0
                        ? "const __agy_o=globalThis.__agyScopeExports=Object.create(null);"
                        : "const __agy_o=globalThis.__agyScopeExports||(globalThis.__agyScopeExports=Object.create(null));");
                    sb.Append("const __agy_s=(__agy_k,__agy_v)=>{if(__agy_v&&__agy_v!==globalThis&&__agy_v!==globalThis[__agy_k]&&(typeof __agy_v==='function'||(typeof __agy_v==='object'&&!Array.isArray(__agy_v))))__agy_o[__agy_k]=__agy_v;};");
                    for (int j = 0; j < count; j++)
                    {
                        string name = names[i + j];
                        sb.Append("try{if(typeof ").Append(name).Append("!=='undefined')__agy_s(").Append(InjectionBundle.Quote(name)).Append(',').Append(name).Append(")}catch{}");
                    }
                    sb.Append("return Object.keys(__agy_o).length;})()");

                    JsonElement res = await client.SendAsync("Debugger.evaluateOnCallFrame", new JsonObject
                    {
                        ["callFrameId"] = callFrameId,
                        ["expression"] = sb.ToString(),
                        ["returnByValue"] = true,
                        ["silent"] = true,
                    }, innerCt).ConfigureAwait(false);

                    if (res.ValueKind == JsonValueKind.Object && res.TryGetProperty("exceptionDetails", out var details) && details.ValueKind == JsonValueKind.Object)
                        throw new InvalidOperationException(ReadString(details, "text") is { Length: > 0 } text ? text : "evaluateOnCallFrame failed");

                    if (TryReadNestedInt(res, out int currentCount, "result", "value"))
                        exported = currentCount;
                }
                return exported;
            },
            ct).ConfigureAwait(false);

        if (!paused.Ok)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["exported"] = 0,
                ["reason"] = paused.Reason,
            };
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["exported"] = paused.Value,
            ["mode"] = "callFrame",
        };
    }

    private static async Task<JsonObject> ExportScopeViaScopesFallbackAsync(
        ICdpConnection client,
        long? contextId,
        int chunkSize,
        CancellationToken ct)
    {
        string objectGroup = $"__agy_scope_export_{Guid.NewGuid():N}";
        try
        {
            JsonElement anchor = await client.SendAsync(
                "Runtime.evaluate",
                EvalParams(AnchorExpression, contextId, returnByValue: false, silent: true, objectGroup: objectGroup),
                ct).ConfigureAwait(false);
            string? anchorId = ReadNestedString(anchor, "result", "objectId");
            if (string.IsNullOrEmpty(anchorId))
                return Failure("anchor_missing");

            JsonElement anchorProps = await client.SendAsync("Runtime.getProperties", new JsonObject
            {
                ["objectId"] = anchorId,
                ["ownProperties"] = false,
                ["generatePreview"] = false,
            }, ct).ConfigureAwait(false);

            string? scopesId = FindInternalPropertyObjectId(anchorProps, "[[Scopes]]");
            if (string.IsNullOrEmpty(scopesId))
                return Failure("scopes_missing");

            JsonElement scopesList = await client.SendAsync("Runtime.getProperties", new JsonObject
            {
                ["objectId"] = scopesId,
                ["ownProperties"] = true,
                ["generatePreview"] = false,
            }, ct).ConfigureAwait(false);

            var closureScopeIds = new List<string>();
            if (scopesList.ValueKind == JsonValueKind.Object && scopesList.TryGetProperty("result", out var scopeEntries) && scopeEntries.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in scopeEntries.EnumerateArray())
                {
                    if (!entry.TryGetProperty("value", out var val) || val.ValueKind != JsonValueKind.Object) continue;
                    string? scopeObjectId = ReadString(val, "objectId");
                    string subtype = ReadString(val, "subtype");
                    string type = ReadString(val, "type");
                    string description = ReadString(val, "description");
                    if (!string.IsNullOrEmpty(scopeObjectId)
                        && (subtype == "internal#scope" || type == "object")
                        && description.StartsWith("Closure", StringComparison.Ordinal))
                    {
                        closureScopeIds.Add(scopeObjectId);
                    }
                }
            }

            if (closureScopeIds.Count == 0)
                return Failure("closure_scope_missing");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var exportable = new List<(string Name, string ObjectId)>();
            foreach (string scopeObjectId in closureScopeIds)
            {
                JsonElement vars = await client.SendAsync("Runtime.getProperties", new JsonObject
                {
                    ["objectId"] = scopeObjectId,
                    ["ownProperties"] = true,
                    ["generatePreview"] = false,
                }, ct).ConfigureAwait(false);

                if (vars.ValueKind != JsonValueKind.Object || !vars.TryGetProperty("result", out var propList) || propList.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (JsonElement prop in propList.EnumerateArray())
                {
                    string name = ReadString(prop, "name");
                    if (string.IsNullOrEmpty(name) || seen.Contains(name) || name.StartsWith("__agy", StringComparison.Ordinal) || !ValidIdentifierPattern.IsMatch(name))
                        continue;
                    if (!prop.TryGetProperty("value", out var propVal) || !IsExportableRemoteObject(propVal, out string? objId))
                        continue;
                    seen.Add(name);
                    exportable.Add((name, objId!));
                }
            }

            JsonElement targetRes = await client.SendAsync(
                "Runtime.evaluate",
                EvalParams("(globalThis.__agyScopeExports = Object.create(null))", contextId, returnByValue: false, silent: true, objectGroup: objectGroup),
                ct).ConfigureAwait(false);
            string? targetId = ReadNestedString(targetRes, "result", "objectId");
            if (string.IsNullOrEmpty(targetId))
                return Failure("target_missing");

            int step = chunkSize > 0 ? chunkSize : DefaultChunkSize;
            for (int i = 0; i < exportable.Count; i += step)
            {
                int count = Math.Min(step, exportable.Count - i);
                var slice = exportable.GetRange(i, count);
                string namesJson = JsonSerializer.Serialize(slice.Select(item => item.Name).ToList(), InjectionBundle.Json);
                var arguments = new JsonArray();
                foreach (var item in slice)
                    arguments.Add(new JsonObject { ["objectId"] = item.ObjectId });

                await client.SendAsync("Runtime.callFunctionOn", new JsonObject
                {
                    ["objectId"] = targetId,
                    ["functionDeclaration"] = $"function(){{var n={namesJson};for(var i=0;i<n.length;i++)this[n[i]]=arguments[i];}}",
                    ["arguments"] = arguments,
                    ["silent"] = true,
                }, ct).ConfigureAwait(false);
            }

            return new JsonObject
            {
                ["ok"] = true,
                ["exported"] = exportable.Count,
                ["scopes"] = closureScopeIds.Count,
                ["mode"] = "scopes",
            };
        }
        finally
        {
            await ReleaseObjectGroupQuietlyAsync(client, objectGroup).ConfigureAwait(false);
        }
    }

    private static async Task<PauseResult<T>> WithCreateFileRoutePauseAsync<T>(
        ICdpConnection client,
        long? contextId,
        string probePath,
        TimeSpan pauseTimeout,
        Func<JsonElement, CancellationToken, Task<T>> onPaused,
        CancellationToken ct)
    {
        string objectGroup = $"__agy_scope_pause_{Guid.NewGuid():N}";
        bool debuggerEnabled = false;
        string breakpointId = "";
        Action<JsonElement>? eventHandler = null;
        Task? probeTask = null;

        try
        {
            JsonElement cfrRes = await client.SendAsync(
                "Runtime.evaluate",
                EvalParams("typeof globalThis.createFileRoute === \"function\" ? globalThis.createFileRoute : null", contextId, returnByValue: false, silent: true, objectGroup: objectGroup),
                ct).ConfigureAwait(false);
            string? cfrId = ReadNestedString(cfrRes, "result", "objectId");
            if (string.IsNullOrEmpty(cfrId))
                return new PauseResult<T>(false, "createFileRoute_missing", default);

            JsonElement cfrProps = await client.SendAsync("Runtime.getProperties", new JsonObject
            {
                ["objectId"] = cfrId,
                ["ownProperties"] = false,
                ["generatePreview"] = false,
            }, ct).ConfigureAwait(false);

            if (!TryReadFunctionLocation(cfrProps, out string scriptId, out int lineNumber, out int? columnNumber))
                return new PauseResult<T>(false, "function_location_missing", default);

            await client.SendAsync("Debugger.enable", ct: ct).ConfigureAwait(false);
            debuggerEnabled = true;
            try
            {
                await client.SendAsync("Debugger.setPauseOnExceptions", new JsonObject { ["state"] = "none" }, ct).ConfigureAwait(false);
            }
            catch (CdpException)
            {
                // 非关键保护配置，忽略失败
            }

            var location = new JsonObject
            {
                ["scriptId"] = scriptId,
                ["lineNumber"] = lineNumber,
            };
            if (columnNumber is int col) location["columnNumber"] = col;

            JsonElement bpRes = await client.SendAsync("Debugger.setBreakpoint", new JsonObject
            {
                ["location"] = location,
            }, ct).ConfigureAwait(false);
            breakpointId = ReadString(bpRes, "breakpointId");
            if (string.IsNullOrEmpty(breakpointId))
                return new PauseResult<T>(false, "breakpoint_failed", default);

            string targetBreakpointId = breakpointId;
            string targetScriptId = scriptId;
            var pausedTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);

            // 仅在事件回调中做纯内存判断并唤醒等待者，绝不在事件回调里同步或重入调用 client.SendAsync
            eventHandler = ev =>
            {
                if (ev.ValueKind != JsonValueKind.Object || ReadString(ev, "method") != "Debugger.paused") return;
                if (!ev.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object) return;
                if (!parameters.TryGetProperty("callFrames", out var frames) || frames.ValueKind != JsonValueKind.Array || frames.GetArrayLength() == 0) return;

                JsonElement topFrame = frames[0];
                bool matchesBp = false;
                bool hasHitIds = parameters.TryGetProperty("hitBreakpoints", out var hitIds) && hitIds.ValueKind == JsonValueKind.Array && hitIds.GetArrayLength() > 0;
                if (hasHitIds)
                {
                    foreach (JsonElement item in hitIds.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() == targetBreakpointId)
                        {
                            matchesBp = true;
                            break;
                        }
                    }
                }
                else if (topFrame.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object)
                {
                    matchesBp = ReadScriptId(loc) == targetScriptId;
                }

                if (matchesBp)
                    pausedTcs.TrySetResult(topFrame.Clone());
            };

            client.EventReceived += eventHandler;
            probeTask = TriggerProbeAsync(client, contextId, probePath, ct);

            JsonElement pausedFrame;
            using (var pauseCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                pauseCts.CancelAfter(pauseTimeout);
                try
                {
                    pausedFrame = await pausedTcs.Task.WaitAsync(pauseCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new PauseResult<T>(false, "pause_timeout", default);
                }
            }

            try
            {
                T value = await onPaused(pausedFrame, ct).ConfigureAwait(false);
                return new PauseResult<T>(true, "", value);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new PauseResult<T>(false, "handler_failed", default);
            }
        }
        finally
        {
            if (eventHandler is not null)
                client.EventReceived -= eventHandler;

            // 使用独立超时/无取消令牌完成断点清理与恢复，防止页面卡死在 V8 暂停态
            if (!string.IsNullOrEmpty(breakpointId))
            {
                string bid = breakpointId;
                breakpointId = "";
                try
                {
                    await client.SendAsync("Debugger.removeBreakpoint", new JsonObject { ["breakpointId"] = bid }, CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }

            if (debuggerEnabled)
            {
                try { await client.SendAsync("Debugger.resume", ct: CancellationToken.None).ConfigureAwait(false); } catch { }
                try { await client.SendAsync("Debugger.disable", ct: CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            if (probeTask is not null)
            {
                try { await probeTask.ConfigureAwait(false); } catch { }
            }

            await ReleaseObjectGroupQuietlyAsync(client, objectGroup).ConfigureAwait(false);
        }
    }

    private static async Task TriggerProbeAsync(ICdpConnection client, long? contextId, string probePath, CancellationToken ct)
    {
        try
        {
            await client.SendAsync(
                "Runtime.evaluate",
                EvalParams($"globalThis.createFileRoute({InjectionBundle.Quote(probePath)})", contextId, returnByValue: false, silent: true),
                ct).ConfigureAwait(false);
        }
        catch
        {
            // 探测调用的返回值不需要；连接断开或取消时静默收尾
        }
    }

    private static async Task RollbackFailedHooksAsync(ICdpConnection client, IReadOnlyList<string> names, long? contextId)
    {
        if (names.Count == 0) return;
        string namesJson = JsonSerializer.Serialize(names, InjectionBundle.Json);
        string expr = $$"""
            (() => {
              for (const n of {{namesJson}}) {
                try { delete globalThis.__agyScopeTrampolines?.[n]; } catch {}
                try { delete globalThis.__agyScopeHooks?.[n]; } catch {}
              }
            })()
            """;
        try
        {
            await client.SendAsync("Runtime.evaluate", EvalParams(expr, contextId, returnByValue: true, silent: true), CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task ReleaseObjectGroupQuietlyAsync(ICdpConnection client, string objectGroup)
    {
        try
        {
            await client.SendAsync("Runtime.releaseObjectGroup", new JsonObject { ["objectGroup"] = objectGroup }, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    private static JsonObject EvalParams(string expression, long? contextId, bool returnByValue = false, bool silent = true, string? objectGroup = null)
    {
        var obj = new JsonObject
        {
            ["expression"] = expression,
            ["returnByValue"] = returnByValue,
            ["silent"] = silent,
        };
        if (contextId is long id) obj["contextId"] = id;
        if (!string.IsNullOrEmpty(objectGroup)) obj["objectGroup"] = objectGroup;
        return obj;
    }

    private static JsonObject Failure(string reason) => new()
    {
        ["ok"] = false,
        ["exported"] = 0,
        ["reason"] = reason,
    };

    private static bool IsExportableRemoteObject(JsonElement value, out string? objectId)
    {
        objectId = null;
        if (value.ValueKind != JsonValueKind.Object) return false;
        string? id = ReadString(value, "objectId");
        if (string.IsNullOrEmpty(id)) return false;

        string type = ReadString(value, "type");
        if (type == "function")
        {
            objectId = id;
            return true;
        }
        if (type == "object")
        {
            string subtype = ReadString(value, "subtype");
            if (string.IsNullOrEmpty(subtype) || !SkipObjectSubtypes.Contains(subtype))
            {
                objectId = id;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadFunctionLocation(JsonElement propertiesResponse, out string scriptId, out int lineNumber, out int? columnNumber)
    {
        scriptId = "";
        lineNumber = 0;
        columnNumber = null;

        if (propertiesResponse.ValueKind != JsonValueKind.Object
            || !propertiesResponse.TryGetProperty("internalProperties", out var internals)
            || internals.ValueKind != JsonValueKind.Array)
            return false;

        foreach (JsonElement prop in internals.EnumerateArray())
        {
            if (ReadString(prop, "name") != "[[FunctionLocation]]") continue;
            if (!prop.TryGetProperty("value", out var outer) || outer.ValueKind != JsonValueKind.Object) return false;
            if (!outer.TryGetProperty("value", out var loc) || loc.ValueKind != JsonValueKind.Object) return false;

            string sid = ReadScriptId(loc);
            if (string.IsNullOrEmpty(sid)) return false;
            if (!loc.TryGetProperty("lineNumber", out var lineEl) || !lineEl.TryGetInt32(out int line)) return false;

            scriptId = sid;
            lineNumber = line;
            if (loc.TryGetProperty("columnNumber", out var colEl) && colEl.TryGetInt32(out int col))
                columnNumber = col;
            return true;
        }
        return false;
    }

    private static string? FindInternalPropertyObjectId(JsonElement propertiesResponse, string propertyName)
    {
        if (propertiesResponse.ValueKind != JsonValueKind.Object
            || !propertiesResponse.TryGetProperty("internalProperties", out var internals)
            || internals.ValueKind != JsonValueKind.Array)
            return null;

        foreach (JsonElement prop in internals.EnumerateArray())
        {
            if (ReadString(prop, "name") != propertyName) continue;
            return ReadNestedString(prop, "value", "objectId");
        }
        return null;
    }

    private static string ReadScriptId(JsonElement location)
    {
        if (location.ValueKind != JsonValueKind.Object || !location.TryGetProperty("scriptId", out var el)) return "";
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            _ => "",
        };
    }

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? ""
            : "";

    private static string? ReadNestedString(JsonElement element, params string[] path)
    {
        JsonElement current = element;
        foreach (string key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
                return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static bool ReadNestedBool(JsonElement element, params string[] path)
    {
        JsonElement current = element;
        foreach (string key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
                return false;
        }
        return current.ValueKind == JsonValueKind.True;
    }

    private static bool TryReadNestedInt(JsonElement element, out int value, params string[] path)
    {
        value = 0;
        JsonElement current = element;
        foreach (string key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
                return false;
        }
        return current.ValueKind == JsonValueKind.Number && current.TryGetInt32(out value);
    }

    private static List<string> ReadStringArray(JsonElement element, params string[] path)
    {
        var list = new List<string>();
        JsonElement current = element;
        foreach (string key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
                return list;
        }
        if (current.ValueKind != JsonValueKind.Array) return list;
        foreach (JsonElement item in current.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } str)
                list.Add(str);
        }
        return list;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> items)
    {
        var array = new JsonArray();
        foreach (string item in items) array.Add(item);
        return array;
    }
}
