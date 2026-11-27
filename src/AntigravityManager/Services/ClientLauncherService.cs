using System.Diagnostics;
using System.IO;
using System.Windows;
using AntigravityManager.App.Views.Dialogs;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace AntigravityManager.App.Services;

/// <summary>
/// 一键快速启动本机已安装的 AI 客户端（Antigravity Desktop / IDE / agy CLI / Claude / Codex）。
/// 1. 启动前检测进程代理状态：若需走代理且代理未启动或正在重连，弹出主题化 ProxyLaunchGuardDialog；
/// 2. 代理刚启动（无论是弹窗内一键开启还是用户刚手动点启动）均强制等待至少 2.0 秒驱动分流通道稳定期，
///    确保客户端首包 100% 走代理；
/// 3. Antigravity 桌面版在增强开启时自动附加仅本机可连的调试端口参数。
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

        if (!await EnsureProxyReadyIfRequiredAsync(name, requireProxyGuard: true, startProxyAsync, toast))
            return false;

        // 用户确认要打开之后、真正启动之前：需要时先关掉正在运行的客户端（带调试端口重启以启用增强）
        if (closeRunningFirst)
        {
            toast?.Invoke($"正在关闭 {name}…");
            await Task.Run(() => ProcessKiller.CloseTargetClientAsync(ideTarget: target == SwitchTarget.Ide));
        }

        string extraArgs = target == SwitchTarget.Classic ? DebugPortArgumentsFor(exePath) : "";
        return StartExecutable(name, exePath, isCli: target == SwitchTarget.Agy, extraArgs, toast);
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
        Action<string>? toast = null)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            toast?.Invoke($"{displayName} 未安装或路径无效，无法启动");
            return false;
        }

        if (!await EnsureProxyReadyIfRequiredAsync(displayName, requireProxyGuard, startProxyAsync, toast))
            return false;

        string extraArgs = !isCli ? DebugPortArgumentsFor(exePath) : "";
        return StartExecutable(displayName, exePath, isCli, extraArgs, toast);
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

    private static bool StartExecutable(
        string displayName,
        string exePath,
        bool isCli,
        string extraArguments,
        Action<string>? toast)
    {
        try
        {
            bool withDebugPort = !string.IsNullOrEmpty(extraArguments);
            if (isCli)
            {
                var workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
                    workDir = Path.GetDirectoryName(exePath) ?? "";

                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/K \"\"{exePath}\"\"",
                    WorkingDirectory = workDir,
                    UseShellExecute = true,
                });
            }
            else
            {
                // 增强功能开启时让 Antigravity 客户端开一个仅本机可连的调试端口，注入脚本经它进入界面
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = extraArguments,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                    UseShellExecute = true,
                });
            }

            AppLog.Info($"[快速启动] 已启动 {displayName}：{exePath}{(withDebugPort ? "（带调试端口）" : "")}");
            toast?.Invoke($"已打开 {displayName}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"[快速启动] 启动 {displayName} 失败：{ex.Message}", ex);
            toast?.Invoke($"启动 {displayName} 失败：{ex.Message}");
            return false;
        }
    }
}
