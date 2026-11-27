using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 上下文窗口快照（移植上游 context.mjs）。
/// 用量与容量取自同一次生成记录；客户端本地的 token 估算与模型方的实际计数可能相差很大，所以优先用模型方上报的用量。
/// </summary>
internal static class ContextMath
{
    private static readonly Regex MessagesLabel = new(@"^(?:chat\s+)?messages$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Parenthesized = new(@"\s*\([^)]*\)\s*", RegexOptions.Compiled);
    private static readonly Regex Gemini4 = new(@"^gemini[\s-]+4[\s-]+([a-z0-9]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GeminiVersion = new(@"^gemini[\s-]+(\d+(?:\.\d+)?)[\s-]+(pro|flash)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ThinkingSuffix = new(@"-(?:high|xhigh|medium|low|trial|n)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>类别的中间表示；ToJson 按上游的对象键顺序输出。</summary>
    private sealed class Group
    {
        public string Key = "";
        public string Label = "";
        public double Tokens;
        public string Tone = "active";
        public JsonArray? Children;

        public Group Clone() => new() { Key = Key, Label = Label, Tokens = Tokens, Tone = Tone, Children = Children };
    }

    public static JsonObject Snapshot(Generation? generation, double fallbackTokens, Checkpoint? latestCheckpoint)
    {
        GenerationContext? metadata = generation?.Context;
        double? reportedMaxTokens = metadata?.MaxTokens is { } max && max > 0 ? max : null;
        double? actual = generation?.ProviderInputTokens;
        bool hasActual = actual is { } value && double.IsFinite(value) && value > 0;
        double? estimatedUsedTokens = metadata?.UsedTokens;
        double baseUsedTokens = hasActual ? actual!.Value : Math.Max(0, estimatedUsedTokens ?? fallbackTokens);

        var rawGroups = new List<Group>();
        foreach (var category in metadata?.Categories ?? Enumerable.Empty<GenerationCategory>())
        {
            GenerationChild? skills = category.Label == "System Prompt" ? category.Children?.FirstOrDefault(child => child.Label == "skills") : null;
            if (skills is not null)
            {
                rawGroups.Add(new Group
                {
                    Key = category.Key,
                    Label = category.Label,
                    Tokens = Math.Max(0, category.Tokens - skills.Tokens),
                    Tone = category.Tone,
                    Children = CategoryChildren(category.Children),
                });
                rawGroups.Add(new Group { Key = "skills", Label = "Skills", Tokens = skills.Tokens, Tone = "active" });
            }
            else
            {
                rawGroups.Add(new Group
                {
                    Key = category.Key,
                    Label = category.Label,
                    Tokens = category.Tokens,
                    Tone = category.Tone,
                    Children = CategoryChildren(category.Children),
                });
            }
        }
        rawGroups = rawGroups.Where(group => double.IsFinite(group.Tokens) && group.Tokens > 0).ToList();

        double genMaxStep = generation is { StepIndices.Length: > 0 } ? generation.StepIndices.Max() : -1;
        bool isPostCompact = latestCheckpoint is not null
            && double.IsFinite(latestCheckpoint.StepIndex)
            && latestCheckpoint.StepIndex > genMaxStep
            && genMaxStep >= 0
            && baseUsedTokens > 0;

        double usedTokens = baseUsedTokens;
        List<Group> groups = rawGroups;
        bool compactedPending = false;
        double? preCompactUsedTokens = null, preCompactPercent = null;

        if (isPostCompact)
        {
            double summaryEstimate = latestCheckpoint!.SummaryTokens > 0
                ? latestCheckpoint.SummaryTokens
                : Math.Min(Js.Round(baseUsedTokens * 0.12), 12000);
            var nonMessages = rawGroups.Where(group => !MessagesLabel.IsMatch(group.Label)).ToList();
            double fixedTokens = nonMessages.Count > 0
                ? nonMessages.Sum(group => Math.Max(0, group.Tokens))
                : Math.Min(Js.Round(baseUsedTokens * 0.12), 18000);
            double estimatedTotal = fixedTokens + summaryEstimate;
            if (estimatedTotal < baseUsedTokens)
            {
                compactedPending = true;
                preCompactUsedTokens = baseUsedTokens;
                double? baseMax = reportedMaxTokens is not null && baseUsedTokens <= reportedMaxTokens ? reportedMaxTokens : null;
                preCompactPercent = baseMax is { } limit ? Js.ToFixed1(baseUsedTokens / limit * 100) : null;
                usedTokens = estimatedTotal;
                groups = nonMessages.Count > 0
                    ? [.. nonMessages, new Group { Key = "messages-compacted", Label = "Chat Messages", Tokens = summaryEstimate, Tone = "active" }]
                    : [];
            }
        }

        // 容量自相矛盾时算不出诚实的使用率，所以宁可为空
        double? maxTokens = reportedMaxTokens is not null && usedTokens <= reportedMaxTokens ? reportedMaxTokens : null;
        double? Percent(double tokens) => maxTokens is { } limit ? Js.ToFixed1(tokens / limit * 100) : null;

        double total = groups.Sum(group => Math.Max(0, group.Tokens));
        // 模型方只给出总量，各类别数字仍是估算（界面上有标注）。用最大余数法分摊，保证合计与总量完全一致
        double[] apportioned = groups.Select(group => total != 0 ? usedTokens * Math.Max(0, group.Tokens) / total : 0).ToArray();
        double[] counts = apportioned.Select(Math.Floor).ToArray();
        int[] order = apportioned
            .Select((value, index) => (Index: index, Remainder: value - counts[index]))
            .OrderByDescending(entry => entry.Remainder)
            .Select(entry => entry.Index)
            .ToArray();
        if (total != 0)
        {
            for (int i = 0, remaining = (int)Math.Ceiling(usedTokens - counts.Sum()); i < remaining; i++)
                counts[order[i % order.Length]]++;
        }

        var categories = new JsonArray();
        for (int index = 0; index < groups.Count; index++)
        {
            Group group = groups[index];
            double tokens = total != 0 ? counts[index] : group.Tokens;
            var category = new JsonObject
            {
                ["key"] = group.Key,
                ["label"] = group.Label,
                ["tokens"] = Js.Num(tokens),
            };
            if (group.Children is not null) category["children"] = group.Children.DeepClone();
            category["tone"] = group.Tone;
            category["reportedTokens"] = Js.Num(group.Tokens);
            category["estimated"] = true;
            category["percent"] = Js.Num(Percent(tokens));
            categories.Add(category);
        }
        if (categories.Count == 0 && usedTokens > 0)
        {
            categories.Add(new JsonObject
            {
                ["key"] = "input",
                ["label"] = "输入上下文",
                ["tokens"] = Js.Num(usedTokens),
                ["estimated"] = !hasActual || compactedPending,
                ["percent"] = Js.Num(Percent(usedTokens)),
                ["tone"] = "active",
            });
        }
        double? freeTokens = maxTokens is { } capacity ? capacity - usedTokens : null;
        if (freeTokens is { } free)
        {
            categories.Add(new JsonObject
            {
                ["key"] = "free",
                ["label"] = "剩余空间",
                ["tokens"] = Js.Num(free),
                ["percent"] = Js.Num(Percent(free)),
                ["tone"] = "free",
            });
        }

        return new JsonObject
        {
            ["usedTokens"] = Js.Num(usedTokens),
            ["maxTokens"] = Js.Num(maxTokens),
            ["reportedMaxTokens"] = Js.Num(reportedMaxTokens),
            ["estimatedUsedTokens"] = Js.Num(estimatedUsedTokens),
            ["usedPercent"] = Js.Num(Percent(usedTokens)),
            ["freePercent"] = Js.Num(freeTokens is { } freeValue ? Percent(freeValue) : null),
            ["categories"] = categories,
            ["compactedPending"] = compactedPending,
            ["preCompactUsedTokens"] = Js.Num(preCompactUsedTokens),
            ["preCompactPercent"] = Js.Num(preCompactPercent),
            ["source"] = compactedPending ? "post-compact-estimate" : hasActual ? "provider-usage" : metadata is not null ? "client-estimate" : "transcript",
        };
    }

    private static JsonArray? CategoryChildren(List<GenerationChild>? children) =>
        children is null ? null : new JsonArray(children.Select(child => (JsonNode)new JsonObject { ["label"] = child.Label, ["tokens"] = Js.Num(child.Tokens) }).ToArray());

    /// <summary>模型名的简短显示名。</summary>
    public static string ShortModelName(string? name)
    {
        string clean = Js.Trim(Parenthesized.Replace(name ?? "", " "));
        if (clean.Length == 0) return "Unknown";
        Match g4 = Gemini4.Match(clean);
        if (g4.Success) return char.ToUpperInvariant(g4.Groups[1].Value[0]) + g4.Groups[1].Value[1..].ToLowerInvariant();
        Match version = GeminiVersion.Match(clean);
        if (version.Success)
            return version.Groups[1].Value + " " + char.ToUpperInvariant(version.Groups[2].Value[0]) + version.Groups[2].Value[1..].ToLowerInvariant();
        return ThinkingSuffix.Replace(clean, "");
    }

    /// <summary>按模型拆分上下文（编排者 / 执行者等），并统计上下文被压缩的次数。</summary>
    public static JsonObject ModelContexts(IReadOnlyList<Generation> generations, IReadOnlyList<double> checkpointSteps, JsonObject postCompactSnapshot)
    {
        var valid = generations.Where(g =>
            g.ModelName.Length > 0
            && ((g.ProviderInputTokens is { } input && double.IsFinite(input) && input > 0) || (g.Context?.UsedTokens ?? 0) > 0)).ToList();
        long? knownExecutionEnum = valid.FirstOrDefault(g => g.ExecutionModelEnum is not null)?.ExecutionModelEnum;
        bool hasOrchestrator = knownExecutionEnum is not null
            || valid.Any(g => g.Role is "execution" or "planner" || g.ModelName.Contains("orchestrator", StringComparison.OrdinalIgnoreCase));

        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        string lastKey = "";
        foreach (var generation in valid)
        {
            double used = generation.ProviderInputTokens is { } input && double.IsFinite(input) && input > 0 ? input : generation.Context!.UsedTokens;
            double? rawMax = generation.Context?.MaxTokens is { } limit && limit > 0 ? limit : null;
            double? maxTokens = rawMax is not null && used <= rawMax ? rawMax : null;
            string inferredRole = generation.Role.Length > 0 ? generation.Role
                : knownExecutionEnum is not null && generation.ModelEnum is not null ? (generation.ModelEnum == knownExecutionEnum ? "execution" : "planner")
                : "";
            string role = hasOrchestrator ? (inferredRole.Length > 0 ? inferredRole : "planner") : "";
            string shortName = ShortModelName(generation.ModelName);
            string key = role + ":" + shortName.ToLowerInvariant();
            JsonObject? previous = map.GetValueOrDefault(key);
            double compactions = previous is not null ? Js.Finite(previous["compactions"]) ?? 0 : 0;
            if (previous is not null)
            {
                double previousUsed = Js.Finite(previous["usedTokens"]) ?? 0;
                if (previousUsed > 0 && used < previousUsed * 0.72 && previousUsed - used > 30000) compactions++;
            }
            double? resolvedMax = maxTokens ?? Js.Finite(previous?["maxTokens"]);
            map[key] = new JsonObject
            {
                ["key"] = key,
                ["role"] = role,
                ["shortName"] = shortName,
                ["fullName"] = generation.ModelName,
                ["usedTokens"] = Js.Num(used),
                ["maxTokens"] = Js.Num(resolvedMax),
                ["usedPercent"] = Js.Num(resolvedMax is { } capacity ? Js.ToFixed1(used / capacity * 100) : null),
                ["compactions"] = Js.Num(compactions),
                ["isCurrent"] = false,
            };
            lastKey = key;
        }

        var models = new JsonArray();
        foreach (var entry in map.Values)
        {
            bool isCurrent = Js.Text(entry["key"]) == lastKey;
            JsonObject model = (JsonObject)entry.DeepClone();
            if (isCurrent && Js.Truthy(postCompactSnapshot["compactedPending"]) && (Js.Finite(postCompactSnapshot["usedTokens"]) ?? 0) > 0)
            {
                double snapshotUsed = Js.Finite(postCompactSnapshot["usedTokens"])!.Value;
                double? resolvedMax = Js.Finite(postCompactSnapshot["maxTokens"]) ?? Js.Finite(model["maxTokens"]);
                model["usedTokens"] = Js.Num(snapshotUsed);
                model["maxTokens"] = Js.Num(resolvedMax);
                model["usedPercent"] = Js.Num(resolvedMax is { } capacity ? Js.ToFixed1(snapshotUsed / capacity * 100) : model["usedPercent"] is null ? null : Js.Finite(model["usedPercent"]));
            }
            model["isCurrent"] = isCurrent;
            models.Add(model);
        }
        double detectedCompactions = models.Sum(model => Js.Finite(model?["compactions"]) ?? 0);
        double compactionsTotal = Math.Max(checkpointSteps.Count, detectedCompactions);
        if (models.Count == 1 && compactionsTotal > (Js.Finite(models[0]!["compactions"]) ?? 0)) models[0]!["compactions"] = Js.Num(compactionsTotal);

        return new JsonObject { ["models"] = models, ["hasOrchestrator"] = hasOrchestrator, ["compactions"] = Js.Num(compactionsTotal) };
    }
}
