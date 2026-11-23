using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using AntigravityManager.App.Services;
using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Common.Config;
using Core.Common.Logging;

namespace AntigravityManager.App.Views.Dialogs;

public partial class AddAccountDialog : Window
{
    private OAuthCallbackServer? _callbackServer;
    private string _state = Guid.NewGuid().ToString("N");
    private string _authUrl = "";
    private string? _preparedClientKey;
    private bool _importing;
    private bool _closed;
    private bool _initializingProxyUi;

    public bool AccountAdded { get; private set; }
    public int ImportedCount { get; private set; }

    public AddAccountDialog()
    {
        InitializeComponent();
        InitSelfProxySelector();
    }

    private void InitSelfProxySelector()
    {
        if (AppServices.Config is null) return;
        _initializingProxyUi = true;
        try
        {
            var up = AppServices.Config.Proxy.Upstream;
            var endpoint = !string.IsNullOrWhiteSpace(up.Host) && up.Port > 0
                ? $"{up.Host}:{up.Port}" : "未配置";
            UpstreamProxyOption.Content = $"使用上游 SOCKS5 代理（{endpoint}）";

            var currentMode = AppServices.Config.Proxy.EffectiveSelfProxyMode;
            foreach (ComboBoxItem item in SelfProxyModeBox.Items)
            {
                if (string.Equals(item.Tag as string, currentMode, StringComparison.OrdinalIgnoreCase))
                {
                    SelfProxyModeBox.SelectedItem = item;
                    break;
                }
            }
            UpdateNetworkRouteHint();
        }
        finally
        {
            _initializingProxyUi = false;
        }
    }

    private void UpdateNetworkRouteHint()
    {
        if (AppServices.Config is null || NetworkRouteHint is null) return;
        var opts = AppServices.GetSelfProxyOptions();
        var desc = opts.DescribeEffectiveRoute();
        var extra = opts.Mode == OutboundProxyMode.Upstream
            ? "；若默认浏览器打不开 Google 登录页，可点「复制授权链接」到已配置代理的浏览器打开"
            : "";
        NetworkRouteHint.Text = $"当前出口：{desc.SummaryText}{extra}";
    }

    private void OnSelfProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingProxyUi || AppServices.Config is null) return;
        var tag = (SelfProxyModeBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(tag)) return;
        AppServices.SetSelfProxyMode(tag);
        UpdateNetworkRouteHint();
        SetStatus($"已切换本程序出站模式：{AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().ShortLabel}");
    }

    private async void OnTestGoogleClick(object sender, RoutedEventArgs e)
    {
        if (AppServices.Config is null) return;
        TestGoogleBtn.IsEnabled = false;
        SetStatus("正在测试连接 Google OAuth…");
        try
        {
            var opts = AppServices.GetSelfProxyOptions();
            var res = await Task.Run(() => GoogleApiClientFactory.TestGoogleConnectivityAsync(opts));
            if (_closed) return;
            UpdateNetworkRouteHint();
            SetStatus((res.Reachable ? "✓ " : "✗ ") + res.Message);
        }
        catch (Exception ex)
        {
            SetStatus($"✗ 测试异常：{ex.Message}");
        }
        finally
        {
            if (!_closed) TestGoogleBtn.IsEnabled = true;
        }
    }

    private OAuthClient SelectedClient =>
        OAuthClients.Get((ClientTypeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? OAuthClients.PersonalKey);

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (OAuthPanel is null || TokenPanel is null) return;
        bool oauthTab = TabOauth.IsChecked == true;
        OAuthPanel.Visibility = oauthTab ? Visibility.Visible : Visibility.Collapsed;
        TokenPanel.Visibility = oauthTab ? Visibility.Collapsed : Visibility.Visible;
        // 两种导入方式都支持选择个人/GCP企业客户端
        ClientTypePanel.Visibility = Visibility.Visible;
    }

    private void SetStatus(string text)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(() => StatusText.Text = text);
    }

    /// <summary>确保回调服务器与授权 URL 就绪（若已消费/超时或切换了客户端类型，则重建监听）。</summary>
    private string PrepareFreshAuthUrl(bool forceNew)
    {
        var client = SelectedClient;
        bool needNew = forceNew
            || _callbackServer is null
            || _callbackServer.Completion.Task.IsCompleted
            || _preparedClientKey != client.Key;

        if (needNew)
        {
            _callbackServer?.Dispose();
            _callbackServer = new OAuthCallbackServer();
            _callbackServer.Start();
            _state = Guid.NewGuid().ToString("N");
            _preparedClientKey = client.Key;
            _authUrl = OAuthService.BuildAuthUrl(_callbackServer.RedirectUri!, _state, client);
        }
        return _authUrl;
    }

    private async void OnStartOAuth(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        try
        {
            SetStatus("正在启动本地环回监听…");
            var url = PrepareFreshAuthUrl(forceNew: true);
            var server = _callbackServer!;
            var expectedState = _state;
            var client = SelectedClient;

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus("等待浏览器回调…（完成 Google 登录后本窗口自动继续）");

            var waitTask = server.Completion.Task;
            var finished = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromMinutes(5)));
            if (_closed) return;
            if (finished != waitTask)
            {
                SetStatus("等待超时，可重新点击「开始授权」或手动粘贴回调链接。");
                return;
            }
            if (waitTask.IsCanceled) return;

            var (code, state, error) = await waitTask;
            if (code is null)
            {
                SetStatus($"授权失败：{error ?? "用户取消"}");
                return;
            }
            // CSRF state 校验
            if (!string.Equals(state, expectedState, StringComparison.Ordinal))
            {
                SetStatus("安全校验失败：回调 state 不匹配，请重新发起授权。");
                AppLog.Warn("OAuth 回调 state 不匹配，已拒绝本次授权");
                return;
            }
            await CompleteOAuthAsync(code, server.RedirectUri!, client);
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
        string? pastedRedirectUri = null;
        if (input.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(input, UriKind.Absolute, out var uri))
        {
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            code = query["code"];
            var pastedState = query["state"];
            if (_callbackServer is not null && !string.IsNullOrEmpty(pastedState)
                && !string.Equals(pastedState, _state, StringComparison.Ordinal))
            {
                SetStatus("回调链接中的 state 与当前会话不匹配，请重新获取授权链接。");
                return;
            }
            pastedRedirectUri = uri.GetLeftPart(UriPartial.Path);
        }
        code ??= input;
        if (string.IsNullOrWhiteSpace(code)) { SetStatus("未能从输入中提取授权码"); return; }

        try
        {
            var redirectUri = pastedRedirectUri ?? _callbackServer?.RedirectUri;
            if (string.IsNullOrWhiteSpace(redirectUri))
            {
                PrepareFreshAuthUrl(forceNew: false);
                redirectUri = _callbackServer!.RedirectUri!;
            }
            await CompleteOAuthAsync(code, redirectUri, SelectedClient);
        }
        catch (Exception ex)
        {
            SetStatus($"提交失败：{ex.Message}");
        }
    }

    private async Task CompleteOAuthAsync(string code, string redirectUri, OAuthClient client)
    {
        _importing = true;
        try
        {
            SetStatus("正在换取凭据…");
            var oauth = AppServices.BuildOAuthService();
            var exchange = await oauth.ExchangeCodeWithClientAsync(code, redirectUri, client);
            var token = exchange.Token;
            var usedClient = exchange.UsedClient;

            if (string.IsNullOrWhiteSpace(token.RefreshToken))
                throw new InvalidOperationException("Google 未返回 refresh_token，请在授权页重新勾选全部权限后重试");

            SetStatus("正在获取账号信息…");
            var (email, name) = await oauth.FetchUserInfoAsync(token.AccessToken);
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(name))
            {
                var (jwtEmail, jwtName) = OAuthService.TryExtractUserInfoFromIdToken(token.IdToken);
                if (string.IsNullOrWhiteSpace(email)) email = jwtEmail;
                if (string.IsNullOrWhiteSpace(name)) name = jwtName;
            }
            if (string.IsNullOrWhiteSpace(email))
                throw new InvalidOperationException("无法获取账号邮箱");

            var tokenData = new TokenData
            {
                AccessToken = token.AccessToken,
                RefreshToken = token.RefreshToken,
                ExpiresIn = token.ExpiresIn,
                ExpiryTimestamp = Account.NowSec() + token.ExpiresIn,
                TokenType = token.TokenType,
                OauthClientKey = usedClient.Key,
                IsGcpTos = usedClient.IsGcpEnterprise,
                IdToken = token.IdToken,
                Email = email,
            };

            SetStatus($"正在保存 {email} 并拉取配额…");
            var account = AppServices.AccountStore.Upsert(email, name, tokenData);
            account.LastUsed = Account.NowSec();
            AppServices.AccountStore.Save(account);

            try
            {
                await AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                    account, acc => Task.Run(() => AppServices.AccountStore.Save(acc)));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[{email}] 首次配额刷新失败：{ex.Message}");
            }

            AccountAdded = true;
            ImportedCount = 1;
            SetStatus($"添加成功：{email}");
            await Task.Delay(500);
            CloseWithSuccess();
        }
        finally { _importing = false; }
    }

    private void OnCopyAuthUrl(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = PrepareFreshAuthUrl(forceNew: false);
            Clipboard.SetText(url);
            SetStatus("授权链接已复制，可在任意浏览器打开完成授权（回调仍走本机环回端口）。");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void OnLoadTokenFile(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "JSON / 文本文件 (*.json;*.txt;*.csv)|*.json;*.txt;*.csv|所有文件 (*.*)|*.*",
            Title = "选择包含 Refresh Token 的账号文件",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var text = System.IO.File.ReadAllText(dlg.FileName);
            TokenBox.Text = string.IsNullOrWhiteSpace(TokenBox.Text)
                ? text
                : TokenBox.Text + Environment.NewLine + text;
            var entries = AccountImport.ExtractEntries(TokenBox.Text);
            SetStatus($"已加载文件，检测到 {entries.Count} 个唯一账号凭据。");
        }
        catch (Exception ex)
        {
            SetStatus($"读取文件失败：{ex.Message}");
        }
    }

    private async void OnImportTokens(object sender, RoutedEventArgs e)
    {
        if (_importing) return;
        var entries = AccountImport.ExtractEntries(TokenBox.Text);
        if (entries.Count == 0) { SetStatus("未发现以 1// 开头的 refresh_token"); return; }

        var clientKey = SelectedClient.Key;
        _importing = true;
        int ok = 0, fail = 0;
        string? lastErr = null;
        try
        {
            foreach (var entry in entries)
            {
                if (_closed) return;
                var hint = !string.IsNullOrWhiteSpace(entry.Email) ? $"（{entry.Email}）" : "";
                SetStatus($"正在验证导入 {ok + fail + 1}/{entries.Count}{hint}…");
                try
                {
                    await AccountImport.AddAccountEntryAsync(entry, clientKey);
                    ok++;
                }
                catch (Exception ex)
                {
                    fail++;
                    lastErr = ex.Message;
                    AppLog.Warn($"Token 导入失败：{ex.Message}");
                }
            }
        }
        finally { _importing = false; }

        ImportedCount = ok;
        AccountAdded = ok > 0;
        SetStatus(fail == 0
            ? $"导入完成：成功 {ok} 个"
            : $"导入完成：成功 {ok}，失败 {fail}（{lastErr}）");
        if (ok > 0)
        {
            await Task.Delay(700);
            CloseWithSuccess();
        }
    }

    private void CloseWithSuccess()
    {
        if (_closed || !IsLoaded) return;
        try
        {
            DialogResult = true;
            Close();
        }
        catch (InvalidOperationException) { /* 对话框已被用户手动关闭 */ }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _callbackServer?.Dispose();
        _callbackServer = null;
        base.OnClosed(e);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnTitleDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        try { DragMove(); } catch { /* ignore */ }
    }
}
