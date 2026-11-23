using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;
using Core.Proxy.Controller;

namespace Core.Proxy.Relay;

/// <summary>
/// 内置本地 DNS 中转桥（UDP → 纯 TCP DNS / DoH）：
/// 监听 127.0.0.1 随机空闲 UDP 端口，接收 Redirector.bin (DnsProx=false) 重定向过来的 DNS 请求：
/// 1. 命中内存 TTL 缓存时毫秒级直返（自动改写 2 字节 Transaction ID）；
/// 2. 优先走上游代理【纯 TCP】连接 1.1.1.1:53（或用户自定义 DNS）与 8.8.8.8:53 执行标准 RFC 1035 DNS-over-TCP；
/// 3. 若上游禁用 53 端口，自动降级走上游代理的 DoH (TCP 443, RFC 8484)；
/// 全程零 UDP 依赖，彻底解决“上游无 UDP 转发导致 lookup daily-cloudcode-pa.googleapis.com: no such host”。
/// </summary>
public sealed class LocalDnsTcpBridge : IDisposable
{
    private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

    private sealed record CacheEntry(byte[] ResponsePayload, DateTimeOffset ExpiresAt);

    private static readonly string[] DefaultDohEndpoints =
    {
        "https://1.1.1.1/dns-query",
        "https://8.8.8.8/dns-query",
    };

    private readonly UpstreamSettings _upstream;
    private readonly IReadOnlyList<(string Host, int Port)> _dnsServers;
    private readonly IReadOnlyList<string> _dohEndpoints;
    private readonly bool _enableDohFallback;
    private readonly UdpClient _udp;
    private readonly HttpClient? _dohClient;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private long _preferDohUntilUtcTicks;
    private int _disposed;

    public int ListenPort { get; }

    public LocalDnsTcpBridge(
        UpstreamSettings upstream,
        string primaryDnsHost = "1.1.1.1",
        int primaryDnsPort = 53,
        bool enableDohFallback = true)
        : this(upstream, primaryDnsHost, primaryDnsPort, enableDohFallback, dohClientOverride: null, dohEndpointsOverride: null)
    {
    }

    internal LocalDnsTcpBridge(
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

        var servers = new List<(string Host, int Port)>();
        var primaryHost = string.IsNullOrWhiteSpace(primaryDnsHost) ? "1.1.1.1" : primaryDnsHost.Trim();
        var primaryPort = primaryDnsPort is > 0 and <= 65535 ? primaryDnsPort : 53;
        servers.Add((primaryHost, primaryPort));
        if (!string.Equals(primaryHost, "8.8.8.8", StringComparison.OrdinalIgnoreCase))
            servers.Add(("8.8.8.8", 53));
        if (!string.Equals(primaryHost, "1.1.1.1", StringComparison.OrdinalIgnoreCase))
            servers.Add(("1.1.1.1", 53));
        _dnsServers = servers;

        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        if (OperatingSystem.IsWindows())
        {
            try { _udp.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); }
            catch { /* ignore */ }
        }
        ListenPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

        if (_enableDohFallback)
            _dohClient = dohClientOverride ?? BuildDohHttpClient(upstream);

        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        AppLog.Info($"[DNS中转桥] 已启动 127.0.0.1:{ListenPort} → 经 {upstream.NormalizedScheme}://{upstream.Host}:{upstream.Port} 走纯 TCP DNS ({primaryHost}:{primaryPort}) / DoH 兜底");
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult packet;
            try
            {
                packet = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (ct.IsCancellationRequested) break; continue; }
            catch (Exception ex)
            {
                AppLog.Debug($"[DNS中转桥] Receive 异常：{ex.Message}");
                continue;
            }

            if (packet.Buffer.Length < 12) continue;
            _ = Task.Run(() => HandleQueryAsync(packet.Buffer, packet.RemoteEndPoint, ct), ct);
        }
    }

    private async Task HandleQueryAsync(byte[] query, IPEndPoint remoteEndPoint, CancellationToken ct)
    {
        try
        {
            var txId0 = query[0];
            var txId1 = query[1];
            var cacheKey = TryExtractQuestionKey(query);

            // 1. 优先命中内存缓存
            if (cacheKey is not null && TryGetCached(cacheKey, out var cachedPayload))
            {
                var reply = CloneWithTxId(cachedPayload, txId0, txId1);
                await _udp.SendAsync(reply, remoteEndPoint, ct).ConfigureAwait(false);
                return;
            }

            // 2. 同域名并发查询合并（防止短时间重复建连）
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
                resolved = await ResolveUpstreamAsync(query, ct).ConfigureAwait(false);
            }

            if (resolved is { Length: >= 12 })
            {
                var reply = CloneWithTxId(resolved, txId0, txId1);
                await _udp.SendAsync(reply, remoteEndPoint, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLog.Debug($"[DNS中转桥] 处理查询异常：{ex.Message}");
        }
    }

    private async Task<byte[]?> ResolveAndCacheAsync(byte[] query, string cacheKey, CancellationToken ct)
    {
        var resp = await ResolveUpstreamAsync(query, ct).ConfigureAwait(false);
        if (resp is { Length: >= 12 })
        {
            int rcode = resp[3] & 0x0F;
            // NOERROR(0) 缓存 60s，NXDOMAIN(3) 缓存 15s；SERVFAIL 等错误不缓存
            if (rcode is 0 or 3)
            {
                var ttl = rcode == 0 ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(15);
                if (_cache.Count > 2048)
                    PruneExpiredCache();
                _cache[cacheKey] = new CacheEntry(resp, DateTimeOffset.UtcNow.Add(ttl));
            }
        }
        return resp;
    }

    private async Task<byte[]?> ResolveUpstreamAsync(byte[] query, CancellationToken ct)
    {
        bool preferDoh = _enableDohFallback && _dohClient is not null
            && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _preferDohUntilUtcTicks);

        // 若近期已确认 53 端口受限并成功切到 DoH，则直接优先走 DoH 池化连接，避免每次重复等 53 超时
        if (preferDoh)
        {
            var dohFirst = await TryQueryAllDohAsync(query, ct).ConfigureAwait(false);
            if (dohFirst is { Length: >= 12 })
                return dohFirst;
            Interlocked.Exchange(ref _preferDohUntilUtcTicks, 0);
        }

        // 策略 1：优先走用户配置的主 TCP DNS 服务器
        if (_dnsServers.Count > 0 && !ct.IsCancellationRequested)
        {
            var (h0, p0) = _dnsServers[0];
            var primaryResp = await QueryDnsOverTcpViaProxyAsync(query, h0, p0, ct).ConfigureAwait(false);
            if (primaryResp is { Length: >= 12 })
                return primaryResp;
        }

        // 策略 2：主 TCP DNS 失败时立即尝试 DoH (TCP 443)，防止上游封禁 53 端口时连等多次超时
        if (_enableDohFallback && _dohClient is not null && !preferDoh && !ct.IsCancellationRequested)
        {
            var dohResp = await TryQueryAllDohAsync(query, ct).ConfigureAwait(false);
            if (dohResp is { Length: >= 12 })
            {
                Interlocked.Exchange(ref _preferDohUntilUtcTicks, DateTimeOffset.UtcNow.AddMinutes(5).UtcTicks);
                AppLog.Info("[DNS中转桥] 上游 TCP:53 不可用，已自动切换并优先使用 DoH (TCP 443) 解析");
                return dohResp;
            }
        }

        // 策略 3：回退备用 TCP DNS 服务器（如 8.8.8.8:53 / 1.1.1.1:53）
        for (int i = 1; i < _dnsServers.Count; i++)
        {
            if (ct.IsCancellationRequested) return null;
            var (dnsHost, dnsPort) = _dnsServers[i];
            var tcpResp = await QueryDnsOverTcpViaProxyAsync(query, dnsHost, dnsPort, ct).ConfigureAwait(false);
            if (tcpResp is { Length: >= 12 })
                return tcpResp;
        }

        return null;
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
            using var socket = await LocalHttpToSocks5Bridge.ConnectIpv4FirstAsync(
                _upstream.Host, _upstream.Port, timeoutCts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            bool tunnelOk;
            byte[] leftover = Array.Empty<byte>();
            if (_upstream.IsHttp)
            {
                (tunnelOk, leftover) = await LocalHttpToSocks5Bridge.EstablishHttpConnectAsync(
                    stream, dnsHost, dnsPort, _upstream.Username, _upstream.Password, timeoutCts.Token).ConfigureAwait(false);
            }
            else
            {
                tunnelOk = await EstablishSocks5TcpConnectAsync(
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

    internal static async Task<bool> EstablishSocks5TcpConnectAsync(
        Stream stream, string targetHost, int targetPort, string username, string password, CancellationToken ct)
    {
        bool hasAuth = !string.IsNullOrEmpty(username);
        byte[] hello = hasAuth
            ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
            : new byte[] { 0x05, 0x01, 0x00 };
        await stream.WriteAsync(hello, ct).ConfigureAwait(false);

        var helloResp = new byte[2];
        await stream.ReadExactlyAsync(helloResp, ct).ConfigureAwait(false);
        if (helloResp[0] != 0x05) return false;

        if (helloResp[1] == 0x02)
        {
            var uBytes = Encoding.UTF8.GetBytes(username ?? "");
            var pBytes = Encoding.UTF8.GetBytes(password ?? "");
            if (uBytes.Length > 255 || pBytes.Length > 255) return false;
            var auth = new byte[3 + uBytes.Length + pBytes.Length];
            auth[0] = 0x01;
            auth[1] = (byte)uBytes.Length;
            Buffer.BlockCopy(uBytes, 0, auth, 2, uBytes.Length);
            auth[2 + uBytes.Length] = (byte)pBytes.Length;
            Buffer.BlockCopy(pBytes, 0, auth, 3 + uBytes.Length, pBytes.Length);
            await stream.WriteAsync(auth, ct).ConfigureAwait(false);

            var authResp = new byte[2];
            await stream.ReadExactlyAsync(authResp, ct).ConfigureAwait(false);
            if (authResp[1] != 0x00) return false;
        }
        else if (helloResp[1] != 0x00)
        {
            return false;
        }

        // SOCKS5 TCP CONNECT (CMD = 0x01)
        byte[] req;
        if (IPAddress.TryParse(targetHost, out var ip))
        {
            var ipBytes = ip.GetAddressBytes();
            byte atyp = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)0x01 : (byte)0x04;
            req = new byte[4 + ipBytes.Length + 2];
            req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = atyp;
            Buffer.BlockCopy(ipBytes, 0, req, 4, ipBytes.Length);
            req[4 + ipBytes.Length] = (byte)(targetPort >> 8);
            req[5 + ipBytes.Length] = (byte)(targetPort & 0xFF);
        }
        else
        {
            var hostBytes = Encoding.ASCII.GetBytes(targetHost);
            if (hostBytes.Length > 255) return false;
            req = new byte[5 + hostBytes.Length + 2];
            req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03; req[4] = (byte)hostBytes.Length;
            Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
            req[5 + hostBytes.Length] = (byte)(targetPort >> 8);
            req[6 + hostBytes.Length] = (byte)(targetPort & 0xFF);
        }

        await stream.WriteAsync(req, ct).ConfigureAwait(false);

        var replyHead = new byte[4];
        await stream.ReadExactlyAsync(replyHead, ct).ConfigureAwait(false);
        if (replyHead[0] != 0x05 || replyHead[1] != 0x00) return false;

        int skip = replyHead[3] switch
        {
            0x01 => 4 + 2,
            0x04 => 16 + 2,
            0x03 => await ReadDomainLenPlus2Async(stream, ct).ConfigureAwait(false),
            _ => -1,
        };
        if (skip < 0) return false;
        if (skip > 0)
        {
            var discard = new byte[skip];
            await stream.ReadExactlyAsync(discard, ct).ConfigureAwait(false);
        }
        return true;
    }

    private static async Task<int> ReadDomainLenPlus2Async(Stream stream, CancellationToken ct)
    {
        var b = new byte[1];
        await stream.ReadExactlyAsync(b, ct).ConfigureAwait(false);
        return b[0] + 2;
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
                    var sock = await LocalHttpToSocks5Bridge.ConnectIpv4FirstAsync(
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
            if (entry.ExpiresAt > DateTimeOffset.UtcNow)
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
            if (kv.Value.ExpiresAt <= now)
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
        try { _cts.Cancel(); } catch { }
        try { _udp.Close(); } catch { }
        try { _udp.Dispose(); } catch { }
        try { _dohClient?.CancelPendingRequests(); _dohClient?.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
        AppLog.Info($"[DNS中转桥] 已停止 127.0.0.1:{ListenPort}");
    }
}
