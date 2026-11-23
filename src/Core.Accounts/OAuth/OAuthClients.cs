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

/// <summary>授权码换 token 结果（保留最终生效的 OAuthClient，以便降级重试后写入正确的 OauthClientKey）。</summary>
public record ExchangeOutcome(TokenResponse Token, OAuthClient UsedClient);

/// <summary>刷新 token 结果（显式区分确认 invalid_grant 与瞬时网络/服务端故障，避免误杀账号）。</summary>
public record RefreshOutcome(TokenResponse? Token, bool ConfirmedInvalidGrant, string? Error)
{
    public bool Success => Token is not null && !string.IsNullOrEmpty(Token.AccessToken);
}

public record ManualCallbackParseResult(bool Ok, string? Code, string? State, string? RedirectUri, string? Error);

/// <summary>
/// Google OAuth 2.0 流程（授权 URL / code 换 token / 刷新 / userinfo）。
/// 支持随管理面配置走上游 SOCKS5 代理；刷新失败 invalid_grant 需 500ms 二次退避确认。
/// </summary>
public class OAuthService
{
    public const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";

    private readonly OutboundProxyOptions _proxyOptions;

    public OAuthService(OutboundProxyOptions proxyOptions)
    {
        _proxyOptions = proxyOptions ?? OutboundProxyOptions.SystemDefault;
    }

    public OAuthService(string? proxyHost = null, int proxyPort = 0, string? proxyUser = null, string? proxyPass = null)
    {
        _proxyOptions = !string.IsNullOrWhiteSpace(proxyHost) && proxyPort > 0
            ? new OutboundProxyOptions(OutboundProxyMode.Upstream, proxyHost, proxyPort, proxyUser, proxyPass)
            : OutboundProxyOptions.SystemDefault;
    }

    public OutboundProxyOptions ProxyOptions => _proxyOptions;

    private HttpClient Client => GoogleApiClientFactory.GetClient(_proxyOptions);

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
    /// 解析手动粘贴的回调 URL 或纯授权码：自动去除复制时夹带的换行、空格与引号；
    /// 若粘贴的是残缺链接（不含 code 参数），明确报错而非把垃圾字符串发往 Google。
    /// </summary>
    public static ManualCallbackParseResult ParseManualCallbackInput(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return new ManualCallbackParseResult(false, null, null, null, "请先粘贴回调 URL 或授权码");

        // 过滤粘贴中可能夹带的换行、制表符、空格及首尾引号
        var cleaned = string.Concat(rawInput.Where(c => !char.IsWhiteSpace(c))).Trim('"', '\'');
        if (cleaned.Length == 0)
            return new ManualCallbackParseResult(false, null, null, null, "请先粘贴回调 URL 或授权码");

        if (cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri))
                return new ManualCallbackParseResult(false, null, null, null, "回调 URL 格式无效，请确认已复制完整地址栏链接");

            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var err = query["error"];
            if (!string.IsNullOrWhiteSpace(err))
                return new ManualCallbackParseResult(false, null, query["state"], uri.GetLeftPart(UriPartial.Path), $"授权被拒绝或取消（{err}）");

            var code = query["code"];
            if (string.IsNullOrWhiteSpace(code))
                return new ManualCallbackParseResult(false, null, query["state"], uri.GetLeftPart(UriPartial.Path), "回调 URL 中未找到 code 参数，请确认粘贴的是登录完成后的回调地址");

            return new ManualCallbackParseResult(true, code.Trim(), query["state"]?.Trim(), uri.GetLeftPart(UriPartial.Path), null);
        }

        // 检测是否只复制了半截查询参数/scope 片段而非授权码
        if (cleaned.Contains("googleapis.com/auth", StringComparison.OrdinalIgnoreCase)
            || cleaned.Contains("prompt=consent", StringComparison.OrdinalIgnoreCase))
        {
            // 尝试从残缺查询串里抢救 code=...
            var pseudoQuery = cleaned.StartsWith("?") ? cleaned : "?" + cleaned.TrimStart('&');
            var q = System.Web.HttpUtility.ParseQueryString(pseudoQuery);
            var rescued = q["code"];
            if (!string.IsNullOrWhiteSpace(rescued))
                return new ManualCallbackParseResult(true, rescued.Trim(), q["state"]?.Trim(), null, null);

            return new ManualCallbackParseResult(false, null, null, null,
                "粘贴内容似乎是不完整的 URL 片段（缺少 code 参数），请复制浏览器地址栏完整链接（以 http://localhost: 开头）");
        }

        return new ManualCallbackParseResult(true, cleaned, null, null, null);
    }

    /// <summary>
    /// 授权码换 token，并返回最终生效的客户端（客户端不匹配时自动降级到另一个内置客户端）。
    /// </summary>
    public async Task<ExchangeOutcome> ExchangeCodeWithClientAsync(string code, string redirectUri, OAuthClient client)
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
        if (result.Success && result.Token is not null)
            return new ExchangeOutcome(result.Token, client);

        bool clientMismatch = result.StatusCode is 400 or 401 or 403
            && result.Error is not null
            && result.Error.Contains("client", StringComparison.OrdinalIgnoreCase);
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
            if (retry.Success && retry.Token is not null)
                return new ExchangeOutcome(retry.Token, fallback);
            throw new InvalidOperationException($"授权码换 token 失败（含降级重试）：{retry.Error ?? $"HTTP {retry.StatusCode}"}");
        }
        throw new InvalidOperationException($"授权码换 token 失败：{result.Error ?? $"HTTP {result.StatusCode}"}");
    }

    public async Task<TokenResponse> ExchangeCodeAsync(string code, string redirectUri, OAuthClient client)
        => (await ExchangeCodeWithClientAsync(code, redirectUri, client)).Token;

    /// <summary>
    /// 刷新 access token，明确区分“二次确认 invalid_grant”与“网络/其他临时失败”。
    /// </summary>
    public async Task<RefreshOutcome> RefreshTokenWithStatusAsync(string refreshToken, OAuthClient client)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["client_secret"] = client.ClientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        };

        var first = await PostFormRawAsync(form);
        if (first.Success && first.Token is not null)
            return new RefreshOutcome(first.Token, ConfirmedInvalidGrant: false, Error: null);

        if (!first.IsInvalidGrant)
        {
            // 网络错误/限流/5xx 等临时故障：绝不误判凭据死亡
            return new RefreshOutcome(null, ConfirmedInvalidGrant: false, Error: first.Error ?? $"HTTP {first.StatusCode}");
        }

        // invalid_grant：500ms 二次退避确认
        await Task.Delay(500);
        var second = await PostFormRawAsync(form);
        if (second.Success && second.Token is not null)
            return new RefreshOutcome(second.Token, ConfirmedInvalidGrant: false, Error: null);

        if (second.IsInvalidGrant)
        {
            AppLog.Warn("refresh_token 确认失效（invalid_grant 两次确认）");
            return new RefreshOutcome(null, ConfirmedInvalidGrant: true, Error: "invalid_grant");
        }
        return new RefreshOutcome(null, ConfirmedInvalidGrant: false, Error: second.Error ?? $"HTTP {second.StatusCode}");
    }

    /// <summary>刷新 access token（简化封装）。</summary>
    public async Task<TokenResponse?> RefreshTokenAsync(string refreshToken, OAuthClient client)
        => (await RefreshTokenWithStatusAsync(refreshToken, client)).Token;

    /// <summary>userinfo 端点取邮箱与显示名。</summary>
    public async Task<(string? Email, string? Name)> FetchUserInfoAsync(string accessToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("User-Agent", HubFingerprint.NativeOauthUserAgent);
            using var res = await Client.SendAsync(req);
            if (!res.IsSuccessStatusCode) return (null, null);
            using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = json.RootElement;
            var email = root.TryGetProperty("email", out var e) ? e.GetString() : null;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            return (email, name);
        }
        catch (Exception ex)
        {
            var friendly = GoogleApiClientFactory.FormatNetworkError(ex, _proxyOptions);
            AppLog.Warn($"userinfo 获取失败：{friendly}");
            return (null, null);
        }
    }

    /// <summary>userinfo 端点取邮箱（兼容封装）。</summary>
    public async Task<string?> FetchEmailAsync(string accessToken)
        => (await FetchUserInfoAsync(accessToken)).Email;

    /// <summary>从 Google 返回的 id_token (JWT) 中安全解析 email 与 name 声明，作为 userinfo 超时/受限时的零网络开销兜底。</summary>
    public static (string? Email, string? Name) TryExtractUserInfoFromIdToken(string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return (null, null);
        try
        {
            var parts = idToken.Split('.');
            if (parts.Length < 2) return (null, null);
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = payload.Length % 4;
            if (mod == 2) payload += "==";
            else if (mod == 3) payload += "=";
            else if (mod == 1) return (null, null);

            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            var email = root.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            return (email, name);
        }
        catch
        {
            return (null, null);
        }
    }

    // ---------- 内部 ----------

    private async Task<TokenResult> PostFormRawAsync(Dictionary<string, string> form)
    {
        try
        {
            using var content = new FormUrlEncodedContent(form);
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = content };
            req.Headers.TryAddWithoutValidation("User-Agent", HubFingerprint.NativeOauthUserAgent);
            using var res = await Client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            return ParseResult((int)res.StatusCode, body);
        }
        catch (Exception ex)
        {
            var friendly = GoogleApiClientFactory.FormatNetworkError(ex, _proxyOptions);
            AppLog.Warn($"OAuth token 端点网络错误：{friendly}");
            return new TokenResult(false, null, null, friendly);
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
