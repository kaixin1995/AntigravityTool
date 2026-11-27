using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>子智能体（被主对话调起的子任务）的统计摘要（移植上游 subagents.mjs）。</summary>
internal static class Subagents
{
    private static readonly Regex Parentheses = new(@"\s*\([^)]*\)\s*", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRuns = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex OrchestratorName = new("orchestrator", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GeminiProPrefix = new(@"^gemini[-\s]*pro[-\s]*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GeminiName = new(@"gemini[\s-]*(\d+(?:\.\d+)?)[\s-]+([a-z0-9]+)(?:[\s-]+([a-z0-9]+))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeName = new(@"claude[\s-]+(opus|sonnet|haiku)(?:[\s-]+([\d.]+))?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GptPrefix = new(@"^gpt[-\s]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GptOssPrefix = new(@"^gpt[-\s]+oss[-\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ThinkingLevel = new(@"^(low|medium|high|xhigh|max|minimal|thinking|preview|exp)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> GenericGeminiTiers = new(StringComparer.OrdinalIgnoreCase) { "flash", "pro", "ultra", "nano", "lite", "mini", "exp", "thinking" };

    private static string Capitalize(string value) => value.Length == 0 ? "" : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    /// <summary>子智能体模型名的简短显示。</summary>
    public static string ShortSubagentModel(JsonNode? label)
    {
        string raw = Js.Trim(label is not null && Js.Truthy(label) ? Js.String(label) : "");
        if (raw.Length == 0 || raw == "未知模型") return "";
        string stripped = Js.Trim(WhitespaceRuns.Replace(Parentheses.Replace(raw, " "), " "));
        if (OrchestratorName.IsMatch(stripped))
        {
            string remaining = Js.Trim(GeminiProPrefix.Replace(stripped, ""));
            return remaining.Length > 0 ? remaining : "Orchestrator";
        }
        Match gemini = GeminiName.Match(stripped);
        if (gemini.Success)
        {
            string lower = gemini.Groups[2].Value.ToLowerInvariant();
            if (!GenericGeminiTiers.Contains(lower)) return Capitalize(lower);
            string extra = "";
            if (gemini.Groups[3].Success && !ThinkingLevel.IsMatch(gemini.Groups[3].Value)) extra = " " + Capitalize(gemini.Groups[3].Value);
            return gemini.Groups[1].Value + " " + Capitalize(lower) + extra;
        }
        Match claude = ClaudeName.Match(stripped);
        if (claude.Success) return claude.Groups[2].Success ? Capitalize(claude.Groups[1].Value) + " " + claude.Groups[2].Value : Capitalize(claude.Groups[1].Value);
        if (GptPrefix.IsMatch(stripped)) return GptPrefix.Replace(GptOssPrefix.Replace(stripped, "GPT-OSS "), "GPT-").ToUpperInvariant();
        return Js.Slice(stripped, 0, 18);
    }

    /// <summary>一个子智能体会话的摘要：模型、上下文、速度统计和参考费用。</summary>
    public static JsonObject? SummarizeSession(JsonObject? parsed, JsonArray? rates, string pricingMode = "promo")
    {
        string? conversationId = Js.Text(parsed?["conversationId"]);
        if (parsed is null || string.IsNullOrEmpty(conversationId)) return null;
        var requests = parsed["requests"] as JsonArray ?? new JsonArray();
        double? costUsd = Pricing.EstimateRequestsCost(requests.OfType<JsonObject>(), rates, pricingMode);
        string parsedModel = Js.Text(parsed["modelName"]) ?? "";
        JsonArray models = parsed["contextWindow"]?["models"] as JsonArray ?? new JsonArray();
        string modelName = parsedModel.Length > 0 && parsedModel != "未知模型"
            ? parsedModel
            : models.Count > 0 ? Js.Text(models[^1]?["fullName"]) ?? "" : "";
        return new JsonObject
        {
            ["conversationId"] = conversationId,
            ["modelName"] = modelName.Length > 0 ? modelName : "未知模型",
            ["shortModel"] = ShortSubagentModel(modelName.Length > 0 ? JsonValue.Create(modelName) : null),
            ["contextWindow"] = parsed["contextWindow"]?.DeepClone(),
            ["telemetry"] = parsed["telemetry"]?.DeepClone(),
            ["costUsd"] = Js.Num(costUsd),
        };
    }

    /// <summary>把一批子智能体的统计合计起来。</summary>
    public static JsonObject AggregateTotals(IEnumerable<JsonObject?> entries)
    {
        double totalTokens = 0, inputTokens = 0, cacheReadTokens = 0, outputTokens = 0;
        double requestCount = 0, errorCount = 0, toolCount = 0;
        double costSum = 0, pricedCount = 0, count = 0;
        foreach (var item in entries)
        {
            if (item?["telemetry"] is not JsonObject telemetry) continue;
            count++;
            totalTokens += Js.Number(telemetry["totalTokens"]);
            inputTokens += Js.Number(telemetry["inputTokens"]);
            cacheReadTokens += Js.Number(telemetry["cacheReadTokens"]);
            outputTokens += Js.Number(telemetry["outputTokens"]);
            requestCount += Js.Number(telemetry["requestCount"]);
            errorCount += Js.Number(telemetry["errorCount"]);
            toolCount += Js.Number(telemetry["toolCount"]);
            if (item["costUsd"] is JsonValue cost && Js.Finite(cost) is { } value)
            {
                costSum += value;
                pricedCount++;
            }
        }
        double totalIn = inputTokens + cacheReadTokens;
        return new JsonObject
        {
            ["count"] = Js.Num(count),
            ["totalTokens"] = Js.Num(totalTokens),
            ["inputTokens"] = Js.Num(inputTokens),
            ["cacheReadTokens"] = Js.Num(cacheReadTokens),
            ["outputTokens"] = Js.Num(outputTokens),
            ["cacheHitPercent"] = Js.Num(totalIn > 0 ? Js.ToFixed1(cacheReadTokens / totalIn * 100) : null),
            ["requestCount"] = Js.Num(requestCount),
            ["errorCount"] = Js.Num(errorCount),
            ["toolCount"] = Js.Num(toolCount),
            ["costUsd"] = Js.Num(pricedCount > 0 ? costSum : requestCount == 0 ? 0 : null),
        };
    }
}
