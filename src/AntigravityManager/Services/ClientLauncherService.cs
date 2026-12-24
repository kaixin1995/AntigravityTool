using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AntigravityManager.App.Views.Dialogs;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Enhancement;
using Core.Proxy.Controller;
using Core.Proxy.Monitor;

namespace AntigravityManager.App.Services;

/// <summary>
/// 一键快速启动本机已安装的 AI 客户端（Antigravity Desktop / IDE / agy CLI / Claude / Codex）。
/// 1. 启动前检测进程代理状态：若需走代理且代理未启动或正在重连，弹出主题化 ProxyLaunchGuardDialog；
/// 2. 代理刚启动（无论是弹窗内一键开启还是用户刚手动点启动）均强制等待至少 2.0 秒驱动分流通道稳定期，
///    确保客户端首包 100% 走代理；
/// 3. 开启「强制接管受控程序自带代理」且本地混合监控桥运行中时，自动向子进程注入 HTTP(S)_PROXY / ALL_PROXY
///    以及 Chromium --proxy-server 参数，覆盖系统代理（如 10808 绕过大陆），确保 100% 收束至本软件指定的全局出口；
/// 4. Antigravity 桌面版在增强开启时自动附加仅本机可连的调试端口参数。
/// </summary>
public static class ClientLauncherService
{
    public const int MinimumPostStartSettleMs = 2000;

    /// <summary>让客户端开一个仅本机可连的调试端口，端口由系统分配并写进客户端数据目录。</summary>
    public const string DebugPortArgument = "--remote-debugging-port=0";

    /// <summary>
    /// 启动客户端时要附加的参数：Antigravity 桌面版在增强开启时带调试端口，其余情况（增强关闭、IDE、agy CLI）为空。
    /// 既用于侧栏的快速启动，也用于切号后自动重新拉起——切号会关闭并重启客户端，
    /// 不带这个参数的话，切一次号增强就失效了。
    /// </summary>
    public static string DebugPortArgumentsFor(string? exePath) =>
        AppServices.EnhancementSettings?.Get().Enabled == true && ClientDiscoveryService.IsClassicExecutable(exePath)
            ? DebugPortArgument
            : "";

    public static async Task<bool> LaunchAsync(
        SwitchTarget target,
        string? exePath,
        Func<Task> startProxyAsync,
        Action<string>? toast = null,
        bool closeRunningFirst = false)
    {
        var name = SwitchService.TargetName(target);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            toast?.Invoke($"{name} 未安装或路径无效，无法启动");
            return false;
        }

        if (target == SwitchTarget.Classic && !closeRunningFirst)
        {
            bool? relaunch = await PromptRelaunchIfRunningWithoutDebugPortAsync();
            if (relaunch is null) return false;
            closeRunningFirst = relaunch.Value;
        }

        if (!await EnsureProxyReadyIfRequiredAsync(name, requireProxyGuard: true, startProxyAsync, toast))
            return false;

        // 用户确认要打开之后、真正启动之前：需要时先关掉正在运行的客户端（带调试端口重启以启用增强）
        if (closeRunningFirst)
        {
            toast?.Invoke($"正在关闭 {name}…");
            await Task.Run(() => ProcessKiller.CloseTargetClientAsync(ideTarget: target == SwitchTarget.Ide));
        }

        string extraArgs = target == SwitchTarget.Classic ? DebugPortArgumentsFor(exePath) : "";
        return StartExecutable(name, exePath, isCli: target == SwitchTarget.Agy, injectRelayProxy: true, extraArgs, toast);
    }

    /// <summary>
    /// 通用多 AI 客户端启动入口（支持 Antigravity / Claude / Codex 桌面端与 CLI）：
    /// - 当该客户端勾选纳入代理且代理未启动时，自动弹出预热守卫并等待 2.0 秒分流稳定；
    /// - 未勾选代理时直接启动，不打扰直连工作流；
    /// - 若目标为 Antigravity 桌面版且增强开启，自动附加调试端口参数。
    /// </summary>
    public static async Task<bool> LaunchClientAsync(
        string displayName,
        string? exePath,
        bool isCli,
        bool requireProxyGuard,
        Func<Task> startProxyAsync,
        Action<string>? toast = null,
        string? customExtraArguments = null)
    {
        bool isValidTarget = !string.IsNullOrWhiteSpace(exePath)
            && (File.Exists(exePath)
                || (Directory.Exists(exePath) && !string.IsNullOrEmpty(ClientDiscoveryService.TryResolveMsixAppUserModelId(exePath))));
        if (!isValidTarget)
        {
            toast?.Invoke($"{displayName} 未安装或路径无效，无法启动");
            return false;
        }

        bool closeClassicFirst = false;
        if (!isCli && ClientDiscoveryService.IsClassicExecutable(exePath))
        {
            bool? relaunch = await PromptRelaunchIfRunningWithoutDebugPortAsync();
            if (relaunch is null) return false;
            closeClassicFirst = relaunch.Value;
        }

        if (!await EnsureProxyReadyIfRequiredAsync(displayName, requireProxyGuard, startProxyAsync, toast))
            return false;

        if (closeClassicFirst)
        {
            toast?.Invoke($"正在关闭 {displayName}…");
            await Task.Run(() => ProcessKiller.CloseTargetClientAsync(ideTarget: false));
        }

        string debugArgs = !isCli ? DebugPortArgumentsFor(exePath) : "";
        string combinedArgs = string.Join(" ", new[] { debugArgs, customExtraArguments?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return StartExecutable(displayName, exePath!, isCli, injectRelayProxy: requireProxyGuard, combinedArgs, toast);
    }

    /// <summary>
    /// 一键重启当前处于「自带代理 / 直连公网」旁路状态的桌面端 AI 客户端，并通过强接管模式重新拉起进入本地混合监控桥。
    /// 为避免中断交互式终端会话，仅自动重启桌面端进程；若旁路进程属于 CLI，则给出明确指引。
    /// </summary>
    public static async Task<(int RestartedCount, string SummaryMessage)> RestartBypassedDesktopClientsAsync(
        IReadOnlyList<TrackedConnectionSnapshot> bypassSnapshots,
        Func<Task> startProxyAsync,
        Action<string>? toast = null)
    {
        if (bypassSnapshots.Count == 0)
            return (0, "当前没有需要接管的旁路 AI 连接");

        if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
        {
            await startProxyAsync();
            if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
                return (0, "请先开启「进程代理」后再执行旁路接管");
            await Task.Delay(MinimumPostStartSettleMs);
        }

        var discovery = await Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config));
        var desktopTargets = new List<(string Label, string ExePath, List<int> Pids)>();
        var skippedCliLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void CollectDesktopGroup(string family, string labelMatch, string? exePath, string displayName)
        {
            var pids = bypassSnapshots
                .Where(s => string.Equals(s.AiFamily, family, StringComparison.OrdinalIgnoreCase)
                            && s.ProcessLabel.Contains(labelMatch, StringComparison.OrdinalIgnoreCase)
                            && s.ProcessPid > 0)
                .Select(s => s.ProcessPid)
                .Distinct()
                .ToList();
            if (pids.Count == 0) return;

            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                desktopTargets.Add((displayName, exePath, pids));
        }

        CollectDesktopGroup("Codex", "Desktop", discovery.EffectiveCodexDesktop.PrimaryPath, "Codex Desktop");
        CollectDesktopGroup("Claude", "Desktop", discovery.EffectiveClaudeDesktop.PrimaryPath, "Claude Desktop");
        CollectDesktopGroup("Antigravity", "Desktop", discovery.Desktop.PrimaryPath, "Antigravity Desktop");

        foreach (var s in bypassSnapshots)
        {
            if (s.ProcessLabel.Contains("CLI", StringComparison.OrdinalIgnoreCase))
                skippedCliLabels.Add(s.ProcessLabel);
        }

        int restarted = 0;
        var restartedNames = new List<string>();

        foreach (var (displayName, exePath, pids) in desktopTargets)
        {
            foreach (var pid in pids)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited)
                        p.Kill(entireProcessTree: true);
                }
                catch { /* 进程可能已退出或受系统保护 */ }
            }

            await Task.Delay(700);
            string extraArgs = DebugPortArgumentsFor(exePath);
            if (StartExecutable(displayName, exePath, isCli: false, injectRelayProxy: true, extraArgs, toast: null))
            {
                restarted++;
                restartedNames.Add(displayName);
            }
        }

        string msg;
        if (restarted > 0)
        {
            msg = $"已重启并强接管：{string.Join("、", restartedNames)}（已切入本地监控桥）";
            if (skippedCliLabels.Count > 0)
                msg += $"；请从侧栏重开 {string.Join("、", skippedCliLabels)}";
        }
        else if (skippedCliLabels.Count > 0)
        {
            msg = $"检测到旁路终端 {string.Join("、", skippedCliLabels)}，请关闭原终端并从左侧边栏「快速启动」重开以强制接管";
        }
        else
        {
            msg = "未定位到可自动重启的旁路桌面端程序，请先在「进程代理」页确认安装路径或从侧栏启动";
        }

        toast?.Invoke(msg);
        return (restarted, msg);
    }

    /// <summary>
    /// 当增强已启用且当前缺失调试端口时，若 Antigravity Desktop 已在后台无调试端口运行（如刚完成客户端自动更新自重启），
    /// 直接启动新进程只会被 Electron 单实例锁吞掉。此时主动询问用户是否重启客户端以恢复增强。
    /// 返回：true = 先关闭旧进程再带调试端口重启；false = 不关闭仅唤醒现有窗口；null = 用户取消。
    /// </summary>
    private static async Task<bool?> PromptRelaunchIfRunningWithoutDebugPortAsync()
    {
        if (AppServices.EnhancementSettings?.Get().Enabled != true)
            return false;
        if (AppServices.EnhancementStatus.State != EnhancementConnectionState.MissingDebugPort)
            return false;

        bool alreadyRunning = await Task.Run(() => ProcessKiller.Detect().ClassicRunning);
        if (!alreadyRunning)
            return false;

        var choice = MessageBox.Show(
            "检测到 Antigravity 正在运行，但未开启本地调试端口（常见于客户端自动更新重启或从外部图标打开），直接打开无法挂载界面增强。\n\n" +
            "• 选「是」：关闭并重新启动 Antigravity（恢复界面增强与代理接管，进行中的对话会中断）\n" +
            "• 选「否」：仅唤醒现有窗口（不挂载增强）",
            "重启 Antigravity 以恢复增强",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        return choice switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };
    }

    private static async Task<bool> EnsureProxyReadyIfRequiredAsync(
        string displayName,
        bool requireProxyGuard,
        Func<Task> startProxyAsync,
        Action<string>? toast)
    {
        if (!requireProxyGuard)
            return true;

        var proxyState = AppServices.Proxy?.State ?? ProxyState.Stopped;
        if (proxyState != ProxyState.Started)
        {
            bool isReconnecting = proxyState == ProxyState.Reconnecting;
            var dlg = new ProxyLaunchGuardDialog(displayName, isReconnecting, startProxyAsync, MinimumPostStartSettleMs);
            if (Application.Current?.MainWindow is { IsVisible: true } owner)
                dlg.Owner = owner;

            var ok = dlg.ShowDialog();
            if (ok != true || dlg.Choice == ProxyLaunchGuardChoice.Cancel)
                return false;
            return true;
        }

        // 用户刚手动点击「启动代理」随即立刻点「快速启动」：自动补足剩余的 2 秒驱动通道稳定期
        var startedAt = AppServices.Proxy?.LastStartedAt;
        if (startedAt.HasValue)
        {
            var elapsedMs = (DateTimeOffset.UtcNow - startedAt.Value).TotalMilliseconds;
            int remainMs = (int)Math.Ceiling(MinimumPostStartSettleMs - elapsedMs);
            if (remainMs > 80)
            {
                toast?.Invoke($"进程代理刚启动，正在等待拦截通道稳定（{remainMs / 1000.0:0.0}s）后打开 {displayName}…");
                await Task.Delay(remainMs);
                if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
                {
                    toast?.Invoke($"进程代理未能保持运行，已取消打开 {displayName}");
                    return false;
                }
            }
        }
        return true;
    }

    private static int? ResolveActiveHijackRelayPort(bool injectRelayProxy)
    {
        if (!injectRelayProxy) return null;
        if (AppServices.Config?.Proxy?.ForceHijackAppProxy == false) return null;
        if (AppServices.Proxy?.State != ProxyState.Started) return null;
        return AppServices.Proxy.ActiveRelayPort is > 0 ? AppServices.Proxy.ActiveRelayPort : null;
    }

    private static bool StartExecutable(
        string displayName,
        string exePath,
        bool isCli,
        bool injectRelayProxy,
        string extraArguments,
        Action<string>? toast)
    {
        try
        {
            int? hijackPort = ResolveActiveHijackRelayPort(injectRelayProxy);
            bool withDebugPort = !string.IsNullOrEmpty(extraArguments);

            if (isCli)
            {
                var workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
                    workDir = Path.GetDirectoryName(exePath) ?? "";

                string argSuffix = string.IsNullOrWhiteSpace(extraArguments) ? "" : $" {extraArguments.Trim()}";
                string cmdArgs;
                if (hijackPort is int port && port > 0)
                {
                    string httpUrl = $"http://127.0.0.1:{port}";
                    string socksUrl = $"socks5://127.0.0.1:{port}";
                    cmdArgs = $"/K \"title {displayName} [代理监控桥 :{port}]&& set HTTP_PROXY={httpUrl}&& set HTTPS_PROXY={httpUrl}&& set ALL_PROXY={socksUrl}&& set http_proxy={httpUrl}&& set https_proxy={httpUrl}&& set all_proxy={socksUrl}&& set NO_PROXY=localhost,127.0.0.1,::1&& set no_proxy=localhost,127.0.0.1,::1&& \"{exePath}\"{argSuffix}\"";
                }
                else
                {
                    cmdArgs = $"/K \"\"{exePath}\"{argSuffix}\"";
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmdArgs,
                    WorkingDirectory = workDir,
                    UseShellExecute = true,
                });
            }
            else
            {
                string finalArgs = extraArguments ?? "";
                if (hijackPort is int port && port > 0)
                {
                    // Chromium 中不要使用 <-loopback>（减号会反向把 127.0.0.1 内部 IPC 也强送代理），显式绕过本机回环地址
                    string proxyFlag = $"--proxy-server=\"http://127.0.0.1:{port}\" --proxy-bypass-list=\"localhost;127.0.0.1;[::1]\"";
                    finalArgs = string.IsNullOrWhiteSpace(finalArgs) ? proxyFlag : $"{finalArgs} {proxyFlag}";
                }

                StartDesktopWithEnvFallback(exePath, finalArgs, hijackPort);
            }

            string tag = hijackPort is int p && p > 0 ? $"（已强接管至监控桥 127.0.0.1:{p}）" : "";
            AppLog.Info($"[快速启动] 已启动 {displayName}：{exePath}{(withDebugPort ? "（带调试端口）" : "")}{tag}");
            toast?.Invoke(hijackPort is > 0 ? $"已打开 {displayName}（已强接管代理出口）" : $"已打开 {displayName}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"[快速启动] 启动 {displayName} 失败：{ex.Message}", ex);
            toast?.Invoke($"启动 {displayName} 失败：{ex.Message}");
            return false;
        }
    }

    private static void StartDesktopWithEnvFallback(string exePath, string arguments, int? hijackPort)
    {
        // Microsoft Store / MSIX 打包应用（如 OpenAI.Codex / Claude MSIX）：
        // 直接执行 WindowsApps\...\*.exe 会因缺少包身份被系统沙箱拦截，优先通过 shell:AppsFolder\{AUMID} 标准通道启动，
        // 网络流量由 netfilter2 内核驱动按 WindowsApps\包目录 透明规则自动全量接管。
        var aumid = ClientDiscoveryService.TryResolveMsixAppUserModelId(exePath);
        if (!string.IsNullOrWhiteSpace(aumid))
        {
            AppLog.Info($"[快速启动] 检测到 MSIX 打包应用，使用 AppsFolder 通道启动：{aumid}");
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{aumid}",
                UseShellExecute = true,
            });
            return;
        }

        var workDir = Path.GetDirectoryName(exePath) ?? "";
        if (hijackPort is int port && port > 0)
        {
            // 优先通过 UseShellExecute = false 注入进程级代理环境变量 + Chromium 参数，覆盖系统代理
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                };
                string httpUrl = $"http://127.0.0.1:{port}";
                string socksUrl = $"socks5://127.0.0.1:{port}";
                psi.Environment["HTTP_PROXY"] = httpUrl;
                psi.Environment["HTTPS_PROXY"] = httpUrl;
                psi.Environment["ALL_PROXY"] = socksUrl;
                psi.Environment["http_proxy"] = httpUrl;
                psi.Environment["https_proxy"] = httpUrl;
                psi.Environment["all_proxy"] = socksUrl;
                psi.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
                psi.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
                Process.Start(psi);
                return;
            }
            catch (Win32Exception ex)
            {
                // Microsoft Store / WindowsApps 受保护 MSIX 可执行文件偶发拒绝对直接创建子进程授权，平滑回退 Shell 启动
                AppLog.Debug($"[快速启动] 直接注入环境启动受限（{ex.Message}），回退 Shell 方式启动：{exePath}");
            }
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = workDir,
            UseShellExecute = true,
        });
    }
}
