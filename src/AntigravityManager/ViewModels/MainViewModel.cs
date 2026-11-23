using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Proxy.Controller;

namespace AntigravityManager.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public DashboardViewModel Dashboard { get; }
    public AccountsViewModel Accounts { get; }
    public ProxyViewModel ProxyVm { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private ObservableObject _currentView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardPage))]
    [NotifyPropertyChangedFor(nameof(IsAccountsPage))]
    [NotifyPropertyChangedFor(nameof(IsProxyPage))]
    [NotifyPropertyChangedFor(nameof(IsLogsPage))]
    [NotifyPropertyChangedFor(nameof(IsSettingsPage))]
    private string _currentPageKey = "dashboard";

    [ObservableProperty]
    private bool _isProxyRunning;

    [ObservableProperty]
    private int _accountCount;

    public bool IsDashboardPage => CurrentPageKey == "dashboard";
    public bool IsAccountsPage => CurrentPageKey == "accounts";
    public bool IsProxyPage => CurrentPageKey == "proxy";
    public bool IsLogsPage => CurrentPageKey == "logs";
    public bool IsSettingsPage => CurrentPageKey == "settings";

    public bool IsDarkTheme => !string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase);
    public string ThemeToggleLabel => IsDarkTheme ? "浅色模式" : "深色模式";

    public MainViewModel(
        DashboardViewModel dashboard,
        AccountsViewModel accounts,
        ProxyViewModel proxy,
        LogsViewModel logs,
        SettingsViewModel settings)
    {
        Dashboard = dashboard;
        Accounts = accounts;
        ProxyVm = proxy;
        Logs = logs;
        Settings = settings;
        _currentView = dashboard;

        Dashboard.NavigateRequested += Navigate;
        Dashboard.ProxyToggleRequested += () => _ = ProxyVm.ToggleAsync();
        Dashboard.RemoteQuotaRefreshRequested += async () =>
        {
            var result = await Accounts.RefreshAllSilentlyAsync();
            await Dashboard.RefreshAsync();
            return result;
        };

        if (AppServices.Proxy is not null)
        {
            IsProxyRunning = AppServices.Proxy.State == ProxyState.Started;
            AppServices.Proxy.StateChanged += s =>
                Application.Current?.Dispatcher.BeginInvoke(() => IsProxyRunning = s == ProxyState.Started);
        }

        Accounts.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName == nameof(AccountsViewModel.TotalCount))
                AccountCount = Accounts.TotalCount;
        };
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        var key = page?.ToLowerInvariant() switch
        {
            "accounts" => "accounts",
            "proxy" => "proxy",
            "logs" => "logs",
            "settings" => "settings",
            _ => "dashboard",
        };
        CurrentPageKey = key;
        CurrentView = key switch
        {
            "accounts" => Accounts,
            "proxy" => ProxyVm,
            "logs" => Logs,
            "settings" => Settings,
            _ => Dashboard,
        };

        if (CurrentView is DashboardViewModel) _ = Dashboard.RefreshAsync();
        if (CurrentView is AccountsViewModel) _ = Accounts.RefreshAsync();
        if (CurrentView is ProxyViewModel) ProxyVm.Refresh();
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
