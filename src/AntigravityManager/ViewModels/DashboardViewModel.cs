using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Core.Proxy.Controller;
using Core.Proxy.Stats;

namespace AntigravityManager.App.ViewModels;

/// <summary>模型组池指标（含双向木桶约束，同时暴露 5H 窗口均值与加权周配额均值进度条）。</summary>
public record PoolMetric(string Name, double WeeklyPct, double FiveHourPct, bool HasData)
{
    public string WeeklyText => HasData ? $"{WeeklyPct:0}%" : "—";
    public string FiveHourText => HasData ? $"{FiveHourPct:0}%" : "—";
    public string FiveHourBarColor => !HasData ? "#475569" : FiveHourPct switch
    {
        <= 15 => "#ef4444",
        <= 49 => "#f59e0b",
        _ => "#10b981",
    };
    public string WeeklyBarColor => !HasData ? "#475569" : WeeklyPct switch
    {
        <= 15 => "#ef4444",
        <= 49 => "#f59e0b",
        _ => "#10b981",
    };
}

/// <summary>单个客户端（Desktop / IDE / CLI）的专属运行态、透明代理纳管态、凭据存储介质与可执行路径遥测。</summary>
public sealed record ClientCardTelemetry(
    bool IsInstalled,
    bool IsProcessRunning,
    string ProcessBadgeText,
    string ProcessBadgeFg,
    string ProcessBadgeBg,
    string ProxyBadgeText,
    string ProxyBadgeFg,
    string ProxyBadgeBg,
    string CredentialStoreText,
    string PathSummaryText,
    string FullPathTooltip);

public partial class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly Action<ProxyState>? _proxyStateHandler;
    private readonly Action<string>? _proxyHealthHandler;
    private readonly Action<TrafficSample>? _trafficHandler;
    private int _disposed;

    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _healthyCount;
    [ObservableProperty] private int _abnormalCount;
    [ObservableProperty] private int _nextGenCount;
    [ObservableProperty] private PoolMetric _geminiPool = new("Gemini 算力池", 0, 0, false);
    [ObservableProperty] private PoolMetric _claudePool = new("Claude & GPT 算力池", 0, 0, false);
    [ObservableProperty] private string _bestAccountText = "暂无可用账号";
    [ObservableProperty] private string _bestAccountSubtitle = "请在「账号管理」添加或导入账号";
    [ObservableProperty] private string _bestAccountTier = "";
    [ObservableProperty] private bool _hasBestAccount;
    [ObservableProperty] private Account? _bestAccount;
    [ObservableProperty] private AccountRowVm? _bestAccountRow;

    [ObservableProperty] private string _ideAccountText = "检测中…";
    [ObservableProperty] private string _agyAccountText = "检测中…";
    [ObservableProperty] private string _classicAccountText = "检测中…";
    [ObservableProperty] private string _ideQuotaText = "";
    [ObservableProperty] private string _agyQuotaText = "";
    [ObservableProperty] private string _classicQuotaText = "";
    [ObservableProperty] private bool _ideActive;
    [ObservableProperty] private bool _agyActive;
    [ObservableProperty] private bool _classicActive;
    [ObservableProperty] private Account? _classicAccount;
    [ObservableProperty] private Account? _ideAccount;
    [ObservableProperty] private Account? _agyAccount;
    [ObservableProperty] private AccountRowVm? _classicAccountRow;
    [ObservableProperty] private AccountRowVm? _ideAccountRow;
    [ObservableProperty] private AccountRowVm? _agyAccountRow;
    [ObservableProperty] private AccountRowVm? _currentAccountRow;
    [ObservableProperty] private string _currentAccountClientsBadge = "";
    [ObservableProperty] private bool _hasCurrentAccount;
    [ObservableProperty] private bool _showDistinctCurrentAccountBanner;
    [ObservableProperty] private string _currentAccountRefreshTooltip = "立即刷新当前登录客户端账号的最新配额";

    [ObservableProperty] private ClientCardTelemetry _classicTelemetry = DefaultClientTelemetry("Antigravity Desktop");
    [ObservableProperty] private ClientCardTelemetry _ideTelemetry = DefaultClientTelemetry("Antigravity IDE");
    [ObservableProperty] private ClientCardTelemetry _agyTelemetry = DefaultClientTelemetry("agy CLI");

    // 自动刷新快捷档位（"0"关闭 | "3" | "5" | "10" | "30" | "custom"）
    [ObservableProperty] private string _autoRefreshPresetKey = "5";

    // 三端安装状态（未安装时卡片显示“未安装”，快速启动按钮置灰不可点）
    [ObservableProperty] private bool _isClassicInstalled;
    [ObservableProperty] private bool _isIdeInstalled;
    [ObservableProperty] private bool _isAgyInstalled;
    [ObservableProperty] private string? _classicExePath;
    [ObservableProperty] private string? _ideExePath;
    [ObservableProperty] private string? _agyExePath;
    [ObservableProperty] private string _classicLaunchTooltip = "本机未安装 Antigravity Desktop";
    [ObservableProperty] private string _ideLaunchTooltip = "本机未安装 Antigravity IDE";
    [ObservableProperty] private string _agyLaunchTooltip = "本机未安装 agy CLI";

    [ObservableProperty] private bool _isProxyRunning;
    [ObservableProperty] private bool _isProxyReconnecting;
    [ObservableProperty] private bool _isProxyStopAction;
    [ObservableProperty] private bool _isProxyTransitioning;
    [ObservableProperty] private string _proxyStatusText = "已停止";
    [ObservableProperty] private string _proxyHealthText = "";
    [ObservableProperty] private string _proxyActionLabel = "启动代理";
    [ObservableProperty] private string _upstreamSummary = "127.0.0.1:1080";
    [ObservableProperty] private string _selfRouteSummary = "本程序：自动直连";
    [ObservableProperty] private string _proxyTargetsSummary = "已纳管 2/6 款 AI 工具";
    [ObservableProperty] private string _autoRefreshStatusText = "自动刷新：准备中";
    [ObservableProperty] private string _upSpeedText = "0 B/s";
    [ObservableProperty] private string _downSpeedText = "0 B/s";
    [ObservableProperty] private string _totalTrafficText = "累计 ↑ 0 B  ↓ 0 B";
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s";
    [ObservableProperty] private bool _isBusy;

    public event Action<string>? Toast;
    public event Action<string>? NavigateRequested;
    public event Action? ProxyToggleRequested;
    public event Func<Task<(int Ok, int Fail)>>? RemoteQuotaRefreshRequested;
    public event Func<SwitchTarget, string?, Task>? LaunchClientRequested;
    public event Action? AccountQuotaUpdated;
    public event Action<Account?, string>? ActiveAccountDetected;

    public DashboardViewModel()
    {
        if (AppServices.Proxy is not null)
        {
            UpdateProxyState(AppServices.Proxy.State);
            ProxyHealthText = AppServices.Proxy.HealthMessage;
            _proxyStateHandler = s => Application.Current?.Dispatcher.BeginInvoke(() => UpdateProxyState(s));
            _proxyHealthHandler = m => Application.Current?.Dispatcher.BeginInvoke(() => ProxyHealthText = m);
            AppServices.Proxy.StateChanged += _proxyStateHandler;
            AppServices.Proxy.HealthMessageChanged += _proxyHealthHandler;
        }
        if (AppServices.TrafficStats is not null)
        {
            _trafficHandler = s =>
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    UpSpeedText = TrafficStatsService.FormatBytes(s.UpBps);
                    DownSpeedText = TrafficStatsService.FormatBytes(s.DownBps);
                    TotalTrafficText = $"累计 ↑ {TrafficStatsService.FormatBytesStatic(s.TotalUp)}  ↓ {TrafficStatsService.FormatBytesStatic(s.TotalDown)}";
                    TrafficText = $"↑ {UpSpeedText}   ↓ {DownSpeedText}";
                });
            AppServices.TrafficStats.Sampled += _trafficHandler;
        }
    }

    public void UpdateProxyState(ProxyState state)
    {
        IsProxyRunning = state == ProxyState.Started;
        IsProxyReconnecting = state == ProxyState.Reconnecting;
        IsProxyStopAction = state is ProxyState.Started or ProxyState.Reconnecting or ProxyState.Stopping;
        IsProxyTransitioning = state is ProxyState.Starting or ProxyState.Stopping;
        ProxyStatusText = state switch
        {
            ProxyState.Started => "运行中",
            ProxyState.Reconnecting => "重连中…",
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            _ => "已停止",
        };
        ProxyActionLabel = state switch
        {
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            ProxyState.Started or ProxyState.Reconnecting => "停止代理",
            _ => "启动代理",
        };
        if (state == ProxyState.Stopped)
            ProxyHealthText = "";
        RefreshClientTelemetries();
    }

    public void ApplyInstalledClients(InstalledClientsDiscovery installed)
    {
        IsClassicInstalled = installed.Classic.IsFound;
        ClassicExePath = installed.Classic.PrimaryPath;
        ClassicLaunchTooltip = IsClassicInstalled
            ? $"点击启动 Antigravity Desktop\n{ClassicExePath}"
            : "本机未安装 Antigravity Desktop（可在「系统设置」指定路径）";

        IsIdeInstalled = installed.Ide.IsFound;
        IdeExePath = installed.Ide.PrimaryPath;
        IdeLaunchTooltip = IsIdeInstalled
            ? $"点击启动 Antigravity IDE\n{IdeExePath}"
            : "本机未安装 Antigravity IDE（可在「系统设置」指定路径）";

        IsAgyInstalled = installed.Cli.IsFound;
        AgyExePath = installed.Cli.PrimaryPath;
        AgyLaunchTooltip = IsAgyInstalled
            ? $"点击打开 agy CLI 终端\n{AgyExePath}"
            : "本机未安装 agy CLI（可在「系统设置」指定路径）";
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (AppServices.AccountStore is null) return;
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            var rowMap = accounts.ToDictionary(a => a.Id, a => new AccountRowVm(a));
            TotalCount = accounts.Count;
            HealthyCount = rowMap.Values.Count(r => r.StatusKind == "success");
            AbnormalCount = TotalCount - HealthyCount;
            NextGenCount = rowMap.Values.Count(r => r.IsNextGenPlan);

            GeminiPool = ComputePool(accounts, isClaude: false);
            ClaudePool = ComputePool(accounts, isClaude: true);

            // 最优账号推荐（tier 权重 + 新模型套餐代际加分 + 账号优先级 + 5H与周配额综合余量 + LRU）
            Account? best = null; double bestScore = double.MinValue;
            foreach (var a in accounts)
            {
                if (a.Disabled || a.HasSystemLock) continue;
                var caps = AccountCapabilityExtractor.Analyze(a);
                var effTier = caps.EffectiveTier;
                double tierScore = effTier switch { "ULTRA" => 2000, "PRO" => 1000, "ENTERPRISE" => 1000, _ => 0 };
                double weeklyQuota = AveragePoolPct(a);
                double fiveHourQuota = AverageFiveHourPct(a, weeklyQuota);
                double effectiveQuota = (fiveHourQuota * 0.6) + (weeklyQuota * 0.4);
                // 同为 PRO/ULTRA 时，优先推荐已解锁新一代模型（Gemini 4 / Claude 5.5）且 5H 与周配额均健康的账号
                double modelGenBonus = (caps.HasNextGenModels && fiveHourQuota > 15 && weeklyQuota > 15) ? 400 : 0;
                double priorityBonus = (100 - Math.Clamp(a.Priority, 1, 100)) * 2.0;
                double lruHours = Math.Min(100, Math.Max(0, (Account.NowSec() - a.LastUsed) / 3600.0));
                double score = tierScore + modelGenBonus + priorityBonus + effectiveQuota + lruHours;
                if (score > bestScore) { bestScore = score; best = a; }
            }
            BestAccount = best;
            BestAccountRow = best is not null && rowMap.TryGetValue(best.Id, out var bestRow) ? bestRow : null;
            HasBestAccount = best is not null;
            if (best is null)
            {
                BestAccountText = "暂无可用账号";
                BestAccountSubtitle = "请在「账号管理」页通过 OAuth 或 Token 添加账号";
                BestAccountTier = "";
            }
            else
            {
                var bestCaps = AccountCapabilityExtractor.Analyze(best);
                double wAvg = AveragePoolPct(best);
                double fAvg = AverageFiveHourPct(best, wAvg);
                BestAccountText = best.DisplayName;
                BestAccountTier = string.IsNullOrEmpty(bestCaps.PlanGenerationLabel)
                    ? bestCaps.EffectiveTier
                    : $"{bestCaps.EffectiveTier} · {bestCaps.PlanGenerationLabel}";
                var capTag = bestCaps.Badges.Count > 0 ? $"  ·  {string.Join(" / ", bestCaps.Badges.Select(b => b.Label))}" : "";
                BestAccountSubtitle = $"{best.Email}  ·  5H 均值 {fAvg:0}% / 周池均值 {wAvg:0}%{capTag}";
            }

            // 客户端安装状态 + 当前账号配额快照（未安装端不误读共享凭据库）
            var (installed, classic, ide, agy) = await AppServices.SwitchService.DetectClientStatesAsync();
            ApplyInstalledClients(installed);

            var map = accounts.ToDictionary(a => a.Id, a => a);

            ClassicAccount = IsClassicInstalled && classic is not null && map.TryGetValue(classic, out var cAcc) ? cAcc : null;
            IdeAccount = IsIdeInstalled && ide is not null && map.TryGetValue(ide, out var iAcc) ? iAcc : null;
            AgyAccount = IsAgyInstalled && agy is not null && map.TryGetValue(agy, out var gAcc) ? gAcc : null;

            ClassicAccountRow = ClassicAccount is not null && rowMap.TryGetValue(ClassicAccount.Id, out var cRow) ? cRow : null;
            IdeAccountRow = IdeAccount is not null && rowMap.TryGetValue(IdeAccount.Id, out var iRow) ? iRow : null;
            AgyAccountRow = AgyAccount is not null && rowMap.TryGetValue(AgyAccount.Id, out var gRow) ? gRow : null;

            ClassicActive = ClassicAccount is not null;
            IdeActive = IdeAccount is not null;
            AgyActive = AgyAccount is not null;

            var primaryCurrent = ClassicAccount ?? IdeAccount ?? AgyAccount;
            HasCurrentAccount = primaryCurrent is not null;
            CurrentAccountRow = primaryCurrent is not null && rowMap.TryGetValue(primaryCurrent.Id, out var curRow) ? curRow : null;
            ShowDistinctCurrentAccountBanner = primaryCurrent is not null && primaryCurrent.Id != BestAccount?.Id;
            CurrentAccountRefreshTooltip = primaryCurrent is not null
                ? $"仅刷新当前登录账号（{primaryCurrent.DisplayName}）的最新配额"
                : "尚未识别到当前登录客户端账号，请先切换账号或点击「刷新全部账号」";

            var primaryClientLabels = new List<string>();
            if (primaryCurrent is not null)
            {
                if (ClassicAccount?.Id == primaryCurrent.Id) primaryClientLabels.Add("桌面版");
                if (IdeAccount?.Id == primaryCurrent.Id) primaryClientLabels.Add("IDE");
                if (AgyAccount?.Id == primaryCurrent.Id) primaryClientLabels.Add("CLI");
            }
            CurrentAccountClientsBadge = primaryClientLabels.Count > 0
                ? $"已同步：{string.Join(" / ", primaryClientLabels)}"
                : "已同步";
            ActiveAccountDetected?.Invoke(primaryCurrent, string.Join(" / ", primaryClientLabels));

            static string FormatClientLabel(Account a)
            {
                var caps = AccountCapabilityExtractor.Analyze(a);
                var genSuffix = string.IsNullOrEmpty(caps.PlanGenerationLabel) ? "" : $" · {caps.PlanGenerationLabel}";
                return $"{a.DisplayName}（{caps.EffectiveTier}{genSuffix}）";
            }

            ClassicAccountText = !IsClassicInstalled
                ? "未安装"
                : (ClassicAccount is not null ? FormatClientLabel(ClassicAccount) : "未登录 / 未识别");
            IdeAccountText = !IsIdeInstalled
                ? "未安装"
                : (IdeAccount is not null ? FormatClientLabel(IdeAccount) : "未登录 / 未识别");
            AgyAccountText = !IsAgyInstalled
                ? "未安装"
                : (AgyAccount is not null ? FormatClientLabel(AgyAccount) : "未登录 / 未识别");

            ClassicQuotaText = ClassicAccount is not null ? FormatAccountQuotaSnapshot(ClassicAccount) : "";
            IdeQuotaText = IdeAccount is not null ? FormatAccountQuotaSnapshot(IdeAccount) : "";
            AgyQuotaText = AgyAccount is not null ? FormatAccountQuotaSnapshot(AgyAccount) : "";

            await RefreshClientTelemetriesAsync();

            // 代理摘要、自身出站出口与自动刷新档位
            RefreshProxySummary();
            SyncAutoRefreshPresetFromConfig();
            UpdateProxyState(AppServices.Proxy.State);
            ProxyHealthText = AppServices.Proxy.HealthMessage;
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"仪表盘刷新失败：{ex.Message}");
        }
    }

    public void RefreshProxySummary()
    {
        if (AppServices.Config is null) return;
        var up = AppServices.Config.Proxy.Upstream;
        var scheme = string.Equals(up.Type, "http", StringComparison.OrdinalIgnoreCase) ? "HTTP" : "SOCKS5";
        UpstreamSummary = $"{scheme}  {up.Host}:{up.Port}";
        var selfDesc = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute();
        SelfRouteSummary = $"本程序：{selfDesc.ShortLabel}";
        var enabledCount = AppServices.Config.Proxy.Targets?.CountEnabled() ?? 2;
        ProxyTargetsSummary = $"已纳管 {enabledCount}/6 款 AI 工具";
    }

    public void SyncAutoRefreshPresetFromConfig()
    {
        if (AppServices.Config is null) return;
        var cfg = AppServices.Config.AutoRefresh;
        if (!cfg.Enabled)
        {
            AutoRefreshPresetKey = "0";
            return;
        }
        AutoRefreshPresetKey = cfg.IntervalMinutes switch
        {
            3 => "3",
            5 => "5",
            10 => "10",
            30 => "30",
            _ => "custom",
        };
    }

    [RelayCommand]
    public void SetAutoRefreshInterval(string minutesText)
    {
        if (AppServices.Config is null) return;
        if (!int.TryParse(minutesText, out var minutes)) return;
        if (minutes <= 0)
        {
            AppServices.Config.AutoRefresh.Enabled = false;
            AppServices.SaveConfigInBackground();
            SyncAutoRefreshPresetFromConfig();
            Toast?.Invoke("已关闭后台自动刷新额度");
            return;
        }

        minutes = Math.Clamp(minutes, 1, 1440);
        AppServices.Config.AutoRefresh.Enabled = true;
        AppServices.Config.AutoRefresh.IntervalMinutes = minutes;
        AppServices.SaveConfigInBackground();
        SyncAutoRefreshPresetFromConfig();
        Toast?.Invoke($"已开启自动刷新：每 {minutes} 分钟自动更新一次额度");
    }

    [RelayCommand]
    public async Task RefreshCurrentAccountQuotaAsync()
    {
        if (IsBusy) return;
        // 收集当前各已安装客户端正在使用的去重账号（通常为同一个当前账号）
        var targets = new[] { ClassicAccount, IdeAccount, AgyAccount }
            .Where(a => a is not null)
            .GroupBy(a => a!.Id)
            .Select(g => g.First()!)
            .ToList();

        if (targets.Count == 0)
        {
            Toast?.Invoke("尚未识别到当前登录账号，请先切换账号或点击「刷新全部账号」");
            return;
        }

        IsBusy = true;
        try
        {
            int ok = 0, fail = 0;
            string? lastErr = null;
            foreach (var acc in targets)
            {
                var outcome = await Task.Run(() => AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                    acc, a => Task.Run(() => AppServices.AccountStore.Save(a))));
                if (string.IsNullOrEmpty(outcome.Error) || outcome.UsedCachedQuota)
                    ok++;
                else
                {
                    fail++;
                    lastErr = outcome.Error;
                }
            }

            await RefreshAsync();
            AccountQuotaUpdated?.Invoke();

            var label = string.Join("、", targets.Select(a => a.DisplayName));
            Toast?.Invoke(fail == 0
                ? $"已刷新当前账号额度：{label}"
                : $"刷新当前账号失败（{label}）：{lastErr}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"刷新当前账号失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public Task RefreshClassicAccountAsync() => RefreshSingleAccountAsync(ClassicAccount);

    [RelayCommand]
    public Task RefreshIdeAccountAsync() => RefreshSingleAccountAsync(IdeAccount);

    [RelayCommand]
    public Task RefreshAgyAccountAsync() => RefreshSingleAccountAsync(AgyAccount);

    private async Task RefreshSingleAccountAsync(Account? account)
    {
        if (account is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var outcome = await Task.Run(() => AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                account, a => Task.Run(() => AppServices.AccountStore.Save(a))));
            await RefreshAsync();
            AccountQuotaUpdated?.Invoke();
            Toast?.Invoke(string.IsNullOrEmpty(outcome.Error) || outcome.UsedCachedQuota
                ? $"已刷新额度：{account.DisplayName}"
                : $"刷新失败（{account.DisplayName}）：{outcome.Error}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"刷新失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task RefreshAllQuotasAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (RemoteQuotaRefreshRequested is not null)
            {
                var (ok, fail) = await RemoteQuotaRefreshRequested.Invoke();
                Toast?.Invoke(fail == 0
                    ? $"已完成 {ok} 个账号的远端配额刷新"
                    : $"全量刷新完成：成功 {ok}，失败 {fail}（如需代理可在「进程代理」切换本程序自身出口）");
            }
            else
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"全量刷新失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task SwitchToBestAsync()
    {
        if (BestAccount is null) { Toast?.Invoke("没有可切换的账号"); return; }
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var result = await AppServices.SwitchService.SwitchAllInstalledAsync(BestAccount);
            if (result.Success)
                AppServices.RecordSwitchedAccountForEnhancement(BestAccount.Email);
            Toast?.Invoke(result.Message);
            await RefreshAsync();
            if (result.Success)
                AccountQuotaUpdated?.Invoke();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task LaunchClassicAsync()
    {
        if (!IsClassicInstalled || LaunchClientRequested is null) return;
        await LaunchClientRequested.Invoke(SwitchTarget.Classic, ClassicExePath);
    }

    [RelayCommand]
    public async Task LaunchIdeAsync()
    {
        if (!IsIdeInstalled || LaunchClientRequested is null) return;
        await LaunchClientRequested.Invoke(SwitchTarget.Ide, IdeExePath);
    }

    [RelayCommand]
    public async Task LaunchAgyAsync()
    {
        if (!IsAgyInstalled || LaunchClientRequested is null) return;
        await LaunchClientRequested.Invoke(SwitchTarget.Agy, AgyExePath);
    }

    [RelayCommand]
    public void OpenClassicFolder() => OpenExecutableDirectory(ClassicExePath);

    [RelayCommand]
    public void OpenIdeFolder() => OpenExecutableDirectory(IdeExePath);

    [RelayCommand]
    public void OpenAgyFolder() => OpenExecutableDirectory(AgyExePath);

    private void OpenExecutableDirectory(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        try
        {
            var trimmed = exePath.Trim().Trim('"');
            if (System.IO.File.Exists(trimmed))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{trimmed}\"",
                    UseShellExecute = true,
                });
                return;
            }
            var dir = System.IO.Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"打开目录失败：{ex.Message}");
        }
    }

    private (int DesktopCount, int DesktopPid, int LanguageServerCount, int IdeCount, int IdePid, int CliCount, int CliPid) _lastProcessSnapshot;

    private async Task RefreshClientTelemetriesAsync()
    {
        _lastProcessSnapshot = await Task.Run(ProbeRunningClientProcesses);
        RefreshClientTelemetries();
    }

    private void RefreshClientTelemetries()
    {
        var snap = _lastProcessSnapshot;
        bool proxyRunning = IsProxyRunning;
        bool proxyDesktopEnabled = AppServices.Config?.Proxy?.Targets?.ProxyDesktop ?? true;
        bool proxyCliEnabled = AppServices.Config?.Proxy?.Targets?.ProxyCli ?? true;

        ClassicTelemetry = BuildClientTelemetry(
            kind: "desktop",
            isInstalled: IsClassicInstalled,
            exePath: ClassicExePath,
            account: ClassicAccount,
            procCount: snap.DesktopCount,
            primaryPid: snap.DesktopPid,
            lsCount: snap.LanguageServerCount,
            proxyTargetEnabled: proxyDesktopEnabled,
            proxyRunning: proxyRunning,
            storeName: "state.vscdb + Keyring + 指纹");

        IdeTelemetry = BuildClientTelemetry(
            kind: "ide",
            isInstalled: IsIdeInstalled,
            exePath: IdeExePath,
            account: IdeAccount,
            procCount: snap.IdeCount,
            primaryPid: snap.IdePid,
            lsCount: 0,
            proxyTargetEnabled: proxyDesktopEnabled,
            proxyRunning: proxyRunning,
            storeName: "IDE 独立 state.vscdb + 指纹");

        AgyTelemetry = BuildClientTelemetry(
            kind: "cli",
            isInstalled: IsAgyInstalled,
            exePath: AgyExePath,
            account: AgyAccount,
            procCount: snap.CliCount,
            primaryPid: snap.CliPid,
            lsCount: 0,
            proxyTargetEnabled: proxyCliEnabled,
            proxyRunning: proxyRunning,
            storeName: "OAuth 凭据库 + CLI 会话令牌");
    }

    private static ClientCardTelemetry DefaultClientTelemetry(string name) => new(
        IsInstalled: false,
        IsProcessRunning: false,
        ProcessBadgeText: "检测中…",
        ProcessBadgeFg: "#64748b",
        ProcessBadgeBg: "#1a64748b",
        ProxyBadgeText: "检测中",
        ProxyBadgeFg: "#64748b",
        ProxyBadgeBg: "#1a64748b",
        CredentialStoreText: $"{name} 凭据检测中…",
        PathSummaryText: "正在扫描本机安装路径…",
        FullPathTooltip: "");

    private static ClientCardTelemetry BuildClientTelemetry(
        string kind,
        bool isInstalled,
        string? exePath,
        Account? account,
        int procCount,
        int primaryPid,
        int lsCount,
        bool proxyTargetEnabled,
        bool proxyRunning,
        string storeName)
    {
        if (!isInstalled)
        {
            return new ClientCardTelemetry(
                IsInstalled: false,
                IsProcessRunning: false,
                ProcessBadgeText: "未检测到安装",
                ProcessBadgeFg: "#64748b",
                ProcessBadgeBg: "#1a64748b",
                ProxyBadgeText: "自动跳过切号与分流",
                ProxyBadgeFg: "#64748b",
                ProxyBadgeBg: "#1a64748b",
                CredentialStoreText: "凭据库：未安装（不误读共享凭据库）",
                PathSummaryText: "路径：可在「进程代理」或「系统设置」手动指定",
                FullPathTooltip: "本机未发现该客户端，可在设置页手动指定路径");
        }

        bool isRunning = procCount > 0;
        string procText;
        string procFg;
        string procBg;
        if (isRunning)
        {
            int totalProcs = procCount + lsCount;
            procText = $"● 运行中 · {totalProcs} 进程 (PID {primaryPid})";
            procFg = "#10b981";
            procBg = "#2010b981";
        }
        else if (kind == "cli")
        {
            procText = "⌘ 终端就绪";
            procFg = "#0ea5e9";
            procBg = "#200ea5e9";
        }
        else
        {
            procText = "○ 未运行";
            procFg = "#64748b";
            procBg = "#1d64748b";
        }

        string proxyText;
        string proxyFg;
        string proxyBg;
        if (proxyRunning && proxyTargetEnabled)
        {
            proxyText = "⚡ 透明代理分流中";
            proxyFg = "#0ea5e9";
            proxyBg = "#220ea5e9";
        }
        else if (proxyTargetEnabled)
        {
            proxyText = "🛡 已纳入代理规则";
            proxyFg = "#6366f1";
            proxyBg = "#206366f1";
        }
        else
        {
            proxyText = "直连未分流";
            proxyFg = "#64748b";
            proxyBg = "#1d64748b";
        }

        string syncStatus = account is not null
            ? $"✓ 凭据：{storeName}（已同步 {account.DisplayName}）"
            : $"凭据：{storeName}（待同步）";

        string displayPath = ShortenExecutablePath(exePath);
        return new ClientCardTelemetry(
            IsInstalled: true,
            IsProcessRunning: isRunning,
            ProcessBadgeText: procText,
            ProcessBadgeFg: procFg,
            ProcessBadgeBg: procBg,
            ProxyBadgeText: proxyText,
            ProxyBadgeFg: proxyFg,
            ProxyBadgeBg: proxyBg,
            CredentialStoreText: syncStatus,
            PathSummaryText: $"路径：{displayPath}",
            FullPathTooltip: exePath ?? "");
    }

    private static string ShortenExecutablePath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "自动扫描发现";
        var norm = fullPath.Trim().Trim('"').Replace('/', '\\');
        var parts = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 4) return norm;
        return $"{parts[0]}\\…\\{parts[^3]}\\{parts[^2]}\\{parts[^1]}";
    }

    private static (int DesktopCount, int DesktopPid, int LanguageServerCount, int IdeCount, int IdePid, int CliCount, int CliPid) ProbeRunningClientProcesses()
    {
        int desktopCount = 0, desktopPid = 0, lsCount = 0, ideCount = 0, idePid = 0, cliCount = 0, cliPid = 0;
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; }
                    catch { continue; }

                    if (string.Equals(name, "AntigravityManager", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                    {
                        lsCount++;
                        continue;
                    }

                    if (string.Equals(name, "agy", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "antigravity-cli", StringComparison.OrdinalIgnoreCase))
                    {
                        cliCount++;
                        if (cliPid == 0) cliPid = p.Id;
                        continue;
                    }

                    if (name.Contains("Antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.Contains("IDE", StringComparison.OrdinalIgnoreCase))
                        {
                            ideCount++;
                            if (idePid == 0) idePid = p.Id;
                        }
                        else
                        {
                            desktopCount++;
                            if (desktopPid == 0) desktopPid = p.Id;
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }
        return (desktopCount, desktopPid, lsCount, ideCount, idePid, cliCount, cliPid);
    }

    private static string FormatAccountQuotaSnapshot(Account account)
    {
        var row = new AccountRowVm(account);
        if (row.GeminiWeeklyPct < 0 && row.ClaudeWeeklyPct < 0) return "暂无配额数据";
        return $"Gemini 5H {row.Gemini5hDisplay} / 周 {row.GeminiWeeklyDisplay}  ·  Claude 5H {row.Claude5hDisplay} / 周 {row.ClaudeWeeklyDisplay}";
    }

    [RelayCommand]
    private void ToggleProxy() => ProxyToggleRequested?.Invoke();

    [RelayCommand]
    private void GoToPage(string page) => NavigateRequested?.Invoke(page);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (AppServices.Proxy is not null)
        {
            if (_proxyStateHandler is not null) AppServices.Proxy.StateChanged -= _proxyStateHandler;
            if (_proxyHealthHandler is not null) AppServices.Proxy.HealthMessageChanged -= _proxyHealthHandler;
        }
        if (AppServices.TrafficStats is not null && _trafficHandler is not null)
            AppServices.TrafficStats.Sampled -= _trafficHandler;
    }

    /// <summary>池指标：组内加权均值 + 双向木桶约束（5H 受周配额硬顶压制、周见底熔断归 0）。</summary>
    internal static PoolMetric ComputePool(List<Account> accounts, bool isClaude)
    {
        var poolName = isClaude ? "Claude & GPT 算力池" : "Gemini 算力池";
        var tiered = accounts.Where(a => !a.Disabled && !a.HasSystemLock)
            .Select(a => (Account: a, Weight: a.SubscriptionTier switch
            {
                "ULTRA" => 2.0, "PRO" => 1.5, "ENTERPRISE" => 1.5, _ => 1.0,
            }))
            .Where(x => x.Weight > 0)
            .ToList();
        if (tiered.Count == 0) return new PoolMetric(poolName, 0, 0, false);

        double wSum = 0, wWeekly = 0, w5h = 0;
        bool hasData = false;
        foreach (var (a, w) in tiered)
        {
            var row = new AccountRowVm(a);
            int wVal = isClaude ? row.ClaudeWeeklyPct : row.GeminiWeeklyPct;
            int fVal = isClaude ? row.Claude5hPct : row.Gemini5hPct;
            if (wVal < 0 && fVal < 0) continue;
            hasData = true;

            // 木桶约束
            double wPct = wVal >= 0 ? wVal : fVal;
            double fPct = fVal >= 0 ? fVal : wVal;
            if (wPct <= 0.5) fPct = 0;          // 周见底 → 熔断
            if (fPct > wPct) fPct = wPct;       // 5H 受周硬顶压制

            wSum += w; wWeekly += wPct * w; w5h += fPct * w;
        }
        if (!hasData || wSum == 0) return new PoolMetric(poolName, 0, 0, false);
        return new PoolMetric(poolName, wWeekly / wSum, w5h / wSum, true);
    }

    private static double AveragePoolPct(Account a)
    {
        double sum = 0; int n = 0;
        foreach (var g in a.QuotaGroups)
        {
            var weekly = g.Buckets.FirstOrDefault(b =>
                b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));
            if (weekly is not null) { sum += weekly.Percentage; n++; }
        }
        return n == 0 ? 0 : sum / n;
    }

    private static double AverageFiveHourPct(Account a, double fallbackWeekly)
    {
        double sum = 0; int n = 0;
        foreach (var g in a.QuotaGroups)
        {
            var fiveH = g.Buckets.FirstOrDefault(b =>
                b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("hour", StringComparison.OrdinalIgnoreCase));
            if (fiveH is not null) { sum += fiveH.Percentage; n++; }
        }
        return n == 0 ? fallbackWeekly : sum / n;
    }
}
