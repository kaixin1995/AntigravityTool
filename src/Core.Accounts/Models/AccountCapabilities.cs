using System.Text.RegularExpressions;

namespace Core.Accounts.Models;

/// <summary>账号可拉取模型的能力徽章（如 ✦ Hydrogen、Claude 5.5、Claude 4.6、GPT-120B）。</summary>
public record ModelCapabilityBadge(string Label, string Kind, string Tooltip)
{
    public string BgColor => Kind switch
    {
        "purple" => "#24a855f7",
        "amber" => "#24f59e0b",
        "teal" => "#2210b981",
        "info" => "#2438bdf8",
        _ => "#2094a3b8",
    };

    public string FgColor => Kind switch
    {
        "purple" => "#c084fc",
        "amber" => "#f59e0b",
        "teal" => "#10b981",
        "info" => "#38bdf8",
        _ => "#94a3b8",
    };

    public string BorderColor => Kind switch
    {
        "purple" => "#44a855f7",
        "amber" => "#44f59e0b",
        "teal" => "#4010b981",
        "info" => "#4438bdf8",
        _ => "#3394a3b8",
    };
}

/// <summary>Argon / Neon 独立档位小标签（High / Med / Low）。</summary>
public record EffortChip(string Label, string BgColor, string FgColor);

/// <summary>账号模型能力与配额分组的完整解析结果（供账号列表、仪表盘与单元测试共用）。</summary>
public sealed record AccountCapabilitySummary(
    string EffectiveTier,
    IReadOnlyList<ModelCapabilityBadge> Badges,
    string ModelsTooltip,
    string GeminiVersionTitle,
    string ClaudeVersionTitle,
    bool HasArgonQuota,
    string ArgonTitle,
    IReadOnlyList<EffortChip> ArgonEffortChips,
    int ArgonPct,
    string ArgonResetTime);

/// <summary>从 Account.Models 与 Account.QuotaGroups 动态提取可拉取模型标签、版本标题与 Argon/Neon 独立配额。</summary>
public static class AccountCapabilityExtractor
{
    private static readonly Regex ClaudeIdRegex = new(@"claude-(?:opus|sonnet|haiku)-(\d+)[-.](\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ClaudeDisplayRegex = new(@"Claude\s+(?:Opus|Sonnet|Haiku)\s+(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GptSizeRegex = new(@"gpt-(?:oss-)?(\d+b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GeminiVerRegex = new(@"gemini-(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static AccountCapabilitySummary Analyze(Account account)
    {
        var effectiveTier = SubscriptionTier.Resolve(
            !string.IsNullOrWhiteSpace(account.RawTier) ? account.RawTier : account.SubscriptionTier,
            account.Token.IsGcpTos);

        var models = account.Models ?? new List<ModelQuota>();
        var badges = new List<ModelCapabilityBadge>();

        // 1. Hydrogen / Gemini 4 能力徽章
        var hydrogenModels = models.Where(m =>
            ContainsCI(m.Name, "hydrogen") || ContainsCI(m.DisplayName, "hydrogen")).ToList();
        var gemini4Models = models.Where(m =>
            ContainsCI(m.Name, "gemini-4") || ContainsCI(m.DisplayName, "gemini 4")).ToList();

        if (hydrogenModels.Count > 0)
        {
            badges.Add(new ModelCapabilityBadge(
                "✦ Hydrogen",
                "purple",
                "已解锁 Gemini 4 Hydrogen 系列：" + FormatModelNames(hydrogenModels)));
        }
        else if (gemini4Models.Count > 0)
        {
            badges.Add(new ModelCapabilityBadge(
                "✦ Gemini 4",
                "purple",
                "已解锁 Gemini 4 系列：" + FormatModelNames(gemini4Models)));
        }

        // 2. Claude 版本徽章（如 Claude 5.5 / Claude 4.6）
        var claudeModels = models.Where(m =>
            m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
            || ContainsCI(m.DisplayName, "claude")).ToList();
        string? claudeVerLabel = null;
        if (claudeModels.Count > 0)
        {
            var bestVer = claudeModels
                .Select(ExtractClaudeVersion)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .OrderByDescending(v => v.Major)
                .ThenByDescending(v => v.Minor)
                .FirstOrDefault();

            claudeVerLabel = bestVer.Major > 0 ? $"Claude {bestVer.Major}.{bestVer.Minor}" : "Claude";
            badges.Add(new ModelCapabilityBadge(
                claudeVerLabel,
                "amber",
                "可用 Claude 模型：" + FormatModelNames(claudeModels)));
        }

        // 3. GPT 徽章（如 GPT-120B）
        var gptModels = models.Where(m =>
            m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
            || ContainsCI(m.DisplayName, "gpt")).ToList();
        bool hasGpt = gptModels.Count > 0;
        if (hasGpt)
        {
            string? gptSize = null;
            foreach (var gm in gptModels)
            {
                var match = GptSizeRegex.Match(gm.Name);
                if (match.Success)
                {
                    gptSize = match.Groups[1].Value.ToUpperInvariant();
                    break;
                }
            }
            var gptLabel = gptSize is not null ? $"GPT-{gptSize}" : "GPT";
            badges.Add(new ModelCapabilityBadge(
                gptLabel,
                "teal",
                "可用 GPT 模型：" + FormatModelNames(gptModels)));
        }

        // 4. 动态提取 Gemini / Claude 配额栏版本标题
        var geminiVersions = models
            .Where(m => m.Name.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                        && !ContainsCI(m.Name, "image"))
            .Select(m => GeminiVerRegex.Match(m.Name))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(ParseVersionNumber)
            .Take(2)
            .ToList();

        var geminiTitle = geminiVersions.Count switch
        {
            >= 2 => $"Gemini {geminiVersions[0]} / {geminiVersions[1]}",
            1 => $"Gemini {geminiVersions[0]}",
            _ => "Gemini",
        };

        var claudeTitle = (claudeVerLabel, hasGpt) switch
        {
            (not null, true) => $"{claudeVerLabel} / GPT",
            (not null, false) => claudeVerLabel,
            (null, true) => "GPT",
            _ => "Claude / GPT",
        };

        // 5. 若无高级徽章但有 Gemini 模型，给一个清晰的基础模型徽章
        if (badges.Count == 0 && geminiVersions.Count > 0)
        {
            badges.Add(new ModelCapabilityBadge(
                $"Gemini {geminiVersions[0]}",
                "info",
                "可用 Gemini 模型：" + FormatModelNames(models)));
        }

        // 6. 独立 Argon / Neon 周配额组识别
        var argonGroup = account.QuotaGroups.FirstOrDefault(g =>
            ContainsCI(g.DisplayName, "argon")
            || ContainsCI(g.DisplayName, "neon")
            || g.Buckets.Any(b => ContainsCI(b.BucketId, "argon") || ContainsCI(b.BucketId, "neon")));

        var argonModels = models.Where(m => ContainsCI(m.Name, "argon") || ContainsCI(m.DisplayName, "argon")).ToList();
        var neonModels = models.Where(m => ContainsCI(m.Name, "neon") || ContainsCI(m.DisplayName, "neon")).ToList();
        bool hasArgon = argonGroup is not null || argonModels.Count > 0 || neonModels.Count > 0;

        string argonTitle = (argonModels.Count > 0 || (argonGroup is not null && ContainsCI(argonGroup.DisplayName, "argon")), neonModels.Count > 0) switch
        {
            (true, true) => "Gemini 4 Argon / Neon 周配额",
            (false, true) => "Gemini 4 Neon 周配额",
            _ => "Gemini 4 Argon 周配额",
        };

        var effortSource = argonModels.Count > 0 ? argonModels : neonModels;
        var effortChips = new List<EffortChip>();
        if (effortSource.Any(m => ContainsCI(m.Name, "-high") || ContainsCI(m.DisplayName, "(High)")))
            effortChips.Add(new EffortChip("High", "#28a855f7", "#c084fc"));
        if (effortSource.Any(m => ContainsCI(m.Name, "-medium") || ContainsCI(m.DisplayName, "(Medium)")))
            effortChips.Add(new EffortChip("Med", "#286366f1", "#818cf8"));
        if (effortSource.Any(m => ContainsCI(m.Name, "-low") || ContainsCI(m.DisplayName, "(Low)")))
            effortChips.Add(new EffortChip("Low", "#283b82f6", "#60a5fa"));

        var argonBucket = argonGroup?.Buckets.FirstOrDefault(b =>
                ContainsCI(b.Window, "week") || ContainsCI(b.BucketId, "week"))
            ?? argonGroup?.Buckets.FirstOrDefault();

        int argonPct = argonBucket?.Percentage
            ?? (argonModels.Count > 0 ? argonModels.Min(m => m.Percentage)
                : neonModels.Count > 0 ? neonModels.Min(m => m.Percentage) : -1);
        string argonReset = argonBucket?.ResetTime
            ?? argonModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ResetTime))?.ResetTime
            ?? neonModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ResetTime))?.ResetTime
            ?? "";

        // 7. 完整模型悬浮清单
        string modelsTooltip = models.Count == 0
            ? "暂无已拉取的模型目录，请点击「刷新额度」拉取"
            : $"共 {models.Count} 个可用模型：\n" + string.Join("\n",
                models
                    .OrderBy(m => m.DisplayName ?? m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => $"• {(string.IsNullOrWhiteSpace(m.DisplayName) ? m.Name : m.DisplayName)}（{m.Percentage}%）")
                    .Distinct());

        return new AccountCapabilitySummary(
            effectiveTier,
            badges,
            modelsTooltip,
            geminiTitle,
            claudeTitle,
            hasArgon,
            argonTitle,
            effortChips,
            argonPct,
            argonReset);
    }

    /// <summary>紧凑重置倒计时格式（对齐参考图：5d 2h / 6d 21h / 2h 19m / 0h 0m）。</summary>
    public static string FormatShortCountdown(string? resetTime)
    {
        if (string.IsNullOrWhiteSpace(resetTime)) return "";
        if (!DateTimeOffset.TryParse(resetTime, out var target)) return "";
        var delta = target - DateTimeOffset.UtcNow;
        if (delta <= TimeSpan.Zero) return "0h 0m";
        if (delta.TotalDays >= 1) return $"{(int)delta.TotalDays}d {delta.Hours}h";
        return $"{(int)delta.TotalHours}h {delta.Minutes}m";
    }

    private static (int Major, int Minor)? ExtractClaudeVersion(ModelQuota m)
    {
        var idMatch = ClaudeIdRegex.Match(m.Name);
        if (idMatch.Success
            && int.TryParse(idMatch.Groups[1].Value, out int maj)
            && int.TryParse(idMatch.Groups[2].Value, out int min))
            return (maj, min);

        if (!string.IsNullOrWhiteSpace(m.DisplayName))
        {
            var dispMatch = ClaudeDisplayRegex.Match(m.DisplayName);
            if (dispMatch.Success
                && int.TryParse(dispMatch.Groups[1].Value, out maj)
                && int.TryParse(dispMatch.Groups[2].Value, out min))
                return (maj, min);
        }
        return null;
    }

    private static double ParseVersionNumber(string raw)
        => double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static bool ContainsCI(string? text, string token)
        => !string.IsNullOrEmpty(text) && text.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static string FormatModelNames(IEnumerable<ModelQuota> models)
        => string.Join("、", models
            .Select(m => string.IsNullOrWhiteSpace(m.DisplayName) ? m.Name : m.DisplayName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8));
}
