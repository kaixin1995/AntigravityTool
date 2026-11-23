using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using AntigravityManager.App.Services;
using Core.Common.Logging;
using Core.Common.Utils;

namespace AntigravityManager.App;

public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private MainWindow? _mainWindow;
    private int _exitStarted;
    private int _cleanupCompleted;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // ===== 全局异常兜底（防止偶发 UI/异步异常导致静默闪退，并完整记录日志）=====
        RegisterGlobalExceptionHandlers();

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
            Shutdown(0);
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
            ReleaseProcessResources();
            Shutdown(1);
            return;
        }

        // 应用保存的主题（使用绝对 Pack URI，单文件发布 100% 可靠）
        ApplyThemeResource(string.Equals(AppServices.Config.Theme, "light", StringComparison.OrdinalIgnoreCase)
            ? "Light" : "Dark");

        SessionEnding += (_, _) => BeginCleanExit();

        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;
        // 无论是否静默启动，先初始化托盘、定时刷新与代理自启
        _mainWindow.InitializeRuntime();
        if (!AppServices.Config.General.QuietStart)
        {
            _mainWindow.Show();
        }
    }

    /// <summary>
    /// 统一干净退出入口（托盘点击「退出」或系统关机调用）：
    /// 1. UI 线程瞬间隐藏窗口、释放托盘与全部定时器、关闭子窗口（绝不假死）；
    /// 2. 后台线程限时停止原生代理并释放 HTTP 连接池/日志/单实例互斥体；
    /// 3. 优雅 Shutdown + OnExit 强制收尾，杜绝任何僵尸进程或残留线程。
    /// </summary>
    public void BeginCleanExit()
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) != 0) return;

        // UI 阶段：立刻释放窗口/托盘/定时器，保证视觉零延迟且无残留图标
        try { _mainWindow?.PrepareForExit(); } catch { }

        // 关闭所有可能打开的子弹窗（例如 AddAccountDialog，确保释放 OAuthCallbackServer 端口）
        try
        {
            foreach (Window w in Windows.OfType<Window>().ToList())
            {
                if (ReferenceEquals(w, _mainWindow)) continue;
                try { w.Close(); } catch { }
            }
        }
        catch { /* ignore */ }

        // 后台线程完成阻塞式清理（如原生 aio_free），避免卡死 WPF UI 线程
        _ = Task.Run(() =>
        {
            ReleaseProcessResources();
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    try { _mainWindow?.ForceCloseForExit(); } catch { }
                    try { Shutdown(0); } catch { Environment.Exit(0); }
                });
            }
            catch
            {
                Environment.Exit(0);
            }
        });
    }

    private void ReleaseProcessResources()
    {
        if (Interlocked.Exchange(ref _cleanupCompleted, 1) != 0) return;
        AppLog.Info("应用正在退出，释放所有资源…");
        try { AppServices.ShutdownAll(proxyStopTimeoutMs: 3000); } catch { }
        try { AppLog.Shutdown(); } catch { }
        try { _singleInstance?.Dispose(); } catch { }
        _singleInstance = null;
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Error($"未捕获的 UI 线程异常：{args.Exception.Message}", args.Exception);
            if (Volatile.Read(ref _exitStarted) != 0)
            {
                args.Handled = true;
                return;
            }
            try
            {
                MessageBox.Show(
                    $"操作发生异常，已自动记录到日志：\n\n{args.Exception.Message}",
                    "运行异常", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* ignore */ }
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppLog.Error($"未捕获的致命异常：{ex.Message}", ex);
            ReleaseProcessResources();
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Warn($"后台异步任务异常：{args.Exception.GetBaseException().Message}");
            args.SetObserved();
        };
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
        var packUri = new Uri($"pack://application:,,,/AntigravityManager;component/Themes/{normalized}.xaml", UriKind.Absolute);
        dict.Insert(0, new ResourceDictionary { Source = packUri });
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
        try { _mainWindow?.PrepareForExit(); } catch { }
        ReleaseProcessResources();
        base.OnExit(e);

        // 所有托管/原生/托盘/日志/互斥体均已显式释放；
        // 调用 Environment.Exit 兜底终结 WinForms 隐形消息窗口或原生 DLL 残留工作线程，确保 100% 干净退出
        Environment.Exit(e.ApplicationExitCode);
    }
}
