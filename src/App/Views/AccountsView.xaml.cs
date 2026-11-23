using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using AntigravityManager.App.ViewModels;

namespace AntigravityManager.App.Views;

public partial class AccountsView : UserControl
{
    public AccountsView() => InitializeComponent();

    private AccountsViewModel Vm => (AccountsViewModel)DataContext;

    private void OnAddAccount(object sender, RoutedEventArgs e)
    {
        var dlg = new Dialogs.AddAccountDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            _ = Vm.RefreshCommand.ExecuteAsync(null);
        }
    }

    private async void OnImportTokens(object sender, RoutedEventArgs e)
    {
        var dlg = new Dialogs.ImportTokenDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        var tokens = dlg.Tokens;
        if (tokens.Count == 0) return;

        var ok = 0; var fail = 0;
        foreach (var rt in tokens)
        {
            try
            {
                await AccountImport.AddByRefreshTokenAsync(rt);
                ok++;
            }
            catch
            {
                fail++;
            }
        }
        MessageBox.Show($"导入完成：成功 {ok} 个，失败 {fail} 个", "批量导入",
            MessageBoxButton.OK, MessageBoxImage.Information);
        await Vm.RefreshCommand.ExecuteAsync(null);
    }
}
