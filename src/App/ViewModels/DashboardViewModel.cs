using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Proxy.Controller;
using Core.Proxy.Stats;

namespace AntigravityManager.App.ViewModels;

/// <summary>模型组池指标（含双向木桶约束，照搬 AM Dashboard.computeMetrics）。</summary>
public record PoolMetric(string Name, double WeeklyPct, double FiveHourPct, bool HasData)
{
    public string WeeklyText => HasData ? $"{WeeklyPct:0}%" : "—";
    public string FiveHourText => HasData ? $"{FiveHourPct:0}%" : "—";
}

public partial class DashboardViewModel : ObservableObject
{
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private int _healthyCount;
    [ObservableProperty] private int _abnormalCount;
    [ObservableProperty] private PoolMetric _geminiPool = new("Gemini 算力池", 0, 0, false);
    [ObservableProperty] private PoolMetric _claudePool = new("Claude & GPT 算力池", 0, 0, false);
    [ObservableProperty] private string _bestAccountText = "暂无可用账号";
    [ObservableProperty] private string _bestAccountSubtitle = "请在「账号管理」添加或导入账号";
    [ObservableProperty] private string _bestAccountTier = "";
    [ObservableProperty] private bool _hasBestAccount;
    [ObservableProperty] private Account? _bestAccount;

    [ObservableProperty] private string _ideAccountText = "未登录 / 未识别";
    [ObservableProperty] private string _agyAccountText = "未登录 / 未识别";
    [ObservableProperty] private string _classicAccountText = "未登录 / 未识别";
    [ObservableProperty] private string _ideQuotaText = "";
    [ObservableProperty] private string _agyQuotaText = "";
    [ObservableProperty] private string _classicQuotaText = "";
    [ObservableProperty] private bool _ideActive;
    [ObservableProperty] private bool _agyActive;
    [ObservableProperty] private bool _classicActive;

    [ObservableProperty] private bool _isProxyRunning;
    [ObservableProperty] private string _proxyStatusText = "已停止";
    [ObservableProperty] private string _proxyActionLabel = "启动代理";
    [ObservableProperty] private string _upstreamSummary = "127.0.0.1:1080";
    [ObservableProperty] private string _selfRouteSummary = "本程序：自动直连";
    [ObservableProperty] private string _autoRefreshStatusText = "自动刷新：准备中";
    [ObservableProperty] private string _upSpeedText = "0 B/s";
    [ObservableProperty] private string _downSpeedText = "0 B/s";
    [ObservableProperty] private string _totalTrafficText = "累计 ↑ 0 B  ↓ 0 B";
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s";
    [ObservableProperty] private bool _isBusy;

    public event Action<string>? Toast;
    public event Action<string>? NavigateRequested;
    public event Action? ProxyToggleRequested;
    public event Func<Task<(int Ok, int Fail)>>? RemoteQuotaRefreshRequested;

    public DashboardViewModel()
    {
        if (AppServices.Proxy is not null)
        {
            UpdateProxyState(AppServices.Proxy.State);
            AppServices.Proxy.StateChanged += s =>
                Application.Current?.Dispatcher.BeginInvoke(() => UpdateProxyState(s));
        }
        if (AppServices.TrafficStats is not null)
        {
            AppServices.TrafficStats.Sampled += s =>
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    UpSpeedText = TrafficStatsService.FormatBytes(s.UpBps);
                    DownSpeedText = TrafficStatsService.FormatBytes(s.DownBps);
                    TotalTrafficText = $"累计 ↑ {TrafficStatsService.FormatBytesStatic(s.TotalUp)}  ↓ {TrafficStatsService.FormatBytesStatic(s.TotalDown)}";
                    TrafficText = $"↑ {UpSpeedText}   ↓ {DownSpeedText}";
                });
        }
    }

    private void UpdateProxyState(ProxyState state)
    {
        IsProxyRunning = state == ProxyState.Started;
        ProxyStatusText = state switch
        {
            ProxyState.Started => "运行中",
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            _ => "已停止",
        };
        ProxyActionLabel = state is ProxyState.Started or ProxyState.Starting ? "停止代理" : "启动代理";
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (AppServices.AccountStore is null) return;
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            TotalCount = accounts.Count;
            HealthyCount = accounts.Count(a => new AccountRowVm(a).StatusKind == "success");
            AbnormalCount = TotalCount - HealthyCount;

            GeminiPool = ComputePool(accounts, isClaude: false);
            ClaudePool = ComputePool(accounts, isClaude: true);

            // 最优账号推荐（tier 权重 + 账号优先级 + 平均配额 + LRU）
            Account? best = null; double bestScore = double.MinValue;
            foreach (var a in accounts)
            {
                if (a.Disabled || a.HasSystemLock) continue;
                double tierScore = a.SubscriptionTier switch { "ULTRA" => 2000, "PRO" => 1000, "ENTERPRISE" => 1000, _ => 0 };
                double priorityBonus = (100 - Math.Clamp(a.Priority, 1, 100)) * 2.0;
                double quota = AveragePoolPct(a);
                double lruHours = Math.Min(100, Math.Max(0, (Account.NowSec() - a.LastUsed) / 3600.0));
                double score = tierScore + priorityBonus + quota + lruHours;
                if (score > bestScore) { bestScore = score; best = a; }
            }
            BestAccount = best;
            HasBestAccount = best is not null;
            if (best is null)
            {
                BestAccountText = "暂无可用账号";
                BestAccountSubtitle = "请在「账号管理」页通过 OAuth 或 Token 添加账号";
                BestAccountTier = "";
            }
            else
            {
                BestAccountText = best.DisplayName;
                BestAccountTier = best.SubscriptionTier ?? "FREE";
                BestAccountSubtitle = $"{best.Email}  ·  周池均值 {AveragePoolPct(best):0}%";
            }

            // 客户端登录状态 + 当前账号配额快照（FR-501）
            var (classic, ide, agy) = await AppServices.SwitchService.DetectActiveAccountsAsync();
            var map = accounts.ToDictionary(a => a.Id, a => a);
            IdeActive = ide is not null && map.ContainsKey(ide);
            AgyActive = agy is not null && map.ContainsKey(agy);
            ClassicActive = classic is not null && map.ContainsKey(classic);
            IdeAccountText = ide is not null && map.TryGetValue(ide, out var i) ? $"{i.DisplayName}（{i.SubscriptionTier ?? "FREE"}）" : "未登录 / 未识别";
            AgyAccountText = agy is not null && map.TryGetValue(agy, out var g) ? $"{g.DisplayName}（{g.SubscriptionTier ?? "FREE"}）" : "未登录 / 未识别";
            ClassicAccountText = classic is not null && map.TryGetValue(classic, out var c) ? $"{c.DisplayName}（{c.SubscriptionTier ?? "FREE"}）" : "未登录 / 未识别";
            IdeQuotaText = ide is not null && map.TryGetValue(ide, out var iq) ? FormatAccountQuotaSnapshot(iq) : "";
            AgyQuotaText = agy is not null && map.TryGetValue(agy, out var gq) ? FormatAccountQuotaSnapshot(gq) : "";
            ClassicQuotaText = classic is not null && map.TryGetValue(classic, out var cq) ? FormatAccountQuotaSnapshot(cq) : "";

            // 代理摘要与本程序自身出站出口
            RefreshProxySummary();
            UpdateProxyState(AppServices.Proxy.State);
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"仪表盘刷新失败：{ex.Message}");
        }
    }

    public void RefreshProxySummary()
    {
        if (AppServices.Config is null) return;
        var up = AppServices.Config.Proxy.Upstream;
        UpstreamSummary = $"SOCKS5  {up.Host}:{up.Port}";
        var selfDesc = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute();
        SelfRouteSummary = $"本程序：{selfDesc.ShortLabel}";
    }

    [RelayCommand]
    public async Task RefreshAllQuotasAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            if (RemoteQuotaRefreshRequested is not null)
            {
                var (ok, fail) = await RemoteQuotaRefreshRequested.Invoke();
                Toast?.Invoke(fail == 0
                    ? $"已完成 {ok} 个账号的远端配额刷新"
                    : $"全量刷新完成：成功 {ok}，失败 {fail}（如需代理可在「进程代理」切换本程序自身出口）");
            }
            else
            {
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"全量刷新失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task SwitchToBestAsync()
    {
        await SwitchBestToTargetAsync(PickSwitchTarget());
    }

    [RelayCommand]
    public async Task SwitchBestToIdeAsync() => await SwitchBestToTargetAsync(SwitchTarget.Ide);

    [RelayCommand]
    public async Task SwitchBestToAgyAsync() => await SwitchBestToTargetAsync(SwitchTarget.Agy);

    [RelayCommand]
    public async Task SwitchBestToClassicAsync() => await SwitchBestToTargetAsync(SwitchTarget.Classic);

    private async Task SwitchBestToTargetAsync(SwitchTarget target)
    {
        if (BestAccount is null) { Toast?.Invoke("没有可切换的账号"); return; }
        IsBusy = true;
        try
        {
            var result = await AppServices.SwitchService.SwitchAsync(BestAccount, target);
            Toast?.Invoke(result.Message);
            await RefreshAsync();
        }
        finally { IsBusy = false; }
    }

    private static string FormatAccountQuotaSnapshot(Account account)
    {
        var row = new AccountRowVm(account);
        if (row.GeminiWeeklyPct < 0 && row.ClaudeWeeklyPct < 0) return "暂无配额数据";
        return $"Gemini {row.GeminiWeeklyDisplay}/{row.Gemini5hDisplay}  ·  Claude {row.ClaudeWeeklyDisplay}/{row.Claude5hDisplay}";
    }

    [RelayCommand]
    private void ToggleProxy() => ProxyToggleRequested?.Invoke();

    [RelayCommand]
    private void GoToPage(string page) => NavigateRequested?.Invoke(page);

    private static SwitchTarget PickSwitchTarget()
    {
        var status = ProcessKiller.Detect();
        if (status.IdeRunning) return SwitchTarget.Ide;
        if (status.ClassicRunning) return SwitchTarget.Classic;
        return SwitchTarget.Agy;
    }

    /// <summary>池指标：组内加权均值 + 双向木桶约束（5H 受周配额硬顶压制、周见底熔断归 0）。</summary>
    internal static PoolMetric ComputePool(List<Account> accounts, bool isClaude)
    {
        var poolName = isClaude ? "Claude & GPT 算力池" : "Gemini 算力池";
        var tiered = accounts.Where(a => !a.Disabled && !a.HasSystemLock)
            .Select(a => (Account: a, Weight: a.SubscriptionTier switch
            {
                "ULTRA" => 2.0, "PRO" => 1.5, "ENTERPRISE" => 1.5, _ => 1.0,
            }))
            .Where(x => x.Weight > 0)
            .ToList();
        if (tiered.Count == 0) return new PoolMetric(poolName, 0, 0, false);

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
            var weekly = group.Buckets.FirstOrDefault(b =>
                b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));
            var fiveH = group.Buckets.FirstOrDefault(b =>
                b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase));
            if (weekly is null && fiveH is null) continue;
            hasData = true;

            // 木桶约束
            double wPct = weekly?.Percentage ?? 100;
            double fPct = fiveH?.Percentage ?? 100;
            if (wPct <= 0.5) fPct = 0;          // 周见底 → 熔断
            if (fPct > wPct) fPct = wPct;       // 5H 受周硬顶压制

            wSum += w; wWeekly += wPct * w; w5h += fPct * w;
        }
        if (!hasData || wSum == 0) return new PoolMetric(poolName, 0, 0, false);
        return new PoolMetric(poolName, wWeekly / wSum, w5h / wSum, true);
    }

    private static double AveragePoolPct(Account a)
    {
        double sum = 0; int n = 0;
        foreach (var g in a.QuotaGroups)
        {
            var weekly = g.Buckets.FirstOrDefault(b =>
                b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));
            if (weekly is not null) { sum += weekly.Percentage; n++; }
        }
        return n == 0 ? 0 : sum / n;
    }
}
