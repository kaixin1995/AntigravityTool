using System.Text.Json;

namespace Core.Enhancement.Cdp;

/// <summary>一条调试协议连接需要提供的能力；宿主只依赖这个接口，便于用脚本化连接测试。</summary>
public interface ICdpConnection
{
    string Endpoint { get; }

    bool IsConnected { get; }

    /// <summary>收到事件（没有 id 的消息）。</summary>
    event Action<JsonElement>? EventReceived;

    /// <summary>接收循环结束（连接断开）后触发。</summary>
    event Action? Closed;

    Task<JsonElement> SendAsync(string method, object? parameters = null, CancellationToken ct = default);

    Task<EvaluateResult> EvaluateAsync(
        string expression,
        bool awaitPromise = false,
        bool returnByValue = false,
        long? contextId = null,
        CancellationToken ct = default);

    ValueTask DisposeAsync();
}
