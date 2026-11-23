using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;

namespace AntigravityManager.App.ViewModels;

/// <summary>模型组池指标（含双向木桶约束，照搬 AM Dashboard.computeMetrics）。</summary>
public record PoolMetric(string Name, double WeeklyPct, double FiveHourPct, bool HasData);

public partial class DashboardViewModel : ObservableObject
{
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _healthyCount;
    [ObservableProperty] private int _abnormalCount;
    [ObservableProperty] private PoolMetric _geminiPool = new("Gemini 算力池", 0, 0, false);
    [ObservableProperty] private PoolMetric _claudePool = new("Claude & GPT 算力池", 0, 0, false);
    [ObservableProperty] private string _bestAccountText = "暂无可用账号";
    [ObservableProperty] private Account? _bestAccount;
    [ObservableProperty] private string _ideAccountText = "未检测";
    [ObservableProperty] private string _agyAccountText = "未检测";
    [ObservableProperty] private string _classicAccountText = "未检测";
    [ObservableProperty] private string _proxyStatusText = "已停止";
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s";
    [ObservableProperty] private bool _isBusy;

    public event Action<string>? Toast;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            TotalCount = accounts.Count;
            HealthyCount = accounts.Count(a => !a.HasSystemLock && !a.Disabled);
            AbnormalCount = TotalCount - HealthyCount;

            GeminiPool = ComputePool(accounts, isClaude: false);
            ClaudePool = ComputePool(accounts, isClaude: true);

            // 最优账号推荐（照搬 AM calculate_candidate_score 简化：tier 权重 + 平均配额 + LRU）
            Account? best = null; double bestScore = double.MinValue;
            foreach (var a in accounts)
            {
                if (a.Disabled || a.HasSystemLock) continue;
                double tierScore = a.SubscriptionTier switch { "ULTRA" => 2000, "PRO" => 1000, "ENTERPRISE" => 1000, _ => 0 };
                double quota = AveragePoolPct(a);
                double lruHours = Math.Min(100, (Account.NowSec() - a.LastUsed) / 3600.0);
                double score = tierScore + quota + lruHours;
                if (score > bestScore) { bestScore = score; best = a; }
            }
            BestAccount = best;
            BestAccountText = best is null
                ? "暂无可用账号"
                : $"{best.DisplayName}  ·  {best.SubscriptionTier}  ·  双池均值 {AveragePoolPct(best):0}%";

            // 客户端登录状态
            var (classic, ide, agy) = await AppServices.SwitchService.DetectActiveAccountsAsync();
            var map = accounts.ToDictionary(a => a.Id, a => a);
            IdeAccountText = ide is not null && map.TryGetValue(ide, out var i) ? $"{i.DisplayName}（{i.SubscriptionTier}）" : "未登录 / 未识别";
            AgyAccountText = agy is not null && map.TryGetValue(agy, out var g) ? $"{g.DisplayName}（{g.SubscriptionTier}）" : "未登录 / 未识别";
            ClassicAccountText = classic is not null && map.TryGetValue(classic, out var c) ? $"{c.DisplayName}（{c.SubscriptionTier}）" : "未登录 / 未识别";

            // 代理状态
            var running = AppServices.Proxy.State == Core.Proxy.Controller.ProxyState.Started;
            ProxyStatusText = running ? "● 运行中" : "已停止";
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"仪表盘刷新失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public async Task SwitchToBestAsync()
    {
        if (BestAccount is null) { Toast?.Invoke("没有可切换的账号"); return; }
        var target = PickSwitchTarget();
        IsBusy = true;
        try
        {
            var result = await AppServices.SwitchService.SwitchAsync(BestAccount, target);
            MessageBox.Show(result.Message, "切号", MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            await RefreshAsync();
        }
        finally { IsBusy = false; }
    }

    private static SwitchTarget PickSwitchTarget()
    {
        // 优先 IDE（多数用户主用 IDE）；IDE 未运行则 agy CLI
        var status = ProcessKiller.Detect();
        return status.IdeRunning ? SwitchTarget.Ide : SwitchTarget.Agy;
    }

    /// <summary>池指标：组内加权均值 + 双向木桶约束（5H 受周配额硬顶压制、周见底熔断归 0）。</summary>
    private static PoolMetric ComputePool(List<Account> accounts, bool isClaude)
    {
        var tiered = accounts.Where(a => !a.Disabled && !a.HasSystemLock)
            .Select(a => (Account: a, Weight: a.SubscriptionTier switch
            {
                "ULTRA" => 2.0, "PRO" => 1.5, "ENTERPRISE" => 1.5, _ => 1.0,
            }))
            .Where(x => x.Weight > 0)
            .ToList();
        if (tiered.Count == 0) return new PoolMetric("", 0, 0, false);

        double wSum = 0, wWeekly = 0, w5h = 0;
        bool hasData = false;
        foreach (var (a, w) in tiered)
        {
            var group = a.QuotaGroups.FirstOrDefault(g =>
                isClaude
                    ? g.DisplayName.Contains("claude", StringComparison.OrdinalIgnoreCase)
                      || g.DisplayName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                      || g.DisplayName.Contains("3p", StringComparison.OrdinalIgnoreCase)
                    : g.DisplayName.Contains("gemini", StringComparison.OrdinalIgnoreCase));
            if (group is null) continue;
            var weekly = group.Buckets.FirstOrDefault(b => b.Window.Contains("week", StringComparison.OrdinalIgnoreCase));
            var fiveH = group.Buckets.FirstOrDefault(b => b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase));
            if (weekly is null && fiveH is null) continue;
            hasData = true;

            // 木桶约束
            double wPct = weekly?.Percentage ?? 100;
            double fPct = fiveH?.Percentage ?? 100;
            if (wPct <= 0.5) fPct = 0;          // 周见底 → 熔断
            if (fPct > wPct) fPct = wPct;       // 5H 受周硬顶压制

            wSum += w; wWeekly += wPct * w; w5h += fPct * w;
        }
        if (!hasData || wSum == 0) return new PoolMetric("", 0, 0, false);
        return new PoolMetric("", wWeekly / wSum, w5h / wSum, true);
    }

    private static double AveragePoolPct(Account a)
    {
        double sum = 0; int n = 0;
        foreach (var g in a.QuotaGroups)
        {
            var weekly = g.Buckets.FirstOrDefault(b => b.Window.Contains("week", StringComparison.OrdinalIgnoreCase));
            if (weekly is not null) { sum += weekly.Percentage; n++; }
        }
        return n == 0 ? 0 : sum / n;
    }
}
