using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Core.Accounts.Models;
using Core.Enhancement.Rpc;

namespace AntigravityManager.App.ViewModels;

/// <summary>账号详情弹窗顶部的配额池切换胶囊（如 Gemini 配额池 / Claude &amp; GPT 配额池）。</summary>
public sealed partial class QuotaPoolTabVm : ObservableObject
{
    public required string PoolKey { get; init; }
    public required string PoolTitle { get; init; }
    public required string SummaryBadge { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// 单张配额窗口（5 小时限额 / 7 天限额）详情卡片视图模型，直接对应弹窗三栏卡片 UI 绑定。
/// </summary>
public sealed class QuotaWindowCardVm
{
    private static readonly SolidColorBrush BrushDanger = Freeze("#EF4444");
    private static readonly SolidColorBrush BrushWarning = Freeze("#F59E0B");
    private static readonly SolidColorBrush BrushSuccess = Freeze("#10B981");

    public required string PoolKey { get; init; }
    public required string PoolTitle { get; init; }
    public required string BucketId { get; init; }
    public required bool IsWeekly { get; init; }
    public bool IsFiveHour => !IsWeekly;
    public string WindowTitle => IsWeekly ? "7 天限额" : "5 小时限额";

    // ---- 头部与通栏进度条 ----
    public required bool HasResetBadge { get; init; }
    public required string ResetBadgeText { get; init; }
    public required int RemainingPercent { get; init; }
    public string RemainingPercentText => $"{RemainingPercent}%";
    public bool IsCritical => RemainingPercent <= 15;
    public required Brush ProgressBrush { get; init; }

    // ---- 左栏：上个窗口用量 ----
    public required string PrevRangeText { get; init; }
    public required bool PrevHasData { get; init; }
    public required string PrevEmptyText { get; init; }
    public required string PrevRequestsText { get; init; }
    public required string PrevTokensText { get; init; }
    public required string PrevCostText { get; init; }
    public required string PrevSuccessRateText { get; init; }

    // ---- 中栏：当前窗口已用 ----
    public required string CurrRangeText { get; init; }
    public required bool CurrHasData { get; init; }
    public required string CurrEmptyText { get; init; }
    public required string CurrRequestsText { get; init; }
    public required string CurrTokensText { get; init; }
    public required string CurrCostText { get; init; }
    public required string CurrSuccessRateText { get; init; }

    // ---- 右栏：当前窗口预测 ----
    public required bool HasForecast { get; init; }
    public required string ForecastEmptyText { get; init; }
    public required string ForecastSubtitle { get; init; }
    public required string ForecastRemTokensText { get; init; }
    public required string ForecastRemRequestsText { get; init; }
    public required string ForecastFullUsdText { get; init; }
    public required string ForecastTrendText { get; init; }
    public required bool ForecastTrendIsWarning { get; init; }

    // ---- 底栏：观测元信息与过期告警 ----
    public required string SourceText { get; init; }
    public required string ObservedAtText { get; init; }
    public required string BoundaryText { get; init; }
    public required bool IsExpired { get; init; }
    public string ExpiredWarningText => "额度快照已过期，请刷新后再参考";

    /// <summary>从 Account.QuotaGroups / Models 提取待分析的配额桶输入列表（顺序：Gemini → Claude/GPT → 独立 Argon，每组先 5H 后 7 天）。</summary>
    public static List<QuotaWindowBucketInput> ExtractBucketInputs(Account account)
    {
        var caps = AccountCapabilityExtractor.Analyze(account);
        var inputs = new List<QuotaWindowBucketInput>();

        AppendGroupBuckets(
            inputs,
            account,
            poolKey: "gemini",
            poolTitle: $"{caps.GeminiVersionTitle} 配额池",
            family: QuotaPoolFamily.Gemini,
            isClaude: false,
            isArgon: false);

        AppendGroupBuckets(
            inputs,
            account,
            poolKey: "claude",
            poolTitle: $"{caps.ClaudeVersionTitle} 配额池",
            family: QuotaPoolFamily.ThirdParty,
            isClaude: true,
            isArgon: false);

        if (caps.HasArgonQuota)
        {
            AppendGroupBuckets(
                inputs,
                account,
                poolKey: "argon",
                poolTitle: $"{caps.ArgonTitle} 配额池",
                family: QuotaPoolFamily.Argon,
                isClaude: false,
                isArgon: true);
        }

        return inputs;
    }

    private static void AppendGroupBuckets(
        List<QuotaWindowBucketInput> inputs,
        Account account,
        string poolKey,
        string poolTitle,
        QuotaPoolFamily family,
        bool isClaude,
        bool isArgon)
    {
        var group = FindQuotaGroup(account.QuotaGroups, isClaude, isArgon);
        if (group is not null && group.Buckets.Count > 0)
        {
            var fiveH = group.Buckets.FirstOrDefault(IsFiveHourBucket);
            var weekly = group.Buckets.FirstOrDefault(IsWeeklyBucket);

            if (fiveH is not null)
            {
                inputs.Add(new QuotaWindowBucketInput(
                    PoolKey: poolKey,
                    PoolTitle: poolTitle,
                    Family: family,
                    BucketId: string.IsNullOrWhiteSpace(fiveH.BucketId) ? $"{poolKey}-5h" : fiveH.BucketId,
                    IsWeekly: false,
                    RemainingFraction: fiveH.RemainingFraction,
                    ResetTimeIso: fiveH.ResetTime ?? "",
                    ObservedAtUnixSec: fiveH.ObservedAt,
                    IsFallbackFromModels: false));
            }

            if (weekly is not null)
            {
                inputs.Add(new QuotaWindowBucketInput(
                    PoolKey: poolKey,
                    PoolTitle: poolTitle,
                    Family: family,
                    BucketId: string.IsNullOrWhiteSpace(weekly.BucketId) ? $"{poolKey}-weekly" : weekly.BucketId,
                    IsWeekly: true,
                    RemainingFraction: weekly.RemainingFraction,
                    ResetTimeIso: weekly.ResetTime ?? "",
                    ObservedAtUnixSec: weekly.ObservedAt,
                    IsFallbackFromModels: false));
            }

            if (fiveH is null && weekly is null)
            {
                var first = group.Buckets[0];
                inputs.Add(new QuotaWindowBucketInput(
                    PoolKey: poolKey,
                    PoolTitle: poolTitle,
                    Family: family,
                    BucketId: string.IsNullOrWhiteSpace(first.BucketId) ? $"{poolKey}-weekly" : first.BucketId,
                    IsWeekly: true,
                    RemainingFraction: first.RemainingFraction,
                    ResetTimeIso: first.ResetTime ?? "",
                    ObservedAtUnixSec: first.ObservedAt,
                    IsFallbackFromModels: false));
            }
            return;
        }

        if (isArgon) return;

        // 当摘要端点未返回 QuotaGroups（例如旧缓存或摘要 403）时，从模型级配额安全回退
        var matchedModels = (account.Models ?? new List<ModelQuota>())
            .Where(m => isClaude
                ? (m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                   || m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase))
                : m.Name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matchedModels.Count == 0) return;

        int minPct = matchedModels.Min(m => m.Percentage);
        string fallbackReset = matchedModels
            .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ResetTime)
                && (isClaude || (!m.Name.Contains("lite", StringComparison.OrdinalIgnoreCase) && !m.Name.Contains("image", StringComparison.OrdinalIgnoreCase))))
            ?.ResetTime
            ?? matchedModels.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ResetTime))?.ResetTime
            ?? "";

        inputs.Add(new QuotaWindowBucketInput(
            PoolKey: poolKey,
            PoolTitle: poolTitle,
            Family: family,
            BucketId: $"{poolKey}-weekly",
            IsWeekly: true,
            RemainingFraction: Math.Clamp(minPct / 100.0, 0.0, 1.0),
            ResetTimeIso: fallbackReset,
            ObservedAtUnixSec: null,
            IsFallbackFromModels: true));
    }

    /// <summary>第一阶段骨架卡片（0ms 同步渲染进度条、重置时间与过期提醒，三栏先显示加载提示）。</summary>
    public static List<QuotaWindowCardVm> BuildSkeletonCards(
        IReadOnlyList<QuotaWindowBucketInput> inputs,
        double nowMs,
        string loadingText = "正在统计本地窗口数据…")
    {
        var cards = new List<QuotaWindowCardVm>(inputs.Count);
        foreach (var input in inputs)
        {
            double frac = Math.Clamp(input.RemainingFraction, 0.0, 1.0);
            int pct = (int)Math.Round(frac * 100.0);
            double spanMs = input.IsWeekly ? 7 * 86_400_000.0 : 5 * 3_600_000.0;
            bool hasReset = TryParseIsoMs(input.ResetTimeIso, out double resetMs);
            bool isExpired = hasReset && nowMs > resetMs + 30_000.0;
            double currEnd = hasReset ? resetMs : nowMs;
            double currStart = currEnd - spanMs;
            double prevStart = currStart - spanMs;

            cards.Add(new QuotaWindowCardVm
            {
                PoolKey = input.PoolKey,
                PoolTitle = input.PoolTitle,
                BucketId = input.BucketId,
                IsWeekly = input.IsWeekly,
                HasResetBadge = hasReset,
                ResetBadgeText = hasReset ? $"重置于 {FormatShortLocal(resetMs)}" : "",
                RemainingPercent = pct,
                ProgressBrush = ResolveProgressBrush(pct),

                PrevRangeText = FormatRange(prevStart, currStart),
                PrevHasData = false,
                PrevEmptyText = loadingText,
                PrevRequestsText = "—",
                PrevTokensText = "—",
                PrevCostText = "—",
                PrevSuccessRateText = "—",

                CurrRangeText = FormatRange(currStart, currEnd),
                CurrHasData = false,
                CurrEmptyText = loadingText,
                CurrRequestsText = "—",
                CurrTokensText = "—",
                CurrCostText = "—",
                CurrSuccessRateText = "—",

                HasForecast = false,
                ForecastEmptyText = isExpired ? "额度快照已过期，请刷新后再参考" : loadingText,
                ForecastSubtitle = "",
                ForecastRemTokensText = "—",
                ForecastRemRequestsText = "—",
                ForecastFullUsdText = "—",
                ForecastTrendText = "—",
                ForecastTrendIsWarning = false,

                SourceText = input.IsFallbackFromModels ? "模型配额回退" : "主动 API 查询",
                ObservedAtText = FormatObservedAt(input.ObservedAtUnixSec),
                BoundaryText = hasReset && !input.IsFallbackFromModels ? "边界：Provider 明确时间" : "边界：本地推算窗口",
                IsExpired = isExpired,
            });
        }
        return cards;
    }

    /// <summary>第二阶段完整卡片（填入 QuotaWindowAnalytics 聚合结果）。</summary>
    public static List<QuotaWindowCardVm> BuildFromAnalytics(IReadOnlyList<QuotaWindowCardData> items)
    {
        var cards = new List<QuotaWindowCardVm>(items.Count);
        foreach (var d in items)
        {
            bool hasReset = d.ResetTimeMs is { } resetMs && double.IsFinite(resetMs);
            var prev = d.PreviousWindow;
            var curr = d.CurrentWindow;
            var fc = d.Forecast;

            string trendText = "—";
            bool trendWarning = false;
            if (fc.ExhaustInMs is { } exhaustMs)
            {
                trendText = FormatExhaustCountdown(exhaustMs);
                trendWarning = true;
            }
            else if (fc.EndRemainingPercent is { } endRemain)
            {
                trendText = $"重置前余 ~{endRemain}%";
                trendWarning = endRemain <= 15;
            }

            cards.Add(new QuotaWindowCardVm
            {
                PoolKey = d.PoolKey,
                PoolTitle = d.PoolTitle,
                BucketId = d.BucketId,
                IsWeekly = d.IsWeekly,
                HasResetBadge = hasReset,
                ResetBadgeText = hasReset ? $"重置于 {FormatShortLocal(d.ResetTimeMs!.Value)}" : "",
                RemainingPercent = d.RemainingPercent,
                ProgressBrush = ResolveProgressBrush(d.RemainingPercent),

                PrevRangeText = FormatRange(prev.StartMs, prev.EndMs),
                PrevHasData = prev.HasData,
                PrevEmptyText = string.IsNullOrWhiteSpace(prev.EmptyReason) ? "上个窗口暂无本机记录" : prev.EmptyReason,
                PrevRequestsText = prev.HasData ? FormatCompactCount(prev.RequestCount) : "0",
                PrevTokensText = prev.HasData ? FormatCompactTokens(prev.TotalTokens) : "0",
                PrevCostText = prev.HasData ? FormatCost(prev.CostUsd) : "$0.00",
                PrevSuccessRateText = prev.HasData ? $"{prev.SuccessRatePercent:0.00}%" : "—",

                CurrRangeText = FormatRange(curr.StartMs, curr.EndMs),
                CurrHasData = curr.HasData,
                CurrEmptyText = string.IsNullOrWhiteSpace(curr.EmptyReason) ? "窗口统计暂未采集" : curr.EmptyReason,
                CurrRequestsText = curr.HasData ? FormatCompactCount(curr.RequestCount) : "0",
                CurrTokensText = curr.HasData ? FormatCompactTokens(curr.TotalTokens) : "0",
                CurrCostText = curr.HasData ? FormatCost(curr.CostUsd) : "$0.00",
                CurrSuccessRateText = curr.HasData ? $"{curr.SuccessRatePercent:0.00}%" : "—",

                HasForecast = fc.HasForecast,
                ForecastEmptyText = string.IsNullOrWhiteSpace(fc.EmptyReason) ? "暂无可用预测依据，暂不预测" : fc.EmptyReason,
                ForecastSubtitle = fc.HasForecast ? "基于本窗口实测速率推算" : "",
                ForecastRemTokensText = fc.RemainingTokens is { } remTok ? $"≈ {FormatCompactTokens(remTok)}" : "—",
                ForecastRemRequestsText = fc.RemainingRequests is { } remReq ? $"≈ {FormatCompactCount(remReq)} 次" : "—",
                ForecastFullUsdText = fc.FullWindowUsd is { } fullUsd ? $"≈ {FormatCost(fullUsd)}" : "—",
                ForecastTrendText = trendText,
                ForecastTrendIsWarning = trendWarning,

                SourceText = d.IsFallbackFromModels ? "模型配额回退" : "主动 API 查询",
                ObservedAtText = FormatObservedAt(d.ObservedAtUnixSec),
                BoundaryText = d.HasExplicitBoundary ? "边界：Provider 明确时间" : "边界：本地推算窗口",
                IsExpired = d.IsExpired,
            });
        }
        return cards;
    }

    public static List<QuotaPoolTabVm> BuildPoolTabs(IReadOnlyList<QuotaWindowCardVm> cards, string? selectedPoolKey)
    {
        var tabs = new List<QuotaPoolTabVm>();
        foreach (var group in cards.GroupBy(c => c.PoolKey, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            string summary = string.Join(" / ", group.Select(c => $"{c.RemainingPercent}%"));
            tabs.Add(new QuotaPoolTabVm
            {
                PoolKey = first.PoolKey,
                PoolTitle = first.PoolTitle,
                SummaryBadge = summary,
            });
        }

        if (tabs.Count > 0)
        {
            var active = tabs.FirstOrDefault(t => string.Equals(t.PoolKey, selectedPoolKey, StringComparison.OrdinalIgnoreCase)) ?? tabs[0];
            active.IsSelected = true;
        }

        return tabs;
    }

    private static QuotaGroup? FindQuotaGroup(List<QuotaGroup>? groups, bool wantThirdParty, bool wantArgon)
    {
        if (groups is null || groups.Count == 0) return null;
        return groups.FirstOrDefault(g =>
        {
            string gname = g.DisplayName ?? "";
            bool isArgon = gname.Contains("argon", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("neon", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("argon", StringComparison.OrdinalIgnoreCase)
                                   || b.BucketId.Contains("neon", StringComparison.OrdinalIgnoreCase));
            if (wantArgon) return isArgon;
            if (isArgon) return false;

            bool isThirdParty = gname.Contains("claude", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("3p", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("3p", StringComparison.OrdinalIgnoreCase)
                                   || b.BucketId.Contains("claude", StringComparison.OrdinalIgnoreCase)
                                   || b.BucketId.Contains("gpt", StringComparison.OrdinalIgnoreCase));

            return wantThirdParty
                ? isThirdParty
                : !isThirdParty && (gname.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                    || g.Buckets.Any(b => b.BucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase)));
        });
    }

    private static bool IsWeeklyBucket(QuotaBucket b) =>
        b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
        || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
        || b.Window.Contains("7d", StringComparison.OrdinalIgnoreCase)
        || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase);

    private static bool IsFiveHourBucket(QuotaBucket b) =>
        b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
        || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
        || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase)
        || b.BucketId.Contains("hour", StringComparison.OrdinalIgnoreCase);

    private static Brush ResolveProgressBrush(int pct) => pct switch
    {
        <= 15 => BrushDanger,
        <= 59 => BrushWarning,
        _ => BrushSuccess,
    };

    internal static string FormatCompactCount(int value) =>
        value >= 1_000_000 ? $"{value / 1_000_000.0:0.0}M"
        : value >= 1_000 ? $"{value / 1_000.0:0.0}K"
        : value.ToString(CultureInfo.InvariantCulture);

    internal static string FormatCompactTokens(double tokens) =>
        tokens >= 1_000_000_000 ? $"{tokens / 1_000_000_000.0:0.0}B"
        : tokens >= 1_000_000 ? $"{tokens / 1_000_000.0:0.0}M"
        : tokens >= 1_000 ? $"{tokens / 1_000.0:0.0}K"
        : $"{tokens:0}";

    internal static string FormatCost(double usd) =>
        usd <= 0 ? "$0.00"
        : usd < 0.01 ? $"${usd:0.0000}"
        : $"${usd:0.00}";

    private static string FormatShortLocal(double unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(unixMs))
            .ToLocalTime()
            .ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);

    private static string FormatRange(double startMs, double endMs) =>
        $"{FormatShortLocal(startMs)} — {FormatShortLocal(endMs)}";

    private static string FormatObservedAt(long? observedAtSec) =>
        observedAtSec is > 0
            ? $"{DateTimeOffset.FromUnixTimeSeconds(observedAtSec.Value).ToLocalTime():MM/dd HH:mm} 最近观测时间"
            : "尚未记录观测时间";

    private static string FormatExhaustCountdown(double ms)
    {
        if (ms <= 0) return "即将耗尽";
        double mins = ms / 60_000.0;
        if (mins < 60) return $"约 {Math.Max(1, (int)Math.Ceiling(mins))}m 耗尽";
        int totalMins = (int)Math.Round(mins);
        int hours = totalMins / 60;
        int remMins = totalMins % 60;
        if (hours < 24) return $"约 {hours}h {remMins}m 耗尽";
        int days = hours / 24;
        int remHours = hours % 24;
        return $"约 {days}d {remHours}h 耗尽";
    }

    private static bool TryParseIsoMs(string? iso, out double ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(iso)) return false;
        if (!DateTimeOffset.TryParse(
                iso.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
            return false;
        ms = parsed.ToUnixTimeMilliseconds();
        return double.IsFinite(ms) && ms > 0;
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex)!;
        brush.Freeze();
        return brush;
    }
}
