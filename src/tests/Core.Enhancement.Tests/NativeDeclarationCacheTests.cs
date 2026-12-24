using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Injection;

namespace Core.Enhancement.Tests;

public class NativeDeclarationCacheTests
{
    private static NativeDeclarationCache.FetchDelegate Request(
        Func<IReadOnlyDictionary<string, string>, BundleResponse> respond, Action<IReadOnlyDictionary<string, string>>? observe = null) =>
        (_, headers, _) =>
        {
            observe?.Invoke(headers);
            return Task.FromResult(respond(headers));
        };

    [Fact]
    public void DeclaredNativeNames_keeps_first_occurrence_order_and_dedupes()
    {
        // 与上游正则完全一致：匹配 var/const/let、紧跟逗号/分号的赋值目标，以及 function / function* 声明
        Assert.Equal(
            new[] { "Alpha", "Beta", "Gamma", "Delta", "f", "gen", "after" },
            NativeDeclarationCache.DeclaredNativeNames("var Alpha=1;const Beta=2,Gamma=3;let Delta=4;function f(){return 1}function* gen(){yield 1}Alpha=5,after;after=1;"));
        Assert.Empty(NativeDeclarationCache.DeclaredNativeNames("no declarations here"));
    }

    [Fact]
    public async Task Cache_rejects_legacy_format_1_records_and_rewrites_format_2()
    {
        string directory = TestSupport.NewTempDirectory();
        int parses = 0;
        try
        {
            string key = NativeDeclarationCache.Hash("win32:2.39.0");
            string legacyNamesJson = "[\"LegacyOnly\"]";
            var legacyRecord = new JsonObject
            {
                ["format"] = 1,
                ["version"] = "2.39.0",
                ["sourceHash"] = NativeDeclarationCache.Hash("function FnDecl(){}"),
                ["names"] = new JsonArray("LegacyOnly"),
                ["namesHash"] = NativeDeclarationCache.Hash(legacyNamesJson),
                ["etag"] = "\"v1\"",
            };
            File.WriteAllText(Path.Combine(directory, key + ".json"), legacyRecord.ToJsonString());

            var request = Request(headers =>
            {
                Assert.False(headers.ContainsKey("If-None-Match"));
                return new BundleResponse(200, "function FnDecl(){}", "\"v2\"", null);
            });
            List<string> Parse(string text)
            {
                parses++;
                return NativeDeclarationCache.DeclaredNativeNames(text);
            }

            var discover = new NativeDeclarationCache(directory, request, parse: Parse);
            Assert.Equal(["FnDecl"], await discover.DiscoverAsync("https://127.0.0.1:1", "2.39.0"));
            Assert.Equal(1, parses);

            var persisted = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, key + ".json")))!.AsObject();
            Assert.Equal(2, persisted["format"]!.GetValue<int>());
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    // 对应上游 "component cache reuses validated names across reconnects and processes, but refreshes changed builds"
    [Fact]
    public async Task Cache_reuses_names_across_instances_and_refreshes_changed_builds()
    {
        string directory = TestSupport.NewTempDirectory();
        int parses = 0;
        string source = "var Alpha=1;", etag = "\"a\"";
        var calls = new List<IReadOnlyDictionary<string, string>>();
        try
        {
            var request = Request(headers => headers.TryGetValue("If-None-Match", out var tag) && tag == etag
                ? new BundleResponse(304, "", etag, null)
                : new BundleResponse(200, source, etag, null), calls.Add);
            List<string> Parse(string text)
            {
                parses++;
                return NativeDeclarationCache.DeclaredNativeNames(text);
            }

            var discover = new NativeDeclarationCache(directory, request, parse: Parse);
            Assert.Equal(["Alpha"], await discover.DiscoverAsync("https://127.0.0.1:1", "2.32.1"));
            Assert.Equal(["Alpha"], await discover.DiscoverAsync("https://127.0.0.1:2", "2.32.1"));
            Assert.Equal(1, parses);

            var next = new NativeDeclarationCache(directory, request, parse: Parse);
            Assert.Equal(["Alpha"], await next.DiscoverAsync("https://127.0.0.1:3", "2.32.1"));
            Assert.Equal(1, parses);
            Assert.Equal(etag, calls[^1]["If-None-Match"]);

            source = "const Beta=2;";
            etag = "\"b\"";
            Assert.Equal(["Beta"], await next.DiscoverAsync("https://127.0.0.1:3", "2.32.1"));
            Assert.Equal(2, parses);

            // 换了客户端版本：缓存键不同，且没有可用的校验头，于是带着空请求头重新读取
            Assert.Equal(["Beta"], await next.DiscoverAsync("https://127.0.0.1:3", "2.33.0"));
            Assert.Equal(3, parses);
            Assert.Empty(calls[^1]);

            await next.DiscoverAsync("https://127.0.0.1:3", "2.33.0", force: true);
            Assert.Equal(4, parses);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    // 对应上游 "component cache checks source hashes without validators and rejects corrupt stored names"
    [Fact]
    public async Task Cache_compares_source_hash_and_rejects_corrupt_stored_names()
    {
        string directory = TestSupport.NewTempDirectory();
        int parses = 0, requests = 0;
        try
        {
            var request = Request(_ =>
            {
                requests++;
                return new BundleResponse(200, "let Current=1;", null, null);
            });
            List<string> Parse(string text)
            {
                parses++;
                return NativeDeclarationCache.DeclaredNativeNames(text);
            }

            var discover = new NativeDeclarationCache(directory, request, parse: Parse);
            await discover.DiscoverAsync("https://127.0.0.1:1", "2.32.1");
            await discover.DiscoverAsync("https://127.0.0.1:1", "2.32.1");
            Assert.Equal(2, requests);
            Assert.Equal(1, parses);

            string file = Directory.GetFiles(directory, "*.json").Single();
            var record = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            record["names"] = new JsonArray("Wrong");
            File.WriteAllText(file, record.ToJsonString());

            Assert.Equal(["Current"], await new NativeDeclarationCache(directory, request, parse: Parse).DiscoverAsync("https://127.0.0.1:1", "2.32.1"));
            Assert.Equal(2, parses);

            var broken = new NativeDeclarationCache(directory, (_, _, _) => throw new InvalidOperationException("offline"));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => broken.DiscoverAsync("https://127.0.0.1:1", "2.32.1"));
            Assert.Equal("offline", error.Message);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    // 对应上游 "concurrent component discovery shares one download and storage failure does not block startup"
    [Fact]
    public async Task Concurrent_discovery_shares_one_download_and_storage_failure_is_tolerated()
    {
        string directory = TestSupport.NewTempDirectory();
        string fileAsDirectory = Path.Combine(directory, "file");
        await File.WriteAllTextAsync(fileAsDirectory, "not a directory");
        int requests = 0;
        try
        {
            var discover = new NativeDeclarationCache(fileAsDirectory, async (_, _, _) =>
            {
                requests++;
                await Task.Delay(20);
                return new BundleResponse(200, "var Ready=1;", null, null);
            });
            var values = await Task.WhenAll(
                discover.DiscoverAsync("https://127.0.0.1:1", "2.32.1"),
                discover.DiscoverAsync("https://127.0.0.1:1", "2.32.1"));
            Assert.Equal(1, requests);
            Assert.Equal(new[] { "Ready" }, values[0]);
            Assert.Equal(new[] { "Ready" }, values[1]);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public async Task Falls_back_to_page_fetch_when_direct_request_fails()
    {
        string directory = TestSupport.NewTempDirectory();
        int fallbackCalls = 0;
        try
        {
            var discover = new NativeDeclarationCache(directory, (_, _, _) => throw new IOException("connect ECONNREFUSED"));
            var names = await discover.DiscoverAsync("https://127.0.0.1:45678", "2.33.0", fallbackFetch: (_, _, _) =>
            {
                fallbackCalls++;
                return Task.FromResult(new BundleResponse(200, "const PageBound=1;", null, null));
            });
            Assert.Equal(1, fallbackCalls);
            Assert.Equal(["PageBound"], names);
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://example.com")]
    [InlineData("http://192.168.1.2:44300")]
    [InlineData("ws://127.0.0.1:1")]
    public async Task ReadLocalBundle_refuses_non_loopback_or_unsupported_schemes(string origin)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeDeclarationCache.ReadLocalBundleAsync(origin, new Dictionary<string, string>()));
    }

    [Fact]
    public async Task ReadLocalBundle_reads_from_loopback_http_origin()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = client.GetStream();
            var buf = new byte[4096];
            var received = new StringBuilder();
            while (received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
            {
                int n = await stream.ReadAsync(buf);
                if (n <= 0) break;
                received.Append(Encoding.ASCII.GetString(buf, 0, n));
            }

            const string body = "function HttpMainBundle(){}";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string responseHeader =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/javascript; charset=utf-8\r\n" +
                "ETag: \"v240\"\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(responseHeader);
            await stream.WriteAsync(headerBytes);
            await stream.WriteAsync(bodyBytes);
            await stream.FlushAsync();
        });

        try
        {
            BundleResponse result = await NativeDeclarationCache.ReadLocalBundleAsync(
                $"http://127.0.0.1:{port}", new Dictionary<string, string>());
            Assert.Equal(200, result.Status);
            Assert.Equal("\"v240\"", result.Etag);
            Assert.Equal("function HttpMainBundle(){}", result.Source);
        }
        finally
        {
            listener.Stop();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
