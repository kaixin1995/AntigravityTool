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

        // 单实例
        _singleInstanceMutex = new Mutex(true, @"Global\AntigravityAccountManager", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Antigravity Account Manager 已在运行中。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // 管理员检查（manifest 已声明 requireAdministrator，双保险提示）
        if (!AdminCheck.IsAdministrator())
        {
            var result = MessageBox.Show(
                "进程代理功能需要管理员权限。以普通权限继续将无法启动代理。\n\n仍要继续吗？",
                "权限提示", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (result != MessageBoxResult.OK)
            {
                Shutdown();
                return;
            }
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
