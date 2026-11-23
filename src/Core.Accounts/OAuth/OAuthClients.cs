using System.Net;
using System.Text.Json;
using Core.Accounts.GoogleApi;
using Core.Common.Logging;

namespace Core.Accounts.OAuth;

/// <summary>OAuth 客户端定义（照搬 AM modules/oauth.rs）。</summary>
public record OAuthClient(string Key, string ClientId, string ClientSecret, string Label)
{
    public bool IsGcpEnterprise => Key.Contains("gcp", StringComparison.OrdinalIgnoreCase)
                                || Key.Contains("vertex", StringComparison.OrdinalIgnoreCase);
}

/// <summary>内置客户端注册表。</summary>
public static class OAuthClients
{
    public const string PersonalKey = "antigravity_personal";
    public const string EnterpriseKey = "antigravity_gcp";

    public static readonly OAuthClient Personal = new(
        PersonalKey,
        "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com",
        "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",
        "Antigravity（标准个人）");

    public static readonly OAuthClient GcpEnterprise = new(
        EnterpriseKey,
        "884354919052-36trc1jjb3tguiac32ov6cod268c5blh.apps.googleusercontent.com",
        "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",
        "GCP / Vertex AI（企业）");

    public static readonly IReadOnlyList<OAuthClient> All = new[] { Personal, GcpEnterprise };

    public static OAuthClient Get(string key) =>
        All.FirstOrDefault(c => c.Key == key) ?? Personal;
}

public class TokenResponse
{
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public long ExpiresIn { get; set; }
    public string TokenType { get; set; } = "Bearer";
    public string? IdToken { get; set; }
    public string? Scope { get; set; }
}

/// <summary>token 端点原始应答。</summary>
public record TokenResult(bool Success, TokenResponse? Token, int? StatusCode, string? Error)
{
    public bool IsInvalidGrant => Error?.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>
/// Google OAuth 2.0 流程（授权 URL / code 换 token / 刷新 / userinfo）。
/// 刷新失败 invalid_grant 需 500ms 二次退避确认（防瞬时误杀，照搬 AM）。
/// </summary>
public class OAuthService
{
    public const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";

    private static readonly string[] Scopes =
    {
        "openid",
        "https://www.googleapis.com/auth/cloud-platform",
        "https://www.googleapis.com/auth/userinfo.email",
        "https://www.googleapis.com/auth/userinfo.profile",
        "https://www.googleapis.com/auth/cclog",
        "https://www.googleapis.com/auth/experimentsandconfigs",
        // 新版 agy CLI (v1.5.x) 必需
        "https://www.googleapis.com/auth/aicode",
    };

    public static string BuildAuthUrl(string redirectUri, string state, OAuthClient client)
    {
        var dict = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = string.Join(" ", Scopes),
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
            ["state"] = state,
        };
        var query = string.Join("&", dict.Select(kv =>
            $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{AuthEndpoint}?{query}";
    }

    /// <summary>
    /// 授权码换 token。客户端不匹配（unauthorized_client / invalid_client）时自动降级到另一个内置客户端。
    /// </summary>
    public async Task<TokenResponse> ExchangeCodeAsync(string code, string redirectUri, OAuthClient client)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["client_secret"] = client.ClientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        };

        var result = await PostFormRawAsync(form);
        if (result.Success && result.Token is not null) return result.Token;

        bool clientMismatch = result.StatusCode is 400 or 401 or 403
            && result.Error is not null
            && (result.Error.Contains("client", StringComparison.OrdinalIgnoreCase));
        if (clientMismatch)
        {
            var fallback = client.Key == OAuthClients.PersonalKey ? OAuthClients.GcpEnterprise : OAuthClients.Personal;
            AppLog.Warn($"OAuth 客户端不匹配，降级到 {fallback.Label}");
            var retryForm = new Dictionary<string, string>(form)
            {
                ["client_id"] = fallback.ClientId,
                ["client_secret"] = fallback.ClientSecret,
            };
            var retry = await PostFormRawAsync(retryForm);
            if (retry.Success && retry.Token is not null) return retry.Token;
            throw new InvalidOperationException($"授权码换 token 失败（含降级重试）：{retry.Error ?? $"HTTP {retry.StatusCode}"}");
        }
        throw new InvalidOperationException($"授权码换 token 失败：{result.Error ?? $"HTTP {result.StatusCode}"}");
    }

    /// <summary>刷新 access token。invalid_grant 两次确认后返回 null（凭据已死）。</summary>
    public async Task<TokenResponse?> RefreshTokenAsync(string refreshToken, OAuthClient client)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["client_secret"] = client.ClientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        };

        var first = await PostFormRawAsync(form);
        if (first.Success) return first.Token;
        if (!first.IsInvalidGrant) return null; // 网络错误/其他业务错：不判死，由调用方决定

        // invalid_grant：500ms 二次退避确认
        await Task.Delay(500);
        var second = await PostFormRawAsync(form);
        if (second.Success) return second.Token;
        if (second.IsInvalidGrant)
        {
            AppLog.Warn($"refresh_token 确认失效（invalid_grant 两次确认）");
            return null;
        }
        return null;
    }

    /// <summary>userinfo 端点取邮箱。</summary>
    public async Task<string?> FetchEmailAsync(string accessToken)
    {
        try
        {
            var client = GoogleApiClientFactory.GetDirect();
            using var req = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.UserAgent.ParseAdd(HubFingerprint.NativeOauthUserAgent);
            var res = await client.SendAsync(req);
            if (!res.IsSuccessStatusCode) return null;
            var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            return json.RootElement.TryGetProperty("email", out var email) ? email.GetString() : null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"userinfo 获取失败：{ex.Message}");
            return null;
        }
    }

    // ---------- 内部 ----------

    private static async Task<TokenResult> PostFormRawAsync(Dictionary<string, string> form)
    {
        try
        {
            var client = GoogleApiClientFactory.GetDirect();
            using var content = new FormUrlEncodedContent(form);
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = content };
            req.Headers.UserAgent.ParseAdd(HubFingerprint.NativeOauthUserAgent);
            var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            return ParseResult((int)res.StatusCode, body);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"OAuth token 端点网络错误：{ex.Message}");
            return new TokenResult(false, null, null, ex.Message);
        }
    }

    private static TokenResult ParseResult(int status, string body)
    {
        if (status is >= 200 and < 300)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                var token = new TokenResponse
                {
                    AccessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "",
                    RefreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
                    ExpiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt64(out var e) ? e : 3599,
                    TokenType = root.TryGetProperty("token_type", out var tt) ? tt.GetString() ?? "Bearer" : "Bearer",
                    IdToken = root.TryGetProperty("id_token", out var it) ? it.GetString() : null,
                    Scope = root.TryGetProperty("scope", out var sc) ? sc.GetString() : null,
                };
                return new TokenResult(true, token, status, null);
            }
            catch (Exception ex)
            {
                return new TokenResult(false, null, status, $"响应解析失败：{ex.Message}");
            }
        }

        string? err = null;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("error", out var e))
                err = e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText();
        }
        catch
        {
            err = body.Length > 200 ? body[..200] : body;
        }
        return new TokenResult(false, null, status, err);
    }
}
