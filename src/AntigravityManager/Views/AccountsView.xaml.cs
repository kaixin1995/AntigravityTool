using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using AntigravityManager.App.ViewModels;
using Core.Common.Logging;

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

    private void OnEditAccountDetail(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: AccountRowVm row }) return;
        var fresh = AppServices.AccountStore.GetById(row.Id) ?? row.Model;
        var dlg = new Dialogs.AccountDetailDialog(fresh, row.IsCurrentAccount) { Owner = Window.GetWindow(this) };
        bool? result = dlg.ShowDialog();
        if ((result == true && dlg.Saved) || dlg.QuotaRefreshed)
        {
            _ = Vm.RefreshCommand.ExecuteAsync(null);
        }
    }

    private async void OnImportTokens(object sender, RoutedEventArgs e)
    {
        var dlg = new Dialogs.ImportTokenDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        var entries = dlg.Entries;
        if (entries.Count == 0) return;

        Vm.IsBusy = true;
        int ok = 0, fail = 0;
        string? lastError = null;
        try
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var label = !string.IsNullOrWhiteSpace(entries[i].Email) ? $"（{entries[i].Email}）" : "";
                Vm.BusyText = $"正在导入账号 ({i + 1}/{entries.Count}){label}…";
                try
                {
                    await AccountImport.AddAccountEntryAsync(entries[i], dlg.SelectedClientKey);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    lastError = ex.Message;
                    AppLog.Warn($"批量导入 Token 失败：{ex.Message}");
                }
            }
        }
        finally
        {
            Vm.IsBusy = false;
        }

        await Vm.RefreshCommand.ExecuteAsync(null);
        var summary = fail == 0
            ? $"批量导入完成：成功 {ok} 个"
            : $"导入完成：成功 {ok} 个，失败 {fail} 个（{lastError}）";
        MessageBox.Show(summary, "批量导入", MessageBoxButton.OK,
            fail == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }
}
