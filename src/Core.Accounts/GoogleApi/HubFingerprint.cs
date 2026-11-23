using System.Net;
using System.Text.Json;

namespace Core.Accounts.GoogleApi;

/// <summary>
/// 出站 UA 指纹（照搬 AM constants.rs / hub_version.rs）。
/// 红线：版本与 Piper CL 必须成对同源，错配会被上游 WAF 判为非正版。
/// </summary>
public static class HubFingerprint
{
    public const string OfficialHubVersion = "2.33.0";
    public const string OfficialHubCl = "1023160026";

    public const string NativeOauthUserAgent = "vscode/1.96.2 (Antigravity/1.0.0)";

    private static string? _override;

    public static void SetOverride(string? ua)
    {
        _override = IsValidPair(ua) ? ua : null;
    }

    /// <summary>当前出站 UA（管理面/配额请求统一入口）。</summary>
    public static string Current()
    {
        if (!string.IsNullOrWhiteSpace(_override)) return _override!;
        return Baseline();
    }

    public static string Baseline() =>
        $"antigravity/hub/{OfficialHubVersion} (aidev_client; os_type=windows; arch=amd64; cl={OfficialHubCl})";

    /// <summary>校验 UA 形态：必须含 antigravity/hub 签名与 cl= 数字（同源纪律）。</summary>
    public static bool IsValidPair(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return false;
        if (!ua.Contains("antigravity/hub/")) return false;
        int clIdx = ua.IndexOf("cl=", StringComparison.Ordinal);
        if (clIdx < 0) return false;
        var tail = ua[(clIdx + 3)..].TrimEnd(')', ' ');
        var cl = tail.Split(' ', ';').FirstOrDefault();
        return !string.IsNullOrEmpty(cl) && cl.All(char.IsDigit);
    }
}

/// <summary>统一出站 HttpClient 工厂（可选 SOCKS5 代理供管理面流量走代理）。</summary>
public static class GoogleApiClientFactory
{
    private static readonly object Gate = new();
    private static HttpClient? _direct;
    private static HttpClient? _proxied;
    private static string? _proxiedKey;

    /// <summary>直连客户端（15s 超时）。</summary>
    public static HttpClient GetDirect()
    {
        lock (Gate)
        {
            _direct ??= Build(proxy: null, timeoutSeconds: 15);
            return _direct;
        }
    }

    /// <summary>可走 SOCKS5 的客户端（15s 超时）。proxyHost 为空时返回直连。</summary>
    public static HttpClient GetProxied(string? proxyHost, int proxyPort, string? username, string? password)
    {
        lock (Gate)
        {
            if (string.IsNullOrWhiteSpace(proxyHost) || proxyPort <= 0) return GetDirect();
            var key = $"{proxyHost}:{proxyPort}:{username}:{password}";
            if (_proxied is null || _proxiedKey != key)
            {
                var proxy = new WebProxy($"socks5://{proxyHost}:{proxyPort}");
                if (!string.IsNullOrEmpty(username))
                    proxy.Credentials = new NetworkCredential(username, password ?? "");
                // 不主动 Dispose 旧实例，避免并发中的在途请求触发 ObjectDisposedException
                _proxied = Build(proxy, timeoutSeconds: 15);
                _proxiedKey = key;
            }
            return _proxied;
        }
    }

    public static HttpClient GetClient(string? proxyHost, int proxyPort, string? username, string? password) =>
        string.IsNullOrWhiteSpace(proxyHost) || proxyPort <= 0
            ? GetDirect()
            : GetProxied(proxyHost, proxyPort, username, password);

    /// <summary>应用退出时取消在途 HTTP 请求并释放连接池资源。</summary>
    public static void Shutdown()
    {
        HttpClient? d, p;
        lock (Gate)
        {
            d = _direct; _direct = null;
            p = _proxied; _proxied = null;
            _proxiedKey = null;
        }
        try { d?.CancelPendingRequests(); d?.Dispose(); } catch { }
        try { p?.CancelPendingRequests(); p?.Dispose(); } catch { }
    }

    private static HttpClient Build(IWebProxy? proxy, int timeoutSeconds)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = proxy is not null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
        };
        // 不设置 DefaultRequestHeaders.UserAgent，由每次请求按需写入，避免多值叠加与 UA 热更新失效
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
    }
}

/// <summary>OAuth/配额通用 JSON 反序列化辅助。</summary>
public static class JsonUtil
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static T? TryDeserialize<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Options); }
        catch { return null; }
    }
}
