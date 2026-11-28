using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Windows;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;

namespace AntigravityManager.App.ViewModels;

/// <summary>单价表里的一行（USD / 百万 token）。</summary>
public sealed class PricingRateVm
{
    public required string Model { get; init; }
    public required double Input { get; init; }
    public required double Output { get; init; }
    public required double Cache { get; init; }
    public required string CacheWrite { get; init; }
    public required string Schedule { get; init; }
    public required string Source { get; init; }
    public required string VerifiedAt { get; init; }
}

/// <summary>最近会话里的一行。</summary>
public sealed class SessionUsageVm
{
    public SessionUsageVm(SessionUsageRow row) => Row = row;

    public SessionUsageRow Row { get; }
    public string Title => Row.Title.Length > 40 ? Row.Title[..40] + "…" : Row.Title;
    public string Model => string.IsNullOrWhiteSpace(Row.AccountEmail) ? Row.Model : $"{Row.Model} · {Row.AccountEmail}";
    public string AccountEmail => Row.AccountEmail;
    public string TurnCount => $"{Row.TurnCount}";
    public string Requests => $"{Row.RequestCount}";
    public string TotalTokens => EnhancementFormat.Compact(Row.TotalTokens);
    public string OutputTokens => EnhancementFormat.Compact(Row.OutputTokens);
    /// <summary>表格里的合并列："轮次 / 请求"。</summary>
    public string TurnsAndRequests => $"{Row.TurnCount} / {Row.RequestCount}";
    /// <summary>表格里的合并列："Token 总 / 输出"。</summary>
    public string Tokens => $"{TotalTokens} / {OutputTokens}";
    public string CacheHit => Row.CacheHitPercent is { } percent ? $"{percent:0.0}%" : "—";
    public string Speed => Row.Tps is { } tps ? $"{tps:0.0} tok/s" : "—";
    public string Ttft => Row.AverageTtftMs is { } ttft ? $"{ttft / 1000:0.00} s" : "—";
    public string Cost => Row.CostUsd is { } cost && Row.RequestCount > 0 ? $"${cost:0.0000}" : "—";
    public string Updated => Row.UpdatedAt?.ToLocalTime().ToString("MM-dd HH:mm") ?? "";
}

internal static class EnhancementFormat
{
    public static string Compact(double value) =>
        value >= 100_000_000 ? $"{value / 1_000_000_000:0.00}B"
        : value >= 1_000_000 ? $"{value / 1_000_000:0.00}M"
        : value >= 10_000 ? $"{value / 1000:0.0}K"
        : $"{value:0}";

    public static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) ? number
        : node is JsonValue integer && integer.TryGetValue(out long whole) ? whole
        : null;

    public static string Money(double value) => value >= 1 ? $"{value:0.##}" : $"{value:0.###}";
}

/// <summary>按模型聚合的健康率与用量分布行。</summary>
public sealed class ModelBreakdownVm(ModelBreakdownRow row)
{
    public string Model => row.Model;
    public string RequestsText => $"{row.Requests} 次";
    public string SuccessRateText => $"{row.SuccessRatePercent:0.#}% 成功";
    public string TokensText => $"{EnhancementFormat.Compact(row.TotalTokens)}（出 {EnhancementFormat.Compact(row.OutputTokens)}）";
    public double TokenSharePercent => Math.Clamp(row.TokenSharePercent, 0, 100);
    public string CostText => row.CostUsd > 0 ? $"≈ ${row.CostUsd:0.0000}" : "—";
    public bool HasErrors => row.ErrorCount > 0;
}

/// <summary>单次模型请求事件明细行。</summary>
public sealed class RequestEventVm(RequestEventRow row)
{
    public string TimeText => row.Timestamp?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "—";
    public string Model => string.IsNullOrWhiteSpace(row.AccountEmail) ? row.Model : $"{row.Model} · {row.AccountEmail}";
    public string TokensText => $"{EnhancementFormat.Compact(row.InputTokens + row.CacheReadTokens + row.OutputTokens)} / {EnhancementFormat.Compact(row.OutputTokens)}";
    public string CacheHitText => row.CacheHitPercent is { } h ? $"{h:0.0}%" : "—";
    public string SpeedText => row.Tps is { } s ? $"{s:0.0} tok/s" : "—";
    public string TtftText => row.TtftMs is { } t ? $"{t / 1000:0.00} s" : "—";
    public string CostText => row.CostUsd is { } c ? $"${c:0.0000}" : "—";
    public string StatusText => row.Error.Length > 0 ? "错误" : "成功";
    public bool IsError => row.Error.Length > 0;
    public string TooltipText =>
        (string.IsNullOrWhiteSpace(row.AccountEmail) ? row.Model : $"{row.Model}（{row.AccountEmail}）")
        + (row.Error.Length > 0 ? $"\n错误：{row.Error}" : "");
}

/// <summary>错误事件明细行。</summary>
public sealed class ErrorEventVm(ErrorEventRow row)
{
    public string TimeText => row.Timestamp?.ToLocalTime().ToString("MM-dd HH:mm:ss") ?? "—";
    public string Model => string.IsNullOrWhiteSpace(row.AccountEmail) ? row.Model : $"{row.Model} · {row.AccountEmail}";
    public string ErrorText => row.Error;
}

/// <summary>
/// 「参考费用」页：官方 API 单价表 + 本地用量看板（汇总 / 模型健康分布 / 最近会话 / 请求事件 / 错误事件）。
/// 参考费用只用于横向比较用量，不代表订阅套餐的实际计费。
/// </summary>
public partial class PricingViewModel : ObservableObject
{
    [ObservableProperty] private ObservableCollection<PricingRateVm> _rates = [];
    [ObservableProperty] private ObservableCollection<SessionUsageVm> _sessions = [];
    [ObservableProperty] private ObservableCollection<ModelBreakdownVm> _modelBreakdowns = [];
    [ObservableProperty] private ObservableCollection<RequestEventVm> _recentRequests = [];
    [ObservableProperty] private ObservableCollection<ErrorEventVm> _recentErrors = [];
    public ObservableCollection<OptionVm> SummaryAccounts { get; } = [new("", "全部账号")];

    public IReadOnlyList<OptionVm> PricingModes { get; } =
        [new("standard", "正式标准价"), new("promo", "含限时优惠价")];
    public ObservableCollection<OptionVm> SummaryRanges { get; } =
        [new("retention", "保留期 (30天)"), new("today", "今天"), new("7d", "近 7 天"), new("30d", "近 30 天")];
    public IReadOnlyList<OptionVm> SessionLimits { get; } =
        [new("12", "最近 12 条"), new("30", "最近 30 条")];

    [ObservableProperty] private OptionVm? _selectedPricingMode;
    [ObservableProperty] private OptionVm? _selectedSummaryRange;
    [ObservableProperty] private OptionVm? _selectedSummaryAccount;
    [ObservableProperty] private OptionVm? _selectedSessionLimit;
    [ObservableProperty] private string _summaryRequestsText = "0 次";
    [ObservableProperty] private string _summaryRequestsSubText = "0 成功 · 0 错误";
    [ObservableProperty] private string _summaryTokensText = "0";
    [ObservableProperty] private string _summaryTokensSubText = "输入 0 · 输出 0";
    [ObservableProperty] private string _summaryCacheHitText = "—";
    [ObservableProperty] private string _summaryCacheSubText = "缓存读取 0";
    [ObservableProperty] private string _summaryCostText = "$0.0000";
    [ObservableProperty] private string _summaryCostSubText = "单次均价 —";
    [ObservableProperty] private bool _hasModelBreakdowns;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewTab))]
    [NotifyPropertyChangedFor(nameof(IsSessionsTab))]
    [NotifyPropertyChangedFor(nameof(IsRequestsTab))]
    [NotifyPropertyChangedFor(nameof(IsErrorsTab))]
    [NotifyPropertyChangedFor(nameof(IsRatesTab))]
    private string _activeTab = "overview"; // overview | sessions | requests | errors | rates
    [ObservableProperty] private string _requestsTabLabel = "请求事件 (0)";
    [ObservableProperty] private string _errorsTabLabel = "错误事件 (0)";
    [ObservableProperty] private bool _hasRecentRequests;
    [ObservableProperty] private bool _hasRecentErrors;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _sessionStatusText = "";
    [ObservableProperty] private string _totalCostText = "";
    [ObservableProperty] private bool _isRefreshingPrices;
    [ObservableProperty] private bool _isLoadingSessions;
    private bool _suppressWrites;
    private int _sessionLoad;

    public bool IsOverviewTab => ActiveTab == "overview";
    public bool IsSessionsTab => ActiveTab == "sessions";
    public bool IsRequestsTab => ActiveTab == "requests";
    public bool IsErrorsTab => ActiveTab == "errors";
    public bool IsRatesTab => ActiveTab == "rates";

    [RelayCommand]
    public void SetActiveTab(string tab)
    {
        ActiveTab = tab is "overview" or "sessions" or "requests" or "errors" or "rates" ? tab : "overview";
    }

    public PricingViewModel()
    {
        _suppressWrites = true;
        SelectedSummaryRange = SummaryRanges[0];
        SelectedSummaryAccount = SummaryAccounts[0];
        SelectedSessionLimit = SessionLimits[0];
        _suppressWrites = false;
    }

    partial void OnSelectedPricingModeChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null || value.Value == CurrentPricingMode()) return;
        _ = ApplyPricingModeAsync(value.Value);
    }

    partial void OnSelectedSummaryRangeChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null) return;
        _ = LoadSummaryAsync();
    }

    partial void OnSelectedSummaryAccountChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null) return;
        _ = LoadSummaryAsync();
        _ = LoadSessionsAsync();
    }

    partial void OnSelectedSessionLimitChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null) return;
        _ = LoadSessionsAsync();
    }

    private async Task ApplyPricingModeAsync(string mode)
    {
        if (!await AppServices.SetEnhancementSettingAsync("pricingMode", JsonValue.Create(mode)))
        {
            ReloadFromSettings();
            return;
        }
        ReloadRates();
        _ = LoadSummaryAsync();
        _ = LoadSessionsAsync();
    }

    public void Refresh()
    {
        ReloadFromSettings();
        ReloadRates();
        _ = LoadSummaryAsync();
        _ = LoadSessionsAsync();
    }

    [RelayCommand]
    public async Task RefreshSessionsAsync()
    {
        await Task.WhenAll(LoadSummaryAsync(force: true), LoadSessionsAsync());
    }

    public void ReloadFromSettings()
    {
        _suppressWrites = true;
        try
        {
            SelectedPricingMode = PricingModes.FirstOrDefault(option => option.Value == CurrentPricingMode()) ?? PricingModes[0];
            int retentionDays = AppServices.Config?.General?.EffectiveDataRetentionDays ?? 30;
            string expectedLabel = $"保留期 ({retentionDays}天)";
            if (SummaryRanges.Count > 0 && SummaryRanges[0].Label != expectedLabel)
            {
                bool wasSelected = SelectedSummaryRange?.Value == "retention";
                SummaryRanges[0] = new OptionVm("retention", expectedLabel);
                if (wasSelected) SelectedSummaryRange = SummaryRanges[0];
            }
        }
        finally
        {
            _suppressWrites = false;
        }
    }

    /// <summary>当前定价口径；增强功能没有初始化成功时按"正式标准价"显示。</summary>
    private static string CurrentPricingMode() => AppServices.EnhancementSettings?.Get().PricingMode ?? "standard";

    private void ReloadRates()
    {
        if (AppServices.EnhancementRpc is null)
        {
            // 增强功能没能初始化（多半是数据目录写不进去）：这一页只给出说明，不影响账号与进程代理
            Rates.Clear();
            StatusText = "增强功能没有初始化成功，暂时读不到单价表；重启本软件后仍然如此的话，请到「运行日志」里查看原因。";
            return;
        }
        JsonObject pricing = AppServices.EnhancementRpc.GetPricing();
        string mode = CurrentPricingMode();
        string today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var rows = new List<PricingRateVm>();
        foreach (var node in pricing["rates"]!.AsArray())
        {
            if (node is not JsonObject rate) continue;
            rows.Add(BuildRate(rate, mode, today));
        }
        Rates = new ObservableCollection<PricingRateVm>(rows);
        StatusText = BuildStatus(pricing, mode != "standard");
    }

    /// <summary>
    /// 把单价表里的一条整理成表格里的一行。生效价格与费用估算走同一条规则：
    /// 正式标准价口径始终显示正式价；含限时优惠价口径在优惠截止前显示优惠价，截止后同样显示正式价。
    /// </summary>
    internal static PricingRateVm BuildRate(JsonObject rate, string pricingMode, string today)
    {
        JsonObject active = EnhancementRpcDispatcher.EffectiveRate(rate, pricingMode, today) ?? rate;
        double input = Number(active["input"]) ?? 0, output = Number(active["output"]) ?? 0, cache = Number(active["cache"]) ?? 0;
        string until = rate["until"]?.GetValue<string>() ?? "";
        JsonObject? next = rate["next"] as JsonObject;
        bool promo = pricingMode != "standard";
        bool scheduled = until.Length > 0 && next is not null;
        bool promoRunning = promo && scheduled && string.CompareOrdinal(today, until) < 0;
        string schedule = !scheduled ? ""
            : promoRunning
                ? $"限时优惠至 {until}，之后 {Money(Number(next!["input"]) ?? 0)} / {Money(Number(next!["cache"]) ?? 0)} / {Money(Number(next!["output"]) ?? 0)}"
            : promo ? $"限时优惠已于 {until} 结束"
            : string.CompareOrdinal(today, until) < 0 ? $"自 {until} 起执行的新价" : "";
        double? cacheWrite = Number(rate["cacheWrite"]);
        string source = rate["source"]?.GetValue<string>() ?? "";
        return new PricingRateVm
        {
            Model = rate["model"]?.GetValue<string>() ?? "",
            Input = input,
            Output = output,
            Cache = cache,
            CacheWrite = cacheWrite is { } write ? Money(write) : "—",
            Schedule = schedule,
            Source = source.Contains("cloud.google.com", StringComparison.Ordinal) ? "合作方（Vertex AI）" : "官方 API（AI Studio）",
            VerifiedAt = rate["verifiedAt"]?.GetValue<string>() ?? "",
        };
    }

    /// <summary>单价来源说明。checkedAt 是快照日期或在线更新时间。</summary>
    internal static string BuildStatus(JsonObject pricing, bool promo)
    {
        string status = pricing["status"]?.GetValue<string>() ?? "snapshot";
        string checkedAt = pricing["checkedAt"]?.GetValue<string>() ?? "";
        string scope = promo ? "含限时优惠" : "正式标准价";
        return status == "live"
            ? $"单价来自官方价目页，更新于 {checkedAt}（口径：{scope}）"
            : $"内置单价快照（{checkedAt}），点「从官方页面更新」可获取最新价格（口径：{scope}）";
    }

    [RelayCommand]
    public async Task RefreshOnlineAsync()
    {
        if (IsRefreshingPrices) return;
        if (AppServices.EnhancementRpc is null)
        {
            StatusText = "增强功能没有初始化成功，暂时无法从官方页面更新单价。";
            return;
        }
        IsRefreshingPrices = true;
        try
        {
            await AppServices.EnhancementRpc.RefreshPricingAsync();
            ReloadRates();
            _ = LoadSummaryAsync();
            _ = LoadSessionsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"更新失败：{ex.Message}（仍使用原有单价）";
        }
        finally
        {
            IsRefreshingPrices = false;
        }
    }

    private async Task LoadSummaryAsync(bool force = false)
    {
        if (AppServices.EnhancementRpc is null)
        {
            SummaryRequestsText = "—";
            SummaryRequestsSubText = "增强未初始化";
            SummaryTokensText = "—";
            SummaryTokensSubText = "";
            SummaryCacheHitText = "—";
            SummaryCacheSubText = "";
            SummaryCostText = "—";
            SummaryCostSubText = "";
            ModelBreakdowns.Clear();
            RecentRequests.Clear();
            RecentErrors.Clear();
            HasModelBreakdowns = false;
            HasRecentRequests = false;
            HasRecentErrors = false;
            return;
        }
        try
        {
            string range = SelectedSummaryRange?.Value ?? "all";
            string? account = SelectedSummaryAccount?.Value;
            DashboardAnalyticsResult analytics = await AppServices.EnhancementRpc.GetDashboardAnalyticsAsync(range, account, force);
            var summary = analytics.Summary;

            // 在后台线程组装视图模型集合并读取已保存账号邮箱，避免 UI 线程逐条 Add 触发数百次布局重排
            var built = await Task.Run(() =>
            {
                var models = analytics.Models.Select(m => new ModelBreakdownVm(m)).ToList();
                var requests = analytics.Requests.Select(r => new RequestEventVm(r)).ToList();
                var errors = analytics.Errors.Select(e => new ErrorEventVm(e)).ToList();

                var emailSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var email in summary.AccountEmails)
                    if (!string.IsNullOrWhiteSpace(email)) emailSet.Add(email.Trim());
                try
                {
                    foreach (var acc in AppServices.AccountStore?.ListAll() ?? [])
                        if (!string.IsNullOrWhiteSpace(acc.Email)) emailSet.Add(acc.Email.Trim());
                }
                catch { /* ignore */ }
                var desiredAccounts = new List<OptionVm> { new("", "全部账号") };
                foreach (var email in emailSet.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
                    desiredAccounts.Add(new(email.ToLowerInvariant(), email));
                return (models, requests, errors, desiredAccounts);
            });

            SummaryRequestsText = $"{summary.TotalRequests} 次";
            SummaryRequestsSubText = $"{analytics.SuccessCount} 成功 · {summary.ErrorCount} 错误";
            SummaryTokensText = EnhancementFormat.Compact(summary.TotalTokens);
            SummaryTokensSubText = $"输入 {EnhancementFormat.Compact(analytics.InputTokens)} · 输出 {EnhancementFormat.Compact(summary.OutputTokens)}";
            SummaryCacheHitText = summary.CacheHitPercent is { } hit ? $"{hit:0.0}%" : "—";
            SummaryCacheSubText = $"缓存读取 {EnhancementFormat.Compact(analytics.CacheReadTokens)}";
            SummaryCostText = summary.PricedRequests > 0 ? $"≈ ${summary.TotalCostUsd:0.0000}" : "—";
            SummaryCostSubText = analytics.AverageCostPerRequestUsd is { } avg ? $"单次均价 ≈ ${avg:0.000}" : "暂无可估价请求";

            ModelBreakdowns = new ObservableCollection<ModelBreakdownVm>(built.models);
            HasModelBreakdowns = ModelBreakdowns.Count > 0;

            RecentRequests = new ObservableCollection<RequestEventVm>(built.requests);
            HasRecentRequests = RecentRequests.Count > 0;
            RequestsTabLabel = $"请求事件 ({summary.TotalRequests})";

            RecentErrors = new ObservableCollection<ErrorEventVm>(built.errors);
            HasRecentErrors = RecentErrors.Count > 0;
            ErrorsTabLabel = $"错误事件 ({summary.ErrorCount})";

            if (!built.desiredAccounts.Select(d => d.Value).SequenceEqual(SummaryAccounts.Select(a => a.Value)))
            {
                string currentKey = SelectedSummaryAccount?.Value ?? "";
                _suppressWrites = true;
                try
                {
                    SummaryAccounts.Clear();
                    foreach (var opt in built.desiredAccounts) SummaryAccounts.Add(opt);
                    SelectedSummaryAccount = SummaryAccounts.FirstOrDefault(a => a.Value == currentKey) ?? SummaryAccounts[0];
                }
                finally { _suppressWrites = false; }
            }
        }
        catch
        {
            // 汇总卡片静默回退，不干扰下方列表
        }
    }

    private async Task LoadSessionsAsync()
    {
        int load = ++_sessionLoad;
        if (AppServices.EnhancementRpc is null)
        {
            Sessions.Clear();
            TotalCostText = "";
            SessionStatusText = "统计失败：增强功能没有初始化成功";
            IsLoadingSessions = false;
            return;
        }
        IsLoadingSessions = true;
        SessionStatusText = "正在统计最近会话…";
        try
        {
            int limit = int.TryParse(SelectedSessionLimit?.Value, out var parsedLimit) ? parsedLimit : 12;
            string? account = SelectedSummaryAccount?.Value;
            List<SessionUsageRow> rows = await AppServices.EnhancementRpc.GetRecentSessionUsageAsync(limit, account);
            if (load != _sessionLoad) return;
            Sessions = new ObservableCollection<SessionUsageVm>(
                rows.OrderByDescending(row => row.UpdatedAt).Select(row => new SessionUsageVm(row)));
            var priced = rows.Where(row => row.CostUsd is { } and > 0 && row.RequestCount > 0).ToList();
            TotalCostText = priced.Count > 0
                ? $"最近 {rows.Count} 个会话合计参考费用 ≈ ${priced.Sum(row => row.CostUsd!.Value):0.0000}（{priced.Count} 个可估价）"
                : "最近会话暂无可估价的请求";
            SessionStatusText = rows.Count == 0 ? "本机还没有会话记录" : "";
        }
        catch (Exception ex)
        {
            if (load == _sessionLoad) SessionStatusText = $"统计失败：{ex.Message}";
        }
        finally
        {
            if (load == _sessionLoad) IsLoadingSessions = false;
        }
    }

    private static double? Number(JsonNode? node) => EnhancementFormat.Number(node);
    private static string Money(double value) => EnhancementFormat.Money(value);
}
