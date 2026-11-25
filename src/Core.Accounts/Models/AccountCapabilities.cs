using System.Text.RegularExpressions;

namespace Core.Accounts.Models;

/// <summary>账号可拉取模型的能力徽章（如 ✦ Carbon、✦ Argon/Neon/H、Claude 5.5、Claude 4.6、GPT-120B、Gemini 3.8）。</summary>
public record ModelCapabilityBadge(string Label, string Kind, string Tooltip)
{
    public string BgColor => Kind switch
    {
        "rose" => "#28f43f5e",
        "purple" => "#24a855f7",
        "amber" => "#24f59e0b",
        "teal" => "#2210b981",
        "info" => "#2438bdf8",
        _ => "#2094a3b8",
    };

    public string FgColor => Kind switch
    {
        "rose" => "#fb7185",
        "purple" => "#c084fc",
        "amber" => "#f59e0b",
        "teal" => "#10b981",
        "info" => "#38bdf8",
        _ => "#94a3b8",
    };

    public string BorderColor => Kind switch
    {
        "rose" => "#50f43f5e",
        "purple" => "#44a855f7",
        "amber" => "#44f59e0b",
        "teal" => "#4010b981",
        "info" => "#4438bdf8",
        _ => "#3394a3b8",
    };
}

/// <summary>独立 Argon 配额组档位小标签（仅当服务端仍返回独立 Argon 分组时启用）。</summary>
public record EffortChip(string Label, string BgColor, string FgColor);

/// <summary>
/// 账号模型能力、新老套餐代际标准与配额分组的完整解析结果：
/// - 新模型套餐标准（HasNextGenModels = true）：已解锁 Gemini 4 系列（Carbon / Argon / Neon / Hydrogen）或 Claude 5.5；
/// - 旧模型套餐标准（IsLegacyModelPlan = true）：已拉取模型目录，但仅含上一代 Gemini 3.8 / 3.5 与 Claude 4.6；
/// - 配额池合并策略：Google 已将 Gemini 4 全系（Carbon/Argon/Neon/Hydrogen）与 3.8 合并进统一 [Gemini Models] 双桶池，
///   仅当服务端显式返回独立 Argon QuotaGroup 时才开启 HasArgonQuota，彻底消除重复的假第 3 条配额栏。
/// </summary>
public sealed record AccountCapabilitySummary(
    string EffectiveTier,
    bool HasNextGenModels,
    bool IsLegacyModelPlan,
    string PlanGenerationLabel,
    string PlanGenerationKind,
    string PlanGenerationTooltip,
    IReadOnlyList<string> Gemini4Elements,
    IReadOnlyList<ModelCapabilityBadge> Badges,
    string ModelsTooltip,
    string GeminiVersionTitle,
    string ClaudeVersionTitle,
    bool HasArgonQuota,
    string ArgonTitle,
    IReadOnlyList<EffortChip> ArgonEffortChips,
    int ArgonPct,
    string ArgonResetTime);

/// <summary>从 Account.Models 与 Account.QuotaGroups 动态提取新老模型套餐代际、模型徽章与双池版本标题。</summary>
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
        var groups = account.QuotaGroups ?? new List<QuotaGroup>();
        var badges = new List<ModelCapabilityBadge>();

        // 1. 识别 Gemini 4 各元素代号模型（Carbon / Argon / Neon / Hydrogen）
        var carbonModels = models.Where(m =>
            ContainsCI(m.Name, "carbon") || ContainsCI(m.DisplayName, "carbon")
            || string.Equals(m.Name, "gemini-pro-orchestrator", StringComparison.OrdinalIgnoreCase)).ToList();
        var argonModels = models.Where(m =>
            ContainsCI(m.Name, "argon") || ContainsCI(m.DisplayName, "argon")
            || ContainsCI(m.Name, "orchestrator-g1-pro")).ToList();
        var neonModels = models.Where(m =>
            ContainsCI(m.Name, "neon") || ContainsCI(m.DisplayName, "neon")).ToList();
        var hydrogenModels = models.Where(m =>
            ContainsCI(m.Name, "hydrogen") || ContainsCI(m.DisplayName, "hydrogen")).ToList();
        var gemini4Models = models.Where(m =>
            ContainsCI(m.Name, "gemini-4") || ContainsCI(m.DisplayName, "gemini 4")
            || ContainsCI(m.Name, "orchestrator")).ToList();

        var g4Elements = new List<string>();
        if (carbonModels.Count > 0) g4Elements.Add("Carbon");
        if (argonModels.Count > 0) g4Elements.Add("Argon");
        if (neonModels.Count > 0) g4Elements.Add("Neon");
        if (hydrogenModels.Count > 0) g4Elements.Add("Hydrogen");

        bool groupMentionsG4 = groups.Any(g => ContainsCI(g.DisplayName, "gemini 4") || ContainsCI(g.Description, "gemini 4"));
        bool hasGemini4 = g4Elements.Count > 0 || gemini4Models.Count > 0 || groupMentionsG4;

        // 区分新老套餐的唯一核心指标：是否拥有 Gemini 4 Argon 或 Gemini 4 Neon
        // （Google 默认向新老套餐均下放了基础的 Gemini 4 Hydrogen，因此仅含 Hydrogen 不代表新模型套餐）
        bool groupMentionsArgonOrNeon = groups.Any(g =>
            ContainsCI(g.DisplayName, "argon") || ContainsCI(g.Description, "argon")
            || ContainsCI(g.DisplayName, "neon") || ContainsCI(g.Description, "neon"));
        bool hasArgonOrNeon = argonModels.Count > 0 || neonModels.Count > 0 || groupMentionsArgonOrNeon;

        // 2. 识别 Claude 模型与最高版本号（如 Claude 5.5 vs Claude 4.6）
        var claudeModels = models.Where(m =>
            m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
            || ContainsCI(m.DisplayName, "claude")).ToList();
        (int Major, int Minor) bestClaudeVer = default;
        string? claudeVerLabel = null;
        if (claudeModels.Count > 0)
        {
            bestClaudeVer = claudeModels
                .Select(ExtractClaudeVersion)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .OrderByDescending(v => v.Major)
                .ThenByDescending(v => v.Minor)
                .FirstOrDefault();

            claudeVerLabel = bestClaudeVer.Major > 0 ? $"Claude {bestClaudeVer.Major}.{bestClaudeVer.Minor}" : "Claude";
        }
        bool hasClaude5Plus = bestClaudeVer.Major >= 5
            || groups.Any(g => ContainsCI(g.Description, "claude opus 5") || ContainsCI(g.Description, "claude sonnet 5"));

        // 3. 新老套餐是否有新模型的核心判定标准（严格以 Argon / Neon 为准）
        bool hasNextGenModels = hasArgonOrNeon;
        bool isLegacyModelPlan = !hasNextGenModels && models.Count > 0;

        string planGenLabel = "";
        string planGenKind = "muted";
        string planGenTooltip = "尚未拉取该账号的模型目录，请点击「刷新」获取";
        if (hasNextGenModels)
        {
            planGenLabel = "✦ 新模型";
            planGenKind = "nextgen";
            var g4Desc = g4Elements.Count > 0 ? $"Gemini 4（{string.Join(" / ", g4Elements)}）" : "Gemini 4 Argon / Neon";
            var cDesc = claudeVerLabel is not null ? $" + {claudeVerLabel}" : "";
            planGenTooltip = $"新一代模型套餐（已解锁 Argon / Neon 专享模型）：包含 {g4Desc}{cDesc}（共 {models.Count} 个可用模型）";
        }
        else if (isLegacyModelPlan)
        {
            planGenLabel = "旧模型";
            planGenKind = "legacy";
            var baseGDesc = hydrogenModels.Count > 0 ? "默认基础 Hydrogen 与 Gemini 3.8 / 3.5" : "Gemini 3.8 / 3.5";
            var cDesc = claudeVerLabel is not null ? $" + {claudeVerLabel}" : "";
            planGenTooltip = $"旧版模型套餐（未解锁 Argon / Neon）：当前仅含 {baseGDesc}{cDesc}（共 {models.Count} 个模型）";
        }

        // 4. 提取 Gemini 版本号列表（如 ["4", "3.8"] 或 ["3.8", "3.5"]）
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
        if (hasGemini4 && !geminiVersions.Contains("4"))
            geminiVersions.Insert(0, "4");

        // 5. 构建能力徽章（仅拥有 Argon / Neon 的新模型套餐展示 ✦ 徽章；仅含默认 Hydrogen 的旧套餐展示灰色基础徽章）
        if (hasNextGenModels)
        {
            var otherG4 = argonModels.Concat(neonModels).Concat(hydrogenModels).Distinct().ToList();
            if (carbonModels.Count > 0)
            {
                badges.Add(new ModelCapabilityBadge(
                    "✦ Argon/Neon · G4",
                    "rose",
                    $"已解锁 Gemini 4 Argon / Neon / Carbon 全系专享模型（{string.Join(" / ", g4Elements)}，统一共享 Gemini 主配额池）：" + FormatModelNames(gemini4Models)));
            }
            else if (hydrogenModels.Count > 0)
            {
                badges.Add(new ModelCapabilityBadge(
                    "✦ Argon / Neon",
                    "purple",
                    $"已解锁 Gemini 4（含 {string.Join(" / ", g4Elements)}）：" + FormatModelNames(otherG4)));
            }
            else
            {
                badges.Add(new ModelCapabilityBadge(
                    "✦ Argon / Neon",
                    "purple",
                    "已解锁 Gemini 4 Argon / Neon 专享系列：" + FormatModelNames(gemini4Models)));
            }
        }
        else if (hydrogenModels.Count > 0)
        {
            badges.Add(new ModelCapabilityBadge(
                "Hydrogen · 3.8",
                "muted",
                "仅含默认开放的基础 Gemini 4 Hydrogen 与 3.8（未解锁 Argon / Neon 新模型）：" + FormatModelNames(hydrogenModels)));
        }
        else if (geminiVersions.Count > 0)
        {
            var g3Models = models.Where(m => m.Name.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)).ToList();
            badges.Add(new ModelCapabilityBadge(
                $"Gemini {geminiVersions[0]}",
                "muted",
                "仅开放基础 Gemini 模型（未解锁 Argon / Neon）：" + FormatModelNames(g3Models)));
        }

        if (claudeVerLabel is not null)
        {
            badges.Add(new ModelCapabilityBadge(
                claudeVerLabel,
                hasClaude5Plus ? "amber" : "muted",
                "可用 Claude 模型：" + FormatModelNames(claudeModels)));
        }

        // 6. GPT 徽章（如 GPT-120B）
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

        // 7. 动态生成 Gemini / Claude 双池版本标题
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

        // 8. 独立 Argon 配额组：仅当服务端真实返回了独立的 Argon QuotaGroup 时才启用！
        //    Google 新政策下 Argon / Carbon / Neon / Hydrogen 已全部合入 [Gemini Models]，此时 argonGroup 为 null，不再显示重复的第 3 条。
        var argonGroup = groups.FirstOrDefault(g =>
            ContainsCI(g.DisplayName, "argon")
            || ContainsCI(g.DisplayName, "neon")
            || g.Buckets.Any(b => ContainsCI(b.BucketId, "argon") || ContainsCI(b.BucketId, "neon")));

        bool hasSeparateArgonQuota = argonGroup is not null;
        string argonTitle = "";
        var effortChips = new List<EffortChip>();
        int argonPct = -1;
        string argonReset = "";

        if (hasSeparateArgonQuota && argonGroup is not null)
        {
            argonTitle = (argonModels.Count > 0 || ContainsCI(argonGroup.DisplayName, "argon"), neonModels.Count > 0) switch
            {
                (true, true) => "Gemini 4 Argon / Neon 周配额",
                (false, true) => "Gemini 4 Neon 周配额",
                _ => "Gemini 4 Argon 周配额",
            };

            var effortSource = argonModels.Count > 0 ? argonModels : neonModels;
            if (effortSource.Any(m => ContainsCI(m.Name, "-high") || ContainsCI(m.DisplayName, "(High)")))
                effortChips.Add(new EffortChip("High", "#28a855f7", "#c084fc"));
            if (effortSource.Any(m => ContainsCI(m.Name, "-medium") || ContainsCI(m.DisplayName, "(Medium)")))
                effortChips.Add(new EffortChip("Med", "#286366f1", "#818cf8"));
            if (effortSource.Any(m => ContainsCI(m.Name, "-low") || ContainsCI(m.DisplayName, "(Low)")))
                effortChips.Add(new EffortChip("Low", "#283b82f6", "#60a5fa"));

            var argonBucket = argonGroup.Buckets.FirstOrDefault(b =>
                    ContainsCI(b.Window, "week") || ContainsCI(b.BucketId, "week"))
                ?? argonGroup.Buckets.FirstOrDefault();

            argonPct = argonBucket?.Percentage ?? -1;
            argonReset = argonBucket?.ResetTime ?? "";
        }

        // 9. 完整模型悬浮清单（顶部注明新/老套餐代际）
        string modelsTooltip = models.Count == 0
            ? "暂无已拉取的模型目录，请点击「刷新额度」拉取"
            : $"{planGenTooltip}\n\n全部可用模型清单（{models.Count} 个）：\n" + string.Join("\n",
                models
                    .OrderBy(m => m.DisplayName ?? m.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(m => $"• {(string.IsNullOrWhiteSpace(m.DisplayName) ? m.Name : m.DisplayName)}（{m.Percentage}%）")
                    .Distinct());

        return new AccountCapabilitySummary(
            effectiveTier,
            hasNextGenModels,
            isLegacyModelPlan,
            planGenLabel,
            planGenKind,
            planGenTooltip,
            g4Elements,
            badges,
            modelsTooltip,
            geminiTitle,
            claudeTitle,
            hasSeparateArgonQuota,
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
