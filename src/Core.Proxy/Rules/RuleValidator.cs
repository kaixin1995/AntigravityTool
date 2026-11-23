using System.Text.RegularExpressions;

namespace Core.Proxy.Rules;

public record RuleValidationResult(bool Valid, string? Error = null);

/// <summary>
/// 进程路径正则校验（C++ std::wregex 子集）。
/// 对齐 netch NFController.CheckRules 思路：拦截明显非法表达式，避免 aio_dial 阶段被 C++ 侧拒绝。
/// </summary>
public static partial class RuleValidator
{
    public static RuleValidationResult ValidatePattern(string pattern, bool isBypass = false)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return new RuleValidationResult(false, "模式为空");

        if (pattern.Length > 512)
            return new RuleValidationResult(false, "模式过长（>512 字符）");

        // C++ std::wregex (ECMAScript 方言) 不支持 .NET 专有语法
        if (pattern.Contains(@"\p{") || pattern.Contains(@"\P{"))
            return new RuleValidationResult(false, "C++ 正则不支持 Unicode 属性类 \\p{...}");

        // 括号配对检查（正确区分字符类 [...] 与转义）
        int paren = 0, brace = 0;
        bool inCharClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) { i++; continue; }
            if (inCharClass)
            {
                if (c == ']') inCharClass = false;
                continue;
            }
            switch (c)
            {
                case '[': inCharClass = true; break;
                case '(': paren++; break;
                case ')':
                    paren--;
                    if (paren < 0) return new RuleValidationResult(false, "括号不匹配：多余的 )");
                    break;
                case '{': brace++; break;
                case '}': if (brace > 0) brace--; break;
            }
        }
        if (paren != 0) return new RuleValidationResult(false, "括号不匹配：缺少 )");
        if (inCharClass) return new RuleValidationResult(false, "方括号不匹配：缺少 ]");
        if (brace != 0) return new RuleValidationResult(false, "花括号不匹配：缺少 }");

        // 用 .NET 正则做一次粗略可编译性检查（二者语法交集很大；不匹配项给警告级通过）
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200));
        }
        catch (Exception ex)
        {
            return new RuleValidationResult(false, $"正则无法解析：{ex.Message}");
        }

        return new RuleValidationResult(true);
    }

    /// <summary>校验整个规则组（Handle + Bypass 全部条目）。</summary>
    public static List<RuleValidationResult> ValidateRuleSet(string name, IReadOnlyList<string> handle, IReadOnlyList<string> bypass)
    {
        var results = new List<RuleValidationResult>();
        foreach (var h in handle)
        {
            var r = ValidatePattern(h);
            if (!r.Valid) results.Add(new RuleValidationResult(false, $"[{name}] Handle「{h}」：{r.Error}"));
        }
        foreach (var b in bypass)
        {
            var r = ValidatePattern(b, isBypass: true);
            if (!r.Valid) results.Add(new RuleValidationResult(false, $"[{name}] Bypass「{b}」：{r.Error}"));
        }
        return results;
    }
}
