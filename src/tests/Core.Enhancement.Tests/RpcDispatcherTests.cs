using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Injection;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Tests;

/// <summary>
/// 用人工构造的会话数据逐个验证页面会发出的调用。重点检查回复的"形状"：
/// 页面遇到形状不对的回复会渲染出错，宿主随后每 4 秒重注入一次，所以数组必须是数组、对象必须是对象。
/// </summary>
public class RpcDispatcherTests : IDisposable
{
    private static readonly double FixedNow = ConversationFixture.Now.ToUnixTimeMilliseconds();
    private readonly string _root = TestSupport.NewTempDirectory();
    private readonly string _appData;
    private readonly string _data;
    private readonly InMemoryEnhancementSettingsStore _settings = new();
    private readonly EnhancementRpcDispatcher _rpc;
    private Func<HttpRequestMessage, HttpResponseMessage>? _respond;

    public RpcDispatcherTests()
    {
        _appData = Path.Combine(_root, "antigravity");
        _data = Path.Combine(_root, "enhancement");
        ConversationFixture.Create(_appData);
        _rpc = new EnhancementRpcDispatcher(Options(() => FixedNow));
    }

    public void Dispose() => TestSupport.DeleteDirectory(_root);

    /// <summary>与本类共用的分发器配置；时钟可替换，用来模拟"看板缓存已过期"。</summary>
    private EnhancementRpcOptions Options(Func<double> now) => new()
    {
        Settings = _settings,
        AntigravityDataDirectory = _appData,
        DataDirectory = _data,
        // 只有 1 个已知账号时，账号时间线从 0 起算，历史请求都算在当前账号头上
        KnownAccountCount = () => 1,
        Now = now,
        SendHttp = (request, _) => Task.FromResult(_respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound)),
    };

    private static JsonElement Call(string method, params (string Name, string Json)[] fields)
    {
        var request = new JsonObject { ["id"] = 1, ["method"] = method };
        foreach (var (name, json) in fields) request[name] = JsonNode.Parse(json);
        return JsonSerializer.SerializeToElement(request);
    }

    private Task<JsonObject?> Handle(string method, params (string Name, string Json)[] fields) => _rpc.HandleAsync(Call(method, fields), CancellationToken.None);

    /// <summary>页面渲染所依赖的硬性形状：这些字段必须是数组或对象。</summary>
    private static void AssertPageSafeState(JsonObject state)
    {
        Assert.IsType<JsonArray>(state["requests"]);
        Assert.IsType<JsonArray>(state["errors"]);
        Assert.IsType<JsonArray>(state["turns"]);
        Assert.IsType<JsonObject>(state["telemetry"]);
        Assert.IsType<JsonObject>(state["progress"]);
        Assert.IsType<JsonObject>(state["contextWindow"]);
        Assert.IsType<JsonArray>(state["contextWindow"]!["categories"]);
        Assert.IsType<JsonArray>(state["contextWindow"]!["models"]);
        Assert.IsType<JsonArray>(state["progress"]!["tasks"]);
        Assert.IsType<JsonArray>(state["progress"]!["recentActivity"]);
        foreach (var turn in state["turns"]!.AsArray())
        {
            Assert.IsType<JsonArray>(turn!["toolCalls"]);
            Assert.IsType<JsonArray>(turn["toolGroups"]);
        }
        Assert.Equal(45, state["settings"]!.AsObject().Count);
    }

    [Fact]
    public async Task State_for_a_real_conversation_carries_everything_the_ring_and_speed_panel_need()
    {
        JsonObject state = (await Handle("state", ("conversationId", "\"conv-1\""), ("execution", "{}")))!;

        Assert.Equal("conv-1", state["conversationId"]!.GetValue<string>());
        Assert.Equal(3, state["requests"]!.AsArray().Count);
        JsonObject telemetry = (JsonObject)state["telemetry"]!;
        Assert.Equal(3, D(telemetry["requestCount"]));
        Assert.Equal(2, D(telemetry["errorCount"]));
        Assert.Equal(2, D(telemetry["turnCount"]));
        Assert.Equal(3300, D(telemetry["inputTokens"]));
        Assert.Equal(6300, D(telemetry["cacheReadTokens"]));
        Assert.Equal(250, D(telemetry["outputTokens"]));
        Assert.NotNull(telemetry["tps"]);
        Assert.Equal(1, D(telemetry["toolCount"]));
        JsonObject context = (JsonObject)state["contextWindow"]!;
        Assert.Equal(3400, D(context["usedTokens"]));
        Assert.Equal(1_000_000, D(context["maxTokens"]));
        Assert.Equal("provider-usage", context["source"]!.GetValue<string>());
        Assert.Contains(context["categories"]!.AsArray(), category => category!["key"]!.GetValue<string>() == "skills");
        Assert.Equal("Gemini 4 Hydrogen Medium", state["modelName"]!.GetValue<string>());
        Assert.True(D(state["costUsd"]) > 0);
        JsonObject firstTurn = (JsonObject)state["turns"]![0]!;
        Assert.Equal("complete", firstTurn["status"]!.GetValue<string>());
        Assert.Equal("帮我写个函数 foo", firstTurn["promptTitle"]!.GetValue<string>());
        var toolCall = (JsonObject)firstTurn["toolCalls"]![0]!;
        Assert.Equal("reads", toolCall["groupKey"]!.GetValue<string>());
        Assert.Equal("a.js", toolCall["itemLabel"]!.GetValue<string>());
        Assert.Equal("D:\\proj\\a.js", toolCall["detailTitle"]!.GetValue<string>());
        Assert.Contains("file content here", toolCall["outputPreview"]!.GetValue<string>());
        JsonObject progress = (JsonObject)state["progress"]!;
        Assert.Equal(2, D(progress["total"]));
        Assert.Equal(1, D(progress["completed"]));
        Assert.Equal(50, D(progress["percent"]));
        AssertPageSafeState(state);
    }

    [Fact]
    public async Task State_for_an_unknown_conversation_is_empty_but_still_well_formed()
    {
        foreach (var id in new[] { "\"no-such-conversation\"", "\"bad id!\"", "42", "null" })
        {
            JsonObject state = (await Handle("state", ("conversationId", id)))!;
            Assert.Equal("", state["conversationId"]!.GetValue<string>());
            Assert.Empty(state["requests"]!.AsArray());
            Assert.Equal(0, D(state["costUsd"]));
            AssertPageSafeState(state);
        }
    }

    [Fact]
    public async Task Dashboard_annotates_requests_and_echoes_the_active_account()
    {
        JsonObject dashboard = (await Handle("dashboard", ("accountKey", "\" Person@Example.com \""), ("force", "true")))!;

        Assert.Equal("person@example.com", dashboard["activeAccountEmail"]!.GetValue<string>());
        Assert.False(dashboard["isRemoteSsh"]!.GetValue<bool>());
        Assert.Equal(3, D(dashboard["totalRequests"]));
        var requests = dashboard["requests"]!.AsArray();
        Assert.Equal(3, requests.Count);
        Assert.All(requests, request => Assert.True(request!["costUsd"] is JsonValue));
        Assert.Contains(requests, request => request!["status"]!.GetValue<string>() == "error");
        Assert.True(dashboard["errors"]!.AsArray().Count >= 1);
        Assert.Equal("standard", dashboard["pricing"]!["mode"]!.GetValue<string>());
        Assert.True(dashboard["pricing"]!["rates"]!.AsArray().Count >= 6);
        Assert.IsType<JsonArray>(dashboard["quotaSamples"]);
        Assert.Equal(new[] { "person@example.com" }, dashboard["accountEmails"]!.AsArray().Select(email => email!.GetValue<string>()).ToArray());
        Assert.IsType<JsonArray>(dashboard["days"]);
        Assert.True(File.Exists(Path.Combine(_data, "account-timeline.json")));
    }

    [Fact]
    public async Task Repeated_calls_give_the_same_reply_and_never_fail()
    {
        // 页面会反复调用这些接口：看板 30 秒后会重建，每次额度观测也都先用看板汇总请求。
        // 曾经的缺陷：重建时把已经带着父节点的缓存对象再挂进结果数组，抛"节点已有父节点"，
        // 于是看板和 30 秒之后的额度观测全部报错。只调用一次的测试发现不了。
        double baseMs = ConversationFixture.Base.ToUnixTimeMilliseconds();
        string groups = $$"""
            [{"displayName":"Gemini","buckets":[
              {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9,"resetTimeMs":{{baseMs + 4 * 3600 * 1000}}},
              {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.7,"resetTimeMs":{{baseMs + 72 * 3600 * 1000}}}]}]
            """;
        // 会话全文搜索默认已精简关闭，测试此 RPC 幂等路径时先显式打开
        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"sessionSearch":true}"""), out _));
        var calls = new (string Method, (string Name, string Json)[] Fields)[]
        {
            ("state", [("conversationId", "\"conv-1\"")]),
            ("subagents.stats", [("conversationIds", "[\"conv-1\"]")]),
            ("dashboard", [("force", "true")]),
            ("quota.observe", [("groups", groups), ("accountKey", "\"person@example.com\"")]),
            ("sessions.search", [("query", "\"函数\""), ("scope", "\"all\"")]),
            ("proxy.status", []),
            ("update.status", []),
            ("settings.get", []),
        };
        foreach (var (method, fields) in calls)
        {
            JsonObject first = (await Handle(method, fields))!;
            for (int repeat = 2; repeat <= 3; repeat++)
            {
                JsonObject again = (await Handle(method, fields))!;
                Assert.False(again.ContainsKey("error"), $"{method} 第 {repeat} 次调用出错：{again["error"]}");
                Assert.Equal(first.ToJsonString(), again.ToJsonString());
            }
        }

        // 看板直接连着生成两次也要一致
        var dashboard = new UsageDashboard(new ConversationDatabaseReader(), () => FixedNow);
        string built = dashboard.Build(_appData, force: true).ToJsonString();
        Assert.Equal(built, dashboard.Build(_appData, force: true).ToJsonString());

        // 不带强制刷新、但看板缓存已过期（30 秒）的重建路径：用一只会走的时钟
        double clock = FixedNow;
        var later = new EnhancementRpcDispatcher(Options(() => clock));
        int requestsBefore = (await later.HandleAsync(Call("dashboard"), CancellationToken.None))!["totalRequests"]!.GetValue<int>();
        clock += 31_000;
        JsonObject after = (await later.HandleAsync(Call("dashboard"), CancellationToken.None))!;
        Assert.Equal(requestsBefore, after["totalRequests"]!.GetValue<int>());
        JsonObject observed = (await later.HandleAsync(
            Call("quota.observe", ("groups", groups), ("accountKey", "\"person@example.com\"")), CancellationToken.None))!;
        Assert.Equal(2, observed["estimates"]!.AsArray().Count);
    }

    [Fact]
    public async Task Quota_observe_returns_estimates_per_bucket_and_persists_samples()
    {
        // 额度周期要覆盖会话里的请求时间，估算才有"本地已花掉的成本"可用
        double baseMs = ConversationFixture.Base.ToUnixTimeMilliseconds();
        string groups = $$"""
            [{"displayName":"Gemini","buckets":[
              {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9,"resetTimeMs":{{baseMs + 4 * 3600 * 1000}}},
              {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.7,"resetTimeMs":{{baseMs + 72 * 3600 * 1000}}},
              {"bucketId":"claude-5h","window":"5h","remainingFraction":1,"resetTimeMs":null}]}]
            """;
        JsonObject reply = (await Handle("quota.observe", ("groups", groups), ("accountKey", "\"person@example.com\"")))!;

        var estimates = reply["estimates"]!.AsArray();
        Assert.Equal(["gemini-5h", "gemini-weekly", "claude-5h"], estimates.Select(estimate => estimate!["bucketId"]!.GetValue<string>()).ToArray());
        JsonObject weekly = (JsonObject)estimates[1]!;
        // 3 次 Gemini 请求都落在周额度周期内，已用掉 30%：估算 = 本地成本 / 0.3
        Assert.Equal(3, D(weekly["observedRequests"]));
        Assert.True(D(weekly["estimateUsd"]) > 0);
        Assert.Equal("low", weekly["confidence"]!.GetValue<string>());
        Assert.Equal(baseMs + 72 * 3600 * 1000, D(weekly["resetTimeMs"]));
        // Claude 的额度桶：本地没有 Claude 请求，也拿不到重置时间，所以估不出来
        JsonObject claude = (JsonObject)estimates[2]!;
        Assert.Null(claude["estimateUsd"]);
        Assert.Null(claude["resetTimeMs"]);
        Assert.Equal("unknown", claude["confidence"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_data, "quota-samples.json")));
        Assert.Equal(3, _rpc.Quota.LatestEstimates("person@example.com")!.Count);
        Assert.Equal(["gemini-5h", "gemini-weekly"], _rpc.Quota.Samples("person@example.com", FixedNow).Select(sample => sample!["bucketId"]!.GetValue<string>()).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Quota_observe_rejects_malformed_groups()
    {
        var tooMany = new JsonObject { ["displayName"] = "x", ["buckets"] = new JsonArray() };
        var groups = new JsonArray(Enumerable.Range(0, 11).Select(_ => (JsonNode)tooMany.DeepClone()).ToArray());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _rpc.HandleAsync(
            JsonSerializer.SerializeToElement(new JsonObject { ["method"] = "quota.observe", ["groups"] = groups }), CancellationToken.None));
        Assert.Equal("额度数据无效", error.Message);
        Assert.Empty(_rpc.Quota.LatestEstimates("") ?? new JsonArray());
    }

    [Fact]
    public async Task Subagent_stats_returns_an_object_keyed_by_conversation_and_skips_invalid_ids()
    {
        JsonObject reply = (await Handle("subagents.stats", ("conversationIds", """["conv-1","conv-2","conv-1","bad id!","https://x"]""")))!;

        Assert.IsType<JsonObject>(reply["items"]);
        JsonObject items = (JsonObject)reply["items"]!;
        Assert.Equal(["conv-1", "conv-2"], items.Select(property => property.Key).OrderBy(key => key, StringComparer.Ordinal).ToArray());
        JsonObject main = (JsonObject)items["conv-1"]!;
        Assert.Equal("conv-1", main["conversationId"]!.GetValue<string>());
        Assert.Equal("Hydrogen", main["shortModel"]!.GetValue<string>());
        Assert.IsType<JsonArray>(main["contextWindow"]!["categories"]);
        Assert.IsType<JsonObject>(main["telemetry"]);
        Assert.True(D(main["costUsd"]) > 0);
    }

    [Fact]
    public async Task Settings_round_trip_and_notify_the_host_application()
    {
        JsonObject current = (await Handle("settings.get"))!;
        Assert.Equal(45, current.Count);

        var changed = new List<EnhancementSettings>();
        _rpc.SettingsChangedFromPage += changed.Add;
        JsonObject next = (await Handle("settings.set", ("settings", """{"language":"zh-TW","contextLimit":500000,"userBubbleColor":"#aabbcc"}""")))!;

        Assert.Equal(45, next.Count);
        Assert.Equal("zh-TW", next["language"]!.GetValue<string>());
        Assert.Equal(500000, D(next["contextLimit"]));
        Assert.Equal("#AABBCC", next["userBubbleColor"]!.GetValue<string>());
        Assert.Equal("zh-TW", _settings.Get().Language);
        Assert.Single(changed);
        AssertPageSafeState((await Handle("state", ("conversationId", "\"conv-1\"")))!);
        Assert.Equal("zh-TW", (await Handle("settings.get"))!["language"]!.GetValue<string>());
    }

    [Fact]
    public async Task Settings_set_rejects_invalid_patches_without_changing_anything()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("settings.set", ("settings", """{"nope":true}""")));
        Assert.Equal("设置选项无效", error.Message);
        var notObject = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("settings.set", ("settings", "[]")));
        Assert.Equal("设置格式无效", notObject.Message);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("settings.set"));
        Assert.Equal("设置格式无效", missing.Message);
        Assert.Equal("zh-CN", _settings.Get().Language);
    }

    [Fact]
    public async Task Sessions_search_finds_text_and_honours_the_switch()
    {
        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"sessionSearch":true}"""), out _));
        JsonObject scoped = (await Handle("sessions.search", ("query", "\"函数\""), ("scope", "\"all\"")))!;
        Assert.NotEmpty(scoped["results"]!.AsArray());
        Assert.Contains(scoped["results"]!.AsArray(), result => result!["conversationId"]!.GetValue<string>() == "conv-1");
        Assert.Equal("函数", scoped["query"]!.GetValue<string>());
        Assert.True(D(scoped["scannedConversations"]) >= 1);

        JsonObject code = (await Handle("sessions.search", ("query", "\"foo(){}\""), ("scope", "\"code\"")))!;
        Assert.Empty(code["results"]!.AsArray());
        JsonObject missing = (await Handle("sessions.search", ("query", "\"zz-nothing-matches-9911\""), ("maxResults", "5")))!;
        Assert.Empty(missing["results"]!.AsArray());

        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"sessionSearch":false}"""), out _));
        var disabled = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("sessions.search", ("query", "\"函数\"")));
        Assert.Equal("会话全文搜索功能已关闭", disabled.Message);
    }

    [Fact]
    public async Task Proxy_status_never_asks_for_a_relaunch()
    {
        JsonObject off = (await Handle("proxy.status"))!;
        Assert.False(off["mismatch"]!.GetValue<bool>());
        Assert.False(off["canRelaunch"]!.GetValue<bool>());
        Assert.Equal("disabled", off["reason"]!.GetValue<string>());

        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"proxyEnabled":true,"proxyUrl":"socks5://user:secret@127.0.0.1:1080/"}"""), out _));
        JsonObject on = (await Handle("proxy.status"))!;
        Assert.True(on["mismatch"]!.GetValue<bool>());
        Assert.False(on["canRelaunch"]!.GetValue<bool>());
        Assert.Equal("not-applied", on["reason"]!.GetValue<string>());
        Assert.Equal("socks5://user:secret@127.0.0.1:1080", on["configuredUrl"]!.GetValue<string>());
        Assert.Equal("socks5://***@127.0.0.1:1080", on["configuredDisplayUrl"]!.GetValue<string>());
    }

    [Fact]
    public async Task Proxy_test_opens_a_real_tunnel_through_a_local_http_proxy()
    {
        var seen = new List<string>();
        int port = FreePort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var buffer = new byte[4096];
            int read = await client.GetStream().ReadAsync(buffer);
            string request = Encoding.Latin1.GetString(buffer, 0, read);
            lock (seen) seen.Add(request);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));
        });
        try
        {
            JsonObject reply = (await Handle("proxy.test", ("proxyUrl", $"\"http://user:pass@127.0.0.1:{port}\"")))!;
            await server;
            Assert.True(reply["ok"]!.GetValue<bool>());
            Assert.True(reply["tunnelOk"]!.GetValue<bool>());
            Assert.Equal(200, D(reply["statusCode"]));
            Assert.Equal($"http://***@127.0.0.1:{port}", reply["url"]!.GetValue<string>());
            Assert.Equal("", reply["message"]!.GetValue<string>());
            Assert.Contains("CONNECT daily-cloudcode-pa.googleapis.com:443 HTTP/1.1", seen[0]);
            Assert.Contains("Proxy-Authorization: Basic dXNlcjpwYXNz", seen[0]);
        }
        finally
        {
            listener.Stop();
        }

        JsonObject invalid = (await Handle("proxy.test", ("proxyUrl", "\"ftp://127.0.0.1:21\"")))!;
        Assert.False(invalid["ok"]!.GetValue<bool>());
        Assert.Equal("代理地址无效，请使用 http://、https:// 或 socks5:// 开头", invalid["message"]!.GetValue<string>());

        var relaunch = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("proxy.relaunch"));
        Assert.Contains("进程代理", relaunch.Message);
    }

    [Fact]
    public async Task File_operations_verify_paths_and_block_dangerous_targets()
    {
        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"fileContextMenu":true}"""), out _));
        string documents = Path.Combine(_root, "documents");
        Directory.CreateDirectory(documents);
        string notes = Path.Combine(documents, "notes.txt");
        File.WriteAllText(notes, "hello");
        string image = Path.Combine(documents, "pixel.png");
        File.WriteAllBytes(image, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 });
        string program = Path.Combine(documents, "tool.exe");
        File.WriteAllBytes(program, new byte[] { 0x4D, 0x5A });
        string fileUri = new Uri(notes).AbsoluteUri;

        JsonObject path = (await Handle("file.path", ("uri", JsonSerializer.Serialize(fileUri))))!;
        Assert.Equal(notes, path["path"]!.GetValue<string>());

        JsonObject attach = (await Handle("file.attach", ("uri", JsonSerializer.Serialize(new Uri(image).AbsoluteUri))))!;
        Assert.Equal("media", attach["mode"]!.GetValue<string>());
        Assert.Equal("image/png", attach["mimeType"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 }), attach["base64"]!.GetValue<string>());

        JsonObject mention = (await Handle("file.attach", ("uri", JsonSerializer.Serialize(fileUri))))!;
        Assert.Equal("mention", mention["mode"]!.GetValue<string>());
        Assert.Equal("notes.txt", mention["name"]!.GetValue<string>());

        var runnable = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("file.open", ("uri", JsonSerializer.Serialize(new Uri(program).AbsoluteUri))));
        Assert.Contains("已拦截", runnable.Message);
        var remote = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("file.path", ("uri", "\"https://example.com/a.txt\"")));
        Assert.Equal("仅支持本地文件链接", remote.Message);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("file.path", ("uri", "null")));
        Assert.Equal("文件路径无效", missing.Message);

        JsonObject list = (await Handle("file.openWithList"))!;
        Assert.True(list["ok"]!.GetValue<bool>());
        Assert.Contains(list["apps"]!.AsArray(), app => app!["id"]!.GetValue<string>() == "default");
        Assert.Contains(list["apps"]!.AsArray(), app => app!["id"]!.GetValue<string>() == "explorer");

        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"fileContextMenu":false}"""), out _));
        var disabled = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("file.path", ("uri", JsonSerializer.Serialize(fileUri))));
        Assert.Equal("文件右键菜单已关闭", disabled.Message);
    }

    [Fact]
    public async Task Update_calls_report_upstream_releases_but_never_offer_to_install()
    {
        Assert.Equal("idle", (await Handle("update.status"))!["status"]!.GetValue<string>());
        var install = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("update.install", ("version", "\"9.9.9\"")));
        Assert.Contains("无法在 Antigravity 内自动安装", install.Message);

        _respond = request =>
        {
            Assert.Equal("https://api.github.com/repos/WhiteBr1ck/agy-powertools/releases/latest", request.RequestUri!.AbsoluteUri);
            Assert.Contains("antigravity-account-manager/", string.Join(",", request.Headers.UserAgent));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v99.0.0","draft":false,"prerelease":false,"body":"release notes"}"""),
            };
        };
        JsonObject available = (await Handle("update.check"))!;
        Assert.Equal("available", available["status"]!.GetValue<string>());
        Assert.Equal("99.0.0", available["version"]!.GetValue<string>());
        Assert.Equal(InjectionBundle.Version, available["currentVersion"]!.GetValue<string>());
        Assert.False(available["canInstall"]!.GetValue<bool>());
        Assert.Equal("https://github.com/WhiteBr1ck/agy-powertools/releases/tag/v99.0.0", available["releaseUrl"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(_data, "update-check.json")));

        JsonObject dismissed = (await Handle("update.dismiss", ("version", "\"v99.0.0\"")))!;
        Assert.Equal("99.0.0", dismissed["dismissedVersion"]!.GetValue<string>());

        _respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        Assert.Equal("rate-limited", (await Handle("update.autoCheck", ("clientVersion", "\"2.34.0\""), ("force", "true")))!["checkStatus"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_bundles_own_account_switching_is_retired()
    {
        const string retired = "插件自带的切号已停用，请使用 Antigravity Account Manager 切换账号";

        // 脚本的切号面板会发出的每一种调用，无论开关状态如何都拒绝
        (string Method, (string Name, string Json)[] Fields)[] switchingCalls =
        [
            ("accounts.list", []),
            ("accounts.syncActive", [("snapshot", """{"email":"a@b.c"}""")]),
            ("accounts.switch", [("accountId", "\"a\"")]),
            ("accounts.autoSwitchCandidate", [("depletedGroupKey", "\"gemini\"")]),
        ];
        foreach (var (method, fields) in switchingCalls)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle(method, fields));
            Assert.Equal(retired, error.Message);
        }

        // 页面设置里的"多账号切换"开关打不开，设置保持不变
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("settings.set", ("settings", """{"multiAccount":true}""")));
        Assert.Equal(retired, rejected.Message);
        Assert.False(_settings.Get().MultiAccount);
        var rejectedTogether = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("settings.set", ("settings", """{"speedStats":false,"multiAccount":true}""")));
        Assert.Equal(retired, rejectedTogether.Message);
        Assert.True(_settings.Get().SpeedStats);

        // 即使存储文件里写着打开（手工编辑），回给页面的也始终是关闭
        Assert.NotNull(_settings.SetPatch(TestSupport.Json("""{"multiAccount":true,"autoSwitchAccount":true}"""), out _));
        JsonObject current = (await Handle("settings.get"))!;
        Assert.False(current["multiAccount"]!.GetValue<bool>());
        Assert.False(current["autoSwitchAccount"]!.GetValue<bool>());
        Assert.Equal(45, current.Count);
        JsonObject stateSettings = (await Handle("state", ("conversationId", "\"conv-1\"")))!["settings"]!.AsObject();
        Assert.False(stateSettings["multiAccount"]!.GetValue<bool>());
        Assert.False(stateSettings["autoSwitchAccount"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unknown_methods_return_null_so_the_host_answers_unsupported()
    {
        Assert.Null(await Handle("no.suchMethod"));
        Assert.Null(await Handle("state.extra"));
    }

    [Fact]
    public void Pricing_parsers_understand_the_official_and_partner_page_formats()
    {
        // 样例取自上游 tests/analytics.test.mjs
        const string markdown = "## Gemini 4 Argon {% id=\"gemini-4-argon\" %}\n{% tab title=\"Standard\" %}\n* Input price\n* Not available\n* $2.00 through November 30, 2026.\n$4.00 starting December 1, 2026.\n---\n* Output price (including thinking tokens)\n* Not available\n* $10.00\n$20.00 starting December 1, 2026.\n---\n* Context caching price\n* Not available\n* $0.10\n$0.20 starting December 1, 2026.\n---\n{% /tab %}\n{% tab title=\"Batch\" %}\n* Input price\n* $1.00";
        JsonArray rates = Pricing.ParseOfficialPricing(markdown);

        Assert.Single(rates);
        JsonObject argon = (JsonObject)rates[0]!;
        Assert.Equal("gemini-4-argon", argon["model"]!.GetValue<string>());
        Assert.Equal("2026-12-01", argon["until"]!.GetValue<string>());
        JsonObject request = Request("Gemini 4 Argon (High)", 1_000_000, 1_000_000, 1_000_000, "2026-11-11T00:00:00Z");
        Assert.Equal(12.1, Pricing.EstimateCost(request, rates, "promo"));
        Assert.Equal(24.2, Pricing.EstimateCost(Request("Gemini 4 Argon (High)", 1_000_000, 1_000_000, 1_000_000, "2026-12-02T00:00:00Z"), rates, "promo"));
        Assert.Equal(24.2, Pricing.EstimateCost(request, rates, "standard"));
        Assert.Null(Pricing.EstimateCost(Request("unpriced-model", 1, 1, 1, null), rates, "promo"));

        JsonArray defaults = Pricing.DefaultRates();
        JsonObject neon = defaults.OfType<JsonObject>().Single(rate => rate["model"]!.GetValue<string>() == "gemini-4-neon");
        Assert.Equal((3, 15, 0.15), (D(neon["input"]), D(neon["output"]), D(neon["cache"])));
        Assert.Equal(18.15, Pricing.EstimateCost(Request("Gemini 4 Neon (XHigh)", 1_000_000, 1_000_000, 1_000_000, "2026-11-19T00:00:00Z"), defaults, "promo"));

        // 编排者按执行角色与模型名细分
        JsonObject orchestrator = Request("Orchestrator (Neon)", 1_000_000, 1_000_000, 1_000_000, "2026-11-19T00:00:00Z");
        Assert.Equal(18.15, Pricing.EstimateCost(orchestrator, defaults, "promo"));
        orchestrator["role"] = "execution";
        Assert.Equal(9.075, Pricing.EstimateCost(orchestrator, defaults, "promo"));
        JsonObject claude = Request("Orchestrator (Claude Opus 5.5)", 1_000_000, 1_000_000, 1_000_000, "2026-11-19T00:00:00Z");
        Assert.Equal(24.2, Pricing.EstimateCost(claude, defaults, "promo"));

        const string html = """
                <nav><a href="#opus">Opus 5.5</a><a href="#future">Claude Opus 6</a></nav>
                <h3 id="opus">Opus 5.5</h3>
                <table><tr><td>Input $4.00</td><td>Output $20.00</td><td>Cache Hit $0.20</td><td>5m Cache Write $5.00</td></tr></table>
                <h3>Claude Haiku 5.5</h3>
                <table><tr><td>Input $0.10</td><td>Output $0.50</td><td>Cache Hit $0.01</td><td>5m Cache Write $0.125</td></tr></table>
                <h3>Claude Opus 4.7</h3>
                <table><tr><td>Input $5.00</td><td>Output $25.00</td><td>5m Cache Write $6.25</td></tr></table>
                <h3 id="future">Claude Opus 6</h3>
                <table><tr><td>Input $6.00</td><td>Output $30.00</td><td>Cache Read $0.30</td></tr></table>
              """;
        JsonArray partner = Pricing.ParsePartnerPricing(html, "2026-11-21");
        Assert.Equal(["claude-opus-5-5", "claude-haiku-5-5", "claude-opus-6"], partner.Select(rate => rate!["model"]!.GetValue<string>()).ToArray());
        JsonObject opus = (JsonObject)partner[0]!;
        Assert.Equal((4.0, 20.0, 0.2, 5.0), (D(opus["input"]), D(opus["output"]), D(opus["cache"]), D(opus["cacheWrite"])));
        Assert.Equal(0.125, D(partner[1]!["cacheWrite"]));
        Assert.Equal(6, D(partner[2]!["input"]));
        Assert.Null(partner[2]!["cacheWrite"]);
        Assert.Empty(Pricing.ParsePartnerPricing(null));
    }

    [Fact]
    public async Task Pricing_refresh_fetches_the_official_page_and_keeps_the_old_table_on_failure()
    {
        const string markdown = "## Gemini 4 Argon {% id=\"gemini-4-argon\" %}\n{% tab title=\"Standard\" %}\n* Input price\n* $9.00\n---\n* Output price\n* $90.00\n---\n* Context caching price\n* $0.90\n---\n{% /tab %}";
        _respond = request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.Host == "aistudio.google.com" ? markdown : "<h3>Claude Sonnet 9</h3><table><tr><td>Input $1.00</td><td>Output $2.00</td><td>Cache Hit $0.10</td></tr></table>"),
        };

        JsonObject before = (await Handle("pricing.refresh"))!;
        Assert.Equal("live", before["status"]!.GetValue<string>());
        JsonObject argon = before["rates"]!.AsArray().OfType<JsonObject>().Single(rate => rate["model"]!.GetValue<string>() == "gemini-4-argon");
        Assert.Equal(9, D(argon["input"]));
        Assert.Contains(before["rates"]!.AsArray(), rate => rate!["model"]!.GetValue<string>() == "claude-sonnet-9");
        // 基准里有的模型保证仍在表里
        Assert.Contains(before["rates"]!.AsArray(), rate => rate!["model"]!.GetValue<string>() == "gemini-4-hydrogen");
        Assert.True(File.Exists(Path.Combine(_data, "pricing.json")));
        JsonObject reloaded = new PricingStore(_data, (_, _) => throw new InvalidOperationException("不应联网")).Get();
        Assert.Equal(9, ArgonInput(reloaded));

        _respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("pricing.refresh"));
        Assert.Equal("价格查询失败 (500)", error.Message);
        _respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("# nothing recognizable") };
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => Handle("pricing.refresh"));
        Assert.Equal("官方价格页面格式已变化", changed.Message);
        Assert.Equal(9, ArgonInput(new PricingStore(_data, (_, _) => throw new InvalidOperationException("不应联网")).Get()));
    }

    private static JsonObject Request(string model, double input, double cache, double output, string? timestamp) => new()
    {
        ["model"] = model,
        ["inputTokens"] = input,
        ["cacheReadTokens"] = cache,
        ["outputTokens"] = output,
        ["timestampMs"] = timestamp is null ? null : DateTimeOffset.Parse(timestamp).ToUnixTimeMilliseconds(),
    };

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>读一个数字节点（实现里整数存成长整数类型，直接 GetValue 会抛异常）。</summary>
    private static double D(JsonNode? node) => Js.Finite(node) ?? double.NaN;

    private static double ArgonInput(JsonObject pricing) =>
        D(pricing["rates"]!.AsArray().OfType<JsonObject>().Single(rate => rate["model"]!.GetValue<string>() == "gemini-4-argon")["input"]);
}
