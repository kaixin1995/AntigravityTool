using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;

namespace AntigravityManager.App.ViewModels;

public sealed record ClaudeThemeOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed record ClaudeContextModeOption(string Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ClaudeProviderRowVm : ObservableObject
{
    public ClaudeProviderProfile Profile { get; init; } = null!;
    public string Id => Profile.Id;
    public string Name => Profile.Name;
    public bool IsOfficial => Profile.IsOfficialSubscription;
    public bool CanDelete => !Profile.IsOfficialSubscription;
    public bool IsActive { get; init; }

    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _testStatusText = "";
    [ObservableProperty] private bool _testSucceeded;

    public string EndpointSummary => Profile.IsOfficialSubscription
        ? "官方 OAuth 登录（原生 5H & 7 天周配额池）"
        : (string.IsNullOrWhiteSpace(Profile.BaseUrl) ? "Anthropic 默认端点" : Profile.BaseUrl!);

    public string ConfigDetailSummary
    {
        get
        {
            var parts = new List<string>();
            var primary = Profile.ResolveEffectivePrimaryModel();
            if (!string.IsNullOrWhiteSpace(primary)) parts.Add($"主模型: {primary}");
            if (!string.IsNullOrWhiteSpace(Profile.OpusModel)) parts.Add($"Opus: {Profile.OpusModel}");
            if (!string.IsNullOrWhiteSpace(Profile.SonnetModel)) parts.Add($"Sonnet: {Profile.SonnetModel}");
            if (!string.IsNullOrWhiteSpace(Profile.FastModel)) parts.Add($"Haiku: {Profile.FastModel}");
            if (!string.IsNullOrWhiteSpace(Profile.SubagentModel)) parts.Add($"Subagent: {Profile.SubagentModel}");
            if (Profile.AutoCompactPercent is >= 1 and <= 100) parts.Add($"自动压缩: {Profile.AutoCompactPercent}%");
            if (Profile.MaxOutputTokens is > 0) parts.Add($"MaxOut: {Profile.MaxOutputTokens}");
            if (Profile.MaxThinkingTokens is >= 0) parts.Add($"Thinking: {Profile.MaxThinkingTokens}");
            if (Profile.DisablePromptCaching) parts.Add("禁缓存");
            if (Profile.DisableNonessentialTraffic) parts.Add("禁遥测");
            return parts.Count > 0 ? string.Join(" · ", parts) : "使用 Claude Code 默认模型与上下文参数";
        }
    }
}

public sealed class ClaudeOfficialAccountRowVm
{
    public ClaudeOfficialAccountSnapshot Snapshot { get; init; } = null!;
    public string Id => Snapshot.Id;
    public string Label => Snapshot.Label;
    public string EmailText => string.IsNullOrWhiteSpace(Snapshot.Email) ? "未记录邮箱" : Snapshot.Email;
    public string SubBadge => string.IsNullOrWhiteSpace(Snapshot.SubscriptionType) ? "OFFICIAL" : Snapshot.SubscriptionType;
    public string FingerprintBadge => $"指纹 {ClaudeCodePluginService.FormatShortFingerprint(Snapshot.DeviceUserId)}";
    public bool HasDedicatedProxy => !string.IsNullOrWhiteSpace(Snapshot.DedicatedProxyAddress);
    public string ProxyBadge
    {
        get
        {
            if (ClaudeDedicatedProxyParser.TryParse(Snapshot.DedicatedProxyAddress, out var dp, out _) && dp is not null)
                return $"专属 {dp.DisplaySummary}";
            return "全局代理出口";
        }
    }
    public string MetaSummary => string.IsNullOrWhiteSpace(Snapshot.OrganizationName)
        ? $"保存于 {Snapshot.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}"
        : $"{Snapshot.OrganizationName} · 保存于 {Snapshot.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
    public bool IsActive { get; init; }
}

public sealed class ClaudeSessionRowVm
{
    public string Title { get; init; } = "";
    public string ProjectName { get; init; } = "";
    public string Model { get; init; } = "";
    public string TurnsText { get; init; } = "";
    public string TokensText { get; init; } = "";
    public string SpeedText { get; init; } = "";
    public string CostText { get; init; } = "";
    public string TimeText { get; init; } = "";
}

public partial class ClaudeCodeViewModel : ObservableObject, IDisposable
{
    private readonly Action<string>? _toast;
    private readonly Func<Task>? _startProxyAsync;
    private FileSystemWatcher? _telemetryWatcher;
    private ClaudeOAuthSession? _pendingOAuthSession;
    private string? _editingProviderId;
    private bool _loading;
    private bool _activated;
    private int _disposed;

    public bool IsActivated => _activated;

    // ---- 当前本机账号与登录态探测 ----
    [ObservableProperty] private string _currentAccountMode = "检测中…";
    [ObservableProperty] private string _currentAccountIdentity = "正在扫描 ~/.claude 配置…";
    [ObservableProperty] private string _currentAccountDetail = "";
    [ObservableProperty] private string _currentAccountStatusKind = "muted";
    [ObservableProperty] private bool _hasOfficialCredentials;
    [ObservableProperty] private bool _isCurrentlyThirdPartyMode;
    [ObservableProperty] private bool _hasOfficialAccounts;
    [ObservableProperty] private string _captureAccountLabel = "";

    // ---- 官方 OAuth PKCE 浏览器认证流程 & 风控隔离保护 ----
    [ObservableProperty] private bool _showOAuthLoginPanel;
    [ObservableProperty] private string _oauthAuthorizeUrl = "";
    [ObservableProperty] private string _oauthCodeInput = "";
    [ObservableProperty] private string _oauthDedicatedProxyInput = "";
    [ObservableProperty] private bool _isExchangingOAuth;
    [ObservableProperty] private string _oauthStatusText = "";
    [ObservableProperty] private bool _oauthStatusOk;

    [ObservableProperty] private bool _lockOfficialProxyEnv = true;
    [ObservableProperty] private bool _isNpmCliWarningVisible;
    [ObservableProperty] private string _npmCliWarningText = "";

    // ---- 单账号专属静态代理内联编辑器 ----
    [ObservableProperty] private bool _showAccountProxyEditor;
    [ObservableProperty] private string _editingAccountProxyId = "";
    [ObservableProperty] private string _editingAccountProxyLabel = "";
    [ObservableProperty] private string _editingAccountProxyAddress = "";

    // ---- 增强总开关与配置项 ----
    [ObservableProperty] private bool _statusLineEnabled;
    [ObservableProperty] private bool _showQuotaBars = true;
    [ObservableProperty] private bool _showTokensPerSec = true;
    [ObservableProperty] private bool _showContextUsage = true;
    [ObservableProperty] private bool _showSessionCost = true;
    [ObservableProperty] private ClaudeThemeOption? _selectedTheme;

    // ---- 终端状态栏状态与预览 ----
    [ObservableProperty] private string _statusTitle = "Claude Code 增强未开启";
    [ObservableProperty] private string _statusDetail = "开启后将自动备份并挂载 ~/.claude/settings.json 的 statusLine 钩子";
    [ObservableProperty] private string _statusKind = "muted";
    [ObservableProperty] private string _previewStatusLine = "";

    // ---- 实时配额余量 & tok/s 快照 ----
    [ObservableProperty] private bool _hasLiveTelemetry;
    [ObservableProperty] private string _liveModelText = "等待 Claude Code 会话";
    [ObservableProperty] private string _liveObservedAtText = "";
    [ObservableProperty] private string _liveSpeedText = "—";
    [ObservableProperty] private string _liveContextText = "—";
    [ObservableProperty] private double _liveContextPercent;
    [ObservableProperty] private bool _hasLiveFiveHourQuota;
    [ObservableProperty] private double _liveFiveHourRemaining;
    [ObservableProperty] private string _liveFiveHourText = "等待订阅配额数据";
    [ObservableProperty] private bool _hasLiveSevenDayQuota;
    [ObservableProperty] private double _liveSevenDayRemaining;
    [ObservableProperty] private string _liveSevenDayText = "等待周配额数据";
    [ObservableProperty] private string _liveCostText = "—";

    // ---- 新增 / 编辑 API Provider 配置表单（全槽位模型 + 上下文 + 连通测试）----
    [ObservableProperty] private bool _showAddProviderForm;
    [ObservableProperty] private string _providerFormTitle = "新增 API / 中转站配置档";
    [ObservableProperty] private string _newProviderName = "";
    [ObservableProperty] private string _newProviderBaseUrl = "";
    [ObservableProperty] private string _newProviderAuthToken = "";
    [ObservableProperty] private string _newProviderPrimaryModel = "";
    [ObservableProperty] private string _newProviderOpusModel = "";
    [ObservableProperty] private string _newProviderSonnetModel = "";
    [ObservableProperty] private string _newProviderFastModel = "";
    [ObservableProperty] private string _newProviderSubagentModel = "";
    [ObservableProperty] private ClaudeContextModeOption? _selectedContextMode;
    [ObservableProperty] private string _newProviderAutoCompactPct = "";
    [ObservableProperty] private string _newProviderMaxOutputTokens = "";
    [ObservableProperty] private string _newProviderMaxThinkingTokens = "";
    [ObservableProperty] private string _newProviderApiTimeoutMs = "";
    [ObservableProperty] private bool _newProviderDisableTraffic;
    [ObservableProperty] private bool _newProviderDisablePromptCaching;

    [ObservableProperty] private bool _isFetchingModels;
    [ObservableProperty] private bool _isTestingFormProvider;
    [ObservableProperty] private string _providerFormProbeText = "";
    [ObservableProperty] private bool _providerFormProbeOk;

    // ---- 最近会话 ----
    [ObservableProperty] private bool _hasRecentSessions;
    [ObservableProperty] private string _sessionSummaryText = "尚未扫描到 ~/.claude/projects 下的本地会话";

    public IReadOnlyList<ClaudeThemeOption> ThemeOptions { get; } =
    [
        new("vivid", "彩色进度条（Vivid）"),
        new("compact", "紧凑高亮（Compact）"),
        new("minimal", "极简文本（Minimal）"),
    ];

    public IReadOnlyList<ClaudeContextModeOption> ContextModeOptions { get; } =
    [
        new("default", "默认（按模型）"),
        new("1m", "1M 扩展上下文"),
        new("200k", "200K 标准"),
    ];

    public ObservableCollection<string> FetchedModels { get; } = new()
    {
        "claude-opus-4-6",
        "claude-sonnet-4-6",
        "claude-haiku-4-5-20251001",
        "opus",
        "sonnet",
        "haiku",
    };

    public ObservableCollection<ClaudeOfficialAccountRowVm> OfficialAccounts { get; } = new();
    public ObservableCollection<ClaudeProviderRowVm> Providers { get; } = new();
    public ObservableCollection<ClaudeSessionRowVm> RecentSessions { get; } = new();

    public ClaudeCodeViewModel(Action<string>? toast = null, Func<Task>? startProxyAsync = null)
    {
        _toast = toast;
        _startProxyAsync = startProxyAsync;
        _selectedContextMode = ContextModeOptions[0];
        _selectedTheme = ThemeOptions[0];
    }

    /// <summary>仅当 claude-code 插件已安装且用户切换到相关视图时按需激活。</summary>
    public void EnsureActivated(bool refreshAccountIfAlreadyActive = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!ToolPluginRegistry.IsInstalled(AppServices.Config, ToolPluginRegistry.ClaudeCodeId))
            return;

        if (!_activated)
        {
            _activated = true;
            ReloadAll();
            StartTelemetryWatcher();
            return;
        }

        if (refreshAccountIfAlreadyActive)
            RefreshCurrentAccountState();
    }

    /// <summary>插件卸载时立即停止后台文件监听并重置激活态。</summary>
    public void Deactivate()
    {
        _activated = false;
        try
        {
            _telemetryWatcher?.Dispose();
            _telemetryWatcher = null;
        }
        catch { /* ignore */ }
    }

    public void ReloadAll()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;

        _loading = true;
        try
        {
            var cfg = svc.LoadSettings();
            StatusLineEnabled = cfg.StatusLineEnabled;
            ShowQuotaBars = cfg.ShowQuotaBars;
            ShowTokensPerSec = cfg.ShowTokensPerSec;
            ShowContextUsage = cfg.ShowContextUsage;
            ShowSessionCost = cfg.ShowSessionCost;
            LockOfficialProxyEnv = cfg.LockOfficialProxyEnv;
            SelectedTheme = ThemeOptions.FirstOrDefault(t => string.Equals(t.Value, cfg.Theme, StringComparison.OrdinalIgnoreCase))
                ?? ThemeOptions[0];

            RefreshCurrentAccountState();
            RebuildProvidersList(cfg);
            RebuildOfficialAccountsList(cfg);
            RefreshStatusBanner(cfg);
            RefreshPreviewText(cfg);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 加载配置状态异常：{ex.Message}");
            StatusTitle = "加载 Claude Code 配置时遇到异常";
            StatusDetail = ex.Message;
            StatusKind = "warning";
        }
        finally
        {
            _loading = false;
        }

        RefreshLiveTelemetry();
        _ = RefreshRecentSessionsAsync();
        _ = RefreshNpmCliRiskStatusAsync();
    }

    partial void OnStatusLineEnabledChanged(bool value) => PersistSettings(syncStatusLine: true, notify: true);
    partial void OnShowQuotaBarsChanged(bool value) => PersistSettings(syncStatusLine: false, notify: false);
    partial void OnShowTokensPerSecChanged(bool value) => PersistSettings(syncStatusLine: false, notify: false);
    partial void OnShowContextUsageChanged(bool value) => PersistSettings(syncStatusLine: false, notify: false);
    partial void OnShowSessionCostChanged(bool value) => PersistSettings(syncStatusLine: false, notify: false);
    partial void OnSelectedThemeChanged(ClaudeThemeOption? value) => PersistSettings(syncStatusLine: false, notify: false);

    partial void OnLockOfficialProxyEnvChanged(bool value)
    {
        if (_loading || !_activated) return;
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            var cfg = svc.LoadSettings();
            cfg.LockOfficialProxyEnv = value;
            svc.SaveSettings(cfg, syncStatusLine: false);

            var activeAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.Id, cfg.ActiveOfficialAccountId, StringComparison.OrdinalIgnoreCase));
            var managedUrl = value ? AppServices.ResolveClaudeManagedProxyEnvUrl(activeAcc?.DedicatedProxyAddress) : null;
            svc.SyncOfficialProxyEnv(managedUrl);

            _toast?.Invoke(value
                ? (string.IsNullOrWhiteSpace(managedUrl)
                    ? "已开启 settings.json 代理出口锁定（启动进程代理或配置专属出口后自动写入）"
                    : $"已在 ~/.claude/settings.json 锁定代理出口：{managedUrl}")
                : "已关闭代理出口锁定并无痕还原 ~/.claude/settings.json 原始代理环境变量");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 切换代理出口锁定失败：{ex.Message}");
            _toast?.Invoke($"切换代理锁定失败：{ex.Message}");
        }
    }

    private async Task RefreshNpmCliRiskStatusAsync()
    {
        try
        {
            var manual = AppServices.Config?.Proxy?.Targets?.ClaudeCliPath;
            var disc = await Task.Run(() => ClientDiscoveryService.DiscoverClaudeCli(manual)).ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0) return;

            if (disc.IsNpmWrapperOnly)
            {
                IsNpmCliWarningVisible = true;
                NpmCliWarningText = "检测到本机 Claude Code 为 npm 脚本版（node.exe 运行，内核驱动为避免误拦全局 Node 不直接拦截）。请保持开启「锁定 settings.json 代理出口」以防外部终端直连裸奔，或改用官方原生 claude.exe。";
            }
            else
            {
                IsNpmCliWarningVisible = false;
                NpmCliWarningText = "";
            }
        }
        catch
        {
            IsNpmCliWarningVisible = false;
            NpmCliWarningText = "";
        }
    }

    private void PersistSettings(bool syncStatusLine, bool notify)
    {
        if (_loading || !_activated) return;
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;

        try
        {
            var cfg = svc.LoadSettings();
            cfg.StatusLineEnabled = StatusLineEnabled;
            cfg.ShowQuotaBars = ShowQuotaBars;
            cfg.ShowTokensPerSec = ShowTokensPerSec;
            cfg.ShowContextUsage = ShowContextUsage;
            cfg.ShowSessionCost = ShowSessionCost;
            cfg.Theme = SelectedTheme?.Value ?? "vivid";

            svc.SaveSettings(cfg, syncStatusLine: syncStatusLine);
            RefreshStatusBanner(cfg);
            RefreshPreviewText(cfg);

            if (notify)
            {
                _toast?.Invoke(StatusLineEnabled
                    ? "已启用 Claude Code 终端状态栏增强（已自动备份原 ~/.claude/settings.json）"
                    : "已关闭 Claude Code 终端增强并还原 ~/.claude/settings.json");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 保存增强设置失败：{ex.Message}");
            _toast?.Invoke($"保存 Claude Code 设置失败：{ex.Message}");
        }
    }

    private void RefreshStatusBanner(ClaudeCodeEnhancementSettings cfg)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        var (installed, summary) = svc.InspectClaudeStatusLineState();
        if (cfg.StatusLineEnabled && installed)
        {
            StatusTitle = "终端状态栏增强已挂载";
            StatusDetail = $"{summary} · 在任意终端打开 Claude Code 即可看到 5H/周余量与实时 tok/s";
            StatusKind = "success";
        }
        else if (cfg.StatusLineEnabled)
        {
            StatusTitle = "待写入 statusLine 配置";
            StatusDetail = summary;
            StatusKind = "warning";
        }
        else
        {
            StatusTitle = "终端状态栏增强未开启";
            StatusDetail = $"{summary} · 开启后自动备份原配置，关闭或卸载插件时无痕还原";
            StatusKind = "muted";
        }
    }

    private void RefreshPreviewText(ClaudeCodeEnhancementSettings cfg)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        const string sample = """
            {
              "model": { "display_name": "Claude Sonnet 4.6" },
              "context_window": { "used_percentage": 18.4, "total_output_tokens": 1840 },
              "rate_limits": {
                "five_hour": { "used_percentage": 24.0 },
                "seven_day": { "used_percentage": 42.0 }
              },
              "cost": { "total_cost_usd": 0.145 }
            }
            """;
        PreviewStatusLine = svc.RenderStatusLineText(sample, cfg, computedTokPerSec: 68.4);
    }

    // ==================== 官方 OAuth 2.0 PKCE 认证命令 ====================

    [RelayCommand]
    private void BeginOfficialOAuthLogin()
    {
        _pendingOAuthSession = ClaudeCodeNetworkService.CreateOAuthSession();
        OauthAuthorizeUrl = _pendingOAuthSession.AuthorizeUrl;
        OauthCodeInput = "";
        OauthStatusText = "建议优先使用上方「CLI 登录 (推荐)」保留原装 TLS 指纹；若使用浏览器 OAuth，请点击「1. 隔离代理浏览器授权」确保网页授权与换令牌走同一出口且隔离旧号 Cookie。";
        OauthStatusOk = false;
        ShowOAuthLoginPanel = true;
    }

    [RelayCommand]
    private void CloseOAuthLoginPanel()
    {
        ShowOAuthLoginPanel = false;
        OauthCodeInput = "";
        OauthDedicatedProxyInput = "";
        OauthStatusText = "";
    }

    [RelayCommand]
    private void OpenOAuthBrowser()
    {
        if (_pendingOAuthSession is null)
            BeginOfficialOAuthLogin();

        if (!ClaudeDedicatedProxyParser.TryParse(OauthDedicatedProxyInput, out var parsedDedicated, out var proxyErr))
        {
            OauthStatusOk = false;
            OauthStatusText = $"专属静态代理格式有误：{proxyErr}";
            return;
        }

        try
        {
            // 优先使用独立 Profile + 受控代理参数启动 Edge/Chrome，保证网页授权、换 Token 与 CLI 同出口 IP 且不串旧账号 Cookie
            string? chromiumExe = FindChromiumBrowserExecutable();
            string? chromiumProxyArg = ResolveChromiumProxyArgument(parsedDedicated);
            var svc = AppServices.ClaudeCodePlugin;

            if (!string.IsNullOrEmpty(chromiumExe) && !string.IsNullOrEmpty(chromiumProxyArg) && svc is not null && _pendingOAuthSession is not null)
            {
                string profileDir = Path.Combine(
                    svc.ToolDataDirectory,
                    "oauth-browser",
                    _pendingOAuthSession.State[..Math.Min(10, _pendingOAuthSession.State.Length)]);
                Directory.CreateDirectory(profileDir);

                string args = $"--user-data-dir=\"{profileDir}\" --proxy-server=\"{chromiumProxyArg}\" --proxy-bypass-list=\"localhost;127.0.0.1;[::1]\" --no-first-run --no-default-browser-check --new-window \"{OauthAuthorizeUrl}\"";
                Process.Start(new ProcessStartInfo
                {
                    FileName = chromiumExe,
                    Arguments = args,
                    UseShellExecute = false,
                });
                OauthStatusOk = true;
                OauthStatusText = $"已启动受控代理隔离浏览器（代理：{chromiumProxyArg} · 独立 Cookie 环境）。请完成授权后复制授权码（code#state）粘贴到下方。";
                return;
            }

            Process.Start(new ProcessStartInfo { FileName = OauthAuthorizeUrl, UseShellExecute = true });
            OauthStatusOk = false;
            OauthStatusText = "已打开系统默认浏览器（未启用隔离代理窗口）。请务必确认当前浏览器代理节点与本软件出口完全一致，避免授权与换令牌 IP 跨区跳变。";
        }
        catch (Exception ex)
        {
            OauthStatusOk = false;
            OauthStatusText = $"打开浏览器失败：{ex.Message}，请点击「复制链接」手动打开。";
        }
    }

    private static string? FindChromiumBrowserExecutable()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? ResolveChromiumProxyArgument(ParsedDedicatedProxy? dedicated)
    {
        // Chromium --proxy-server 不支持内联账密：本地混合监控桥本身免账密且能自动代理任意带账密上游，优先选用
        if (dedicated is not null && string.IsNullOrEmpty(dedicated.Username))
            return $"{dedicated.Scheme}://{dedicated.Host}:{dedicated.Port}";

        if (AppServices.Proxy?.State == Core.Proxy.Controller.ProxyState.Started
            && AppServices.Proxy.ActiveRelayPort is int relayPort and > 0)
        {
            return $"http://127.0.0.1:{relayPort}";
        }

        var up = AppServices.Config?.Proxy?.Upstream;
        if (up is not null && !string.IsNullOrWhiteSpace(up.Host) && up.Port is > 0 and <= 65535 && string.IsNullOrEmpty(up.Username))
        {
            string scheme = string.Equals(up.Type?.Trim(), "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(up.Type?.Trim(), "https", StringComparison.OrdinalIgnoreCase)
                ? "http"
                : "socks5";
            return $"{scheme}://{up.Host.Trim()}:{up.Port}";
        }

        return null;
    }

    [RelayCommand]
    private void CopyOAuthUrl()
    {
        if (_pendingOAuthSession is null)
            BeginOfficialOAuthLogin();
        try
        {
            Clipboard.SetText(OauthAuthorizeUrl);
            _toast?.Invoke("已复制 Anthropic OAuth 授权链接，可粘贴到任意浏览器中登录");
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"复制失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CompleteOfficialOAuthAsync()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || IsExchangingOAuth) return;
        if (_pendingOAuthSession is null)
        {
            OauthStatusText = "授权会话已过期，请重新点击「OAuth 授权」生成新链接。";
            OauthStatusOk = false;
            return;
        }
        if (string.IsNullOrWhiteSpace(OauthCodeInput))
        {
            OauthStatusText = "请先粘贴 Anthropic 页面返回的授权码（code#state）。";
            OauthStatusOk = false;
            return;
        }
        if (!ClaudeDedicatedProxyParser.TryParse(OauthDedicatedProxyInput, out _, out var proxyErr))
        {
            OauthStatusText = $"专属静态代理格式有误：{proxyErr}";
            OauthStatusOk = false;
            return;
        }

        IsExchangingOAuth = true;
        var outOpts = AppServices.GetClaudeOfficialOutboundProxyOptions(OauthDedicatedProxyInput);
        var routeDesc = outOpts.DescribeEffectiveRoute();
        OauthStatusText = $"正在经受控出站通道（{routeDesc.ShortLabel}）向 console.anthropic.com 换取 OAuth 令牌…";
        OauthStatusOk = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(OauthDedicatedProxyInput))
                AppServices.ApplyClaudeAccountUpstreamIfNeeded(OauthDedicatedProxyInput);

            var managedProxyUrl = AppServices.ResolveClaudeManagedProxyEnvUrl(OauthDedicatedProxyInput);
            var http = GoogleApiClientFactory.GetClient(outOpts);
            var result = await ClaudeCodeNetworkService
                .ExchangeOAuthCodeAsync(
                    _pendingOAuthSession,
                    OauthCodeInput,
                    svc,
                    http,
                    dedicatedProxyAddress: string.IsNullOrWhiteSpace(OauthDedicatedProxyInput) ? null : OauthDedicatedProxyInput.Trim(),
                    officialManagedProxyUrl: managedProxyUrl)
                .ConfigureAwait(true);

            OauthStatusOk = result.Success;
            OauthStatusText = result.Message;
            _toast?.Invoke(result.Message);

            if (result.Success)
            {
                _pendingOAuthSession = null;
                OauthCodeInput = "";
                OauthDedicatedProxyInput = "";
                ShowOAuthLoginPanel = false;
                var latest = svc.LoadSettings();
                RefreshCurrentAccountState();
                RebuildOfficialAccountsList(latest);
                RebuildProvidersList(latest);
            }
        }
        finally
        {
            IsExchangingOAuth = false;
        }
    }

    // ==================== API 中转站：拉取模型、连通性测试、导入与编辑 ====================

    [RelayCommand]
    private void OpenNewProviderForm()
    {
        if (ShowAddProviderForm && _editingProviderId is null)
        {
            ShowAddProviderForm = false;
            return;
        }
        _editingProviderId = null;
        ProviderFormTitle = "新增 API / 中转站配置档";
        ClearProviderFormFields();
        ShowAddProviderForm = true;
    }

    [RelayCommand]
    private void EditProvider(ClaudeProviderRowVm? row)
    {
        if (row is null) return;
        var p = row.Profile;
        _editingProviderId = p.Id;
        ProviderFormTitle = p.IsOfficialSubscription
            ? "配置官方订阅默认模型与上下文参数"
            : $"编辑配置档：{p.Name}";

        NewProviderName = p.Name;
        NewProviderBaseUrl = p.BaseUrl ?? "";
        NewProviderAuthToken = p.AuthToken ?? "";
        NewProviderPrimaryModel = p.PrimaryModel ?? "";
        NewProviderOpusModel = p.OpusModel ?? "";
        NewProviderSonnetModel = p.SonnetModel ?? "";
        NewProviderFastModel = p.FastModel ?? "";
        NewProviderSubagentModel = p.SubagentModel ?? "";
        SelectedContextMode = ContextModeOptions.FirstOrDefault(o => string.Equals(o.Value, p.ContextWindowMode, StringComparison.OrdinalIgnoreCase))
            ?? ContextModeOptions[0];
        NewProviderAutoCompactPct = p.AutoCompactPercent?.ToString() ?? "";
        NewProviderMaxOutputTokens = p.MaxOutputTokens?.ToString() ?? "";
        NewProviderMaxThinkingTokens = p.MaxThinkingTokens?.ToString() ?? "";
        NewProviderApiTimeoutMs = p.ApiTimeoutMs?.ToString() ?? "";
        NewProviderDisableTraffic = p.DisableNonessentialTraffic;
        NewProviderDisablePromptCaching = p.DisablePromptCaching;
        ProviderFormProbeText = "";
        ProviderFormProbeOk = false;
        ShowAddProviderForm = true;
    }

    [RelayCommand]
    private void ImportCurrentEnvProvider()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            var detected = svc.ReadActiveEnvAsProfile();
            if (detected is null)
            {
                _toast?.Invoke("当前 ~/.claude/settings.json 未配置第三方 Base URL / Token，或文件无法解析");
                return;
            }

            _editingProviderId = null;
            ProviderFormTitle = "导入本机当前中转站配置（确认后保存）";
            NewProviderName = detected.Name;
            NewProviderBaseUrl = detected.BaseUrl ?? "";
            NewProviderAuthToken = detected.AuthToken ?? "";
            NewProviderPrimaryModel = detected.PrimaryModel ?? "";
            NewProviderOpusModel = detected.OpusModel ?? "";
            NewProviderSonnetModel = detected.SonnetModel ?? "";
            NewProviderFastModel = detected.FastModel ?? "";
            NewProviderSubagentModel = detected.SubagentModel ?? "";
            SelectedContextMode = ContextModeOptions.FirstOrDefault(o => string.Equals(o.Value, detected.ContextWindowMode, StringComparison.OrdinalIgnoreCase))
                ?? ContextModeOptions[0];
            NewProviderAutoCompactPct = detected.AutoCompactPercent?.ToString() ?? "";
            NewProviderMaxOutputTokens = detected.MaxOutputTokens?.ToString() ?? "";
            NewProviderMaxThinkingTokens = detected.MaxThinkingTokens?.ToString() ?? "";
            NewProviderApiTimeoutMs = detected.ApiTimeoutMs?.ToString() ?? "";
            NewProviderDisableTraffic = detected.DisableNonessentialTraffic;
            NewProviderDisablePromptCaching = detected.DisablePromptCaching;
            ProviderFormProbeText = "已从 ~/.claude/settings.json 读取当前配置，可点击「获取模型列表」或直接保存。";
            ProviderFormProbeOk = true;
            ShowAddProviderForm = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 导入当前环境配置失败：{ex.Message}");
            _toast?.Invoke($"导入配置失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CancelProviderForm()
    {
        ShowAddProviderForm = false;
        _editingProviderId = null;
        ProviderFormProbeText = "";
    }

    [RelayCommand]
    private async Task FetchModelsForFormAsync()
    {
        if (IsFetchingModels) return;
        IsFetchingModels = true;
        ProviderFormProbeOk = false;
        ProviderFormProbeText = "正在向中转站拉取 /v1/models 模型列表…";
        try
        {
            var http = GoogleApiClientFactory.GetClient(AppServices.GetSelfProxyOptions());
            var res = await ClaudeCodeNetworkService
                .FetchModelsAsync(NewProviderBaseUrl, NewProviderAuthToken, http)
                .ConfigureAwait(true);

            ProviderFormProbeOk = res.Success;
            ProviderFormProbeText = res.Message;

            if (res.Success && res.Models.Count > 0)
            {
                FetchedModels.Clear();
                foreach (var m in res.Models)
                    FetchedModels.Add(m);

                // 智能预填未填写的 Opus / Sonnet / Haiku 槽位
                if (string.IsNullOrWhiteSpace(NewProviderOpusModel))
                    NewProviderOpusModel = res.Models.FirstOrDefault(m => m.Contains("opus", StringComparison.OrdinalIgnoreCase)) ?? "";
                if (string.IsNullOrWhiteSpace(NewProviderSonnetModel))
                    NewProviderSonnetModel = res.Models.FirstOrDefault(m => m.Contains("sonnet", StringComparison.OrdinalIgnoreCase)) ?? "";
                if (string.IsNullOrWhiteSpace(NewProviderFastModel))
                    NewProviderFastModel = res.Models.FirstOrDefault(m => m.Contains("haiku", StringComparison.OrdinalIgnoreCase)) ?? "";
                if (string.IsNullOrWhiteSpace(NewProviderPrimaryModel))
                    NewProviderPrimaryModel = NewProviderSonnetModel.Length > 0 ? NewProviderSonnetModel : res.Models[0];

                _toast?.Invoke($"已获取 {res.Models.Count} 个模型并填充到下拉菜单");
            }
        }
        finally
        {
            IsFetchingModels = false;
        }
    }

    [RelayCommand]
    private async Task TestFormProviderAsync()
    {
        if (IsTestingFormProvider) return;
        IsTestingFormProvider = true;
        ProviderFormProbeOk = false;
        ProviderFormProbeText = "正在测试中转站模型目录与 Messages 协议连通性…";
        try
        {
            var draft = BuildProfileFromForm(isOfficial: false);
            var http = GoogleApiClientFactory.GetClient(AppServices.GetSelfProxyOptions());
            var res = await ClaudeCodeNetworkService
                .TestProviderConnectivityAsync(draft, http)
                .ConfigureAwait(true);

            ProviderFormProbeOk = res.Success;
            ProviderFormProbeText = res.Summary;
            _toast?.Invoke(res.Summary);
        }
        finally
        {
            IsTestingFormProvider = false;
        }
    }

    [RelayCommand]
    private async Task TestProviderRowAsync(ClaudeProviderRowVm? row)
    {
        if (row is null || row.IsTesting) return;
        row.IsTesting = true;
        row.TestSucceeded = false;
        row.TestStatusText = "正在测试连通性…";
        try
        {
            var http = GoogleApiClientFactory.GetClient(AppServices.GetSelfProxyOptions());
            var res = await ClaudeCodeNetworkService
                .TestProviderConnectivityAsync(row.Profile, http)
                .ConfigureAwait(true);

            row.TestSucceeded = res.Success;
            row.TestStatusText = res.Summary;
            _toast?.Invoke($"{row.Name}：{res.Summary}");
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    private void SaveNewProvider()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            var cfg = svc.LoadSettings();

            bool editingOfficial = _editingProviderId is not null
                && cfg.Providers.Any(p => string.Equals(p.Id, _editingProviderId, StringComparison.OrdinalIgnoreCase) && p.IsOfficialSubscription);

            var name = (NewProviderName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                _toast?.Invoke("请填写配置档名称");
                return;
            }
            if (!editingOfficial && string.IsNullOrWhiteSpace(NewProviderBaseUrl) && string.IsNullOrWhiteSpace(NewProviderAuthToken))
            {
                _toast?.Invoke("请至少填写 Base URL 或 Auth Token");
                return;
            }

            var profile = BuildProfileFromForm(isOfficial: editingOfficial);
            if (_editingProviderId is not null)
            {
                profile.Id = _editingProviderId;
                int idx = cfg.Providers.FindIndex(p => string.Equals(p.Id, _editingProviderId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) cfg.Providers[idx] = profile;
                else cfg.Providers.Add(profile);
            }
            else
            {
                cfg.Providers.Add(profile);
            }

            svc.SaveSettings(cfg, syncStatusLine: false);

            // 若保存的是当前正在使用的配置档，立即同步写入 ~/.claude/settings.json
            var currentState = svc.InspectCurrentAccountState();
            if (svc.IsProfileActuallyActive(profile, currentState))
            {
                var activeAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                    string.Equals(a.Id, cfg.ActiveOfficialAccountId, StringComparison.OrdinalIgnoreCase));
                var managedProxyUrl = profile.IsOfficialSubscription
                    ? AppServices.ResolveClaudeManagedProxyEnvUrl(activeAcc?.DedicatedProxyAddress)
                    : null;
                svc.ApplyProviderProfile(profile, managedProxyUrl);
            }

            RefreshCurrentAccountState();
            RebuildProvidersList(svc.LoadSettings());
            ShowAddProviderForm = false;
            _editingProviderId = null;
            _toast?.Invoke($"已保存 Claude Code 配置档「{profile.Name}」");
        }
        catch (Exception ex)
        {
            AppLog.Error($"[claude-code] 保存配置档失败：{ex.Message}", ex);
            _toast?.Invoke($"保存配置档失败：{ex.Message}");
        }
    }

    private ClaudeProviderProfile BuildProfileFromForm(bool isOfficial)
    {
        static int? TryParseInt(string? raw) => int.TryParse(raw?.Trim(), out var v) ? v : null;
        static string? Clean(string? raw) => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

        return new ClaudeProviderProfile
        {
            Id = _editingProviderId ?? ("prov-" + Guid.NewGuid().ToString("N")[..8]),
            Name = (NewProviderName ?? "").Trim(),
            IsOfficialSubscription = isOfficial,
            BaseUrl = isOfficial ? null : Clean(NewProviderBaseUrl),
            AuthToken = isOfficial ? null : Clean(NewProviderAuthToken),
            PrimaryModel = Clean(NewProviderPrimaryModel),
            OpusModel = Clean(NewProviderOpusModel),
            SonnetModel = Clean(NewProviderSonnetModel),
            FastModel = Clean(NewProviderFastModel),
            SubagentModel = Clean(NewProviderSubagentModel),
            ContextWindowMode = SelectedContextMode?.Value ?? "default",
            AutoCompactPercent = TryParseInt(NewProviderAutoCompactPct),
            MaxOutputTokens = TryParseInt(NewProviderMaxOutputTokens),
            MaxThinkingTokens = TryParseInt(NewProviderMaxThinkingTokens),
            ApiTimeoutMs = TryParseInt(NewProviderApiTimeoutMs),
            DisableNonessentialTraffic = NewProviderDisableTraffic,
            DisablePromptCaching = NewProviderDisablePromptCaching,
        };
    }

    private void ClearProviderFormFields()
    {
        NewProviderName = "";
        NewProviderBaseUrl = "";
        NewProviderAuthToken = "";
        NewProviderPrimaryModel = "";
        NewProviderOpusModel = "";
        NewProviderSonnetModel = "";
        NewProviderFastModel = "";
        NewProviderSubagentModel = "";
        SelectedContextMode = ContextModeOptions[0];
        NewProviderAutoCompactPct = "";
        NewProviderMaxOutputTokens = "";
        NewProviderMaxThinkingTokens = "";
        NewProviderApiTimeoutMs = "";
        NewProviderDisableTraffic = false;
        NewProviderDisablePromptCaching = false;
        ProviderFormProbeText = "";
        ProviderFormProbeOk = false;
    }

    [RelayCommand]
    private void ActivateProvider(ClaudeProviderRowVm? row)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || row is null) return;
        string? managedProxyUrl = null;
        if (row.Profile.IsOfficialSubscription)
        {
            var cfg = svc.LoadSettings();
            var activeAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.Id, cfg.ActiveOfficialAccountId, StringComparison.OrdinalIgnoreCase));
            managedProxyUrl = AppServices.ResolveClaudeManagedProxyEnvUrl(activeAcc?.DedicatedProxyAddress);
        }
        var (ok, msg) = svc.ApplyProviderProfile(row.Profile, managedProxyUrl);
        _toast?.Invoke(msg);
        if (ok)
        {
            RefreshCurrentAccountState();
            RebuildProvidersList(svc.LoadSettings());
        }
    }

    [RelayCommand]
    private void DeleteProvider(ClaudeProviderRowVm? row)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || row is null || row.IsOfficial) return;

        var cfg = svc.LoadSettings();
        cfg.Providers.RemoveAll(p => string.Equals(p.Id, row.Id, StringComparison.OrdinalIgnoreCase));
        if (string.Equals(cfg.ActiveProviderId, row.Id, StringComparison.OrdinalIgnoreCase))
            cfg.ActiveProviderId = "official";
        svc.SaveSettings(cfg, syncStatusLine: false);
        RebuildProvidersList(cfg);
        _toast?.Invoke($"已删除配置档「{row.Name}」");
    }

    // ==================== 官方账号快照与 CLI 辅助 ====================

    [RelayCommand]
    public void RefreshAccountState()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            RefreshCurrentAccountState();
            var cfg = svc.LoadSettings();
            RebuildProvidersList(cfg);
            RebuildOfficialAccountsList(cfg);
            _toast?.Invoke("已刷新 Claude Code 本机登录态与配置");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 刷新账号状态失败：{ex.Message}");
            _toast?.Invoke($"刷新 Claude Code 状态失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void CaptureOfficialAccount()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        var (ok, msg, _) = svc.CaptureCurrentOfficialAccount(CaptureAccountLabel);
        _toast?.Invoke(msg);
        if (ok)
        {
            CaptureAccountLabel = "";
            var cfg = svc.LoadSettings();
            RefreshCurrentAccountState();
            RebuildOfficialAccountsList(cfg);
        }
    }

    [RelayCommand]
    private void SwitchOfficialAccount(ClaudeOfficialAccountRowVm? row)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || row is null) return;

        // 1. 若进程代理运行中，零内核空窗热切本地中转桥至该账号专属静态代理（或恢复全局上游）
        var (switchedUpstream, upstreamSummary) = AppServices.ApplyClaudeAccountUpstreamIfNeeded(row.Snapshot.DedicatedProxyAddress);

        // 2. 原子切换凭据 + 独立 64 位 userID 设备指纹 + statsig 遥测目录 + settings.json 托管代理锁定
        var managedProxyUrl = AppServices.ResolveClaudeManagedProxyEnvUrl(row.Snapshot.DedicatedProxyAddress);
        var (ok, msg) = svc.SwitchOfficialAccount(row.Id, managedProxyUrl);
        if (ok && switchedUpstream)
            msg += $" · 代理已热切至 {upstreamSummary}";

        _toast?.Invoke(msg);
        if (ok)
        {
            var cfg = svc.LoadSettings();
            RefreshCurrentAccountState();
            RebuildOfficialAccountsList(cfg);
            RebuildProvidersList(cfg);
        }
    }

    [RelayCommand]
    private void RegenerateAccountFingerprint(ClaudeOfficialAccountRowVm? row)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || row is null) return;
        var (ok, msg, _) = svc.RegenerateAccountFingerprint(row.Id);
        _toast?.Invoke(msg);
        if (ok)
        {
            var cfg = svc.LoadSettings();
            RefreshCurrentAccountState();
            RebuildOfficialAccountsList(cfg);
        }
    }

    [RelayCommand]
    private void BeginEditAccountProxy(ClaudeOfficialAccountRowVm? row)
    {
        if (row is null) return;
        EditingAccountProxyId = row.Id;
        EditingAccountProxyLabel = row.Label;
        EditingAccountProxyAddress = row.Snapshot.DedicatedProxyAddress ?? "";
        ShowAccountProxyEditor = true;
    }

    [RelayCommand]
    private void CancelAccountProxy()
    {
        ShowAccountProxyEditor = false;
        EditingAccountProxyId = "";
        EditingAccountProxyLabel = "";
        EditingAccountProxyAddress = "";
    }

    [RelayCommand]
    private void SaveAccountProxy()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || string.IsNullOrWhiteSpace(EditingAccountProxyId)) return;

        var (ok, msg) = svc.UpdateAccountDedicatedProxy(EditingAccountProxyId, EditingAccountProxyAddress);
        _toast?.Invoke(msg);
        if (!ok) return;

        var cfg = svc.LoadSettings();
        // 若正在编辑的是当前激活账号，立即热切进程代理并同步 settings.json 托管代理出口
        if (string.Equals(cfg.ActiveOfficialAccountId, EditingAccountProxyId, StringComparison.OrdinalIgnoreCase))
        {
            var updatedAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.Id, EditingAccountProxyId, StringComparison.OrdinalIgnoreCase));
            AppServices.ApplyClaudeAccountUpstreamIfNeeded(updatedAcc?.DedicatedProxyAddress);
            var managedUrl = AppServices.ResolveClaudeManagedProxyEnvUrl(updatedAcc?.DedicatedProxyAddress);
            svc.SyncOfficialProxyEnv(managedUrl);
        }

        RebuildOfficialAccountsList(cfg);
        CancelAccountProxy();
    }

    [RelayCommand]
    private void DeleteOfficialAccount(ClaudeOfficialAccountRowVm? row)
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || row is null) return;
        var (ok, msg) = svc.DeleteOfficialAccount(row.Id);
        _toast?.Invoke(msg);
        if (ok)
            RebuildOfficialAccountsList(svc.LoadSettings());
    }

    [RelayCommand]
    private async Task LaunchClaudeCliLoginAsync()
    {
        var disc = await Task.Run(() => ClientDiscoveryService.DiscoverClaudeCli(AppServices.Config?.Proxy?.Targets?.ClaudeCliPath));
        if (!disc.IsFound || string.IsNullOrWhiteSpace(disc.PrimaryPath))
        {
            _toast?.Invoke("未检测到本机 Claude Code CLI，请先在「进程代理」页确认路径或安装 Claude Code");
            return;
        }

        await ClientLauncherService.LaunchClientAsync(
            displayName: "Claude Code CLI (官方登录)",
            exePath: disc.PrimaryPath,
            isCli: true,
            requireProxyGuard: true,
            startProxyAsync: _startProxyAsync ?? (() => Task.CompletedTask),
            toast: msg => _toast?.Invoke(msg));
    }

    public void RefreshCurrentAccountState()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            var info = svc.InspectCurrentAccountState();
            CurrentAccountMode = info.ModeDisplay;
            CurrentAccountIdentity = info.PrimaryIdentity;
            CurrentAccountDetail = info.DetailSummary;
            CurrentAccountStatusKind = info.StatusKind;
            HasOfficialCredentials = info.HasOfficialCredentials;
            IsCurrentlyThirdPartyMode = info.IsThirdPartyApiMode;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 读取本地账号状态异常：{ex.Message}");
            CurrentAccountMode = "读取异常";
            CurrentAccountIdentity = "读取本地 Claude Code 配置失败";
            CurrentAccountDetail = ex.Message;
            CurrentAccountStatusKind = "warning";
            HasOfficialCredentials = false;
            IsCurrentlyThirdPartyMode = false;
        }
    }

    // ==================== 实时遥测 & 本地会话统计 ====================

    [RelayCommand]
    public void RefreshLiveTelemetry()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            var snap = svc.ReadLiveTelemetry();
            if (snap is null)
            {
                HasLiveTelemetry = false;
                return;
            }

            HasLiveTelemetry = true;
            LiveModelText = snap.ModelDisplayName ?? snap.ModelId ?? "Claude";
            LiveObservedAtText = $"最近同步：{snap.ObservedAt.ToLocalTime():HH:mm:ss}";
            LiveContextPercent = Math.Clamp(snap.ContextUsedPercentage ?? 0, 0, 100);
            LiveContextText = snap.ContextUsedPercentage.HasValue ? $"{snap.ContextUsedPercentage.Value:0.#}%" : "—";

            LiveSpeedText = snap.TokensPerSecond is > 0
                ? (snap.PeakTokensPerSecond is > 0
                    ? $"{snap.TokensPerSecond.Value:0.0} tok/s（峰值 {snap.PeakTokensPerSecond.Value:0.0}）"
                    : $"{snap.TokensPerSecond.Value:0.0} tok/s")
                : "等待输出采样";

            if (snap.FiveHourRemainingPercentage.HasValue)
            {
                HasLiveFiveHourQuota = true;
                LiveFiveHourRemaining = snap.FiveHourRemainingPercentage.Value;
                var cd = ClaudeCodePluginService.FormatResetCountdown(snap.FiveHourResetsAtUnix);
                LiveFiveHourText = string.IsNullOrEmpty(cd)
                    ? $"剩余 {LiveFiveHourRemaining:0.#}%"
                    : $"剩余 {LiveFiveHourRemaining:0.#}% · {cd} 后重置";
            }
            else
            {
                HasLiveFiveHourQuota = false;
                LiveFiveHourRemaining = 0;
                LiveFiveHourText = "当前为 API Key 模式或尚未收到 5H 配额";
            }

            if (snap.SevenDayRemainingPercentage.HasValue)
            {
                HasLiveSevenDayQuota = true;
                LiveSevenDayRemaining = snap.SevenDayRemainingPercentage.Value;
                var cd = ClaudeCodePluginService.FormatResetCountdown(snap.SevenDayResetsAtUnix);
                LiveSevenDayText = string.IsNullOrEmpty(cd)
                    ? $"剩余 {LiveSevenDayRemaining:0.#}%"
                    : $"剩余 {LiveSevenDayRemaining:0.#}% · {cd} 后重置";
            }
            else
            {
                HasLiveSevenDayQuota = false;
                LiveSevenDayRemaining = 0;
                LiveSevenDayText = "尚未收到 7 天周配额";
            }

            LiveCostText = snap.SessionCostUsd.HasValue ? $"${snap.SessionCostUsd.Value:0.0000}" : "—";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 读取实时遥测异常：{ex.Message}");
            HasLiveTelemetry = false;
        }
    }

    [RelayCommand]
    public async Task RefreshRecentSessionsAsync()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            int days = AppServices.Config?.General?.EffectiveDataRetentionDays ?? 30;
            var records = await Task.Run(() => svc.ReadRecentSessions(days, limit: 30)).ConfigureAwait(true);
            if (Volatile.Read(ref _disposed) != 0) return;

            RecentSessions.Clear();
            double totalCost = 0;
            long totalOut = 0;
            foreach (var r in records)
            {
                totalCost += r.EstimatedCostUsd ?? 0;
                totalOut += r.OutputTokens;
                RecentSessions.Add(new ClaudeSessionRowVm
                {
                    Title = r.Title,
                    ProjectName = r.ProjectName,
                    Model = r.PrimaryModel,
                    TurnsText = $"{r.AssistantTurns} 轮",
                    TokensText = $"入 {FormatK(r.InputTokens + r.CacheReadTokens)} · 出 {FormatK(r.OutputTokens)}",
                    SpeedText = r.AverageTokensPerSec.HasValue ? $"{r.AverageTokensPerSec.Value:0.0} tok/s" : "—",
                    CostText = r.EstimatedCostUsd.HasValue ? $"${r.EstimatedCostUsd.Value:0.000}" : "—",
                    TimeText = r.LastActiveAt.ToLocalTime().ToString("MM-dd HH:mm"),
                });
            }

            HasRecentSessions = RecentSessions.Count > 0;
            SessionSummaryText = HasRecentSessions
                ? $"近 {days} 天共 {RecentSessions.Count} 个本地会话 · 累计输出 {FormatK(totalOut)} tokens · 参考费用 ≈ ${totalCost:0.00}"
                : "尚未扫描到 ~/.claude/projects 下的本地会话记录";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 扫描本地会话记录异常：{ex.Message}");
            HasRecentSessions = false;
            SessionSummaryText = $"读取本地会话记录失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenClaudeSettingsFolder()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            Directory.CreateDirectory(svc.ClaudeUserDirectory);
            Process.Start(new ProcessStartInfo { FileName = svc.ClaudeUserDirectory, UseShellExecute = true });
        }
        catch (Exception ex) { _toast?.Invoke($"打开 ~/.claude 目录失败：{ex.Message}"); }
    }

    [RelayCommand]
    private void OpenPluginDataFolder()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null) return;
        try
        {
            Directory.CreateDirectory(svc.ToolDataDirectory);
            Process.Start(new ProcessStartInfo { FileName = svc.ToolDataDirectory, UseShellExecute = true });
        }
        catch (Exception ex) { _toast?.Invoke($"打开插件目录失败：{ex.Message}"); }
    }

    private void RebuildProvidersList(ClaudeCodeEnhancementSettings cfg)
    {
        var svc = AppServices.ClaudeCodePlugin;
        var currentInfo = svc?.InspectCurrentAccountState();
        Providers.Clear();
        foreach (var p in cfg.Providers)
        {
            bool isActive = svc is not null && currentInfo is not null
                ? svc.IsProfileActuallyActive(p, currentInfo)
                : string.Equals(p.Id, cfg.ActiveProviderId, StringComparison.OrdinalIgnoreCase);

            Providers.Add(new ClaudeProviderRowVm
            {
                Profile = p,
                IsActive = isActive,
            });
        }
    }

    private void RebuildOfficialAccountsList(ClaudeCodeEnhancementSettings cfg)
    {
        var svc = AppServices.ClaudeCodePlugin;
        var current = svc?.InspectCurrentAccountState();
        OfficialAccounts.Clear();
        foreach (var acc in cfg.OfficialAccounts)
        {
            bool activeByEmail = current is { IsThirdPartyApiMode: false }
                && !string.IsNullOrWhiteSpace(acc.Email)
                && string.Equals(acc.Email, current.OfficialEmail, StringComparison.OrdinalIgnoreCase);
            bool activeById = current is { IsThirdPartyApiMode: false }
                && string.Equals(acc.Id, cfg.ActiveOfficialAccountId, StringComparison.OrdinalIgnoreCase);

            OfficialAccounts.Add(new ClaudeOfficialAccountRowVm
            {
                Snapshot = acc,
                IsActive = activeByEmail || activeById,
            });
        }
        HasOfficialAccounts = OfficialAccounts.Count > 0;
    }

    private void StartTelemetryWatcher()
    {
        var svc = AppServices.ClaudeCodePlugin;
        if (svc is null || Application.Current is null || _telemetryWatcher is not null) return;
        if (!ToolPluginRegistry.IsInstalled(AppServices.Config, ToolPluginRegistry.ClaudeCodeId)) return;
        try
        {
            Directory.CreateDirectory(svc.ToolDataDirectory);
            _telemetryWatcher = new FileSystemWatcher(svc.ToolDataDirectory, "live-telemetry.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChange = (_, _) =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                Application.Current?.Dispatcher.BeginInvoke(RefreshLiveTelemetry);
            };
            _telemetryWatcher.Changed += onChange;
            _telemetryWatcher.Created += onChange;
            _telemetryWatcher.Renamed += (_, _) =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                Application.Current?.Dispatcher.BeginInvoke(RefreshLiveTelemetry);
            };
        }
        catch { /* ignore */ }
    }

    private static string FormatK(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.0}M" : n >= 1_000 ? $"{n / 1_000.0:0.0}K" : n.ToString();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _telemetryWatcher?.Dispose(); } catch { }
    }
}
