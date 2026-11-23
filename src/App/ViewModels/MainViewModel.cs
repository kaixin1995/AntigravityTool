using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Config;

namespace AntigravityManager.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public DashboardViewModel Dashboard { get; }
    public AccountsViewModel Accounts { get; }
    public ProxyViewModel ProxyVm { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private ObservableObject _currentView;

    public MainViewModel(
        DashboardViewModel dashboard,
        AccountsViewModel accounts,
        ProxyViewModel proxy,
        SettingsViewModel settings)
    {
        Dashboard = dashboard;
        Accounts = accounts;
        ProxyVm = proxy;
        Settings = settings;
        _currentView = dashboard;
    }

    [RelayCommand]
    private void Navigate(string page)
    {
        CurrentView = page switch
        {
            "dashboard" => Dashboard,
            "accounts" => Accounts,
            "proxy" => ProxyVm,
            "settings" => Settings,
            _ => Dashboard,
        };

        if (CurrentView is DashboardViewModel) Dashboard.RefreshCommand.Execute(null);
        if (CurrentView is AccountsViewModel) Accounts.RefreshCommand.Execute(null);
        if (CurrentView is ProxyViewModel) ProxyVm.RefreshCommand.Execute(null);
        if (CurrentView is SettingsViewModel) Settings.ReloadFromConfig();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        var app = Application.Current;
        var isDark = app.Resources.MergedDictionaries
            .Any(d => d.Source?.OriginalString.Contains("Dark.xaml") == true);
        ApplyTheme(isDark ? "Light" : "Dark");
    }

    public void ApplyTheme(string theme)
    {
        var app = Application.Current;
        var dict = app.Resources.MergedDictionaries;
        var themeDict = dict.FirstOrDefault(d => d.Source?.OriginalString.Contains("Themes/") == true);
        if (themeDict is not null) dict.Remove(themeDict);

        var uri = new Uri($"Themes/{theme}.xaml", UriKind.Relative);
        dict.Insert(0, new ResourceDictionary { Source = uri });
        AppServices.Config.Theme = theme.ToLowerInvariant();
        AppServices.SaveConfig();
    }

    public bool IsDarkTheme =>
        Application.Current.Resources.MergedDictionaries
            .Any(d => d.Source?.OriginalString.Contains("Dark.xaml") == true);
}
