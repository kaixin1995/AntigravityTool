using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;

namespace Core.Accounts.OAuth;

/// <summary>
/// OAuth 本地环回回调服务器：随机空闲端口仅监听本机环回（127.0.0.1 + [::1]），
/// 捕获 /oauth-callback?code=..&amp;state=..，不对外暴露也不触发防火墙弹窗。
/// </summary>
public sealed class OAuthCallbackServer : IDisposable
{
    private TcpListener? _listenerV4;
    private TcpListener? _listenerV6;
    private CancellationTokenSource? _cts;

    public string? RedirectUri { get; private set; }
    public int Port { get; private set; }

    public TaskCompletionSource<(string? Code, string? State, string? Error)> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>在随机空闲端口启动仅环回监听（IPv4 127.0.0.1 + IPv6 ::1）。</summary>
    public void Start()
    {
        _listenerV4 = new TcpListener(IPAddress.Loopback, 0);
        _listenerV4.Start();
        Port = ((IPEndPoint)_listenerV4.LocalEndpoint).Port;

        // 尽力在同一端口补充监听 IPv6 环回（localhost 在 Windows 上常优先解析到 ::1）
        try
        {
            _listenerV6 = new TcpListener(IPAddress.IPv6Loopback, Port);
            _listenerV6.Start();
        }
        catch (Exception ex)
        {
            AppLog.Debug($"IPv6 环回监听不可用，降级为仅 IPv4：{ex.Message}");
            _listenerV6 = null;
        }

        RedirectUri = $"http://localhost:{Port}/oauth-callback";
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_listenerV4, _cts.Token));
        if (_listenerV6 is not null)
            _ = Task.Run(() => AcceptLoopAsync(_listenerV6, _cts.Token));
        AppLog.Info($"OAuth 回调监听已启动：{RedirectUri}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
            catch (ObjectDisposedException) { break; }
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
                if (read <= 0) return;

                var requestLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n").FirstOrDefault() ?? "";
                // GET /oauth-callback?code=...&state=... HTTP/1.1
                var parts = requestLine.Split(' ');
                var url = parts.Length >= 2 ? parts[1] : "";
                var path = url.Contains('?') ? url[..url.IndexOf('?')] : url;

                if (!string.Equals(path, "/oauth-callback", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "<h2>404</h2>", ct);
                    return;
                }

                var err = ExtractQueryValue(url, "error");
                if (!string.IsNullOrEmpty(err))
                {
                    Completion.TrySetResult((null, ExtractQueryValue(url, "state"), err));
                    await WriteResponseAsync(stream, 200, "OK", "<h2>授权已取消</h2><p>可关闭此页面并返回应用。</p>", ct);
                    return;
                }

                var code = ExtractQueryValue(url, "code");
                var state = ExtractQueryValue(url, "state");
                if (string.IsNullOrEmpty(code))
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "<h2>缺少 code 参数</h2>", ct);
                    return;
                }

                Completion.TrySetResult((code, state, null));
                await WriteResponseAsync(stream, 200, "OK",
                    "<h2>授权成功</h2><p>凭据已回传到 Antigravity Account Manager，可以关闭此页面。</p>", ct);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"OAuth 回调连接处理异常：{ex.Message}");
            }
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string reason, string html, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(
            $"<!doctype html><html><head><meta charset='utf-8'><title>Antigravity Account Manager</title></head><body style='font-family:system-ui;background:#0f1117;color:#e5e7eb;display:grid;place-items:center;height:90vh;margin:0'><div style='text-align:center'>{html}</div></body></html>");
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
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
            if (kv.Length == 2 && string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(kv[1].Replace("+", " "));
        }
        return null;
    }

    public void Dispose()
    {
        Completion.TrySetCanceled();
        try { _cts?.Cancel(); } catch { }
        try { _listenerV4?.Stop(); } catch { }
        try { _listenerV6?.Stop(); } catch { }
        _cts?.Dispose();
        _listenerV4 = null;
        _listenerV6 = null;
    }
}
