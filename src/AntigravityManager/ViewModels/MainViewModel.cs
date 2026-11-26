using System.Windows;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Core.Proxy.Controller;

namespace AntigravityManager.App.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Action<ProxyState>? _proxyStateHandler;
    private readonly Action<string>? _proxyHealthHandler;
    private int _disposed;

    public DashboardViewModel Dashboard { get; }
    public AccountsViewModel Accounts { get; }
    public ProxyViewModel ProxyVm { get; }
    public EnhancementViewModel Enhancement { get; }
    public PricingViewModel Pricing { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private ObservableObject _currentView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardPage))]
    [NotifyPropertyChangedFor(nameof(IsAccountsPage))]
    [NotifyPropertyChangedFor(nameof(IsProxyPage))]
    [NotifyPropertyChangedFor(nameof(IsEnhancementPage))]
    [NotifyPropertyChangedFor(nameof(IsPricingPage))]
    [NotifyPropertyChangedFor(nameof(IsLogsPage))]
    [NotifyPropertyChangedFor(nameof(IsSettingsPage))]
    private string _currentPageKey = "dashboard";

    [ObservableProperty]
    private bool _isProxyRunning;

    [ObservableProperty]
    private bool _isProxyReconnecting;

    [ObservableProperty]
    private string _proxySidebarStatusText = "已停止";

    [ObservableProperty]
    private string _proxyHealthTooltip = "进程代理未启动";

    [ObservableProperty]
    private int _accountCount;

    // 侧边栏常驻「当前激活账号」胶囊（任何页面一眼确认当前登录的是哪个账号）
    [ObservableProperty] private bool _hasActiveAccount;
    [ObservableProperty] private string _activeAccountName = "未识别当前账号";
    [ObservableProperty] private string _activeAccountEmail = "点击前往账号管理切号";
    [ObservableProperty] private string _activeAccountTier = "";
    [ObservableProperty] private string _activeAccountClients = "";
    [ObservableProperty] private string _activeAccountTooltip = "尚未识别到当前客户端登录账号";

    // 左侧边栏三端快速启动（未安装置灰禁用，点击前检查进程代理状态）
    [ObservableProperty] private bool _isClassicInstalled;
    [ObservableProperty] private bool _isIdeInstalled;
    [ObservableProperty] private bool _isAgyInstalled;
    [ObservableProperty] private string? _classicExePath;
    [ObservableProperty] private string? _ideExePath;
    [ObservableProperty] private string? _agyExePath;
    [ObservableProperty] private string _classicLaunchTooltip = "本机未安装 Antigravity Desktop";
    [ObservableProperty] private string _ideLaunchTooltip = "本机未安装 Antigravity IDE";
    [ObservableProperty] private string _agyLaunchTooltip = "本机未安装 agy CLI";

    public event Action<string>? Toast;

    public bool IsDashboardPage => CurrentPageKey == "dashboard";
    public bool IsAccountsPage => CurrentPageKey == "accounts";
    public bool IsProxyPage => CurrentPageKey == "proxy";
    public bool IsEnhancementPage => CurrentPageKey == "enhancement";
    public bool IsPricingPage => CurrentPageKey == "pricing";
    public bool IsLogsPage => CurrentPageKey == "logs";
    public bool IsSettingsPage => CurrentPageKey == "settings";

    public bool IsDarkTheme => !string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase);
    public string ThemeToggleLabel => IsDarkTheme ? "浅色模式" : "深色模式";

    public MainViewModel(
        DashboardViewModel dashboard,
        AccountsViewModel accounts,
        ProxyViewModel proxy,
        EnhancementViewModel enhancement,
        PricingViewModel pricing,
        LogsViewModel logs,
        SettingsViewModel settings)
    {
        Dashboard = dashboard;
        Accounts = accounts;
        ProxyVm = proxy;
        Enhancement = enhancement;
        Pricing = pricing;
        Logs = logs;
        Settings = settings;
        _currentView = dashboard;

        Dashboard.NavigateRequested += Navigate;
        Dashboard.ProxyToggleRequested += () => _ = ProxyVm.ToggleAsync();
        Dashboard.LaunchClientRequested += LaunchClientByTargetAsync;
        Dashboard.ActiveAccountDetected += UpdateActiveAccount;
        Accounts.ActiveAccountDetected += UpdateActiveAccount;
        Dashboard.RemoteQuotaRefreshRequested += async () =>
        {
            var result = await Accounts.RefreshAllSilentlyAsync();
            await Dashboard.RefreshAsync();
            return result;
        };

        // 增强页与参考费用页不依赖进程代理的实时状态
        if (AppServices.Proxy is not null)
        {
            ApplyProxyState(AppServices.Proxy.State);
            ApplyProxyHealth(AppServices.Proxy.HealthMessage);
            _proxyStateHandler = s => Application.Current?.Dispatcher.BeginInvoke(() => ApplyProxyState(s));
            _proxyHealthHandler = m => Application.Current?.Dispatcher.BeginInvoke(() => ApplyProxyHealth(m));
            AppServices.Proxy.StateChanged += _proxyStateHandler;
            AppServices.Proxy.HealthMessageChanged += _proxyHealthHandler;
        }

        Accounts.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName == nameof(AccountsViewModel.TotalCount))
                AccountCount = Accounts.TotalCount;
        };
    }

    private void ApplyProxyState(ProxyState s)
    {
        IsProxyRunning = s == ProxyState.Started;
        IsProxyReconnecting = s == ProxyState.Reconnecting;
        ProxySidebarStatusText = s switch
        {
            ProxyState.Started => "运行中",
            ProxyState.Reconnecting => "重连中…",
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            _ => "已停止",
        };
        if (s == ProxyState.Stopped)
            ProxyHealthTooltip = "进程代理未启动";
    }

    private void ApplyProxyHealth(string message)
    {
        ProxyHealthTooltip = string.IsNullOrWhiteSpace(message)
            ? (IsProxyRunning ? "进程代理运行中" : "进程代理未启动")
            : message;
    }

    public void UpdateActiveAccount(Account? account, string clientsText)
    {
        if (account is null)
        {
            HasActiveAccount = false;
            ActiveAccountName = "未识别当前账号";
            ActiveAccountEmail = "点击前往账号管理切号";
            ActiveAccountTier = "";
            ActiveAccountClients = "";
            ActiveAccountTooltip = "尚未识别到当前客户端登录账号";
            return;
        }
        var caps = AccountCapabilityExtractor.Analyze(account);
        var tierDisplay = string.IsNullOrEmpty(caps.PlanGenerationLabel)
            ? caps.EffectiveTier
            : $"{caps.EffectiveTier} · {caps.PlanGenerationLabel}";
        HasActiveAccount = true;
        ActiveAccountName = account.DisplayName;
        ActiveAccountEmail = account.Email;
        ActiveAccountTier = tierDisplay;
        ActiveAccountClients = string.IsNullOrWhiteSpace(clientsText) ? "已生效" : clientsText;
        ActiveAccountTooltip = string.IsNullOrEmpty(caps.PlanGenerationTooltip)
            ? $"当前登录账号：{account.DisplayName} ({account.Email})\n套餐：{tierDisplay}\n已生效客户端：{ActiveAccountClients}"
            : $"当前登录账号：{account.DisplayName} ({account.Email})\n套餐：{tierDisplay}\n{caps.PlanGenerationTooltip}\n已生效客户端：{ActiveAccountClients}";
    }

    public async Task RefreshInstalledClientsAsync(bool forceRefresh = false)
    {
        if (AppServices.Config is null) return;
        var installed = await Task.Run(() => ClientDiscoveryService.DiscoverInstalledClients(AppServices.Config, forceRefresh));
        ApplyInstalledClients(installed);
        Dashboard.ApplyInstalledClients(installed);
    }

    public void ApplyInstalledClients(InstalledClientsDiscovery installed)
    {
        IsClassicInstalled = installed.Classic.IsFound;
        ClassicExePath = installed.Classic.PrimaryPath;
        ClassicLaunchTooltip = IsClassicInstalled
            ? $"快速启动 Antigravity Desktop\n{ClassicExePath}"
            : "本机未安装 Antigravity Desktop（不可用）";

        IsIdeInstalled = installed.Ide.IsFound;
        IdeExePath = installed.Ide.PrimaryPath;
        IdeLaunchTooltip = IsIdeInstalled
            ? $"快速启动 Antigravity IDE\n{IdeExePath}"
            : "本机未安装 Antigravity IDE（不可用）";

        IsAgyInstalled = installed.Cli.IsFound;
        AgyExePath = installed.Cli.PrimaryPath;
        AgyLaunchTooltip = IsAgyInstalled
            ? $"快速打开 agy CLI 终端\n{AgyExePath}"
            : "本机未安装 agy CLI（不可用）";
    }

    [RelayCommand]
    public async Task LaunchClientAsync(string targetKey)
    {
        var (target, exePath) = targetKey?.ToLowerInvariant() switch
        {
            "ide" => (SwitchTarget.Ide, IdeExePath),
            "agy" or "cli" => (SwitchTarget.Agy, AgyExePath),
            _ => (SwitchTarget.Classic, ClassicExePath),
        };
        await LaunchClientByTargetAsync(target, exePath);
    }

    private Task LaunchClientByTargetAsync(SwitchTarget target, string? exePath)
        => ClientLauncherService.LaunchAsync(
            target,
            exePath,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Enhancement.Dispose();
        if (AppServices.Proxy is not null)
        {
            if (_proxyStateHandler is not null) AppServices.Proxy.StateChanged -= _proxyStateHandler;
            if (_proxyHealthHandler is not null) AppServices.Proxy.HealthMessageChanged -= _proxyHealthHandler;
        }
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        var key = page?.ToLowerInvariant() switch
        {
            "accounts" => "accounts",
            "proxy" => "proxy",
            "enhancement" => "enhancement",
            "pricing" => "pricing",
            "logs" => "logs",
            "settings" => "settings",
            _ => "dashboard",
        };
        CurrentPageKey = key;
        CurrentView = key switch
        {
            "accounts" => Accounts,
            "proxy" => ProxyVm,
            "enhancement" => Enhancement,
            "pricing" => Pricing,
            "logs" => Logs,
            "settings" => Settings,
            _ => Dashboard,
        };

        if (CurrentView is DashboardViewModel) _ = Dashboard.RefreshAsync();
        if (CurrentView is AccountsViewModel) _ = Accounts.RefreshAsync();
        if (CurrentView is ProxyViewModel) ProxyVm.Refresh();
        if (CurrentView is PricingViewModel) Pricing.Refresh();
        if (CurrentView is SettingsViewModel) Settings.ReloadFromConfig();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        ApplyTheme(IsDarkTheme ? "Light" : "Dark");
    }

    public void ApplyTheme(string theme)
    {
        var normalized = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        App.ApplyThemeResource(normalized);
        AppServices.Config.Theme = normalized.ToLowerInvariant();
        AppServices.SaveConfig();

        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeToggleLabel));
        Settings.SyncThemeFromConfig();
    }
}
