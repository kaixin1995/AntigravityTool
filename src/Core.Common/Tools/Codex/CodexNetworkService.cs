using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Common.Logging;

namespace Core.Common.Tools.Codex;

/// <summary>
/// OpenAI Codex 官方 OAuth 令牌刷新网络服务：
/// 使用官方公开 client_id (app_EMoamEEZ73f0CkXaXp7hrann) 向 auth.openai.com/oauth/token 刷新访问令牌，
/// 并自动解析最新 id_token JWT 更新邮箱、订阅套餐（PLUS/PRO/TEAM）与有效期。
/// </summary>
public static class CodexNetworkService
{
    public const string OfficialTokenEndpoint = "https://auth.openai.com/oauth/token";
    public const string OfficialCliUserAgent = "codex-cli/0.1.0";

    public static async Task<CodexTokenRefreshResult> RefreshOfficialTokenAsync(
        CodexOfficialAccountSnapshot snapshot,
        HttpClient httpClient,
        CancellationToken ct = default)
    {
        if (snapshot is null)
            return new CodexTokenRefreshResult(false, "账号快照无效");

        if (string.IsNullOrWhiteSpace(snapshot.RefreshToken))
            return new CodexTokenRefreshResult(false, "该账号缺少 refresh_token，无法在线刷新令牌");

        try
        {
            var body = new JsonObject
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = CodexPluginService.OfficialOAuthClientId,
                ["refresh_token"] = snapshot.RefreshToken.Trim(),
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, OfficialTokenEndpoint)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("User-Agent", OfficialCliUserAgent);

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                var err = ExtractError(respText);
                return new CodexTokenRefreshResult(false, $"刷新令牌失败（HTTP {(int)resp.StatusCode}）：{err}");
            }

            var root = JsonNode.Parse(respText) as JsonObject;
            var newAccessToken = SafeString(root?["access_token"]);
            var newIdToken = SafeString(root?["id_token"]);
            var newRefreshToken = SafeString(root?["refresh_token"]);
            long? expiresIn = root?["expires_in"] is JsonValue ev && ev.TryGetValue(out long sec) && sec > 0 ? sec : null;

            if (string.IsNullOrWhiteSpace(newAccessToken))
                return new CodexTokenRefreshResult(false, "刷新响应缺少 access_token");

            var effectiveIdToken = !string.IsNullOrWhiteSpace(newIdToken) ? newIdToken : snapshot.IdToken;
            var effectiveRefreshToken = !string.IsNullOrWhiteSpace(newRefreshToken) ? newRefreshToken : snapshot.RefreshToken;
            var claims = CodexJwtClaimsParser.Parse(effectiveIdToken, newAccessToken);

            var updated = new CodexOfficialAccountSnapshot
            {
                Id = snapshot.Id,
                Label = snapshot.Label,
                Email = !string.IsNullOrWhiteSpace(claims.Email) ? claims.Email! : snapshot.Email,
                UserName = !string.IsNullOrWhiteSpace(claims.Name) ? claims.Name! : snapshot.UserName,
                PlanType = !string.IsNullOrWhiteSpace(claims.PlanType) ? claims.PlanType! : snapshot.PlanType,
                AccountId = !string.IsNullOrWhiteSpace(claims.AccountId) ? claims.AccountId! : snapshot.AccountId,
                OrganizationName = !string.IsNullOrWhiteSpace(claims.OrganizationName) ? claims.OrganizationName! : snapshot.OrganizationName,
                SubscriptionActiveUntil = !string.IsNullOrWhiteSpace(claims.SubscriptionActiveUntil)
                    ? claims.SubscriptionActiveUntil
                    : snapshot.SubscriptionActiveUntil,
                LastRefresh = DateTimeOffset.UtcNow.ToString("O"),
                AccessTokenExpiresAt = expiresIn.HasValue
                    ? DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value)
                    : (claims.ExpiresAt ?? snapshot.AccessTokenExpiresAt),
                SavedAt = DateTimeOffset.UtcNow,
                IdToken = effectiveIdToken,
                AccessToken = newAccessToken,
                RefreshToken = effectiveRefreshToken,
                DeviceInstallationId = snapshot.DeviceInstallationId,
                DedicatedProxyAddress = snapshot.DedicatedProxyAddress,
            };

            return new CodexTokenRefreshResult(
                true,
                $"令牌刷新成功：{updated.Label}（套餐 {updated.PlanType}）",
                updated);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex] 刷新 OAuth 令牌异常：{ex.Message}");
            return new CodexTokenRefreshResult(false, $"刷新令牌请求失败（请检查出站代理网络）：{ex.Message}");
        }
    }

    private static string? SafeString(JsonNode? node)
        => node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static string ExtractError(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "无响应正文";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("error_description", out var ed) && ed.ValueKind == JsonValueKind.String)
                return Trim(ed.GetString());
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return Trim(err.GetString());
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    return Trim(m.GetString());
            }
            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                return Trim(msg.GetString());
        }
        catch { /* ignore */ }
        return Trim(raw);
    }

    private static string Trim(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "未知错误";
        var clean = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > 140 ? clean[..140] + "…" : clean;
    }
}
