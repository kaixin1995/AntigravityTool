using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.ViewModels;

namespace AntigravityManager.App.Views;

public partial class ProxyView : UserControl
{
    private bool _syncingPassword;

    public ProxyView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncPasswordBoxFromVm();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ProxyViewModel oldVm)
            oldVm.PropertyChanged -= OnVmPropertyChanged;
        if (e.NewValue is ProxyViewModel newVm)
        {
            newVm.PropertyChanged += OnVmPropertyChanged;
            SyncPasswordBoxFromVm();
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProxyViewModel.UpstreamPassword) or nameof(ProxyViewModel.ShowPassword))
            SyncPasswordBoxFromVm();
    }

    private void SyncPasswordBoxFromVm()
    {
        if (DataContext is not ProxyViewModel vm) return;
        if (UpstreamPwdBox.Password == vm.UpstreamPassword) return;
        _syncingPassword = true;
        try { UpstreamPwdBox.Password = vm.UpstreamPassword; }
        finally { _syncingPassword = false; }
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword || DataContext is not ProxyViewModel vm) return;
        vm.UpstreamPassword = UpstreamPwdBox.Password;
    }

    private void OnTogglePasswordVisibility(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ProxyViewModel vm) return;
        vm.ShowPassword = !vm.ShowPassword;
        if (!vm.ShowPassword) SyncPasswordBoxFromVm();
    }
}
