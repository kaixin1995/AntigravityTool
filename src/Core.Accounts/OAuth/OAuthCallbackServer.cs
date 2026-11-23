using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;

namespace Core.Accounts.OAuth;

/// <summary>
/// OAuth 本地环回回调服务器：随机空闲端口同时监听 IPv4+IPv6（IPv6Any + DualMode），
/// 捕获 /oauth-callback?code=..&state=..（照搬 AM oauth_server.rs 语义）。
/// </summary>
public sealed class OAuthCallbackServer : IDisposable
{
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public string? RedirectUri { get; private set; }
    public int Port { get; private set; }

    public TaskCompletionSource<(string? Code, string? State, string? Error)> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>在随机空闲端口启动监听（IPv4+IPv6 双栈）。</summary>
    public void Start()
    {
        // 端口 0：由系统分配空闲端口
        _listener = new TcpListener(IPAddress.IPv6Any, 0);
        _listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, false);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        RedirectUri = $"http://localhost:{Port}/oauth-callback";
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        AppLog.Info($"OAuth 回调监听已启动：{RedirectUri}");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener!;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                int read = await stream.ReadAsync(buffer, ct);
                var requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n").FirstOrDefault() ?? "";
                // GET /oauth-callback?code=...&state=... HTTP/1.1
                var urlStart = requestLine.IndexOf(' ') + 1;
                var urlEnd = requestLine.LastIndexOf(' ');
                var url = urlEnd > urlStart ? requestLine[urlStart..urlEnd] : "";

                if (url.Contains("error=", StringComparison.OrdinalIgnoreCase))
                {
                    var err = ExtractQueryValue(url, "error");
                    Completion.TrySetResult((null, null, err ?? "用户取消授权"));
                    await WriteResponseAsync(stream, 200, "授权已取消，可关闭此页面。", ct);
                    return;
                }

                var code = ExtractQueryValue(url, "code");
                var state = ExtractQueryValue(url, "state");
                if (string.IsNullOrEmpty(code))
                {
                    await WriteResponseAsync(stream, 400, "缺少 code 参数。", ct);
                    return;
                }

                Completion.TrySetResult((code, state, null));
                await WriteResponseAsync(stream, 200,
                    "<h2>✅ 授权成功！</h2><p>凭据已回传到本机应用，可以关闭此页面。</p>", ct);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"OAuth 回调连接处理异常：{ex.Message}");
            }
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(
            $"<!doctype html><html><head><meta charset='utf-8'><title>Antigravity Account Manager</title></head><body style='font-family:system-ui;display:grid;place-items:center;height:90vh'>{html}</body></html>");
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    private static string? ExtractQueryValue(string url, string key)
    {
        int q = url.IndexOf('?');
        if (q < 0) return null;
        foreach (var pair in url[(q + 1)..].Split('&'))
        {
            var kv = pair.Split('=', 2);
            if (kv.Length == 2 && kv[0] == key)
                return Uri.UnescapeDataString(kv[1].Replace("+", " "));
        }
        return null;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _listener = null;
    }
}
