using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Discovery;
using Xunit;

namespace Core.Accounts.Tests;

internal sealed class FakeSwitchEnvironment : ISwitchEnvironment
{
    public InstalledClientsDiscovery Installed { get; set; } = new(
        new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装"),
        new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装"),
        new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装"));

    public ProcessKiller.ClientStatus Running { get; set; } = new(IdeRunning: false, ClassicRunning: false, IdeUserDataDir: null);
    public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Trace { get; } = new();

    public InstalledClientsDiscovery DiscoverInstalled(AppConfig config) => Installed;
    public ProcessKiller.ClientStatus DetectRunning() => Running;
    public bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path) && ExistingFiles.Contains(path.Trim());

    public Task<int> CloseClientAsync(bool ideTarget, CancellationToken ct = default)
    {
        Trace.Add(ideTarget ? "Close:Ide" : "Close:Classic");
        return Task.FromResult(1);
    }

    public Task PostCloseSettleAsync(CancellationToken ct = default)
    {
        Trace.Add("Settle");
        return Task.CompletedTask;
    }

    public bool LaunchClient(string? exePath)
    {
        Trace.Add($"Launch:{exePath}");
        return !string.IsNullOrWhiteSpace(exePath);
    }

    public bool WriteKeyring(TokenData token)
    {
        Trace.Add("Write:Keyring");
        return true;
    }

    public bool WriteVscDb(string? exePath, string? userDataDir, bool ideTarget, Account account, VscDbInjector injector)
    {
        Trace.Add(ideTarget ? "Write:VscDb:Ide" : "Write:VscDb:Classic");
        return true;
    }

    public bool WriteFileCredentials(TokenData token, string keyringPayload)
    {
        Trace.Add("Write:Files");
        return true;
    }

    public bool WriteAgyCli(string keyringPayload)
    {
        Trace.Add("Write:AgyCli");
        return true;
    }

    public void WriteDeviceFingerprint(DeviceFingerprintService fingerprints, DeviceProfile profile, VscDbInjector injector, string? exePath)
    {
        Trace.Add($"Write:Fingerprint:{exePath}");
    }
}

public class UnifiedSwitchTests
{
    private static (SwitchService Service, Account Account, string TempDir) CreateHarness(FakeSwitchEnvironment env)
    {
        var dir = Path.Combine(Path.GetTempPath(), "agm-sw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new AccountStore(dir);
        var account = new Account
        {
            Id = "acc-1",
            Email = "user@example.com",
            Name = "TestUser",
            Token = new TokenData
            {
                AccessToken = "ya29.fresh-token",
                RefreshToken = "1//refresh-token",
                Email = "user@example.com",
                ExpiresIn = 3600,
                ExpiryTimestamp = Account.NowSec() + 3600, // 未临近过期，不触发网络刷新
            },
        };
        store.Save(account);

        var config = new AppConfig();
        var refresher = new QuotaRefresher(new OutboundProxyOptions(OutboundProxyMode.Direct));
        var service = new SwitchService(store, config, refresher, dir, env);
        return (service, account, dir);
    }

    [Fact]
    public async Task SwitchAllInstalled_RunningClassicOnly_ClosesWritesThenRelaunchesClassic_SkipsUninstalledIdeAndCli()
    {
        const string classicExe = @"C:\Apps\Antigravity\Antigravity.exe";
        var env = new FakeSwitchEnvironment
        {
            Installed = new InstalledClientsDiscovery(
                Classic: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, classicExe, new[] { classicExe }, "自动发现"),
                Ide: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装"),
                Cli: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装")),
            Running = new ProcessKiller.ClientStatus(IdeRunning: false, ClassicRunning: true, IdeUserDataDir: null, ClassicExePath: classicExe),
        };
        env.ExistingFiles.Add(classicExe);

        var (svc, acc, dir) = CreateHarness(env);
        try
        {
            var result = await svc.SwitchAllInstalledAsync(acc);

            Assert.True(result.Success);
            Assert.Equal(new[] { SwitchTarget.Classic }, result.SwitchedTargets);
            Assert.Equal(new[] { SwitchTarget.Classic }, result.RelaunchedTargets);
            Assert.Contains(SwitchTarget.Ide, result.SkippedUninstalledTargets);
            Assert.Contains(SwitchTarget.Agy, result.SkippedUninstalledTargets);

            // 严格验证顺序：先关闭运行中的 Classic → 等待释放锁 → 写入凭据 → 再拉起 Classic；全程绝不触碰未安装的 IDE/CLI
            Assert.Equal(
                new[] { "Close:Classic", "Settle", "Write:Keyring", "Write:VscDb:Classic", "Write:Files", $"Launch:{classicExe}" },
                env.Trace);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SwitchAllInstalled_InstalledButNotRunning_WritesOnlyWithoutClosingOrOpening()
    {
        const string classicExe = @"C:\Apps\Antigravity\Antigravity.exe";
        const string cliExe = @"C:\Users\me\.local\bin\agy.exe";
        var env = new FakeSwitchEnvironment
        {
            Installed = new InstalledClientsDiscovery(
                Classic: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, classicExe, new[] { classicExe }, "自动发现"),
                Ide: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装"),
                Cli: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, cliExe, new[] { cliExe }, "自动发现")),
            Running = new ProcessKiller.ClientStatus(IdeRunning: false, ClassicRunning: false, IdeUserDataDir: null),
        };
        env.ExistingFiles.Add(classicExe);
        env.ExistingFiles.Add(cliExe);

        var (svc, acc, dir) = CreateHarness(env);
        try
        {
            var result = await svc.SwitchAllInstalledAsync(acc);

            Assert.True(result.Success);
            Assert.Equal(new[] { SwitchTarget.Classic, SwitchTarget.Agy }, result.SwitchedTargets);
            Assert.Empty(result.RelaunchedTargets);
            Assert.Equal(new[] { SwitchTarget.Ide }, result.SkippedUninstalledTargets);

            // 未打开程序时，既不关闭也不自动拉起任何客户端
            Assert.DoesNotContain(env.Trace, t => t.StartsWith("Close:"));
            Assert.DoesNotContain(env.Trace, t => t.StartsWith("Launch:"));
            Assert.Equal(
                new[] { "Write:Keyring", "Write:VscDb:Classic", "Write:Files", "Write:AgyCli" },
                env.Trace);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SwitchAllInstalled_BothDesktopAndIdeInstalled_OnlyRunningOneIsClosedAndRelaunched()
    {
        const string classicExe = @"C:\Apps\Antigravity\Antigravity.exe";
        const string ideExe = @"C:\Apps\Antigravity IDE\Antigravity IDE.exe";
        var env = new FakeSwitchEnvironment
        {
            Installed = new InstalledClientsDiscovery(
                Classic: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, classicExe, new[] { classicExe }, "自动发现"),
                Ide: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, ideExe, new[] { ideExe }, "自动发现"),
                Cli: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装")),
            Running = new ProcessKiller.ClientStatus(IdeRunning: false, ClassicRunning: true, IdeUserDataDir: null, ClassicExePath: classicExe),
        };
        env.ExistingFiles.Add(classicExe);
        env.ExistingFiles.Add(ideExe);

        var (svc, acc, dir) = CreateHarness(env);
        try
        {
            var result = await svc.SwitchAllInstalledAsync(acc);

            Assert.True(result.Success);
            Assert.Equal(new[] { SwitchTarget.Classic, SwitchTarget.Ide }, result.SwitchedTargets);
            Assert.Equal(new[] { SwitchTarget.Classic }, result.RelaunchedTargets);
            Assert.Contains($"Launch:{classicExe}", env.Trace);
            Assert.DoesNotContain($"Launch:{ideExe}", env.Trace);
            Assert.DoesNotContain("Close:Ide", env.Trace);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task SwitchAllInstalled_NoClientsInstalled_ReturnsFailureWithoutTouchingCredentials()
    {
        var env = new FakeSwitchEnvironment();
        var (svc, acc, dir) = CreateHarness(env);
        try
        {
            var result = await svc.SwitchAllInstalledAsync(acc);

            Assert.False(result.Success);
            Assert.Empty(result.SwitchedTargets);
            Assert.Empty(env.Trace);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}

public class OAuthDiagnosticsTests
{
    [Fact]
    public void ParseManualCallbackInput_StripsNewlinesAndWhitespaceFromWrappedUrl()
    {
        var wrapped = "  http://localhost:54321/oauth-callback?state=abc123\r\n&code=4%2F0AanRRrvTestCode\n&scope=email%20https://www.googleapis.com/auth/aicode  ";
        var res = OAuthService.ParseManualCallbackInput(wrapped);

        Assert.True(res.Ok);
        Assert.Equal("4/0AanRRrvTestCode", res.Code);
        Assert.Equal("abc123", res.State);
        Assert.Equal("http://localhost:54321/oauth-callback", res.RedirectUri);
    }

    [Fact]
    public void ParseManualCallbackInput_RejectsTruncatedScopeFragmentWithoutCode()
    {
        var fragment = "%20https://www.googleapis.com/auth/userinfo.email%20https://www.googleapis.com/auth/aicode&authuser=0&prompt=consent";
        var res = OAuthService.ParseManualCallbackInput(fragment);

        Assert.False(res.Ok);
        Assert.Contains("缺少 code", res.Error);
    }

    [Fact]
    public void ParseManualCallbackInput_AcceptsRawCodeWithSurroundingSpaces()
    {
        var res = OAuthService.ParseManualCallbackInput("  4/0AanRRrvRawCode \r\n");
        Assert.True(res.Ok);
        Assert.Equal("4/0AanRRrvRawCode", res.Code);
        Assert.Null(res.RedirectUri);
    }

    [Fact]
    public void FormatNetworkError_TranslatesTaskCanceledExceptionToFriendlyChineseWithRoute()
    {
        var opts = new OutboundProxyOptions(OutboundProxyMode.Upstream, "127.0.0.1", 10808);
        var msg = GoogleApiClientFactory.FormatNetworkError(new TaskCanceledException("The operation was canceled."), opts);

        Assert.Contains("连接 Google 超时", msg);
        Assert.Contains("127.0.0.1:10808", msg);
        Assert.DoesNotContain("The operation was canceled", msg);
    }

    [Fact]
    public void AccountCapabilityExtractor_DetectsHydrogenClaude55Gpt120BAndArgonEffortChips()
    {
        var resetWk = DateTimeOffset.UtcNow.AddDays(6).AddHours(21).ToString("O");
        var acc = new Account
        {
            Email = "pro@gmail.com",
            RawTier = "g1-pro-tier",
            SubscriptionTier = "PRO",
            QuotaGroups = new List<QuotaGroup>
            {
                new() { DisplayName = "Gemini Models", Buckets = { new QuotaBucket { BucketId = "gemini-weekly", Window = "weekly", RemainingFraction = 0.85, ResetTime = resetWk } } },
                new() { DisplayName = "Gemini 4 Argon", Buckets = { new QuotaBucket { BucketId = "gemini-argon-wtu-weekly", Window = "weekly", RemainingFraction = 1.0, ResetTime = resetWk } } },
            },
            Models = new List<ModelQuota>
            {
                new() { Name = "gemini-4-hydrogen-high", DisplayName = "Gemini 4 Hydrogen (High)", Percentage = 68 },
                new() { Name = "gemini-4-argon-high", DisplayName = "Gemini 4 Argon (High)", Percentage = 100 },
                new() { Name = "gemini-4-argon-medium", DisplayName = "Gemini 4 Argon (Medium)", Percentage = 100 },
                new() { Name = "gemini-4-argon-low", DisplayName = "Gemini 4 Argon (Low)", Percentage = 100 },
                new() { Name = "gemini-4-neon-high", DisplayName = "Gemini 4 Neon (High)", Percentage = 77 },
                new() { Name = "gemini-3.8-flash-high", DisplayName = "Gemini 3.8 Flash (High)", Percentage = 68 },
                new() { Name = "claude-opus-5-5-high", DisplayName = "Claude Opus 5.5 (High)", Percentage = 43 },
                new() { Name = "gpt-oss-120b-medium", DisplayName = "GPT-OSS 120B (Medium)", Percentage = 43 },
            },
        };

        var caps = AccountCapabilityExtractor.Analyze(acc);
        Assert.Equal("PRO", caps.EffectiveTier);
        Assert.True(caps.HasNextGenModels);
        Assert.False(caps.IsLegacyModelPlan);
        Assert.Contains(caps.Badges, b => b.Label == "✦ Argon / Neon");
        Assert.Contains(caps.Badges, b => b.Label == "Claude 5.5");
        Assert.Contains(caps.Badges, b => b.Label == "GPT-120B");
        Assert.Equal("Gemini 4 / 3.8", caps.GeminiVersionTitle);
        Assert.Equal("Claude 5.5 / GPT", caps.ClaudeVersionTitle);
        Assert.True(caps.HasArgonQuota);
        Assert.Equal("Gemini 4 Argon / Neon 周配额", caps.ArgonTitle);
        Assert.Equal(new[] { "High", "Med", "Low" }, caps.ArgonEffortChips.Select(c => c.Label).ToArray());
        Assert.Equal(100, caps.ArgonPct);
    }

    [Fact]
    public void AccountCapabilityExtractor_PersonalStandardTierResolvesToFreeAndDetectsClaude46()
    {
        var acc = new Account
        {
            Email = "free@gmail.com",
            RawTier = "standard-tier",
            SubscriptionTier = "ENTERPRISE", // 模拟旧缓存误标
            Token = new TokenData { IsGcpTos = false },
            Models = new List<ModelQuota>
            {
                new() { Name = "gemini-3.8-flash-high", DisplayName = "Gemini 3.8 Flash (High)", Percentage = 100 },
                new() { Name = "gemini-3.5-flash-lite", DisplayName = "Gemini 3.5 Flash Lite", Percentage = 100 },
                new() { Name = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6 (Thinking)", Percentage = 100 },
                new() { Name = "gpt-oss-120b-medium", DisplayName = "GPT-OSS 120B (Medium)", Percentage = 100 },
            },
        };

        var caps = AccountCapabilityExtractor.Analyze(acc);
        Assert.Equal("FREE", caps.EffectiveTier);
        Assert.False(caps.HasNextGenModels);
        Assert.True(caps.IsLegacyModelPlan);
        Assert.Equal("旧模型", caps.PlanGenerationLabel);
        Assert.Equal("legacy", caps.PlanGenerationKind);
        Assert.DoesNotContain(caps.Badges, b => b.Label.Contains("Hydrogen") || b.Label.Contains("Carbon"));
        Assert.Contains(caps.Badges, b => b.Label == "Gemini 3.8");
        Assert.Contains(caps.Badges, b => b.Label == "Claude 4.6");
        Assert.Contains(caps.Badges, b => b.Label == "GPT-120B");
        Assert.Equal("Gemini 3.8 / 3.5", caps.GeminiVersionTitle);
        Assert.Equal("Claude 4.6 / GPT", caps.ClaudeVersionTitle);
        Assert.False(caps.HasArgonQuota);
    }

    [Fact]
    public void AccountCapabilityExtractor_UnifiedGeminiPoolAndDistinguishesNewVsLegacyProPlans()
    {
        var resetWk = DateTimeOffset.UtcNow.AddDays(6).AddHours(20).ToString("O");
        var reset5h = DateTimeOffset.UtcNow.AddHours(1).AddMinutes(26).ToString("O");

        // 1. 新模型 PRO 套餐（Google 2026-11 统一双池政策：Carbon/Argon/Neon/Hydrogen/Orchestrator/3.8 全部归入 Gemini Models）
        var newPro = new Account
        {
            Email = "yiling@gmail.com",
            RawTier = "g1-pro-tier",
            SubscriptionTier = "PRO",
            QuotaGroups = new List<QuotaGroup>
            {
                new()
                {
                    DisplayName = "Gemini Models",
                    Description = "Models within this group: Gemini 4 Neon, Gemini 4 Carbon, Gemini 4 Argon, Gemini 4 Hydrogen, Orchestrator (Neon), Orchestrator (Carbon), Orchestrator (Argon), Gemini 3.8 Flash",
                    Buckets =
                    {
                        new QuotaBucket { BucketId = "gemini-weekly", Window = "weekly", RemainingFraction = 0.93, ResetTime = resetWk },
                        new QuotaBucket { BucketId = "gemini-5h", Window = "5h", RemainingFraction = 0.74, ResetTime = reset5h },
                    },
                },
                new()
                {
                    DisplayName = "Claude and GPT models",
                    Description = "Models within this group: Claude Opus 5.5, Claude Sonnet 5.5, GPT-OSS 120B",
                    Buckets =
                    {
                        new QuotaBucket { BucketId = "3p-weekly", Window = "weekly", RemainingFraction = 0.43, ResetTime = resetWk },
                        new QuotaBucket { BucketId = "3p-5h", Window = "5h", RemainingFraction = 1.0, ResetTime = reset5h },
                    },
                },
            },
            Models = new List<ModelQuota>
            {
                new() { Name = "gemini-4-carbon-high", DisplayName = "Gemini 4 Carbon (High)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "gemini-pro-orchestrator", DisplayName = "Orchestrator (Carbon)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "gemini-4-argon-high", DisplayName = "Gemini 4 Argon (High)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "gemini-4-neon-xhigh", DisplayName = "Gemini 4 Neon (Extra High)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "gemini-4-hydrogen-xhigh", DisplayName = "Gemini 4 Hydrogen (Extra High)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "gemini-3.8-flash-high", DisplayName = "Gemini 3.8 Flash (High)", Percentage = 74, ResetTime = reset5h },
                new() { Name = "claude-opus-5-5-high", DisplayName = "Claude Opus 5.5 (High)", Percentage = 43, ResetTime = resetWk },
                new() { Name = "claude-sonnet-5-5-high", DisplayName = "Claude Sonnet 5.5 (High)", Percentage = 43, ResetTime = resetWk },
                new() { Name = "gpt-oss-120b-medium", DisplayName = "GPT-OSS 120B (Medium)", Percentage = 43, ResetTime = resetWk },
            },
        };

        var newCaps = AccountCapabilityExtractor.Analyze(newPro);
        Assert.Equal("PRO", newCaps.EffectiveTier);
        Assert.True(newCaps.HasNextGenModels);
        Assert.False(newCaps.IsLegacyModelPlan);
        Assert.Equal("✦ 新模型", newCaps.PlanGenerationLabel);
        Assert.Equal("nextgen", newCaps.PlanGenerationKind);
        Assert.Equal(new[] { "Carbon", "Argon", "Neon", "Hydrogen" }, newCaps.Gemini4Elements);
        Assert.Contains(newCaps.Badges, b => b.Label == "✦ Argon/Neon · G4");
        Assert.Contains(newCaps.Badges, b => b.Label == "Claude 5.5");
        Assert.Contains(newCaps.Badges, b => b.Label == "GPT-120B");
        // 统一双池政策下不再渲染重复的第 3 条 Argon 进度条
        Assert.False(newCaps.HasArgonQuota);

        // 2. 旧模型 PRO 套餐（Google 默认向新老套餐均开放 Gemini 4 Hydrogen，但旧套餐无 Argon 与 Neon）
        var legacyPro = new Account
        {
            Email = "kaixin@gmail.com",
            RawTier = "g1-pro-tier",
            SubscriptionTier = "PRO",
            QuotaGroups = new List<QuotaGroup>
            {
                new()
                {
                    DisplayName = "Gemini Models",
                    Description = "Models within this group: Gemini 4 Hydrogen, Gemini 3.8 Flash",
                    Buckets =
                    {
                        new QuotaBucket { BucketId = "gemini-weekly", Window = "weekly", RemainingFraction = 1.0, ResetTime = resetWk },
                        new QuotaBucket { BucketId = "gemini-5h", Window = "5h", RemainingFraction = 1.0, ResetTime = reset5h },
                    },
                },
                new()
                {
                    DisplayName = "Claude and GPT models",
                    Description = "Models within this group: Claude Sonnet 4.6, Claude Opus 4.6, GPT-OSS 120B",
                    Buckets =
                    {
                        new QuotaBucket { BucketId = "3p-weekly", Window = "weekly", RemainingFraction = 1.0, ResetTime = resetWk },
                        new QuotaBucket { BucketId = "3p-5h", Window = "5h", RemainingFraction = 1.0, ResetTime = reset5h },
                    },
                },
            },
            Models = new List<ModelQuota>
            {
                new() { Name = "gemini-4-hydrogen-high", DisplayName = "Gemini 4 Hydrogen (High)", Percentage = 100, ResetTime = resetWk },
                new() { Name = "gemini-3.8-flash-high", DisplayName = "Gemini 3.8 Flash (High)", Percentage = 100, ResetTime = resetWk },
                new() { Name = "gemini-3.5-flash-lite", DisplayName = "Gemini 3.5 Flash Lite", Percentage = 100, ResetTime = reset5h },
                new() { Name = "claude-opus-4-6-thinking", DisplayName = "Claude Opus 4.6 (Thinking)", Percentage = 100, ResetTime = resetWk },
                new() { Name = "claude-sonnet-4-6", DisplayName = "Claude Sonnet 4.6 (Thinking)", Percentage = 100, ResetTime = resetWk },
                new() { Name = "gpt-oss-120b-medium", DisplayName = "GPT-OSS 120B (Medium)", Percentage = 100, ResetTime = resetWk },
            },
        };

        var legacyCaps = AccountCapabilityExtractor.Analyze(legacyPro);
        Assert.Equal("PRO", legacyCaps.EffectiveTier);
        Assert.False(legacyCaps.HasNextGenModels);
        Assert.True(legacyCaps.IsLegacyModelPlan);
        Assert.Equal("旧模型", legacyCaps.PlanGenerationLabel);
        Assert.Equal("legacy", legacyCaps.PlanGenerationKind);
        Assert.Equal(new[] { "Hydrogen" }, legacyCaps.Gemini4Elements);
        Assert.Contains(legacyCaps.Badges, b => b.Label == "Hydrogen · 3.8" && b.Kind == "muted");
        Assert.Contains(legacyCaps.Badges, b => b.Label == "Claude 4.6");
        Assert.Contains(legacyCaps.Badges, b => b.Label == "GPT-120B");
        Assert.False(legacyCaps.HasArgonQuota);
    }
}
