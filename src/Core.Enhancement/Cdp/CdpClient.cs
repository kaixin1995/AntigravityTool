using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Core.Enhancement.Cdp;

public sealed class CdpException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>Runtime.evaluate 的返回：Value 是脚本返回的值本身（returnByValue 时即 JSON 值，脚本返回 undefined 时为 null）；ExceptionText 是页面抛出的异常。</summary>
public sealed record EvaluateResult(JsonElement? Value, string? ExceptionText);

/// <summary>
/// 一条 Chrome 调试协议连接（移植上游 native-host.mjs 的 connectCdp）：
/// 连接超时 4s；单次调用超时 5s，Runtime.evaluate / Page.captureScreenshot 为 15s；
/// 连接断开时所有未完成的调用立即以"调试接口已断开"失败。
/// </summary>
public sealed class CdpClient : ICdpConnection
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record CdpRequest(int Id, string Method, [property: JsonPropertyName("params")] JsonNode? Parameters);

    /// <summary>
    /// 建立连接用的 HTTP 管道：调试接口只在回环地址上监听，必须直连。
    /// 默认管道会跟随系统代理，开着代理软件时本机的 WebSocket 握手可能被送进代理而失败。
    /// </summary>
    private static readonly HttpMessageInvoker DirectInvoker = new(new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
    });

    private readonly ClientWebSocket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly string _endpoint;
    private int _sequence;
    private int _closed;

    private CdpClient(ClientWebSocket socket, string endpoint)
    {
        _socket = socket;
        _endpoint = endpoint;
        ReceiveLoop = ReceiveLoopAsync();
    }

    public event Action<JsonElement>? EventReceived;

    /// <summary>接收循环结束（连接断开）后触发。</summary>
    public event Action? Closed;

    public string Endpoint => _endpoint;

    public bool IsConnected => Volatile.Read(ref _closed) == 0 && _socket.State == WebSocketState.Open;

    internal Task ReceiveLoop { get; }

    public static async Task<CdpClient> ConnectAsync(string webSocketDebuggerUrl, CancellationToken ct = default)
    {
        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(new Uri(webSocketDebuggerUrl, UriKind.Absolute), DirectInvoker, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new CdpException(timeout.IsCancellationRequested ? "调试接口连接超时" : "调试接口不可用", error);
        }

        return new CdpClient(socket, webSocketDebuggerUrl);
    }

    /// <summary>发送一条协议调用并等待结果；协议层错误或超时抛 <see cref="CdpException"/>。</summary>
    public async Task<JsonElement> SendAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        if (!IsConnected) throw new CdpException("调试接口已断开");
        int id = Interlocked.Increment(ref _sequence);
        JsonNode? parameterNode = parameters switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            JsonElement element => JsonSerializer.SerializeToNode(element, Json),
            _ => JsonSerializer.SerializeToNode(parameters, Json),
        };
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new CdpRequest(id, method, parameterNode), Json);

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeout.CancelAfter(method is "Page.captureScreenshot" or "Runtime.evaluate" or "Debugger.evaluateOnCallFrame" or "Runtime.callFunctionOn" or "Runtime.getProperties"
                ? TimeSpan.FromMilliseconds(15000)
                : TimeSpan.FromMilliseconds(5000));
        try
        {
            await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (!IsConnected) throw new CdpException("调试接口已断开");
                await _socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, endOfMessage: true, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }

            return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new CdpException($"{method} 超时");
        }
        catch (WebSocketException error)
        {
            throw new CdpException("调试接口已断开", error);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>在页面里执行一段脚本。</summary>
    public async Task<EvaluateResult> EvaluateAsync(
        string expression,
        bool awaitPromise = false,
        bool returnByValue = false,
        long? contextId = null,
        CancellationToken ct = default)
    {
        var parameters = new JsonObject
        {
            ["expression"] = expression,
            ["awaitPromise"] = awaitPromise,
            ["returnByValue"] = returnByValue,
        };
        if (contextId is long id) parameters["contextId"] = id;
        var result = await SendAsync("Runtime.evaluate", parameters, ct).ConfigureAwait(false);
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("exceptionDetails", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            string text = details.TryGetProperty("exception", out var exception) && exception.ValueKind == JsonValueKind.Object
                && exception.TryGetProperty("description", out var description) && description.ValueKind == JsonValueKind.String
                ? description.GetString() ?? ""
                : "";
            if (text.Length == 0 && details.TryGetProperty("text", out var detailText)) text = detailText.GetString() ?? "";
            return new EvaluateResult(null, text);
        }

        // 协议返回的是 {result:{type,value}}；这里只取出值本身，调用方不用再关心协议包装
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("result", out var remote) && remote.ValueKind == JsonValueKind.Object
            && remote.TryGetProperty("value", out var value))
        {
            return new EvaluateResult(value.Clone(), null);
        }
        return new EvaluateResult(null, null);
    }

    /// <summary>主动关闭连接；未完成的调用全部失败。</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _cts.Cancel();
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // 对端可能已经断开
        }

        _socket.Abort();
        try { await ReceiveLoop.ConfigureAwait(false); } catch { }
    }

    private async Task ReceiveLoopAsync()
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
                    frame = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token).ConfigureAwait(false);
                    if (frame.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // 对端可能已经断开
                        }

                        return;
                    }
                    message.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);

                if (message.Length == 0) continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                HandleMessage(text);
            }
        }
        catch (OperationCanceledException)
        {
            // 主动关闭
        }
        catch (Exception)
        {
            // 连接异常：统一在 finally 里通知未完成的调用
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            foreach (var entry in _pending.ToArray())
            {
                if (_pending.TryRemove(entry.Key, out var completion))
                    completion.TrySetException(new CdpException("调试接口已断开"));
            }
            Closed?.Invoke();
        }
    }

    private void HandleMessage(string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            JsonElement message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object) return;
            if (message.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out int id))
            {
                if (!_pending.TryRemove(id, out var completion)) return;
                if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                    && error.TryGetProperty("message", out var errorText) && errorText.ValueKind == JsonValueKind.String)
                {
                    completion.TrySetException(new CdpException(errorText.GetString() ?? "调试接口返回错误"));
                }
                else if (message.TryGetProperty("result", out var result))
                {
                    completion.TrySetResult(result.Clone());
                }
                else
                {
                    completion.TrySetResult(JsonSerializer.SerializeToElement(new { }, Json));
                }
                return;
            }

            var handlers = EventReceived;
            if (handlers is null) return;
            try
            {
                handlers(message.Clone());
            }
            catch
            {
                // 事件监听器的异常不应影响接收循环
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _cts.Dispose();
        _sendGate.Dispose();
    }
}
