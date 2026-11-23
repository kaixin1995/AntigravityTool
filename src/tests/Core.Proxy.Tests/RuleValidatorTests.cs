using Core.Proxy.Rules;
using Xunit;

namespace Core.Proxy.Tests;

public class RuleValidatorTests
{
    [Theory]
    [InlineData(@"\\Antigravity\\.*", true)]
    [InlineData(@"language_server(\.exe)?$", true)]
    [InlineData(@"(^|\\)agy(\.exe)?$", true)]
    [InlineData("node.exe", true)]
    [InlineData(@"[()]+", true)]
    [InlineData(@"C:\\Program Files \(x86\)\\[a-z(]+", true)]
    public void ValidatePattern_ValidPatterns(string pattern, bool expectedValid)
    {
        var result = RuleValidator.ValidatePattern(pattern);
        Assert.Equal(expectedValid, result.Valid);
    }

    [Fact]
    public void SingleRegexEscape_MatchesWindowsExePath()
    {
        var dir = @"D:\Code\AntigravityTool\App";
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(dir);
        Assert.True(RuleValidator.ValidatePattern(pattern).Valid);
        Assert.Matches(pattern, @"D:\Code\AntigravityTool\App\AntigravityManager.exe");
    }

    [Theory]
    [InlineData("(unclosed", "括号")]
    [InlineData("extra)", "括号")]
    [InlineData("[unclosed", "方括号")]
    [InlineData(@"\p{L}+", "Unicode")]
    public void ValidatePattern_InvalidPatterns(string pattern, string errorPart)
    {
        var result = RuleValidator.ValidatePattern(pattern);
        Assert.False(result.Valid);
        Assert.Contains(errorPart, result.Error);
    }

    [Fact]
    public void ValidateRuleSet_CollectsAllErrors()
    {
        var errors = RuleValidator.ValidateRuleSet("测试组",
            new List<string> { "(bad", "good.exe" },
            new List<string> { "also[bad" });
        Assert.Equal(2, errors.Count);
    }
}

public class BuiltinRulesTests
{
    [Fact]
    public void AntigravityRuleSet_ContainsCoreProcessPatterns()
    {
        var rules = Core.Common.Config.BuiltinRules.Antigravity;
        Assert.Contains(rules.Handle, h => h.Contains("Antigravity"));
        Assert.Contains(rules.Handle, h => h.Contains("language_server"));
        Assert.Contains(rules.Handle, h => h.Contains("agy"));
        Assert.True(rules.IsBuiltin);
        Assert.Equal(Core.Common.Config.BuiltinRules.AntigravityId, rules.Id);
    }
}

public class ProxyRuleComposerTests
{
    private static Core.Common.Discovery.ClientDiscoveryResult SampleDiscovery => new(
        Desktop: new Core.Common.Discovery.ClientTargetDiscovery(
            Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
            @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe",
            new[] { @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe" },
            "已自动扫描发现"),
        Cli: new Core.Common.Discovery.ClientTargetDiscovery(
            Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
            @"C:\Users\me\.local\bin\agy.exe",
            new[] { @"C:\Users\me\.local\bin\agy.exe" },
            "已自动扫描发现"));

    [Fact]
    public void Compose_DesktopOnly_ExcludesCliRules()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = true;
        cfg.Proxy.Targets.ProxyCli = false;

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, SampleDiscovery, @"D:\Apps\AntigravityManager");

        Assert.Contains(composed.Handle, r => r.Source == "Desktop");
        Assert.DoesNotContain(composed.Handle, r => r.Source.Contains("CLI"));
        Assert.All(composed.Handle, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
        Assert.All(composed.Bypass, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
    }

    [Fact]
    public void Compose_CliOnly_ExcludesDesktopRulesAndProtectsSharedBinDir()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = true;

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, SampleDiscovery, @"D:\Apps\AntigravityManager");

        Assert.DoesNotContain(composed.Handle, r => r.Source.Contains("Desktop"));
        var cliRule = Assert.Single(composed.Handle, r => r.Source == "CLI");
        // ~/.local/bin 是共享目录：只能精确匹配 agy.exe，绝不能匹配同目录其他工具
        Assert.Matches(cliRule.Pattern, @"C:\Users\me\.local\bin\agy.exe");
        Assert.Matches(cliRule.Pattern, @"\Device\HarddiskVolume3\Users\me\.local\bin\agy.exe");
        Assert.DoesNotMatch(cliRule.Pattern, @"C:\Users\me\.local\bin\other-tool.exe");
    }

    [Fact]
    public void BuildRuleForClientPath_DedicatedDesktopDir_MatchesSubprocessAndDevicePath()
    {
        var pattern = ProxyRuleComposer.BuildRuleForClientPath(
            @"D:\Portable\Antigravity Desktop\Antigravity.exe", isCli: false);

        Assert.True(RuleValidator.ValidatePattern(pattern).Valid);
        Assert.Matches(pattern, @"D:\Portable\Antigravity Desktop\Antigravity.exe");
        Assert.Matches(pattern, @"d:\Portable\Antigravity Desktop\resources\bin\language_server.exe");
        Assert.Matches(pattern, @"\Device\HarddiskVolume4\Portable\Antigravity Desktop\Antigravity.exe");
        Assert.DoesNotMatch(pattern, @"D:\Portable\OtherApp\app.exe");
    }

    [Fact]
    public void ClientDiscovery_ManualFileAndFolderResolution()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "agm-disc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var exe = Path.Combine(tmp, "agy.exe");
            File.WriteAllBytes(exe, Array.Empty<byte>());

            // 填目录也能自动定位里面的 agy.exe
            var byDir = Core.Common.Discovery.ClientDiscoveryService.DiscoverCli(tmp);
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualValid, byDir.Status);
            Assert.Equal(exe, byDir.PrimaryPath, ignoreCase: true);

            // 填不存在的路径明确报 ManualMissing
            var missing = Core.Common.Discovery.ClientDiscoveryService.DiscoverCli(Path.Combine(tmp, "nope.exe"));
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualMissing, missing.Status);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Compose_SelfExeBypass_ExactMatchAndDoesNotBypassSiblingClients()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = true;
        cfg.Proxy.Targets.ProxyCli = true;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy, SampleDiscovery, @"D:\SharedTools\AntigravityManager.exe");

        var selfBypass = Assert.Single(composed.Bypass, r => r.Source == "防回环");
        Assert.True(RuleValidator.ValidatePattern(selfBypass.Pattern).Valid);
        Assert.Matches(selfBypass.Pattern, @"D:\SharedTools\AntigravityManager.exe");
        Assert.Matches(selfBypass.Pattern, @"\Device\HarddiskVolume2\SharedTools\AntigravityManager.exe");
        // 同目录下的其他客户端绝不能被防回环规则误绕过
        Assert.DoesNotMatch(selfBypass.Pattern, @"D:\SharedTools\Antigravity.exe");
        Assert.DoesNotMatch(selfBypass.Pattern, @"D:\SharedTools\agy.exe");
    }

    [Fact]
    public void Compose_BothTargetsDisabled_NoClientHandlesAreForced()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy, SampleDiscovery, @"D:\Apps\AntigravityManager.exe");

        Assert.Empty(composed.Handle);
        Assert.Contains(composed.Bypass, r => r.Source == "防回环");
    }

    [Fact]
    public void DiscoverInstalledClients_DistinguishesClassicVsIdeAndRequiresActualExecutable()
    {
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"C:\Users\me\AppData\Local\Programs\antigravity\Antigravity.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"C:\Users\me\AppData\Local\Programs\Antigravity IDE\Antigravity IDE.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"D:\Apps\antigravity-ide\antigravity-ide.exe"));

        var tmp = Path.Combine(Path.GetTempPath(), "agm-inst-" + Guid.NewGuid().ToString("N"));
        var classicDir = Path.Combine(tmp, "Classic");
        var emptyIdeDir = Path.Combine(tmp, "EmptyIde");
        Directory.CreateDirectory(classicDir);
        Directory.CreateDirectory(emptyIdeDir);
        try
        {
            var classicExe = Path.Combine(classicDir, "Antigravity.exe");
            File.WriteAllBytes(classicExe, Array.Empty<byte>());

            var cfg = new Core.Common.Config.AppConfig();
            cfg.Paths.ClassicExecutable = classicExe;
            cfg.Paths.IdeExecutable = emptyIdeDir; // 仅空目录无可执行文件，绝不能判定为已安装
            cfg.Paths.CliExecutable = Path.Combine(tmp, "missing-agy.exe");

            var discovered = Core.Common.Discovery.ClientDiscoveryService.DiscoverInstalledClients(cfg);
            Assert.True(discovered.Classic.IsFound);
            Assert.Equal(classicExe, discovered.Classic.PrimaryPath, ignoreCase: true);
            Assert.False(discovered.Ide.IsFound);
            Assert.False(discovered.Cli.IsFound);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
