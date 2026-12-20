using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Injection;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

public class ScriptOverrideTests
{
    [Fact]
    public void ResolveBundle_falls_back_to_embedded_when_override_dir_missing_or_empty()
    {
        string missing = Path.Combine(Path.GetTempPath(), "agy-no-such-" + Guid.NewGuid().ToString("N"));
        var infoMissing = InjectionBundle.GetOverrideInfo(missing);
        Assert.False(infoMissing.IsActive);
        Assert.Equal(InjectionBundle.Version, infoMissing.EffectiveVersion);
        Assert.Empty(infoMissing.OverriddenFiles);

        string empty = TestSupport.NewTempDirectory();
        try
        {
            // 非白名单文件不会被加载
            File.WriteAllText(Path.Combine(empty, "evil.js"), "alert(1)");
            var infoEmpty = InjectionBundle.GetOverrideInfo(empty);
            Assert.False(infoEmpty.IsActive);
            Assert.Equal(InjectionBundle.Version, infoEmpty.EffectiveVersion);
            Assert.Empty(infoEmpty.OverriddenFiles);
        }
        finally { TestSupport.DeleteDirectory(empty); }
    }

    [Fact]
    public void ResolveBundle_supports_single_file_override_with_lf_normalization_and_version_bump()
    {
        string dir = TestSupport.NewTempDirectory();
        try
        {
            // 只覆盖 2 个文件，其余 9 个自动回退到内置脚本；故意写 CRLF 验证自动归一化为 LF
            string customClient = InjectionBundle.GetSource("native-client.js").Replace($"const version='{InjectionBundle.Version}';", "const version='2.99.0';").Replace("\n", "\r\n");
            string customBindings = InjectionBundle.GetSource("native-bindings.js") + "\r\n// custom-binding-marker\r\n";
            File.WriteAllText(Path.Combine(dir, "native-client.js"), customClient, Encoding.UTF8);
            File.WriteAllText(Path.Combine(dir, "native-bindings.js"), customBindings, Encoding.UTF8);

            var info = InjectionBundle.GetOverrideInfo(dir);
            Assert.True(info.IsActive);
            Assert.Equal("2.99.0", info.EffectiveVersion);
            Assert.Equal(InjectionBundle.Version, info.EmbeddedVersion);
            Assert.Equal(2, info.OverriddenFiles.Count);
            Assert.Contains("native-client.js", info.OverriddenFiles);
            Assert.Contains("native-bindings.js", info.OverriddenFiles);

            string composed = InjectionBundle.NativeSource("https://127.0.0.1:4321", ["Alpha"], "{}", "{}", dir);
            Assert.Contains("globalThis.__agyPowertools?.version!==\"2.99.0\"", composed);
            Assert.Contains("// custom-binding-marker", composed);
            Assert.DoesNotContain("\r", composed);
        }
        finally { TestSupport.DeleteDirectory(dir); }
    }

    [Fact]
    public async Task UpstreamScriptSyncer_downloads_validates_writes_and_clears_overrides()
    {
        string dir = TestSupport.NewTempDirectory();
        try
        {
            var syncer = new UpstreamScriptSyncer((req, _) =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("/releases/latest", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"tag_name":"v2.88.1","draft":false,"prerelease":false}""", Encoding.UTF8, "application/json"),
                    });
                }
                string fileName = Path.GetFileName(req.RequestUri.AbsolutePath);
                string body = InjectionBundle.GetSource(fileName)
                    .Replace($"const version='{InjectionBundle.Version}';", "const version='2.88.1';")
                    .Replace($"const version = '{InjectionBundle.Version}';", "const version = '2.88.1';");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/plain"),
                });
            });

            var result = await syncer.SyncAsync(dir);
            Assert.Equal("2.88.1", result.Version);
            Assert.Equal("v2.88.1", result.Tag);
            Assert.Equal(8, result.FileCount);
            Assert.True(File.Exists(Path.Combine(dir, "override-meta.json")));

            var info = InjectionBundle.GetOverrideInfo(dir);
            Assert.True(info.IsActive);
            Assert.Equal("2.88.1", info.EffectiveVersion);
            Assert.Equal(8, info.OverriddenFiles.Count);

            // 模拟旧版本热覆盖目录残留的已废弃文件，验证一键清除会一并清理
            File.WriteAllText(Path.Combine(dir, "native-panels.js"), "// legacy\n", Encoding.UTF8);
            int cleared = UpstreamScriptSyncer.ClearOverrides(dir);
            Assert.Equal(10, cleared); // 8 scripts + 1 legacy deprecated + override-meta.json
            Assert.False(File.Exists(Path.Combine(dir, "native-panels.js")));
            Assert.False(InjectionBundle.GetOverrideInfo(dir).IsActive);
        }
        finally { TestSupport.DeleteDirectory(dir); }
    }

    [Fact]
    public async Task UpstreamScriptSyncer_rejects_mismatched_version_without_touching_existing_files()
    {
        string dir = TestSupport.NewTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "native-bindings.js"), "// keep-me\n", Encoding.UTF8);
            var syncer = new UpstreamScriptSyncer((req, _) =>
            {
                string fileName = Path.GetFileName(req.RequestUri!.AbsolutePath);
                string body = InjectionBundle.GetSource(fileName);
                if (fileName == "native-ui.js")
                    body = body.Replace($"const version = '{InjectionBundle.Version}';", "const version = '9.9.9';");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "text/plain"),
                });
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() => syncer.SyncAsync(dir, tag: "v9.9.9"));
            Assert.Equal("// keep-me\n", File.ReadAllText(Path.Combine(dir, "native-bindings.js")));
        }
        finally { TestSupport.DeleteDirectory(dir); }
    }

    [Fact]
    public async Task GetUsageSummaryAsync_handles_repeated_calls_cleanly_without_cache_parent_collision()
    {
        string dir = TestSupport.NewTempDirectory();
        string appData = TestSupport.NewTempDirectory();
        try
        {
            var settings = new InMemoryEnhancementSettingsStore();
            var dispatcher = new EnhancementRpcDispatcher(new EnhancementRpcOptions
            {
                Settings = settings,
                DataDirectory = dir,
                AntigravityDataDirectory = appData,
                KnownAccountCount = () => 2,
            });
            dispatcher.Quota.RecordAccount("alice@example.com", 1000, knownAccountCount: 2);
            dispatcher.Quota.RecordAccount("bob@example.com", 2000, knownAccountCount: 2);

            // 连调三次（含 force=true 重建缓存），确保不触发 JsonNode 父节点冲突
            var s1 = await dispatcher.GetUsageSummaryAsync("all", null, force: false);
            var s2 = await dispatcher.GetUsageSummaryAsync("7d", "alice@example.com", force: true);
            var s3 = await dispatcher.GetUsageSummaryAsync("today", null, force: true);

            Assert.Equal(0, s1.TotalRequests);
            Assert.Equal(0, s2.TotalRequests);
            Assert.Equal(0, s3.TotalRequests);
            Assert.Equal(["bob@example.com", "alice@example.com"], s1.AccountEmails);
        }
        finally
        {
            TestSupport.DeleteDirectory(dir);
            TestSupport.DeleteDirectory(appData);
        }
    }
}
