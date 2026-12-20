using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Core.Common.Tools.Codex;

/// <summary>保存在 data/tools/codex/codex-accounts.json 中的 Codex 官方账号隔离配置。</summary>
public sealed class CodexAccountSettings
{
    /// <summary>已保存的 Codex 官方 ChatGPT / OpenAI OAuth 账号列表。</summary>
    public List<CodexOfficialAccountSnapshot> OfficialAccounts { get; set; } = new();

    /// <summary>当前激活的官方账号 ID。</summary>
    public string? ActiveAccountId { get; set; }

    /// <summary>是否在 ~/.codex/.env 中锁定托管代理环境变量（防 CLI/桌面端直连裸奔；绝不改动其他业务密钥）。</summary>
    public bool LockOfficialProxyEnv { get; set; } = true;

    public void EnsureDefaults()
    {
        OfficialAccounts ??= new List<CodexOfficialAccountSnapshot>();

        // 确保每个官方账号都拥有合法且互不重复的 36 位小写 UUID 设备指纹（对应 ~/.codex/installation_id）
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var acc in OfficialAccounts)
        {
            if (string.IsNullOrWhiteSpace(acc.Id))
                acc.Id = "cdx-" + Guid.NewGuid().ToString("N")[..8];

            if (!CodexPluginService.IsValidInstallationId(acc.DeviceInstallationId)
                || !usedIds.Add(acc.DeviceInstallationId!))
            {
                string fresh;
                do
                {
                    fresh = CodexPluginService.GenerateInstallationId();
                } while (!usedIds.Add(fresh));
                acc.DeviceInstallationId = fresh;
            }
            else
            {
                acc.DeviceInstallationId = acc.DeviceInstallationId!.Trim().ToLowerInvariant();
            }

            if (string.IsNullOrWhiteSpace(acc.PlanType))
                acc.PlanType = "OFFICIAL";
        }
    }
}

/// <summary>保存的单个 Codex 官方 OAuth 账号凭据快照（支持多官方账号与 CPA 导入一键切换）。</summary>
public sealed class CodexOfficialAccountSnapshot
{
    public string Id { get; set; } = "cdx-" + Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = "Codex 官方账号";
    public string Email { get; set; } = "";
    public string UserName { get; set; } = "";
    public string PlanType { get; set; } = "OFFICIAL";
    public string AccountId { get; set; } = "";
    public string OrganizationName { get; set; } = "";
    public string? SubscriptionActiveUntil { get; set; }
    public string? LastRefresh { get; set; }
    public DateTimeOffset? AccessTokenExpiresAt { get; set; }
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>OpenAI OAuth ID Token（JWT，包含邮箱、套餐、account_id 等身份声明）。</summary>
    public string? IdToken { get; set; }

    /// <summary>OpenAI OAuth Access Token。</summary>
    public string? AccessToken { get; set; }

    /// <summary>OpenAI OAuth Refresh Token（用于令牌续期）。</summary>
    public string? RefreshToken { get; set; }

    /// <summary>该官方账号专属的 36 位小写 UUID 设备指纹（对应 ~/.codex/installation_id，防同机多号关联）。</summary>
    public string? DeviceInstallationId { get; set; }

    /// <summary>该官方账号绑定的专属静态出口代理地址（可选，支持 socks5:// 或 http:// 含可选账密）。</summary>
    public string? DedicatedProxyAddress { get; set; }
}

/// <summary>当前本机 ~/.codex 实际登录态与只读路由探测结果。</summary>
public sealed record CodexCurrentAccountInfo(
    string ModeDisplay,
    string PrimaryIdentity,
    string DetailSummary,
    string StatusKind,
    bool HasOfficialCredentials,
    bool IsApiKeyMode,
    string? Email,
    string? PlanType,
    string? AccountId,
    string? ActiveInstallationId,
    string? ReadOnlyConfigRouteSummary);

/// <summary>Codex OAuth 令牌在线刷新结果。</summary>
public sealed record CodexTokenRefreshResult(
    bool Success,
    string Message,
    CodexOfficialAccountSnapshot? UpdatedSnapshot = null);

/// <summary>从 OpenAI id_token / access_token JWT 解析出的只读身份与订阅声明。</summary>
public sealed record CodexJwtClaims(
    string? Email,
    string? Name,
    string? PlanType,
    string? AccountId,
    string? OrganizationName,
    string? SubscriptionActiveUntil,
    DateTimeOffset? ExpiresAt);

/// <summary>JWT Payload 安全解码器（仅解析第二段 Base64Url JSON，容错不抛异常）。</summary>
public static class CodexJwtClaimsParser
{
    public static CodexJwtClaims Parse(string? idToken, string? accessToken = null)
    {
        var primary = ParseSingleJwt(idToken);
        if (primary is not null)
        {
            if (string.IsNullOrWhiteSpace(primary.Email) || string.IsNullOrWhiteSpace(primary.PlanType) || primary.ExpiresAt is null)
            {
                var fallback = ParseSingleJwt(accessToken);
                if (fallback is not null)
                {
                    return new CodexJwtClaims(
                        Email: primary.Email ?? fallback.Email,
                        Name: primary.Name ?? fallback.Name,
                        PlanType: primary.PlanType ?? fallback.PlanType,
                        AccountId: primary.AccountId ?? fallback.AccountId,
                        OrganizationName: primary.OrganizationName ?? fallback.OrganizationName,
                        SubscriptionActiveUntil: primary.SubscriptionActiveUntil ?? fallback.SubscriptionActiveUntil,
                        ExpiresAt: fallback.ExpiresAt ?? primary.ExpiresAt);
                }
            }
            return primary;
        }

        return ParseSingleJwt(accessToken)
            ?? new CodexJwtClaims(null, null, null, null, null, null, null);
    }

    private static CodexJwtClaims? ParseSingleJwt(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var parts = jwt.Trim().Split('.');
        if (parts.Length < 2) return null;

        try
        {
            var payload = Base64UrlDecodeToString(parts[1]);
            if (string.IsNullOrWhiteSpace(payload)) return null;

            var root = JsonNode.Parse(payload) as JsonObject;
            if (root is null) return null;

            string? email = ReadStr(root, "email");
            string? name = ReadStr(root, "name");
            DateTimeOffset? exp = ReadUnixTime(root, "exp");

            string? planType = null;
            string? accountId = null;
            string? orgName = null;
            string? subUntil = null;

            if (root["https://api.openai.com/auth"] is JsonObject authClaim)
            {
                planType = ReadStr(authClaim, "chatgpt_plan_type");
                accountId = ReadStr(authClaim, "chatgpt_account_id");
                subUntil = ReadStr(authClaim, "chatgpt_subscription_active_until");

                if (authClaim["organizations"] is JsonArray orgs && orgs.Count > 0)
                {
                    foreach (var orgNode in orgs)
                    {
                        if (orgNode is not JsonObject orgObj) continue;
                        var title = ReadStr(orgObj, "title") ?? ReadStr(orgObj, "name");
                        bool isDefault = orgObj["is_default"] is JsonValue dv && dv.TryGetValue(out bool b) && b;
                        if (isDefault && !string.IsNullOrWhiteSpace(title))
                        {
                            orgName = title;
                            break;
                        }
                        orgName ??= title;
                    }
                }
            }

            if (root["https://api.openai.com/profile"] is JsonObject profileClaim)
            {
                email ??= ReadStr(profileClaim, "email");
                name ??= ReadStr(profileClaim, "name");
            }

            return new CodexJwtClaims(
                Email: email,
                Name: name,
                PlanType: string.IsNullOrWhiteSpace(planType) ? null : planType.Trim().ToUpperInvariant(),
                AccountId: accountId,
                OrganizationName: orgName,
                SubscriptionActiveUntil: subUntil,
                ExpiresAt: exp);
        }
        catch
        {
            return null;
        }
    }

    private static string? Base64UrlDecodeToString(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return null;
        string s = segment.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        var bytes = Convert.FromBase64String(s);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string? ReadStr(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return null;
    }

    private static DateTimeOffset? ReadUnixTime(JsonObject obj, string key)
    {
        if (obj[key] is not JsonValue v) return null;
        if (v.TryGetValue(out long sec) && sec > 0)
            return sec > 10_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(sec) : DateTimeOffset.FromUnixTimeSeconds(sec);
        if (v.TryGetValue(out double d) && d > 0)
            return DateTimeOffset.FromUnixTimeSeconds((long)d);
        return null;
    }
}
