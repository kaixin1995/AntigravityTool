using System.Globalization;
using System.Text.Json.Nodes;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>配额池模型家族标识。</summary>
public enum QuotaPoolFamily
{
    Gemini,
    ThirdParty,
    Argon,
}

/// <summary>单个待分析的配额桶快照输入。</summary>
public sealed record QuotaWindowBucketInput(
    string PoolKey,
    string PoolTitle,
    QuotaPoolFamily Family,
    string BucketId,
    bool IsWeekly,
    double RemainingFraction,
    string ResetTimeIso,
    long? ObservedAtUnixSec,
    bool IsFallbackFromModels = false);

/// <summary>单个配额时间窗口内的本地请求聚合统计。</summary>
public sealed record QuotaWindowPeriodStats(
    double StartMs,
    double EndMs,
    bool HasData,
    int RequestCount,
    int SuccessCount,
    int ErrorCount,
    double TotalTokens,
    double CostUsd,
    double SuccessRatePercent,
    string EmptyReason);

/// <summary>当前配额窗口的容量与耗尽趋势预测。</summary>
public sealed record QuotaWindowForecastResult(
    bool HasForecast,
    double? RemainingTokens,
    int? RemainingRequests,
    double? FullWindowUsd,
    double? ExhaustInMs,
    int? EndRemainingPercent,
    string EmptyReason);

/// <summary>单张配额窗口（5 小时限额 / 7 天限额）详情卡片数据包。</summary>
public sealed record QuotaWindowCardData(
    string PoolKey,
    string PoolTitle,
    QuotaPoolFamily Family,
    string BucketId,
    bool IsWeekly,
    int RemainingPercent,
    double RemainingFraction,
    double? ResetTimeMs,
    long? ObservedAtUnixSec,
    bool HasExplicitBoundary,
    bool IsFallbackFromModels,
    bool IsExpired,
    QuotaWindowPeriodStats PreviousWindow,
    QuotaWindowPeriodStats CurrentWindow,
    QuotaWindowForecastResult Forecast);

/// <summary>
/// 纯只读的账号配额窗口（5 小时 / 7 天）统计与预测计算器：
/// 将账号 API 拉取的配额桶快照与本机客户端会话请求库按时间窗口、模型家族与账号时间线精确对齐，
/// 产出「上个窗口用量 · 当前窗口已用 · 当前窗口预测」三栏数据；全程零副作用，不修改账号时间线。
/// </summary>
internal static class QuotaWindowAnalytics
{
    internal const double FiveHoursMs = 5 * 60 * 60 * 1000.0;
    internal const double SevenDaysMs = 7 * 24 * 60 * 60 * 1000.0;
    private const double ExpiryToleranceMs = 30_000.0;

    private readonly record struct MatchedRequest(
        double BilledAtMs,
        double TotalTokens,
        double CostUsd,
        bool IsError);

    public static IReadOnlyList<QuotaWindowCardData> BuildCards(
        string? accountEmail,
        bool isCurrentActiveAccount,
        int knownAccountCount,
        IReadOnlyList<QuotaWindowBucketInput> buckets,
        JsonArray? requests,
        JsonArray? rates,
        string pricingMode,
        QuotaTracker quota,
        double nowMs)
    {
        if (buckets is null || buckets.Count == 0)
            return Array.Empty<QuotaWindowCardData>();

        string targetEmail = NormalizeEmail(accountEmail);
        string effectiveMode = pricingMode == "standard" ? "standard" : "promo";
        bool hasSeparateArgonPool = buckets.Any(b => b.Family == QuotaPoolFamily.Argon);
        bool timelineEmpty = quota.Accounts().Count == 0;
        bool allowUnattributedRequests = timelineEmpty && (knownAccountCount <= 1 || isCurrentActiveAccount);

        List<JsonObject> history = quota.HistorySnapshot();
        JsonArray? latestEstimates = targetEmail.Length > 0 ? quota.LatestEstimates(targetEmail) : null;

        // 预先按家族归类属于当前账号的请求（按计费时刻升序排列），避免多桶重复扫描和重复估价
        var requestsByFamily = new Dictionary<QuotaPoolFamily, List<MatchedRequest>>
        {
            [QuotaPoolFamily.Gemini] = new(),
            [QuotaPoolFamily.ThirdParty] = new(),
            [QuotaPoolFamily.Argon] = new(),
        };

        if (requests is not null)
        {
            foreach (var node in requests)
            {
                if (node is not JsonObject req) continue;
                double? ts = Js.Finite(req["timestampMs"]);
                if (ts is not { } timestampMs || !double.IsFinite(timestampMs) || timestampMs <= 0) continue;

                double durationMs = Js.Finite(req["durationMs"]) is { } dur && dur > 0 ? dur : 0;
                double billedAtMs = timestampMs + durationMs;

                if (!BelongsToAccount(req, billedAtMs, targetEmail, quota, allowUnattributedRequests))
                    continue;

                string modelLabel = Js.Truthy(req["model"]) ? Js.String(req["model"]) : "";
                if (TryResolveFamily(modelLabel, hasSeparateArgonPool) is not { } family)
                    continue;

                double totalTokens = Js.Number(req["inputTokens"]) + Js.Number(req["cacheReadTokens"]) + Js.Number(req["outputTokens"]);
                double costUsd = Pricing.EstimateCost(req, rates, effectiveMode) ?? 0.0;
                bool isError = !string.IsNullOrEmpty(Js.Text(req["error"]));

                requestsByFamily[family].Add(new MatchedRequest(billedAtMs, totalTokens, costUsd, isError));
            }
        }

        foreach (var list in requestsByFamily.Values)
            list.Sort((a, b) => a.BilledAtMs.CompareTo(b.BilledAtMs));

        var results = new List<QuotaWindowCardData>(buckets.Count);
        foreach (var bucket in buckets)
        {
            var familyRequests = requestsByFamily[bucket.Family];
            results.Add(BuildSingleCard(
                bucket,
                targetEmail,
                allowUnattributedRequests,
                familyRequests,
                history,
                latestEstimates,
                nowMs));
        }

        return results;
    }

    private static QuotaWindowCardData BuildSingleCard(
        QuotaWindowBucketInput bucket,
        string targetEmail,
        bool allowUnscopedHistory,
        List<MatchedRequest> familyRequests,
        List<JsonObject> history,
        JsonArray? latestEstimates,
        double nowMs)
    {
        double fraction = Math.Clamp(bucket.RemainingFraction, 0.0, 1.0);
        int remainingPct = (int)Math.Round(fraction * 100.0);
        double spanMs = bucket.IsWeekly ? SevenDaysMs : FiveHoursMs;

        bool parsedReset = TryParseResetTimeMs(bucket.ResetTimeIso, out double parsedResetMs);
        double? resetMs = parsedReset ? parsedResetMs : null;
        bool hasExplicitBoundary = parsedReset && !bucket.IsFallbackFromModels;
        bool isExpired = parsedReset && nowMs > parsedResetMs + ExpiryToleranceMs;

        double currentEndMs = parsedReset ? parsedResetMs : nowMs;
        double currentStartMs = currentEndMs - spanMs;

        var matchingHistory = FilterBucketHistory(history, targetEmail, allowUnscopedHistory, bucket);

        // 若历史记录中存在比默认起点更晚的前次重置边界，收紧当前窗口起点（与 QuotaTracker 口径一致）
        if (parsedReset && fraction < 1.0)
        {
            JsonObject? tighterPrev = matchingHistory
                .Where(sample => Js.Truthy(sample["active"])
                    && Js.Finite(sample["resetTimeMs"]) is { } prevReset
                    && Math.Abs(prevReset - parsedResetMs) > 60_000
                    && prevReset > currentStartMs
                    && prevReset < parsedResetMs)
                .OrderByDescending(sample => Js.Finite(sample["resetTimeMs"]) ?? 0)
                .FirstOrDefault();

            if (tighterPrev is not null)
            {
                double prevReset = Js.Finite(tighterPrev["resetTimeMs"]) ?? double.NaN;
                double boundary = Js.Finite(tighterPrev["lastAt"]) is { } lastAt
                    ? Math.Min(prevReset, lastAt)
                    : prevReset;
                if (double.IsFinite(boundary) && boundary > currentStartMs)
                    currentStartMs = boundary;
            }
        }

        // 计算上个窗口起止时间
        (double prevStartMs, double prevEndMs) = ResolvePreviousWindowBounds(
            bucket.IsWeekly,
            spanMs,
            currentStartMs,
            matchingHistory,
            familyRequests);

        var currentStats = AggregatePeriod(
            familyRequests,
            currentStartMs,
            currentEndMs,
            includeEndBoundary: true,
            upperExclusiveGuard: double.PositiveInfinity,
            emptyReason: fraction < 0.995 ? "窗口统计暂未采集" : "本窗口暂无请求记录");

        var prevStats = AggregatePeriod(
            familyRequests,
            prevStartMs,
            prevEndMs,
            includeEndBoundary: true,
            upperExclusiveGuard: currentStartMs,
            emptyReason: "上个窗口暂无本机记录");

        var forecast = BuildForecast(
            bucket,
            fraction,
            resetMs,
            isExpired,
            currentStartMs,
            currentStats,
            latestEstimates,
            nowMs);

        return new QuotaWindowCardData(
            PoolKey: bucket.PoolKey,
            PoolTitle: bucket.PoolTitle,
            Family: bucket.Family,
            BucketId: bucket.BucketId,
            IsWeekly: bucket.IsWeekly,
            RemainingPercent: remainingPct,
            RemainingFraction: fraction,
            ResetTimeMs: resetMs,
            ObservedAtUnixSec: bucket.ObservedAtUnixSec,
            HasExplicitBoundary: hasExplicitBoundary,
            IsFallbackFromModels: bucket.IsFallbackFromModels,
            IsExpired: isExpired,
            PreviousWindow: prevStats,
            CurrentWindow: currentStats,
            Forecast: forecast);
    }

    private static (double StartMs, double EndMs) ResolvePreviousWindowBounds(
        bool isWeekly,
        double spanMs,
        double currentStartMs,
        List<JsonObject> matchingHistory,
        List<MatchedRequest> familyRequests)
    {
        // 1. 优先采用历史配额样本中最近一次早于当前窗口起点的真实窗口边界
        JsonObject? previousSample = matchingHistory
            .Where(sample => Js.Finite(sample["resetTimeMs"]) is { } histReset
                && histReset <= currentStartMs + 60_000
                && histReset < currentStartMs + spanMs * 0.5)
            .OrderByDescending(sample => Js.Finite(sample["resetTimeMs"]) ?? 0)
            .FirstOrDefault();

        if (previousSample is not null && Js.Finite(previousSample["resetTimeMs"]) is { } prevResetMs)
        {
            double clampedEnd = Math.Min(prevResetMs, currentStartMs);
            return (clampedEnd - spanMs, clampedEnd);
        }

        // 2. 7 天周期按连续自然周期直接前推 7 天
        if (isWeekly)
            return (currentStartMs - spanMs, currentStartMs);

        // 3. 5 小时动态按需窗口：若紧邻前 5 小时有请求则用紧邻窗口，否则反推上一次活跃 5H 请求簇
        double adjacentStart = currentStartMs - spanMs;
        bool hasAdjacentRequests = familyRequests.Any(r => r.BilledAtMs >= adjacentStart && r.BilledAtMs < currentStartMs);
        if (hasAdjacentRequests)
            return (adjacentStart, currentStartMs);

        var earlier = familyRequests.Where(r => r.BilledAtMs < currentStartMs).ToList();
        if (earlier.Count == 0)
            return (adjacentStart, currentStartMs);

        double clusterStart = earlier[0].BilledAtMs;
        foreach (var req in earlier)
        {
            if (req.BilledAtMs > clusterStart + spanMs)
                clusterStart = req.BilledAtMs;
        }
        double clusterEnd = Math.Min(clusterStart + spanMs, currentStartMs);
        return (clusterStart, clusterEnd);
    }

    private static QuotaWindowPeriodStats AggregatePeriod(
        List<MatchedRequest> familyRequests,
        double startMs,
        double endMs,
        bool includeEndBoundary,
        double upperExclusiveGuard,
        string emptyReason)
    {
        int total = 0;
        int errors = 0;
        double tokens = 0;
        double cost = 0;

        foreach (var req in familyRequests)
        {
            if (req.BilledAtMs < startMs) continue;
            if (req.BilledAtMs >= upperExclusiveGuard) break;
            if (includeEndBoundary ? req.BilledAtMs > endMs : req.BilledAtMs >= endMs) break;

            total++;
            if (req.IsError) errors++;
            tokens += req.TotalTokens;
            cost += req.CostUsd;
        }

        if (total == 0)
        {
            return new QuotaWindowPeriodStats(
                StartMs: startMs,
                EndMs: endMs,
                HasData: false,
                RequestCount: 0,
                SuccessCount: 0,
                ErrorCount: 0,
                TotalTokens: 0,
                CostUsd: 0,
                SuccessRatePercent: 0,
                EmptyReason: emptyReason);
        }

        int success = Math.Max(0, total - errors);
        double successRate = success * 100.0 / total;
        return new QuotaWindowPeriodStats(
            StartMs: startMs,
            EndMs: endMs,
            HasData: true,
            RequestCount: total,
            SuccessCount: success,
            ErrorCount: errors,
            TotalTokens: tokens,
            CostUsd: cost,
            SuccessRatePercent: successRate,
            EmptyReason: "");
    }

    private static QuotaWindowForecastResult BuildForecast(
        QuotaWindowBucketInput bucket,
        double remainingFraction,
        double? resetMs,
        bool isExpired,
        double currentStartMs,
        QuotaWindowPeriodStats currentStats,
        JsonArray? latestEstimates,
        double nowMs)
    {
        if (isExpired)
            return new QuotaWindowForecastResult(false, null, null, null, null, null, "额度快照已过期，请刷新后再参考");

        double usedFraction = Math.Clamp(1.0 - remainingFraction, 0.0, 1.0);

        // 优先使用 QuotaTracker 多检查点校准的满额估算（能排除跨设备断层干扰）
        JsonObject? matchedEst = FindMatchingEstimate(latestEstimates, bucket);
        double? trackerFullTokens = matchedEst is not null ? Js.Finite(matchedEst["estimateTokens"]) : null;
        double? trackerFullUsd = matchedEst is not null ? Js.Finite(matchedEst["estimateUsd"]) : null;

        bool hasTrackerEstimate = trackerFullTokens is > 0;
        bool hasDirectWindowBasis = usedFraction >= 0.02 && currentStats.RequestCount >= 3 && currentStats.TotalTokens > 0;

        if (!hasTrackerEstimate && !hasDirectWindowBasis)
            return new QuotaWindowForecastResult(false, null, null, null, null, null, "暂无可用预测依据，暂不预测");

        double? fullTokens = hasTrackerEstimate
            ? trackerFullTokens
            : (usedFraction > 0 ? currentStats.TotalTokens / usedFraction : null);
        double? fullUsd = trackerFullUsd is > 0
            ? trackerFullUsd
            : (usedFraction > 0 && currentStats.CostUsd > 0 ? currentStats.CostUsd / usedFraction : null);

        double? remainingTokens = fullTokens is > 0 ? fullTokens.Value * remainingFraction : null;
        int? remainingRequests = usedFraction > 0 && currentStats.RequestCount > 0
            ? (int)Math.Max(0, Math.Floor(remainingFraction * currentStats.RequestCount / usedFraction + 1e-9))
            : null;

        double? exhaustInMs = null;
        int? endRemainingPercent = null;
        if (resetMs is { } reset && nowMs > currentStartMs + 60_000 && nowMs < reset && usedFraction > 0)
        {
            double elapsedMs = nowMs - currentStartMs;
            double remainWindowMs = reset - nowMs;
            double burnRatePerMs = usedFraction / elapsedMs;
            double projectedAdditional = burnRatePerMs * remainWindowMs;

            if (remainingFraction <= 0.001)
                exhaustInMs = 0;
            else if (projectedAdditional >= remainingFraction)
                exhaustInMs = remainingFraction / burnRatePerMs;
            else
                endRemainingPercent = (int)Math.Clamp(Math.Round((remainingFraction - projectedAdditional) * 100.0), 0, 100);
        }

        return new QuotaWindowForecastResult(
            HasForecast: true,
            RemainingTokens: remainingTokens,
            RemainingRequests: remainingRequests,
            FullWindowUsd: fullUsd,
            ExhaustInMs: exhaustInMs,
            EndRemainingPercent: endRemainingPercent,
            EmptyReason: "");
    }

    private static List<JsonObject> FilterBucketHistory(
        List<JsonObject> history,
        string targetEmail,
        bool allowUnscopedHistory,
        QuotaWindowBucketInput bucket)
    {
        if (history.Count == 0) return new List<JsonObject>();

        bool hasAnyScoped = history.Any(s => (Js.Text(s["id"]) ?? "").Contains("::", StringComparison.Ordinal));
        var scoped = new List<JsonObject>();
        var unscoped = new List<JsonObject>();

        foreach (var sample in history)
        {
            string rawId = Js.Text(sample["id"]) ?? "";
            if (rawId.Length == 0) continue;

            int sep = rawId.IndexOf("::", StringComparison.Ordinal);
            string sampleEmail = sep >= 0 ? NormalizeEmail(rawId[..sep]) : "";
            string sampleBucketId = sep >= 0 ? rawId[(sep + 2)..] : rawId;
            if (!BucketMatches(sampleBucketId, bucket)) continue;

            if (sep >= 0)
            {
                if (targetEmail.Length > 0 && string.Equals(sampleEmail, targetEmail, StringComparison.Ordinal))
                    scoped.Add(sample);
            }
            else if (allowUnscopedHistory || (!hasAnyScoped && targetEmail.Length == 0))
            {
                unscoped.Add(sample);
            }
        }

        return scoped.Count > 0 ? scoped : unscoped;
    }

    private static JsonObject? FindMatchingEstimate(JsonArray? estimates, QuotaWindowBucketInput bucket)
    {
        if (estimates is null) return null;
        foreach (var node in estimates)
        {
            if (node is not JsonObject obj) continue;
            string id = Js.Text(obj["bucketId"]) ?? "";
            if (BucketMatches(id, bucket)) return obj;
        }
        return null;
    }

    private static bool BucketMatches(string candidateBucketId, QuotaWindowBucketInput target)
    {
        if (string.IsNullOrWhiteSpace(candidateBucketId)) return false;
        if (!string.IsNullOrWhiteSpace(target.BucketId)
            && string.Equals(candidateBucketId, target.BucketId, StringComparison.OrdinalIgnoreCase))
            return true;

        string lower = candidateBucketId.ToLowerInvariant();
        bool isWeekly = lower.Contains("week") || lower.Contains("7d");
        bool isFiveHour = lower.Contains("5h") || lower.Contains("hour");
        if (target.IsWeekly && !isWeekly) return false;
        if (!target.IsWeekly && !isFiveHour) return false;

        bool isArgon = lower.Contains("argon") || lower.Contains("neon");
        bool isThirdParty = lower.Contains("claude") || lower.Contains("gpt") || lower.Contains("3p");
        bool isGemini = !isThirdParty && !isArgon && (lower.Contains("gemini") || lower.Contains("orchestrator"));

        return target.Family switch
        {
            QuotaPoolFamily.Argon => isArgon,
            QuotaPoolFamily.ThirdParty => isThirdParty,
            _ => isGemini,
        };
    }

    private static bool BelongsToAccount(
        JsonObject req,
        double billedAtMs,
        string targetEmail,
        QuotaTracker quota,
        bool allowUnattributedRequests)
    {
        string explicitEmail = NormalizeEmail(Js.Text(req["accountEmail"]));
        string resolved = explicitEmail.Length > 0 ? explicitEmail : quota.EmailAt(billedAtMs);
        if (resolved.Length > 0)
            return targetEmail.Length > 0 && string.Equals(resolved, targetEmail, StringComparison.Ordinal);

        return allowUnattributedRequests;
    }

    internal static QuotaPoolFamily? TryResolveFamily(string modelLabel, bool hasSeparateArgonPool)
    {
        if (string.IsNullOrWhiteSpace(modelLabel)) return null;
        if (modelLabel.Contains("claude", StringComparison.OrdinalIgnoreCase)
            || modelLabel.Contains("gpt", StringComparison.OrdinalIgnoreCase))
            return QuotaPoolFamily.ThirdParty;

        if (hasSeparateArgonPool
            && (modelLabel.Contains("argon", StringComparison.OrdinalIgnoreCase)
                || modelLabel.Contains("neon", StringComparison.OrdinalIgnoreCase)))
            return QuotaPoolFamily.Argon;

        if (modelLabel.Contains("gemini", StringComparison.OrdinalIgnoreCase)
            || modelLabel.Contains("orchestrator", StringComparison.OrdinalIgnoreCase))
            return QuotaPoolFamily.Gemini;

        return null;
    }

    private static bool TryParseResetTimeMs(string? resetTimeIso, out double resetMs)
    {
        resetMs = 0;
        if (string.IsNullOrWhiteSpace(resetTimeIso)) return false;
        if (!DateTimeOffset.TryParse(
                resetTimeIso.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
            return false;

        resetMs = parsed.ToUnixTimeMilliseconds();
        return double.IsFinite(resetMs) && resetMs > 0;
    }

    private static string NormalizeEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? "" : email.Trim().ToLowerInvariant();
}
