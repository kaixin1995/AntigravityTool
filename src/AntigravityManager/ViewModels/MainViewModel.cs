using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Enhancement;
using Core.Proxy.Controller;

namespace AntigravityManager.App.ViewModels;

public sealed class QuickLaunchSidebarItemVm
{
    public string Id { get; init; } = "";
    public string BrandName { get; init; } = "";
    public string Label { get; init; } = "";
    public string? ExecutablePath { get; init; }
    public bool IsCli { get; init; }
    public bool EnableProxyGuard { get; init; } = true;
    public string? ExtraArguments { get; init; }
    public string? BuiltinTargetKey { get; init; }
    public bool IsAvailable { get; init; }
    public string Tooltip { get; init; } = "";
}

public sealed class QuickLaunchSidebarBrandVm
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Brush AccentBrush { get; init; } = Brushes.MediumSlateBlue;
    public int ColumnsCount { get; init; } = 2;
    public IReadOnlyList<QuickLaunchSidebarItemVm> Items { get; init; } = Array.Empty<QuickLaunchSidebarItemVm>();
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Action<ProxyState>? _proxyStateHandler;
    private readonly Action<string>? _proxyHealthHandler;
    private readonly Action<EnhancementStatus>? _enhancementStatusHandler;
    private readonly Action? _pluginsChangedHandler;
    private int _disposed;

    public DashboardViewModel Dashboard { get; }
    public AccountsViewModel Accounts { get; }
    public ProxyViewModel ProxyVm { get; }
    public ConnectionsViewModel Connections { get; }
    public EnhancementViewModel Enhancement { get; }
    public PricingViewModel Pricing { get; }
    public PluginsViewModel Plugins { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private ObservableObject _currentView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardPage))]
    [NotifyPropertyChangedFor(nameof(IsAccountsPage))]
    [NotifyPropertyChangedFor(nameof(IsProxyPage))]
    [NotifyPropertyChangedFor(nameof(IsConnectionsPage))]
    [NotifyPropertyChangedFor(nameof(IsEnhancementPage))]
    [NotifyPropertyChangedFor(nameof(IsPricingPage))]
    [NotifyPropertyChangedFor(nameof(IsPluginsPage))]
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

    // 侧边栏「Antigravity 增强」实时状态指示灯（绿=已连接 / 黄=等待调试端口 / 红=不兼容或初始化失败）
    [ObservableProperty] private bool _isEnhancementConnected;
    [ObservableProperty] private bool _isEnhancementWarning;
    [ObservableProperty] private bool _isEnhancementError;
    [ObservableProperty] private string _enhancementSidebarTooltip = "Antigravity 增强未启动";

    [ObservableProperty]
    private int _accountCount;

    public string AppVersionText { get; } = BuildAppVersionText();

    private static string BuildAppVersionText()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is null) return "v1.1.0  ·  Windows x64";
        string text = ver.Revision > 0
            ? $"v{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}"
            : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
        return $"{text}  ·  Windows x64";
    }

    // 侧边栏常驻「当前激活账号」胶囊（任何页面一眼确认当前登录的是哪个账号）
    [ObservableProperty] private bool _hasActiveAccount;
    [ObservableProperty] private string _activeAccountName = "未识别当前账号";
    [ObservableProperty] private string _activeAccountEmail = "点击前往账号管理切号";
    [ObservableProperty] private string _activeAccountTier = "";
    [ObservableProperty] private string _activeAccountClients = "";
    [ObservableProperty] private string _activeAccountTooltip = "尚未识别到当前客户端登录账号";

    // 左侧边栏多 AI 快速启动（未安装置灰禁用，点击前检查进程代理状态并自动强接管代理出口）
    [ObservableProperty] private bool _isClassicInstalled;
    [ObservableProperty] private bool _isIdeInstalled;
    [ObservableProperty] private bool _isAgyInstalled;
    [ObservableProperty] private string? _classicExePath;
    [ObservableProperty] private string? _ideExePath;
    [ObservableProperty] private string? _agyExePath;
    [ObservableProperty] private string _classicLaunchTooltip = "本机未安装 Antigravity Desktop";
    [ObservableProperty] private string _ideLaunchTooltip = "本机未安装 Antigravity IDE";
    [ObservableProperty] private string _agyLaunchTooltip = "本机未安装 agy CLI";

    [ObservableProperty] private bool _isClaudeDesktopInstalled;
    [ObservableProperty] private bool _isClaudeCliInstalled;
    [ObservableProperty] private string? _claudeDesktopExePath;
    [ObservableProperty] private string? _claudeCliExePath;
    [ObservableProperty] private string _claudeDesktopLaunchTooltip = "本机未安装 Claude Desktop";
    [ObservableProperty] private string _claudeCliLaunchTooltip = "本机未安装 Claude Code CLI";

    [ObservableProperty] private bool _isCodexDesktopInstalled;
    [ObservableProperty] private bool _isCodexCliInstalled;
    [ObservableProperty] private string? _codexDesktopExePath;
    [ObservableProperty] private string? _codexCliExePath;
    [ObservableProperty] private string _codexDesktopLaunchTooltip = "本机未安装 Codex Desktop";
    [ObservableProperty] private string _codexCliLaunchTooltip = "本机未安装 Codex CLI";

    /// <summary>左侧边栏「快速启动」统一大卡片内的动态品牌小卡片列表（由 config.json 驱动，支持增删改与自动发现）。</summary>
    public ObservableCollection<QuickLaunchSidebarBrandVm> QuickLaunchBrands { get; } = new();

    public event Action<string>? Toast;

    public bool IsDashboardPage => CurrentPageKey == "dashboard";
    public bool IsAccountsPage => CurrentPageKey == "accounts";
    public bool IsProxyPage => CurrentPageKey == "proxy";
    public bool IsConnectionsPage => CurrentPageKey == "connections";
    public bool IsEnhancementPage => CurrentPageKey == "enhancement";
    public bool IsPricingPage => CurrentPageKey == "pricing";
    public bool IsPluginsPage => CurrentPageKey == "plugins";
    public bool IsLogsPage => CurrentPageKey == "logs";
    public bool IsSettingsPage => CurrentPageKey == "settings";

    public bool IsDarkTheme => !string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase);
    public string ThemeToggleLabel => IsDarkTheme ? "浅色模式" : "深色模式";

    public MainViewModel(
        DashboardViewModel dashboard,
        AccountsViewModel accounts,
        ProxyViewModel proxy,
        ConnectionsViewModel connections,
        EnhancementViewModel enhancement,
        PricingViewModel pricing,
        PluginsViewModel plugins,
        LogsViewModel logs,
        SettingsViewModel settings)
    {
        Dashboard = dashboard;
        Accounts = accounts;
        ProxyVm = proxy;
        Connections = connections;
        Enhancement = enhancement;
        Pricing = pricing;
        Plugins = plugins;
        Logs = logs;
        Settings = settings;
        Settings.Logs = logs;
        _currentView = dashboard;

        Dashboard.NavigateRequested += Navigate;
        Dashboard.ProxyToggleRequested += () => _ = ProxyVm.ToggleAsync();
        Dashboard.LaunchClientRequested += LaunchClientByTargetAsync;
        Dashboard.ActiveAccountDetected += UpdateActiveAccount;
        Accounts.ActiveAccountDetected += UpdateActiveAccount;
        ProxyVm.TargetsConfigChanged += () => Dashboard.RefreshProxySummary();
        Connections.StartProxyHandler = () => ProxyVm.StartAsync();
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

        // 侧边栏增强状态指示灯：不兼容或未带调试端口启动时一眼可见
        ApplyEnhancementStatus(AppServices.EnhancementStatus);
        _enhancementStatusHandler = st => Application.Current?.Dispatcher.BeginInvoke(() => ApplyEnhancementStatus(st));
        AppServices.EnhancementStatusChanged += _enhancementStatusHandler;

        Accounts.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName == nameof(AccountsViewModel.TotalCount))
                AccountCount = Accounts.TotalCount;
        };

        _pluginsChangedHandler = () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            RebuildQuickLaunchBrands();
            _ = RefreshInstalledClientsAsync(forceRefresh: true);
        });
        AppServices.PluginsChanged += _pluginsChangedHandler;

        RebuildQuickLaunchBrands();
    }

    private void ApplyEnhancementStatus(EnhancementStatus status)
    {
        if (AppServices.EnhancementSettings is null || AppServices.EnhancementRpc is null)
        {
            IsEnhancementConnected = false;
            IsEnhancementWarning = false;
            IsEnhancementError = true;
            EnhancementSidebarTooltip = "Antigravity 增强初始化失败，请查看运行日志";
            return;
        }
        IsEnhancementConnected = status.State == EnhancementConnectionState.Connected;
        IsEnhancementWarning = status.State is EnhancementConnectionState.MissingDebugPort or EnhancementConnectionState.WaitingForClient;
        IsEnhancementError = status.State == EnhancementConnectionState.Incompatible;
        EnhancementSidebarTooltip = status.State switch
        {
            EnhancementConnectionState.Connected => $"Antigravity 增强已连接 {status.ConnectedWindows} 个窗口（脚本 v{status.ScriptVersion}）",
            EnhancementConnectionState.Incompatible => $"Antigravity 增强与当前客户端不兼容：{status.CompatibilityError}",
            EnhancementConnectionState.WaitingForClient => "调试接口已就绪，等待 Antigravity 主窗口",
            EnhancementConnectionState.MissingDebugPort => "增强已开启，等待从本软件启动 Antigravity",
            _ => "Antigravity 增强已关闭",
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
        var installedTask = Task.Run(() => ClientDiscoveryService.DiscoverInstalledClients(AppServices.Config, forceRefresh));
        var multiAiTask = Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config, forceRefresh));
        await Task.WhenAll(installedTask, multiAiTask);

        var installed = await installedTask;
        var multiAi = await multiAiTask;
        ApplyInstalledClients(installed);
        ApplyExtraAiClients(multiAi);
        Dashboard.ApplyInstalledClients(installed);
    }

    public void ApplyExtraAiClients(ClientDiscoveryResult discovery)
    {
        var claudeDesk = discovery.EffectiveClaudeDesktop;
        var claudeCli = discovery.EffectiveClaudeCli;
        IsClaudeDesktopInstalled = claudeDesk.IsFound;
        IsClaudeCliInstalled = claudeCli.IsFound;
        ClaudeDesktopExePath = claudeDesk.PrimaryPath;
        ClaudeCliExePath = claudeCli.PrimaryPath;
        ClaudeDesktopLaunchTooltip = IsClaudeDesktopInstalled
            ? $"快速启动 Claude Desktop（自动强接管代理出口）\n{ClaudeDesktopExePath}"
            : "本机未安装 Claude Desktop（可在「进程代理」页手动指定路径）";
        ClaudeCliLaunchTooltip = IsClaudeCliInstalled
            ? $"快速打开 Claude Code CLI 终端（自动强接管代理出口）\n{ClaudeCliExePath}"
            : "本机未安装 Claude Code CLI（可在「进程代理」页手动指定路径）";

        var codexDesk = discovery.EffectiveCodexDesktop;
        var codexCli = discovery.EffectiveCodexCli;
        IsCodexDesktopInstalled = codexDesk.IsFound;
        IsCodexCliInstalled = codexCli.IsFound;
        CodexDesktopExePath = codexDesk.PrimaryPath;
        CodexCliExePath = codexCli.PrimaryPath;
        CodexDesktopLaunchTooltip = IsCodexDesktopInstalled
            ? $"快速启动 Codex Desktop（自动强接管代理出口）\n{CodexDesktopExePath}"
            : "本机未安装 Codex Desktop（可在「进程代理」页手动指定路径）";
        CodexCliLaunchTooltip = IsCodexCliInstalled
            ? $"快速打开 Codex CLI 终端（自动强接管代理出口）\n{CodexCliExePath}"
            : "本机未安装 Codex CLI（可在「进程代理」页手动指定路径）";

        RebuildQuickLaunchBrands();
    }

    public void RebuildQuickLaunchBrands()
    {
        var ql = AppServices.Config?.QuickLaunch ?? new QuickLaunchConfig();
        ql.EnsureInitialized();

        QuickLaunchBrands.Clear();
        foreach (var brand in ql.Brands)
        {
            if (!brand.Visible || brand.Items is null || brand.Items.Count == 0)
                continue;

            var itemVms = new List<QuickLaunchSidebarItemVm>(brand.Items.Count);
            foreach (var it in brand.Items)
            {
                var (resolvedPath, installed, defaultTip) = ResolveQuickLaunchItemPath(it);
                string tip = installed
                    ? $"快速启动 {brand.Name} {it.Label}{(it.EnableProxyGuard ? "（自动强接管代理出口）" : "")}\n{resolvedPath}"
                    : defaultTip;

                itemVms.Add(new QuickLaunchSidebarItemVm
                {
                    Id = it.Id,
                    BrandName = brand.Name,
                    Label = it.Label,
                    ExecutablePath = resolvedPath,
                    IsCli = it.IsCli,
                    EnableProxyGuard = it.EnableProxyGuard,
                    ExtraArguments = it.ExtraArguments,
                    BuiltinTargetKey = it.BuiltinTargetKey,
                    IsAvailable = installed,
                    Tooltip = tip,
                });
            }

            QuickLaunchBrands.Add(new QuickLaunchSidebarBrandVm
            {
                Id = brand.Id,
                Name = brand.Name,
                AccentBrush = ParseFrozenBrushSafe(brand.AccentColor),
                ColumnsCount = Math.Clamp(itemVms.Count, 1, 3),
                Items = itemVms,
            });
        }
    }

    public void ApplyQuickLaunchConfig(QuickLaunchConfig updated)
    {
        if (AppServices.Config is null) return;
        AppServices.Config.QuickLaunch = updated;
        AppServices.Config.QuickLaunch.EnsureInitialized();
        AppServices.SaveConfig();
        RebuildQuickLaunchBrands();
        ProxyVm.Refresh();
        Toast?.Invoke($"快速启动配置已保存（共 {updated.Brands.Count(b => b.Visible)} 个侧栏品牌卡片）");
    }

    private (string? Path, bool IsInstalled, string UnavailableTip) ResolveQuickLaunchItemPath(QuickLaunchItemConfig item)
    {
        // 若用户显式填写了路径，优先采用该路径
        if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
        {
            var trimmed = item.ExecutablePath.Trim().Trim('"');
            bool exists = File.Exists(trimmed);
            return (trimmed, exists, exists ? "" : $"指定路径不存在：{trimmed}");
        }

        return (item.BuiltinTargetKey?.Trim().ToLowerInvariant()) switch
        {
            "classic" => (ClassicExePath, IsClassicInstalled, ClassicLaunchTooltip),
            "ide" => (IdeExePath, IsIdeInstalled, IdeLaunchTooltip),
            "cli" or "agy" => (AgyExePath, IsAgyInstalled, AgyLaunchTooltip),
            "claude-desktop" => (ClaudeDesktopExePath, IsClaudeDesktopInstalled, ClaudeDesktopLaunchTooltip),
            "claude-cli" => (ClaudeCliExePath, IsClaudeCliInstalled, ClaudeCliLaunchTooltip),
            "codex-desktop" => (CodexDesktopExePath, IsCodexDesktopInstalled, CodexDesktopLaunchTooltip),
            "codex-cli" => (CodexCliExePath, IsCodexCliInstalled, CodexCliLaunchTooltip),
            _ => ResolvePluginTargetQuickPath(item),
        };
    }

    private (string? Path, bool IsInstalled, string UnavailableTip) ResolvePluginTargetQuickPath(QuickLaunchItemConfig item)
    {
        var target = Core.Common.Tools.ToolPluginRegistry.GetAllAvailableManifests(AppServices.Config)
            .SelectMany(m => m.Targets)
            .FirstOrDefault(t => string.Equals(t.TargetKey, item.Id, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
        {
            var local = AppServices.ToolPlugins?.LoadToolSettings(target.ToolId, AppServices.Config);
            string? manual = local?.Targets.TryGetValue(target.TargetKey, out var tCfg) == true ? tCfg.ManualPath : null;
            var disc = ClientDiscoveryService.DiscoverGenericTarget(target, manual);
            if (disc.IsFound && !string.IsNullOrWhiteSpace(disc.PrimaryPath))
                return (disc.PrimaryPath, true, "");
            return (null, false, $"本机未检测到 {target.DisplayName}（可在「进程代理」页手动指定路径）");
        }
        return (null, false, $"尚未配置「{item.Label}」可执行文件路径，请点击右上角「管理」指定");
    }

    private static Brush ParseFrozenBrushSafe(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var b = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex.Trim())!;
                b.Freeze();
                return b;
            }
        }
        catch { }
        var fallback = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString("#38BDF8")!;
        fallback.Freeze();
        return fallback;
    }

    [RelayCommand]
    public async Task LaunchQuickItemAsync(QuickLaunchSidebarItemVm? item)
    {
        if (item is null) return;
        var key = item.BuiltinTargetKey?.Trim().ToLowerInvariant();
        if (key is "classic" or "ide" or "cli" or "agy" && string.IsNullOrWhiteSpace(item.ExtraArguments))
        {
            await LaunchClientAsync(key);
            return;
        }

        await ClientLauncherService.LaunchClientAsync(
            displayName: $"{item.BrandName} {item.Label}".Trim(),
            exePath: item.ExecutablePath,
            isCli: item.IsCli,
            requireProxyGuard: item.EnableProxyGuard,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg),
            customExtraArguments: item.ExtraArguments);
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

        RebuildQuickLaunchBrands();
    }

    [RelayCommand]
    public async Task LaunchClientAsync(string targetKey)
    {
        var normalized = targetKey?.Trim().ToLowerInvariant() ?? "";
        switch (normalized)
        {
            case "claude":
                if (IsClaudeDesktopInstalled)
                    await LaunchExtraClientAsync("Claude Desktop", ClaudeDesktopExePath, isCli: false);
                else
                    await LaunchExtraClientAsync("Claude Code CLI", ClaudeCliExePath, isCli: true);
                return;
            case "claude-desktop":
                await LaunchExtraClientAsync("Claude Desktop", ClaudeDesktopExePath, isCli: false);
                return;
            case "claude-cli":
                await LaunchExtraClientAsync("Claude Code CLI", ClaudeCliExePath, isCli: true);
                return;
            case "codex":
                if (IsCodexDesktopInstalled)
                    await LaunchExtraClientAsync("Codex Desktop", CodexDesktopExePath, isCli: false);
                else
                    await LaunchExtraClientAsync("Codex CLI", CodexCliExePath, isCli: true);
                return;
            case "codex-desktop":
                await LaunchExtraClientAsync("Codex Desktop", CodexDesktopExePath, isCli: false);
                return;
            case "codex-cli":
                await LaunchExtraClientAsync("Codex CLI", CodexCliExePath, isCli: true);
                return;
        }

        var (target, exePath) = normalized switch
        {
            "ide" => (SwitchTarget.Ide, IdeExePath),
            "agy" or "cli" => (SwitchTarget.Agy, AgyExePath),
            _ => (SwitchTarget.Classic, ClassicExePath),
        };
        await LaunchClientByTargetAsync(target, exePath);
    }

    private Task LaunchExtraClientAsync(string displayName, string? exePath, bool isCli)
        => ClientLauncherService.LaunchClientAsync(
            displayName,
            exePath,
            isCli,
            requireProxyGuard: true,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg));

    private Task LaunchClientByTargetAsync(SwitchTarget target, string? exePath)
        => ClientLauncherService.LaunchAsync(
            target,
            exePath,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Connections.Dispose();
        Enhancement.Dispose();
        Plugins.Dispose();
        if (_pluginsChangedHandler is not null)
            AppServices.PluginsChanged -= _pluginsChangedHandler;
        if (_enhancementStatusHandler is not null)
            AppServices.EnhancementStatusChanged -= _enhancementStatusHandler;
        if (AppServices.Proxy is not null)
        {
            if (_proxyStateHandler is not null) AppServices.Proxy.StateChanged -= _proxyStateHandler;
            if (_proxyHealthHandler is not null) AppServices.Proxy.HealthMessageChanged -= _proxyHealthHandler;
        }
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        var raw = page?.ToLowerInvariant();
        if (raw == "logs")
        {
            Settings.SetSubTab("logs");
            CurrentPageKey = "settings";
            CurrentView = Settings;
            Connections.SetActive(false);
            return;
        }

        var key = raw switch
        {
            "accounts" => "accounts",
            "proxy" => "proxy",
            "connections" => "connections",
            "enhancement" => "enhancement",
            "pricing" => "pricing",
            "plugins" => "plugins",
            "settings" => "settings",
            _ => "dashboard",
        };
        CurrentPageKey = key;
        CurrentView = key switch
        {
            "accounts" => Accounts,
            "proxy" => ProxyVm,
            "connections" => Connections,
            "enhancement" => Enhancement,
            "pricing" => Pricing,
            "plugins" => Plugins,
            "settings" => Settings,
            _ => Dashboard,
        };

        Connections.SetActive(CurrentView is ConnectionsViewModel);
        if (CurrentView is DashboardViewModel) _ = Dashboard.RefreshAsync();
        if (CurrentView is AccountsViewModel) _ = Accounts.RefreshAsync();
        if (CurrentView is ProxyViewModel) ProxyVm.Refresh();
        if (CurrentView is PricingViewModel) Pricing.Refresh();
        if (CurrentView is PluginsViewModel) Plugins.Refresh();
        if (CurrentView is SettingsViewModel)
        {
            Settings.SetSubTab("general");
            Settings.ReloadFromConfig();
        }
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
