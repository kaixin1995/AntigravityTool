using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Common.Config;

namespace AntigravityManager.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    public LogsViewModel? Logs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneralTab))]
    [NotifyPropertyChangedFor(nameof(IsLogsTab))]
    private string _activeSubTab = "general";

    public bool IsGeneralTab => !string.Equals(ActiveSubTab, "logs", StringComparison.OrdinalIgnoreCase);
    public bool IsLogsTab => string.Equals(ActiveSubTab, "logs", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    public void SetSubTab(string? tab)
    {
        ActiveSubTab = string.Equals(tab, "logs", StringComparison.OrdinalIgnoreCase) ? "logs" : "general";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDark))]
    [NotifyPropertyChangedFor(nameof(IsLight))]
    private string _theme = "dark";

    [ObservableProperty] private bool _autoRefreshEnabled = true;
    [ObservableProperty] private string _refreshIntervalMinutes = "5";
    [ObservableProperty] private string _refreshConcurrency = "5";
    [ObservableProperty] private string _refreshSlideDelayMs = "200";
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _quietStart;
    [ObservableProperty] private bool _autoStartProxy;
    [ObservableProperty] private bool _autoRestartOnHotSwitchFail = true;
    [ObservableProperty] private string _dataRetentionDays = "30";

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

    public void SyncAutoRefreshFromConfig()
    {
        if (AppServices.Config is null) return;
        AutoRefreshEnabled = AppServices.Config.AutoRefresh.Enabled;
        RefreshIntervalMinutes = AppServices.Config.AutoRefresh.IntervalMinutes.ToString();
    }

    [RelayCommand]
    public void SetRefreshIntervalPreset(string minutesText)
    {
        if (!int.TryParse(minutesText, out var minutes)) return;
        AutoRefreshEnabled = true;
        RefreshIntervalMinutes = Math.Clamp(minutes, 1, 1440).ToString();
    }

    [RelayCommand]
    public void SetRetentionPreset(string daysText)
    {
        if (!int.TryParse(daysText, out var days)) return;
        DataRetentionDays = Math.Clamp(days, 1, 365).ToString();
    }

    [RelayCommand]
    public void PruneExpiredData()
    {
        int days = int.TryParse(DataRetentionDays, out var parsed) ? Math.Clamp(parsed, 1, 365) : 30;
        DataRetentionDays = days.ToString();
        if (AppServices.Config is not null)
        {
            AppServices.Config.General.DataRetentionDays = days;
            AppServices.ConfigStore?.Save(AppServices.Config);
        }
        var (logs, traffic, quota) = AppServices.ApplyDataRetentionPolicy(logSummary: true);
        Toast?.Invoke($"已按 {days} 天周期完成清理：日志 {logs} 个 · 流量记录 {traffic} 条 · 额度/时间线 {quota} 条");
    }

    public void ReloadFromConfig()
    {
        if (AppServices.Config is null) return;
        var c = AppServices.Config;
        Theme = string.Equals(c.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        AutoRefreshEnabled = c.AutoRefresh.Enabled;
        RefreshIntervalMinutes = c.AutoRefresh.IntervalMinutes.ToString();
        RefreshConcurrency = c.AutoRefresh.Concurrency.ToString();
        RefreshSlideDelayMs = c.AutoRefresh.SlideDelayMs.ToString();
        AutoStart = c.General.AutoStart;
        QuietStart = c.General.QuietStart;
        AutoStartProxy = c.General.AutoStartProxy;
        DataRetentionDays = c.General.EffectiveDataRetentionDays.ToString();
        AutoRestartOnHotSwitchFail = c.Switch.AutoRestartOnHotSwitchFail;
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
            SelfProxyModes.Upstream => "本程序自身已切为「上游代理」",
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
        OpenDirectory(DataDirectory);
    }

    [RelayCommand]
    public void OpenLogsFolder()
    {
        OpenDirectory(Core.Common.Utils.AppPaths.LogsDirectory);
    }

    [RelayCommand]
    public void ExportAccounts()
    {
        if (AppServices.AccountStore is null) return;
        var all = AppServices.AccountStore.ListAll();
        if (all.Count == 0)
        {
            Toast?.Invoke("当前暂无可导出的账号");
            return;
        }
        var warn = System.Windows.MessageBox.Show(
            $"即将导出 {all.Count} 个账号的备份 JSON。\n\n⚠ 安全提醒：导出文件包含明文 refresh_token，请妥善保管并切勿上传或泄露给他人。",
            "导出账号备份", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning);
        if (warn != System.Windows.MessageBoxResult.OK) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON 备份文件 (*.json)|*.json",
            FileName = $"antigravity-accounts-{DateTime.Now:yyyyMMdd-HHmm}.json",
            Title = "保存账号备份 JSON",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var json = AppServices.AccountStore.ExportBackupJson();
            System.IO.File.WriteAllText(dlg.FileName, json, System.Text.Encoding.UTF8);
            Toast?.Invoke($"已导出 {all.Count} 个账号到 {System.IO.Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"导出失败：{ex.Message}");
        }
    }

    private void OpenDirectory(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path))
                System.IO.Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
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
        int concurrency = int.TryParse(RefreshConcurrency, out var mc) ? Math.Clamp(mc, 1, 10) : 5;
        int slideDelayMs = int.TryParse(RefreshSlideDelayMs, out var md) ? Math.Clamp(md, 0, 5000) : 200;
        int retentionDays = int.TryParse(DataRetentionDays, out var mr) ? Math.Clamp(mr, 1, 365) : 30;
        RefreshIntervalMinutes = interval.ToString();
        RefreshConcurrency = concurrency.ToString();
        RefreshSlideDelayMs = slideDelayMs.ToString();
        DataRetentionDays = retentionDays.ToString();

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
        c.AutoRefresh.Concurrency = concurrency;
        c.AutoRefresh.SlideDelayMs = slideDelayMs;
        c.General.QuietStart = QuietStart;
        c.General.AutoStartProxy = AutoStartProxy;
        c.General.DataRetentionDays = retentionDays;
        c.Switch.AutoRestartOnHotSwitchFail = AutoRestartOnHotSwitchFail;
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
