using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Logging;

namespace AntigravityManager.App.ViewModels;

/// <summary>账号行视图模型（含双桶配额聚合展示）。</summary>
public partial class AccountRowVm : ObservableObject
{
    public Account Model { get; }

    public AccountRowVm(Account model) => Model = model;

    public string Id => Model.Id;
    public string Email => Model.Email;
    public string DisplayName => Model.DisplayName;
    public string Tier => Model.SubscriptionTier ?? "—";
    public string TierColor => Model.SubscriptionTier switch
    {
        "ULTRA" => "#a78bfa",
        "PRO" => "#38bdf8",
        "ENTERPRISE" => "#f59e0b",
        _ => "#9ca3af",
    };
    public string Status => Model.IsBanned ? "已封禁"
        : Model.IsOauthInvalid ? "OAuth 失效"
        : Model.Forbidden ? "403 冻结"
        : Model.IsValidationBlocked ? "验证锁"
        : Model.Disabled ? "已停用" : "正常";
    public string StatusKind => Model.IsBanned || Model.IsOauthInvalid ? "error"
        : Model.Forbidden || Model.IsValidationBlocked ? "warning"
        : Model.Disabled ? "muted" : "success";

    // Gemini 组双桶
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) GeminiBuckets => GetBuckets("gemini");
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) ClaudeBuckets => GetBuckets("claude");

    public int GeminiWeeklyPct => GeminiBuckets.Weekly?.Percentage ?? -1;
    public int Gemini5hPct => GeminiBuckets.FiveHour?.Percentage ?? -1;
    public int ClaudeWeeklyPct => ClaudeBuckets.Weekly?.Percentage ?? -1;
    public int Claude5hPct => ClaudeBuckets.FiveHour?.Percentage ?? -1;

    public string GeminiWeeklyText => FormatBucket(GeminiBuckets.Weekly, GeminiWeeklyPct);
    public string Gemini5hText => FormatBucket(GeminiBuckets.FiveHour, Gemini5hPct);
    public string ClaudeWeeklyText => FormatBucket(ClaudeBuckets.Weekly, ClaudeWeeklyPct);
    public string Claude5hText => FormatBucket(ClaudeBuckets.FiveHour, Claude5hPct);

    private static string FormatBucket(QuotaBucket? b, int pct) =>
        pct < 0 ? "—" : $"{pct}%{(b is not null && !string.IsNullOrEmpty(b.ResetTime) ? $"\n{b.ResetTime}" : "")}";

    private (QuotaBucket?, QuotaBucket?) GetBuckets(string kind)
    {
        var group = Model.QuotaGroups.FirstOrDefault(g =>
            g.DisplayName.Contains(kind, StringComparison.OrdinalIgnoreCase)
            || (kind == "claude" && (g.DisplayName.Contains("claude", StringComparison.OrdinalIgnoreCase)
                                     || g.DisplayName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                                     || g.DisplayName.Contains("3p", StringComparison.OrdinalIgnoreCase))));
        if (group is null) return (null, null);
        var weekly = group.Buckets.FirstOrDefault(b => b.Window.Contains("week", StringComparison.OrdinalIgnoreCase) || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase));
        var fiveH = group.Buckets.FirstOrDefault(b => b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase) || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase));
        return (weekly, fiveH);
    }
}

public partial class AccountsViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<AccountRowVm> _accounts = new();

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private string _statusFilter = "all"; // all|ok|abnormal

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = "";

    [ObservableProperty]
    private AccountRowVm? _selectedAccount;

    public event Action<string>? Toast;

    public IEnumerable<AccountRowVm> FilteredAccounts
    {
        get
        {
            var q = SearchText?.Trim() ?? "";
            return Accounts.Where(a =>
            {
                if (!string.IsNullOrEmpty(q)
                    && !a.Email.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    return false;
                return StatusFilter switch
                {
                    "ok" => a.StatusKind == "success",
                    "abnormal" => a.StatusKind != "success",
                    _ => true,
                };
            });
        }
    }

    partial void OnSearchTextChanged(string value) => OnPropertyChanged(nameof(FilteredAccounts));
    partial void OnStatusFilterChanged(string value) => OnPropertyChanged(nameof(FilteredAccounts));

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            Accounts = new ObservableCollection<AccountRowVm>(accounts.Select(a => new AccountRowVm(a)));
            OnPropertyChanged(nameof(FilteredAccounts));
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(HealthyCount));
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"账号列表加载失败：{ex.Message}");
        }
    }

    public int TotalCount => Accounts.Count;
    public int HealthyCount => Accounts.Count(a => a.StatusKind == "success");

    [RelayCommand]
    public async Task RefreshQuotaAsync(AccountRowVm? row)
    {
        if (row is null) return;
        IsBusy = true;
        BusyText = $"正在刷新 {row.Email} 的配额…";
        try
        {
            await Task.Run(async () =>
            {
                var account = row.Model;
                await AppServices.QuotaRefresher.EnsureFreshTokenAsync(
                    account, acc => Task.Run(() => AppServices.AccountStore.Save(acc)));
                var outcome = await AppServices.QuotaRefresher.RefreshAsync(account);
                AppServices.AccountStore.Save(outcome.Account);
            });
            await RefreshAsync();
            Toast?.Invoke("配额刷新完成");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"刷新失败：{ex.Message}");
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task RefreshAllAsync()
    {
        IsBusy = true;
        try
        {
            await RefreshAllSilentlyAsync();
            Toast?.Invoke($"全量刷新完成（{Accounts.Count} 个账号）");
        }
        finally { IsBusy = false; }
    }

    /// <summary>静默全量刷新（定时器调用，不弹提示）。</summary>
    public async Task RefreshAllSilentlyAsync()
    {
        var all = await Task.Run(() => AppServices.AccountStore.ListAll());
        foreach (var account in all)
        {
            try
            {
                await AppServices.QuotaRefresher.EnsureFreshTokenAsync(
                    account, acc => Task.Run(() => AppServices.AccountStore.Save(acc)));
                var outcome = await AppServices.QuotaRefresher.RefreshAsync(account);
                AppServices.AccountStore.Save(outcome.Account);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[{account.Email}] 自动刷新失败：{ex.Message}");
            }
            await Task.Delay(AppServices.Config.AutoRefresh.SlideDelayMs);
        }
        await RefreshAsync();
    }

    [RelayCommand]
    public async Task SwitchAsync(AccountRowVm? row)
    {
        if (row is null) return;
        await SwitchToAsync(row, SwitchTarget.Ide);
    }

    [RelayCommand]
    public async Task SwitchIdeAsync(AccountRowVm? row) => await SwitchToAsync(row, SwitchTarget.Ide);

    [RelayCommand]
    public async Task SwitchAgyAsync(AccountRowVm? row) => await SwitchToAsync(row, SwitchTarget.Agy);

    [RelayCommand]
    public async Task SwitchClassicAsync(AccountRowVm? row) => await SwitchToAsync(row, SwitchTarget.Classic);

    private async Task SwitchToAsync(AccountRowVm? row, SwitchTarget target)
    {
        if (row is null) return;
        IsBusy = true;
        BusyText = $"正在切号 {row.Email} → {SwitchService.TargetName(target)}…";
        try
        {
            var result = await AppServices.SwitchService.SwitchAsync(row.Model, target);
            Toast?.Invoke(result.Message);
            await RefreshAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public async Task DeleteAsync(AccountRowVm? row)
    {
        if (row is null) return;
        var confirm = MessageBox.Show(
            $"确定删除账号 {row.Email} 吗？\n\n（仅删除本软件中的记录，不影响 Google 账号本身）",
            "删除确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;
        await Task.Run(() => AppServices.AccountStore.Delete(row.Id));
        await RefreshAsync();
        Toast?.Invoke("账号已删除");
    }
}
