using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AntigravityManager.App.Services;
using AntigravityManager.App.ViewModels;
using AntigravityManager.App.Views;
using Core.Accounts.Switching;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace AntigravityManager.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private DashboardView? _dashboardView;
    private AccountsView? _accountsView;
    private ProxyView? _proxyView;
    private ConnectionsView? _connectionsView;
    private EnhancementView? _enhancementView;
    private PricingView? _pricingView;
    private LogsView? _logsView;
    private SettingsView? _settingsView;
    private readonly DispatcherTimer _toastTimer;

    private TrayService? _tray;
    private Action<string>? _quotaObservedHandler;
    private Action<Core.Enhancement.EnhancementStatus>? _enhancementTrayHandler;
    private Action<string>? _enhancementPortLostHandler;
    private System.Timers.Timer? _autoRefreshTimer;
    private CancellationTokenSource _lifetimeCts = new();
    private DateTimeOffset? _lastAutoRefreshAt;
    private DateTimeOffset? _nextAutoRefreshAt;
    private bool? _activeAutoRefreshEnabled;
    private int _activeAutoRefreshIntervalMin;
    private string? _lastClientPathsKey;
    private bool _startupRefreshScheduled;
    private bool _runtimeInitialized;
    private bool _reallyExit;
    private bool _preparedForExit;

    public MainWindow()
    {
        InitializeComponent();

        var dashboard = new DashboardViewModel();
        var accounts = new AccountsViewModel();
        var proxy = new ProxyViewModel();
        var connections = new ConnectionsViewModel();
        var enhancement = new EnhancementViewModel(() => proxy.StartAsync(), ShowToast);
        var pricing = new PricingViewModel();
        var logs = new LogsViewModel();
        var settings = new SettingsViewModel();
        _vm = new MainViewModel(dashboard, accounts, proxy, connections, enhancement, pricing, logs, settings);
        DataContext = _vm;

        // 按需懒加载各页面 XAML 视觉树，降低冷启动耗时与静默托盘启动初始内存占用
        _dashboardView = new DashboardView { DataContext = dashboard };

        _vm.Toast += ShowToast;
        accounts.Toast += ShowToast;
        accounts.AccountSwitched += () => _ = dashboard.RefreshAsync();
        dashboard.Toast += ShowToast;
        dashboard.AccountQuotaUpdated += () => _ = accounts.RefreshAsync();
        proxy.Toast += ShowToast;
        connections.Toast += ShowToast;
        logs.Toast += ShowToast;
        settings.Toast += ShowToast;
        settings.ThemeChanged += theme => _vm.ApplyTheme(theme);

        // Antigravity 里每次刷新额度都会让本机重新估算"满额值多少"，账号页的提示随之更新
        if (AppServices.EnhancementRpc is not null)
        {
            _quotaObservedHandler = _ => Dispatcher.BeginInvoke(accounts.ApplyQuotaEstimates);
            AppServices.EnhancementRpc.QuotaObserved += _quotaObservedHandler;
        }

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBorder.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        Loaded += (_, _) => InitializeRuntime();
        Closing += OnClosing;
        IsVisibleChanged += (_, _) => SyncTrafficStatsPauseState();
        StateChanged += (_, _) => SyncTrafficStatsPauseState();

        _vm.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName != nameof(MainViewModel.CurrentView)) return;
            ContentHost.Content = GetOrCreateView(_vm.CurrentView);
            SyncTrafficStatsPauseState();
        };

        ContentHost.Content = _dashboardView;
    }

    private object GetOrCreateView(object viewModel) => viewModel switch
    {
        AccountsViewModel => _accountsView ??= new AccountsView { DataContext = _vm.Accounts },
        ProxyViewModel => _proxyView ??= new ProxyView { DataContext = _vm.ProxyVm },
        ConnectionsViewModel => _connectionsView ??= new ConnectionsView { DataContext = _vm.Connections },
        EnhancementViewModel => _enhancementView ??= new EnhancementView { DataContext = _vm.Enhancement },
        PricingViewModel => _pricingView ??= new PricingView { DataContext = _vm.Pricing },
        LogsViewModel => _logsView ??= new LogsView { DataContext = _vm.Logs },
        SettingsViewModel => _settingsView ??= new SettingsView { DataContext = _vm.Settings },
        _ => _dashboardView ??= new DashboardView { DataContext = _vm.Dashboard },
    };

    private void SyncTrafficStatsPauseState()
    {
        bool windowVisible = !_preparedForExit && IsVisible && WindowState != WindowState.Minimized;
        bool needsLiveTraffic = windowVisible && (_vm.CurrentView is DashboardViewModel or ProxyViewModel);
        AppServices.TrafficStats?.SetPaused(!needsLiveTraffic);
        _vm.ProxyVm.SetActive(windowVisible && _vm.CurrentView is ProxyViewModel);
        _vm.Connections.SetActive(windowVisible && _vm.CurrentView is ConnectionsViewModel);
        _vm.Enhancement.SetActive(windowVisible && _vm.CurrentView is EnhancementViewModel);
        _vm.Logs.SetActive(windowVisible && _vm.CurrentView is LogsViewModel);
    }

    private static string ComputeClientPathsKey(Core.Common.Config.AppConfig? cfg)
    {
        if (cfg is null) return "";
        return string.Join('|',
            cfg.Paths?.ClassicExecutable ?? "",
            cfg.Paths?.IdeExecutable ?? "",
            cfg.Paths?.CliExecutable ?? "",
            cfg.Proxy?.Targets?.DesktopPath ?? "",
            cfg.Proxy?.Targets?.CliPath ?? "",
            cfg.Proxy?.Targets?.ClaudeDesktopPath ?? "",
            cfg.Proxy?.Targets?.ClaudeCliPath ?? "",
            cfg.Proxy?.Targets?.CodexDesktopPath ?? "",
            cfg.Proxy?.Targets?.CodexCliPath ?? "");
    }

    /// <summary>初始化托盘、事件监听、自动刷新与自启代理（支持静默启动时在 Show 之前调用）。</summary>
    public void InitializeRuntime()
    {
        if (_runtimeInitialized || AppServices.AccountStore is null) return;
        _runtimeInitialized = true;

        _tray = new TrayService(
            this,
            toggleProxy: () => Dispatcher.BeginInvoke(async () =>
            {
                try { await _vm.ProxyVm.ToggleAsync(); }
                catch (Exception ex) { AppLog.Error($"托盘切换代理失败：{ex.Message}", ex); }
            }),
            refreshAllQuotas: () => Dispatcher.BeginInvoke(() => _ = RunAutoRefreshCycleAsync("托盘手动触发", notifyToast: true)),
            quickSwitchById: async accountId =>
            {
                var acc = await Task.Run(() => AppServices.AccountStore.GetById(accountId));
                if (acc is null)
                {
                    ShowToast("该账号已不存在");
                    return;
                }
                var result = await AppServices.SwitchService.SwitchAllInstalledAsync(acc);
                if (result.Success)
                    AppServices.RecordSwitchedAccountForEnhancement(acc.Email);
                ShowToast(result.Message);
                await _vm.Dashboard.RefreshAsync();
                await _vm.Accounts.RefreshAsync();
            },
            reinjectEnhancement: () => Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    if (AppServices.EnhancementStatus.State == Core.Enhancement.EnhancementConnectionState.Connected)
                        await _vm.Enhancement.ReinjectAsync();
                    else
                    {
                        _vm.Navigate("enhancement");
                        Show();
                        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                        Activate();
                    }
                }
                catch (Exception ex) { AppLog.Error($"托盘增强操作失败：{ex.Message}", ex); }
            }));
        _tray.ExitRequested += () =>
        {
            if (Application.Current is App app)
                app.BeginCleanExit();
            else
            {
                PrepareForExit();
                ForceCloseForExit();
                Application.Current?.Shutdown(0);
            }
        };
        _tray.EnhancementRecoveryRequested += () =>
        {
            if (_preparedForExit) return;
            _vm.Navigate("enhancement");
            _ = _vm.Enhancement.RefreshClientRunningNowAsync();
        };
        _tray.UpdateProxyState(AppServices.Proxy.State);
        _tray.UpdateEnhancementState(AppServices.EnhancementStatus);
        _enhancementTrayHandler = st =>
        {
            if (_preparedForExit) return;
            Dispatcher.BeginInvoke(() => _tray?.UpdateEnhancementState(st));
        };
        AppServices.EnhancementStatusChanged += _enhancementTrayHandler;
        _enhancementPortLostHandler = _reason =>
        {
            if (_preparedForExit) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_preparedForExit) return;
                _ = _vm.Enhancement.RefreshClientRunningNowAsync();
                ShowToast("检测到 Antigravity 更新/自重启后丢失调试端口，点击侧栏「桌面版」或增强页可一键重挂");
                _tray?.ShowEnhancementPortLostHint();
            });
        };
        AppServices.EnhancementDebugPortLost += _enhancementPortLostHandler;

        AppServices.Proxy.StateChanged += OnProxyStateChanged;
        AppServices.AccountStore.Changed += OnAccountsChanged;
        AppServices.ConfigSaved += OnConfigSaved;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        RefreshTrayAccounts();
        SetupAutoRefresh();
        _lastClientPathsKey = ComputeClientPathsKey(AppServices.Config);
        SyncTrafficStatsPauseState();

        _ = _vm.RefreshInstalledClientsAsync();
        _ = _vm.Dashboard.RefreshAsync();
        _ = _vm.Accounts.RefreshAsync();
        _vm.ProxyVm.Refresh();
        _vm.Settings.ReloadFromConfig();

        if (AppServices.Config.General.AutoStartProxy && AppServices.NativeBinariesPresent)
            _ = _vm.ProxyVm.StartAsync();
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (_preparedForExit) return;
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            AppServices.Proxy?.NotifyNetworkOrPowerResume("系统休眠唤醒");
    }

    private void OnAccountsChanged()
        => Dispatcher.BeginInvoke(RefreshTrayAccounts);

    private void OnConfigSaved()
        => Dispatcher.BeginInvoke(() =>
        {
            if (_preparedForExit) return;
            SetupAutoRefresh();
            _vm.ProxyVm.SyncSelfProxyFromConfig();
            _vm.Settings.SyncProxyFromConfig();
            _vm.Settings.SyncAutoRefreshFromConfig();
            _vm.Dashboard.RefreshProxySummary();
            _vm.Dashboard.SyncAutoRefreshPresetFromConfig();
            _vm.Accounts.SyncAutoRefreshPresetFromConfig();

            // 仅当客户端可执行路径真正变化时才重扫进程与注册表，切主题/改刷新间隔零冗余扫描
            var pathsKey = ComputeClientPathsKey(AppServices.Config);
            if (!string.Equals(pathsKey, _lastClientPathsKey, StringComparison.OrdinalIgnoreCase))
            {
                _lastClientPathsKey = pathsKey;
                Core.Common.Discovery.ClientDiscoveryService.InvalidateCache();
                _ = _vm.RefreshInstalledClientsAsync(forceRefresh: true);
            }
        });

    private void SetupAutoRefresh()
    {
        var cfg = AppServices.Config.AutoRefresh;
        int intervalMin = Math.Clamp(cfg.IntervalMinutes, 1, 1440);

        // 若自动刷新开关与间隔未变化（例如切换主题或修改代理模式），保持现有定时器不重置
        if (_activeAutoRefreshEnabled == cfg.Enabled
            && (!cfg.Enabled || _activeAutoRefreshIntervalMin == intervalMin))
            return;

        _activeAutoRefreshEnabled = cfg.Enabled;
        _activeAutoRefreshIntervalMin = intervalMin;

        if (_autoRefreshTimer is not null)
        {
            _autoRefreshTimer.Stop();
            _autoRefreshTimer.Dispose();
            _autoRefreshTimer = null;
        }

        if (!cfg.Enabled)
        {
            _nextAutoRefreshAt = null;
            UpdateAutoRefreshStatus("自动刷新已关闭");
            return;
        }

        var interval = TimeSpan.FromMinutes(intervalMin);
        _nextAutoRefreshAt = DateTimeOffset.Now.Add(interval);
        UpdateAutoRefreshStatus(FormatIdleAutoRefreshStatus(intervalMin));

        var ct = _lifetimeCts.Token;
        _autoRefreshTimer = new System.Timers.Timer(interval);
        _autoRefreshTimer.AutoReset = true;
        _autoRefreshTimer.Elapsed += (_, _) =>
        {
            if (ct.IsCancellationRequested || _preparedForExit) return;
            _ = Dispatcher.InvokeAsync(() => _ = RunAutoRefreshCycleAsync("定时后台刷新", notifyToast: false));
        };
        _autoRefreshTimer.Start();

        // 启动后 3 秒智能补刷：若存在活跃账号的配额缺失或距上次观测已超过刷新间隔，自动刷新一次（避免刚打开软件苦等 30 分钟）
        if (!_startupRefreshScheduled)
        {
            _startupRefreshScheduled = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(3000, ct);
                    if (ct.IsCancellationRequested || _preparedForExit) return;
                    if (!ShouldRunStartupStaleRefresh(intervalMin)) return;
                    await Dispatcher.InvokeAsync(() => _ = RunAutoRefreshCycleAsync("启动自动补刷", notifyToast: false));
                }
                catch (OperationCanceledException) { /* 正常退出 */ }
                catch (Exception ex) { AppLog.Debug($"启动补刷检查异常：{ex.Message}"); }
            }, ct);
        }
    }

    private bool ShouldRunStartupStaleRefresh(int intervalMin)
    {
        if (AppServices.AccountStore is null) return false;
        var active = AppServices.AccountStore.ListAll().Where(a => !a.IsBanned && !a.Disabled).ToList();
        if (active.Count == 0) return false;
        long staleThreshold = Core.Accounts.Models.Account.NowSec() - intervalMin * 60L;
        return active.Any(a =>
        {
            var latestObserved = a.QuotaGroups
                .SelectMany(g => g.Buckets)
                .Select(b => b.ObservedAt ?? 0L)
                .DefaultIfEmpty(0L)
                .Max();
            return latestObserved < staleThreshold;
        });
    }

    private async Task RunAutoRefreshCycleAsync(string reason, bool notifyToast)
    {
        var ct = _lifetimeCts.Token;
        if (ct.IsCancellationRequested || _preparedForExit) return;
        UpdateAutoRefreshStatus("正在后台自动刷新配额…");
        try
        {
            AppLog.Info($"开始{reason}全量配额");
            var (ok, fail) = await _vm.Accounts.RefreshAllSilentlyAsync(ct);
            if (ct.IsCancellationRequested || _preparedForExit) return;
            await _vm.Dashboard.RefreshAsync();
            RefreshTrayAccounts();
            _lastAutoRefreshAt = DateTimeOffset.Now;
            var intervalMin = Math.Clamp(AppServices.Config.AutoRefresh.IntervalMinutes, 1, 1440);
            _nextAutoRefreshAt = AppServices.Config.AutoRefresh.Enabled
                ? _lastAutoRefreshAt.Value.AddMinutes(intervalMin) : null;
            UpdateAutoRefreshStatus(AppServices.Config.AutoRefresh.Enabled
                ? FormatIdleAutoRefreshStatus(intervalMin) : "自动刷新已关闭");
            if (ok + fail > 0)
            {
                AppLog.Info($"{reason}完成：成功 {ok}，失败 {fail}");
                if (notifyToast)
                    ShowToast(fail == 0 ? $"配额刷新完成（成功 {ok}）" : $"配额刷新完成：成功 {ok}，失败 {fail}");
            }
        }
        catch (OperationCanceledException) { /* 退出中止 */ }
        catch (Exception ex)
        {
            AppLog.Warn($"{reason}异常：{ex.Message}");
            var intervalMin = Math.Clamp(AppServices.Config.AutoRefresh.IntervalMinutes, 1, 1440);
            UpdateAutoRefreshStatus(AppServices.Config.AutoRefresh.Enabled
                ? FormatIdleAutoRefreshStatus(intervalMin) : "自动刷新已关闭");
        }
    }

    private string FormatIdleAutoRefreshStatus(int intervalMin)
    {
        var lastPart = _lastAutoRefreshAt.HasValue ? $" · 上次 {_lastAutoRefreshAt.Value:HH:mm}" : "";
        var nextPart = _nextAutoRefreshAt.HasValue ? $" · 下次 {_nextAutoRefreshAt.Value:HH:mm}" : "";
        return $"自动刷新：每 {intervalMin} 分钟{lastPart}{nextPart}";
    }

    private void UpdateAutoRefreshStatus(string text)
    {
        if (_preparedForExit) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_preparedForExit) return;
            _vm.Dashboard.AutoRefreshStatusText = text;
            _vm.Accounts.AutoRefreshStatusText = text;
        });
    }

    private void RefreshTrayAccounts()
    {
        if (_preparedForExit || _tray is null || AppServices.AccountStore is null) return;
        _ = Task.Run(() =>
        {
            try
            {
                var accounts = AppServices.AccountStore.ListAll()
                    .Where(a => !a.Disabled && !a.HasSystemLock)
                    .Select(a => (a.Id, a.Email, a.DisplayName)).ToList();
                if (_preparedForExit) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_preparedForExit) return;
                    try { _tray?.RefreshAccounts(accounts); }
                    catch (Exception ex) { AppLog.Debug($"刷新托盘账号菜单失败：{ex.Message}"); }
                });
            }
            catch (Exception ex)
            {
                AppLog.Debug($"后台加载托盘账号菜单失败：{ex.Message}");
            }
        });
    }

    private void OnProxyStateChanged(ProxyState s)
    {
        if (_preparedForExit) return;
        Dispatcher.BeginInvoke(() => _tray?.UpdateProxyState(s));
    }

    /// <summary>在 UI 线程立即执行的快速清理（零阻塞）：隐藏窗口、释放托盘与全部定时器并解绑事件。</summary>
    public void PrepareForExit()
    {
        if (_preparedForExit) return;
        _preparedForExit = true;
        _reallyExit = true;

        try { _lifetimeCts.Cancel(); } catch { }
        try { _lifetimeCts.Dispose(); } catch { }

        try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        if (AppServices.Proxy is not null) AppServices.Proxy.StateChanged -= OnProxyStateChanged;
        if (AppServices.AccountStore is not null) AppServices.AccountStore.Changed -= OnAccountsChanged;
        if (_quotaObservedHandler is not null && AppServices.EnhancementRpc is not null)
            AppServices.EnhancementRpc.QuotaObserved -= _quotaObservedHandler;
        if (_enhancementTrayHandler is not null)
            AppServices.EnhancementStatusChanged -= _enhancementTrayHandler;
        if (_enhancementPortLostHandler is not null)
            AppServices.EnhancementDebugPortLost -= _enhancementPortLostHandler;
        AppServices.ConfigSaved -= OnConfigSaved;

        try { _toastTimer.Stop(); } catch { }
        if (_autoRefreshTimer is not null)
        {
            try { _autoRefreshTimer.Stop(); } catch { }
            try { _autoRefreshTimer.Dispose(); } catch { }
            _autoRefreshTimer = null;
        }

        try { _vm.Dispose(); } catch { }
        try { _vm.Dashboard.Dispose(); } catch { }
        try { _vm.ProxyVm.Dispose(); } catch { }
        try { _vm.Logs.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        _tray = null;

        try { Hide(); } catch { }
    }

    /// <summary>资源释放完成后关闭主窗口（若窗口未曾 Show 过则直接跳过，绝不抛异常）。</summary>
    public void ForceCloseForExit()
    {
        _reallyExit = true;
        try
        {
            if (IsLoaded) Close();
        }
        catch { /* ignore */ }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_reallyExit)
        {
            e.Cancel = true;   // 最小化到托盘
            Hide();
            _tray?.ShowMinimizedHintOnce();
            return;
        }
        PrepareForExit();
    }

    private void ShowToast(string message)
    {
        if (_preparedForExit) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_preparedForExit) return;
            ToastText.Text = message;
            ToastBorder.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    public void OpenQuickLaunchManagerDialog()
    {
        var current = AppServices.Config?.QuickLaunch ?? new Core.Common.Config.QuickLaunchConfig();
        current.EnsureInitialized();
        var dlg = new Views.Dialogs.QuickLaunchManagerDialog(current) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ResultConfig is not null)
            _vm.ApplyQuickLaunchConfig(dlg.ResultConfig);
    }

    private void OnManageQuickLaunchClick(object sender, RoutedEventArgs e) => OpenQuickLaunchManagerDialog();

    // ---------- 自定义窗口标题栏按钮 ----------

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            OnMaximizeClick(sender, e);
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* ignore */ }
        }
    }
}
