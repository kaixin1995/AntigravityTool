using System.Text.RegularExpressions;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Storage;
using Core.Common.Logging;

namespace AntigravityManager.App.Services;

/// <summary>添加/导入账号的公共流程（refresh token → 换 access → userinfo → upsert → 强制配额）。</summary>
public static class AccountImport
{
    private static readonly Regex RtPattern = new(@"1//[A-Za-z0-9_\-]+", RegexOptions.Compiled);

    /// <summary>从文本中批量提取 refresh token（JSON 数组或纯文本均可）。</summary>
    public static List<string> ExtractRefreshTokens(string text)
    {
        var found = RtPattern.Matches(text ?? "")
            .Select(m => m.Value)
            .Distinct()
            .ToList();
        return found;
    }

    /// <summary>用 refresh token 添加一个账号（完整流程：换 token → userinfo → 落盘 → 首次配额）。</summary>
    public static async Task<Account> AddByRefreshTokenAsync(string refreshToken, string? oauthClientKey = null)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            throw new ArgumentException("refresh_token 为空");

        var client = OAuthClients.Get(oauthClientKey ?? OAuthClients.PersonalKey);
        var oauth = new Core.Accounts.OAuth.OAuthService();

        // 1. 换 access token
        var form = await oauth.RefreshTokenAsync(refreshToken, client)
            ?? throw new InvalidOperationException("refresh_token 已失效（invalid_grant 两次确认）");

        var token = new TokenData
        {
            AccessToken = form.AccessToken,
            RefreshToken = refreshToken,
            ExpiresIn = form.ExpiresIn,
            ExpiryTimestamp = Account.NowSec() + form.ExpiresIn,
            TokenType = form.TokenType,
            OauthClientKey = client.Key,
            IsGcpTos = client.IsGcpEnterprise,
            IdToken = form.IdToken,
        };

        // 2. userinfo 取邮箱
        var email = await oauth.FetchEmailAsync(token.AccessToken)
            ?? throw new InvalidOperationException("无法获取账号邮箱（userinfo 失败）");
        token.Email = email;

        // 3. 落盘
        var account = AppServices.AccountStore.Upsert(email, null, token);
        account.LastUsed = Account.NowSec();
        AppServices.AccountStore.Save(account);

        // 4. 首次配额刷新（best-effort）
        try
        {
            var outcome = await AppServices.QuotaRefresher.RefreshAsync(account);
            AppServices.AccountStore.Save(outcome.Account);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{email}] 首次配额刷新失败：{ex.Message}");
        }

        return account;
    }
}
