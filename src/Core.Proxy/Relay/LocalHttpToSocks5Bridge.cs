using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;

namespace Core.Proxy.Relay;

/// <summary>
/// 内置轻量级本地 SOCKS5 → 上游 HTTP CONNECT 中转器：
/// 让仅支持 SOCKS5 上游的 netfilter2/Redirector.bin 透明兼容只提供 HTTP 代理的环境（含 Basic 账密认证）。
/// 仅监听 127.0.0.1 随机空闲端口，随代理停止即释放，零外部依赖。
/// </summary>
public sealed class LocalHttpToSocks5Bridge : IDisposable
{
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly string _username;
    private readonly string _password;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    public int ListenPort { get; }

    public LocalHttpToSocks5Bridge(string upstreamHost, int upstreamPort, string? username = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(upstreamHost))
            throw new ArgumentException("上游 HTTP 代理地址为空", nameof(upstreamHost));
        if (upstreamPort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstreamPort));

        _upstreamHost = upstreamHost.Trim();
        _upstreamPort = upstreamPort;
        _username = username ?? "";
        _password = password ?? "";

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        AppLog.Info($"[HTTP中转桥] 已启动本地 SOCKS5 桥 127.0.0.1:{ListenPort} → http://{_upstreamHost}:{_upstreamPort}");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch (Exception ex)
            {
                AppLog.Debug($"[HTTP中转桥] Accept 异常：{ex.Message}");
                continue;
            }

            client.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var clientStream = new NetworkStream(client, ownsSocket: false);
                using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hsCts.CancelAfter(TimeSpan.FromSeconds(10));

                // 1. SOCKS5 握手：仅本机 Redirector.bin 连入，直接协商免认证 (0x00)
                var header = new byte[2];
                await clientStream.ReadExactlyAsync(header, hsCts.Token).ConfigureAwait(false);
                if (header[0] != 0x05) return;
                int nMethods = header[1];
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
                byte cmd = reqHead[1];
                byte atyp = reqHead[3];

                string targetHost;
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
                    case 0x04: // IPv6
                    {
                        var addr = new byte[16];
                        await clientStream.ReadExactlyAsync(addr, hsCts.Token).ConfigureAwait(false);
                        targetHost = $"[{new IPAddress(addr)}]";
                        break;
                    }
                    default:
                        await SendSocks5ReplyAsync(clientStream, 0x08, hsCts.Token).ConfigureAwait(false); // Address type not supported
                        return;
                }

                var portBuf = new byte[2];
                await clientStream.ReadExactlyAsync(portBuf, hsCts.Token).ConfigureAwait(false);
                int targetPort = (portBuf[0] << 8) | portBuf[1];

                // HTTP 代理仅支持 TCP CONNECT (0x01)，其他命令（如 UDP ASSOCIATE 0x03）直接礼貌拒绝
                if (cmd != 0x01)
                {
                    await SendSocks5ReplyAsync(clientStream, 0x07, hsCts.Token).ConfigureAwait(false);
                    return;
                }

                // 3. 连接上游 HTTP 代理并建立 CONNECT 隧道
                using var upstreamSocket = await ConnectIpv4FirstAsync(_upstreamHost, _upstreamPort, hsCts.Token).ConfigureAwait(false);
                using var upstreamStream = new NetworkStream(upstreamSocket, ownsSocket: false);

                var (connectOk, leftover) = await EstablishHttpConnectAsync(
                    upstreamStream, targetHost, targetPort, _username, _password, hsCts.Token).ConfigureAwait(false);

                if (!connectOk)
                {
                    await SendSocks5ReplyAsync(clientStream, 0x05, hsCts.Token).ConfigureAwait(false);
                    return;
                }

                // 4. 通知本地客户端 SOCKS5 隧道建立成功
                await SendSocks5ReplyAsync(clientStream, 0x00, hsCts.Token).ConfigureAwait(false);

                // 若上游在 HTTP 响应头后紧跟着捎带了目标服务器的首包字节，先补发给客户端
                if (leftover.Length > 0)
                    await clientStream.WriteAsync(leftover, ct).ConfigureAwait(false);

                // 5. 双向透明转发（正确处理 TCP 半关闭，避免客户端发完 FIN 后截断服务端响应）
                using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var c2u = PumpWithHalfCloseAsync(clientStream, upstreamStream, upstreamSocket, pumpCts.Token);
                var u2c = PumpWithHalfCloseAsync(upstreamStream, clientStream, client, pumpCts.Token);
                var firstDone = await Task.WhenAny(c2u, u2c).ConfigureAwait(false);
                var other = firstDone == c2u ? u2c : c2u;

                // 一侧正常 EOF 后给另一侧最多 5 秒刷完在途响应，避免半开连接长期残留
                using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                graceCts.CancelAfter(TimeSpan.FromSeconds(5));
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
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception ex)
            {
                AppLog.Debug($"[HTTP中转桥] 会话异常：{ex.Message}");
            }
        }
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

        // 读取 HTTP 响应头直至 \r\n\r\n（限制 16KB 防恶意代理内存膨胀）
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
        // 示例："HTTP/1.1 200 Connection Established"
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

        var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            await socket.ConnectAsync(targetIp, port, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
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

    private static async Task PumpWithHalfCloseAsync(Stream src, Stream dst, Socket dstSocket, CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(16384);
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
                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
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
        try { _cts.Dispose(); } catch { }
        AppLog.Info($"[HTTP中转桥] 已停止 127.0.0.1:{ListenPort}");
    }
}
