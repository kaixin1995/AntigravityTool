using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using Core.Accounts.OAuth;

namespace AntigravityManager.App.Views.Dialogs;

public partial class ImportTokenDialog : Window
{
    public List<string> Tokens { get; private set; } = new();
    public string SelectedClientKey =>
        (ClientTypeBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? OAuthClients.PersonalKey;

    public ImportTokenDialog()
    {
        InitializeComponent();
        TokenBox.TextChanged += (_, _) =>
        {
            var n = AccountImport.ExtractRefreshTokens(TokenBox.Text).Count;
            HintText.Text = n == 0 ? "尚未检测到以 1// 开头的 refresh_token" : $"已自动提取 {n} 个唯一 refresh_token";
        };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Tokens = AccountImport.ExtractRefreshTokens(TokenBox.Text);
        if (Tokens.Count == 0)
        {
            MessageBox.Show("未发现以 1// 开头的 refresh_token", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        try { DialogResult = false; } catch (InvalidOperationException) { Close(); }
    }

    private void OnTitleDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { /* ignore */ }
    }
}
