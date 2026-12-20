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

    [Fact]
    public void Compose_ClaudeAndCodexEnabled_GeneratesValidAndAccurateRules()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;
        cfg.Proxy.Targets.ProxyClaudeDesktop = true;
        cfg.Proxy.Targets.ProxyClaudeCli = true;
        cfg.Proxy.Targets.ProxyCodexDesktop = true;
        cfg.Proxy.Targets.ProxyCodexCli = true;

        var discovery = new Core.Common.Discovery.ClientDiscoveryResult(
            Desktop: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            Cli: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            ClaudeDesktop: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\AppData\Local\AnthropicClaude\app-1.2.0\claude.exe",
                new[] { @"C:\Users\me\AppData\Local\AnthropicClaude\app-1.2.0\claude.exe" },
                "已自动扫描发现"),
            ClaudeCli: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\.local\bin\claude.exe",
                new[] { @"C:\Users\me\.local\bin\claude.exe" },
                "已自动发现原生二进制"),
            CodexDesktop: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.42.0_x64__abc123\app\Codex.exe",
                new[] { @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.42.0_x64__abc123\app\Codex.exe" },
                "已自动扫描发现"),
            CodexCli: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe",
                new[] { @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe" },
                "已自动发现原生二进制"));

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, discovery, @"D:\Apps\AntigravityManager.exe");

        Assert.All(composed.Handle, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
        Assert.All(composed.Bypass, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));

        Assert.Contains(composed.Handle, r => r.Source == "Claude Desktop");
        Assert.Contains(composed.Handle, r => r.Source == "Claude Code CLI");
        Assert.Contains(composed.Handle, r => r.Source == "Codex Desktop");
        Assert.Contains(composed.Handle, r => r.Source == "Codex CLI");

        // Claude Code CLI 在 ~/.local/bin 下仅精确匹配 claude.exe，绝不误伤同目录工具
        var claudeCliRule = Assert.Single(composed.Handle, r => r.Source == "Claude Code CLI");
        Assert.Matches(claudeCliRule.Pattern, @"C:\Users\me\.local\bin\claude.exe");
        Assert.Matches(claudeCliRule.Pattern, @"\Device\HarddiskVolume3\Users\me\.local\bin\claude.exe");
        Assert.DoesNotMatch(claudeCliRule.Pattern, @"C:\Users\me\.local\bin\python.exe");

        // Codex Desktop MSIX 兜底正则跨版本哈希升级依然生效
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackMsixPattern,
            @"\Device\HarddiskVolume3\Program Files\WindowsApps\OpenAI.Codex_2.9.99.0_x64__newHash\app\Codex.exe");

        // Codex CLI 精确命中 npm vendor 里的原生 codex.exe，绝不拦截 node.exe
        var codexCliRule = Assert.Single(composed.Handle, r => r.Source == "Codex CLI");
        Assert.Matches(codexCliRule.Pattern,
            @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe");
        Assert.DoesNotMatch(codexCliRule.Pattern, @"C:\Program Files\nodejs\node.exe");
    }

    [Fact]
    public void Compose_ClaudeCliOnly_SkipsNpmCmdAndDoesNotInterceptClaudeDesktop()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;
        cfg.Proxy.Targets.ProxyClaudeDesktop = false;
        cfg.Proxy.Targets.ProxyClaudeCli = true;

        var discovery = new Core.Common.Discovery.ClientDiscoveryResult(
            Desktop: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            Cli: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            ClaudeCli: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\AppData\Roaming\npm\claude.cmd",
                new[] { @"C:\Users\me\AppData\Roaming\npm\claude.cmd" },
                "检测到 npm 脚本版",
                IsNpmWrapperOnly: true));

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, discovery, @"D:\Apps\AntigravityManager.exe");

        // 绝不能为 .cmd 或 node.exe 生成拦截规则
        Assert.DoesNotContain(composed.Handle, r => r.Pattern.Contains("claude\\.cmd", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(composed.Handle, r => r.Pattern.Contains("node", StringComparison.OrdinalIgnoreCase));
        // 仅开启 Claude Code CLI 时，兜底规则命中 .local\bin\claude.exe 但绝不误伤 Claude Desktop
        Assert.Contains(composed.Handle, r => System.Text.RegularExpressions.Regex.IsMatch(
            @"C:\Users\me\.local\bin\claude.exe", r.Pattern));
        Assert.DoesNotContain(composed.Handle, r => System.Text.RegularExpressions.Regex.IsMatch(
            @"C:\Users\me\AppData\Local\AnthropicClaude\app-1.0.0\claude.exe", r.Pattern));
    }

    [Fact]
    public void ClientDiscovery_ResolvesCodexNativeBinaryInsideNpmAndDistinguishesPaths()
    {
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsClaudeDesktopPath(@"C:\Users\me\AppData\Local\AnthropicClaude\claude.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsClaudeDesktopPath(@"C:\Users\me\.local\bin\claude.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0_x64__abc\app\Codex.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Users\me\.cargo\bin\codex.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Users\me\AppData\Roaming\npm\claude.cmd"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Program Files\nodejs\node.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Users\me\.local\bin\claude.exe"));

        var tmp = Path.Combine(Path.GetTempPath(), "agm-codex-npm-" + Guid.NewGuid().ToString("N"));
        var nativeDir = Path.Combine(tmp, "node_modules", "@openai", "codex", "vendor", "x86_64-pc-windows-msvc", "codex");
        Directory.CreateDirectory(nativeDir);
        try
        {
            var nativeExe = Path.Combine(nativeDir, "codex.exe");
            var cmdShim = Path.Combine(tmp, "codex.cmd");
            File.WriteAllBytes(nativeExe, Array.Empty<byte>());
            File.WriteAllText(cmdShim, "@echo off");

            var discovered = Core.Common.Discovery.ClientDiscoveryService.DiscoverCodexCli(cmdShim);
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualValid, discovered.Status);
            Assert.False(discovered.IsNpmWrapperOnly);
            Assert.Equal(nativeExe, discovered.PrimaryPath, ignoreCase: true);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void ProxyTargetsConfig_LegacyJsonDeserialization_PreservesDefaults()
    {
        const string legacyJson = """{"ProxyDesktop":true,"ProxyCli":false}""";
        var parsed = System.Text.Json.JsonSerializer.Deserialize<Core.Common.Config.ProxyTargetsConfig>(legacyJson)!;
        Assert.True(parsed.ProxyDesktop);
        Assert.False(parsed.ProxyCli);
        Assert.False(parsed.ProxyClaudeDesktop);
        Assert.False(parsed.ProxyClaudeCli);
        Assert.False(parsed.ProxyCodexDesktop);
        Assert.False(parsed.ProxyCodexCli);
        Assert.Equal(1, parsed.CountEnabled());
    }

    [Fact]
    public void ClaudeFolderRules_CoversAllDedicatedDirectoriesAndVersionBinaries_WithoutTouchingSharedBinSiblings()
    {
        // 1. 校验 ToolPluginRegistry 与 ProxyRuleComposer 的兜底常量集合完全一致且均通过 C++ std::wregex 校验
        var claudeManifest = Core.Common.Tools.ToolPluginRegistry.FindBuiltin(Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId)!;
        var desktopTarget = Assert.Single(claudeManifest.Targets, t => t.TargetKey == "claude-desktop");
        var cliTarget = Assert.Single(claudeManifest.Targets, t => t.TargetKey == "claude-cli");

        var expectedDesktopPatterns = new[]
        {
            ProxyRuleComposer.ClaudeDesktopFallbackDirPattern,
            ProxyRuleComposer.ClaudeDesktopFallbackMsixPattern,
            ProxyRuleComposer.ClaudeDesktopFallbackFolderPattern,
            ProxyRuleComposer.ClaudeDesktopFallbackAppDataPattern,
            ProxyRuleComposer.ClaudeDesktopFallbackProgramDirPattern,
        };
        var expectedCliPatterns = new[]
        {
            ProxyRuleComposer.ClaudeCliFallbackDirPattern,
            ProxyRuleComposer.ClaudeCliFallbackPathPattern,
            ProxyRuleComposer.ClaudeCliFallbackExePattern,
        };

        Assert.Equal(expectedDesktopPatterns, desktopTarget.FallbackHandlePatterns);
        Assert.Equal(expectedCliPatterns, cliTarget.FallbackHandlePatterns);
        Assert.All(expectedDesktopPatterns.Concat(expectedCliPatterns),
            p => Assert.True(RuleValidator.ValidatePattern(p).Valid, p));

        // 2. 开启 Claude Desktop + Claude CLI 后，所有专属文件夹下任意进程（含版本号二进制）均 100% 命中
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;
        cfg.Proxy.Targets.ProxyClaudeDesktop = true;
        cfg.Proxy.Targets.ProxyClaudeCli = true;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy,
            new Core.Common.Discovery.ClientDiscoveryResult(
                Core.Common.Discovery.ClientTargetDiscovery.Empty(),
                Core.Common.Discovery.ClientTargetDiscovery.Empty()),
            @"D:\Apps\AntigravityManager.exe");

        bool MatchesAny(string path) =>
            composed.Handle.Any(r => System.Text.RegularExpressions.Regex.IsMatch(path, r.Pattern));

        var mustMatchPaths = new[]
        {
            @"C:\Users\me\AppData\Local\AnthropicClaude\app-1.2.0\claude.exe",
            @"C:\Users\me\AppData\Local\AnthropicClaude\Update.exe",
            @"C:\Users\me\AppData\Roaming\Claude\claude-code\2.1.76\claude.exe",
            @"C:\Users\me\AppData\Roaming\Claude\Claude Extensions\helper.exe",
            @"C:\Users\me\AppData\Local\Claude\helper.exe",
            @"C:\Program Files\WindowsApps\Anthropic.Claude_1.0.0_x64__abc\app\Claude.exe",
            @"C:\Program Files\Claude\Claude.exe",
            @"C:\Users\me\.local\share\claude\versions\2.1.76.exe",
            @"\Device\HarddiskVolume3\Users\me\.local\share\claude\versions\2.1.76.exe",
            @"C:\Users\me\.claude\local\claude.exe",
            @"C:\Users\me\.claude\plugins\tool.exe",
            @"C:\Users\me\AppData\Local\Programs\claude-code\ripgrep.exe",
            @"C:\Users\me\scoop\apps\claude-code\current\helper.exe",
            @"C:\Users\me\.local\bin\claude.exe",
        };
        foreach (var path in mustMatchPaths)
            Assert.True(MatchesAny(path), $"应命中 Claude 文件夹代理规则但未命中：{path}");

        // 3. 公共共享目录中的非 Claude 程序绝不被误拦
        Assert.False(MatchesAny(@"C:\Users\me\.local\bin\python.exe"));
        Assert.False(MatchesAny(@"C:\Users\me\scoop\shims\git.exe"));

        // 4. BuildRuleForClientPath 自动将子目录路径提升为最外层专属根文件夹
        var customCliRule = ProxyRuleComposer.BuildRuleForClientPath(@"D:\MyTools\ClaudeCode\bin\claude.exe", isCli: true);
        Assert.True(RuleValidator.ValidatePattern(customCliRule).Valid);
        Assert.Matches(customCliRule, @"D:\MyTools\ClaudeCode\bin\claude.exe");
        Assert.Matches(customCliRule, @"D:\MyTools\ClaudeCode\other\helper.exe");
        Assert.DoesNotMatch(customCliRule, @"D:\MyTools\OtherApp\app.exe");

        var versionRule = ProxyRuleComposer.BuildRuleForClientPath(@"C:\Users\me\.local\share\claude\versions\2.1.76.exe", isCli: true);
        Assert.Matches(versionRule, @"C:\Users\me\.local\share\claude\versions\2.2.0.exe");

        var squirrelRule = ProxyRuleComposer.BuildRuleForClientPath(@"C:\Users\me\AppData\Local\AnthropicClaude\app-1.2.0\claude.exe", isCli: false);
        Assert.Matches(squirrelRule, @"C:\Users\me\AppData\Local\AnthropicClaude\Update.exe");
        Assert.Matches(squirrelRule, @"C:\Users\me\AppData\Local\AnthropicClaude\app-1.3.0\claude.exe");

        // 用户名恰巧叫 claude 时绝不整目录拦截 C:\Users\claude
        var userClaudeBin = ProxyRuleComposer.BuildRuleForClientPath(@"C:\Users\claude\.local\bin\claude.exe", isCli: true);
        Assert.Matches(userClaudeBin, @"C:\Users\claude\.local\bin\claude.exe");
        Assert.DoesNotMatch(userClaudeBin, @"C:\Users\claude\Desktop\other.exe");
    }
}
