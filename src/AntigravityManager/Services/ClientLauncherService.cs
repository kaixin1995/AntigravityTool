using System.Diagnostics;
using System.IO;
using System.Windows;
using Core.Accounts.Switching;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace AntigravityManager.App.Services;

/// <summary>
/// 一键快速启动本机已安装的 Antigravity 客户端（Desktop / IDE / agy CLI）。
/// 启动前检测进程代理状态：若未启动或正在重连，弹窗提醒用户优先开启进程代理再打开客户端。
/// </summary>
public static class ClientLauncherService
{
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

        // 启动前强制校验进程代理状态（未开启或重连中时弹窗提醒）
        var proxyState = AppServices.Proxy?.State ?? ProxyState.Stopped;
        if (proxyState != ProxyState.Started)
        {
            bool isReconnecting = proxyState == ProxyState.Reconnecting;
            var title = isReconnecting ? "进程代理正在重连" : "进程代理未开启";
            var prompt = isReconnecting
                ? $"检测到进程代理当前处于断线重连中，直接打开 {name} 可能无法访问 Google 服务。\n\n"
                  + "• 点击「是」：立即尝试重新启动进程代理并打开程序\n"
                  + "• 点击「否」：暂不等待，直接打开程序\n"
                  + "• 点击「取消」：取消启动"
                : $"检测到进程代理尚未启动，直接打开 {name} 可能无法访问 Google 服务。\n\n"
                  + "• 点击「是」：先启动进程代理，再打开程序（推荐）\n"
                  + "• 点击「否」：不开代理，直接打开程序\n"
                  + "• 点击「取消」：取消启动";

            var choice = MessageBox.Show(
                prompt,
                title,
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Yes);

            if (choice == MessageBoxResult.Cancel)
                return false;

            if (choice == MessageBoxResult.Yes)
            {
                if (isReconnecting)
                {
                    try { await Task.Run(() => AppServices.Proxy?.Stop()); } catch { /* ignore */ }
                }

                await startProxyAsync();

                if ((AppServices.Proxy?.State ?? ProxyState.Stopped) != ProxyState.Started)
                {
                    toast?.Invoke($"进程代理未能启动，已取消打开 {name}；请先在「进程代理」页检查上游配置");
                    return false;
                }
            }
        }

        try
        {
            if (target == SwitchTarget.Agy)
            {
                // CLI 工具在交互式终端窗口中打开，避免执行完立刻闪退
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
            toast?.Invoke($"正在启动 {name}…");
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
