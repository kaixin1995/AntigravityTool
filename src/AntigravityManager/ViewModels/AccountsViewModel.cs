using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Accounts.Tools;
using Core.Common.Logging;
using Core.Common.Tools;

namespace AntigravityManager.App.ViewModels;

/// <summary>账号管理页顶部动态插件切换胶囊项（按已安装且具备 AccountManagement 能力的插件生成）。</summary>
public sealed partial class AccountToolTabVm : ObservableObject
{
    public string ToolId { get; init; } = "";
    public string Title { get; init; } = "";
    public Brush AccentBrush { get; init; } = Brushes.MediumSlateBlue;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private int _accountCount;

    public bool HasCountBadge => AccountCount > 0;

    partial void OnAccountCountChanged(int value) => OnPropertyChanged(nameof(HasCountBadge));
}

/// <summary>账号行视图模型（含模型能力徽章、双桶+Argon 独立配额、重置倒计时与当前激活高亮）。</summary>
public partial class AccountRowVm : ObservableObject
{
    private readonly AccountCapabilitySummary _caps;
    private readonly (QuotaBucket? Weekly, QuotaBucket? FiveHour) _geminiBuckets;
    private readonly (QuotaBucket? Weekly, QuotaBucket? FiveHour) _claudeBuckets;
    private readonly int _geminiWeeklyPct;
    private readonly int _gemini5hPct;
    private readonly int _claudeWeeklyPct;
    private readonly int _claude5hPct;
    private readonly string? _geminiFallbackReset;
    private readonly string? _claudeFallbackReset;
    private readonly bool _isQuotaExhausted;

    public Account Model { get; }
    public bool IsCurrentAccount { get; }
    public IReadOnlyList<string> ActiveClients { get; }

    public AccountRowVm(Account model, bool isCurrentAccount = false, IReadOnlyList<string>? activeClients = null)
    {
        Model = model;
        _caps = AccountCapabilityExtractor.Analyze(model);
        ActiveClients = activeClients ?? Array.Empty<string>();
        IsCurrentAccount = isCurrentAccount || ActiveClients.Count > 0;

        // 构造时一次性预计算双桶配额与回退值，避免 XAML 绑定反复遍历 QuotaGroups / Models
        _geminiBuckets = GetBuckets("gemini");
        _claudeBuckets = GetBuckets("claude");
        int geminiFallback = (_geminiBuckets.Weekly is null || _geminiBuckets.FiveHour is null) ? FallbackModelPct(isClaude: false) : -1;
        int claudeFallback = (_claudeBuckets.Weekly is null || _claudeBuckets.FiveHour is null) ? FallbackModelPct(isClaude: true) : -1;
        _geminiWeeklyPct = _geminiBuckets.Weekly?.Percentage ?? geminiFallback;
        _gemini5hPct = _geminiBuckets.FiveHour?.Percentage ?? geminiFallback;
        _claudeWeeklyPct = _claudeBuckets.Weekly?.Percentage ?? claudeFallback;
        _claude5hPct = _claudeBuckets.FiveHour?.Percentage ?? claudeFallback;
        _geminiFallbackReset = _geminiBuckets.Weekly is null ? FallbackModelResetTime(isClaude: false) : null;
        _claudeFallbackReset = _claudeBuckets.Weekly is null ? FallbackModelResetTime(isClaude: true) : null;

        int observedCount = 0;
        bool allZero = true;
        void Check(int pct) { if (pct >= 0) { observedCount++; if (pct > 0) allZero = false; } }
        Check(_geminiWeeklyPct);
        Check(_gemini5hPct);
        Check(_claudeWeeklyPct);
        Check(_claude5hPct);
        _isQuotaExhausted = observedCount > 0 && allZero;
    }

    public string Id => Model.Id;
    public string Email => Model.Email;
    public string DisplayName => Model.DisplayName;
    public string PriorityText => $"优先级: {Model.Priority}";
    public string CurrentClientLabel => ActiveClients.Count > 0
        ? $"当前使用 · {string.Join(" / ", ActiveClients)}"
        : "当前使用";
    public string SwitchButtonLabel => IsCurrentAccount ? "✓ 当前使用中" : "切换账号";
    public string SwitchButtonTooltip => IsCurrentAccount
        ? "此账号已是本机当前登录账号（点击可再次强制同步凭据）"
        : "一键同步所有本机已安装的 Antigravity 客户端；运行中的程序会先关闭再重新打开，未打开的不自动拉起";

    public string InitialLetter
    {
        get
        {
            var s = DisplayName.Trim();
            return s.Length > 0 ? char.ToUpperInvariant(s[0]).ToString() : "A";
        }
    }

    public string Tier => _caps.EffectiveTier;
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

    // 新老模型套餐代际标识（✦ 新模型：已解锁 Gemini 4 / Claude 5.5 vs 旧模型：仅 Gemini 3.8 / Claude 4.6）
    public bool IsNextGenPlan => _caps.HasNextGenModels;
    public bool IsLegacyPlan => _caps.IsLegacyModelPlan;
    public bool HasPlanGenerationBadge => !string.IsNullOrEmpty(_caps.PlanGenerationLabel);
    public string PlanGenerationLabel => _caps.PlanGenerationLabel;
    public string PlanGenerationTooltip => _caps.PlanGenerationTooltip;
    public string PlanGenerationFgColor => _caps.PlanGenerationKind switch
    {
        "nextgen" => "#a855f7",
        "legacy" => "#64748b",
        _ => "#64748b",
    };
    public string PlanGenerationBgColor => _caps.PlanGenerationKind switch
    {
        "nextgen" => "#22a855f7",
        "legacy" => "#1f64748b",
        _ => "#1864748b",
    };
    public string PlanGenerationBorderColor => _caps.PlanGenerationKind switch
    {
        "nextgen" => "#4da855f7",
        "legacy" => "#3864748b",
        _ => "#2864748b",
    };

    // 可拉取模型能力徽章（✦ Carbon / ✦ Argon/Neon/H / Claude 5.5 / Claude 4.6 / Gemini 3.8 / GPT-120B）
    public IReadOnlyList<ModelCapabilityBadge> CapabilityBadges => _caps.Badges;
    public bool HasCapabilityBadges => _caps.Badges.Count > 0;
    public string ModelsTooltip => _caps.ModelsTooltip;
    public string ModelsCountLabel => Model.Models.Count > 0 ? $"{Model.Models.Count} 个模型" : "";

    public string Status => Model.IsBanned ? "已封禁"
        : Model.IsOauthInvalid ? "OAuth 失效"
        : Model.Forbidden ? "403 冻结"
        : Model.IsValidationBlocked ? "验证锁"
        : Model.Disabled ? "已停用"
        : IsQuotaExhausted ? "配额耗尽" : "正常";

    public string StatusKind => Model.IsBanned || Model.IsOauthInvalid ? "error"
        : Model.Forbidden || Model.IsValidationBlocked || IsQuotaExhausted ? "warning"
        : Model.Disabled ? "muted" : "success";

    public bool IsQuotaExhausted => _isQuotaExhausted;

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

    // Gemini / Claude 双桶（已在构造函数预计算缓存，零重复遍历）
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) GeminiBuckets => _geminiBuckets;
    public (QuotaBucket? Weekly, QuotaBucket? FiveHour) ClaudeBuckets => _claudeBuckets;

    public bool HasFiveHourBuckets => _geminiBuckets.FiveHour is not null || _claudeBuckets.FiveHour is not null;

    public string Gemini5hLabel => $"{_caps.GeminiVersionTitle} 5H";
    public string Claude5hLabel => $"{_caps.ClaudeVersionTitle} 5H";
    public string GeminiWeeklyLabel => $"{_caps.GeminiVersionTitle} 周配额";
    public string ClaudeWeeklyLabel => $"{_caps.ClaudeVersionTitle} 周配额";

    public int GeminiWeeklyPct => _geminiWeeklyPct;
    public int Gemini5hPct => _gemini5hPct;
    public int ClaudeWeeklyPct => _claudeWeeklyPct;
    public int Claude5hPct => _claude5hPct;

    public int GeminiWeeklyBar => Math.Max(0, _geminiWeeklyPct);
    public int Gemini5hBar => Math.Max(0, _gemini5hPct);
    public int ClaudeWeeklyBar => Math.Max(0, _claudeWeeklyPct);
    public int Claude5hBar => Math.Max(0, _claude5hPct);

    public string GeminiWeeklyDisplay => _geminiWeeklyPct < 0 ? "—" : $"{_geminiWeeklyPct}%";
    public string Gemini5hDisplay => _gemini5hPct < 0 ? "—" : $"{_gemini5hPct}%";
    public string ClaudeWeeklyDisplay => _claudeWeeklyPct < 0 ? "—" : $"{_claudeWeeklyPct}%";
    public string Claude5hDisplay => _claude5hPct < 0 ? "—" : $"{_claude5hPct}%";

    public string GeminiWeeklyBarColor => BarColor(_geminiWeeklyPct);
    public string Gemini5hBarColor => BarColor(_gemini5hPct);
    public string ClaudeWeeklyBarColor => BarColor(_claudeWeeklyPct);
    public string Claude5hBarColor => BarColor(_claude5hPct);

    public string Gemini5hCountdown => AccountCapabilityExtractor.FormatShortCountdown(_geminiBuckets.FiveHour?.ResetTime);
    public string Claude5hCountdown => AccountCapabilityExtractor.FormatShortCountdown(_claudeBuckets.FiveHour?.ResetTime);
    public string GeminiWeeklyCountdown => AccountCapabilityExtractor.FormatShortCountdown(
        _geminiBuckets.Weekly?.ResetTime ?? _geminiFallbackReset);
    public string ClaudeWeeklyCountdown => AccountCapabilityExtractor.FormatShortCountdown(
        _claudeBuckets.Weekly?.ResetTime ?? _claudeFallbackReset);

    public string GeminiWeeklyTip => WithEstimate(FormatTooltip(GeminiWeeklyLabel, _geminiBuckets.Weekly, _geminiFallbackReset, _geminiWeeklyPct), GeminiWeeklyEstimate);
    public string Gemini5hTip => WithEstimate(FormatTooltip(Gemini5hLabel, _geminiBuckets.FiveHour, null, _gemini5hPct), Gemini5hEstimate);
    public string ClaudeWeeklyTip => WithEstimate(FormatTooltip(ClaudeWeeklyLabel, _claudeBuckets.Weekly, _claudeFallbackReset, _claudeWeeklyPct), ClaudeWeeklyEstimate);
    public string Claude5hTip => WithEstimate(FormatTooltip(Claude5hLabel, _claudeBuckets.FiveHour, null, _claude5hPct), Claude5hEstimate);

    // 满额估算（"整个额度周期大约值多少 token / 美元"，由 Antigravity 增强功能在本机观测得出）；没有估算时为空串
    public string GeminiWeeklyEstimate { get; private set; } = "";
    public string Gemini5hEstimate { get; private set; } = "";
    public string ClaudeWeeklyEstimate { get; private set; } = "";
    public string Claude5hEstimate { get; private set; } = "";
    public string QuotaEstimateBadgeText { get; private set; } = "";
    public bool HasAnyQuotaEstimate => QuotaEstimateBadgeText.Length > 0;

    private static string WithEstimate(string tooltip, string estimate) =>
        estimate.Length == 0 ? tooltip : $"{tooltip}\n{estimate}";

    /// <summary>用增强功能记录的最新估算刷新四个额度桶的提示；传 null 表示没有估算（清空）。</summary>
    public void UpdateQuotaEstimates(System.Text.Json.Nodes.JsonArray? estimates)
    {
        var gWk = FindEstimate(estimates, isClaude: false, weekly: true);
        var g5h = FindEstimate(estimates, isClaude: false, weekly: false);
        var cWk = FindEstimate(estimates, isClaude: true, weekly: true);
        var c5h = FindEstimate(estimates, isClaude: true, weekly: false);
        GeminiWeeklyEstimate = EstimateText(gWk);
        Gemini5hEstimate = EstimateText(g5h);
        ClaudeWeeklyEstimate = EstimateText(cWk);
        Claude5hEstimate = EstimateText(c5h);

        var summaryParts = new List<string>(2);
        if (ShortEstimate(gWk ?? g5h, gWk is not null ? "G周" : "G5H") is { } gShort) summaryParts.Add(gShort);
        if (ShortEstimate(cWk ?? c5h, cWk is not null ? "C周" : "C5H") is { } cShort) summaryParts.Add(cShort);
        QuotaEstimateBadgeText = summaryParts.Count > 0 ? $"满额估算：{string.Join(" · ", summaryParts)}" : "";

        foreach (string name in new[] { nameof(GeminiWeeklyTip), nameof(Gemini5hTip), nameof(ClaudeWeeklyTip), nameof(Claude5hTip),
                     nameof(GeminiWeeklyEstimate), nameof(Gemini5hEstimate), nameof(ClaudeWeeklyEstimate), nameof(Claude5hEstimate),
                     nameof(QuotaEstimateBadgeText), nameof(HasAnyQuotaEstimate) })
            OnPropertyChanged(name);
    }

    private static string? ShortEstimate(System.Text.Json.Nodes.JsonObject? estimate, string tag)
    {
        double? dollars = Number(estimate?["estimateUsd"]);
        return dollars is { } usd && usd > 0 ? $"{tag} ≈${usd:0.##}" : null;
    }

    private static System.Text.Json.Nodes.JsonObject? FindEstimate(System.Text.Json.Nodes.JsonArray? estimates, bool isClaude, bool weekly)
    {
        if (estimates is null) return null;
        foreach (var node in estimates)
        {
            if (node is not System.Text.Json.Nodes.JsonObject estimate) continue;
            string id = (estimate["bucketId"]?.GetValue<string>() ?? "").ToLowerInvariant();
            bool thirdParty = id.Contains("claude") || id.Contains("gpt") || id.Contains("3p");
            bool gemini = !thirdParty && (id.Contains("gemini") || id.Contains("orchestrator"));
            bool isWeekly = id.Contains("week") || id.Contains("7d");
            bool isFiveHour = id.Contains("5h") || id.Contains("hour");
            if ((isClaude ? thirdParty : gemini) && (weekly ? isWeekly : isFiveHour)) return estimate;
        }
        return null;
    }

    private static string EstimateText(System.Text.Json.Nodes.JsonObject? estimate)
    {
        double? dollars = Number(estimate?["estimateUsd"]);
        if (dollars is null) return "";
        double tokens = Number(estimate!["estimateTokens"]) ?? 0;
        double requests = Number(estimate!["observedRequests"]) ?? 0;
        string confidence = estimate?["confidence"]?.GetValue<string>() == "medium" ? "中" : "低";
        string tokenText = tokens >= 1_000_000 ? $"{tokens / 1_000_000:0.0}M" : tokens >= 1_000 ? $"{tokens / 1_000:0}K" : $"{tokens:0}";
        return $"满额估算：约 {tokenText} tokens ≈ ${dollars:0.00}（置信度{confidence}，基于本机 {requests:0} 次请求）";
    }

    private static double? Number(System.Text.Json.Nodes.JsonNode? node) =>
        node is System.Text.Json.Nodes.JsonValue value && value.TryGetValue(out double number) ? number
        : node is System.Text.Json.Nodes.JsonValue integer && integer.TryGetValue(out long whole) ? whole
        : null;

    // 独立 Argon / Neon 周配额行（仅解锁账号显示）
    public bool HasArgonQuota => _caps.HasArgonQuota;
    public string ArgonTitle => _caps.ArgonTitle;
    public IReadOnlyList<EffortChip> ArgonEffortChips => _caps.ArgonEffortChips;
    public int ArgonPct => _caps.ArgonPct;
    public int ArgonBar => Math.Max(0, ArgonPct);
    public string ArgonDisplay => ArgonPct < 0 ? "—" : $"{ArgonPct}%";
    public string ArgonBarColor => BarColor(ArgonPct);
    public string ArgonCountdown => AccountCapabilityExtractor.FormatShortCountdown(_caps.ArgonResetTime);
    public string ArgonTip => FormatTooltip(ArgonTitle, null, _caps.ArgonResetTime, ArgonPct);

    private static string BarColor(int pct) => pct switch
    {
        < 0 => "#475569",
        <= 15 => "#ef4444",
        <= 49 => "#f59e0b",
        _ => "#10b981",
    };

    private static string FormatTooltip(string label, QuotaBucket? b, string? fallbackResetTime = null, int fallbackPct = -1)
    {
        var pct = b?.Percentage ?? fallbackPct;
        var reset = b?.ResetTime ?? fallbackResetTime;
        if (pct < 0) return $"{label}：暂无数据";
        var countdown = FormatResetCountdown(reset);
        return string.IsNullOrEmpty(countdown)
            ? $"{label}：{pct}%"
            : $"{label}：{pct}%（{countdown}）";
    }

    private string? FallbackModelResetTime(bool isClaude)
    {
        if (!isClaude)
        {
            var primaryGemini = Model.Models.FirstOrDefault(m =>
                !string.IsNullOrWhiteSpace(m.ResetTime)
                && m.Name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
                && !m.Name.Contains("lite", StringComparison.OrdinalIgnoreCase)
                && !m.Name.Contains("image", StringComparison.OrdinalIgnoreCase));
            if (primaryGemini is not null)
                return primaryGemini.ResetTime;
        }

        var matched = Model.Models.FirstOrDefault(m =>
            !string.IsNullOrWhiteSpace(m.ResetTime)
            && (isClaude
                ? (m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                   || m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase))
                : m.Name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)));
        return matched?.ResetTime;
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
    private readonly Action? _pluginsChangedHandler;
    private Func<Task>? _startProxyAsync;
    private readonly Dictionary<string, VscDbToolAccountViewModel> _vscDbTools = new(StringComparer.OrdinalIgnoreCase);

    private ClaudeCodeViewModel? _claudeCode;
    public ClaudeCodeViewModel? ClaudeCode
    {
        get => _claudeCode;
        set
        {
            if (_claudeCode is not null)
                _claudeCode.OfficialAccounts.CollectionChanged -= OnClaudeAccountsCollectionChanged;
            _claudeCode = value;
            if (_claudeCode is not null)
                _claudeCode.OfficialAccounts.CollectionChanged += OnClaudeAccountsCollectionChanged;
            if (IsClaudeCodeTab)
                _claudeCode?.EnsureActivated();
            RefreshTabBadges();
        }
    }

    public CodexViewModel Codex { get; private set; }

    public ObservableCollection<AccountToolTabVm> InstalledAccountTabs { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAntigravityTab))]
    [NotifyPropertyChangedFor(nameof(IsClaudeCodeTab))]
    [NotifyPropertyChangedFor(nameof(IsCodexTab))]
    [NotifyPropertyChangedFor(nameof(IsVscDbToolTab))]
    private string _activeAccountToolId = ToolPluginRegistry.AntigravityId;

    [ObservableProperty] private VscDbToolAccountViewModel? _activeVscDbToolVm;
    [ObservableProperty] private bool _isAntigravityInstalled = true;
    [ObservableProperty] private bool _isClaudeCodeInstalled;
    [ObservableProperty] private bool _isCodexInstalled;
    [ObservableProperty] private bool _showToolSwitcher = true;
    [ObservableProperty] private bool _hasAnyAccountPlugin = true;

    public bool IsAntigravityTab => IsAntigravityInstalled && string.Equals(ActiveAccountToolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase);
    public bool IsClaudeCodeTab => IsClaudeCodeInstalled && string.Equals(ActiveAccountToolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase);
    public bool IsCodexTab => IsCodexInstalled && string.Equals(ActiveAccountToolId, ToolPluginRegistry.CodexId, StringComparison.OrdinalIgnoreCase);
    public bool IsVscDbToolTab => ActiveVscDbToolVm is not null && string.Equals(ActiveAccountToolId, ActiveVscDbToolVm.ToolId, StringComparison.OrdinalIgnoreCase);

    public event Action? NavigateToPluginsRequested;

    public AccountsViewModel()
    {
        Codex = new CodexViewModel(msg => Toast?.Invoke(msg), () => _startProxyAsync?.Invoke() ?? Task.CompletedTask);
        Codex.AccountsChanged += RefreshTabBadges;

        SyncInstalledAccountPlugins();
        _pluginsChangedHandler = () => Application.Current?.Dispatcher.BeginInvoke(SyncInstalledAccountPlugins);
        AppServices.PluginsChanged += _pluginsChangedHandler;
    }

    public void ConfigureProxyStarter(Func<Task> startProxyAsync)
    {
        _startProxyAsync = startProxyAsync;
    }

    private void OnClaudeAccountsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshTabBadges();

    [RelayCommand]
    public void NavigateToPlugins() => NavigateToPluginsRequested?.Invoke();

    [RelayCommand]
    public void SelectAccountTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        var targetId = toolId.Trim().ToLowerInvariant();
        if (!InstalledAccountTabs.Any(t => string.Equals(t.ToolId, targetId, StringComparison.OrdinalIgnoreCase)))
            return;

        ActiveAccountToolId = targetId;
        UpdateActiveToolState(refreshIfAlreadyActive: true);
    }

    public void SyncInstalledAccountPlugins()
    {
        var installedManifests = ToolPluginRegistry.GetInstalledManifests(AppServices.Config)
            .Where(m => m.HasCapability(ToolCapabilities.AccountManagement) && IsSupportedAccountPlugin(m.Id))
            .ToList();

        var installedIdSet = new HashSet<string>(installedManifests.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        IsAntigravityInstalled = installedIdSet.Contains(ToolPluginRegistry.AntigravityId);
        IsClaudeCodeInstalled = installedIdSet.Contains(ToolPluginRegistry.ClaudeCodeId);
        IsCodexInstalled = installedIdSet.Contains(ToolPluginRegistry.CodexId);

        // 对已被卸载的插件及时停用后台资源
        if (!IsCodexInstalled)
            Codex.Deactivate();
        foreach (var (id, vm) in _vscDbTools)
        {
            if (!installedIdSet.Contains(id))
                vm.Deactivate();
        }

        // 动态按已安装顺序重建顶部插件胶囊列表
        InstalledAccountTabs.Clear();
        foreach (var m in installedManifests)
        {
            InstalledAccountTabs.Add(new AccountToolTabVm
            {
                ToolId = m.Id,
                Title = BuildTabTitle(m),
                AccentBrush = ParseFrozenBrushSafe(m.AccentColor),
                AccountCount = ReadAccountCountForTool(m.Id),
            });
        }

        HasAnyAccountPlugin = InstalledAccountTabs.Count > 0;
        ShowToolSwitcher = InstalledAccountTabs.Count > 0;

        if (InstalledAccountTabs.Count == 0)
        {
            ActiveAccountToolId = "";
            ActiveVscDbToolVm = null;
        }
        else if (!InstalledAccountTabs.Any(t => string.Equals(t.ToolId, ActiveAccountToolId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveAccountToolId = InstalledAccountTabs[0].ToolId;
        }

        UpdateActiveToolState(refreshIfAlreadyActive: false);
    }

    public void RefreshTabBadges()
    {
        foreach (var tab in InstalledAccountTabs)
            tab.AccountCount = ReadAccountCountForTool(tab.ToolId);
    }

    private void UpdateActiveToolState(bool refreshIfAlreadyActive)
    {
        foreach (var tab in InstalledAccountTabs)
            tab.IsSelected = string.Equals(tab.ToolId, ActiveAccountToolId, StringComparison.OrdinalIgnoreCase);

        if (VscDbToolAccountService.IsSupportedTool(ActiveAccountToolId)
            && InstalledAccountTabs.Any(t => string.Equals(t.ToolId, ActiveAccountToolId, StringComparison.OrdinalIgnoreCase)))
        {
            var vm = GetOrCreateVscDbToolVm(ActiveAccountToolId);
            ActiveVscDbToolVm = vm;
            vm.EnsureActivated(refreshIfAlreadyActive);
        }
        else
        {
            ActiveVscDbToolVm = null;
        }

        OnPropertyChanged(nameof(IsAntigravityTab));
        OnPropertyChanged(nameof(IsClaudeCodeTab));
        OnPropertyChanged(nameof(IsCodexTab));
        OnPropertyChanged(nameof(IsVscDbToolTab));

        if (IsClaudeCodeTab)
            ClaudeCode?.EnsureActivated(refreshAccountIfAlreadyActive: refreshIfAlreadyActive);
        else if (IsCodexTab)
            Codex.EnsureActivated(refreshIfAlreadyActive: refreshIfAlreadyActive);

        RefreshTabBadges();
    }

    private VscDbToolAccountViewModel GetOrCreateVscDbToolVm(string toolId)
    {
        var key = toolId.Trim().ToLowerInvariant();
        if (!_vscDbTools.TryGetValue(key, out var vm))
        {
            vm = new VscDbToolAccountViewModel(key, msg => Toast?.Invoke(msg), () => _startProxyAsync?.Invoke() ?? Task.CompletedTask);
            vm.AccountsChanged += RefreshTabBadges;
            _vscDbTools[key] = vm;
        }
        return vm;
    }

    private int ReadAccountCountForTool(string toolId)
    {
        try
        {
            if (string.Equals(toolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase))
                return Accounts?.Count ?? 0;
            if (string.Equals(toolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase))
            {
                if (ClaudeCode?.IsActivated == true)
                    return ClaudeCode.OfficialAccounts.Count;
                return AppServices.ClaudeCodePlugin?.LoadSettings().OfficialAccounts.Count ?? 0;
            }
            if (string.Equals(toolId, ToolPluginRegistry.CodexId, StringComparison.OrdinalIgnoreCase))
                return Codex.GetSavedAccountCount();
            if (VscDbToolAccountService.IsSupportedTool(toolId))
                return AppServices.GetVscDbAccountService(toolId)?.LoadSettings().Accounts.Count ?? 0;
        }
        catch { /* ignore */ }
        return 0;
    }

    private static bool IsSupportedAccountPlugin(string toolId)
        => string.Equals(toolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase)
           || string.Equals(toolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase)
           || string.Equals(toolId, ToolPluginRegistry.CodexId, StringComparison.OrdinalIgnoreCase)
           || VscDbToolAccountService.IsSupportedTool(toolId);

    private static string BuildTabTitle(ToolManifest manifest) => manifest.Id.ToLowerInvariant() switch
    {
        ToolPluginRegistry.AntigravityId => "Antigravity",
        ToolPluginRegistry.ClaudeCodeId => "Claude Code",
        ToolPluginRegistry.CodexId => "Codex",
        ToolPluginRegistry.CursorId => "Cursor",
        ToolPluginRegistry.DevinId => "Devin",
        ToolPluginRegistry.WindsurfId => "Windsurf",
        _ => manifest.Name,
    };

    private static Brush ParseFrozenBrushSafe(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var b = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex.Trim())!;
                b.Freeze();
                return b;
            }
        }
        catch { }
        var fallback = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString("#7C6CFF")!;
        fallback.Freeze();
        return fallback;
    }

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
    public event Action<Account?, string>? ActiveAccountDetected;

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
                    "nextgen" => a.IsNextGenPlan,
                    "legacy" => a.IsLegacyPlan,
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
    public int NextGenCount => Accounts.Count(a => a.IsNextGenPlan);
    public int LegacyCount => Accounts.Count(a => a.IsLegacyPlan);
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

    /// <summary>把增强功能记录的额度估算贴到对应的账号行上（估算只对在 Antigravity 里实际用过的账号存在）。</summary>
    public void ApplyQuotaEstimates()
    {
        var tracker = AppServices.EnhancementRpc?.Quota;
        if (tracker is null || Accounts is null) return;
        foreach (var row in Accounts)
        {
            try { row.UpdateQuotaEstimates(tracker.LatestEstimates(row.Model.Email)); }
            catch (Exception ex) { AppLog.Debug($"[{row.Model.Email}] 读取额度估算失败：{ex.Message}"); }
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (AppServices.AccountStore is null) return;
        try
        {
            var accounts = await Task.Run(() => AppServices.AccountStore.ListAll());
            var clientsByAccountId = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            string? primaryId = null;

            void Track(string? id, string clientLabel)
            {
                if (string.IsNullOrEmpty(id)) return;
                primaryId ??= id;
                if (!clientsByAccountId.TryGetValue(id, out var list))
                {
                    list = new List<string>();
                    clientsByAccountId[id] = list;
                }
                if (!list.Contains(clientLabel)) list.Add(clientLabel);
            }

            if (AppServices.SwitchService is not null)
            {
                var (classic, ide, agy) = await AppServices.SwitchService.DetectActiveAccountsAsync();
                Track(classic, "桌面版");
                Track(ide, "IDE");
                Track(agy, "CLI");
            }

            Accounts = new ObservableCollection<AccountRowVm>(accounts.Select(a =>
            {
                clientsByAccountId.TryGetValue(a.Id, out var clientList);
                return new AccountRowVm(a, clientList is { Count: > 0 }, clientList);
            }));
            ApplyQuotaEstimates();

            var primaryAcc = primaryId is not null ? accounts.FirstOrDefault(a => a.Id == primaryId) : null;
            var primaryClients = primaryId is not null && clientsByAccountId.TryGetValue(primaryId, out var pc)
                ? string.Join(" / ", pc) : "";
            ActiveAccountDetected?.Invoke(primaryAcc, primaryClients);

            SyncAutoRefreshPresetFromConfig();
            RefreshTabBadges();
            if (IsCodexTab) Codex.EnsureActivated(refreshIfAlreadyActive: true);
            else if (IsVscDbToolTab) ActiveVscDbToolVm?.EnsureActivated(refreshIfAlreadyActive: true);
            else if (IsClaudeCodeTab) ClaudeCode?.EnsureActivated(refreshAccountIfAlreadyActive: true);
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(HealthyCount));
            OnPropertyChanged(nameof(NextGenCount));
            OnPropertyChanged(nameof(LegacyCount));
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
            if (result.Success)
                AppServices.RecordSwitchedAccountForEnhancement(row.Model.Email);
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
