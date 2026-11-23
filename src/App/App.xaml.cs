using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using AntigravityManager.App.Services;
using Core.Common.Logging;
using Core.Common.Utils;

namespace AntigravityManager.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ===== 管理员权限保障（第一优先）=====
        // app.manifest 已声明 requireAdministrator（双击启动由 UAC 自动提权）；
        // 这里兜底处理其他启动方式（命令行 / dotnet run / 第三方拉起）：
        // 非管理员时自动以 runas 重启自身触发 UAC，本实例退出。
        if (!AdminCheck.IsAdministrator())
        {
            if (TryRelaunchAsAdmin(e.Args))
            {
                Shutdown(0);
                return;
            }

            // 用户在 UAC 中点了「否」或提权失败：明确退出，绝不以降级权限继续
            MessageBox.Show(
                "Antigravity Account Manager 需要以管理员身份运行\n（进程代理需要安装 netfilter2 驱动并拦截系统网络流量）。\n\n未获得管理员授权，程序即将退出。请重新启动并在 UAC 弹窗中选择「是」。",
                "需要管理员权限", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        // ===== 单实例（提权重启后再检查，避免新旧实例竞争互斥体）=====
        _singleInstanceMutex = new Mutex(true, @"Global\AntigravityAccountManager", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Antigravity Account Manager 已在运行中。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            AppServices.Initialize();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"初始化失败：{ex.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
            AppLog.Error("初始化失败", ex);
            Shutdown();
            return;
        }

        // 应用保存的主题
        ApplySavedTheme();

        var window = new MainWindow();
        window.Show();
    }

    /// <summary>
    /// 以管理员身份重启自身（runas 触发 UAC）。返回 false 表示用户取消或提权失败。
    /// </summary>
    private static bool TryRelaunchAsAdmin(IReadOnlyList<string> args)
    {
        try
        {
            var exe = Environment.ProcessPath;
            var startInfo = new ProcessStartInfo
            {
                UseShellExecute = true,
                Verb = "runas", // 触发 UAC 提权
            };

            if (!string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.FileName = exe;
            }
            else
            {
                // 兜底：dotnet <dll> 等宿主场景，定位同目录的应用 apphost exe
                var entry = Assembly.GetEntryAssembly();
                var exeName = (entry?.GetName().Name ?? "AntigravityManager") + ".exe";
                var candidate = Path.Combine(AppContext.BaseDirectory, exeName);
                if (!File.Exists(candidate)) return false;
                startInfo.FileName = candidate;
            }

            foreach (var a in args)
                startInfo.ArgumentList.Add(a);

            Process.Start(startInfo);
            AppLog.Info("检测到非管理员运行，已发起 UAC 提权重启");
            return true;
        }
        catch (Win32Exception)
        {
            // ERROR_CANCELLED（1223）：用户在 UAC 弹窗点击「否」
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Error($"提权重启失败：{ex.Message}", ex);
            return false;
        }
    }

    private void ApplySavedTheme()
    {
        var theme = string.Equals(AppServices.Config.Theme, "light", StringComparison.OrdinalIgnoreCase)
            ? "Light" : "Dark";
        var dict = Resources.MergedDictionaries;
        var old = dict.FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/") == true);
        if (old is not null) dict.Remove(old);
        dict.Insert(0, new ResourceDictionary { Source = new Uri($"Themes/{theme}.xaml", UriKind.Relative) });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
