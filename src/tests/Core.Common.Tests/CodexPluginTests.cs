using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Core.Common.Tools;
using Core.Common.Tools.Codex;
using Xunit;

namespace Core.Common.Tests;

public class CodexPluginTests
{
    [Fact]
    public void ToolPluginRegistry_DeclaresAccountManagementForCodexCursorDevinWindsurf_WithoutChangingDefaults()
    {
        foreach (var id in new[] { ToolPluginRegistry.CodexId, ToolPluginRegistry.CursorId, ToolPluginRegistry.DevinId, ToolPluginRegistry.WindsurfId })
        {
            var manifest = ToolPluginRegistry.FindBuiltin(id);
            Assert.NotNull(manifest);
            Assert.True(manifest!.HasCapability(ToolCapabilities.AccountManagement), $"{id} 应声明 AccountManagement 能力");
            Assert.False(manifest.DefaultInstalled, $"{id} 应保持默认不安装（按需添加）");
        }
    }

    [Fact]
    public void CodexImportParser_ParsesCpaSingleArrayConcatenatedAndOfficialAuthJson()
    {
        var jwtAlice = BuildFakeJwt(new JsonObject
        {
            ["email"] = "alice@openai-test.dev",
            ["name"] = "Alice",
            ["exp"] = DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds(),
            ["https://api.openai.com/auth"] = new JsonObject
            {
                ["chatgpt_plan_type"] = "pro",
                ["chatgpt_account_id"] = "acc-alice-001",
                ["organizations"] = new JsonArray
                {
                    new JsonObject { ["title"] = "Alice Studio", ["is_default"] = true },
                },
            },
        });

        var jwtBob = BuildFakeJwt(new JsonObject
        {
            ["email"] = "bob@openai-test.dev",
            ["https://api.openai.com/auth"] = new JsonObject
            {
                ["chatgpt_plan_type"] = "plus",
                ["chatgpt_account_id"] = "acc-bob-002",
            },
        });

        // 1. CPA 扁平单对象 + 连续拼接第二个官方 auth.json 对象
        string combined = $$"""
            {
              "type": "codex",
              "email": "alice@openai-test.dev",
              "account_id": "acc-alice-001",
              "plan_type": "pro",
              "id_token": "{{jwtAlice}}",
              "access_token": "at-alice",
              "refresh_token": "rt-alice",
              "last_refresh": "2026-12-01T10:00:00Z"
            }
            {
              "auth_mode": "chatgpt",
              "OPENAI_API_KEY": null,
              "tokens": {
                "id_token": "{{jwtBob}}",
                "access_token": "at-bob",
                "refresh_token": "rt-bob",
                "account_id": "acc-bob-002"
              },
              "last_refresh": "2026-12-02T12:00:00Z"
            }
            """;

        var entries = CodexAccountImportParser.ParseEntries(combined);
        Assert.Equal(2, entries.Count);

        var alice = Assert.Single(entries, e => e.Email == "alice@openai-test.dev");
        Assert.Equal("PRO", alice.PlanType);
        Assert.Equal("acc-alice-001", alice.AccountId);
        Assert.Equal("Alice Studio", alice.OrganizationName);
        Assert.Equal("rt-alice", alice.RefreshToken);

        var bob = Assert.Single(entries, e => e.Email == "bob@openai-test.dev");
        Assert.Equal("PLUS", bob.PlanType);
        Assert.Equal("acc-bob-002", bob.AccountId);
        Assert.Equal("rt-bob", bob.RefreshToken);

        // 2. 跳过显式标记为非 Codex 的 CPA JSON（如 claude）
        var ignored = CodexAccountImportParser.ParseEntries("""
            { "type": "claude", "access_token": "at-claude", "refresh_token": "rt-claude" }
            """);
        Assert.Empty(ignored);
    }

    [Fact]
    public void CodexPluginService_MultiAccountSwitch_PreservesLoginOwnerIdAndConfigToml_AndIsolatesInstallationId()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "codex");
        var codexDir = Path.Combine(tmp, ".codex");
        Directory.CreateDirectory(codexDir);
        try
        {
            var svc = new CodexPluginService(toolDir, codexDir);

            // 预置用户已精心配置好的 config.toml（包含自定义 model_provider，绝不允许切号篡改）
            const string originalConfigToml = """
                model = "gpt-6.1-sol"
                model_provider = "aitool"

                [model_providers.aitool]
                base_url = "https://cliproxyapi.example.com/v1"
                env_key = "AITOOL_API_KEY"
                wire_api = "responses"
                """;
            File.WriteAllText(svc.CodexConfigTomlPath, originalConfigToml, Encoding.UTF8);

            // 预置本机原有官方 auth.json（带本机 login_owner_id）与 installation_id
            string origInstallId = "11111111-2222-3333-4444-555555555555";
            File.WriteAllText(svc.CodexInstallationIdPath, origInstallId);
            var jwtAlice = BuildFakeJwt(new JsonObject
            {
                ["email"] = "alice@example.com",
                ["https://api.openai.com/auth"] = new JsonObject
                {
                    ["chatgpt_plan_type"] = "team",
                    ["chatgpt_account_id"] = "acc-alice",
                },
            });
            File.WriteAllText(svc.CodexAuthPath, $$"""
                {
                  "auth_mode": "chatgpt",
                  "OPENAI_API_KEY": null,
                  "tokens": {
                    "id_token": "{{jwtAlice}}",
                    "access_token": "at-alice",
                    "refresh_token": "rt-alice",
                    "login_owner_id": "local-owner-keep-me",
                    "account_id": "acc-alice"
                  },
                  "last_refresh": "2026-12-01T00:00:00Z"
                }
                """);

            // 1. 只读探测：正确识别邮箱、套餐、指纹与只读 config.toml 路由摘要
            var state = svc.InspectCurrentAccountState();
            Assert.True(state.HasOfficialCredentials);
            Assert.Equal("alice@example.com", state.Email);
            Assert.Equal("TEAM", state.PlanType);
            Assert.Equal(origInstallId, state.ActiveInstallationId);
            Assert.Contains("aitool", state.ReadOnlyConfigRouteSummary);
            Assert.Contains("gpt-6.1-sol", state.ReadOnlyConfigRouteSummary);

            // 2. 捕获 Alice：首个账号继承本机 installation_id
            var (capOk, _, snapAlice) = svc.CaptureCurrentOfficialAccount("Alice");
            Assert.True(capOk);
            Assert.NotNull(snapAlice);
            Assert.Equal(origInstallId, snapAlice!.DeviceInstallationId);

            // 3. 通过 CPA JSON 导入 Bob（必须生成不同于 Alice 的 installation_id）
            var jwtBob = BuildFakeJwt(new JsonObject
            {
                ["email"] = "bob@example.com",
                ["https://api.openai.com/auth"] = new JsonObject
                {
                    ["chatgpt_plan_type"] = "plus",
                    ["chatgpt_account_id"] = "acc-bob",
                },
            });
            var (impOk, impCount, updCount, _) = svc.ImportFromJsonText($$"""
                {
                  "type": "codex",
                  "email": "bob@example.com",
                  "plan_type": "plus",
                  "account_id": "acc-bob",
                  "id_token": "{{jwtBob}}",
                  "access_token": "at-bob",
                  "refresh_token": "rt-bob"
                }
                """, defaultDedicatedProxy: "socks5://127.0.0.1:10809");
            Assert.True(impOk);
            Assert.Equal(1, impCount);
            Assert.Equal(0, updCount);

            var cfg = svc.LoadSettings();
            var snapBob = Assert.Single(cfg.OfficialAccounts, a => a.Email == "bob@example.com");
            Assert.True(CodexPluginService.IsValidInstallationId(snapBob.DeviceInstallationId));
            Assert.NotEqual(snapAlice.DeviceInstallationId, snapBob.DeviceInstallationId);
            Assert.Equal("socks5://127.0.0.1:10809", snapBob.DedicatedProxyAddress);

            // 4. 切换到 Bob：验证标准 auth.json、保留本机 login_owner_id、写入新 installation_id 且 config.toml 字节零改动
            var (swOk, _) = svc.SwitchOfficialAccount(snapBob.Id, "http://127.0.0.1:27890");
            Assert.True(swOk);

            var authAfter = JsonNode.Parse(File.ReadAllText(svc.CodexAuthPath))!.AsObject();
            Assert.Equal("chatgpt", authAfter["auth_mode"]?.GetValue<string>());
            Assert.Equal("at-bob", authAfter["tokens"]?["access_token"]?.GetValue<string>());
            Assert.Equal("rt-bob", authAfter["tokens"]?["refresh_token"]?.GetValue<string>());
            Assert.Equal("acc-bob", authAfter["tokens"]?["account_id"]?.GetValue<string>());
            Assert.Equal("local-owner-keep-me", authAfter["tokens"]?["login_owner_id"]?.GetValue<string>());
            Assert.Equal(CodexPluginService.OfficialOAuthClientId, authAfter["tokens"]?["oauth_provenance"]?["client_id"]?.GetValue<string>());
            Assert.Equal(snapBob.DeviceInstallationId, File.ReadAllText(svc.CodexInstallationIdPath).Trim());

            // 严格校验 config.toml 字节级完全未修改
            Assert.Equal(originalConfigToml, File.ReadAllText(svc.CodexConfigTomlPath, Encoding.UTF8));

            // 5. CPA 导出往返校验
            var exportedCpa = svc.ExportAsCpaJson();
            var reParsed = CodexAccountImportParser.ParseEntries(exportedCpa);
            Assert.Equal(2, reParsed.Count);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void CodexDotEnvProxyLock_PreservesCustomKeysAndRestoresCleanlyOnUninstall()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "codex");
        var codexDir = Path.Combine(tmp, ".codex");
        Directory.CreateDirectory(codexDir);
        try
        {
            var svc = new CodexPluginService(toolDir, codexDir);
            File.WriteAllText(svc.CodexEnvPath, """
                # user comment
                HTTPS_PROXY=http://127.0.0.1:7890
                AITOOL_API_KEY=sk-secret-keep-intact
                """);

            svc.SyncOfficialProxyEnv("http://127.0.0.1:27890");
            Assert.True(File.Exists(svc.ProxyEnvBackupPath));

            var lockedText = File.ReadAllText(svc.CodexEnvPath);
            Assert.Contains("AITOOL_API_KEY=sk-secret-keep-intact", lockedText);
            Assert.Contains("# user comment", lockedText);
            Assert.Contains("HTTP_PROXY=http://127.0.0.1:27890", lockedText);
            Assert.Contains("HTTPS_PROXY=http://127.0.0.1:27890", lockedText);
            Assert.DoesNotContain("127.0.0.1:7890", lockedText);

            // 卸载无痕还原：恢复原有 HTTPS_PROXY，移除托管 HTTP_PROXY，完整保留 AITOOL_API_KEY
            svc.RestoreProxyEnvForUninstall();
            Assert.False(File.Exists(svc.ProxyEnvBackupPath));

            var restoredText = File.ReadAllText(svc.CodexEnvPath);
            Assert.Contains("AITOOL_API_KEY=sk-secret-keep-intact", restoredText);
            Assert.Contains("HTTPS_PROXY=http://127.0.0.1:7890", restoredText);
            Assert.DoesNotContain("27890", restoredText);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void CodexPluginService_CorruptedBinary0x18AuthFile_NeverThrowsAndBacksUpBeforeOverwrite()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "codex");
        var codexDir = Path.Combine(tmp, ".codex");
        Directory.CreateDirectory(codexDir);
        try
        {
            var svc = new CodexPluginService(toolDir, codexDir);
            byte[] encrypted = [0x18, 0x00, 0xAB, 0xFF, 0x42];
            File.WriteAllBytes(svc.CodexAuthPath, encrypted);

            var state = svc.InspectCurrentAccountState();
            Assert.Equal("warning", state.StatusKind);
            Assert.Equal("本地配置异常", state.ModeDisplay);

            var (impOk, _, _, _) = svc.ImportFromJsonText("""
                { "type": "codex", "email": "safe@example.com", "access_token": "at-safe", "refresh_token": "rt-safe" }
                """);
            Assert.True(impOk);
            var id = svc.LoadSettings().OfficialAccounts[0].Id;

            var (swOk, _) = svc.SwitchOfficialAccount(id);
            Assert.True(swOk);
            Assert.True(File.Exists(svc.CodexAuthPath + ".corrupt.bak"));
            Assert.Equal(encrypted, File.ReadAllBytes(svc.CodexAuthPath + ".corrupt.bak"));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public async Task CodexNetworkService_RefreshOfficialTokenAsync_UpdatesTokensAndPlanFromJwt()
    {
        var newJwt = BuildFakeJwt(new JsonObject
        {
            ["email"] = "renew@example.com",
            ["https://api.openai.com/auth"] = new JsonObject
            {
                ["chatgpt_plan_type"] = "pro",
                ["chatgpt_account_id"] = "acc-renew-1",
            },
        });

        string? capturedBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                    {
                      "access_token": "at-new-999",
                      "id_token": "{{newJwt}}",
                      "refresh_token": "rt-new-888",
                      "expires_in": 3600
                    }
                    """),
            };
        });

        using var http = new HttpClient(handler);
        var snap = new CodexOfficialAccountSnapshot
        {
            Id = "cdx-1",
            Label = "renew@example.com",
            Email = "renew@example.com",
            PlanType = "PLUS",
            RefreshToken = "rt-old-111",
        };

        var res = await CodexNetworkService.RefreshOfficialTokenAsync(snap, http);
        Assert.True(res.Success);
        Assert.NotNull(res.UpdatedSnapshot);
        Assert.Equal("at-new-999", res.UpdatedSnapshot!.AccessToken);
        Assert.Equal("rt-new-888", res.UpdatedSnapshot.RefreshToken);
        Assert.Equal("PRO", res.UpdatedSnapshot.PlanType);
        Assert.Equal("acc-renew-1", res.UpdatedSnapshot.AccountId);
        Assert.Contains(CodexPluginService.OfficialOAuthClientId, capturedBody);
        Assert.Contains("rt-old-111", capturedBody);
    }

    private static string BuildFakeJwt(JsonObject payload)
    {
        static string B64Url(string text)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64Url("{\"alg\":\"none\",\"typ\":\"JWT\"}")}.{B64Url(payload.ToJsonString())}.sig";
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "agm-codex-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* ignore */ }
    }
}
