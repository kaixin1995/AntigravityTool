using System.Diagnostics;
using System.Text.RegularExpressions;
using Core.Enhancement.Injection;

namespace Core.Enhancement.Tests;

public class InjectionBundleTests
{
    /// <summary>本机 Node（用于语法检查和与上游逐字对照）；找不到时相关测试直接跳过。</summary>
    internal static string? FindNode()
    {
        var explicitPath = Environment.GetEnvironmentVariable("AGY_NODE");
        if (File.Exists(explicitPath)) return explicitPath;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                string candidate = Path.Combine(entry.Trim(), "node.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // PATH 里有非法片段时忽略
            }
        }
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(fallback) ? fallback : null;
    }

    [Theory]
    [InlineData("native-client.js")]
    [InlineData("native-ui.js")]
    public void Version_matches_literal_written_inside_scripts(string file)
    {
        Assert.Equal(InjectionBundle.Version, InjectionBundle.ReadVersionLiteral(file));
    }

    [Fact]
    public void Every_script_is_embedded_and_uses_lf_line_endings()
    {
        Assert.Equal(8, InjectionBundle.FileNames.Count);
        foreach (var name in InjectionBundle.FileNames)
        {
            string source = InjectionBundle.GetSource(name);
            Assert.False(string.IsNullOrWhiteSpace(source));
            Assert.DoesNotContain("\r", source);
        }
        foreach (var name in new[] { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs" })
            Assert.DoesNotContain("export function", InjectionBundle.GetSource(name));
        Assert.Equal("2.18.0", InjectionBundle.Version);
        Assert.Contains("__agyResolveNativeBindings", InjectionBundle.GetSource("native-bindings.js"));
        Assert.DoesNotContain("native-panels.js", InjectionBundle.FileNames);
        Assert.DoesNotContain("calendar-vendor.js", InjectionBundle.FileNames);
        Assert.DoesNotContain("native-ssh-paste.mjs", InjectionBundle.FileNames);
    }

    [Fact]
    public void Decoupled_scripts_use_zero_hard_bindings_stable_selectors_and_native_react_primitives()
    {
        string bindings = InjectionBundle.GetSource("native-bindings.js");
        Assert.DoesNotContain("Antigravity compatibility:", bindings);

        string client = InjectionBundle.GetSource("native-client.js");
        Assert.Contains("[data-testid=\"agent-input-box\"]", client);
        Assert.Contains(".surface-composer-card", client);
        Assert.Contains("retrieveUserQuotaSummary", client);
        Assert.Contains("runningConversationIds", client);
        Assert.Contains("composerCascadeId", client);

        string ui = InjectionBundle.GetSource("native-ui.js");
        Assert.DoesNotContain("typeof HC !== 'function'", ui);
        Assert.Contains("function AgyPopover(", ui);
        Assert.Contains("function AgyCollapsible(", ui);
        Assert.Contains("aria-label=\"边栏\"", ui);
        Assert.Contains("ComposerWorkingBeam", ui);
        Assert.Contains("ComposerQuotaInline", ui);
    }

    [Fact]
    public void NativeSource_guards_on_origin_and_version_and_carries_settings_names_and_scripts()
    {
        string source = InjectionBundle.NativeSource(
            "https://127.0.0.1:4321",
            new[] { "Alpha", "Beta" },
            """{"enabled":true,"language":"zh-CN"}""",
            """{"name":"Demo"}""");

        Assert.StartsWith(
            "if(location.origin===\"https://127.0.0.1:4321\" && window===window.top && "
            + "(globalThis.__agyPowertools?.version!==\"" + InjectionBundle.Version + "\"||globalThis.__agyPowertools?.status?.healthy===false) "
            + "&& !globalThis.__agyNativeBootPending){\nglobalThis.__agyInitialSettings={\"enabled\":true,\"language\":\"zh-CN\"};\n"
            + " globalThis.__agyProject={\"name\":\"Demo\"};\n(()=>{",
            source);
        Assert.Contains("(function bootI18n(){", source);
        Assert.Contains("globalThis.__agyResolveNativeBindings([\"Alpha\",\"Beta\"])", source);
        Assert.Contains("(function({B}){", source);
        Assert.Contains("globalThis.__agyToZhTw=toZhTw;", source);
        Assert.Contains("globalThis.__agyDashboard={modelIdentity,", source);
        Assert.Contains("globalThis.__agyCompatibilityError=", source);
        Assert.DoesNotContain("createFileRoute", source);
        Assert.DoesNotContain("native.bridgeScope", source);
        Assert.DoesNotContain("native.installScopeHooks", source);
        Assert.EndsWith("delete globalThis.__agyNativeBootPending;}})();\n}", source);
        Assert.True(source.Length < 260_000, $"精简解耦后脚本体积应大幅下降，实际为 {source.Length} 字符");

        // 两级启动顺序：汉化独立前置 -> 客户端状态适配 -> 纯原生 React 界面层
        int offset = 0;
        foreach (var marker in new[] { "(function bootI18n(){", "globalThis.__agyI18n={t,localizer};", $"const version='{InjectionBundle.Version}';", $"const version = '{InjectionBundle.Version}';" })
        {
            int index = source.IndexOf(marker, offset, StringComparison.Ordinal);
            Assert.True(index > offset, $"缺少或顺序不对：{marker}");
            offset = index;
        }
    }

    [Fact]
    public void NativeSource_escapes_origin_like_json_stringify()
    {
        string source = InjectionBundle.NativeSource("https://127.0.0.1:1/\";alert(1);//", new[] { "A\"B" }, "{}", "{}");
        Assert.StartsWith("if(location.origin===\"https://127.0.0.1:1/\\\";alert(1);//\" &&", source);
        Assert.Contains("__agyResolveNativeBindings([\"A\\\"B\"])", source);
    }

    [Fact]
    public void SwarmSource_localizes_only_swarm_iframes()
    {
        string source = InjectionBundle.SwarmI18nSource(true, "zh-TW");
        Assert.StartsWith("if(/^plugin:\\/\\/swarm--swarm_board-/i.test(location.href)){\nglobalThis.__agyInitialSettings={\"enabled\":true,\"language\":\"zh-TW\"};\n(()=>{", source);
        Assert.Contains("\nglobalThis.__agyToZhTw=toZhTw;})();\n", source);
        Assert.Contains("\nglobalThis.__agyLocalization?.apply(\"zh-TW\",false);\n}", source);
        Assert.DoesNotContain("__agyResolveNativeBindings", source);

        string english = InjectionBundle.SwarmI18nSource(false, "zh-CN");
        Assert.Contains("{\"enabled\":false,\"language\":\"zh-CN\"}", english);
        Assert.Contains("globalThis.__agyLocalization?.apply(\"en\",false);", english);
    }

    [Fact]
    public void NativeSource_is_syntactically_valid_javascript()
    {
        string? node = FindNode();
        if (node is null) return;

        string directory = TestSupport.NewTempDirectory();
        try
        {
            string file = Path.Combine(directory, "native-source.js");
            File.WriteAllText(file, InjectionBundle.NativeSource("https://127.0.0.1:1", new[] { "Alpha" }, "{}", "{}"));
            using var check = Process.Start(new ProcessStartInfo(node, $"--check \"{file}") { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
            string error = check.StandardError.ReadToEnd();
            Assert.True(check.WaitForExit(30000), "node --check 超时");
            Assert.True(check.ExitCode == 0, error);

            string swarm = Path.Combine(directory, "swarm-source.js");
            File.WriteAllText(swarm, InjectionBundle.SwarmI18nSource(true, "zh-CN"));
            using var swarmCheck = Process.Start(new ProcessStartInfo(node, $"--check \"{swarm}") { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
            string swarmError = swarmCheck.StandardError.ReadToEnd();
            Assert.True(swarmCheck.WaitForExit(30000), "node --check 超时");
            Assert.True(swarmCheck.ExitCode == 0, swarmError);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// 在 Node 沙箱中实测两级解耦启动：
    /// 1) 客户端混淆符号 100% 缺失时 __agyResolveNativeBindings([]) 仍 0 异常成功返回；
    /// 2) 页面完全没有 React/ReactDOM/createFileRoute 时，汉化层依然独立前置启动并完成 DOM 翻译，且 dispose 可干净卸载恢复原文。
    /// </summary>
    [Fact]
    public async Task Runtime_sandbox_proves_zero_binding_survival_and_independent_i18n_boot()
    {
        string? node = FindNode();
        if (node is null) return;

        string directory = TestSupport.NewTempDirectory();
        try
        {
            string bundleFile = Path.Combine(directory, "native-source.js");
            string bundle = InjectionBundle.NativeSource(
                "http://127.0.0.1:4321",
                Array.Empty<string>(),
                """{"enabled":true,"language":"zh-CN"}""",
                """{"name":"Sandbox"}""");
            File.WriteAllText(bundleFile, bundle, new System.Text.UTF8Encoding(false));

            string runnerFile = Path.Combine(directory, "runner.js");
            string runner = """
                const fs = require('fs');
                const vm = require('vm');
                const assert = require('assert');
                const source = fs.readFileSync(process.argv[2], 'utf8');

                const parentEl = { closest: () => null };
                const textNode = { nodeType: 3, nodeValue: 'New Conversation', parentElement: parentEl, isConnected: true };
                const body = {
                  nodeType: 1,
                  closest: () => null,
                  getAttribute: () => null,
                  hasAttribute: () => false,
                  setAttribute: () => {},
                  removeAttribute: () => {},
                  querySelectorAll: () => []
                };
                let observerDisconnected = false;
                const sandbox = {
                  console,
                  setTimeout: () => 42,
                  clearTimeout: () => {},
                  setInterval: () => 43,
                  clearInterval: () => {},
                  location: { origin: 'http://127.0.0.1:4321', pathname: '/' },
                  NodeFilter: { SHOW_TEXT: 4 },
                  MutationObserver: class {
                    observe() {}
                    disconnect() { observerDisconnected = true; }
                  },
                  document: {
                    readyState: 'complete',
                    head: {},
                    body,
                    createTreeWalker: () => {
                      let idx = 0;
                      const list = [textNode];
                      return { nextNode: () => (idx < list.length ? list[idx++] : null) };
                    }
                  }
                };
                sandbox.window = sandbox;
                sandbox.top = sandbox;
                sandbox.globalThis = sandbox;

                vm.runInNewContext(source, sandbox, { filename: 'native-source.js' });

                assert.strictEqual(sandbox.__agyCompatibilityError, undefined, '零混淆符号环境下不应出现兼容性错误');
                assert.ok(sandbox.__agyLocalization, '无 React 环境下汉化层必须独立完成初始化');
                assert.strictEqual(textNode.nodeValue, '新建会话', '汉化层应立即将文本节点翻译为简体中文');

                const resolved = sandbox.__agyResolveNativeBindings([]);
                assert.strictEqual(typeof resolved, 'object');
                assert.strictEqual(resolved.bindings.B, null);

                assert.ok(sandbox.__agyPowertools && sandbox.__agyPowertools.booting === true, '等待 React 期间应挂载可卸载过渡桩');
                sandbox.__agyPowertools.dispose();
                assert.strictEqual(observerDisconnected, true, 'dispose 必须断开汉化 MutationObserver');
                assert.strictEqual(textNode.nodeValue, 'New Conversation', 'dispose 必须将已汉化文本还原为原文');
                assert.strictEqual(sandbox.__agyPowertools, undefined, 'dispose 后应清理 __agyPowertools');
                assert.strictEqual(sandbox.__agyNativeBootPending, undefined, 'dispose 后应清理 __agyNativeBootPending');
                process.stdout.write('SANDBOX_OK');
                """;
            File.WriteAllText(runnerFile, runner, new System.Text.UTF8Encoding(false));

            using var process = Process.Start(new ProcessStartInfo(node, $"\"{runnerFile}\" \"{bundleFile}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            })!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == 0, $"Node 沙箱测试失败：{await stderr}");
            Assert.Equal("SANDBOX_OK", (await stdout).Trim());
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// 在完整模拟 React + ReactDOM + Antigravity 2.41.1 官方中文边栏/输入框 DOM 环境下实测完整 NativeSource：
    /// 验证零混淆符号下 0 兼容错误、汉化独立生效、底栏与流光正常挂载、中文边栏运行态高亮生效、healthy=true，且 dispose 彻底清理。
    /// </summary>
    [Fact]
    public async Task Runtime_sandbox_proves_full_react_mount_running_highlight_and_clean_dispose()
    {
        string? node = FindNode();
        if (node is null) return;

        string directory = TestSupport.NewTempDirectory();
        try
        {
            string bundleFile = Path.Combine(directory, "native-source.js");
            string bundle = InjectionBundle.NativeSource(
                "http://127.0.0.1:4321",
                Array.Empty<string>(),
                """{"enabled":true,"language":"zh-CN","contextRing":true,"speedStats":true,"overviewQuota":true,"composerWorkingBeam":true,"composerWorkingBeamPalette":"gemini"}""",
                """{"name":"FullSmoke"}""");
            File.WriteAllText(bundleFile, bundle, new System.Text.UTF8Encoding(false));

            string runnerFile = Path.Combine(directory, "full-smoke.js");
            string runner = """
                const fs = require('fs');
                const vm = require('vm');
                const assert = require('assert');
                const source = fs.readFileSync(process.argv[2], 'utf8');

                function makeEl(tag, attrs = {}) {
                  return {
                    nodeType: 1,
                    tagName: tag.toUpperCase(),
                    attrs: { ...attrs },
                    dataset: {},
                    style: { setProperty() {}, removeProperty() {} },
                    classList: { contains: () => false },
                    children: [],
                    parentElement: null,
                    isConnected: true,
                    textContent: attrs.textContent || '',
                    getAttribute(k) { return Object.prototype.hasOwnProperty.call(this.attrs, k) ? this.attrs[k] : null; },
                    hasAttribute(k) { return Object.prototype.hasOwnProperty.call(this.attrs, k); },
                    setAttribute(k, v) { this.attrs[k] = String(v); },
                    removeAttribute(k) { delete this.attrs[k]; },
                    append(...nodes) { for (const n of nodes) { if (n && typeof n === 'object') { n.parentElement = this; this.children.push(n); } } },
                    insertBefore(node, before) {
                      if (!node) return node;
                      node.parentElement = this;
                      const idx = before ? this.children.indexOf(before) : -1;
                      if (idx >= 0) this.children.splice(idx, 0, node);
                      else this.children.push(node);
                      return node;
                    },
                    remove() {
                      this.isConnected = false;
                      if (this.parentElement) {
                        const i = this.parentElement.children.indexOf(this);
                        if (i >= 0) this.parentElement.children.splice(i, 1);
                      }
                    },
                    get firstChild() { return this.children[0] || null; },
                    get firstElementChild() { return this.children[0] || null; },
                    get nextSibling() {
                      if (!this.parentElement) return null;
                      const i = this.parentElement.children.indexOf(this);
                      return i >= 0 ? (this.parentElement.children[i + 1] || null) : null;
                    },
                    closest() { return null; },
                    querySelectorAll() { return []; },
                    querySelector() { return null; },
                    getBoundingClientRect() { return { left: 100, top: 400, right: 500, bottom: 480, width: 400, height: 80 }; }
                  };
                }

                const head = makeEl('head');
                const body = makeEl('body');
                const htmlEl = makeEl('html');
                const nav = makeEl('div', { role: 'navigation', 'aria-label': '边栏' });
                const sidebarRow = makeEl('div', { class: 'agy-sidebar-row' });
                const convLink = makeEl('a', { href: '/c/conv-active-1' });
                convLink.closest = sel => sel === '.agy-sidebar-row' ? sidebarRow : null;
                sidebarRow.append(convLink);
                nav.append(sidebarRow);
                nav.querySelectorAll = sel => sel === 'a[href^="/c/"]' ? [convLink] : [];

                const card = makeEl('div', { class: 'surface-composer-card' });
                const flexRow = makeEl('div', { class: 'flex' });
                const modelBtn = makeEl('button', { 'data-testid': 'model-selector-trigger', textContent: 'Gemini 2.5 Pro' });
                modelBtn.closest = sel => sel === '.surface-composer-card' ? card : null;
                flexRow.append(modelBtn);
                card.append(flexRow);
                body.append(nav, card);

                const inputBox = makeEl('div', { 'data-testid': 'agent-input-box' });
                inputBox['__reactFiber$mock'] = {
                  tag: 10,
                  type: 'Provider',
                  memoizedProps: {
                    value: {
                      store: {
                        getState: () => ({
                          userStatus: { email: 'test@example.com', name: 'Tester' },
                          trajectorySummaries: { summaries: { 'conv-active-1': { status: 2 } } }
                        }),
                        dispatch: () => {}
                      },
                      cascadeContext: {
                        state: {
                          selectedModel: { label: 'Gemini 2.5 Pro' },
                          agentStateProvider: {
                            getState: () => ({
                              conversationId: 'conv-active-1',
                              status: 2,
                              turns: [{ startStepIndex: 0 }]
                            })
                          }
                        }
                      },
                      core: {
                        cloudCodeService: {
                          retrieveUserQuotaSummary: async () => ({
                            response: {
                              groups: [{ displayName: 'Gemini Models', buckets: [{ bucketId: '5h', remainingFraction: 0.85 }] }]
                            }
                          })
                        }
                      }
                    }
                  },
                  return: null
                };
                card.append(inputBox);

                let renderedRoots = 0, unmountedRoots = 0;
                const hostCalls = [];
                const textNode = { nodeType: 3, nodeValue: 'New Conversation', parentElement: { closest: () => null }, isConnected: true };

                const sandbox = {
                  console,
                  AbortController,
                  Float32Array,
                  setTimeout: () => 1,
                  clearTimeout: () => {},
                  setInterval: () => 2,
                  clearInterval: () => {},
                  requestAnimationFrame: () => 3,
                  cancelAnimationFrame: () => {},
                  getComputedStyle: el => ({ display: el === flexRow ? 'flex' : 'block', borderRadius: '16px', color: 'rgb(66, 133, 244)' }),
                  location: { origin: 'http://127.0.0.1:4321', pathname: '/c/conv-active-1' },
                  NodeFilter: { SHOW_TEXT: 4 },
                  MutationObserver: class { observe() {} disconnect() {} },
                  ResizeObserver: class { observe() {} disconnect() {} },
                  React: {
                    Fragment: Symbol.for('react.fragment'),
                    Component: class { constructor(p) { this.props = p; } },
                    createElement: (type, props, ...children) => ({ type, props: { ...(props || {}), children } }),
                    cloneElement: (el, extra) => ({ ...el, props: { ...(el.props || {}), ...(extra || {}) } }),
                    forwardRef: fn => fn,
                    useState: init => [typeof init === 'function' ? init() : init, () => {}],
                    useRef: init => ({ current: init }),
                    useEffect: () => {},
                    useLayoutEffect: () => {},
                    useCallback: fn => fn,
                    useSyncExternalStore: (sub, snap) => snap()
                  },
                  ReactDOM: {
                    createRoot: () => ({
                      render: () => { renderedRoots++; },
                      unmount: () => { unmountedRoots++; }
                    }),
                    createPortal: node => node
                  },
                  document: {
                    readyState: 'complete',
                    visibilityState: 'visible',
                    documentElement: htmlEl,
                    head,
                    body,
                    createElement: tag => makeEl(tag),
                    addEventListener: () => {},
                    removeEventListener: () => {},
                    createTreeWalker: () => {
                      let i = 0;
                      const list = [textNode];
                      return { nextNode: () => (i < list.length ? list[i++] : null) };
                    },
                    querySelector: sel => {
                      if (sel === '[data-testid="agent-input-box"]') return inputBox;
                      if (sel.includes('aria-label="边栏"')) return nav;
                      if (sel === '[data-agy-running-conv]') return sidebarRow.attrs['data-agy-running-conv'] ? sidebarRow : null;
                      return null;
                    },
                    querySelectorAll: sel => {
                      if (sel.includes('data-testid="agent-input-box"')) return [inputBox];
                      if (sel === '[data-testid="model-selector-trigger"]') return [modelBtn];
                      if (sel === '[data-agy-running-conv]') return sidebarRow.attrs['data-agy-running-conv'] ? [sidebarRow] : [];
                      if (sel === '[data-testid="agy-context-ring-trigger"]') return [];
                      return [];
                    }
                  },
                  __agyPowertoolsHost: raw => {
                    const req = JSON.parse(raw);
                    hostCalls.push(req.method);
                    if (req.method === 'settings.get') {
                      sandbox.__agyPowertoolsReceive(req.id, { enabled: true, language: 'zh-CN', contextRing: true, speedStats: true, overviewQuota: true, composerWorkingBeam: true, composerWorkingBeamPalette: 'gemini' });
                    } else if (req.method === 'state') {
                      sandbox.__agyPowertoolsReceive(req.id, { conversationId: req.conversationId, contextWindow: { usedPercent: 32, categories: [] }, telemetry: { tps: 55 }, turns: [], requests: [], errors: [] });
                    } else if (req.method === 'quota.observe') {
                      sandbox.__agyPowertoolsReceive(req.id, { estimates: [] });
                    }
                  }
                };
                sandbox.window = sandbox;
                sandbox.top = sandbox;
                sandbox.globalThis = sandbox;

                vm.runInNewContext(source, sandbox, { filename: 'native-source.js' });

                assert.strictEqual(sandbox.__agyCompatibilityError, undefined, '零混淆符号下不应产生兼容性错误');
                assert.strictEqual(textNode.nodeValue, '新建会话', '前置汉化层必须正常工作');
                assert.strictEqual(sandbox.__agyNativeAdapter.version, '2.18.0');
                assert.strictEqual(sandbox.__agyPowertools.version, '2.18.0');
                assert.strictEqual(sandbox.__agyPowertools.status.healthy, true, '页面状态必须报告 healthy=true');
                assert.ok(renderedRoots >= 2, `应至少挂载底栏与流光 2 个 React 根，实际 ${renderedRoots}`);
                assert.strictEqual(sidebarRow.getAttribute('data-agy-running-conv'), '1', '中文官方边栏下运行中会话必须正确高亮');
                assert.ok(hostCalls.includes('settings.get'), '必须向宿主发起 settings.get');

                sandbox.__agyPowertools.dispose();
                assert.strictEqual(textNode.nodeValue, 'New Conversation', 'dispose 必须还原汉化原文');
                assert.strictEqual(sidebarRow.getAttribute('data-agy-running-conv'), null, 'dispose 必须移除侧边栏运行高亮');
                assert.ok(unmountedRoots >= 2, 'dispose 必须卸载全部 React 根');
                assert.strictEqual(sandbox.__agyPowertools, undefined, 'dispose 后应清理全局对象');

                process.stdout.write('FULL_SMOKE_OK');
                """;
            File.WriteAllText(runnerFile, runner, new System.Text.UTF8Encoding(false));

            using var process = Process.Start(new ProcessStartInfo(node, $"\"{runnerFile}\" \"{bundleFile}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            })!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(process.ExitCode == 0, $"全链路 Node 沙箱测试失败：{await stderr}");
            Assert.Equal("FULL_SMOKE_OK", (await stdout).Trim());
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }
}
