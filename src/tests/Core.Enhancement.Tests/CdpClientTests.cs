using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Core.Enhancement.Cdp;

namespace Core.Enhancement.Tests;

/// <summary>用本机真实 WebSocket 验证调试协议连接：请求应答、超时、事件、断开。</summary>
public class CdpClientTests
{
    private sealed class WsServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private WebSocket? _socket;
        private Task _receiveLoop = Task.CompletedTask;

        /// <summary>让外层测试类在连接建立后接管套接字（C# 的外部类访问不到嵌套类的私有成员）。</summary>
        public WebSocket? Socket { get => _socket; set => _socket = value; }

        public Task ReceiveLoop { set => _receiveLoop = value; }

        public WsServer(int port)
        {
            Port = port;
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
        }

        public int Port { get; }

        public string Url => $"ws://localhost:{Port}/devtools/page/1";

        /// <summary>处理一条调用并返回完整的应答 JSON；返回 null 表示不应答。</summary>
        public Func<JsonElement, string?>? OnRequest { get; set; }

        public static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public async Task<WebSocket> AcceptAsync()
        {
            var context = await _listener.GetContextAsync();
            return (await context.AcceptWebSocketAsync(null)).WebSocket;
        }

        public async Task PushAsync(string json)
        {
            await _sendGate.WaitAsync(_cts.Token);
            try
            {
                await _socket!.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, _cts.Token);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _socket!.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", _cts.Token);
        }

        public async Task ReceiveLoopAsync()
        {
            var buffer = new byte[65536];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult frame;
                    do
                    {
                        frame = await _socket!.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                        if (frame.MessageType == WebSocketMessageType.Close) return;
                        message.Write(buffer, 0, frame.Count);
                    } while (!frame.EndOfMessage);

                    JsonElement request;
                    try
                    {
                        request = JsonDocument.Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)).RootElement;
                    }
                    catch (JsonException)
                    {
                        continue;
                    }
                    string? response;
                    try
                    {
                        response = OnRequest?.Invoke(request);
                    }
                    catch (Exception exception)
                    {
                        // 测试里的应答函数出错时，把错误回给客户端，让测试直接失败而不是等到超时
                        response = JsonSerializer.Serialize(new
                        {
                            id = request.TryGetProperty("id", out var failedId) ? failedId.Clone() : JsonSerializer.SerializeToElement(0),
                            error = new { message = exception.ToString() },
                        });
                    }
                    if (response is not null) await PushAsync(response);
                }
            }
            catch (OperationCanceledException)
            {
                // 测试结束时主动关闭
            }
            catch (WebSocketException)
            {
                // 对端断开
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _socket?.Abort();
            _listener.Close();
            await _receiveLoop;
        }
    }

    private static async Task<(WsServer Server, CdpClient Client)> ConnectAsync(Func<JsonElement, string?> respond)
    {
        var server = new WsServer(WsServer.FreePort());
        Task<WebSocket> accepted = server.AcceptAsync();
        var client = await CdpClient.ConnectAsync(server.Url);
        server.Socket = await accepted;
        server.ReceiveLoop = server.ReceiveLoopAsync();
        server.OnRequest = respond;
        return (server, client);
    }

    private static string Reply(JsonElement request, string resultJson) =>
        $$$"""{"id":{{{request.GetProperty("id").GetInt32()}}},"result":{{{resultJson}}}}""";

    [Fact]
    public async Task Round_trips_calls_and_deserializes_parameters()
    {
        var (server, client) = await ConnectAsync(request => request.GetProperty("method").GetString() == "Runtime.evaluate"
            ? Reply(request, """{"result":{"type":"object","value":{"echo":true}}}""")
            : Reply(request, """{"frameTree":{"frame":{"id":"f1"}}}"""));
        await using var _ = client;
        await using var __ = server;

        var tree = await client.SendAsync("Page.getFrameTree");
        Assert.Equal("f1", tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString());

        var evaluated = await client.EvaluateAsync("1+1", returnByValue: true, contextId: 9);
        Assert.Null(evaluated.ExceptionText);
        Assert.True(evaluated.Value!.Value.GetProperty("echo").GetBoolean());
    }

    [Fact]
    public async Task Protocol_errors_become_CdpException()
    {
        var (server, client) = await ConnectAsync(request => $$$"""{"id":{{{request.GetProperty("id").GetInt32()}}},"error":{"code":-32601,"message":"Method not found"}}""");
        await using var _ = client;
        await using var __ = server;

        var error = await Assert.ThrowsAsync<CdpException>(() => client.SendAsync("No.SuchMethod"));
        Assert.Equal("Method not found", error.Message);
    }

    [Fact]
    public async Task Calls_time_out_when_the_page_never_answers()
    {
        var (server, client) = await ConnectAsync(_ => null);
        await using var _ = client;
        await using var __ = server;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<CdpException>(() => client.SendAsync("Page.getFrameTree"));
        Assert.Equal("Page.getFrameTree 超时", error.Message);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromSeconds(4.5) && stopwatch.Elapsed < TimeSpan.FromSeconds(8));
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Events_without_an_id_are_delivered_to_listeners()
    {
        var (server, client) = await ConnectAsync(request => Reply(request, "{}"));
        await using var _ = client;
        await using var __ = server;

        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EventReceived += message => received.TrySetResult(message);
        await server.PushAsync("""{"method":"Runtime.bindingCalled","params":{"name":"__agyPowertoolsHost","payload":"{}"}}""");
        await client.SendAsync("Runtime.enable");

        JsonElement message = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Runtime.bindingCalled", message.GetProperty("method").GetString());
    }

    [Fact]
    public async Task Server_close_fails_pending_calls_and_raises_Closed()
    {
        var (server, client) = await ConnectAsync(_ => null);
        await using var _ = client;
        await using var __ = server;

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Closed += () => closed.TrySetResult();
        Task pending = client.SendAsync("Runtime.evaluate", new { expression = "1" });
        await Task.Delay(100);
        await server.CloseAsync();

        var error = await Assert.ThrowsAsync<CdpException>(() => pending);
        Assert.Equal("调试接口已断开", error.Message);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(client.IsConnected);
        var afterClose = await Assert.ThrowsAsync<CdpException>(() => client.SendAsync("Page.enable"));
        Assert.Equal("调试接口已断开", afterClose.Message);
    }

    [Fact]
    public async Task Large_payloads_round_trip()
    {
        const int size = 1_200_000;
        var (server, client) = await ConnectAsync(request => request.GetProperty("method").GetString() == "Runtime.evaluate"
            ? Reply(request, """{"result":{"type":"number","value":""" + request.GetProperty("params").GetProperty("expression").GetString()!.Length + "}}")
            : Reply(request, "{}"));
        await using var _ = client;
        await using var __ = server;

        var result = await client.EvaluateAsync("/*" + new string('x', size) + "*/1", returnByValue: true);
        // "/*" + 120 万个字符 + "*/1"
        Assert.Equal(size + 5, result.Value!.Value.GetInt32());
    }

    [Fact]
    public async Task Connect_failure_reports_an_unavailable_interface()
    {
        // 这台机器上连接没人监听的回环端口要 2 秒多才失败（不是立即被拒），localhost 又会解析出两个地址，
        // 所以表现为连接超时或不可用都有可能；两种提示都算正确地报告了"连不上"。
        var error = await Assert.ThrowsAsync<CdpException>(() =>
            CdpClient.ConnectAsync($"ws://localhost:{WsServer.FreePort()}/devtools/page/1"));
        Assert.Contains(error.Message, new[] { "调试接口不可用", "调试接口连接超时" });
    }

    [Fact]
    public async Task Evaluate_surfaces_page_exceptions()
    {
        var (server, client) = await ConnectAsync(request => Reply(request,
            "{\"result\":{\"type\":\"object\",\"value\":null},\"exceptionDetails\":{\"text\":\"Uncaught\",\"exception\":{\"description\":\"TypeError: x is undefined\"}}}"));
        await using var _ = client;
        await using var __ = server;

        var result = await client.EvaluateAsync("throwsSomething()");
        Assert.Null(result.Value);
        Assert.Equal("TypeError: x is undefined", result.ExceptionText);
    }
}
