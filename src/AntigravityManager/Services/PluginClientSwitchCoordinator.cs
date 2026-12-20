using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Proxy.Controller;

namespace AntigravityManager.App.Services;

/// <summary>
/// 多插件桌面端切号进程生命周期协调器（Codex Desktop / Cursor / Devin / Windsurf）：
/// 与 Antigravity 全端切号保持一致的事务纪律：
/// 1. 仅检测并安全关闭当前正在运行的目标桌面端进程（绝不误杀 CLI 终端或本程序自身）；
/// 2. 轮询等待目标进程彻底退出 + 350ms 稳定期，确保 auth.json / state.vscdb SQLite 锁彻底释放；
/// 3. 执行凭据与独立设备指纹原子写入；
/// 4. 仅重新拉起切号前原本处于打开状态的桌面端（原生兼容 MSIX AppsFolder 启动与监控桥代理强接管；原本未打开绝不自动拉起）。
/// </summary>
public static class PluginClientSwitchCoordinator
{
    public sealed record DesktopSwitchOutcome(
        bool Success,
        string Message,
        bool WasDesktopRunning,
        bool Relaunched);

    public static async Task<DesktopSwitchOutcome> ExecuteWithDesktopLifecycleAsync(
        string toolId,
        Func<(bool Success, string Message)> switchAction,
        CancellationToken ct = default)
    {
        var normalized = (toolId ?? "").Trim().ToLowerInvariant();
        string displayName = GetDesktopDisplayName(normalized);

        // 1. 探测目标桌面端运行态与可执行路径
        var running = await Task.Run(() => FindRunningDesktopProcesses(normalized), ct).ConfigureAwait(false);
        bool wasRunning = running.Pids.Count > 0;
        string? relaunchPath = ResolveDesktopExecutablePath(normalized, running.PrimaryExePath);

        // 2. 若桌面端正在运行，先完整关闭并等待释放文件 / SQLite 锁
        if (wasRunning)
        {
            await Task.Run(() => CloseProcessesAndWaitAsync(normalized, running.Pids, ct), ct).ConfigureAwait(false);
            try { await Task.Delay(350, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* ignore */ }
        }

        // 3. 原子执行凭据与设备指纹切换
        var (ok, baseMessage) = await Task.Run(switchAction, ct).ConfigureAwait(false);
        if (!ok)
            return new DesktopSwitchOutcome(false, baseMessage, wasRunning, Relaunched: false);

        // 4. 仅重新拉起切号前原本处于运行态的桌面端（原本未打开绝不自动拉起）
        if (!wasRunning)
        {
            return new DesktopSwitchOutcome(
                true,
                $"{baseMessage} · {displayName} 当前未运行，下次打开即生效",
                WasDesktopRunning: false,
                Relaunched: false);
        }

        bool relaunched = TryRelaunchDesktopSilently(displayName, relaunchPath);
        string suffix = relaunched
            ? $" · 已自动关闭并重新打开 {displayName}"
            : $" · 已关闭 {displayName} 并写入新凭据，未能定位启动路径，请手动打开";

        return new DesktopSwitchOutcome(true, baseMessage + suffix, WasDesktopRunning: true, Relaunched: relaunched);
    }

    public static string? ResolveDesktopExecutablePath(string toolId, string? fallbackRunningPath = null)
    {
        var normalized = (toolId ?? "").Trim().ToLowerInvariant();
        try
        {
            if (normalized == ToolPluginRegistry.CodexId)
            {
                var disc = ClientDiscoveryService.Discover(AppServices.Config);
                if (IsValidLaunchTarget(disc.EffectiveCodexDesktop.PrimaryPath))
                    return disc.EffectiveCodexDesktop.PrimaryPath;
            }
            else
            {
                var targets = ClientDiscoveryService.DiscoverInstalledPluginTargets(AppServices.Config, AppServices.ToolPlugins);
                string key = normalized switch
                {
                    ToolPluginRegistry.CursorId => "cursor-desktop",
                    ToolPluginRegistry.DevinId => "devin-desktop",
                    ToolPluginRegistry.WindsurfId => "windsurf-desktop",
                    _ => $"{normalized}-desktop",
                };
                if (targets.TryGetValue(key, out var found) && IsValidLaunchTarget(found.PrimaryPath))
                    return found.PrimaryPath;

                // 兜底：即使在测试或未刷新缓存时也按蓝图直接扫描一次
                var manifest = ToolPluginRegistry.FindBuiltin(normalized);
                var bp = manifest?.Targets.FirstOrDefault(t => !t.IsCli);
                if (bp is not null)
                {
                    var local = AppServices.ToolPlugins?.LoadToolSettings(normalized, AppServices.Config);
                    string? manual = local?.Targets.TryGetValue(bp.TargetKey, out var uCfg) == true ? uCfg.ManualPath : null;
                    var generic = ClientDiscoveryService.DiscoverGenericTarget(bp, manual);
                    if (IsValidLaunchTarget(generic.PrimaryPath))
                        return generic.PrimaryPath;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[{normalized}] 探测桌面端启动路径失败：{ex.Message}");
        }

        return IsValidLaunchTarget(fallbackRunningPath) ? fallbackRunningPath : null;
    }

    private static (List<int> Pids, string? PrimaryExePath) FindRunningDesktopProcesses(string toolId)
    {
        var pids = new List<int>();
        string? primaryExe = null;
        int selfPid = Environment.ProcessId;

        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; } catch { continue; }

                    if (!IsCandidateProcessName(toolId, name)) continue;

                    string? exePath = null;
                    try { exePath = p.MainModule?.FileName; } catch { /* 权限受限时仅按进程名判断 */ }

                    if (!IsTargetDesktopProcess(toolId, name, exePath, out bool isHelper))
                        continue;

                    pids.Add(p.Id);
                    if (!isHelper && primaryExe is null && !string.IsNullOrWhiteSpace(exePath))
                        primaryExe = exePath;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[{toolId}] 扫描运行中桌面进程异常：{ex.Message}");
        }

        return (pids.Distinct().ToList(), primaryExe);
    }

    private static bool IsCandidateProcessName(string toolId, string processName)
    {
        return toolId switch
        {
            ToolPluginRegistry.CodexId =>
                processName.Equals("Codex", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase),
            ToolPluginRegistry.CursorId =>
                processName.Equals("Cursor", StringComparison.OrdinalIgnoreCase),
            ToolPluginRegistry.DevinId =>
                processName.Equals("Devin", StringComparison.OrdinalIgnoreCase)
                || processName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase),
            ToolPluginRegistry.WindsurfId =>
                processName.Equals("Windsurf", StringComparison.OrdinalIgnoreCase)
                || processName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static bool IsTargetDesktopProcess(string toolId, string processName, string? exePath, out bool isHelper)
    {
        isHelper = false;
        var path = exePath ?? "";

        switch (toolId)
        {
            case ToolPluginRegistry.CodexId:
                // MSIX 版 OpenAI.Codex 主进程有时名为 ChatGPT.exe 或 Codex.exe，精准按 OpenAI.Codex 包路径识别
                if (path.Contains("OpenAI.ChatGPT-Desktop", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("Codex Desktop", StringComparison.OrdinalIgnoreCase))
                    return true;
                // 排除 CLI 路径（如 ~/.local/bin/codex.exe, ~/.cargo/bin/codex.exe, @openai/codex/vendor/...）
                if (path.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase)
                    || path.Contains(@"\.cargo\bin\", StringComparison.OrdinalIgnoreCase)
                    || path.Contains(@"\.codex\bin\", StringComparison.OrdinalIgnoreCase)
                    || path.Contains(@"@openai\codex", StringComparison.OrdinalIgnoreCase)
                    || path.Contains(@"\scoop\", StringComparison.OrdinalIgnoreCase))
                    return false;
                // 若读取不到路径且进程名严格为 Codex（WindowsApps MSIX 有时拒绝 MainModule），仅接受首字母大写/纯桌面端进程名
                return processName.Equals("Codex", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(path);

            case ToolPluginRegistry.CursorId:
                return processName.Equals("Cursor", StringComparison.OrdinalIgnoreCase);

            case ToolPluginRegistry.DevinId:
                if (processName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                {
                    isHelper = true;
                    return path.Contains(@"\Devin\", StringComparison.OrdinalIgnoreCase);
                }
                return processName.Equals("Devin", StringComparison.OrdinalIgnoreCase);

            case ToolPluginRegistry.WindsurfId:
                if (processName.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                {
                    isHelper = true;
                    return path.Contains(@"\Windsurf\", StringComparison.OrdinalIgnoreCase)
                        || path.Contains(@"\Codeium\", StringComparison.OrdinalIgnoreCase);
                }
                return processName.Equals("Windsurf", StringComparison.OrdinalIgnoreCase);

            default:
                return false;
        }
    }

    private static async Task CloseProcessesAndWaitAsync(string toolId, IReadOnlyList<int> pids, CancellationToken ct)
    {
        int killed = 0;
        foreach (var pid in pids)
        {
            if (pid <= 0 || pid == Environment.ProcessId) continue;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    killed++;
                }
            }
            catch { /* 进程可能已先一步退出 */ }
        }

        if (killed == 0) return;

        var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try { await Task.Delay(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var remaining = FindRunningDesktopProcesses(toolId).Pids;
            if (remaining.Count == 0) break;
        }

        AppLog.Info($"[切号协调] 已安全关闭 {GetDesktopDisplayName(toolId)}（终止 {killed} 个进程树）");
    }

    /// <summary>切号后静默重新拉起桌面端（不弹代理确认模态框；支持 MSIX 与监控桥强接管）。</summary>
    public static bool TryRelaunchDesktopSilently(string displayName, string? exePath)
    {
        if (!IsValidLaunchTarget(exePath)) return false;

        try
        {
            var aumid = ClientDiscoveryService.TryResolveMsixAppUserModelId(exePath);
            if (!string.IsNullOrWhiteSpace(aumid))
            {
                AppLog.Info($"[切号协调] 经 AppsFolder 重启 MSIX 客户端 {displayName}：{aumid}");
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"shell:AppsFolder\\{aumid}",
                    UseShellExecute = true,
                });
                return true;
            }

            int? hijackPort = ResolveActiveHijackRelayPort();
            string args = hijackPort is int port && port > 0
                ? $"--proxy-server=\"http://127.0.0.1:{port}\" --proxy-bypass-list=\"localhost;127.0.0.1;[::1]\""
                : "";
            var workDir = Path.GetDirectoryName(exePath) ?? "";

            if (hijackPort is int p && p > 0)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath!,
                        Arguments = args,
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                    };
                    string httpUrl = $"http://127.0.0.1:{p}";
                    string socksUrl = $"socks5://127.0.0.1:{p}";
                    psi.Environment["HTTP_PROXY"] = httpUrl;
                    psi.Environment["HTTPS_PROXY"] = httpUrl;
                    psi.Environment["ALL_PROXY"] = socksUrl;
                    psi.Environment["http_proxy"] = httpUrl;
                    psi.Environment["https_proxy"] = httpUrl;
                    psi.Environment["all_proxy"] = socksUrl;
                    psi.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
                    psi.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
                    Process.Start(psi);
                    AppLog.Info($"[切号协调] 已强接管重启 {displayName}（监控桥 :{p}）：{exePath}");
                    return true;
                }
                catch (Win32Exception ex)
                {
                    AppLog.Debug($"[切号协调] 环境注入重启受限（{ex.Message}），回退 Shell 启动：{exePath}");
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = exePath!,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = true,
            });
            AppLog.Info($"[切号协调] 已重新启动 {displayName}：{exePath}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[切号协调] 重新启动 {displayName} 失败：{ex.Message}");
            return false;
        }
    }

    private static int? ResolveActiveHijackRelayPort()
    {
        if (AppServices.Config?.Proxy?.ForceHijackAppProxy == false) return null;
        if (AppServices.Proxy?.State != ProxyState.Started) return null;
        return AppServices.Proxy.ActiveRelayPort is > 0 ? AppServices.Proxy.ActiveRelayPort : null;
    }

    private static bool IsValidLaunchTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return File.Exists(path)
            || (Directory.Exists(path) && !string.IsNullOrEmpty(ClientDiscoveryService.TryResolveMsixAppUserModelId(path)));
    }

    private static string GetDesktopDisplayName(string toolId) => toolId switch
    {
        ToolPluginRegistry.CodexId => "Codex Desktop",
        ToolPluginRegistry.CursorId => "Cursor Desktop",
        ToolPluginRegistry.DevinId => "Devin Desktop",
        ToolPluginRegistry.WindsurfId => "Windsurf Desktop",
        _ => toolId,
    };
}
