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
    private SingleInstance? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ===== 管理员权限保障（第一优先）=====
        if (!AdminCheck.IsAdministrator())
        {
            if (TryRelaunchAsAdmin(e.Args))
            {
                Shutdown(0);
                return;
            }

            MessageBox.Show(
                "Antigravity Account Manager 需要以管理员身份运行\n（进程代理需要安装 netfilter2 驱动并拦截系统网络流量）。\n\n未获得管理员授权，程序即将退出。请重新启动并在 UAC 弹窗中选择「是」。",
                "需要管理员权限", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        // ===== 单实例（使用 Core.Common.Utils.SingleInstance，退出时可靠释放）=====
        _singleInstance = new SingleInstance();
        if (!_singleInstance.TryAcquire())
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
        ApplyThemeResource(string.Equals(AppServices.Config.Theme, "light", StringComparison.OrdinalIgnoreCase)
            ? "Light" : "Dark");

        var window = new MainWindow();
        MainWindow = window;
        // 无论是否静默启动，先初始化托盘、定时刷新与代理自启
        window.InitializeRuntime();
        if (!AppServices.Config.General.QuietStart)
        {
            window.Show();
        }
    }

    public static void ApplyThemeResource(string themeName)
    {
        var normalized = string.Equals(themeName, "light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        var app = Current;
        if (app is null) return;
        var dict = app.Resources.MergedDictionaries;
        // 只替换 Dark.xaml / Light.xaml，绝不误删 Controls.xaml
        var old = dict.FirstOrDefault(d =>
            d.Source?.OriginalString is { } src &&
            (src.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase)
             || src.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase)));
        if (old is not null) dict.Remove(old);
        dict.Insert(0, new ResourceDictionary { Source = new Uri($"Themes/{normalized}.xaml", UriKind.Relative) });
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
                Verb = "runas",
            };

            if (!string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                startInfo.FileName = exe;
            }
            else
            {
                var entry = Assembly.GetEntryAssembly();
                var exeName = (entry?.GetName().Name ?? "AntigravityManager") + ".exe";
                var candidate = Path.Combine(AppContext.BaseDirectory, exeName);
                if (!File.Exists(candidate)) return false;
                startInfo.FileName = candidate;
            }

            foreach (var a in args)
                startInfo.ArgumentList.Add(a);

            Process.Start(startInfo);
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Error($"提权重启失败：{ex.Message}", ex);
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { AppServices.Proxy?.Stop(); } catch { }
        try { AppServices.TrafficStats?.Dispose(); } catch { }
        AppLog.Shutdown();
        _singleInstance?.Dispose();
        _singleInstance = null;
        base.OnExit(e);
    }
}
