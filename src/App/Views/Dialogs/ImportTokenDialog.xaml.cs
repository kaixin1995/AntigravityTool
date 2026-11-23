using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using Core.Accounts.OAuth;

namespace AntigravityManager.App.Views.Dialogs;

public partial class ImportTokenDialog : Window
{
    public List<ImportAccountEntry> Entries { get; private set; } = new();
    public List<string> Tokens => Entries.Select(e => e.RefreshToken).ToList();
    public string SelectedClientKey =>
        (ClientTypeBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? OAuthClients.PersonalKey;

    public ImportTokenDialog()
    {
        InitializeComponent();
        TokenBox.TextChanged += (_, _) =>
        {
            var entries = AccountImport.ExtractEntries(TokenBox.Text);
            int withEmail = entries.Count(e => !string.IsNullOrWhiteSpace(e.Email));
            HintText.Text = entries.Count == 0
                ? "尚未检测到以 1// 开头的 refresh_token"
                : withEmail > 0
                    ? $"已自动提取 {entries.Count} 个唯一账号（其中 {withEmail} 个包含预设邮箱）"
                    : $"已自动提取 {entries.Count} 个唯一 refresh_token";
        };
    }

    private void OnImportFromFile(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON / 文本文件 (*.json;*.txt;*.csv)|*.json;*.txt;*.csv|所有文件 (*.*)|*.*",
            Title = "选择包含 Refresh Token 的备份文件",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var content = System.IO.File.ReadAllText(dlg.FileName);
            TokenBox.Text = string.IsNullOrWhiteSpace(TokenBox.Text)
                ? content
                : TokenBox.Text + Environment.NewLine + content;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"读取文件失败：{ex.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Entries = AccountImport.ExtractEntries(TokenBox.Text);
        if (Entries.Count == 0)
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
