using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Common.Config;

namespace AntigravityManager.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDark))]
    [NotifyPropertyChangedFor(nameof(IsLight))]
    private string _theme = "dark";

    [ObservableProperty] private bool _autoRefreshEnabled = true;
    [ObservableProperty] private string _refreshIntervalMinutes = "30";
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _quietStart;
    [ObservableProperty] private bool _autoStartProxy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelfSystem))]
    [NotifyPropertyChangedFor(nameof(IsSelfUpstream))]
    [NotifyPropertyChangedFor(nameof(IsSelfDirect))]
    private string _selfProxyMode = SelfProxyModes.System;

    [ObservableProperty] private string _selfRouteSummaryText = "";
    [ObservableProperty] private string _ideExecutable = "";
    [ObservableProperty] private string _cliExecutable = "";
    [ObservableProperty] private string _classicExecutable = "";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _userAgentOverride = "";
    [ObservableProperty] private string _baselineUserAgent = HubFingerprint.Baseline();

    public event Action<string>? Toast;
    public event Action<string>? ThemeChanged;

    public bool IsDark => !string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsLight => string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsSelfSystem => string.Equals(SelfProxyMode, SelfProxyModes.System, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfUpstream => string.Equals(SelfProxyMode, SelfProxyModes.Upstream, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfDirect => string.Equals(SelfProxyMode, SelfProxyModes.Direct, StringComparison.OrdinalIgnoreCase);

    public void SyncThemeFromConfig()
    {
        Theme = string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
    }

    public void SyncProxyFromConfig()
    {
        if (AppServices.Config is null) return;
        SelfProxyMode = AppServices.Config.Proxy.EffectiveSelfProxyMode;
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
    }

    public void ReloadFromConfig()
    {
        if (AppServices.Config is null) return;
        var c = AppServices.Config;
        Theme = string.Equals(c.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        AutoRefreshEnabled = c.AutoRefresh.Enabled;
        RefreshIntervalMinutes = c.AutoRefresh.IntervalMinutes.ToString();
        AutoStart = c.General.AutoStart;
        QuietStart = c.General.QuietStart;
        AutoStartProxy = c.General.AutoStartProxy;
        SelfProxyMode = c.Proxy.EffectiveSelfProxyMode;
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
        IdeExecutable = c.Paths.IdeExecutable ?? "";
        CliExecutable = c.Paths.CliExecutable ?? "";
        ClassicExecutable = c.Paths.ClassicExecutable ?? "";
        DataDirectory = Core.Common.Utils.AppPaths.DataDirectory;
        UserAgentOverride = c.UserAgent?.Override ?? "";
        BaselineUserAgent = HubFingerprint.Baseline();
    }

    [RelayCommand]
    public void SetSelfProxyMode(string mode)
    {
        if (AppServices.Config is null) return;
        var normalized = SelfProxyModes.Normalize(mode);
        SelfProxyMode = normalized;
        AppServices.SetSelfProxyMode(normalized);
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
        Toast?.Invoke(normalized switch
        {
            SelfProxyModes.Upstream => "本程序自身已切为「上游 SOCKS5」",
            SelfProxyModes.Direct => "本程序自身已切为「强制直连」",
            _ => "本程序自身已切为「跟随系统代理」",
        });
    }

    [RelayCommand]
    public void SetTheme(string t)
    {
        var normalized = string.Equals(t, "light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        Theme = normalized.ToLowerInvariant();
        ThemeChanged?.Invoke(normalized);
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
    public void BrowseClassic()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择经典款 Antigravity 主程序",
        };
        if (dlg.ShowDialog() == true) ClassicExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void OpenDataFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = DataDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Toast?.Invoke(ex.Message); }
    }

    [RelayCommand]
    public void Save()
    {
        // 1. 先做全量校验，失败时绝不污染内存配置和系统计划任务
        var ua = string.IsNullOrWhiteSpace(UserAgentOverride) ? null : UserAgentOverride.Trim();
        if (ua is not null && !HubFingerprint.IsValidPair(ua))
        {
            Toast?.Invoke("UA 覆写非法：必须包含 antigravity/hub 签名与 cl= 数字（版本与 CL 成对同源）");
            return;
        }
        int interval = int.TryParse(RefreshIntervalMinutes, out var mi) ? Math.Clamp(mi, 1, 1440) : 30;
        RefreshIntervalMinutes = interval.ToString();

        // 2. 应用开机自启计划任务（仅在状态变化时调用 schtasks）
        var c = AppServices.Config;
        string? autoStartWarning = null;
        if (c.General.AutoStart != AutoStart)
        {
            if (!Services.AutoStartService.SetEnabled(AutoStart, out var err))
            {
                autoStartWarning = err;
                AutoStart = c.General.AutoStart; // 回滚 UI 勾选
            }
            else
            {
                c.General.AutoStart = AutoStart;
            }
        }

        // 3. 写入配置并保存（触发 ConfigSaved 事件热重建定时器与代理客户端）
        c.AutoRefresh.Enabled = AutoRefreshEnabled;
        c.AutoRefresh.IntervalMinutes = interval;
        c.General.QuietStart = QuietStart;
        c.General.AutoStartProxy = AutoStartProxy;
        c.Proxy.SetSelfProxyMode(SelfProxyMode);
        c.Paths.IdeExecutable = string.IsNullOrWhiteSpace(IdeExecutable) ? null : IdeExecutable.Trim();
        c.Paths.CliExecutable = string.IsNullOrWhiteSpace(CliExecutable) ? null : CliExecutable.Trim();
        c.Paths.ClassicExecutable = string.IsNullOrWhiteSpace(ClassicExecutable) ? null : ClassicExecutable.Trim();
        c.UserAgent ??= new UserAgentConfig();
        c.UserAgent.Override = ua;
        c.UserAgent.Saved = ua;

        AppServices.SaveConfig();
        Toast?.Invoke(autoStartWarning is null
            ? "设置已保存并立即生效"
            : $"设置已保存（开机自启未生效：{autoStartWarning}）");
    }
}
