using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Logging;

namespace AntigravityManager.App.ViewModels;

/// <summary>账号行视图模型（含双桶配额聚合、健康着色、状态与相对时间展示）。</summary>
public partial class AccountRowVm : ObservableObject
{
    public Account Model { get; }
    public bool IsCurrentAccount { get; }

    public AccountRowVm(Account model, bool isCurrentAccount = false)
    {
        Model = model;
        IsCurrentAccount = isCurrentAccount;
    }

    public string Id => Model.Id;
    public string Email => Model.Email;
    public string DisplayName => Model.DisplayName;
    public string InitialLetter
    {
        get
        {
            var s = DisplayName.Trim();
            return s.Length > 0 ? char.ToUpperInvariant(s[0]).ToString() : "A";
        }
    }

    public string Tier => string.IsNullOrWhiteSpace(Model.SubscriptionTier) ? "FREE" : Model.SubscriptionTier;
    public string TierColor => Tier switch
    {
        "ULTRA" => "#a78bfa",
        "PRO" => "#38bdf8",
        "ENTERPRISE" => "#f59e0b",
        _ => "#94a3b8",
    };
    public string TierBgColor => Tier switch
    {
        "ULTRA" => "#24a78bfa",
        "PRO" => "#2438bdf8",
        "ENTERPRISE" => "#24f59e0b",
        _ => "#2094a3b8",
    };

    public string Status => Model.IsBanned ? "已封禁"
        : Model.IsOauthInvalid ? "OAuth 失效"
        : Model.Forbidden ? "403 冻结"
        : Model.IsValidationBlocked ? "验证锁"
        : Model.Disabled ? "已停用"
        : IsQuotaExhausted ? "配额耗尽" : "正常";

    public string StatusKind => Model.IsBanned || Model.IsOauthInvalid ? "error"
        : Model.Forbidden || Model.IsValidationBlocked || IsQuotaExhausted ? "warning"
        : Model.Disabled ? "muted" : "success";

    public bool IsQuotaExhausted
    {
        get
        {
            var observed = new List<int>();
            if (GeminiWeeklyPct >= 0) observed.Add(GeminiWeeklyPct);
            if (Gemini5hPct >= 0) observed.Add(Gemini5hPct);
            if (ClaudeWeeklyPct >= 0) observed.Add(ClaudeWeeklyPct);
            if (Claude5hPct >= 0) observed.Add(Claude5hPct);
            return observed.Count > 0 && observed.All(p => p <= 0);
        }
    }

    public bool HasDeviceProfile => Model.DeviceProfile is not null;

    public string StatusTooltip => Model.DisabledReason
        ?? Model.ForbiddenReason
        ?? Model.ValidationReason
        ?? (IsQuotaExhausted ? "所有已观测模型组配额均为 0%，等待重置" : "账号状态正常");
    public bool IsDisabled => Model.Disabled;
    public string ToggleDisableLabel => Model.Disabled ? "启用" : "停用";

    public string LastUsedText
    {
        get
        {
            if (Model.LastUsed <= 0) return "尚未使用";
            var diff = Account.NowSec() - Model.LastUsed;
            if (diff < 60) return "刚刚使用";
            if (diff < 3600) return $"{diff / 60} 分钟前";
            if (diff < 86400) return $"{diff / 3600} 小时前";
            return $"{diff / 86400} 天前";
        }
    }

    // Gemini / Claude 双桶（优先取 retrieveUserQuotaSummary 分组双桶；若该分组缺桶但模型目录有数据则回退模型级配额）
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) GeminiBuckets => GetBuckets("gemini");
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) ClaudeBuckets => GetBuckets("claude");

    public int GeminiWeeklyPct => GeminiBuckets.Weekly?.Percentage ?? FallbackModelPct(isClaude: false);
    public int Gemini5hPct => GeminiBuckets.FiveHour?.Percentage ?? FallbackModelPct(isClaude: false);
    public int ClaudeWeeklyPct => ClaudeBuckets.Weekly?.Percentage ?? FallbackModelPct(isClaude: true);
    public int Claude5hPct => ClaudeBuckets.FiveHour?.Percentage ?? FallbackModelPct(isClaude: true);

    public int GeminiWeeklyBar => Math.Max(0, GeminiWeeklyPct);
    public int Gemini5hBar => Math.Max(0, Gemini5hPct);
    public int ClaudeWeeklyBar => Math.Max(0, ClaudeWeeklyPct);
    public int Claude5hBar => Math.Max(0, Claude5hPct);

    public string GeminiWeeklyDisplay => GeminiWeeklyPct < 0 ? "—" : $"{GeminiWeeklyPct}%";
    public string Gemini5hDisplay => Gemini5hPct < 0 ? "—" : $"{Gemini5hPct}%";
    public string ClaudeWeeklyDisplay => ClaudeWeeklyPct < 0 ? "—" : $"{ClaudeWeeklyPct}%";
    public string Claude5hDisplay => Claude5hPct < 0 ? "—" : $"{Claude5hPct}%";

    public string GeminiWeeklyBarColor => BarColor(GeminiWeeklyPct);
    public string Gemini5hBarColor => BarColor(Gemini5hPct);
    public string ClaudeWeeklyBarColor => BarColor(ClaudeWeeklyPct);
    public string Claude5hBarColor => BarColor(Claude5hPct);

    public string GeminiWeeklyTip => FormatTooltip("Gemini 周配额", GeminiBuckets.Weekly);
    public string Gemini5hTip => FormatTooltip("Gemini 5h 配额", GeminiBuckets.FiveHour);
    public string ClaudeWeeklyTip => FormatTooltip("Claude/GPT 周配额", ClaudeBuckets.Weekly);
    public string Claude5hTip => FormatTooltip("Claude/GPT 5h 配额", ClaudeBuckets.FiveHour);

    private static string BarColor(int pct) => pct switch
    {
        < 0 => "#475569",
        <= 15 => "#ef4444",
        <= 45 => "#f59e0b",
        _ => "#6366f1",
    };

    private static string FormatTooltip(string label, QuotaBucket? b)
    {
        if (b is null) return $"{label}：暂无数据";
        var countdown = FormatResetCountdown(b.ResetTime);
        return string.IsNullOrEmpty(countdown)
            ? $"{label}：{b.Percentage}%"
            : $"{label}：{b.Percentage}%（{countdown}）";
    }

    public static string FormatResetCountdown(string? resetTime)
    {
        if (string.IsNullOrWhiteSpace(resetTime)) return "";
        if (!DateTimeOffset.TryParse(resetTime, out var target)) return $"重置：{resetTime}";
        var local = target.ToLocalTime();
        var delta = target - DateTimeOffset.UtcNow;
        if (delta <= TimeSpan.Zero) return "已到重置时间";
        string rel = delta.TotalDays >= 1
            ? $"{(int)delta.TotalDays}天{delta.Hours}小时后重置"
            : delta.TotalHours >= 1
                ? $"{(int)delta.TotalHours}小时{delta.Minutes}分后重置"
                : $"{Math.Max(1, (int)Math.Ceiling(delta.TotalMinutes))}分钟后重置";
        return $"{rel}（{local:MM-dd HH:mm}）";
    }

    private int FallbackModelPct(bool isClaude)
    {
        var matched = Model.Models.Where(m =>
            isClaude
                ? (m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                   || m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase))
                : m.Name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)).ToList();
        return matched.Count == 0 ? -1 : matched.Min(m => m.Percentage);
    }

    private (QuotaBucket?, QuotaBucket?) GetBuckets(string kind)
    {
        bool wantThirdParty = kind == "claude";
        var group = Model.QuotaGroups.FirstOrDefault(g =>
        {
            var gname = g.DisplayName ?? "";
            bool isArgon = gname.Contains("argon", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("neon", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("argon", StringComparison.OrdinalIgnoreCase));
            if (isArgon) return false;

            bool isThirdParty = gname.Contains("claude", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("3p", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("3p", StringComparison.OrdinalIgnoreCase));

            return wantThirdParty
                ? isThirdParty
                : !isThirdParty && (gname.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                    || g.Buckets.Any(b => b.BucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase)));
        });
        if (group is null) return (null, null);
        var weekly = group.Buckets.FirstOrDefault(b =>
            b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
            || b.Window.Contains("7d", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));
        var fiveH = group.Buckets.FirstOrDefault(b =>
            b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("hour", StringComparison.OrdinalIgnoreCase));
        if (weekly is null && fiveH is null && group.Buckets.Count > 0)
            return (group.Buckets[0], group.Buckets[0]);
        return (weekly, fiveH);
    }
}

public partial class AccountsViewModel : ObservableObject
{
    private int _refreshingAll;

    [ObservableProperty]
    private ObservableCollection<AccountRowVm> _accounts = new();

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private string _statusFilter = "all"; // all|ok|abnormal|ultra|pro|free

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = "";

    [ObservableProperty]
    private string _autoRefreshStatusText = "自动刷新：准备中";

    [ObservableProperty]
    private string _autoRefreshPresetKey = "5";

    [ObservableProperty]
    private AccountRowVm? _selectedAccount;

    public event Action<string>? Toast;
    public event Action? AccountSwitched;

    public List<AccountRowVm> FilteredAccounts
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
                    "ultra" => string.Equals(a.Tier, "ULTRA", StringComparison.OrdinalIgnoreCase),
                    "pro" => string.Equals(a.Tier, "PRO", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(a.Tier, "ENTERPRISE", StringComparison.OrdinalIgnoreCase),
                    "free" => string.Equals(a.Tier, "FREE", StringComparison.OrdinalIgnoreCase),
                    _ => true,
                };
            }).ToList();
        }
    }

    public int TotalCount => Accounts.Count;
    public int HealthyCount => Accounts.Count(a => a.StatusKind == "success");
    public int AbnormalCount => TotalCount - HealthyCount;
    public bool IsEmpty => TotalCount == 0;
    public bool HasFilteredResults => FilteredAccounts.Count > 0;
    public bool ShowNoFilterMatch => !IsEmpty && !HasFilteredResults;

    partial void OnSearchTextChanged(string value) => NotifyFilterProperties();
    partial void OnStatusFilterChanged(string value) => NotifyFilterProperties();

    private void NotifyFilterProperties()
    {
        OnPropertyChanged(nameof(FilteredAccounts));
        OnPropertyChanged(nameof(HasFilteredResults));
        OnPropertyChanged(nameof(ShowNoFilterMatch));
    }

    [RelayCommand]
    private void SetFilter(string filter) => StatusFilter = filter;

    public void SyncAutoRefreshPresetFromConfig()
    {
        if (AppServices.Config is null) return;
        var cfg = AppServices.Config.AutoRefresh;
        if (!cfg.Enabled)
        {
            AutoRefreshPresetKey = "0";
            return;
        }
        AutoRefreshPresetKey = cfg.IntervalMinutes switch
        {
            3 => "3",
            5 => "5",
            10 => "10",
            30 => "30",
            _ => "custom",
        };
    }

    [RelayCommand]
    public void SetAutoRefreshInterval(string minutesText)
    {
        if (AppServices.Config is null) return;
        if (!int.TryParse(minutesText, out var minutes)) return;
        if (minutes <= 0)
        {
            AppServices.Config.AutoRefresh.Enabled = false;
            AppServices.SaveConfig();
            SyncAutoRefreshPresetFromConfig();
            Toast?.Invoke("已关闭后台自动刷新额度");
            return;
        }

        minutes = Math.Clamp(minutes, 1, 1440);
        AppServices.Config.AutoRefresh.Enabled = true;
        AppServices.Config.AutoRefresh.IntervalMinutes = minutes;
        AppServices.SaveConfig();
        SyncAutoRefreshPresetFromConfig();
        Toast?.Invoke($"已开启自动刷新：每 {minutes} 分钟自动更新一次额度");
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (AppServices.AccountStore is null) return;
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (AppServices.SwitchService is not null)
            {
                var (classic, ide, agy) = await AppServices.SwitchService.DetectActiveAccountsAsync();
                if (!string.IsNullOrEmpty(classic)) activeIds.Add(classic);
                if (!string.IsNullOrEmpty(ide)) activeIds.Add(ide);
                if (!string.IsNullOrEmpty(agy)) activeIds.Add(agy);
            }
            Accounts = new ObservableCollection<AccountRowVm>(accounts.Select(a => new AccountRowVm(a, activeIds.Contains(a.Id))));
            SyncAutoRefreshPresetFromConfig();
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(HealthyCount));
            OnPropertyChanged(nameof(AbnormalCount));
            OnPropertyChanged(nameof(IsEmpty));
            NotifyFilterProperties();
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"账号列表加载失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public async Task RefreshQuotaAsync(AccountRowVm? row)
    {
        if (row is null || IsBusy) return;
        IsBusy = true;
        BusyText = $"正在刷新 {row.Email} 的配额…";
        try
        {
            var outcome = await Task.Run(() => AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                row.Model, acc => Task.Run(() => AppServices.AccountStore.Save(acc))));
            await RefreshAsync();
            Toast?.Invoke(string.IsNullOrEmpty(outcome.Error)
                ? $"配额刷新完成：{row.Email}"
                : $"刷新失败（{row.Email}）：{outcome.Error}");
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
        if (IsBusy) return;
        IsBusy = true;
        BusyText = "正在批量刷新所有账号配额…";
        try
        {
            var (ok, fail) = await RefreshAllSilentlyAsync();
            Toast?.Invoke(fail == 0
                ? $"全量刷新完成（共 {ok} 个账号）"
                : $"全量刷新完成：成功 {ok}，失败 {fail}");
        }
        finally { IsBusy = false; }
    }

    /// <summary>静默全量刷新（受控并发 + 滑动延迟 + 防重入 + 末端一次性重建索引，含 401 自动重试与 429 缓存保底）。</summary>
    public async Task<(int Ok, int Fail)> RefreshAllSilentlyAsync(CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _refreshingAll, 1, 0) != 0)
            return (0, 0);

        try
        {
            var all = await Task.Run(() => AppServices.AccountStore.ListAll(), ct);
            var targets = all.Where(a => !a.IsBanned && !a.Disabled).ToList();
            if (targets.Count == 0)
                return (0, 0);

            int concurrency = Math.Clamp(AppServices.Config.AutoRefresh.Concurrency, 1, 10);
            int staggerMs = Math.Clamp(AppServices.Config.AutoRefresh.SlideDelayMs, 0, 5000);
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            int ok = 0, fail = 0;

            var tasks = new List<Task>();
            foreach (var account in targets)
            {
                if (ct.IsCancellationRequested) break;
                await gate.WaitAsync(ct);
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        var outcome = await AppServices.QuotaRefresher.RefreshWithAutoRetryAsync(
                            account, acc => Task.Run(() => AppServices.AccountStore.SaveEntityOnly(acc)));
                        if (string.IsNullOrEmpty(outcome.Error) || outcome.UsedCachedQuota)
                            Interlocked.Increment(ref ok);
                        else
                            Interlocked.Increment(ref fail);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref fail);
                        AppLog.Warn($"[{account.Email}] 自动刷新失败：{ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, ct));
                if (staggerMs > 0)
                {
                    try { await Task.Delay(staggerMs, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }

            try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
            await Task.Run(() => AppServices.AccountStore.CommitIndexAndNotify());
            await RefreshAsync();
            return (ok, fail);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshingAll, 0);
        }
    }

    [RelayCommand]
    public void ExportAccounts()
    {
        if (AppServices.AccountStore is null) return;
        var all = AppServices.AccountStore.ListAll();
        if (all.Count == 0)
        {
            Toast?.Invoke("当前暂无可导出的账号");
            return;
        }
        var warn = MessageBox.Show(
            $"即将导出 {all.Count} 个账号的备份 JSON。\n\n⚠ 安全提醒：导出文件包含明文 refresh_token，请妥善保管并切勿上传或泄露给他人。",
            "导出账号备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (warn != MessageBoxResult.OK) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON 备份文件 (*.json)|*.json",
            FileName = $"antigravity-accounts-{DateTime.Now:yyyyMMdd-HHmm}.json",
            Title = "保存账号备份 JSON",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var json = AppServices.AccountStore.ExportBackupJson();
            System.IO.File.WriteAllText(dlg.FileName, json, System.Text.Encoding.UTF8);
            Toast?.Invoke($"已导出 {all.Count} 个账号到 {System.IO.Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"导出失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public async Task SwitchAccountAsync(AccountRowVm? row)
    {
        if (row is null || IsBusy) return;
        IsBusy = true;
        BusyText = $"正在为 {row.DisplayName} 同步所有已安装客户端…";
        try
        {
            var result = await AppServices.SwitchService.SwitchAllInstalledAsync(row.Model);
            Toast?.Invoke(result.Message);
            await RefreshAsync();
            if (result.Success)
                AccountSwitched?.Invoke();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public void CopyEmail(AccountRowVm? row)
    {
        if (row is null) return;
        try
        {
            Clipboard.SetText(row.Email);
            Toast?.Invoke($"已复制邮箱：{row.Email}");
        }
        catch { /* ignore */ }
    }

    [RelayCommand]
    public async Task ToggleDisableAsync(AccountRowVm? row)
    {
        if (row is null) return;
        row.Model.Disabled = !row.Model.Disabled;
        if (row.Model.Disabled)
        {
            row.Model.DisabledAt = Account.NowSec();
            row.Model.DisabledReason = "用户手动停用";
        }
        else
        {
            row.Model.DisabledAt = null;
            row.Model.DisabledReason = null;
        }
        await Task.Run(() => AppServices.AccountStore.Save(row.Model));
        await RefreshAsync();
        Toast?.Invoke(row.Model.Disabled ? $"已停用：{row.Email}" : $"已启用：{row.Email}");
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
