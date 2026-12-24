using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;
using Core.Proxy.Controller;
using Core.Proxy.Monitor;

namespace Core.Proxy.Relay;

/// <summary>
/// 统一内置本地 SOCKS5 / HTTP 混合中转桥（支持固定端口复用与原地热更新上游）：
/// 作为 Redirector.bin 的直接上游 SOCKS5 服务端运行（配合 DnsProx=true，完全契合 Redirector.bin 原生 H TCP / H DNS 通道），
/// 同时以同一 127.0.0.1 端口承接被强接管 AI 客户端的 HTTP CONNECT / HTTP Proxy / SOCKS5 流量：
/// 1. TCP CONNECT (CMD=0x01) 与 HTTP CONNECT：透明中继至上游 SOCKS5（纯 TCP）或上游 HTTP CONNECT（含 Basic 认证），正确处理 TCP 半关闭；
/// 2. UDP ASSOCIATE (CMD=0x03)：在本地 127.0.0.1 终结 Redirector.bin 发来的 SOCKS5 UDP DNS 数据报，
///    经共享 DnsTcpResolver 走上游【纯 TCP DNS / DoH 443】完成解析后，按 RFC 1928 原样封包回传给 Redirector.bin，
///    由内核 nf_udpPostReceive 完美回填原 DNS 源 IP——100% 摆脱上游 UDP 依赖，且同时兼容无 UDP 的 SOCKS5 与 HTTP 代理；
/// 3. 支持按期望端口稳定绑定与原地热更新上游（不断开本地监听端口），避免重连或热重载时已启动的客户端因端口变更断网。
/// </summary>
public sealed class LocalSocks5RelayBridge : IDisposable
{
    private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12

    private sealed record RelayRouteConfig(
        UpstreamSettings Upstream,
        string ViaEndpointLabel,
        bool EnableDnsOverTcp,
        DnsTcpResolver? DnsResolver);

    private readonly ProxyConnectionTracker? _tracker;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<IDisposable, byte> _activeHandles = new();
    private RelayRouteConfig _route;
    private int _acceptLoopAlive = 1;
    private int _disposed;

    public int ListenPort { get; }
    public bool IsHttpRelay => Volatile.Read(ref _route).Upstream.IsHttp;
    public bool IsDnsTcpRelay => Volatile.Read(ref _route).EnableDnsOverTcp;
    public bool IsAcceptLoopAlive => Volatile.Read(ref _acceptLoopAlive) == 1 && Volatile.Read(ref _disposed) == 0;

    public LocalSocks5RelayBridge(
        UpstreamSettings upstream,
        bool enableDnsOverTcp,
        string primaryDnsHost = "1.1.1.1",
        int primaryDnsPort = 53,
        bool enableDohFallback = true,
        ProxyConnectionTracker? tracker = null,
        string? displayUpstreamHost = null,
        int preferredPort = 0)
        : this(upstream, enableDnsOverTcp,
            enableDnsOverTcp ? new DnsTcpResolver(upstream, primaryDnsHost, primaryDnsPort, enableDohFallback) : null,
            tracker,
            displayUpstreamHost,
            preferredPort)
    {
    }

    internal LocalSocks5RelayBridge(
        UpstreamSettings upstream,
        bool enableDnsOverTcp,
        DnsTcpResolver? dnsResolver,
        ProxyConnectionTracker? tracker = null,
        string? displayUpstreamHost = null,
        int preferredPort = 0)
    {
        ValidateUpstream(upstream);

        _tracker = tracker;
        _route = BuildRouteConfig(upstream, enableDnsOverTcp, dnsResolver, displayUpstreamHost);

        _listener = StartListener(preferredPort);
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

        var route = Volatile.Read(ref _route);
        AppLog.Info($"[本地中转桥] 已启动 127.0.0.1:{ListenPort} → {route.Upstream.NormalizedScheme}://{route.Upstream.Host}:{route.Upstream.Port}（{FormatCapabilities(route)}）");
    }

    /// <summary>
    /// 仅强制中断当前所有活跃的客户端/上游 TCP 与 UDP 句柄（发送 RST 加速 Redirector.bin 释放），
    /// 同时保持本地 127.0.0.1:{ListenPort} 监听端口持续存活，避免已强接管客户端连接被拒。
    /// </summary>
    public void DisconnectAllActiveConnections()
    {
        foreach (var handle in _activeHandles.Keys.ToArray())
        {
            if (_activeHandles.TryRemove(handle, out _))
                ForceCloseHandle(handle);
        }
    }

    /// <summary>
    /// 在不中断本地监听端口的前提下，原子热更新上游代理与本地 TCP/DoH DNS 解析器配置。
    /// 用于看门狗重连、休眠恢复或上游域名 IP 变更后原地复活中转桥。
    /// </summary>
    public void UpdateTarget(
        UpstreamSettings upstream,
        bool enableDnsOverTcp,
        string primaryDnsHost = "1.1.1.1",
        int primaryDnsPort = 53,
        bool enableDohFallback = true,
        string? displayUpstreamHost = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ValidateUpstream(upstream);

        var nextResolver = enableDnsOverTcp
            ? new DnsTcpResolver(upstream, primaryDnsHost, primaryDnsPort, enableDohFallback)
            : null;
        var next = BuildRouteConfig(upstream, enableDnsOverTcp, nextResolver, displayUpstreamHost);
        var previous = Interlocked.Exchange(ref _route, next);

        try { previous.DnsResolver?.Dispose(); } catch { }

        if (Volatile.Read(ref _disposed) != 0)
        {
            try { next.DnsResolver?.Dispose(); } catch { }
            return;
        }

        AppLog.Info($"[本地中转桥] 已原地复用 127.0.0.1:{ListenPort} → {next.Upstream.NormalizedScheme}://{next.Upstream.Host}:{next.Upstream.Port}（{FormatCapabilities(next)}）");
    }

    private static void ValidateUpstream(UpstreamSettings upstream)
    {
        if (string.IsNullOrWhiteSpace(upstream.Host))
            throw new ArgumentException("上游代理地址为空", nameof(upstream));
        if (upstream.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstream));
    }

    private static RelayRouteConfig BuildRouteConfig(
        UpstreamSettings upstream,
        bool enableDnsOverTcp,
        DnsTcpResolver? dnsResolver,
        string? displayUpstreamHost)
    {
        var hostLabel = string.IsNullOrWhiteSpace(displayUpstreamHost) ? upstream.Host : displayUpstreamHost.Trim();
        var viaEndpointLabel = $"{upstream.NormalizedScheme.ToUpperInvariant()} {hostLabel}:{upstream.Port}";
        bool effectiveDns = enableDnsOverTcp && dnsResolver is not null;
        return new RelayRouteConfig(upstream, viaEndpointLabel, effectiveDns, effectiveDns ? dnsResolver : null);
    }

    private static string FormatCapabilities(RelayRouteConfig route)
    {
        var caps = new List<string>();
        if (route.Upstream.IsHttp) caps.Add("SOCKS5→HTTP");
        if (route.EnableDnsOverTcp) caps.Add("本地UDP→TCP/DoH DNS");
        return string.Join(" + ", caps);
    }

    private static TcpListener StartListener(int preferredPort)
    {
        if (preferredPort is > 0 and <= 65535)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                TcpListener? candidate = null;
                try
                {
                    candidate = new TcpListener(IPAddress.Loopback, preferredPort);
                    candidate.Start();
                    return candidate;
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
                {
                    try { candidate?.Stop(); } catch { }
                    if (attempt < 2)
                    {
                        Thread.Sleep(40);
                        continue;
                    }
                    AppLog.Warn($"[本地中转桥] 期望端口 127.0.0.1:{preferredPort} 不可用（{ex.SocketErrorCode}），将自动回退至随机空闲端口");
                    break;
                }
                catch
                {
                    try { candidate?.Stop(); } catch { }
                    throw;
                }
            }
        }

        var fallback = new TcpListener(IPAddress.Loopback, 0);
        fallback.Start();
        return fallback;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                        break;
                    AppLog.Warn($"[本地中转桥] Accept 偶发异常（已自动恢复继续监听）：{ex.Message}");
                    try { await Task.Delay(25, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                try
                {
                    client.NoDelay = true;
                    _ = Task.Run(() => HandleClientAsync(client, ct));
                }
                catch
                {
                    ForceCloseHandle(client);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _acceptLoopAlive, 0);
        }
    }

    private bool TrackHandle(IDisposable handle)
    {
        _activeHandles[handle] = 0;
        if (Volatile.Read(ref _disposed) != 0)
        {
            _activeHandles.TryRemove(handle, out _);
            ForceCloseHandle(handle);
            return false;
        }
        return true;
    }

    private void UntrackHandle(IDisposable handle) => _activeHandles.TryRemove(handle, out _);

    private static void ForceCloseHandle(IDisposable handle)
    {
        try
        {
            if (handle is Socket sock)
            {
                // 发送 RST 立即打断本机 Redirector.bin 回环连接，缩短 aio_free 回收等待
                try { sock.LingerState = new LingerOption(true, 0); } catch { }
                try { sock.Shutdown(SocketShutdown.Both); } catch { }
                sock.Dispose();
                return;
            }
            handle.Dispose();
        }
        catch { /* ignore */ }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        if (!TrackHandle(client)) return;
        using (client)
        {
            try
            {
                using var clientStream = new NetworkStream(client, ownsSocket: false);
                byte cmd;
                string targetHost;
                int targetPort;

                // 握手阶段独立 10s 超时，握手完毕立刻释放 CancellationTokenSource，避免长连接残留定时器
                using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    hsCts.CancelAfter(TimeSpan.FromSeconds(10));

                    // 首字节自适应协议探测：0x05 = SOCKS5（Redirector.bin / ALL_PROXY），ASCII 大写字母 = HTTP CONNECT / HTTP Proxy
                    var firstByteBuf = new byte[1];
                    await clientStream.ReadExactlyAsync(firstByteBuf, hsCts.Token).ConfigureAwait(false);
                    byte firstByte = firstByteBuf[0];

                    if (firstByte is >= (byte)'A' and <= (byte)'Z')
                    {
                        await HandleHttpProxyInboundAsync(client, clientStream, firstByte, hsCts.Token, ct).ConfigureAwait(false);
                        return;
                    }

                    if (firstByte != 0x05) return;

                    // 1. SOCKS5 握手：仅本机 Redirector.bin 或本机 AI 进程连入，免认证 (0x00)
                    var nMethodsBuf = new byte[1];
                    await clientStream.ReadExactlyAsync(nMethodsBuf, hsCts.Token).ConfigureAwait(false);
                    int nMethods = nMethodsBuf[0];
                    if (nMethods > 0)
                    {
                        var methods = new byte[nMethods];
                        await clientStream.ReadExactlyAsync(methods, hsCts.Token).ConfigureAwait(false);
                    }
                    await clientStream.WriteAsync(new byte[] { 0x05, 0x00 }, hsCts.Token).ConfigureAwait(false);

                    // 2. 读取 SOCKS5 请求头 [VER, CMD, RSV, ATYP]
                    var reqHead = new byte[4];
                    await clientStream.ReadExactlyAsync(reqHead, hsCts.Token).ConfigureAwait(false);
                    if (reqHead[0] != 0x05) return;
                    cmd = reqHead[1];
                    byte atyp = reqHead[3];

                    switch (atyp)
                    {
                        case 0x01: // IPv4
                        {
                            var addr = new byte[4];
                            await clientStream.ReadExactlyAsync(addr, hsCts.Token).ConfigureAwait(false);
                            targetHost = new IPAddress(addr).ToString();
                            break;
                        }
                        case 0x03: // 域名
                        {
                            var lenBuf = new byte[1];
                            await clientStream.ReadExactlyAsync(lenBuf, hsCts.Token).ConfigureAwait(false);
                            var domBuf = new byte[lenBuf[0]];
                            await clientStream.ReadExactlyAsync(domBuf, hsCts.Token).ConfigureAwait(false);
                            targetHost = Encoding.ASCII.GetString(domBuf);
                            break;
                        }
                        case 0x04: // IPv6（不带方括号保存，按上游协议分别适配）
                        {
                            var addr = new byte[16];
                            await clientStream.ReadExactlyAsync(addr, hsCts.Token).ConfigureAwait(false);
                            targetHost = new IPAddress(addr).ToString();
                            break;
                        }
                        default:
                            await SendSocks5ReplyAsync(clientStream, 0x08, hsCts.Token).ConfigureAwait(false);
                            return;
                    }

                    var portBuf = new byte[2];
                    await clientStream.ReadExactlyAsync(portBuf, hsCts.Token).ConfigureAwait(false);
                    targetPort = (portBuf[0] << 8) | portBuf[1];

                    var currentRoute = Volatile.Read(ref _route);
                    if (cmd == 0x03 && (!currentRoute.EnableDnsOverTcp || currentRoute.DnsResolver is null))
                    {
                        await SendSocks5ReplyAsync(clientStream, 0x07, hsCts.Token).ConfigureAwait(false);
                        return;
                    }
                    if (cmd is not (0x01 or 0x03))
                    {
                        await SendSocks5ReplyAsync(clientStream, 0x07, hsCts.Token).ConfigureAwait(false);
                        return;
                    }
                }

                // 3. 分发 CMD=0x03 (UDP ASSOCIATE) 或 CMD=0x01 (TCP CONNECT)
                if (cmd == 0x03)
                {
                    await HandleUdpAssociateAsync(clientStream, ct).ConfigureAwait(false);
                    return;
                }

                await HandleTcpConnectAsync(client, clientStream, targetHost, targetPort, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception ex)
            {
                AppLog.Debug($"[本地中转桥] 会话异常：{ex.Message}");
            }
            finally
            {
                UntrackHandle(client);
            }
        }
    }

    /// <summary>
    /// HTTP CONNECT / 明文 HTTP 代理入站解析器（与 SOCKS5 共用同一本地端口形成 Mixed Port）：
    /// 服务通过 HTTP_PROXY / HTTPS_PROXY / Chromium --proxy-server 强接管进入的 AI 客户端，
    /// 直接从首行提取 100% 原始域名并复用统一上游转发与实时监控统计。
    /// </summary>
    private async Task HandleHttpProxyInboundAsync(
        Socket client,
        NetworkStream clientStream,
        byte firstByte,
        CancellationToken hsCt,
        CancellationToken lifetimeCt)
    {
        var buffer = new byte[4096];
        buffer[0] = firstByte;
        int filled = 1;
        int headerEnd = -1;

        while (filled < 16384)
        {
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);

            int n = await clientStream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), hsCt).ConfigureAwait(false);
            if (n <= 0) return;
            filled += n;

            headerEnd = FindHeaderEnd(buffer, filled);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0)
        {
            await SendHttpErrorAsync(clientStream, "400 Bad Request", hsCt).ConfigureAwait(false);
            return;
        }

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        int firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        string requestLine = firstLineEnd >= 0 ? headerText[..firstLineEnd] : headerText;
        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await SendHttpErrorAsync(clientStream, "400 Bad Request", hsCt).ConfigureAwait(false);
            return;
        }

        string method = parts[0].ToUpperInvariant();
        string rawTarget = parts[1];
        string httpVersion = parts.Length >= 3 ? parts[2] : "HTTP/1.1";

        int bodyStart = headerEnd + 4;
        byte[] trailingClientBytes = bodyStart < filled
            ? buffer.AsSpan(bodyStart, filled - bodyStart).ToArray()
            : Array.Empty<byte>();

        if (method == "CONNECT")
        {
            if (!TryParseHostPort(rawTarget, defaultPort: 443, out var host, out int port))
            {
                await SendHttpErrorAsync(clientStream, "400 Bad Request", hsCt).ConfigureAwait(false);
                return;
            }

            await HandleTcpConnectAsync(
                client, clientStream, host, port, lifetimeCt,
                isHttpInbound: true,
                sendHttp200OnConnect: true,
                initialClientPayload: trailingClientBytes).ConfigureAwait(false);
            return;
        }

        // 明文 HTTP 代理请求（如 GET http://host/path HTTP/1.1）
        if (!Uri.TryCreate(rawTarget, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            await SendHttpErrorAsync(clientStream, "400 Bad Request", hsCt).ConfigureAwait(false);
            return;
        }

        var sb = new StringBuilder(headerText.Length + 32);
        sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(httpVersion).Append("\r\n");
        if (firstLineEnd >= 0)
        {
            foreach (var rawLine in headerText[(firstLineEnd + 2)..].Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawLine.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)
                    || rawLine.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.Append(rawLine).Append("\r\n");
            }
        }
        sb.Append("\r\n");

        byte[] rewrittenHead = Encoding.ASCII.GetBytes(sb.ToString());
        byte[] combinedPayload;
        if (trailingClientBytes.Length > 0)
        {
            combinedPayload = new byte[rewrittenHead.Length + trailingClientBytes.Length];
            Buffer.BlockCopy(rewrittenHead, 0, combinedPayload, 0, rewrittenHead.Length);
            Buffer.BlockCopy(trailingClientBytes, 0, combinedPayload, rewrittenHead.Length, trailingClientBytes.Length);
        }
        else
        {
            combinedPayload = rewrittenHead;
        }

        await HandleTcpConnectAsync(
            client, clientStream, uri.Host, uri.Port, lifetimeCt,
            isHttpInbound: true,
            sendHttp200OnConnect: false,
            initialClientPayload: combinedPayload).ConfigureAwait(false);
    }

    private static bool TryParseHostPort(string authority, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (string.IsNullOrWhiteSpace(authority)) return false;

        var s = authority.Trim();
        if (s.StartsWith('['))
        {
            int close = s.IndexOf(']');
            if (close <= 1) return false;
            host = s[1..close];
            if (close + 1 < s.Length && s[close + 1] == ':')
                return int.TryParse(s[(close + 2)..], out port) && port is > 0 and <= 65535;
            return true;
        }

        int colon = s.LastIndexOf(':');
        if (colon > 0 && colon < s.Length - 1)
        {
            host = s[..colon];
            return int.TryParse(s[(colon + 1)..], out port) && port is > 0 and <= 65535;
        }

        host = s;
        return host.Length > 0;
    }

    private static ValueTask SendHttpErrorAsync(Stream stream, string status, CancellationToken ct)
        => stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"), ct);

    private async Task HandleTcpConnectAsync(
        Socket client, NetworkStream clientStream, string targetHost, int targetPort,
        CancellationToken lifetimeCt,
        bool isHttpInbound = false,
        bool sendHttp200OnConnect = true,
        byte[]? initialClientPayload = null)
    {
        var route = Volatile.Read(ref _route);
        var upstream = route.Upstream;
        long sessionId = _tracker?.BeginRelaySession(targetHost, targetPort, route.ViaEndpointLabel) ?? 0;
        var connectSw = System.Diagnostics.Stopwatch.StartNew();

        Socket upstreamSocket;
        byte[] leftover = Array.Empty<byte>();
        try
        {
            using (var dialCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCt))
            {
                dialCts.CancelAfter(TimeSpan.FromSeconds(10));
                upstreamSocket = await ConnectIpv4FirstAsync(upstream.Host, upstream.Port, dialCts.Token).ConfigureAwait(false);
                if (!TrackHandle(upstreamSocket))
                {
                    _tracker?.MarkSessionFailed(sessionId, "中转桥正在关闭");
                    return;
                }
                try
                {
                    using var hsStream = new NetworkStream(upstreamSocket, ownsSocket: false);
                    bool connectOk;
                    if (upstream.IsHttp)
                    {
                        (connectOk, leftover) = await EstablishHttpConnectAsync(
                            hsStream, targetHost, targetPort, upstream.Username, upstream.Password, dialCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        connectOk = await EstablishSocks5TcpConnectAsync(
                            hsStream, targetHost, targetPort, upstream.Username, upstream.Password, dialCts.Token).ConfigureAwait(false);
                    }

                    if (!connectOk)
                    {
                        _tracker?.MarkSessionFailed(sessionId, "上游代理握手拒绝");
                        if (isHttpInbound)
                            await SendHttpErrorAsync(clientStream, "502 Bad Gateway", dialCts.Token).ConfigureAwait(false);
                        else
                            await SendSocks5ReplyAsync(clientStream, 0x05, dialCts.Token).ConfigureAwait(false);
                        UntrackHandle(upstreamSocket);
                        upstreamSocket.Dispose();
                        return;
                    }

                    _tracker?.MarkSessionConnected(sessionId, (int)connectSw.ElapsedMilliseconds);
                    if (isHttpInbound)
                    {
                        if (sendHttp200OnConnect)
                            await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), dialCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendSocks5ReplyAsync(clientStream, 0x00, dialCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    UntrackHandle(upstreamSocket);
                    upstreamSocket.Dispose();
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            _tracker?.MarkSessionFailed(sessionId, ex.Message);
            throw;
        }

        try
        {
            using (upstreamSocket)
            using (var upstreamStream = new NetworkStream(upstreamSocket, ownsSocket: false))
            {
                if (initialClientPayload is { Length: > 0 })
                {
                    if (_tracker is not null && sessionId != 0)
                    {
                        var sni = TlsSniExtractor.TryExtractSni(initialClientPayload);
                        if (!string.IsNullOrEmpty(sni))
                            _tracker.UpdateSessionSni(sessionId, sni);
                    }
                    await upstreamStream.WriteAsync(initialClientPayload, lifetimeCt).ConfigureAwait(false);
                    _tracker?.AddUploadedBytes(sessionId, initialClientPayload.Length);
                }

                if (leftover.Length > 0)
                {
                    await clientStream.WriteAsync(leftover, lifetimeCt).ConfigureAwait(false);
                    _tracker?.AddDownloadedBytes(sessionId, leftover.Length);
                }

                // 双向透明转发（正确处理 TCP 半关闭；客户端发完 FIN 后给服务端留 30s 响应窗口）
                using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCt);
                var c2u = PumpWithHalfCloseAsync(clientStream, upstreamStream, upstreamSocket, sessionId, isClientToUpstream: true, pumpCts.Token);
                var u2c = PumpWithHalfCloseAsync(upstreamStream, clientStream, client, sessionId, isClientToUpstream: false, pumpCts.Token);
                var firstDone = await Task.WhenAny(c2u, u2c).ConfigureAwait(false);
                var other = firstDone == c2u ? u2c : c2u;

                using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCt);
                graceCts.CancelAfter(firstDone == c2u ? TimeSpan.FromSeconds(30) : TimeSpan.FromSeconds(5));
                try
                {
                    await other.WaitAsync(graceCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    pumpCts.Cancel();
                }

                pumpCts.Cancel();
                try { client.Shutdown(SocketShutdown.Both); } catch { }
                try { upstreamSocket.Shutdown(SocketShutdown.Both); } catch { }
                try { await Task.WhenAll(c2u, u2c).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            _tracker?.CompleteSession(sessionId);
            UntrackHandle(upstreamSocket);
        }
    }

    /// <summary>
    /// 在 127.0.0.1 承接 Redirector.bin 的本地 SOCKS5 UDP ASSOCIATE：
    /// 拦截其中的 DNS 数据报（目标端口 53 或自定义主 DNS 端口）→ 经共享 DnsTcpResolver 纯 TCP/DoH 解析 → 按 RFC 1928 原样封装回传。
    /// </summary>
    private async Task HandleUdpAssociateAsync(NetworkStream tcpControlStream, CancellationToken lifetimeCt)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        if (!TrackHandle(udp)) return;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                try { udp.Client.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); }
                catch { /* ignore */ }
            }
            int udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

            // 回复 BND.ADDR = 127.0.0.1, BND.PORT = udpPort（Redirector.bin 的 SplitAddr 据此向本地发 UDP 包）
            var reply = new byte[]
            {
                0x05, 0x00, 0x00, 0x01,
                127, 0, 0, 1,
                (byte)(udpPort >> 8), (byte)(udpPort & 0xFF),
            };
            await tcpControlStream.WriteAsync(reply, lifetimeCt).ConfigureAwait(false);

            using var assocCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCt);

            // RFC 1928: TCP 控制连接关闭即终止该 UDP 关联
            var watchTcp = Task.Run(async () =>
            {
                var drain = new byte[64];
                try
                {
                    while (!assocCts.IsCancellationRequested)
                    {
                        int n = await tcpControlStream.ReadAsync(drain, assocCts.Token).ConfigureAwait(false);
                        if (n <= 0) break;
                    }
                }
                catch { /* ignore */ }
                finally
                {
                    try { assocCts.Cancel(); } catch { }
                    try { udp.Close(); } catch { }
                }
            }, CancellationToken.None);

            try
            {
                while (!assocCts.IsCancellationRequested)
                {
                    UdpReceiveResult pkt;
                    try
                    {
                        pkt = await udp.ReceiveAsync(assocCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) { if (assocCts.IsCancellationRequested) break; continue; }

                    var raw = pkt.Buffer;
                    var sender = pkt.RemoteEndPoint;
                    // 上游 DNS 解析使用桥级 lifetimeCt（防止单个 UDP 关联关闭取消其他并发查询共享的 _inFlight 任务）
                    _ = Task.Run(() => HandleSocks5UdpDatagramAsync(udp, raw, sender, lifetimeCt, assocCts.Token), CancellationToken.None);
                }
            }
            finally
            {
                try { assocCts.Cancel(); } catch { }
                try { udp.Close(); } catch { }
                try { await watchTcp.ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            UntrackHandle(udp);
        }
    }

    private async Task HandleSocks5UdpDatagramAsync(
        UdpClient udp, byte[] datagram, IPEndPoint sender, CancellationToken resolverCt, CancellationToken assocCt)
    {
        var dnsResolver = Volatile.Read(ref _route).DnsResolver;
        if (dnsResolver is null) return;
        if (!TryParseSocks5UdpHeader(datagram, out int headerLen, out int dstPort))
            return;

        // 仅接管 DNS 查询（端口 53 或用户配置的自定义 DNS 端口）；非 DNS UDP（如 QUIC 443）静默丢弃促使客户端秒切 TCP
        if (dstPort != 53 && dstPort != dnsResolver.PrimaryDnsPort)
            return;

        int payloadLen = datagram.Length - headerLen;
        if (payloadLen < 12) return;

        var query = new byte[payloadLen];
        Buffer.BlockCopy(datagram, headerLen, query, 0, payloadLen);

        try
        {
            var answer = await dnsResolver.ResolveAsync(query, resolverCt).ConfigureAwait(false);
            if (answer is not { Length: >= 12 } || assocCt.IsCancellationRequested) return;

            _tracker?.RecordDnsResponse(answer);

            // 原样复用入站 SOCKS5 UDP 头（RSV+FRAG+ATYP+DST.ADDR+DST.PORT）+ DNS 应答体
            var responsePacket = new byte[headerLen + answer.Length];
            Buffer.BlockCopy(datagram, 0, responsePacket, 0, headerLen);
            Buffer.BlockCopy(answer, 0, responsePacket, headerLen, answer.Length);
            await udp.SendAsync(responsePacket, sender, assocCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch (Exception ex)
        {
            AppLog.Debug($"[本地中转桥] SOCKS5 UDP DNS 应答异常：{ex.Message}");
        }
    }

    internal static bool TryParseSocks5UdpHeader(byte[] datagram, out int headerLen, out int dstPort)
    {
        headerLen = 0;
        dstPort = 0;
        // 最小头部：RSV(2) + FRAG(1) + ATYP(1) + IPv4(4) + PORT(2) = 10
        if (datagram.Length < 10) return false;
        // 暂不处理分片（FRAG != 0 按 RFC 1928 必须丢弃）
        if (datagram[2] != 0x00) return false;

        byte atyp = datagram[3];
        int portOffset;
        switch (atyp)
        {
            case 0x01: // IPv4
                portOffset = 4 + 4;
                break;
            case 0x03: // Domain
                if (datagram.Length < 7) return false;
                int domLen = datagram[4];
                portOffset = 5 + domLen;
                break;
            case 0x04: // IPv6
                portOffset = 4 + 16;
                break;
            default:
                return false;
        }

        if (datagram.Length < portOffset + 2) return false;
        dstPort = (datagram[portOffset] << 8) | datagram[portOffset + 1];
        headerLen = portOffset + 2;
        return true;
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

    internal static async Task<(bool Ok, byte[] Leftover)> EstablishHttpConnectAsync(
        Stream upstreamStream,
        string targetHost,
        int targetPort,
        string username,
        string password,
        CancellationToken ct)
    {
        var formattedHost = targetHost.Contains(':') && !targetHost.StartsWith('[')
            ? $"[{targetHost}]"
            : targetHost;
        var authority = $"{formattedHost}:{targetPort}";
        var sb = new StringBuilder(192);
        sb.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(authority).Append("\r\n");
        sb.Append("Proxy-Connection: Keep-Alive\r\n");
        if (!string.IsNullOrEmpty(username))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
        }
        sb.Append("\r\n");

        var reqBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await upstreamStream.WriteAsync(reqBytes, ct).ConfigureAwait(false);

        var buffer = new byte[4096];
        int filled = 0;
        int headerEnd = -1;
        while (filled < 16384)
        {
            if (filled == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);

            int n = await upstreamStream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), ct).ConfigureAwait(false);
            if (n <= 0) return (false, Array.Empty<byte>());
            filled += n;

            headerEnd = FindHeaderEnd(buffer, filled);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return (false, Array.Empty<byte>());

        var statusLineEnd = Array.IndexOf(buffer, (byte)'\n', 0, headerEnd);
        var statusLine = Encoding.ASCII.GetString(buffer, 0, statusLineEnd > 0 ? statusLineEnd : headerEnd).Trim();
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool ok = parts.Length >= 2 && int.TryParse(parts[1], out int code) && code is >= 200 and < 300;
        if (!ok) return (false, Array.Empty<byte>());

        int bodyStart = headerEnd + 4;
        if (bodyStart < filled)
        {
            var leftover = new byte[filled - bodyStart];
            Buffer.BlockCopy(buffer, bodyStart, leftover, 0, leftover.Length);
            return (true, leftover);
        }
        return (true, Array.Empty<byte>());
    }

    internal static async Task<Socket> ConnectIpv4FirstAsync(string host, int port, CancellationToken ct)
    {
        IPAddress targetIp;
        if (IPAddress.TryParse(host, out var literal))
        {
            targetIp = literal;
        }
        else
        {
            var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addrs.FirstOrDefault()
                ?? throw new SocketException((int)SocketError.HostNotFound);
        }

        List<Socket>? quarantined = null;
        try
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(targetIp, port, ct).ConfigureAwait(false);
                    return socket;
                }
                catch (InvalidOperationException ex) when (attempt < 2 && ex.Message.Contains("completion port", StringComparison.OrdinalIgnoreCase))
                {
                    // 进程内原生驱动与托管套接字偶发句柄号复用冲突：暂存旧句柄迫使系统分配新句柄号重试
                    quarantined ??= new List<Socket>(2);
                    quarantined.Add(socket);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
            throw new SocketException((int)SocketError.SocketError);
        }
        finally
        {
            if (quarantined is not null)
            {
                foreach (var q in quarantined)
                {
                    try { q.Dispose(); } catch { }
                }
            }
        }
    }

    private static int FindHeaderEnd(byte[] buf, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static ValueTask SendSocks5ReplyAsync(Stream stream, byte rep, CancellationToken ct)
        => stream.WriteAsync(new byte[] { 0x05, rep, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);

    private async Task PumpWithHalfCloseAsync(
        Stream src,
        Stream dst,
        Socket dstSocket,
        long sessionId,
        bool isClientToUpstream,
        CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(32768);
        bool firstChunk = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    try { dstSocket.Shutdown(SocketShutdown.Send); } catch { }
                    break;
                }

                if (firstChunk)
                {
                    firstChunk = false;
                    if (isClientToUpstream && _tracker is not null && sessionId != 0)
                    {
                        var sni = TlsSniExtractor.TryExtractSni(buf.AsSpan(0, n));
                        if (!string.IsNullOrEmpty(sni))
                            _tracker.UpdateSessionSni(sessionId, sni);
                    }
                }

                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);

                if (_tracker is not null && sessionId != 0)
                {
                    if (isClientToUpstream)
                        _tracker.AddUploadedBytes(sessionId, n);
                    else
                        _tracker.AddDownloadedBytes(sessionId, n);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        catch (SocketException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }

        // 强制中断所有活跃客户端/上游 TCP 与 UDP 句柄，让 Redirector.bin 毫秒级解除阻塞
        DisconnectAllActiveConnections();

        try { Volatile.Read(ref _route).DnsResolver?.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
        AppLog.Info($"[本地中转桥] 已停止 127.0.0.1:{ListenPort}");
    }
}
