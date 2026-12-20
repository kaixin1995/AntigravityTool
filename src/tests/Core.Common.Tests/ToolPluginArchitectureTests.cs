using System.Text.Json.Nodes;
using Core.Common.Config;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;
using Xunit;

namespace Core.Common.Tests;

public class ToolPluginArchitectureTests
{
    [Fact]
    public void FreshInstall_DefaultsToAntigravityOnly()
    {
        var tmp = CreateTempDir();
        try
        {
            var cfg = new AppConfig();
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            var installed = ToolPluginRegistry.GetInstalledManifests(cfg);
            Assert.Equal(
                new[] { ToolPluginRegistry.AntigravityId },
                installed.Select(m => m.Id).ToArray());

            // 仅已安装的默认核心插件落盘独立配置，未安装插件零本地残留
            Assert.True(File.Exists(store.GetToolSettingsPath(ToolPluginRegistry.AntigravityId)));
            Assert.False(File.Exists(store.GetToolSettingsPath(ToolPluginRegistry.ClaudeCodeId)));
            Assert.False(File.Exists(store.GetToolSettingsPath(ToolPluginRegistry.CodexId)));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void LegacyMigration_PreservesCodexWhenPreviouslyEnabled()
    {
        var tmp = CreateTempDir();
        try
        {
            var cfg = new AppConfig();
            cfg.Proxy.Targets.ProxyCodexCli = true;
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            Assert.True(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.AntigravityId));
            Assert.False(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.ClaudeCodeId));
            Assert.True(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.CodexId));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void LegacyMigration_PreservesClaudeCodeWhenPreviouslyConfigured()
    {
        var tmp = CreateTempDir();
        try
        {
            var cfg = new AppConfig();
            cfg.Proxy.Targets.ProxyClaudeCli = true;
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            Assert.True(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.AntigravityId));
            Assert.True(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.ClaudeCodeId));
            Assert.False(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.CodexId));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodePluginService_CorruptedBinary0x18Files_NeverThrowAndProtectOriginalFiles()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            byte[] encryptedBytes = [0x18, 0xAB, 0x00, 0x55, 0xFF];
            File.WriteAllBytes(svc.ClaudeSettingsPath, encryptedBytes);
            File.WriteAllBytes(svc.ClaudeCredentialsPath, encryptedBytes);
            File.WriteAllBytes(svc.ClaudeGlobalConfigPath, encryptedBytes);

            // 1. 只读探测与导入绝不抛出异常，且能精准提示本地配置异常
            var state = svc.InspectCurrentAccountState();
            Assert.Equal("warning", state.StatusKind);
            Assert.Equal("本地配置异常", state.ModeDisplay);
            Assert.Contains("settings.json", state.PrimaryIdentity);

            var (installed, summary) = svc.InspectClaudeStatusLineState();
            Assert.False(installed);
            Assert.Contains("无法解析", summary);

            Assert.Null(svc.ReadActiveEnvAsProfile());

            // 2. 卸载还原遇到不可解析的加密/损坏文件时直接跳过，绝不破坏原始字节
            svc.RestoreStatusLineForUninstall();
            Assert.Equal(encryptedBytes, File.ReadAllBytes(svc.ClaudeSettingsPath));

            // 3. 用户主动写入新配置前自动备份原文件为 .corrupt.bak，防止原数据丢失
            var (ok, _) = svc.ApplyProviderProfile(new ClaudeProviderProfile
            {
                Id = "relay-safe",
                Name = "安全覆盖测试",
                IsOfficialSubscription = false,
                BaseUrl = "https://relay.example.com",
                AuthToken = "sk-test-safe",
            });
            Assert.True(ok);
            Assert.True(File.Exists(svc.ClaudeSettingsPath + ".corrupt.bak"));
            Assert.Equal(encryptedBytes, File.ReadAllBytes(svc.ClaudeSettingsPath + ".corrupt.bak"));
            var written = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            Assert.Equal("https://relay.example.com", written["env"]?["ANTHROPIC_BASE_URL"]?.GetValue<string>());
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void InstallAndUninstallPlugin_IsolatesAndCleansLocalDirectory()
    {
        var tmp = CreateTempDir();
        try
        {
            var cfg = new AppConfig();
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            Assert.True(store.InstallTool(cfg, ToolPluginRegistry.CursorId));
            Assert.True(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.CursorId));
            Assert.True(store.HasLocalData(ToolPluginRegistry.CursorId));

            // 仅卸载但保留数据
            Assert.True(store.UninstallTool(cfg, ToolPluginRegistry.CursorId, deleteLocalData: false));
            Assert.False(ToolPluginRegistry.IsInstalled(cfg, ToolPluginRegistry.CursorId));
            Assert.True(store.HasLocalData(ToolPluginRegistry.CursorId));

            // 再次安装后彻底卸载并清理数据目录
            Assert.True(store.InstallTool(cfg, ToolPluginRegistry.CursorId));
            Assert.True(store.UninstallTool(cfg, ToolPluginRegistry.CursorId, deleteLocalData: true));
            Assert.False(store.HasLocalData(ToolPluginRegistry.CursorId));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void AddCustomTool_CreatesManifestWithExitProbeAndProcessMatcher()
    {
        var tmp = CreateTempDir();
        try
        {
            var cfg = new AppConfig();
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            var added = store.AddCustomTool(cfg, new CustomToolPluginConfig
            {
                Name = "MyCustomAI",
                ExecutablePath = @"C:\Tools\myai.exe",
                IsCli = true,
                ProbeDomain = "https://api.myai.dev/v1",
                ApiDomainSuffixes = new List<string> { "myai.dev" },
            });

            var installed = ToolPluginRegistry.GetInstalledManifests(cfg);
            var manifest = Assert.Single(installed, m => m.Id == added.Id);
            Assert.Equal("MyCustomAI", manifest.Name);
            Assert.NotNull(manifest.ExitProbe);
            Assert.Equal("api.myai.dev", manifest.ExitProbe!.ProbeHost);
            Assert.Contains("myai.dev", manifest.ApiDomainSuffixes);
            Assert.Single(manifest.ProcessMatchers);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeStatusLine_BackupsAndRestoresOriginalSettingsCleanly()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, "claude-user");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var settingsPath = Path.Combine(claudeDir, "settings.json");
            File.WriteAllText(settingsPath, """
                {
                  "theme": "dark",
                  "statusLine": {
                    "type": "command",
                    "command": "echo user-original"
                  }
                }
                """);

            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            var cfg = svc.LoadSettings();
            cfg.StatusLineEnabled = true;
            svc.SaveSettings(cfg, syncStatusLine: true);

            var (installed, _) = svc.InspectClaudeStatusLineState();
            Assert.True(installed);
            Assert.True(File.Exists(svc.NodeScriptPath));
            Assert.True(File.Exists(svc.PowerShellScriptPath));

            var activeJson = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
            Assert.Equal("dark", activeJson["theme"]?.GetValue<string>());
            Assert.Contains(ClaudeCodePluginService.ManagedMarker, activeJson["statusLine"]?["command"]?.GetValue<string>());

            // 卸载还原：恢复用户原始 statusLine 且不破坏其他字段
            svc.RestoreStatusLineForUninstall();
            var restoredJson = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
            Assert.Equal("dark", restoredJson["theme"]?.GetValue<string>());
            Assert.Equal("echo user-original", restoredJson["statusLine"]?["command"]?.GetValue<string>());
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeProviderAndStatusLineRendering_WorksForOfficialAndThirdParty()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, "claude-user");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);

            // 1. 切换到第三方 API Provider
            var thirdParty = new ClaudeProviderProfile
            {
                Id = "relay-1",
                Name = "中转 API",
                IsOfficialSubscription = false,
                BaseUrl = "https://relay.example.com",
                AuthToken = "sk-ant-test-123",
                PrimaryModel = "claude-sonnet-4-5",
            };
            var (ok1, _) = svc.ApplyProviderProfile(thirdParty);
            Assert.True(ok1);
            var json1 = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            Assert.Equal("https://relay.example.com", json1["env"]?["ANTHROPIC_BASE_URL"]?.GetValue<string>());
            Assert.Equal("sk-ant-test-123", json1["env"]?["ANTHROPIC_AUTH_TOKEN"]?.GetValue<string>());

            // 2. 切回官方订阅自动清除自定义 BaseUrl/Token
            var (ok2, _) = svc.ApplyProviderProfile(ClaudeProviderProfile.CreateOfficial());
            Assert.True(ok2);
            var json2 = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            Assert.Null(json2["env"]?["ANTHROPIC_BASE_URL"]);
            Assert.Null(json2["env"]?["ANTHROPIC_AUTH_TOKEN"]);

            // 3. 状态栏渲染校验（余量 + tok/s + 上下文 + 费用）
            var opts = new ClaudeCodeEnhancementSettings
            {
                ShowQuotaBars = true,
                ShowTokensPerSec = true,
                ShowContextUsage = true,
                ShowSessionCost = true,
            };
            const string payload = """
                {
                  "model": { "display_name": "Sonnet 4.5" },
                  "context_window": { "used_percentage": 22.5, "total_output_tokens": 900 },
                  "rate_limits": {
                    "five_hour": { "used_percentage": 30.0 },
                    "seven_day": { "used_percentage": 45.0 }
                  },
                  "cost": { "total_cost_usd": 0.25 }
                }
                """;
            var rendered = svc.RenderStatusLineText(payload, opts, computedTokPerSec: 72.5);
            Assert.Contains("Sonnet 4.5", rendered);
            Assert.Contains("Ctx 22.5%", rendered);
            Assert.Contains("72.5 tok/s", rendered);
            Assert.Contains("5H余量 70%", rendered);
            Assert.Contains("周余量 55%", rendered);
            Assert.Contains("$0.250", rendered);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeSessionReader_ParsesJsonlUsageSpeedAndCost()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, "claude-user");
        var projDir = Path.Combine(claudeDir, "projects", "demo-repo");
        Directory.CreateDirectory(projDir);
        try
        {
            var jsonl = Path.Combine(projDir, "sess-001.jsonl");
            File.WriteAllLines(jsonl, new[]
            {
                """{"type":"user","timestamp":"2026-11-28T10:00:00.000Z","message":{"role":"user","content":"帮我实现插件化架构"}}""",
                """{"type":"assistant","timestamp":"2026-11-28T10:00:10.000Z","message":{"model":"claude-sonnet-4-5","usage":{"input_tokens":2000,"cache_read_input_tokens":5000,"cache_creation_input_tokens":1000,"output_tokens":500}}}""",
            });

            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            var sessions = svc.ReadRecentSessions(retentionDays: 365, limit: 10);
            var s = Assert.Single(sessions);
            Assert.Equal("帮我实现插件化架构", s.Title);
            Assert.Equal("claude-sonnet-4-5", s.PrimaryModel);
            Assert.Equal(1, s.AssistantTurns);
            Assert.Equal(2000, s.InputTokens);
            Assert.Equal(5000, s.CacheReadTokens);
            Assert.Equal(500, s.OutputTokens);
            Assert.Equal(50.0, s.AverageTokensPerSec);
            Assert.True(s.EstimatedCostUsd > 0);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void MsixManifestAndAumid_ResolvesCodexDesktopCorrectly()
    {
        var tmp = CreateTempDir();
        var winAppsPkg = Path.Combine(tmp, "WindowsApps", "OpenAI.Codex_26.1120.6357.0_x64__2p2nqsd0c76g0");
        var appDir = Path.Combine(winAppsPkg, "app");
        Directory.CreateDirectory(appDir);
        try
        {
            var exePath = Path.Combine(appDir, "ChatGPT.exe");
            File.WriteAllBytes(exePath, Array.Empty<byte>());
            File.WriteAllText(Path.Combine(winAppsPkg, "AppxManifest.xml"), """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Identity Name="OpenAI.Codex" Publisher="CN=OpenAI" Version="26.1120.6357.0" />
                  <Applications>
                    <Application Id="App" Executable="app/ChatGPT.exe" EntryPoint="Windows.FullTrustApplication" />
                  </Applications>
                </Package>
                """);

            var resolvedExe = Core.Common.Discovery.ClientDiscoveryService.TryResolveAppxManifestPrimaryExecutable(winAppsPkg);
            Assert.Equal(exePath, resolvedExe, ignoreCase: true);

            var aumidFromExe = Core.Common.Discovery.ClientDiscoveryService.TryResolveMsixAppUserModelId(exePath);
            var aumidFromDir = Core.Common.Discovery.ClientDiscoveryService.TryResolveMsixAppUserModelId(winAppsPkg);
            Assert.Equal("OpenAI.Codex_2p2nqsd0c76g0!App", aumidFromExe);
            Assert.Equal("OpenAI.Codex_2p2nqsd0c76g0!App", aumidFromDir);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeOfficialAccount_InspectCaptureAndSwitchWorks()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            File.WriteAllText(svc.ClaudeGlobalConfigPath, """
                { "oauthAccount": { "emailAddress": "alice@example.com", "organizationName": "Alice Lab" } }
                """);
            File.WriteAllText(svc.ClaudeCredentialsPath, """
                { "claudeAiOauth": { "accessToken": "tok-alice", "refreshToken": "ref-alice", "subscriptionType": "max" } }
                """);

            var state1 = svc.InspectCurrentAccountState();
            Assert.False(state1.IsThirdPartyApiMode);
            Assert.True(state1.HasOfficialCredentials);
            Assert.Equal("alice@example.com", state1.OfficialEmail);

            var (capOk, _, snapAlice) = svc.CaptureCurrentOfficialAccount();
            Assert.True(capOk);
            Assert.NotNull(snapAlice);

            // 切到第三方 API 后，再通过切回官方快照恢复官方登录态并清除第三方 env
            var (tpOk, _) = svc.ApplyProviderProfile(new ClaudeProviderProfile
            {
                Id = "tp-1", Name = "Relay", IsOfficialSubscription = false,
                BaseUrl = "https://relay.test", AuthToken = "sk-test-9999",
            });
            Assert.True(tpOk);
            Assert.True(svc.InspectCurrentAccountState().IsThirdPartyApiMode);

            // 模拟本机被换成了另一个 token，切回 Alice 快照
            File.WriteAllText(svc.ClaudeCredentialsPath, """{ "claudeAiOauth": { "accessToken": "tok-bob" } }""");
            var (swOk, _) = svc.SwitchOfficialAccount(snapAlice!.Id);
            Assert.True(swOk);

            var afterSwitch = svc.InspectCurrentAccountState();
            Assert.False(afterSwitch.IsThirdPartyApiMode);
            Assert.Equal("alice@example.com", afterSwitch.OfficialEmail);
            Assert.Contains("tok-alice", File.ReadAllText(svc.ClaudeCredentialsPath));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeOAuth_PkceSessionAndCodeParsing_WorksForCodeHashAndCallbackUrl()
    {
        var session = ClaudeCodeNetworkService.CreateOAuthSession();
        Assert.Contains("claude.ai/oauth/authorize", session.AuthorizeUrl);
        Assert.Contains(ClaudeCodeNetworkService.OfficialOAuthClientId, session.AuthorizeUrl);
        Assert.Contains("code_challenge_method=S256", session.AuthorizeUrl);
        Assert.False(string.IsNullOrWhiteSpace(session.CodeVerifier));

        var (c1, s1) = ClaudeCodeNetworkService.ParseAuthorizationCodeInput("myCode123#myState456", session.State);
        Assert.Equal("myCode123", c1);
        Assert.Equal("myState456", s1);

        var (c2, s2) = ClaudeCodeNetworkService.ParseAuthorizationCodeInput(
            "https://console.anthropic.com/oauth/code/callback?code=urlCode99&state=urlState88", session.State);
        Assert.Equal("urlCode99", c2);
        Assert.Equal("urlState88", s2);
    }

    [Fact]
    public void ClaudeCodeProvider_FullModelSlotsContextAndEnvRoundtrip_Works()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            var profile = new ClaudeProviderProfile
            {
                Id = "aitool-1",
                Name = "aitool",
                IsOfficialSubscription = false,
                BaseUrl = "https://aitoolsub.dongshengbo.com/",
                AuthToken = "sk-test-token",
                PrimaryModel = "opus",
                OpusModel = "claude-opus-4-6",
                SonnetModel = "claude-sonnet-4-6",
                FastModel = "claude-haiku-4-5-20251001",
                SubagentModel = "claude-sonnet-4-6",
                ContextWindowMode = "1m",
                AutoCompactPercent = 65,
                MaxOutputTokens = 64000,
                MaxThinkingTokens = 31999,
                ApiTimeoutMs = 600000,
                DisableNonessentialTraffic = true,
                DisablePromptCaching = true,
            };

            var (ok, _) = svc.ApplyProviderProfile(profile);
            Assert.True(ok);

            var written = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            var env = written["env"]!.AsObject();
            Assert.Equal("https://aitoolsub.dongshengbo.com", env["ANTHROPIC_BASE_URL"]?.GetValue<string>());
            Assert.Equal("opus[1m]", env["ANTHROPIC_MODEL"]?.GetValue<string>());
            Assert.Equal("claude-opus-4-6", env["ANTHROPIC_DEFAULT_OPUS_MODEL"]?.GetValue<string>());
            Assert.Equal("claude-sonnet-4-6", env["ANTHROPIC_DEFAULT_SONNET_MODEL"]?.GetValue<string>());
            Assert.Equal("claude-haiku-4-5-20251001", env["ANTHROPIC_DEFAULT_HAIKU_MODEL"]?.GetValue<string>());
            Assert.Equal("claude-sonnet-4-6", env["CLAUDE_CODE_SUBAGENT_MODEL"]?.GetValue<string>());
            Assert.Equal("65", env["CLAUDE_AUTOCOMPACT_PCT_OVERRIDE"]?.GetValue<string>());
            Assert.Equal("64000", env["CLAUDE_CODE_MAX_OUTPUT_TOKENS"]?.GetValue<string>());
            Assert.Equal("31999", env["MAX_THINKING_TOKENS"]?.GetValue<string>());
            Assert.Equal("600000", env["API_TIMEOUT_MS"]?.GetValue<string>());
            Assert.Equal("1", env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]?.GetValue<string>());
            Assert.Equal("1", env["DISABLE_PROMPT_CACHING"]?.GetValue<string>());

            // 反向无损导入当前配置，并准确识别实际激活状态
            var imported = svc.ReadActiveEnvAsProfile();
            Assert.NotNull(imported);
            Assert.Equal("aitoolsub.dongshengbo.com", imported!.Name);
            Assert.Equal("1m", imported.ContextWindowMode);
            Assert.Equal("opus", imported.PrimaryModel);
            Assert.Equal("claude-opus-4-6", imported.OpusModel);
            Assert.Equal(65, imported.AutoCompactPercent);
            Assert.Equal(64000, imported.MaxOutputTokens);
            Assert.True(imported.DisablePromptCaching);

            var current = svc.InspectCurrentAccountState();
            Assert.True(svc.IsProfileActuallyActive(profile, current));
            Assert.False(svc.IsProfileActuallyActive(ClaudeProviderProfile.CreateOfficial(), current));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public async Task ClaudeCodeNetwork_FetchModelsAndConnectivityTest_AgainstStubHttp()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"gpt-4o"},{"id":"claude-opus-4-6"},{"id":"claude-sonnet-4-6"}]}"""),
                };
            }
            if (path.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            {
                bool authorized = req.Headers.TryGetValues("x-api-key", out var vals) && vals.Contains("sk-valid");
                return new HttpResponseMessage(authorized ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent(authorized
                        ? """{"id":"msg_1","type":"message","content":[{"type":"text","text":"ok"}]}"""
                        : """{"error":{"message":"Invalid API key"}}"""),
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var modelsRes = await ClaudeCodeNetworkService.FetchModelsAsync("https://relay.example.com", "sk-valid", http);
        Assert.True(modelsRes.Success);
        Assert.Equal(3, modelsRes.Models.Count);
        Assert.StartsWith("claude-", modelsRes.Models[0]);

        var okTest = await ClaudeCodeNetworkService.TestProviderConnectivityAsync(new ClaudeProviderProfile
        {
            Name = "ok",
            BaseUrl = "https://relay.example.com",
            AuthToken = "sk-valid",
            PrimaryModel = "claude-sonnet-4-6",
        }, http);
        Assert.True(okTest.Success);
        Assert.Equal(200, okTest.MessagesStatusCode);

        var badTest = await ClaudeCodeNetworkService.TestProviderConnectivityAsync(new ClaudeProviderProfile
        {
            Name = "bad",
            BaseUrl = "https://relay.example.com",
            AuthToken = "sk-wrong",
            PrimaryModel = "claude-sonnet-4-6",
        }, http);
        Assert.False(badTest.Success);
        Assert.Equal(401, badTest.MessagesStatusCode);
        Assert.Contains("Invalid API key", badTest.Summary);
    }

    [Fact]
    public void ClaudeCodeManifest_DefaultsProxyEnabledTrue_AndOfficialProfileDisablesNonessentialTraffic()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var cfg = new AppConfig();
            var store = new ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);
            Assert.True(store.InstallTool(cfg, ToolPluginRegistry.ClaudeCodeId));

            var local = store.LoadToolSettings(ToolPluginRegistry.ClaudeCodeId, cfg);
            Assert.True(local.Targets["claude-desktop"].ProxyEnabled);
            Assert.True(local.Targets["claude-cli"].ProxyEnabled);
            Assert.True(cfg.Proxy.Targets.ProxyClaudeDesktop);
            Assert.True(cfg.Proxy.Targets.ProxyClaudeCli);

            var official = ClaudeProviderProfile.CreateOfficial();
            Assert.True(official.DisableNonessentialTraffic);

            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            var (ok, _) = svc.ApplyProviderProfile(official);
            Assert.True(ok);

            var written = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            var env = written["env"]!.AsObject();
            Assert.Equal("1", env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]?.GetValue<string>());
            Assert.Equal("1", env["DISABLE_TELEMETRY"]?.GetValue<string>());
            Assert.Equal("1", env["DISABLE_ERROR_REPORTING"]?.GetValue<string>());
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeOfficialAccounts_MultiAccountCaptureImportAndSwitch_IsolatesDeviceUserIdAndStatsig()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            string origUserId = new string('a', 64);

            // 1. 账号 Alice 在本机首次捕获：继承本机原始合法 64 位 userID
            File.WriteAllText(svc.ClaudeGlobalConfigPath,
                "{\"userID\":\"" + origUserId + "\",\"oauthAccount\":{\"emailAddress\":\"alice@example.com\",\"organizationName\":\"Alice Org\"}}");
            File.WriteAllText(svc.ClaudeCredentialsPath,
                """{"claudeAiOauth":{"accessToken":"tok-alice","refreshToken":"ref-alice","subscriptionType":"max"}}""");
            Directory.CreateDirectory(svc.ClaudeStatsigDirectory);
            File.WriteAllText(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.alice"), "alice-stable");

            var (okA, _, snapAlice) = svc.CaptureCurrentOfficialAccount("Alice");
            Assert.True(okA);
            Assert.NotNull(snapAlice);
            Assert.Equal(origUserId, snapAlice!.DeviceUserId);

            // 2. 在同台机器登录第二个官方账号 Bob（同目录直接导入）：必须生成不同于 Alice 的 64 位 userID，并归档清空 Alice 的 statsig
            var bobOauth = new JsonObject
            {
                ["emailAddress"] = "bob@example.com",
                ["organizationName"] = "Bob Org",
            };
            var snapBob = svc.ImportOfficialOAuthCredentials(
                """{"claudeAiOauth":{"accessToken":"tok-bob","refreshToken":"ref-bob","subscriptionType":"pro"}}""",
                bobOauth, "bob@example.com", "Bob Org", "pro",
                dedicatedProxyAddress: "socks5://127.0.0.1:10802");

            Assert.True(ClaudeCodePluginService.IsValidClaudeDeviceUserId(snapBob.DeviceUserId));
            Assert.NotEqual(snapAlice.DeviceUserId, snapBob.DeviceUserId);
            Assert.NotEqual(snapAlice.AnonymousId, snapBob.AnonymousId);
            Assert.Equal("socks5://127.0.0.1:10802", snapBob.DedicatedProxyAddress);

            var globalAfterBob = JsonNode.Parse(File.ReadAllText(svc.ClaudeGlobalConfigPath))!.AsObject();
            Assert.Equal(snapBob.DeviceUserId, globalAfterBob["userID"]?.GetValue<string>());
            Assert.False(File.Exists(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.alice")));

            // 给 Bob 写入专属 statsig 文件
            Directory.CreateDirectory(svc.ClaudeStatsigDirectory);
            File.WriteAllText(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.bob"), "bob-stable");

            // 3. 切回 Alice：~/.claude.json 的 userID 切回 Alice 指纹，statsig 恢复 Alice 且无 Bob 残留
            var (swA, _) = svc.SwitchOfficialAccount(snapAlice.Id);
            Assert.True(swA);
            var globalAfterSwitchA = JsonNode.Parse(File.ReadAllText(svc.ClaudeGlobalConfigPath))!.AsObject();
            Assert.Equal(snapAlice.DeviceUserId, globalAfterSwitchA["userID"]?.GetValue<string>());
            Assert.True(File.Exists(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.alice")));
            Assert.False(File.Exists(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.bob")));

            // 4. 再切到 Bob：~/.claude.json 的 userID 切到 Bob 指纹，statsig 恢复 Bob 且无 Alice 残留
            var (swB, _) = svc.SwitchOfficialAccount(snapBob.Id);
            Assert.True(swB);
            var globalAfterSwitchB = JsonNode.Parse(File.ReadAllText(svc.ClaudeGlobalConfigPath))!.AsObject();
            Assert.Equal(snapBob.DeviceUserId, globalAfterSwitchB["userID"]?.GetValue<string>());
            Assert.True(File.Exists(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.bob")));
            Assert.False(File.Exists(Path.Combine(svc.ClaudeStatsigDirectory, "statsig.stable_id.alice")));

            // 5. 为当前激活账号 Bob 重置设备指纹：立即更新 ~/.claude.json 且清空 statsig
            var (regenOk, _, newBobId) = svc.RegenerateAccountFingerprint(snapBob.Id);
            Assert.True(regenOk);
            Assert.True(ClaudeCodePluginService.IsValidClaudeDeviceUserId(newBobId));
            Assert.NotEqual(snapBob.DeviceUserId, newBobId);
            Assert.NotEqual(snapAlice.DeviceUserId, newBobId);
            var globalAfterRegen = JsonNode.Parse(File.ReadAllText(svc.ClaudeGlobalConfigPath))!.AsObject();
            Assert.Equal(newBobId, globalAfterRegen["userID"]?.GetValue<string>());
            Assert.False(Directory.Exists(svc.ClaudeStatsigDirectory));
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeCodeManagedProxyEnv_LocksInOfficialMode_AndRestoresCleanlyOnThirdPartyOrUninstall()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            File.WriteAllText(svc.ClaudeSettingsPath, """
                {
                  "theme": "dark",
                  "env": {
                    "HTTPS_PROXY": "http://127.0.0.1:7890",
                    "CUSTOM_KEEP": "yes"
                  }
                }
                """);

            // 1. 官方模式下锁定本地混合监控桥代理出口，备份原有 HTTPS_PROXY
            var (okOff, _) = svc.ApplyProviderProfile(ClaudeProviderProfile.CreateOfficial(), "http://127.0.0.1:27890");
            Assert.True(okOff);
            Assert.True(File.Exists(svc.ProxyEnvBackupPath));

            var lockedJson = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            var lockedEnv = lockedJson["env"]!.AsObject();
            Assert.Equal("http://127.0.0.1:27890", lockedEnv["HTTPS_PROXY"]?.GetValue<string>());
            Assert.Equal("http://127.0.0.1:27890", lockedEnv["HTTP_PROXY"]?.GetValue<string>());
            Assert.Equal("localhost,127.0.0.1,::1", lockedEnv["NO_PROXY"]?.GetValue<string>());
            Assert.Equal("yes", lockedEnv["CUSTOM_KEEP"]?.GetValue<string>());

            // 2. 切到第三方中转站时自动无痕恢复用户原本的 HTTPS_PROXY，并清理托管写入的 HTTP_PROXY/NO_PROXY
            var (okRelay, _) = svc.ApplyProviderProfile(new ClaudeProviderProfile
            {
                Id = "relay-restore",
                Name = "中转站",
                IsOfficialSubscription = false,
                BaseUrl = "https://relay.example.com",
                AuthToken = "sk-relay",
            });
            Assert.True(okRelay);
            Assert.False(File.Exists(svc.ProxyEnvBackupPath));

            var relayJson = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            var relayEnv = relayJson["env"]!.AsObject();
            Assert.Equal("http://127.0.0.1:7890", relayEnv["HTTPS_PROXY"]?.GetValue<string>());
            Assert.Null(relayEnv["HTTP_PROXY"]);
            Assert.Null(relayEnv["NO_PROXY"]);
            Assert.Equal("yes", relayEnv["CUSTOM_KEEP"]?.GetValue<string>());

            // 3. 再次锁定官方代理后卸载插件：RestoreStatusLineForUninstall 无痕还原
            svc.ApplyProviderProfile(ClaudeProviderProfile.CreateOfficial(), "http://127.0.0.1:27890");
            Assert.True(File.Exists(svc.ProxyEnvBackupPath));
            svc.RestoreStatusLineForUninstall();
            Assert.False(File.Exists(svc.ProxyEnvBackupPath));

            var uninstallJson = JsonNode.Parse(File.ReadAllText(svc.ClaudeSettingsPath))!.AsObject();
            Assert.Equal("http://127.0.0.1:7890", uninstallJson["env"]?["HTTPS_PROXY"]?.GetValue<string>());
            Assert.Null(uninstallJson["env"]?["HTTP_PROXY"]);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public async Task ClaudeOAuthAndNetwork_SendsCliUserAgent_AndBlocksOfficialRawApiProbe()
    {
        var tmp = CreateTempDir();
        var toolDir = Path.Combine(tmp, "tools", "claude-code");
        var claudeDir = Path.Combine(tmp, ".claude");
        Directory.CreateDirectory(claudeDir);
        try
        {
            int hitCount = 0;
            string? capturedUserAgent = null;
            var handler = new StubHttpMessageHandler(req =>
            {
                hitCount++;
                capturedUserAgent = req.Headers.TryGetValues("User-Agent", out var vals) ? string.Join(" ", vals) : null;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {
                          "access_token": "at-123",
                          "refresh_token": "rt-456",
                          "expires_in": 3600,
                          "account": { "email_address": "ua-test@example.com", "uuid": "acc-1" },
                          "organization": { "name": "TestOrg", "uuid": "org-1", "organization_type": "claude_max" }
                        }
                        """),
                };
            });

            using var http = new HttpClient(handler);

            // 1. 禁止对官方订阅配置档发起 C# API 裸探活（零 HTTP 请求）
            var officialTest = await ClaudeCodeNetworkService.TestProviderConnectivityAsync(ClaudeProviderProfile.CreateOfficial(), http);
            Assert.False(officialTest.Success);
            Assert.Equal(0, hitCount);
            Assert.Contains("官方订阅模式无需发送", officialTest.Summary);

            // 2. OAuth 换取令牌必须携带原生 CLI 风格 User-Agent（杜绝空 UA）
            var svc = new ClaudeCodePluginService(toolDir, claudeDir);
            var session = ClaudeCodeNetworkService.CreateOAuthSession();
            var res = await ClaudeCodeNetworkService.ExchangeOAuthCodeAsync(session, "code123#" + session.State, svc, http);
            Assert.True(res.Success);
            Assert.Equal(1, hitCount);
            Assert.Equal(ClaudeCodeNetworkService.OfficialCliUserAgent, capturedUserAgent);
        }
        finally { TryDeleteDir(tmp); }
    }

    [Fact]
    public void ClaudeDedicatedProxyParser_ParsesSocks5HttpAuthAndRejectsInvalid()
    {
        Assert.True(ClaudeDedicatedProxyParser.TryParse("", out var empty, out _));
        Assert.Null(empty);

        Assert.True(ClaudeDedicatedProxyParser.TryParse("socks5://127.0.0.1:10801", out var p1, out _));
        Assert.NotNull(p1);
        Assert.Equal("socks5", p1!.Scheme);
        Assert.Equal("127.0.0.1", p1.Host);
        Assert.Equal(10801, p1.Port);
        Assert.Equal("socks5://127.0.0.1:10801", p1.NormalizedEnvUrl);

        Assert.True(ClaudeDedicatedProxyParser.TryParse("http://alice:p%40ss@1.2.3.4:8080", out var p2, out _));
        Assert.NotNull(p2);
        Assert.Equal("http", p2!.Scheme);
        Assert.Equal("alice", p2.Username);
        Assert.Equal("p@ss", p2.Password);
        Assert.Equal("HTTP alice@1.2.3.4:8080", p2.DisplaySummary);

        Assert.True(ClaudeDedicatedProxyParser.TryParse("127.0.0.1:7891", out var p3, out _));
        Assert.Equal("socks5", p3!.Scheme);
        Assert.Equal(7891, p3.Port);

        Assert.False(ClaudeDedicatedProxyParser.TryParse("ftp://1.2.3.4:21", out _, out var errProto));
        Assert.Contains("仅支持", errProto);

        Assert.False(ClaudeDedicatedProxyParser.TryParse("http://1.2.3.4", out _, out var errPort));
        Assert.Contains("端口", errPort);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "agm-tool-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }
}
