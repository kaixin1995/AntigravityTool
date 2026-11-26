using System.Text.RegularExpressions;

namespace Core.Enhancement.Settings;

/// <summary>
/// 代理地址校验与归一化（移植上游 proxy.mjs 的 normalizeProxyUrl / normalizeProxyBypass）。
/// 增强设置里的 proxyUrl / proxyBypass 必须按同样的规则校验，否则页面"恢复默认设置"会被判为无效。
/// </summary>
public static class ProxyUrls
{
    public const string DefaultBypass = "localhost,127.0.0.1,::1";

    private static readonly string[] AllowedSchemes = { "http", "https", "socks5", "socks5h" };
    private static readonly string[] RequiredLoopback = { "localhost", "127.0.0.1", "::1" };
    private static readonly Regex UnsafeChars = new(@"[\x00-\x1f\x7f\s'""`\\;$|&<>]", RegexOptions.Compiled);
    private static readonly Regex UnsafeBypassChars = new(@"[\x00-\x1f\x7f'""`\\$|&<>]", RegexOptions.Compiled);
    private static readonly Regex BypassSeparators = new(@"[,;\s]+", RegexOptions.Compiled);

    /// <summary>合法时返回归一化地址（空串表示"未配置"），非法返回 null。</summary>
    public static string? NormalizeProxyUrl(string? raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.Length > 256 || UnsafeChars.IsMatch(trimmed)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return null;
        if (!AllowedSchemes.Contains(parsed.Scheme, StringComparer.Ordinal) || parsed.Host.Length == 0) return null;
        if (parsed.AbsolutePath is not ("/" or "")) return null;
        if (parsed.Query.Length > 0 || parsed.Fragment.Length > 0) return null;

        int port = parsed.Port;
        if (port != -1 && (port < 1 || port > 65535)) return null;

        string userInfo = parsed.UserInfo;
        string auth = userInfo.Length == 0 ? "" : userInfo.TrimEnd(':') + "@";
        string portPart = port == -1 || IsDefaultPort(parsed.Scheme, port) ? "" : ":" + port;
        return parsed.Scheme + "://" + auth + parsed.Host + portPart;
    }

    /// <summary>掩码代理地址里的账号密码，用于展示。</summary>
    public static string MaskProxyUrl(string? raw)
    {
        string? normalized = NormalizeProxyUrl(raw);
        if (normalized is null) return (raw ?? "").Trim();
        if (normalized.Length == 0 || !Uri.TryCreate(normalized, UriKind.Absolute, out var parsed) || parsed.UserInfo.Length == 0)
            return normalized;
        int schemeEnd = normalized.IndexOf("://", StringComparison.Ordinal) + 3;
        return normalized[..schemeEnd] + "***@" + parsed.Host + (parsed.Port == -1 || IsDefaultPort(parsed.Scheme, parsed.Port) ? "" : ":" + parsed.Port);
    }

    public static bool IsValidProxyUrl(string? raw) => NormalizeProxyUrl(raw) is not null;

    /// <summary>把绕过列表去重排序（回环地址始终在前）；含非法字符或超长时返回 null。</summary>
    public static string? NormalizeProxyBypass(string? raw)
    {
        if (raw is null) return null;
        if (raw.Length > 512 || UnsafeBypassChars.IsMatch(raw)) return null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();
        void Push(string item)
        {
            string clean = item == "[::1]" ? "::1" : item;
            if (clean.Length == 0 || !seen.Add(clean)) return;
            ordered.Add(clean);
        }

        foreach (var required in RequiredLoopback) Push(required);
        foreach (var part in BypassSeparators.Split(raw))
        {
            string item = part.Trim();
            if (item.Length > 0) Push(item);
        }
        return string.Join(',', ordered);
    }

    public static bool IsValidProxyBypass(string? raw) => NormalizeProxyBypass(raw) is not null;

    public static int DefaultPortForScheme(string scheme) => scheme switch
    {
        "https" => 443,
        "socks5" or "socks5h" => 1080,
        _ => 80,
    };

    private static bool IsDefaultPort(string scheme, int port) =>
        (scheme == "http" && port == 80) || (scheme == "https" && port == 443);
}
