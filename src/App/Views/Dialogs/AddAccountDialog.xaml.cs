using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Common.Logging;

namespace AntigravityManager.App.Views.Dialogs;

public partial class AddAccountDialog : Window
{
    private OAuthCallbackServer? _callbackServer;
    private string _state = Guid.NewGuid().ToString("N");
    private string _authUrl = "";
    private bool _importing;

    public bool AccountAdded { get; private set; }
    public int ImportedCount { get; private set; }

    public AddAccountDialog()
    {
        InitializeComponent();
    }

    private OAuthClient SelectedClient =>
        OAuthClients.Get((ClientTypeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? OAuthClients.PersonalKey);

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (OAuthPanel is null || TokenPanel is null) return; // XAML 尚未完全加载
        bool oauthTab = TabOauth.IsChecked == true;
        OAuthPanel.Visibility = oauthTab ? Visibility.Visible : Visibility.Collapsed;
        TokenPanel.Visibility = oauthTab ? Visibility.Collapsed : Visibility.Visible;
        ClientTypePanel.Visibility = oauthTab ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(string text) => Dispatcher.Invoke(() => StatusText.Text = text);

    /// <summary>确保回调服务器与授权 URL 就绪。</summary>
    private string EnsureAuthUrl()
    {
        if (_callbackServer is null)
        {
            _callbackServer = new OAuthCallbackServer();
            _callbackServer.Start();
            _state = Guid.NewGuid().ToString("N");
            _authUrl = OAuthService.BuildAuthUrl(_callbackServer.RedirectUri!, _state, SelectedClient);
        }
        return _authUrl;
    }

    private async void OnStartOAuth(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        try
        {
            SetStatus("正在准备授权…");
            var url = EnsureAuthUrl();
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus("等待浏览器回调…（完成授权后本窗口自动继续）");

            var waitTask = _callbackServer!.Completion.Task;
            var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromMinutes(5)));
            if (finished != waitTask)
            {
                SetStatus("等待超时，可重试或使用手动粘贴。");
                return;
            }

            var (code, state, error) = waitTask.Result;
            if (code is null)
            {
                SetStatus($"授权失败：{error}");
                return;
            }
            await CompleteOAuthAsync(code);
        }
        catch (Exception ex)
        {
            SetStatus($"OAuth 异常：{ex.Message}");
            AppLog.Error("OAuth 流程异常", ex);
        }
    }

    private async void OnSubmitManualCode(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        var input = ManualCodeBox.Text.Trim();
        if (input.Length == 0) { SetStatus("请先粘贴回调 URL 或授权码"); return; }

        string? code = null;
        if (input.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            code = query["code"];
        }
        code ??= input;
        if (string.IsNullOrWhiteSpace(code)) { SetStatus("未能从输入中提取授权码"); return; }

        try
        {
            EnsureAuthUrl();
            await CompleteOAuthAsync(code);
        }
        catch (Exception ex)
        {
            SetStatus($"提交失败：{ex.Message}");
        }
    }

    private async Task CompleteOAuthAsync(string code)
    {
        _importing = true;
        try
        {
            SetStatus("正在换取凭据…");
            var oauth = new OAuthService();
            var token = await oauth.ExchangeCodeAsync(code, _callbackServer!.RedirectUri!, SelectedClient);

            SetStatus("正在获取账号信息…");
            var email = await oauth.FetchEmailAsync(token.AccessToken)
                ?? throw new InvalidOperationException("无法获取账号邮箱");

            var tokenData = new TokenData
            {
                AccessToken = token.AccessToken,
                RefreshToken = token.RefreshToken ?? "",
                ExpiresIn = token.ExpiresIn,
                ExpiryTimestamp = Account.NowSec() + token.ExpiresIn,
                TokenType = token.TokenType,
                OauthClientKey = SelectedClient.Key,
                IsGcpTos = SelectedClient.IsGcpEnterprise,
                IdToken = token.IdToken,
                Email = email,
            };

            SetStatus($"正在保存 {email} 并拉取配额…");
            var account = AppServices.AccountStore.Upsert(email, null, tokenData);
            account.LastUsed = Account.NowSec();
            AppServices.AccountStore.Save(account);

            try
            {
                var outcome = await AppServices.QuotaRefresher.RefreshAsync(account);
                AppServices.AccountStore.Save(outcome.Account);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[{email}] 首次配额刷新失败：{ex.Message}");
            }

            AccountAdded = true;
            ImportedCount = 1;
            SetStatus($"✅ 添加成功：{email}");
            await Task.Delay(600);
            DialogResult = true;
            Close();
        }
        finally { _importing = false; }
    }

    private void OnCopyAuthUrl(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = EnsureAuthUrl();
            Clipboard.SetText(url);
            SetStatus("授权链接已复制，可在任意浏览器打开完成授权（回调仍走本机监听端口）。");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async void OnImportTokens(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        var tokens = AccountImport.ExtractRefreshTokens(TokenBox.Text);
        if (tokens.Count == 0) { SetStatus("未发现以 1// 开头的 refresh_token"); return; }

        _importing = true;
        int ok = 0, fail = 0;
        foreach (var rt in tokens)
        {
            SetStatus($"导入 {ok + fail + 1}/{tokens.Count}…");
            try
            {
                await AccountImport.AddByRefreshTokenAsync(rt);
                ok++;
            }
            catch (Exception ex)
            {
                fail++;
                AppLog.Warn($"Token 导入失败：{ex.Message}");
            }
        }
        _importing = false;
        ImportedCount = ok;
        AccountAdded = ok > 0;
        SetStatus($"导入完成：成功 {ok}，失败 {fail}");
        if (ok > 0) { await Task.Delay(800); DialogResult = true; Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        _callbackServer?.Dispose();
        base.OnClosed(e);
    }
}
