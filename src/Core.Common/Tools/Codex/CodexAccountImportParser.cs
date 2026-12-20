using System.Text.Json;

namespace Core.Common.Tools.Codex;

/// <summary>待导入的标准化 Codex 官方 OAuth 账号条目。</summary>
public sealed record CodexImportEntry(
    string? IdToken,
    string? AccessToken,
    string? RefreshToken,
    string? Email,
    string? UserName,
    string? PlanType,
    string? AccountId,
    string? OrganizationName,
    string? SubscriptionActiveUntil,
    string? LastRefresh,
    DateTimeOffset? AccessTokenExpiresAt,
    string? Label = null,
    string? DeviceInstallationId = null,
    string? DedicatedProxyAddress = null);

/// <summary>
/// Codex 账号 JSON 导入解析器：
/// 1. 兼容 CLIProxyAPI (CPA) 导出的扁平 Codex JSON（单对象、JSON 数组、多段拼接 JSON 对象）；
/// 2. 兼容官方 ~/.codex/auth.json 格式（嵌套 tokens 对象）；
/// 3. 兼容本软件完整备份 JSON（{ accounts: [...] } 与 camelCase 字段）；
/// 4. 自动解码 id_token / access_token JWT 补全邮箱、套餐与 account_id，并按 refresh_token / email 去重。
/// </summary>
public static class CodexAccountImportParser
{
    public static List<CodexImportEntry> ParseEntries(string? rawText)
    {
        var results = new List<CodexImportEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawText)) return results;

        void Emit(CodexImportEntry entry)
        {
            bool hasAnyToken = !string.IsNullOrWhiteSpace(entry.RefreshToken)
                || !string.IsNullOrWhiteSpace(entry.AccessToken)
                || !string.IsNullOrWhiteSpace(entry.IdToken);
            if (!hasAnyToken) return;

            string dedupKey = !string.IsNullOrWhiteSpace(entry.RefreshToken)
                ? "rt:" + entry.RefreshToken.Trim()
                : !string.IsNullOrWhiteSpace(entry.AccountId) && !string.IsNullOrWhiteSpace(entry.Email)
                    ? $"ae:{entry.Email.Trim().ToLowerInvariant()}|{entry.AccountId.Trim()}"
                    : !string.IsNullOrWhiteSpace(entry.AccessToken)
                        ? "at:" + entry.AccessToken.Trim()
                        : "id:" + (entry.IdToken ?? "").Trim();

            if (seen.Add(dedupKey))
                results.Add(entry);
        }

        var trimmed = rawText.Trim().TrimStart('\uFEFF');

        // 1. 优先尝试整体合法 JSON 解析（支持单对象、数组与容器包装）
        if (TryParseSingleDocument(trimmed, Emit))
            return results;

        // 2. 兼容用户一次性粘贴多段独立 JSON 对象/数组（如连续粘贴多个 CPA JSON 文件内容）
        foreach (var fragment in ExtractTopLevelJsonFragments(trimmed))
        {
            TryParseSingleDocument(fragment, Emit);
        }

        return results;
    }

    private static bool TryParseSingleDocument(string jsonText, Action<CodexImportEntry> emit)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            WalkElement(doc.RootElement, emit);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WalkElement(JsonElement el, Action<CodexImportEntry> emit)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                WalkElement(item, emit);
            return;
        }

        if (el.ValueKind != JsonValueKind.Object) return;

        // 递归展开常见容器字段（例如本软件备份 { officialAccounts: [...] } 或 { accounts: [...] }）
        foreach (var containerKey in new[] { "officialAccounts", "accounts", "items", "data", "entries", "credentials" })
        {
            if (TryGetProp(el, containerKey, out var child) && child.ValueKind == JsonValueKind.Array)
            {
                WalkElement(child, emit);
                return;
            }
        }

        // 若声明了显式 type 且明显不属于 codex/openai/chatgpt（例如 claude / gemini CPA 凭据），则跳过避免误导入
        var explicitType = GetStr(el, "type", "provider", "kind");
        if (!string.IsNullOrWhiteSpace(explicitType))
        {
            var t = explicitType.Trim().ToLowerInvariant();
            if (t is "claude" or "anthropic" or "gemini" or "antigravity" or "vertex" or "aistudio" or "qwen")
                return;
        }

        // 同时支持根级扁平字段（CPA）与嵌套 tokens / token 对象（官方 auth.json）
        JsonElement? nestedTokens = null;
        if (TryGetProp(el, "tokens", out var tokensEl) && tokensEl.ValueKind == JsonValueKind.Object)
            nestedTokens = tokensEl;
        else if (TryGetProp(el, "token", out var tokenEl) && tokenEl.ValueKind == JsonValueKind.Object)
            nestedTokens = tokenEl;

        string? idToken = GetStr(el, "id_token", "idToken")
            ?? (nestedTokens.HasValue ? GetStr(nestedTokens.Value, "id_token", "idToken") : null);
        string? accessToken = GetStr(el, "access_token", "accessToken")
            ?? (nestedTokens.HasValue ? GetStr(nestedTokens.Value, "access_token", "accessToken") : null);
        string? refreshToken = GetStr(el, "refresh_token", "refreshToken")
            ?? (nestedTokens.HasValue ? GetStr(nestedTokens.Value, "refresh_token", "refreshToken") : null);

        if (string.IsNullOrWhiteSpace(idToken) && string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
            return;

        var claims = CodexJwtClaimsParser.Parse(idToken, accessToken);

        string? email = GetStr(el, "email", "mail", "email_address")
            ?? (nestedTokens.HasValue ? GetStr(nestedTokens.Value, "email") : null)
            ?? claims.Email;
        string? userName = GetStr(el, "userName", "user_name", "name") ?? claims.Name;
        string? accountId = GetStr(el, "account_id", "accountId", "chatgpt_account_id")
            ?? (nestedTokens.HasValue ? GetStr(nestedTokens.Value, "account_id", "accountId") : null)
            ?? claims.AccountId;
        string? rawPlan = GetStr(el, "plan_type", "planType", "plan", "tier") ?? claims.PlanType;
        string? planType = string.IsNullOrWhiteSpace(rawPlan) ? null : rawPlan.Trim().ToUpperInvariant();
        string? orgName = GetStr(el, "organizationName", "organization_name", "org") ?? claims.OrganizationName;
        string? subUntil = GetStr(el, "subscriptionActiveUntil", "subscription_active_until") ?? claims.SubscriptionActiveUntil;
        string? lastRefresh = GetStr(el, "last_refresh", "lastRefresh");
        string? label = GetStr(el, "label", "remark", "note", "customLabel", "custom_label");
        string? installationId = GetStr(el, "deviceInstallationId", "device_installation_id", "installation_id");
        string? dedicatedProxy = GetStr(el, "dedicatedProxyAddress", "dedicated_proxy_address", "proxy", "proxy_url");

        DateTimeOffset? expiresAt = ParseDateTimeOffset(GetStr(el, "expired", "expires_at", "expiresAt", "accessTokenExpiresAt"))
            ?? claims.ExpiresAt;

        emit(new CodexImportEntry(
            IdToken: idToken,
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            Email: email,
            UserName: userName,
            PlanType: planType,
            AccountId: accountId,
            OrganizationName: orgName,
            SubscriptionActiveUntil: subUntil,
            LastRefresh: lastRefresh,
            AccessTokenExpiresAt: expiresAt,
            Label: label,
            DeviceInstallationId: installationId,
            DedicatedProxyAddress: dedicatedProxy));
    }

    /// <summary>将连续粘贴的多个独立 JSON 对象/数组片段拆分开来逐一解析。</summary>
    private static List<string> ExtractTopLevelJsonFragments(string text)
    {
        var list = new List<string>();
        int depth = 0;
        int start = -1;
        bool inString = false;
        bool escaped = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == '"') inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c is '{' or '[')
            {
                if (depth == 0) start = i;
                depth++;
            }
            else if (c is '}' or ']')
            {
                if (depth > 0)
                {
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        list.Add(text[start..(i + 1)]);
                        start = -1;
                    }
                }
            }
        }

        return list;
    }

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetStr(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetProp(obj, n, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }

    private static DateTimeOffset? ParseDateTimeOffset(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), out var dto) ? dto : null;
    }
}
