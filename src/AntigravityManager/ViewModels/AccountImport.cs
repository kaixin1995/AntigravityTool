using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Common.Logging;

namespace AntigravityManager.App.Services;

/// <summary>添加/导入账号的公共流程（refresh token → 换 access → userinfo/id_token/JSON 多重邮箱兜底 → upsert → 首次配额）。</summary>
public static class AccountImport
{
    /// <summary>从文本或 JSON 中结构化提取账号条目（保留邮箱、备注、优先级等字段）并按 token 去重。</summary>
    public static List<ImportAccountEntry> ExtractEntries(string text)
        => AccountImportParser.ExtractEntries(text);

    /// <summary>从文本中批量提取 refresh token（JSON 数组或纯文本均可）。</summary>
    public static List<string> ExtractRefreshTokens(string text)
        => AccountImportParser.ExtractRefreshTokens(text);

    /// <summary>用 refresh token 添加一个账号（简化重载）。</summary>
    public static Task<Account> AddByRefreshTokenAsync(string refreshToken, string? oauthClientKey = null)
        => AddAccountEntryAsync(new ImportAccountEntry(refreshToken), oauthClientKey);

    /// <summary>用结构化条目添加一个账号（支持客户端自动降级 + userinfo/id_token/JSON 三级邮箱兜底）。</summary>
    public static async Task<Account> AddAccountEntryAsync(ImportAccountEntry entry, string? defaultOauthClientKey = null)
    {
        var refreshToken = entry.RefreshToken?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new ArgumentException("refresh_token 为空");

        var usedClient = OAuthClients.Get(entry.OauthClientKey ?? defaultOauthClientKey ?? OAuthClients.PersonalKey);
        var oauth = AppServices.BuildOAuthService();

        // 1. 换 access token（区分网络故障、客户端不匹配与 invalid_grant）
        var refresh = await oauth.RefreshTokenWithStatusAsync(refreshToken, usedClient);
        if (!refresh.Success && !refresh.ConfirmedInvalidGrant
            && refresh.Error is not null
            && refresh.Error.Contains("client", StringComparison.OrdinalIgnoreCase))
        {
            var fallbackClient = usedClient.Key == OAuthClients.PersonalKey ? OAuthClients.GcpEnterprise : OAuthClients.Personal;
            AppLog.Warn($"Refresh Token 客户端不匹配，自动尝试 {fallbackClient.Label}");
            var retry = await oauth.RefreshTokenWithStatusAsync(refreshToken, fallbackClient);
            if (retry.Success && retry.Token is not null)
            {
                refresh = retry;
                usedClient = fallbackClient;
            }
        }

        if (!refresh.Success || refresh.Token is null)
        {
            if (refresh.ConfirmedInvalidGrant)
                throw new InvalidOperationException("refresh_token 已失效（invalid_grant 两次确认）");
            var route = oauth.ProxyOptions.DescribeEffectiveRoute().ShortLabel;
            throw new InvalidOperationException(
                $"无法连接 Google OAuth（当前出口：{route}，{refresh.Error ?? "网络错误"}）。如需代理，请将「本程序自身」切为「跟随系统」或「上游 SOCKS5」");
        }
        var form = refresh.Token;

        var token = new TokenData
        {
            AccessToken = form.AccessToken,
            RefreshToken = string.IsNullOrEmpty(form.RefreshToken) ? refreshToken : form.RefreshToken,
            ExpiresIn = form.ExpiresIn,
            ExpiryTimestamp = Account.NowSec() + form.ExpiresIn,
            TokenType = form.TokenType,
            OauthClientKey = usedClient.Key,
            IsGcpTos = usedClient.IsGcpEnterprise,
            IdToken = form.IdToken,
        };

        // 2. 三级邮箱与显示名解析：userinfo → id_token JWT → 导入 JSON 预设字段
        var (email, name) = await oauth.FetchUserInfoAsync(token.AccessToken);
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(name))
        {
            var (jwtEmail, jwtName) = OAuthService.TryExtractUserInfoFromIdToken(token.IdToken);
            if (string.IsNullOrWhiteSpace(email)) email = jwtEmail;
            if (string.IsNullOrWhiteSpace(name)) name = jwtName;
        }
        if (string.IsNullOrWhiteSpace(email)) email = entry.Email;
        if (string.IsNullOrWhiteSpace(name)) name = entry.Name;

        if (string.IsNullOrWhiteSpace(email))
        {
            var route = oauth.ProxyOptions.DescribeEffectiveRoute().ShortLabel;
            throw new InvalidOperationException($"无法获取账号邮箱（userinfo 失败且无 id_token/JSON 邮箱，当前出口：{route}）");
        }
        token.Email = email;

        // 3. 落盘（保留备份 JSON 中的自定义备注与优先级）
        var account = AppServices.AccountStore.Upsert(email, name, token);
        if (!string.IsNullOrWhiteSpace(entry.CustomLabel) && string.IsNullOrWhiteSpace(account.CustomLabel))
            account.CustomLabel = entry.CustomLabel.Trim();
        if (entry.Priority is >= 1 and <= 100)
            account.Priority = entry.Priority.Value;
        account.LastUsed = Account.NowSec();
        AppServices.AccountStore.Save(account);

        // 4. 首次配额刷新（best-effort，含 401 重试与 ProjectId 回写）
        try
        {
            await AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                account, acc => Task.Run(() => AppServices.AccountStore.Save(acc)));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{email}] 首次配额刷新失败：{ex.Message}");
        }

        return account;
    }
}
