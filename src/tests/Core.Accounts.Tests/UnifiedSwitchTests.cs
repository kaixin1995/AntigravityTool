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
}
