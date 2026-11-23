using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Accounts.OAuth;

/// <summary>待导入账号条目（支持从 JSON 保留邮箱、备注、优先级与 OAuth 客户端类型，或纯文本仅提取 refresh_token）。</summary>
public sealed record ImportAccountEntry(
    string RefreshToken,
    string? Email = null,
    string? Name = null,
    string? CustomLabel = null,
    int? Priority = null,
    string? OauthClientKey = null);

/// <summary>
/// 账号导入文本解析器：
/// 优先结构化解析 JSON（兼容对象数组 `[{email, refresh_token}]`、本软件备份 `{accounts:[...]}`、AM 导出格式与单对象），
/// 同时兜底正则提取任意纯文本/CSV 中遗漏的 `1//...` 凭据并按 refresh_token 去重。
/// </summary>
public static class AccountImportParser
{
    private static readonly Regex RtPattern = new(@"1//[A-Za-z0-9_\-\.]+", RegexOptions.Compiled);

    public static List<string> ExtractRefreshTokens(string? text)
        => ExtractEntries(text).Select(e => e.RefreshToken).ToList();

    public static List<ImportAccountEntry> ExtractEntries(string? text)
    {
        var result = new List<ImportAccountEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(text)) return result;

        void AddEntry(ImportAccountEntry entry)
        {
            var rt = entry.RefreshToken?.Trim();
            if (string.IsNullOrWhiteSpace(rt) || !rt.StartsWith("1//", StringComparison.Ordinal))
                return;
            if (seen.Add(rt))
                result.Add(entry with { RefreshToken = rt });
        }

        // 1. 优先尝试 JSON 结构化解析（保留 email / name / customLabel / priority / oauthClientKey）
        try
        {
            var trimmed = text.Trim().TrimStart('\uFEFF');
            if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
                WalkJson(doc.RootElement, AddEntry);
            }
        }
        catch
        {
            // 非合法整段 JSON（例如拼接了多段 JSON 或纯文本），直接交给下方正则兜底
        }

        // 2. 正则兜底提取未覆盖的 1// 凭据（保证零漏提）
        foreach (Match m in RtPattern.Matches(text))
        {
            var token = m.Value.TrimEnd('.');
            if (token.Length > 3)
                AddEntry(new ImportAccountEntry(token));
        }

        return result;
    }

    private static void WalkJson(JsonElement el, Action<ImportAccountEntry> emit)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                WalkJson(item, emit);
            return;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString();
            if (!string.IsNullOrWhiteSpace(s) && s.Trim().StartsWith("1//", StringComparison.Ordinal))
                emit(new ImportAccountEntry(s.Trim()));
            return;
        }

        if (el.ValueKind != JsonValueKind.Object) return;

        // 嵌套数组容器（如 { "accounts": [...] } 或 { "items": [...] }）
        foreach (var containerKey in new[] { "accounts", "items", "data", "tokens" })
        {
            if (TryGetProp(el, containerKey, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                WalkJson(arr, emit);
                return;
            }
        }

        // 尝试从当前对象提取单账号条目（同时兼容根级 refresh_token/refreshToken 与嵌套 token.refresh_token）
        string? rt = GetString(el, "refresh_token", "refreshToken");
        JsonElement? tokenObj = null;
        if (TryGetProp(el, "token", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
        {
            tokenObj = tEl;
            rt ??= GetString(tEl, "refresh_token", "refreshToken");
        }

        if (!string.IsNullOrWhiteSpace(rt))
        {
            var email = GetString(el, "email", "mail")
                ?? (tokenObj.HasValue ? GetString(tokenObj.Value, "email") : null);
            var name = GetString(el, "name", "displayName", "display_name");
            var label = GetString(el, "customLabel", "custom_label", "label", "remark", "note");
            var clientKey = GetString(el, "oauthClientKey", "oauth_client_key", "clientKey", "client_key")
                ?? (tokenObj.HasValue ? GetString(tokenObj.Value, "oauthClientKey", "oauth_client_key") : null);
            int? priority = GetInt(el, "priority");

            emit(new ImportAccountEntry(rt, email, name, label, priority, clientKey));
        }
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

    private static string? GetString(JsonElement obj, params string[] names)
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

    private static int? GetInt(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetProp(obj, n, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var num))
                return num;
        }
        return null;
    }
}
