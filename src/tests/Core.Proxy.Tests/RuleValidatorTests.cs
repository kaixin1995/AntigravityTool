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
