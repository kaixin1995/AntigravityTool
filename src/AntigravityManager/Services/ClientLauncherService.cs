using System.Diagnostics;
using System.IO;
using System.Windows;
using AntigravityManager.App.Views.Dialogs;
using Core.Accounts.Switching;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace AntigravityManager.App.Services;

/// <summary>
/// 一键快速启动本机已安装的 Antigravity 客户端（Desktop / IDE / agy CLI）。
/// 1. 启动前检测进程代理状态：若未启动或正在重连，弹出主题化 ProxyLaunchGuardDialog；
/// 2. 代理刚启动（无论是弹窗内一键开启还是用户刚手动点启动）均强制等待至少 2.0 秒驱动分流通道稳定期，
///    确保客户端首包（DNS 与 loadCodeAssist）100% 走代理，杜绝“刚开代理就启动软件导致拉不到模型”。
/// </summary>
public static class ClientLauncherService
{
    public const int MinimumPostStartSettleMs = 2000;

    public static async Task<bool> LaunchAsync(
        SwitchTarget target,
        string? exePath,
        Func<Task> startProxyAsync,
        Action<string>? toast = null)
    {
        var name = SwitchService.TargetName(target);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            toast?.Invoke($"{name} 未安装或路径无效，无法启动");
            return false;
        }

        var proxyState = AppServices.Proxy?.State ?? ProxyState.Stopped;
        if (proxyState != ProxyState.Started)
        {
            bool isReconnecting = proxyState == ProxyState.Reconnecting;
            var dlg = new ProxyLaunchGuardDialog(name, isReconnecting, startProxyAsync, MinimumPostStartSettleMs);
            if (Application.Current?.MainWindow is { IsVisible: true } owner)
                dlg.Owner = owner;

            var ok = dlg.ShowDialog();
            if (ok != true || dlg.Choice == ProxyLaunchGuardChoice.Cancel)
                return false;
        }
        else
        {
            // 用户刚手动点击「启动代理」随即立刻点「快速启动」：自动补足剩余的 2 秒驱动通道稳定期
            var startedAt = AppServices.Proxy?.LastStartedAt;
            if (startedAt.HasValue)
            {
                var elapsedMs = (DateTimeOffset.UtcNow - startedAt.Value).TotalMilliseconds;
                int remainMs = (int)Math.Ceiling(MinimumPostStartSettleMs - elapsedMs);
                if (remainMs > 80)
                {
                    toast?.Invoke($"进程代理刚启动，正在等待拦截通道稳定（{remainMs / 1000.0:0.0}s）后打开 {name}…");
                    await Task.Delay(remainMs);
                    if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
                    {
                        toast?.Invoke($"进程代理未能保持运行，已取消打开 {name}");
                        return false;
                    }
                }
            }
        }

        try
        {
            if (target == SwitchTarget.Agy)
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
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                    UseShellExecute = true,
                });
            }

            AppLog.Info($"[快速启动] 已启动 {name}：{exePath}");
            toast?.Invoke($"已打开 {name}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"[快速启动] 启动 {name} 失败：{ex.Message}", ex);
            toast?.Invoke($"启动 {name} 失败：{ex.Message}");
            return false;
        }
    }
}
