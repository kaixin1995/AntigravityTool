using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Core.Common.Config;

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

/// <summary>本程序自身出站网络模式（全部可选，绝不强制代理）。</summary>
public enum OutboundProxyMode
{
    /// <summary>自动跟随系统代理（Windows 系统代理 / HTTP(S)_PROXY 环境变量）；未配置系统代理时自动直连。</summary>
    System,
    /// <summary>经由配置的上游代理（SOCKS5/HTTP），无需开启内核进程代理即可独立生效。</summary>
    Upstream,
    /// <summary>强制直连（忽略系统代理与上游代理）。</summary>
    Direct,
}

public sealed record OutboundRouteDescription(
    string BadgeText,
    string BadgeKind,
    string SummaryText,
    string ShortLabel,
    bool UsesProxy);

public sealed record ConnectivityTestResult(
    bool Reachable,
    long LatencyMs,
    string RouteLabel,
    string Message);

public sealed record OutboundProxyOptions(
    OutboundProxyMode Mode,
    string? Host = null,
    int Port = 0,
    string? Username = null,
    string? Password = null,
    string Scheme = "socks5")
{
    public static OutboundProxyOptions SystemDefault { get; } = new(OutboundProxyMode.System);
    public static OutboundProxyOptions DirectOnly { get; } = new(OutboundProxyMode.Direct);

    public static OutboundProxyOptions FromConfig(ProxySectionConfig? proxy)
    {
        if (proxy is null) return SystemDefault;
        var mode = proxy.EffectiveSelfProxyMode switch
        {
            SelfProxyModes.Upstream => OutboundProxyMode.Upstream,
            SelfProxyModes.Direct => OutboundProxyMode.Direct,
            _ => OutboundProxyMode.System,
        };
        var up = proxy.Upstream ?? new UpstreamProxyConfig();
        return new OutboundProxyOptions(
            mode,
            up.Host?.Trim(),
            up.Port,
            up.Username,
            up.Password,
            string.IsNullOrWhiteSpace(up.Type) ? "socks5" : up.Type.Trim().ToLowerInvariant());
    }

    public bool TryBuildProxyUri(out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(Host) || Port is <= 0 or > 65535)
            return false;
        var scheme = NormalizeScheme(Scheme);
        try
        {
            uri = new UriBuilder(scheme, Host.Trim(), Port).Uri;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public OutboundRouteDescription DescribeEffectiveRoute()
    {
        switch (Mode)
        {
            case OutboundProxyMode.Direct:
                return new OutboundRouteDescription(
                    "强制直连", "muted",
                    "已禁用所有代理，直接访问 Google OAuth 与配额接口",
                    "强制直连",
                    UsesProxy: false);

            case OutboundProxyMode.Upstream:
                if (TryBuildProxyUri(out var upUri) && upUri is not null)
                {
                    var schemeLabel = upUri.Scheme.ToUpperInvariant();
                    return new OutboundRouteDescription(
                        $"上游 {schemeLabel}", "info",
                        $"经上游代理 {upUri.Scheme}://{Host!.Trim()}:{Port}（独立于进程代理开关，随时可用）",
                        $"上游 {Host!.Trim()}:{Port}",
                        UsesProxy: true);
                }
                return new OutboundRouteDescription(
                    "上游未配置", "warning",
                    "上游代理地址或端口无效，当前自动回退直连",
                    "上游无效→直连",
                    UsesProxy: false);

            default:
                var sysUri = SystemProxyResolver.ResolveForTarget(GoogleApiClientFactory.GoogleOAuthProbeUri);
                if (sysUri is not null)
                {
                    var display = $"{sysUri.Scheme}://{sysUri.Host}:{sysUri.Port}";
                    return new OutboundRouteDescription(
                        "系统代理", "success",
                        $"自动跟随系统代理 {display}（系统代理关闭后自动切回直连）",
                        $"系统代理 {sysUri.Host}:{sysUri.Port}",
                        UsesProxy: true);
                }
                return new OutboundRouteDescription(
                    "自动直连", "muted",
                    "未检测到系统代理，当前直连；如网络直连不了 Google，可切为「上游 SOCKS5」或开启系统代理",
                    "自动直连",
                    UsesProxy: false);
        }
    }

    internal static string NormalizeScheme(string? scheme)
    {
        var s = (scheme ?? "socks5").Trim().ToLowerInvariant();
        return s switch
        {
            "socks5" or "socks5h" or "socks" => "socks5",
            "socks4" or "socks4a" => s,
            "http" or "https" => s,
            _ => "socks5",
        };
    }
}

/// <summary>
/// 动态解析本机系统代理（环境变量优先 + Windows WinHTTP 实时注册表读取 + PAC 回退）。
/// 与 .NET 内置静态快照不同，用户运行期开关 Clash/v2rayN 系统代理后可即时生效，无需重启软件。
/// </summary>
public static class SystemProxyResolver
{
    public static Uri? ResolveForTarget(Uri target)
    {
        // 1. 环境变量优先（遵循业界通用惯例：HTTPS_PROXY / ALL_PROXY / HTTP_PROXY）
        var noProxy = GetEnv("NO_PROXY", "no_proxy");
        if (!IsHostBypassed(target.Host, noProxy))
        {
            var envRaw = target.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
                ? GetEnv("HTTPS_PROXY", "https_proxy", "ALL_PROXY", "all_proxy", "HTTP_PROXY", "http_proxy")
                : GetEnv("HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy");
            var envUri = ParseSingleProxyUri(envRaw);
            if (envUri is not null) return envUri;
        }

        // 2. Windows 实时读取当前用户 IE/WinINET 系统代理设置
        if (OperatingSystem.IsWindows())
        {
            if (TryReadWindowsLiveProxy(target, out var winUri, out var hasPacOrAutoDetect))
            {
                if (winUri is not null) return winUri;
                if (!hasPacOrAutoDetect) return null; // 系统代理已明确关闭，避免命中旧快照
            }
        }

        // 3. 回退 .NET DefaultProxy（覆盖 PAC / WPAD 或非 Windows 平台）
        try
        {
            var def = HttpClient.DefaultProxy;
            if (def is not null && !def.IsBypassed(target))
            {
                var resolved = def.GetProxy(target);
                if (resolved is not null && !Uri.Equals(resolved, target))
                    return resolved;
            }
        }
        catch { /* ignore */ }

        return null;
    }

    internal static Uri? ParseWindowsProxyServer(string? proxyServer, string targetScheme)
    {
        if (string.IsNullOrWhiteSpace(proxyServer)) return null;
        var raw = proxyServer.Trim();

        // 若包含协议键值映射（如 "http=127.0.0.1:7890;https=127.0.0.1:7890;socks=127.0.0.1:1080"）
        if (raw.Contains('='))
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in raw.Split(new[] { ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || eq >= part.Length - 1) continue;
                var key = part[..eq].Trim().ToLowerInvariant();
                var val = part[(eq + 1)..].Trim();
                if (!string.IsNullOrEmpty(val)) map[key] = val;
            }

            if (targetScheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                if (map.TryGetValue("https", out var httpsVal)) return ParseSingleProxyUri(httpsVal, "http");
                if (map.TryGetValue("http", out var httpVal)) return ParseSingleProxyUri(httpVal, "http");
                if (map.TryGetValue("socks", out var socksVal)) return ParseSingleProxyUri(socksVal, "socks5");
            }
            else
            {
                if (map.TryGetValue("http", out var httpVal)) return ParseSingleProxyUri(httpVal, "http");
                if (map.TryGetValue("https", out var httpsVal)) return ParseSingleProxyUri(httpsVal, "http");
                if (map.TryGetValue("socks", out var socksVal)) return ParseSingleProxyUri(socksVal, "socks5");
            }
            return null;
        }

        return ParseSingleProxyUri(raw, "http");
    }

    internal static Uri? ParseSingleProxyUri(string? raw, string defaultScheme = "http")
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
            trimmed = "socks5://" + trimmed["socks5h://".Length..];
        else if (trimmed.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
            trimmed = "socks5://" + trimmed["socks://".Length..];
        else if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = $"{defaultScheme}://{trimmed}";

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Port > 0 ? uri : null;
    }

    internal static bool IsHostBypassed(string host, string? bypassList)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(bypassList))
            return false;

        bool isLocal = !host.Contains('.')
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals("127.0.0.1", StringComparison.Ordinal)
            || host.Equals("::1", StringComparison.Ordinal);

        foreach (var rawEntry in bypassList.Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = rawEntry.Trim();
            if (entry.Length == 0) continue;
            if (entry == "*") return true;
            if (entry.Equals("<local>", StringComparison.OrdinalIgnoreCase) && isLocal) return true;
            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = entry[1..]; // ".example.com"
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    || host.Equals(entry[2..], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (entry.StartsWith(".", StringComparison.Ordinal))
            {
                if (host.EndsWith(entry, StringComparison.OrdinalIgnoreCase)
                    || host.Equals(entry[1..], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (host.Equals(entry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? GetEnv(params string[] names)
    {
        foreach (var n in names)
        {
            var v = Environment.GetEnvironmentVariable(n);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinHttpCurrentUserIeProxyConfig
    {
        [MarshalAs(UnmanagedType.Bool)] public bool AutoDetect;
        public IntPtr AutoConfigUrl;
        public IntPtr Proxy;
        public IntPtr ProxyBypass;
    }

    [DllImport("winhttp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinHttpGetIEProxyConfigForCurrentUser(ref WinHttpCurrentUserIeProxyConfig config);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private static bool TryReadWindowsLiveProxy(Uri target, out Uri? proxyUri, out bool hasPacOrAutoDetect)
    {
        proxyUri = null;
        hasPacOrAutoDetect = false;
        var cfg = new WinHttpCurrentUserIeProxyConfig();
        try
        {
            if (!WinHttpGetIEProxyConfigForCurrentUser(ref cfg))
                return false;

            hasPacOrAutoDetect = cfg.AutoDetect || cfg.AutoConfigUrl != IntPtr.Zero;
            var proxyStr = cfg.Proxy != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.Proxy) : null;
            var bypassStr = cfg.ProxyBypass != IntPtr.Zero ? Marshal.PtrToStringUni(cfg.ProxyBypass) : null;

            if (!string.IsNullOrWhiteSpace(proxyStr) && !IsHostBypassed(target.Host, bypassStr))
                proxyUri = ParseWindowsProxyServer(proxyStr, target.Scheme);

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (cfg.AutoConfigUrl != IntPtr.Zero) GlobalFree(cfg.AutoConfigUrl);
            if (cfg.Proxy != IntPtr.Zero) GlobalFree(cfg.Proxy);
            if (cfg.ProxyBypass != IntPtr.Zero) GlobalFree(cfg.ProxyBypass);
        }
    }
}

/// <summary>统一出站 HttpClient 工厂（支持 跟随系统代理 / 上游 SOCKS5 / 强制直连 三模式）。</summary>
public static class GoogleApiClientFactory
{
    public static readonly Uri GoogleOAuthProbeUri = new("https://oauth2.googleapis.com");

    private static readonly object Gate = new();
    private static HttpClient? _direct;
    private static HttpClient? _system;
    private static string? _systemKey;
    private static HttpClient? _proxied;
    private static string? _proxiedKey;

    /// <summary>强制直连客户端（25s 超时，显式禁用代理）。</summary>
    public static HttpClient GetDirect()
    {
        lock (Gate)
        {
            _direct ??= Build(proxy: null, useProxy: false, timeoutSeconds: 25);
            return _direct;
        }
    }

    /// <summary>跟随系统代理客户端（动态探测 Windows 系统代理与环境变量；无系统代理时自动直连）。</summary>
    public static HttpClient GetSystem()
    {
        var sysUri = SystemProxyResolver.ResolveForTarget(GoogleOAuthProbeUri);
        var key = sysUri?.AbsoluteUri ?? "";
        lock (Gate)
        {
            if (_system is null || _systemKey != key)
            {
                if (sysUri is not null)
                {
                    var webProxy = BuildWebProxy(sysUri, username: null, password: null);
                    _system = Build(webProxy, useProxy: true, timeoutSeconds: 25);
                }
                else
                {
                    _system = Build(proxy: null, useProxy: false, timeoutSeconds: 25);
                }
                _systemKey = key;
            }
            return _system;
        }
    }

    /// <summary>走指定上游代理的客户端（默认 SOCKS5，25s 超时）。host/port 无效时自动回退直连。</summary>
    public static HttpClient GetProxied(
        string? proxyHost, int proxyPort, string? username, string? password, string scheme = "socks5")
    {
        if (string.IsNullOrWhiteSpace(proxyHost) || proxyPort is <= 0 or > 65535)
            return GetDirect();

        var normScheme = OutboundProxyOptions.NormalizeScheme(scheme);
        var cleanHost = proxyHost.Trim();
        var key = $"{normScheme}://{cleanHost}:{proxyPort}|{username}|{password}";
        lock (Gate)
        {
            if (_proxied is null || _proxiedKey != key)
            {
                var uri = new UriBuilder(normScheme, cleanHost, proxyPort).Uri;
                var proxy = BuildWebProxy(uri, username, password);
                // 不主动 Dispose 旧实例，避免并发中的在途请求触发 ObjectDisposedException
                _proxied = Build(proxy, useProxy: true, timeoutSeconds: 25);
                _proxiedKey = key;
            }
            return _proxied;
        }
    }

    public static HttpClient GetClient(OutboundProxyOptions? options)
    {
        if (options is null) return GetSystem();
        return options.Mode switch
        {
            OutboundProxyMode.Direct => GetDirect(),
            OutboundProxyMode.Upstream => GetProxied(options.Host, options.Port, options.Username, options.Password, options.Scheme),
            _ => GetSystem(),
        };
    }

    public static HttpClient GetClient(string? proxyHost, int proxyPort, string? username, string? password) =>
        string.IsNullOrWhiteSpace(proxyHost) || proxyPort <= 0
            ? GetDirect()
            : GetProxied(proxyHost, proxyPort, username, password);

    /// <summary>实测本程序当前出站网络能否连通 Google OAuth 服务（用于诊断登录与配额刷新）。</summary>
    public static async Task<ConnectivityTestResult> TestGoogleConnectivityAsync(
        OutboundProxyOptions options, CancellationToken ct = default)
    {
        var route = options.DescribeEffectiveRoute();
        var sw = Stopwatch.StartNew();
        try
        {
            var client = GetClient(options);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var req = new HttpRequestMessage(HttpMethod.Head, GoogleOAuthProbeUri);
            req.Headers.TryAddWithoutValidation("User-Agent", HubFingerprint.NativeOauthUserAgent);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            sw.Stop();

            // 收到 Google 服务端任意 HTTP 应答（包括 404/405）均代表 TCP+代理+TLS+Google 链路畅通
            return new ConnectivityTestResult(
                Reachable: true,
                LatencyMs: sw.ElapsedMilliseconds,
                RouteLabel: route.ShortLabel,
                Message: $"Google OAuth 连通正常（{sw.ElapsedMilliseconds} ms，出口：{route.ShortLabel}）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            var hint = options.Mode == OutboundProxyMode.Upstream
                ? "请检查上游 SOCKS5 节点是否可用"
                : "当前网络可能无法直连 Google，可切换为「上游 SOCKS5」或开启系统代理";
            return new ConnectivityTestResult(
                Reachable: false,
                LatencyMs: sw.ElapsedMilliseconds,
                RouteLabel: route.ShortLabel,
                Message: $"连接 Google 超时（出口：{route.ShortLabel}）：{hint}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            var root = ex.InnerException?.Message ?? ex.Message;
            return new ConnectivityTestResult(
                Reachable: false,
                LatencyMs: sw.ElapsedMilliseconds,
                RouteLabel: route.ShortLabel,
                Message: $"连接 Google 失败（出口：{route.ShortLabel}）：{root}");
        }
    }

    /// <summary>将晦涩的底层网络/超时异常（如 The operation was canceled.）转译为含当前出站出口的清晰中文诊断。</summary>
    public static string FormatNetworkError(Exception ex, OutboundProxyOptions? options)
    {
        var route = (options ?? OutboundProxyOptions.SystemDefault).DescribeEffectiveRoute();
        if (ex is TaskCanceledException or OperationCanceledException or TimeoutException
            || ex.InnerException is TimeoutException)
        {
            var hint = route.UsesProxy
                ? "请检查该代理节点是否畅通、协议（HTTP/SOCKS5）是否匹配，或切换「本程序出站」模式"
                : "当前网络可能无法直连 Google，请切换为「上游 SOCKS5」或开启系统代理";
            return $"连接 Google 超时（当前出口：{route.ShortLabel}），{hint}";
        }

        if (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.ConnectionRefused)
            return $"无法连接到代理端口（当前出口：{route.ShortLabel}，连接被拒绝），请确认代理软件已启动";

        var root = ex.InnerException?.Message ?? ex.Message;
        return $"{root}（当前出口：{route.ShortLabel}）";
    }

    /// <summary>应用退出时取消在途 HTTP 请求并释放连接池资源。</summary>
    public static void Shutdown()
    {
        HttpClient? d, s, p;
        lock (Gate)
        {
            d = _direct; _direct = null;
            s = _system; _system = null; _systemKey = null;
            p = _proxied; _proxied = null; _proxiedKey = null;
        }
        try { d?.CancelPendingRequests(); d?.Dispose(); } catch { }
        try { s?.CancelPendingRequests(); s?.Dispose(); } catch { }
        try { p?.CancelPendingRequests(); p?.Dispose(); } catch { }
    }

    private static WebProxy BuildWebProxy(Uri uri, string? username, string? password)
    {
        var proxy = new WebProxy(uri);
        if (!string.IsNullOrEmpty(username))
        {
            proxy.Credentials = new NetworkCredential(username, password ?? "");
        }
        else if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var sep = uri.UserInfo.IndexOf(':');
            if (sep >= 0)
            {
                var u = Uri.UnescapeDataString(uri.UserInfo[..sep]);
                var p = Uri.UnescapeDataString(uri.UserInfo[(sep + 1)..]);
                proxy.Credentials = new NetworkCredential(u, p);
            }
            else
            {
                proxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(uri.UserInfo), "");
            }
        }
        return proxy;
    }

    private static HttpClient Build(IWebProxy? proxy, bool useProxy, int timeoutSeconds)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = proxy,
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            AutomaticDecompression = DecompressionMethods.All,
            // 统一使用显式 AddressFamily + IPv4 优先建连：
            // 1) 直连模式避免 DNS 优先返回不可达 Google IPv6 导致 10s 连接超时；
            // 2) 代理模式连接本地 127.0.0.1 时使用纯 IPv4 套接字（而非双栈 ::ffff:127.0.0.1），避免 xray/v2rayN 混合端口偶发无应答。
            ConnectCallback = ConnectPreferIpv4Async,
        };

        // 不设置 DefaultRequestHeaders.UserAgent，由每次请求按需写入，避免多值叠加与 UA 热更新失效
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
    }

    /// <summary>直连建连回调：优先尝试 IPv4，单地址限时 3.5s，失败后平滑回退后续 IPv4 / IPv6。</summary>
    internal static async ValueTask<Stream> ConnectPreferIpv4Async(
        SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            var resolved = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (resolved.Length == 0)
                throw new SocketException((int)SocketError.HostNotFound);

            // IPv4 排前、IPv6 兜底；限制最多探测 6 个地址防止长时间空转
            var v4 = resolved.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Take(4);
            var v6 = resolved.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).Take(2);
            addresses = v4.Concat(v6).ToArray();
        }

        Exception? lastEx = null;
        foreach (var addr in addresses)
        {
            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (addresses.Length > 1)
                    attemptCts.CancelAfter(TimeSpan.FromSeconds(3.5));

                await socket.ConnectAsync(addr, port, attemptCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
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
