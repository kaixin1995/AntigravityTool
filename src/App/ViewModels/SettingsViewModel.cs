using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Config;
using Core.Common.Logging;

namespace AntigravityManager.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty] private string _theme = "dark";
    [ObservableProperty] private bool _autoRefreshEnabled = true;
    [ObservableProperty] private string _refreshIntervalMinutes = "30";
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _autoStartProxy;
    [ObservableProperty] private bool _manageThroughProxy;
    [ObservableProperty] private string _ideExecutable = "";
    [ObservableProperty] private string _cliExecutable = "";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _userAgentOverride = "";

    public event Action<string>? Toast;
    public event Action<string>? ThemeChanged;

    public bool IsDark => !string.Equals(AppServices.Config.Theme, "light", StringComparison.OrdinalIgnoreCase);

    public void ReloadFromConfig()
    {
        var c = AppServices.Config;
        Theme = c.Theme;
        AutoRefreshEnabled = c.AutoRefresh.Enabled;
        RefreshIntervalMinutes = c.AutoRefresh.IntervalMinutes.ToString();
        AutoStart = c.General.AutoStart;
        AutoStartProxy = c.General.AutoStartProxy;
        ManageThroughProxy = c.Proxy.ManageThroughProxy;
        IdeExecutable = c.Paths.IdeExecutable ?? "";
        CliExecutable = c.Paths.CliExecutable ?? "";
        DataDirectory = Core.Common.Utils.AppPaths.DataDirectory;
        UserAgentOverride = c.UserAgent?.Override ?? "";
    }

    [RelayCommand]
    public void SetTheme(string t)
    {
        ThemeChanged?.Invoke(t);
        Theme = t;
    }

    [RelayCommand]
    public void BrowseIde()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择 Antigravity IDE 主程序",
        };
        if (dlg.ShowDialog() == true) IdeExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void BrowseCli()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择 agy CLI 程序",
        };
        if (dlg.ShowDialog() == true) CliExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void OpenDataFolder()
    {
        try { System.Diagnostics.Process.Start("explorer.exe", DataDirectory); }
        catch (Exception ex) { Toast?.Invoke(ex.Message); }
    }

    [RelayCommand]
    public void Save()
    {
        var c = AppServices.Config;
        c.AutoRefresh.Enabled = AutoRefreshEnabled;
        c.AutoRefresh.IntervalMinutes = int.TryParse(RefreshIntervalMinutes, out var mi) ? Math.Clamp(mi, 1, 1440) : 30;
        c.General.AutoStart = AutoStart;
        Services.AutoStartService.SetEnabled(AutoStart);
        c.General.AutoStartProxy = AutoStartProxy;
        c.Proxy.ManageThroughProxy = ManageThroughProxy;
        c.Paths.IdeExecutable = string.IsNullOrWhiteSpace(IdeExecutable) ? null : IdeExecutable;
        c.Paths.CliExecutable = string.IsNullOrWhiteSpace(CliExecutable) ? null : CliExecutable;

        var ua = string.IsNullOrWhiteSpace(UserAgentOverride) ? null : UserAgentOverride.Trim();
        if (ua is not null && !Core.Accounts.GoogleApi.HubFingerprint.IsValidPair(ua))
        {
            Toast?.Invoke("UA 覆写非法：必须包含 antigravity/hub 签名与 cl= 数字（版本与 CL 成对同源）");
            return;
        }
        c.UserAgent ??= new UserAgentConfig();
        c.UserAgent.Override = ua;
        c.UserAgent.Saved = ua;

        AppServices.SaveConfig();
        Toast?.Invoke("设置已保存");
    }
}
