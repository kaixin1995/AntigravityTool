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
    private readonly DashboardView _dashboardView;
    private readonly AccountsView _accountsView;
    private readonly ProxyView _proxyView;
    private readonly SettingsView _settingsView;
    private readonly DispatcherTimer _toastTimer;

    private TrayService? _tray;
    private System.Timers.Timer? _autoRefreshTimer;
    private CancellationTokenSource _lifetimeCts = new();
    private bool _runtimeInitialized;
    private bool _reallyExit;
    private bool _preparedForExit;

    public MainWindow()
    {
        InitializeComponent();

        var dashboard = new DashboardViewModel();
        var accounts = new AccountsViewModel();
        var proxy = new ProxyViewModel();
        var settings = new SettingsViewModel();
        _vm = new MainViewModel(dashboard, accounts, proxy, settings);
        DataContext = _vm;

        _dashboardView = new DashboardView { DataContext = dashboard };
        _accountsView = new AccountsView { DataContext = accounts };
        _proxyView = new ProxyView { DataContext = proxy };
        _settingsView = new SettingsView { DataContext = settings };

        accounts.Toast += ShowToast;
        dashboard.Toast += ShowToast;
        proxy.Toast += ShowToast;
        settings.Toast += ShowToast;
        settings.ThemeChanged += theme => _vm.ApplyTheme(theme);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBorder.Visibility = Visibility.Collapsed;
            _toastTimer.Stop();
        };

        Loaded += (_, _) => InitializeRuntime();
        Closing += OnClosing;

        _vm.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName != nameof(MainViewModel.CurrentView)) return;
            ContentHost.Content = _vm.CurrentView switch
            {
                AccountsViewModel => _accountsView,
                ProxyViewModel => _proxyView,
                SettingsViewModel => _settingsView,
                _ => _dashboardView,
            };
        };

        ContentHost.Content = _dashboardView;
    }

    /// <summary>初始化托盘、事件监听、自动刷新与自启代理（支持静默启动时在 Show 之前调用）。</summary>
    public void InitializeRuntime()
    {
        if (_runtimeInitialized || AppServices.AccountStore is null) return;
        _runtimeInitialized = true;

        _tray = new TrayService(
            this,
            () => Dispatcher.BeginInvoke(async () =>
            {
                try { await _vm.ProxyVm.ToggleAsync(); }
                catch (Exception ex) { AppLog.Error($"托盘切换代理失败：{ex.Message}", ex); }
            }),
            async accountId =>
            {
                var acc = await Task.Run(() => AppServices.AccountStore.GetById(accountId));
                if (acc is null)
                {
                    ShowToast("该账号已不存在");
                    return;
                }
                var result = await AppServices.SwitchService.SwitchAsync(acc, SwitchTarget.Agy);
                ShowToast(result.Message);
                await _vm.Dashboard.RefreshAsync();
            });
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
        _tray.UpdateProxyText(AppServices.Proxy.State == ProxyState.Started);

        AppServices.Proxy.StateChanged += OnProxyStateChanged;
        AppServices.AccountStore.Changed += OnAccountsChanged;
        AppServices.ConfigSaved += OnConfigSaved;

        RefreshTrayAccounts();
        SetupAutoRefresh();

        _ = _vm.Dashboard.RefreshAsync();
        _ = _vm.Accounts.RefreshAsync();
        _vm.ProxyVm.Refresh();
        _vm.Settings.ReloadFromConfig();

        if (AppServices.Config.General.AutoStartProxy && AppServices.NativeBinariesPresent)
            _ = _vm.ProxyVm.StartAsync();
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
            _vm.Dashboard.RefreshProxySummary();
        });

    private void SetupAutoRefresh()
    {
        if (_autoRefreshTimer is not null)
        {
            _autoRefreshTimer.Stop();
            _autoRefreshTimer.Dispose();
            _autoRefreshTimer = null;
        }

        var cfg = AppServices.Config.AutoRefresh;
        if (!cfg.Enabled) return;

        var ct = _lifetimeCts.Token;
        _autoRefreshTimer = new System.Timers.Timer(TimeSpan.FromMinutes(Math.Max(1, cfg.IntervalMinutes)));
        _autoRefreshTimer.AutoReset = true;
        _autoRefreshTimer.Elapsed += (_, _) =>
        {
            if (ct.IsCancellationRequested || _preparedForExit) return;
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (ct.IsCancellationRequested || _preparedForExit) return;
                try
                {
                    await _vm.Accounts.RefreshAllSilentlyAsync();
                    if (ct.IsCancellationRequested || _preparedForExit) return;
                    await _vm.Dashboard.RefreshAsync();
                    RefreshTrayAccounts();
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"后台自动刷新异常：{ex.Message}");
                }
            });
        };
        _autoRefreshTimer.Start();
    }

    private void RefreshTrayAccounts()
    {
        if (_preparedForExit || _tray is null || AppServices.AccountStore is null) return;
        try
        {
            var accounts = AppServices.AccountStore.ListAll()
                .Where(a => !a.Disabled && !a.HasSystemLock)
                .Select(a => (a.Id, a.Email, a.DisplayName)).ToList();
            _tray.RefreshAccounts(accounts);
        }
        catch (Exception ex)
        {
            AppLog.Debug($"刷新托盘账号菜单失败：{ex.Message}");
        }
    }

    private void OnProxyStateChanged(ProxyState s)
    {
        if (_preparedForExit) return;
        Dispatcher.BeginInvoke(() => _tray?.UpdateProxyText(s == ProxyState.Started));
    }

    /// <summary>在 UI 线程立即执行的快速清理（零阻塞）：隐藏窗口、释放托盘与全部定时器并解绑事件。</summary>
    public void PrepareForExit()
    {
        if (_preparedForExit) return;
        _preparedForExit = true;
        _reallyExit = true;

        try { _lifetimeCts.Cancel(); } catch { }
        try { _lifetimeCts.Dispose(); } catch { }

        if (AppServices.Proxy is not null) AppServices.Proxy.StateChanged -= OnProxyStateChanged;
        if (AppServices.AccountStore is not null) AppServices.AccountStore.Changed -= OnAccountsChanged;
        AppServices.ConfigSaved -= OnConfigSaved;

        try { _toastTimer.Stop(); } catch { }
        if (_autoRefreshTimer is not null)
        {
            try { _autoRefreshTimer.Stop(); } catch { }
            try { _autoRefreshTimer.Dispose(); } catch { }
            _autoRefreshTimer = null;
        }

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
