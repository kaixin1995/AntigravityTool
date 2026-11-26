using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Enhancement.Settings;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>经代理探测目标地址的结果。</summary>
public sealed record ProxyProbeResult(bool Ok, bool Reachable, bool TunnelOk, double? StatusCode, double LatencyMs, string Error)
{
    public JsonObject ToReply(string url) => new()
    {
        ["ok"] = Ok,
        ["reachable"] = Reachable,
        ["tunnelOk"] = TunnelOk,
        ["latencyMs"] = Js.Num(LatencyMs),
        ["statusCode"] = Js.Num(StatusCode),
        ["url"] = url,
        ["message"] = Error,
    };
}

/// <summary>
/// 代理连通性探测（移植上游 proxy.mjs 的 checkProxyPortOpen / probeProxyConnectivity）。
/// 不只是握手：会经代理向目标地址发 CONNECT（SOCKS5 用域名形式，由代理解析 DNS），确认隧道真的能建起来。
/// </summary>
public static class ProxyProbe
{
    public const string DefaultTargetHost = "daily-cloudcode-pa.googleapis.com";
    public const int DefaultTargetPort = 443;

    /// <summary>经指定代理向目标建隧道；代理地址无效时直接返回失败结果。</summary>
    public static async Task<ProxyProbeResult> ProbeConnectivityAsync(
        string? rawUrl,
        int timeoutMs = 4500,
        string targetHost = DefaultTargetHost,
        int targetPort = DefaultTargetPort,
        CancellationToken ct = default)
    {
        string? normalized = ProxyUrls.NormalizeProxyUrl(rawUrl);
        if (normalized is null)
            return new ProxyProbeResult(false, false, false, null, 0, "代理地址无效，请使用 http://、https:// 或 socks5:// 开头");

        var endpoint = ParseEndpoint(normalized);
        return endpoint.Scheme is "socks5" or "socks5h"
            ? await ProbeSocks5ConnectAsync(endpoint, targetHost, targetPort, timeoutMs, ct).ConfigureAwait(false)
            : await ProbeHttpConnectAsync(endpoint, targetHost, targetPort, timeoutMs, ct).ConfigureAwait(false);
    }

    /// <summary>只看代理端口能不能连上。</summary>
    public static async Task<ProxyProbeResult> CheckPortOpenAsync(string? rawUrl, int timeoutMs = 800, CancellationToken ct = default)
    {
        string? normalized = ProxyUrls.NormalizeProxyUrl(rawUrl);
        if (normalized is null) return new ProxyProbeResult(false, false, false, null, 0, "代理地址格式无效");
        var endpoint = ParseEndpoint(normalized);
        long startedAt = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            return new ProxyProbeResult(true, true, false, null, ElapsedMs(startedAt), "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"代理端口 {endpoint.Host}:{endpoint.Port} 连接超时，请确认代理软件已启动");
        }
        catch (Exception error) when (error is SocketException or ArgumentException)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"代理端口 {endpoint.Host}:{endpoint.Port} 无法连接（{Describe(error)}），请确认代理软件已启动");
        }
    }

    internal readonly record struct Endpoint(string Scheme, string Host, int Port, string Username, string Password)
    {
        public bool HasAuth => Username.Length > 0 || Password.Length > 0;
    }

    internal static Endpoint ParseEndpoint(string normalized)
    {
        var uri = new Uri(normalized, UriKind.Absolute);
        string host = uri.Host.Trim('[', ']');
        int port = uri.Port != -1 ? uri.Port : uri.Scheme is "socks5" or "socks5h" ? 1080 : uri.Scheme == "https" ? 443 : 80;
        string userInfo = Uri.UnescapeDataString(uri.UserInfo);
        int separator = userInfo.IndexOf(':');
        return new Endpoint(
            uri.Scheme,
            host,
            port,
            separator >= 0 ? userInfo[..separator] : userInfo,
            separator >= 0 ? userInfo[(separator + 1)..] : "");
    }

    private static async Task<ProxyProbeResult> ProbeHttpConnectAsync(Endpoint endpoint, string targetHost, int targetPort, int timeoutMs, CancellationToken ct)
    {
        long startedAt = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            Stream stream = new NetworkStream(socket, ownsSocket: false);
            if (endpoint.Scheme == "https")
            {
                // 与上游一致：按正常规则校验代理服务器的证书
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = endpoint.Host }, timeout.Token).ConfigureAwait(false);
                stream = tls;
            }

            var request = new StringBuilder(192);
            request.Append("CONNECT ").Append(targetHost).Append(':').Append(targetPort).Append(" HTTP/1.1\r\n");
            request.Append("Host: ").Append(targetHost).Append(':').Append(targetPort).Append("\r\n");
            request.Append("Proxy-Connection: keep-alive\r\n");
            if (endpoint.HasAuth)
                request.Append("Proxy-Authorization: Basic ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(endpoint.Username + ":" + endpoint.Password))).Append("\r\n");
            request.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()), timeout.Token).ConfigureAwait(false);

            var buffer = new StringBuilder(256);
            var chunk = new byte[1024];
            int lineEnd;
            while ((lineEnd = buffer.ToString().IndexOf("\r\n", StringComparison.Ordinal)) < 0)
            {
                int read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (read <= 0) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "代理提前断开了连接");
                buffer.Append(Encoding.Latin1.GetString(chunk, 0, read));
                if (buffer.Length > 4096) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "代理返回了无效的响应头");
            }

            string statusLine = buffer.ToString(0, lineEnd).Trim();
            Match match = System.Text.RegularExpressions.Regex.Match(statusLine, @"^HTTP/\d\.\d\s+(\d{3})(?:\s+(.*))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "代理响应异常：" + Js.Slice(statusLine, 0, 64));
            int code = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (code is >= 200 and < 300) return new ProxyProbeResult(true, true, true, code, ElapsedMs(startedAt), "");
            if (code == 407) return new ProxyProbeResult(false, true, false, code, ElapsedMs(startedAt), "代理需要身份验证（HTTP 407）");
            return new ProxyProbeResult(false, true, false, code, ElapsedMs(startedAt), $"代理拒绝转发目标地址（HTTP {code}）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"代理连接超时（{endpoint.Host}:{endpoint.Port}）");
        }
        catch (Exception error) when (error is SocketException or AuthenticationException or IOException or ArgumentException)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"无法连接代理 {endpoint.Host}:{endpoint.Port}（{Describe(error)}）");
        }
    }

    private static async Task<ProxyProbeResult> ProbeSocks5ConnectAsync(Endpoint endpoint, string targetHost, int targetPort, int timeoutMs, CancellationToken ct)
    {
        long startedAt = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);
            var pending = new List<byte>();
            var chunk = new byte[1024];

            async Task<byte[]> ReadAtLeastAsync(int count)
            {
                while (pending.Count < count)
                {
                    int read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                    if (read <= 0) throw new EndOfStreamException();
                    pending.AddRange(new ArraySegment<byte>(chunk, 0, read));
                }
                var taken = pending.Take(count).ToArray();
                pending.RemoveRange(0, count);
                return taken;
            }

            async Task SendConnectAsync()
            {
                byte[] domain = Encoding.ASCII.GetBytes(targetHost);
                var request = new byte[7 + domain.Length];
                request[0] = 0x05;
                request[1] = 0x01; // CONNECT
                request[2] = 0x00;
                request[3] = 0x03; // 用域名，交给代理解析
                request[4] = (byte)domain.Length;
                domain.CopyTo(request, 5);
                request[5 + domain.Length] = (byte)(targetPort >> 8);
                request[6 + domain.Length] = (byte)(targetPort & 0xFF);
                await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            }

            await stream.WriteAsync(endpoint.HasAuth ? new byte[] { 0x05, 0x02, 0x00, 0x02 } : new byte[] { 0x05, 0x01, 0x00 }, timeout.Token).ConfigureAwait(false);

            byte[] greeting = await ReadAtLeastAsync(2);
            if (greeting[0] != 0x05) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "目标端口不是有效的 SOCKS5 代理");
            if (greeting[1] == 0x00)
            {
                await SendConnectAsync();
            }
            else if (greeting[1] == 0x02 && endpoint.HasAuth)
            {
                byte[] username = Encoding.UTF8.GetBytes(endpoint.Username);
                byte[] password = Encoding.UTF8.GetBytes(endpoint.Password);
                var auth = new byte[3 + username.Length + password.Length];
                auth[0] = 0x01;
                auth[1] = (byte)username.Length;
                username.CopyTo(auth, 2);
                auth[2 + username.Length] = (byte)password.Length;
                password.CopyTo(auth, 3 + username.Length);
                await stream.WriteAsync(auth, timeout.Token).ConfigureAwait(false);

                byte[] authReply = await ReadAtLeastAsync(2);
                if (authReply[1] != 0x00) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "SOCKS5 代理认证失败");
                await SendConnectAsync();
            }
            else
            {
                return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "SOCKS5 代理需要用户名密码认证或不支持当前认证方式");
            }

            byte[] reply = await ReadAtLeastAsync(4);
            if (reply[0] != 0x05) return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "SOCKS5 代理返回格式异常");
            if (reply[1] == 0x00) return new ProxyProbeResult(true, true, true, null, ElapsedMs(startedAt), "");
            return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), $"SOCKS5 转发失败（错误码 0x{reply[1]:X2}）");
        }
        catch (EndOfStreamException)
        {
            return new ProxyProbeResult(false, true, false, null, ElapsedMs(startedAt), "SOCKS5 代理提前断开了连接");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"代理连接超时（{endpoint.Host}:{endpoint.Port}）");
        }
        catch (Exception error) when (error is SocketException or IOException or ArgumentException)
        {
            return new ProxyProbeResult(false, false, false, null, ElapsedMs(startedAt), $"无法连接代理 {endpoint.Host}:{endpoint.Port}（{Describe(error)}）");
        }
    }

    private static double ElapsedMs(long startedAt) => Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

    /// <summary>把系统错误码写成 Node 风格的名字（ECONNREFUSED 等），提示文案与上游一致。</summary>
    private static string Describe(Exception error)
    {
        if (error is SocketException socket)
        {
            string code = socket.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "ECONNREFUSED",
                SocketError.TimedOut => "ETIMEDOUT",
                SocketError.HostNotFound or SocketError.TryAgain => "ENOTFOUND",
                SocketError.NetworkUnreachable or SocketError.NetworkDown => "ENETUNREACH",
                SocketError.HostUnreachable => "EHOSTUNREACH",
                SocketError.AccessDenied => "EACCES",
                _ => socket.Message,
            };
            return code;
        }
        if (error is AuthenticationException) return "证书校验失败";
        return error.Message;
    }
}
