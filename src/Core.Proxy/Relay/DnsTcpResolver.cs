using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace Core.Proxy.Relay;

/// <summary>
/// 纯 TCP / DoH 上游 DNS 解析器（零上游 UDP 依赖）：
/// 1. 命中内存 TTL 缓存时毫秒级直返（自动改写 2 字节 Transaction ID）；
/// 2. 并发同域名查询自动去重，避免重复向上游建连；
/// 3. 优先经上游代理【纯 TCP】连接主 DNS（默认 1.1.1.1:53，RFC 1035 2字节长度前缀）；
/// 4. 若上游禁用 53 端口，立即自动切换纯 IP DoH（https://1.1.1.1/dns-query / https://8.8.8.8/dns-query，TCP 443）并记忆 5 分钟，避免每次重复等待 53 超时。
/// </summary>
public sealed class DnsTcpResolver : IDisposable
{
    private static readonly string[] DefaultDohEndpoints =
    {
        "https://1.1.1.1/dns-query",
        "https://8.8.8.8/dns-query",
    };

    private sealed record CacheEntry(byte[] ResponsePayload, DateTimeOffset FreshUntil, DateTimeOffset StaleUntil);

    private readonly UpstreamSettings _upstream;
    private readonly IReadOnlyList<(string Host, int Port)> _dnsServers;
    private readonly IReadOnlyList<string> _dohEndpoints;
    private readonly bool _enableDohFallback;
    private readonly HttpClient? _dohClient;
    private readonly bool _ownsDohClient;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _upstreamConcurrencyGate = new(12, 12);
    private long _preferDohUntilUtcTicks;
    private int _tcp53Probing;
    private int _loggedFirstSuccess;
    private int _disposed;

    public int PrimaryDnsPort { get; }

    public DnsTcpResolver(
        UpstreamSettings upstream,
        string primaryDnsHost = "1.1.1.1",
        int primaryDnsPort = 53,
        bool enableDohFallback = true)
        : this(upstream, primaryDnsHost, primaryDnsPort, enableDohFallback, dohClientOverride: null, dohEndpointsOverride: null)
    {
    }

    internal DnsTcpResolver(
        UpstreamSettings upstream,
        string primaryDnsHost,
        int primaryDnsPort,
        bool enableDohFallback,
        HttpClient? dohClientOverride,
        IReadOnlyList<string>? dohEndpointsOverride)
    {
        _upstream = upstream;
        _enableDohFallback = enableDohFallback;
        _dohEndpoints = dohEndpointsOverride is { Count: > 0 } ? dohEndpointsOverride : DefaultDohEndpoints;

        var primaryHost = string.IsNullOrWhiteSpace(primaryDnsHost) ? "1.1.1.1" : primaryDnsHost.Trim();
        PrimaryDnsPort = primaryDnsPort is > 0 and <= 65535 ? primaryDnsPort : 53;

        var servers = new List<(string Host, int Port)> { (primaryHost, PrimaryDnsPort) };
        if (!string.Equals(primaryHost, "8.8.8.8", StringComparison.OrdinalIgnoreCase))
            servers.Add(("8.8.8.8", 53));
        if (!string.Equals(primaryHost, "1.1.1.1", StringComparison.OrdinalIgnoreCase))
            servers.Add(("1.1.1.1", 53));
        _dnsServers = servers;

        if (_enableDohFallback)
        {
            if (dohClientOverride is not null)
            {
                _dohClient = dohClientOverride;
                _ownsDohClient = false;
            }
            else
            {
                _dohClient = BuildDohHttpClient(upstream);
                _ownsDohClient = true;
            }
        }
    }

    /// <summary>解析原始 RFC 1035 DNS 查询报文，返回已匹配 Transaction ID 的应答报文。</summary>
    public async Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || query.Length < 12) return null;

        byte txId0 = query[0];
        byte txId1 = query[1];
        var cacheKey = TryExtractQuestionKey(query);

        // 1. 优先命中内存 TTL 缓存
        if (cacheKey is not null && TryGetCached(cacheKey, out var cachedPayload))
            return CloneWithTxId(cachedPayload, txId0, txId1);

        // 2. 同域名并发查询合并
        byte[]? resolved;
        if (cacheKey is not null)
        {
            var task = _inFlight.GetOrAdd(cacheKey, _ => ResolveAndCacheAsync(query, cacheKey, ct));
            try
            {
                resolved = await task.ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(new KeyValuePair<string, Task<byte[]?>>(cacheKey, task));
            }
        }
        else
        {
            resolved = await ResolveUpstreamAsync(query, "unknown", ct).ConfigureAwait(false);
        }

        return resolved is { Length: >= 12 } ? CloneWithTxId(resolved, txId0, txId1) : null;
    }

    private async Task<byte[]?> ResolveAndCacheAsync(byte[] query, string cacheKey, CancellationToken ct)
    {
        var resp = await ResolveUpstreamAsync(query, cacheKey, ct).ConfigureAwait(false);
        if (resp is { Length: >= 12 })
        {
            int rcode = resp[3] & 0x0F;
            // NOERROR(0) 正常缓存 300s（5 分钟）+ 故障兜底保留 60 分钟；NXDOMAIN(3) 缓存 20s；SERVFAIL 等不缓存
            if (rcode is 0 or 3)
            {
                var now = DateTimeOffset.UtcNow;
                var freshTtl = rcode == 0 ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(20);
                var staleTtl = rcode == 0 ? TimeSpan.FromMinutes(60) : TimeSpan.FromSeconds(20);
                if (_cache.Count > 2048)
                    PruneExpiredCache();
                _cache[cacheKey] = new CacheEntry(resp, now.Add(freshTtl), now.Add(staleTtl));
            }
            return resp;
        }

        // Stale-If-Error：上游短暂闪断或超时期间，若本地仍有历史有效解析记录，优先返回过期缓存防止客户端报 no such host
        if (TryGetStaleCached(cacheKey, out var stalePayload))
        {
            AppLog.Debug($"[DNS中转] 上游解析超时，已启用 Stale-If-Error 历史缓存兜底：{cacheKey}");
            return stalePayload;
        }

        return null;
    }

    private async Task<byte[]?> ResolveUpstreamAsync(byte[] query, string label, CancellationToken ct)
    {
        await _upstreamConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ResolveUpstreamCoreAsync(query, label, ct).ConfigureAwait(false);
        }
        finally
        {
            _upstreamConcurrencyGate.Release();
        }
    }

    private async Task<byte[]?> ResolveUpstreamCoreAsync(byte[] query, string label, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        bool preferDoh = _enableDohFallback && _dohClient is not null
            && nowTicks < Interlocked.Read(ref _preferDohUntilUtcTicks);

        // 近期已确认 53 端口受限并成功切到 DoH：直接走 DoH 池化连接
        if (preferDoh)
        {
            var dohFirst = await TryQueryAllDohAsync(query, ct).ConfigureAwait(false);
            if (dohFirst is { Length: >= 12 })
            {
                LogFirstSuccess(label, "DoH", sw.ElapsedMilliseconds);
                return dohFirst;
            }
            Interlocked.Exchange(ref _preferDohUntilUtcTicks, 0);
        }

        // 策略 1：优先走用户配置的主 TCP DNS 服务器。
        // 单飞探测保护：当开启 DoH 回退时，同一时刻最多只允许 1 条请求去探测 TCP:53，
        // 其余并发查询直接走 DoH (TCP 443)，彻底杜绝 50 路并发连接同时卡在不可用的 TCP:53 上打死上游代理。
        bool canProbeTcp53 = _dnsServers.Count > 0 && !ct.IsCancellationRequested;
        bool acquiredSingleProbe = false;
        if (canProbeTcp53 && _enableDohFallback && _dohClient is not null)
        {
            acquiredSingleProbe = Interlocked.CompareExchange(ref _tcp53Probing, 1, 0) == 0;
            canProbeTcp53 = acquiredSingleProbe;
        }

        if (canProbeTcp53)
        {
            try
            {
                var (h0, p0) = _dnsServers[0];
                var primaryResp = await QueryDnsOverTcpViaProxyAsync(query, h0, p0, ct).ConfigureAwait(false);
                if (primaryResp is { Length: >= 12 })
                {
                    LogFirstSuccess(label, $"TCP {h0}:{p0}", sw.ElapsedMilliseconds);
                    return primaryResp;
                }
            }
            finally
            {
                if (acquiredSingleProbe)
                    Interlocked.Exchange(ref _tcp53Probing, 0);
            }
        }

        // 策略 2：主 TCP DNS 失败（或已有其他线程正在探测 TCP:53）时立即使用 DoH (TCP 443)
        if (_enableDohFallback && _dohClient is not null && !preferDoh && !ct.IsCancellationRequested)
        {
            var dohResp = await TryQueryAllDohAsync(query, ct).ConfigureAwait(false);
            if (dohResp is { Length: >= 12 })
            {
                if (acquiredSingleProbe)
                {
                    long prevTicks = Interlocked.Exchange(
                        ref _preferDohUntilUtcTicks,
                        DateTimeOffset.UtcNow.AddMinutes(30).UtcTicks);
                    if (prevTicks <= nowTicks)
                    {
                        AppLog.Info($"[DNS中转] 上游 TCP:53 不可用，已自动切换并优先使用 DoH (TCP 443) 解析（记忆 30 分钟，耗时 {sw.ElapsedMilliseconds}ms）");
                    }
                }
                Interlocked.Exchange(ref _loggedFirstSuccess, 1);
                return dohResp;
            }
        }

        // 策略 3：回退备用 TCP DNS 服务器（仅在未开启 DoH 或 DoH 也失败时尝试）
        for (int i = 1; i < _dnsServers.Count; i++)
        {
            if (ct.IsCancellationRequested) return null;
            var (dnsHost, dnsPort) = _dnsServers[i];
            var tcpResp = await QueryDnsOverTcpViaProxyAsync(query, dnsHost, dnsPort, ct).ConfigureAwait(false);
            if (tcpResp is { Length: >= 12 })
            {
                LogFirstSuccess(label, $"TCP {dnsHost}:{dnsPort}", sw.ElapsedMilliseconds);
                return tcpResp;
            }
        }

        AppLog.Warn($"[DNS中转] 解析失败（{label}，耗时 {sw.ElapsedMilliseconds}ms，上游 {_upstream.NormalizedScheme}://{_upstream.Host}:{_upstream.Port}）");
        return null;
    }

    private void LogFirstSuccess(string label, string via, long elapsedMs)
    {
        if (Interlocked.CompareExchange(ref _loggedFirstSuccess, 1, 0) == 0)
            AppLog.Info($"[DNS中转] 首次解析成功：{label} → 经 {via}（{elapsedMs}ms）");
    }

    private async Task<byte[]?> TryQueryAllDohAsync(byte[] query, CancellationToken ct)
    {
        if (_dohClient is null) return null;
        foreach (var dohUrl in _dohEndpoints)
        {
            if (ct.IsCancellationRequested) return null;
            var dohResp = await QueryDohViaProxyAsync(query, dohUrl, ct).ConfigureAwait(false);
            if (dohResp is { Length: >= 12 })
                return dohResp;
        }
        return null;
    }

    private async Task<byte[]?> QueryDnsOverTcpViaProxyAsync(byte[] query, string dnsHost, int dnsPort, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2200));

        try
        {
            using var socket = await LocalSocks5RelayBridge.ConnectIpv4FirstAsync(
                _upstream.Host, _upstream.Port, timeoutCts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            bool tunnelOk;
            byte[] leftover = Array.Empty<byte>();
            if (_upstream.IsHttp)
            {
                (tunnelOk, leftover) = await LocalSocks5RelayBridge.EstablishHttpConnectAsync(
                    stream, dnsHost, dnsPort, _upstream.Username, _upstream.Password, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                tunnelOk = await LocalSocks5RelayBridge.EstablishSocks5TcpConnectAsync(
                    stream, dnsHost, dnsPort, _upstream.Username, _upstream.Password, timeoutCts.Token).ConfigureAwait(false);
            }

            if (!tunnelOk) return null;

            // RFC 1035 TCP DNS framing: 2-byte big-endian length prefix
            var framed = new byte[2 + query.Length];
            framed[0] = (byte)(query.Length >> 8);
            framed[1] = (byte)(query.Length & 0xFF);
            Buffer.BlockCopy(query, 0, framed, 2, query.Length);
            await stream.WriteAsync(framed, timeoutCts.Token).ConfigureAwait(false);

            // 读取 2 字节响应长度 + 完整 DNS 响应体（兼容 HTTP CONNECT 捎带首包字节）
            var lenBuf = new byte[2];
            int copied = Math.Min(leftover.Length, 2);
            if (copied > 0) Buffer.BlockCopy(leftover, 0, lenBuf, 0, copied);
            if (copied < 2)
                await stream.ReadExactlyAsync(lenBuf.AsMemory(copied, 2 - copied), timeoutCts.Token).ConfigureAwait(false);

            int respLen = (lenBuf[0] << 8) | lenBuf[1];
            if (respLen < 12 || respLen > 4096) return null;

            var resp = new byte[respLen];
            int leftoverBody = Math.Max(0, leftover.Length - 2);
            int bodyCopied = Math.Min(leftoverBody, respLen);
            if (bodyCopied > 0) Buffer.BlockCopy(leftover, 2, resp, 0, bodyCopied);
            if (bodyCopied < respLen)
                await stream.ReadExactlyAsync(resp.AsMemory(bodyCopied, respLen - bodyCopied), timeoutCts.Token).ConfigureAwait(false);

            return resp;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> QueryDohViaProxyAsync(byte[] query, string dohUrl, CancellationToken ct)
    {
        if (_dohClient is null) return null;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, dohUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
            req.Content = new ByteArrayContent(query);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");

            using var res = await _dohClient.SendAsync(req, timeoutCts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            var body = await res.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            return body.Length >= 12 ? body : null;
        }
        catch
        {
            return null;
        }
    }

    private static HttpClient? BuildDohHttpClient(UpstreamSettings upstream)
    {
        try
        {
            var uri = new UriBuilder(upstream.NormalizedScheme, upstream.Host.Trim(), upstream.Port).Uri;
            var proxy = new WebProxy(uri);
            if (!string.IsNullOrEmpty(upstream.Username))
                proxy.Credentials = new NetworkCredential(upstream.Username, upstream.Password ?? "");

            var handler = new SocketsHttpHandler
            {
                Proxy = proxy,
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                ConnectCallback = async (ctx, ct) =>
                {
                    var sock = await LocalSocks5RelayBridge.ConnectIpv4FirstAsync(
                        ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(sock, ownsSocket: true);
                },
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        }
        catch
        {
            return null;
        }
    }

    private bool TryGetCached(string key, out byte[] payload)
    {
        if (_cache.TryGetValue(key, out var entry))
        {
            var now = DateTimeOffset.UtcNow;
            if (entry.FreshUntil > now)
            {
                payload = entry.ResponsePayload;
                return true;
            }
            if (entry.StaleUntil <= now)
                _cache.TryRemove(key, out _);
        }
        payload = Array.Empty<byte>();
        return false;
    }

    private bool TryGetStaleCached(string key, out byte[] payload)
    {
        if (_cache.TryGetValue(key, out var entry))
        {
            if (entry.StaleUntil > DateTimeOffset.UtcNow)
            {
                payload = entry.ResponsePayload;
                return true;
            }
            _cache.TryRemove(key, out _);
        }
        payload = Array.Empty<byte>();
        return false;
    }

    private void PruneExpiredCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _cache)
        {
            if (kv.Value.StaleUntil <= now)
                _cache.TryRemove(kv.Key, out _);
        }
        if (_cache.Count > 2048)
            _cache.Clear();
    }

    private static byte[] CloneWithTxId(byte[] response, byte id0, byte id1)
    {
        var copy = new byte[response.Length];
        Buffer.BlockCopy(response, 0, copy, 0, response.Length);
        copy[0] = id0;
        copy[1] = id1;
        return copy;
    }

    /// <summary>解析 RFC 1035 DNS 请求的问题段，返回规范化缓存键（qname|qtype|qclass）。</summary>
    internal static string? TryExtractQuestionKey(byte[] packet)
    {
        if (packet.Length < 17) return null;
        int qdCount = (packet[4] << 8) | packet[5];
        if (qdCount != 1) return null;

        int pos = 12;
        var sb = new StringBuilder(64);
        while (pos < packet.Length)
        {
            int len = packet[pos++];
            if (len == 0) break;
            if ((len & 0xC0) != 0 || pos + len > packet.Length) return null;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(packet, pos, len));
            pos += len;
        }

        if (pos + 4 > packet.Length || sb.Length == 0) return null;
        int qtype = (packet[pos] << 8) | packet[pos + 1];
        int qclass = (packet[pos + 2] << 8) | packet[pos + 3];
        return $"{sb.ToString().ToLowerInvariant()}|{qtype}|{qclass}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_ownsDohClient)
        {
            try { _dohClient?.CancelPendingRequests(); _dohClient?.Dispose(); } catch { }
        }
    }
}
