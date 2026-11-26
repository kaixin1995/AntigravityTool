using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 参考单价与费用估算（移植上游 pricing.mjs）。
/// 单价是"官方 API 每百万 token 的美元价格"，只用于给用量一个可比较的参考成本，不代表订阅套餐的实际计费。
/// </summary>
internal static class Pricing
{
    public const string Source = "https://aistudio.google.com/docs/pricing";
    public const string PartnerSource = "https://cloud.google.com/model-garden/partner-models/pricing";
    public const string VerifiedAt = "2026-11-19";

    private static readonly Regex Parentheses = new(@"\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRuns = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex ClaudeVersionDot = new(@"(claude-(?:opus|sonnet|haiku)-\d+)\.(\d+)", RegexOptions.Compiled);
    private static readonly Regex Orchestrator = new("orchestrator", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OrchestratorPrefix = new(@"^orchestrator\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ClaudeVersion = new(@"claude[\s-]*(opus|sonnet|haiku)[\s-]*(\d+)[.-](\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GeminiFlash = new(@"gemini[\s-]*(\d+(?:\.\d+)?)[\s-]*flash", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ExcludedModelIds = new("image|live|tts|embedding|robotics", RegexOptions.Compiled);
    private static readonly Regex DollarAmounts = new(@"\$([\d.]+)", RegexOptions.Compiled);
    private static readonly Regex PriceChangeStart = new(@"starting ([A-Z][a-z]+ \d{1,2}, \d{4})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PartnerHeadings = new(@">\s*(?:Claude\s+)?(Opus|Sonnet|Haiku)\s+(\d+(?:\.\d+)?)\s*<", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTags = new(@"<[^>]+>", RegexOptions.Compiled);

    /// <summary>官方标准价的基准快照（USD / 百万 token，输出含思考部分）。</summary>
    public static JsonArray BaselineRates() =>
    [
        GeminiRate("gemini-4-carbon", 2, 0.1, 10, "2026-12-01", 4, 0.2, 20),
        GeminiRate("gemini-4-argon", 2, 0.1, 10, "2026-12-01", 4, 0.2, 20),
        GeminiRate("gemini-4-neon", 3, 0.15, 15, null, 0, 0, 0),
        GeminiRate("gemini-4-hydrogen", 1.5, 0.075, 7.5, null, 0, 0, 0),
    ];

    private static JsonObject GeminiRate(string model, double input, double cache, double output, string? until, double nextInput, double nextCache, double nextOutput)
    {
        var rate = new JsonObject
        {
            ["model"] = model,
            ["input"] = Js.Num(input),
            ["cache"] = Js.Num(cache),
            ["output"] = Js.Num(output),
        };
        if (until is not null)
        {
            rate["until"] = until;
            rate["next"] = new JsonObject { ["input"] = Js.Num(nextInput), ["cache"] = Js.Num(nextCache), ["output"] = Js.Num(nextOutput) };
        }
        rate["source"] = Source;
        rate["verifiedAt"] = VerifiedAt;
        return rate;
    }

    /// <summary>合作方模型（Claude）的基准快照，含缓存写入价。</summary>
    public static JsonArray PartnerBaselineRates() =>
    [
        PartnerRate("claude-opus-5-5", 4, 20, 0.2, 5),
        PartnerRate("claude-sonnet-5-5", 2, 10, 0.1, 2.5),
    ];

    private static JsonObject PartnerRate(string model, double input, double output, double cache, double cacheWrite) => new()
    {
        ["model"] = model,
        ["input"] = Js.Num(input),
        ["output"] = Js.Num(output),
        ["cache"] = Js.Num(cache),
        ["cacheWrite"] = Js.Num(cacheWrite),
        ["cacheWriteTtl"] = "5m",
        ["source"] = PartnerSource,
        ["verifiedAt"] = VerifiedAt,
    };

    /// <summary>基准单价：官方 Gemini 加合作方 Claude。</summary>
    public static JsonArray DefaultRates()
    {
        var rates = new JsonArray();
        foreach (var rate in BaselineRates()) rates.Add(rate?.DeepClone());
        foreach (var rate in PartnerBaselineRates()) rates.Add(rate?.DeepClone());
        return rates;
    }

    /// <summary>模型名 → 单价表里的键：小写、去掉括号说明、空白换成连字符。</summary>
    public static string ModelKey(JsonNode? label) => ModelKey(label is not null && Js.Truthy(label) ? Js.String(label) : "");

    private static string ModelKey(string label)
    {
        string key = WhitespaceRuns.Replace(Js.Trim(Parentheses.Replace(label.ToLowerInvariant(), "")), "-");
        return ClaudeVersionDot.Replace(key, "$1-$2", 1);
    }

    /// <summary>一次请求该用哪条单价：编排者按执行角色和模型名细分，其余按模型名。</summary>
    public static string PricingKey(JsonObject? request)
    {
        string raw = Js.Trim(Js.String(request is not null && Js.Truthy(request["model"]) ? request["model"] : null));
        if (!Orchestrator.IsMatch(raw)) return ModelKey(raw);
        if (Js.Text(request?["role"]) == "execution" && OrchestratorPrefix.IsMatch(raw)) return "gemini-4-hydrogen";
        Match claude = ClaudeVersion.Match(raw);
        if (claude.Success) return $"claude-{claude.Groups[1].Value.ToLowerInvariant()}-{claude.Groups[2].Value}-{claude.Groups[3].Value}";
        Match flash = GeminiFlash.Match(raw);
        if (flash.Success) return $"gemini-{flash.Groups[1].Value}-flash";
        if (raw.Contains("hydrogen", StringComparison.OrdinalIgnoreCase)) return "gemini-4-hydrogen";
        if (raw.Contains("neon", StringComparison.OrdinalIgnoreCase)) return "gemini-4-neon";
        if (raw.Contains("argon", StringComparison.OrdinalIgnoreCase)) return "gemini-4-argon";
        if (raw.Contains("carbon", StringComparison.OrdinalIgnoreCase)) return "gemini-4-carbon";
        if (Js.Text(request?["role"]) == "execution") return "gemini-4-hydrogen";
        return "gemini-4-carbon";
    }

    /// <summary>按口径与日期选出生效单价：standard 始终用正式价，promo 在优惠截止前用优惠价。</summary>
    public static JsonObject? ActiveRate(JsonObject? rate, string pricingMode, string? date = null)
    {
        if (rate is null) return null;
        string day = date ?? UtcToday();
        bool hasScheduled = Js.Truthy(rate["until"]) && Js.Truthy(rate["next"]);
        JsonObject? standard = hasScheduled ? rate["next"] as JsonObject : rate;
        JsonObject? active = pricingMode == "standard" ? standard : hasScheduled && string.CompareOrdinal(day, Js.Text(rate["until"])) >= 0 ? rate["next"] as JsonObject : rate;
        return active;
    }

    /// <summary>一次请求的参考费用（USD）；单价表里没有这个模型时为 null。</summary>
    public static double? EstimateCost(JsonObject? request, JsonArray? rates, string pricingMode = "promo")
    {
        string key = PricingKey(request);
        JsonObject? rate = rates?.OfType<JsonObject>().FirstOrDefault(candidate => Js.Text(candidate["model"]) is { } model && (key == model || key.StartsWith(model + "-", StringComparison.Ordinal)));
        if (rate is null) return null;
        double? timestampMs = Js.Finite(request?["timestampMs"]);
        string date = timestampMs is { } timestamp && double.IsFinite(timestamp) && Math.Abs(timestamp) < 253402300799999 ? UtcDateOf(timestamp) : UtcToday();
        JsonObject? active = ActiveRate(rate, pricingMode == "standard" ? "standard" : "promo", date);
        if (active is null) return null;
        return (Js.Number(request?["inputTokens"]) * Js.Number(active["input"])
            + Js.Number(request?["cacheReadTokens"]) * Js.Number(active["cache"])
            + Js.Number(request?["outputTokens"]) * Js.Number(active["output"])) / 1e6;
    }

    /// <summary>一组请求的参考费用合计；一条都估不出时返回 null，空列表返回 0。</summary>
    public static double? EstimateRequestsCost(IEnumerable<JsonObject>? requests, JsonArray? rates, string pricingMode = "promo")
    {
        double costSum = 0;
        int pricedCount = 0, count = 0;
        foreach (var request in requests ?? Enumerable.Empty<JsonObject>())
        {
            count++;
            if (EstimateCost(request, rates, pricingMode) is { } cost)
            {
                costSum += cost;
                pricedCount++;
            }
        }
        return pricedCount > 0 ? costSum : count == 0 ? 0 : null;
    }

    /// <summary>解析官方价目页（Markdown）。多档价格与多模态价格需要更细的用量拆分，这里不估价。</summary>
    public static JsonArray ParseOfficialPricing(string markdown, string? date = null)
    {
        date ??= UtcToday();
        var rates = new JsonArray();
        // 与 /^## /m 的切分一致：丢弃第一个二级标题之前的内容
        var chunks = new List<string>();
        int position = 0;
        foreach (Match heading in Regex.Matches(markdown, @"^## ", RegexOptions.Multiline))
        {
            chunks.Add(markdown[position..heading.Index]);
            position = heading.Index + 4;
        }
        chunks.Add(markdown[position..]);

        foreach (string section in chunks.Skip(1))
        {
            Match id = Regex.Match(section, "id=\"(gemini-[^\"]+)\"", RegexOptions.IgnoreCase);
            if (!id.Success || ExcludedModelIds.IsMatch(id.Groups[1].Value)) continue;
            string[] standardParts = Regex.Split(section, "tab title=\"Standard\"");
            if (standardParts.Length < 2) continue;
            string standard = Regex.Split(standardParts[1], @"\{% /tab %\}")[0];

            double[] Price(string label)
            {
                string[] labelParts = Regex.Split(standard, @"\* " + label + @"[^\n]*\n", RegexOptions.IgnoreCase);
                if (labelParts.Length < 2) return [];
                string chunk = Regex.Split(labelParts[1], @"\n\s*---")[0];
                return DollarAmounts.Matches(chunk).Select(match => double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            }

            double[] input = Price("Input price"), output = Price("Output price"), cache = Price("Context caching price");
            if (input.Length == 0 || output.Length == 0 || cache.Length == 0) continue;
            var rate = new JsonObject
            {
                ["model"] = id.Groups[1].Value,
                ["input"] = Js.Num(input[0]),
                ["output"] = Js.Num(output[0]),
                ["cache"] = Js.Num(cache[0]),
                ["source"] = Source,
                ["verifiedAt"] = date,
            };
            Match future = PriceChangeStart.Match(standard);
            if (future.Success && input.Length > 1 && output.Length > 1 && cache.Length > 1)
            {
                double start = ParseMonthDayYear(future.Groups[1].Value);
                if (!double.IsNaN(start)) rate["until"] = UtcDateOf(start);
                rate["next"] = new JsonObject { ["input"] = Js.Num(input[1]), ["output"] = Js.Num(output[1]), ["cache"] = Js.Num(cache[1]) };
            }
            if (rate["until"] is null && (input.Length > 1 || output.Length > 1 || cache.Length > 1)) continue;
            rates.Add(rate);
        }
        return rates;
    }

    /// <summary>解析 Vertex AI 合作方模型价目页（HTML），只认第一档"不超过 200k token"的价格。</summary>
    public static JsonArray ParsePartnerPricing(string? html, string? date = null)
    {
        date ??= UtcToday();
        var rates = new JsonArray();
        if (string.IsNullOrEmpty(html)) return rates;

        var matches = PartnerHeadings.Matches(html).Select(match => new
        {
            Family = match.Groups[1].Value.ToLowerInvariant(),
            Version = match.Groups[2].Value.Replace(".", "-"),
            Index = match.Index,
        }).ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < matches.Count; i++)
        {
            var current = matches[i];
            string id = $"claude-{current.Family}-{current.Version}";
            if (seen.Contains(id)) continue;
            int end = Math.Min(i + 1 < matches.Count ? matches[i + 1].Index : html.Length, current.Index + 6500);
            string text = Regex.Replace(HtmlTags.Replace(html[current.Index..end], " "), @"\s+", " ");
            double? Number(Regex pattern) => pattern.Match(text) is { Success: true } match && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;
            double? input = Number(new Regex(@"\bInput\s*\$([\d.]+)", RegexOptions.IgnoreCase));
            double? output = Number(new Regex(@"\bOutput\s*\$([\d.]+)", RegexOptions.IgnoreCase));
            double? cache = Number(new Regex(@"\bCache\s+(?:Hit|Read)\s*\$([\d.]+)", RegexOptions.IgnoreCase));
            double? cacheWrite = Number(new Regex(@"\b5m\s+Cache\s+Write\s*\$([\d.]+)", RegexOptions.IgnoreCase));
            if (input is null || output is null || cache is null) continue;

            seen.Add(id);
            var rate = new JsonObject { ["model"] = id, ["input"] = Js.Num(input), ["output"] = Js.Num(output), ["cache"] = Js.Num(cache) };
            if (cacheWrite is { } write)
            {
                rate["cacheWrite"] = Js.Num(write);
                rate["cacheWriteTtl"] = "5m";
            }
            rate["source"] = PartnerSource;
            rate["verifiedAt"] = date;
            rates.Add(rate);
        }
        return rates;
    }

    private static string UtcToday() => UtcDateOf(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static string UtcDateOf(double milliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(milliseconds)).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>"December 1, 2026" 这样的日期 → 当天零点（UTC）的毫秒。</summary>
    private static double ParseMonthDayYear(string text) =>
        DateTime.TryParseExact(text + " 00:00:00 UTC", "MMMM d, yyyy HH:mm:ss 'UTC'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? new DateTimeOffset(parsed.ToUniversalTime()).ToUnixTimeMilliseconds()
            : double.NaN;
}

/// <summary>单价表的持久化与在线更新（移植上游 createPricingStore）：pricing.json 保存在数据目录。</summary>
internal sealed class PricingStore(string directory, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
{
    private static readonly TimeSpan OfficialTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PartnerTimeout = TimeSpan.FromSeconds(8);
    private readonly object _gate = new();

    private string Path => System.IO.Path.Combine(directory, "pricing.json");

    /// <summary>当前单价表：{rates, checkedAt, source, status}；基准里有的模型保证出现在结果里。</summary>
    public JsonObject Get()
    {
        lock (_gate)
        {
            JsonObject? data = Js.ParseObjectOrNull(File.Exists(Path) ? File.ReadAllText(Path) : null);
            if (data?["rates"] is JsonArray savedRates)
            {
                var result = (JsonObject)data.DeepClone();
                var merged = new JsonArray();
                foreach (var saved in savedRates) merged.Add(saved?.DeepClone());
                foreach (var baseline in Pricing.DefaultRates())
                {
                    if (savedRates.OfType<JsonObject>().Any(saved => Js.Text(saved["model"]) == Js.Text(baseline!["model"]))) continue;
                    merged.Add(baseline!.DeepClone());
                }
                result["rates"] = merged;
                return result;
            }
            return new JsonObject
            {
                ["rates"] = Pricing.DefaultRates(),
                ["checkedAt"] = Pricing.VerifiedAt,
                ["source"] = Pricing.Source,
                ["status"] = "snapshot",
            };
        }
    }

    /// <summary>从官方价目页更新单价；页面格式变了或取不到时抛异常，保留原有单价表不动。</summary>
    public async Task<JsonObject> RefreshAsync(CancellationToken ct)
    {
        JsonObject current = Get();
        using var officialTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        officialTimeout.CancelAfter(OfficialTimeout);
        using var partnerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        partnerTimeout.CancelAfter(PartnerTimeout);

        // 与 Promise.allSettled 一致：两个请求各自成败，互不影响
        using var officialRequest = new HttpRequestMessage(HttpMethod.Get, Pricing.Source);
        officialRequest.Headers.TryAddWithoutValidation("Accept", "text/markdown");
        using var partnerRequest = new HttpRequestMessage(HttpMethod.Get, Pricing.PartnerSource);
        Task<HttpResponseMessage> officialTask = SettleAsync(send(officialRequest, officialTimeout.Token));
        Task<HttpResponseMessage> partnerTask = SettleAsync(send(partnerRequest, partnerTimeout.Token));

        async Task<HttpResponseMessage> SettleAsync(Task<HttpResponseMessage> task)
        {
            try
            {
                return await task.ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { ReasonPhrase = error.Message };
            }
        }

        HttpResponseMessage official = await officialTask.ConfigureAwait(false);
        if (!official.IsSuccessStatusCode)
        {
            HttpResponseMessage partner = await partnerTask.ConfigureAwait(false);
            partner.Dispose();
            official.Dispose();
            throw new InvalidOperationException($"价格查询失败 ({(int)official.StatusCode})");
        }

        JsonArray rates;
        try
        {
            rates = Pricing.ParseOfficialPricing(await official.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            official.Dispose();
            (await partnerTask.ConfigureAwait(false)).Dispose();
            throw new InvalidOperationException("价格查询失败 (network)");
        }
        official.Dispose();
        if (rates.Count == 0)
        {
            (await partnerTask.ConfigureAwait(false)).Dispose();
            throw new InvalidOperationException("官方价格页面格式已变化");
        }

        JsonArray partnerRates = new();
        using (HttpResponseMessage partner = await partnerTask.ConfigureAwait(false))
        {
            if (partner.IsSuccessStatusCode)
            {
                try
                {
                    partnerRates = Pricing.ParsePartnerPricing(await partner.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                }
                catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    // 合作方价格取不到时沿用已保存的 Claude 单价
                }
            }
        }

        var merged = new JsonArray();
        foreach (var rate in rates) merged.Add(rate?.DeepClone());
        IEnumerable<JsonNode?> claudeRates = partnerRates.Count > 0
            ? partnerRates
            : current["rates"]!.AsArray().Where(rate => (Js.Text(rate?["model"]) ?? "").StartsWith("claude-", StringComparison.Ordinal));
        foreach (var rate in claudeRates)
        {
            merged.Add(rate?.DeepClone());
        }
        foreach (var baseline in Pricing.DefaultRates())
        {
            if (merged.OfType<JsonObject>().Any(existing => Js.Text(existing["model"]) == Js.Text(baseline!["model"]))) continue;
            merged.Add(baseline!.DeepClone());
        }

        var data = new JsonObject
        {
            ["rates"] = merged,
            ["checkedAt"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["source"] = Pricing.Source,
            ["status"] = "live",
        };
        lock (_gate)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path, data.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
        }
        return data;
    }
}
