using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using AntigravityManager.App.ViewModels;
using AntigravityManager.App.Views;
using Core.Accounts.Switching;
using Core.Proxy.Controller;

namespace AntigravityManager.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private TrayService? _tray;
    private System.Timers.Timer? _autoRefreshTimer;
    private bool _reallyExit;

    public MainWindow()
    {
        InitializeComponent();

        var dashboard = new DashboardViewModel();
        var accounts = new AccountsViewModel();
        var proxy = new ProxyViewModel();
        var settings = new SettingsViewModel();
        _vm = new MainViewModel(dashboard, accounts, proxy, settings);
        DataContext = _vm;

        accounts.Toast += ShowToast;
        dashboard.Toast += ShowToast;
        proxy.Toast += ShowToast;
        settings.Toast += ShowToast;
        settings.ThemeChanged += theme => _vm.ApplyTheme(theme);

        Loaded += OnLoaded;
        Closing += OnClosing;
        if (AppServices.Proxy is not null)
            AppServices.Proxy.StateChanged += OnProxyStateChanged;

        _vm.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName != nameof(MainViewModel.CurrentView)) return;
            ContentHost.Content = _vm.CurrentView switch
            {
                AccountsViewModel a => (object)new AccountsView { DataContext = a },
                ProxyViewModel p => new ProxyView { DataContext = p },
                SettingsViewModel s => new SettingsView { DataContext = s },
                _ => new DashboardView { DataContext = dashboard },
            };
        };

        ContentHost.Content = new DashboardView { DataContext = dashboard };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 离屏渲染/设计时下 AppServices 未初始化，跳过业务装配
        if (AppServices.AccountStore is null) return;

        _tray = new TrayService(
            this,
            () => AppServices.Proxy.State == ProxyState.Started,
            () => Dispatcher.InvokeAsync(async () => await _vm.ProxyVm.ToggleAsync()),
            () => AppServices.AccountStore.ListAll()
                .Where(a => !a.Disabled)
                .Select(a => (a.Email, a.DisplayName)).ToList(),
            async index =>
            {
                var list = AppServices.AccountStore.ListAll().Where(a => !a.Disabled).ToList();
                if (index < 0 || index >= list.Count) return;
                var result = await AppServices.SwitchService.SwitchAsync(list[index], Core.Accounts.Switching.SwitchTarget.Agy);
                ShowToast(result.Message);
            });
        _tray.ExitRequested += () => { _reallyExit = true; Close(); };
        _tray.UpdateProxyText(AppServices.Proxy.State == ProxyState.Started);
        RefreshTrayAccounts();

        SetupAutoRefresh();

        _vm.Dashboard.RefreshCommand.Execute(null);
        _vm.Accounts.RefreshCommand.Execute(null);
        _vm.ProxyVm.RefreshCommand.Execute(null);

        if (AppServices.Config.General.AutoStartProxy && AppServices.NativeBinariesPresent)
            _ = _vm.ProxyVm.StartAsync();
    }

    private void SetupAutoRefresh()
    {
        var cfg = AppServices.Config.AutoRefresh;
        if (!cfg.Enabled) return;
        _autoRefreshTimer = new System.Timers.Timer(TimeSpan.FromMinutes(Math.Max(1, cfg.IntervalMinutes)));
        _autoRefreshTimer.Elapsed += async (_, _) =>
            await Dispatcher.InvokeAsync(async () =>
            {
                await _vm.Accounts.RefreshAllSilentlyAsync();
                await _vm.Dashboard.RefreshAsync();
                RefreshTrayAccounts();
            });
        _autoRefreshTimer.Start();
    }

    private void RefreshTrayAccounts()
    {
        var accounts = AppServices.AccountStore.ListAll()
            .Where(a => !a.Disabled)
            .Select(a => (a.Email, a.DisplayName)).ToList();
        _tray?.RefreshAccounts(accounts);
    }

    private void OnProxyStateChanged(ProxyState s)
        => Dispatcher.Invoke(() => _tray?.UpdateProxyText(s == ProxyState.Started));

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_reallyExit)
        {
            e.Cancel = true;   // 最小化到托盘
            Hide();
            return;
        }
        _autoRefreshTimer?.Stop();
        _autoRefreshTimer?.Dispose();
        try { AppServices.Proxy.Stop(); } catch { }
        try { AppServices.TrafficStats.Stop(); } catch { }
        _tray?.Dispose();
    }

    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    private void ShowToast(string message)
    {
        Dispatcher.Invoke(() =>
        {
            ToastText.Text = message;
            ToastBorder.Visibility = Visibility.Visible;
            _toastTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3.4) };
            _toastTimer.Tick += (_, _) =>
            {
                ToastBorder.Visibility = Visibility.Collapsed;
                _toastTimer.Stop();
            };
            _toastTimer.Start();
        });
    }
}
