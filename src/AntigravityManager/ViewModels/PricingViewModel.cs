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
    public string Model => Row.Model;
    public string TurnCount => $"{Row.TurnCount}";
    public string Requests => $"{Row.RequestCount}";
    public string TotalTokens => EnhancementFormat.Compact(Row.TotalTokens);
    public string OutputTokens => EnhancementFormat.Compact(Row.OutputTokens);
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

/// <summary>
/// 「参考费用」页：模型单价表（官方 API 价格，USD / 百万 token）与本机最近会话的参考费用。
/// 参考费用只用于横向比较用量，不代表订阅套餐的实际计费。
/// </summary>
public partial class PricingViewModel : ObservableObject
{
    public ObservableCollection<PricingRateVm> Rates { get; } = [];
    public ObservableCollection<SessionUsageVm> Sessions { get; } = [];

    public IReadOnlyList<OptionVm> PricingModes { get; } =
        [new("standard", "正式标准价"), new("promo", "含限时优惠价")];

    [ObservableProperty] private OptionVm? _selectedPricingMode;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _sessionStatusText = "";
    [ObservableProperty] private string _totalCostText = "";
    [ObservableProperty] private bool _isRefreshingPrices;
    [ObservableProperty] private bool _isLoadingSessions;
    private bool _suppressWrites;
    private int _sessionLoad;

    partial void OnSelectedPricingModeChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null || value.Value == AppServices.EnhancementSettings.Get().PricingMode) return;
        _ = ApplyPricingModeAsync(value.Value);
    }

    private async Task ApplyPricingModeAsync(string mode)
    {
        if (!await AppServices.SetEnhancementSettingAsync("pricingMode", JsonValue.Create(mode)))
        {
            ReloadFromSettings();
            return;
        }
        ReloadRates();
        _ = LoadSessionsAsync();
    }

    public void Refresh()
    {
        ReloadFromSettings();
        ReloadRates();
        _ = LoadSessionsAsync();
    }

    public void ReloadFromSettings()
    {
        _suppressWrites = true;
        try
        {
            string mode = AppServices.EnhancementSettings.Get().PricingMode;
            SelectedPricingMode = PricingModes.FirstOrDefault(option => option.Value == mode) ?? PricingModes[0];
        }
        finally
        {
            _suppressWrites = false;
        }
    }

    private void ReloadRates()
    {
        JsonObject pricing = AppServices.EnhancementRpc.GetPricing();
        string mode = AppServices.EnhancementSettings.Get().PricingMode;
        bool promo = mode != "standard";
        string today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");

        var rows = new List<PricingRateVm>();
        foreach (var node in pricing["rates"]!.AsArray())
        {
            if (node is not JsonObject rate) continue;
            double input = Number(rate["input"]) ?? 0, output = Number(rate["output"]) ?? 0, cache = Number(rate["cache"]) ?? 0;
            string until = rate["until"]?.GetValue<string>() ?? "";
            JsonObject? next = rate["next"] as JsonObject;
            bool promoActive = promo && until.Length > 0 && next is not null && string.CompareOrdinal(today, until) < 0;
            if (!promo && next is not null && until.Length > 0)
            {
                input = Number(next["input"]) ?? input;
                output = Number(next["output"]) ?? output;
                cache = Number(next["cache"]) ?? cache;
            }
            string source = rate["source"]?.GetValue<string>() ?? "";
            string schedule = until.Length > 0 && next is not null
                ? (promo ? $"优惠至 {until}，之后 {Money(Number(next["input"]) ?? 0)} / {Money(Number(next["cache"]) ?? 0)} / {Money(Number(next["output"]) ?? 0)}" : $"自 {until} 起执行的新价")
                : "";
            double? cacheWrite = Number(rate["cacheWrite"]);
            rows.Add(new PricingRateVm
            {
                Model = rate["model"]?.GetValue<string>() ?? "",
                Input = input,
                Output = output,
                Cache = cache,
                CacheWrite = cacheWrite is { } write ? Money(write) : "—",
                Schedule = schedule,
                Source = source.Contains("cloud.google.com", StringComparison.Ordinal) ? "合作方（Vertex AI）" : "官方 API（AI Studio）",
                VerifiedAt = rate["verifiedAt"]?.GetValue<string>() ?? "",
            });
        }
        Rates.Clear();
        foreach (var row in rows) Rates.Add(row);

        string status = pricing["status"]?.GetValue<string>() ?? "snapshot";
        string checkedAt = pricing["checkedAt"]?.GetValue<string>() ?? "";
        StatusText = status == "live"
            ? $"单价来自官方价目页，更新于 {checkedAt}（口径：{(promo ? "含限时优惠" : "正式标准价")}）"
            : $"内置单价快照（{pricing["checkedAt"]?.GetValue<string>() ?? ""}），点「从官方页面更新」可获取最新价格（口径：{(promo ? "含限时优惠" : "正式标准价")}）";
    }

    [RelayCommand]
    public async Task RefreshOnlineAsync()
    {
        if (IsRefreshingPrices) return;
        IsRefreshingPrices = true;
        try
        {
            await AppServices.EnhancementRpc.RefreshPricingAsync();
            ReloadRates();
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

    private async Task LoadSessionsAsync()
    {
        int load = ++_sessionLoad;
        IsLoadingSessions = true;
        SessionStatusText = "正在统计最近会话…";
        try
        {
            List<SessionUsageRow> rows = await AppServices.EnhancementRpc.GetRecentSessionUsageAsync(12);
            if (load != _sessionLoad) return;
            Sessions.Clear();
            foreach (var row in rows.OrderByDescending(row => row.UpdatedAt)) Sessions.Add(new SessionUsageVm(row));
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
