using System.Windows;
using AntigravityManager.App.Services;

namespace AntigravityManager.App.Views.Dialogs;

public partial class ImportTokenDialog : Window
{
    public List<string> Tokens { get; private set; } = new();

    public ImportTokenDialog()
    {
        InitializeComponent();
        TokenBox.TextChanged += (_, _) =>
        {
            var n = AccountImport.ExtractRefreshTokens(TokenBox.Text).Count;
            HintText.Text = n == 0 ? "未提取" : $"已识别 {n} 个 refresh_token";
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

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
