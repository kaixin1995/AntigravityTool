using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement;
using Core.Enhancement.Cdp;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

/// <summary>
/// 把整条链路串起来测：页面发来的调用经宿主的校验与分发，交给真实的分发器和数据引擎处理，
/// 再以脚本形式回给页面。最后一步是把回复的 JSON 嵌进一段 JavaScript，
/// 这里会把那段脚本解析回来，确认页面拿到的是合法且形状正确的对象。
/// 默认用人工构造的会话数据；设置 AGY_REAL_DATA=1 时改读本机真实的 Antigravity 数据（只读）。
/// </summary>
public class FullStackTests
{
    private const string ReplyPrefix = "globalThis.__agyPowertoolsReceive?.(";
    private const string HealthPrefix = "(()=>{const p=globalThis.__agyPowertools;";

    /// <summary>模拟一个已注入脚本的页面：应答宿主的探测与健康检查，并记录回给页面的脚本。</summary>
    private sealed class PageConnection(string origin) : ICdpConnection
    {
        private bool _disposed;

        public string Endpoint { get; } = "ws://127.0.0.1:9222/devtools/page/1";
        public bool IsConnected => !_disposed;
        public event Action<JsonElement>? EventReceived;
        public event Action? Closed { add { } remove { } }

        public List<string> Expressions { get; } = new();

        public Task<JsonElement> SendAsync(string method, object? parameters = null, CancellationToken ct = default)
        {
            // 宿主回给页面的脚本走的是 Runtime.evaluate，和真正的调试接口一样要经过 EvaluateAsync
            if (method == "Runtime.evaluate" && parameters is JsonObject evaluate && evaluate["expression"] is JsonNode expression)
            {
                return EvaluateAsync(
                    expression.GetValue<string>(),
                    evaluate["awaitPromise"]?.GetValue<bool>() ?? false,
                    evaluate["returnByValue"]?.GetValue<bool>() ?? false,
                    evaluate["contextId"] is JsonNode contextId ? contextId.GetValue<long>() : null,
                    ct)
                    .ContinueWith(task => task.Result.Value ?? default, TaskContinuationOptions.ExecuteSynchronously);
            }
            if (method == "Runtime.enable")
            {
                Raise(JsonSerializer.Serialize(new
                {
                    method = "Runtime.executionContextCreated",
                    @params = new { context = new { id = 7, origin, auxData = new { isDefault = true, frameId = "main-frame" } } },
                }));
            }
            return Task.FromResult(method == "Page.getFrameTree"
                ? TestSupport.Json("""{"frameTree":{"frame":{"id":"main-frame"}}}""")
                : TestSupport.Json(method == "Page.addScriptToEvaluateOnNewDocument" ? """{"identifier":"script-1"}""" : "{}"));
        }

    public Task<EvaluateResult> EvaluateAsync(string expression, bool awaitPromise = false, bool returnByValue = false, long? contextId = null, CancellationToken ct = default)
    {
        Expressions.Add(expression);
        JsonNode? value = null;
        if (expression.StartsWith("(async()=>{const ua=", StringComparison.Ordinal))
        {
            value = new JsonObject { ["ua"] = "Mozilla/5.0 Antigravity/2.34.0 Chrome/130.0.0.0", ["isHub"] = true, ["title"] = "Antigravity" };
        }
        else if (expression.StartsWith("fetch('/main.js'", StringComparison.Ordinal))
        {
            value = new JsonObject { ["status"] = 200, ["source"] = "const Alpha=1;var Beta=React;", ["headers"] = new JsonObject() };
        }
        else if (expression.StartsWith(HealthPrefix, StringComparison.Ordinal))
        {
            value = new JsonObject
            {
                ["sameOrigin"] = true, ["present"] = true, ["healthy"] = true, ["healthyRaw"] = true, ["mounted"] = 1,
                ["conversationId"] = "", ["compatibilityError"] = "", ["pending"] = false, ["loading"] = false, ["clientVersion"] = "2.34.0",
            };
        }
        return Task.FromResult(new EvaluateResult(value is null ? default : JsonSerializer.SerializeToElement(value), null));
    }

        /// <summary>页面调用宿主。</summary>
        public void Call(long id, string method, string payload = "") => Raise(JsonSerializer.Serialize(new
        {
            method = "Runtime.bindingCalled",
            @params = new
            {
                name = "__agyPowertoolsHost",
                executionContextId = 7,
                payload = "{\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"method\":" + JsonSerializer.Serialize(method)
                          + (payload.Length > 0 ? "," + payload : "") + "}",
            },
        }));

        private void Raise(string json) => EventReceived?.Invoke(JsonDocument.Parse(json).RootElement.Clone());

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Reply(long Id, JsonObject Body);

    private static List<Reply> ParseReplies(PageConnection page) => page.Expressions
        .Where(expression => expression.StartsWith(ReplyPrefix, StringComparison.Ordinal))
        .Select(expression =>
        {
            // 形如 globalThis.__agyPowertoolsReceive?.(12,{...})
            string inner = expression[ReplyPrefix.Length..].TrimEnd();
            int comma = inner.IndexOf(',');
            return new Reply(
                long.Parse(inner[..comma], System.Globalization.CultureInfo.InvariantCulture),
                JsonNode.Parse(inner[(comma + 1)..^1])!.AsObject());
        })
        .ToList();

    [Fact]
    public async Task Page_calls_flow_through_the_host_to_the_real_dispatcher_and_back()
    {
        bool realData = Environment.GetEnvironmentVariable("AGY_REAL_DATA") == "1";
        string root = TestSupport.NewTempDirectory();
        string appData = Path.Combine(root, "antigravity");
        string data = Path.Combine(root, "enhancement");
        if (!realData) ConversationFixture.Create(appData);
        var hostLog = new List<string>();
        void CollectLog(Core.Common.Logging.AppLogEntry entry) => hostLog.Add($"[{entry.Level}] {entry.Message}");
        Core.Common.Logging.AppLog.EntryAdded += CollectLog;
        try
        {
            var settings = new JsonFileEnhancementSettingsStore(data);
            Assert.NotNull(settings.SetPatch(TestSupport.Json("""{"sessionSearch":true,"fileContextMenu":true}"""), out _));
            var rpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions
            {
                Settings = settings,
                DataDirectory = data,
                AntigravityDataDirectory = realData ? Core.Enhancement.EnhancementPaths.AntigravityDataDirectory() : appData,
                KnownAccountCount = () => 1,
                SendHttp = (_, _) => throw new InvalidOperationException("这个测试不应联网"),
            });
            var page = new PageConnection("https://127.0.0.1:44300");
            await using var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = settings,
                Rpc = rpc,
                PortFile = WritePortFile(root),
                DeclarationCacheDirectory = Path.Combine(root, "cache"),
                Connect = (_, _) => Task.FromResult<ICdpConnection>(page),
                ListTargets = (_, _) => Task.FromResult<IReadOnlyList<TargetInfo>>(
                    [new TargetInfo("page-1", "page", "Antigravity", "https://127.0.0.1:44300/", page.Endpoint)]),
            });
            await host.CheckNowAsync();
            Assert.Equal(1, page.Expressions.Count(expression => expression.StartsWith("if(location.origin===", StringComparison.Ordinal)));

            string conversationId = realData
                ? (await rpc.GetRecentSessionUsageAsync(1))[0].ConversationId
                : ConversationFixture.MainConversation;
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // 页面会发出的每一种调用
            page.Call(1, "settings.get");
            page.Call(2, "state", Body(new { conversationId, execution = new { } }));
            page.Call(3, "proxy.status");
            page.Call(4, "dashboard", Body(new { force = true }));
            page.Call(5, "subagents.stats", Body(new { conversationIds = new[] { conversationId } }));
            page.Call(6, "sessions.search", Body(new { query = "函数", scope = "all" }));
            page.Call(7, "quota.observe", Body(new
            {
                groups = new[]
                {
                    new
                    {
                        displayName = "Gemini",
                        buckets = new[] { new { bucketId = "gemini-5h", window = "5h", remainingFraction = 0.8, resetTimeMs = now + 3600_000 } },
                    },
                },
                accountKey = "full-stack@example.invalid",
            }));
            page.Call(8, "update.status");
            page.Call(9, "file.openWithList");
            page.Call(10, "proxy.relaunch");
            page.Call(11, "accounts.list");
            page.Call(12, "no.suchMethod");

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (page.Expressions.Count(expression => expression.StartsWith(ReplyPrefix, StringComparison.Ordinal)) < 12 && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            // 诊断信息：宿主发出了哪些脚本、日志里有什么
            string diagnostic = "宿主发出的脚本：\n" + string.Join("\n", page.Expressions.Select((expression, index) => $"{index}: {expression[..Math.Min(90, expression.Length)]}"))
                + "\n宿主日志：\n" + string.Join("\n", hostLog.TakeLast(15));

            // 回给页面的是一段脚本：把它解析回对象，确认页面拿到的内容合法
            List<Reply> replies;
            try
            {
                replies = ParseReplies(page);
            }
            catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
            {
                Assert.Fail("回给页面的脚本无法解析：" + error.Message + "\n" + string.Join("\n", page.Expressions.Where(expression => expression.StartsWith(ReplyPrefix, StringComparison.Ordinal)).Select(expression => expression.Length > 300 ? expression[..300] : expression)));
                return;
            }

            Assert.True(replies.Count == 12,
                $"只收到 {replies.Count} 个回复（{string.Join(",", replies.Select(reply => reply.Id).OrderBy(id => id))}），缺少："
                + string.Join(",", Enumerable.Range(1, 12).Where(id => replies.All(reply => reply.Id != id)))
                + "\n" + diagnostic);
            Assert.Equal(Enumerable.Range(1, 12).Select(id => (long)id), replies.Select(reply => reply.Id).OrderBy(id => id));
            foreach (var reply in replies.Where(reply => reply.Id is >= 1 and <= 9))
                Assert.True(reply.Body["error"] is null, $"调用 {reply.Id} 不应失败，却回了：{reply.Body["error"]}");
            Assert.Equal(45, replies.Single(reply => reply.Id == 1).Body.Count);
            JsonObject state = replies.Single(reply => reply.Id == 2).Body;
            Assert.Equal(conversationId, state["conversationId"]!.GetValue<string>());
            Assert.IsType<JsonArray>(state["contextWindow"]!["categories"]);
            Assert.IsType<JsonArray>(state["requests"]);
            Assert.IsType<JsonArray>(state["turns"]);
            Assert.IsType<JsonObject>(state["telemetry"]);
            Assert.IsType<JsonObject>(state["progress"]);
            JsonObject dashboard = replies.Single(reply => reply.Id == 4).Body;
            Assert.True(dashboard["totalRequests"]!.GetValue<int>() > 0);
            Assert.Equal("standard", dashboard["pricing"]!["mode"]!.GetValue<string>());
            Assert.IsType<JsonObject>(replies.Single(reply => reply.Id == 5).Body["items"]);
            JsonObject search = replies.Single(reply => reply.Id == 6).Body;
            Assert.Equal("函数", search["query"]!.GetValue<string>());
            Assert.NotEmpty(search["results"]!.AsArray());
            Assert.Single(replies.Single(reply => reply.Id == 7).Body["estimates"]!.AsArray());
            Assert.Equal("idle", replies.Single(reply => reply.Id == 8).Body["status"]!.GetValue<string>());
            Assert.Contains(replies.Single(reply => reply.Id == 9).Body["apps"]!.AsArray(), app => app!["id"]!.GetValue<string>() == "default");
            Assert.Equal("不支持的操作", replies.Single(reply => reply.Id == 12).Body["error"]!.GetValue<string>());
            Assert.Contains("进程代理", replies.Single(reply => reply.Id == 10).Body["error"]!.GetValue<string>());
            Assert.Equal("插件自带的切号已停用，请使用 Antigravity Account Manager 切换账号", replies.Single(reply => reply.Id == 11).Body["error"]!.GetValue<string>());
        }
        finally
        {
            Core.Common.Logging.AppLog.EntryAdded -= CollectLog;
            TestSupport.DeleteDirectory(root);
        }
    }

    private static string WritePortFile(string root)
    {
        string path = Path.Combine(root, "DevToolsActivePort");
        File.WriteAllText(path, "9222\n/devtools/browser/x\n");
        return path;
    }

    /// <summary>把参数对象序列化成 JSON 并去掉最外层的一对大括号，拼进调用里。</summary>
    private static string Body(object value)
    {
        string json = JsonSerializer.Serialize(value);
        return json[1..^1];
    }
}
