using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Switching;
using Core.Common.Discovery;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Enhancement;
using Core.Enhancement.Injection;
using Core.Enhancement.Settings;

namespace AntigravityManager.App.ViewModels;

/// <summary>一个可以开关的增强功能。</summary>
public partial class FeatureToggleVm(string key, string label, string description) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;
    public string Description { get; } = description;

    private bool _isOn;
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (SetProperty(ref _isOn, value)) Toggled?.Invoke(this);
        }
    }

    public event Action<FeatureToggleVm>? Toggled;
}

/// <summary>下拉框里的一项。主题里的下拉框样式直接显示选项的文本，所以 ToString 返回显示名。</summary>
public sealed record OptionVm(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// 「Antigravity 增强」页：连接状态、当前会话的实时统计、各功能的开关。
/// 设置与 Antigravity 内的设置页共用同一份（settings.json），两边改了都会同步。
/// </summary>
public partial class EnhancementViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<Task> _startProxyAsync;
    private readonly Action<string>? _toast;
    private readonly Action? _pluginsChangedHandler;
    private bool _suppressWrites;
    private int _tick;
    private bool _disposed;

    public ClaudeCodeViewModel ClaudeCode { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAntigravityTab))]
    [NotifyPropertyChangedFor(nameof(IsClaudeCodeTab))]
    private string _activeToolId = ToolPluginRegistry.AntigravityId;

    [ObservableProperty] private bool _isAntigravityInstalled = true;
    [ObservableProperty] private bool _isClaudeCodeInstalled = true;
    [ObservableProperty] private bool _hasAnyEnhancementPlugin = true;

    public bool IsAntigravityTab => IsAntigravityInstalled && string.Equals(ActiveToolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase);
    public bool IsClaudeCodeTab => IsClaudeCodeInstalled && string.Equals(ActiveToolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase);

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private string _statusTitle = "增强未启动";
    [ObservableProperty] private string _statusDetail = "";
    [ObservableProperty] private string _statusKind = "muted";   // success | warning | error | info | muted
    [ObservableProperty] private string _scriptVersion = InjectionBundle.Version;
    [ObservableProperty] private string _clientVersion = "";
    [ObservableProperty] private bool _clientRunning;
    [ObservableProperty] private bool _showRestartButton;
    [ObservableProperty] private bool _isRestarting;
    [ObservableProperty] private bool _hasCurrentSession;
    [ObservableProperty] private string _sessionModel = "";
    [ObservableProperty] private double _sessionContextPercent;
    [ObservableProperty] private string _sessionContextText = "";
    [ObservableProperty] private string _sessionSpeed = "";
    [ObservableProperty] private string _sessionTiming = "";
    [ObservableProperty] private string _sessionPhase = "";
    [ObservableProperty] private string _sessionProgress = "";
    [ObservableProperty] private string _sessionCost = "";
    [ObservableProperty] private bool _isCheckingUpstream;
    [ObservableProperty] private bool _isSyncingUpstream;
    [ObservableProperty] private string _upstreamUpdateText = "尚未检查";
    [ObservableProperty] private bool _hasScriptOverrides;
    [ObservableProperty] private string _scriptSourceSummary = $"当前：内置脚本 v{InjectionBundle.Version}";

    public ObservableCollection<FeatureToggleVm> Features { get; } = [];
    public IReadOnlyList<OptionVm> Languages { get; } =
        [new("zh-CN", "简体中文"), new("zh-TW", "繁體中文"), new("en", "English")];
    public IReadOnlyList<OptionVm> PricingModes { get; } =
        [new("standard", "正式标准价"), new("promo", "含限时优惠价")];
    public IReadOnlyList<OptionVm> HaloWindows { get; } =
        [new("auto", "自动（取较低者）"), new("weekly", "周额度"), new("5h", "5 小时额度")];
    public IReadOnlyList<OptionVm> BeamPalettes { get; } =
        [new("gemini", "Gemini"), new("aurora", "极光"), new("colorful", "缤纷"), new("neon", "霓虹"), new("accent", "主题色"), new("quota", "随额度变化")];
    public IReadOnlyList<OptionVm> ContextLimits { get; } =
        [new("0", "自动（跟随模型）"), new("256000", "256K"), new("500000", "500K"), new("1000000", "1M")];
    public IReadOnlyList<OptionVm> SidebarProjectLimits { get; } =
        [new("0", "默认 (6 条)"), new("1", "1 条"), new("2", "2 条"), new("3", "3 条"), new("4", "4 条"), new("5", "5 条"), new("10", "10 条"), new("-1", "全部展开")];
    public IReadOnlyList<OptionVm> OverviewRanges { get; } =
        [new("weeklyQuota", "本周额度周期"), new("today", "今天"), new("24h", "最近 24 小时"), new("yesterday", "昨天"), new("week", "本周"), new("month", "本月"), new("30d", "最近 30 天"), new("all", "全部")];
    public IReadOnlyList<OptionVm> BubblePresets { get; } =
        [new("accent", "主题色"), new("slate", "石板灰"), new("ocean", "海蓝"), new("sage", "鼠尾草绿"), new("sand", "沙色"), new("plum", "梅紫"), new("custom", "自定义")];

    [ObservableProperty] private OptionVm? _selectedLanguage;
    [ObservableProperty] private OptionVm? _selectedPricingMode;
    [ObservableProperty] private OptionVm? _selectedHaloWindow;
    [ObservableProperty] private OptionVm? _selectedBeamPalette;
    [ObservableProperty] private OptionVm? _selectedContextLimit;
    [ObservableProperty] private OptionVm? _selectedSidebarProjectLimit;
    [ObservableProperty] private OptionVm? _selectedOverviewRange;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomBubblePreset))]
    private OptionVm? _selectedBubblePreset;
    [ObservableProperty] private string _bubbleColor = "#2F75C3";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BubbleStrengthText))]
    private int _bubbleStrength = 20;

    public bool IsCustomBubblePreset => string.Equals(SelectedBubblePreset?.Value, "custom", StringComparison.Ordinal);
    public string BubbleStrengthText => $"{BubbleStrength}%";

    // 下拉框变化 → 写入对应设置（值与存储相同或正在回填时不写）
    partial void OnSelectedLanguageChanged(OptionVm? value) => ApplyString("language", value, static s => s.Language);
    partial void OnSelectedPricingModeChanged(OptionVm? value) => ApplyString("pricingMode", value, static s => s.PricingMode);
    partial void OnSelectedHaloWindowChanged(OptionVm? value) => ApplyString("composerQuotaHaloWindow", value, static s => s.ComposerQuotaHaloWindow);
    partial void OnSelectedBeamPaletteChanged(OptionVm? value) => ApplyString("composerWorkingBeamPalette", value, static s => s.ComposerWorkingBeamPalette);
    partial void OnSelectedOverviewRangeChanged(OptionVm? value) => ApplyString("overviewRange", value, static s => s.OverviewRange);
    partial void OnSelectedBubblePresetChanged(OptionVm? value) => ApplyString("userBubblePreset", value, static s => s.UserBubblePreset);

    partial void OnSelectedContextLimitChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null || AppServices.EnhancementSettings is null) return;
        if (int.TryParse(value.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int limit)
            && limit != AppServices.EnhancementSettings.Get().ContextLimit)
        {
            _ = SetAsync("contextLimit", JsonValue.Create(limit));
        }
    }

    partial void OnSelectedSidebarProjectLimitChanged(OptionVm? value)
    {
        if (_suppressWrites || value is null || AppServices.EnhancementSettings is null) return;
        if (int.TryParse(value.Value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int limit)
            && limit != AppServices.EnhancementSettings.Get().SidebarProjectLimit)
        {
            _ = SetAsync("sidebarProjectLimit", JsonValue.Create(limit));
        }
    }

    partial void OnClientRunningChanged(bool value)
    {
        if (!_disposed) RefreshStatus();
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressWrites) return;
        _ = SetAsync("enabled", JsonValue.Create(value));
    }

    partial void OnBubbleColorChanged(string value)
    {
        if (_suppressWrites || !IsHexColor(value)) return;
        _ = SetAsync("userBubbleColor", JsonValue.Create(value));
    }

    partial void OnBubbleStrengthChanged(int value)
    {
        if (_suppressWrites) return;
        _ = SetAsync("userBubbleStrength", JsonValue.Create(value));
    }

    public EnhancementViewModel(Func<Task> startProxyAsync, Action<string>? toast = null)
    {
        _startProxyAsync = startProxyAsync;
        _toast = toast;
        ClaudeCode = new ClaudeCodeViewModel(toast, startProxyAsync);
        Features.Add(new FeatureToggleVm("speedStats", "实时输出速度（tok/s）", "输入框底栏以 400ms 高频实时显示每秒词元输出量，生成结束后回落精确值"));
        Features.Add(new FeatureToggleVm("overviewQuota", "Gemini 限额进度条", "在输入框底栏直接显示 Gemini 5H 与周限额进度条（悬停看重置倒计时，点击立即刷新）"));
        Features.Add(new FeatureToggleVm("composerWorkingBeam", "工作时 360° 流光边框", "模型生成期间在输入框完整外边框呈现 360° 流动光效"));
        Features.Add(new FeatureToggleVm("contextRing", "上下文占用圆环", "在输入框底栏显示当前上下文窗口占用百分比"));
        foreach (var feature in Features) feature.Toggled += OnFeatureToggled;

        AppServices.EnhancementSettingsChanged += OnSettingsChanged;
        AppServices.EnhancementStatusChanged += OnHostStatusChanged;
        _pluginsChangedHandler = () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) SyncInstalledEnhancementPlugins();
        });
        AppServices.PluginsChanged += _pluginsChangedHandler;
        SyncInstalledEnhancementPlugins();

        try
        {
            ReloadFromSettings();
            RefreshStatus();
            RefreshScriptOverrideInfo();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[enhancement] 初始化增强视图状态异常：{ex.Message}");
        }

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => Tick(), Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher);
        _timer.Start();

        // 真实运行环境（非单元测试隔离端口文件）下立即探测一次客户端进程状态，消除打开增强页前 10 秒看不到「重启以启用」按钮的盲区
        if (AppServices.EnhancementPortFileOverride is null
            && AppServices.EnhancementStatus.State == EnhancementConnectionState.MissingDebugPort)
        {
            _ = RefreshClientRunningAsync();
        }
    }

    [RelayCommand]
    public void SelectEnhancementTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return;
        ActiveToolId = toolId.Trim().ToLowerInvariant();
        if (IsClaudeCodeTab)
        {
            ClaudeCode.EnsureActivated();
            ClaudeCode.RefreshLiveTelemetry();
            _ = ClaudeCode.RefreshRecentSessionsAsync();
        }
    }

    public void SyncInstalledEnhancementPlugins()
    {
        IsAntigravityInstalled = ToolPluginRegistry.IsInstalled(AppServices.Config, ToolPluginRegistry.AntigravityId);
        IsClaudeCodeInstalled = ToolPluginRegistry.IsInstalled(AppServices.Config, ToolPluginRegistry.ClaudeCodeId);
        HasAnyEnhancementPlugin = IsAntigravityInstalled || IsClaudeCodeInstalled;

        if (string.Equals(ActiveToolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase) && !IsAntigravityInstalled && IsClaudeCodeInstalled)
            ActiveToolId = ToolPluginRegistry.ClaudeCodeId;
        else if (string.Equals(ActiveToolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase) && !IsClaudeCodeInstalled && IsAntigravityInstalled)
            ActiveToolId = ToolPluginRegistry.AntigravityId;

        OnPropertyChanged(nameof(IsAntigravityTab));
        OnPropertyChanged(nameof(IsClaudeCodeTab));

        if (!IsClaudeCodeInstalled)
            ClaudeCode.Deactivate();
        else if (IsClaudeCodeTab)
            ClaudeCode.EnsureActivated();
    }

    private void OnSettingsChanged(EnhancementSettings settings) => _ = Application.Current?.Dispatcher.InvokeAsync(() =>
    {
        if (!_disposed) ReloadFromSettings();
    });

    private void OnHostStatusChanged(EnhancementStatus status) => _ = Application.Current?.Dispatcher.InvokeAsync(() =>
    {
        if (_disposed) return;
        RefreshStatus();
        if (AppServices.EnhancementPortFileOverride is null
            && status.State == EnhancementConnectionState.MissingDebugPort)
        {
            _ = RefreshClientRunningAsync();
        }
    });

    private void Tick()
    {
        if (_disposed) return;
        _tick++;
        RefreshStatus();
        if (_tick % 5 == 0) _ = RefreshClientRunningAsync();
    }

    public Task RefreshClientRunningNowAsync() => RefreshClientRunningAsync();

    private async Task RefreshClientRunningAsync()
    {
        bool running;
        try { running = await Task.Run(() => ProcessKiller.Detect().ClassicRunning); }
        catch (Exception ex) { AppLog.Debug($"[enhancement] 检测客户端进程失败：{ex.Message}"); return; }
        if (_disposed) return;
        ClientRunning = running;
    }

    private void RefreshStatus()
    {
        EnhancementStatus status = AppServices.EnhancementStatus;
        ScriptVersion = status.ScriptVersion;
        ClientVersion = status.ClientVersion;
        ShowRestartButton = false;
        if (AppServices.EnhancementSettings is null || AppServices.EnhancementRpc is null)
        {
            // 增强功能没能初始化（多半是数据目录写不进去）：如实说明，不影响账号与进程代理
            StatusTitle = "增强功能没有初始化成功";
            StatusDetail = "重启本软件后仍然如此的话，请到「运行日志」里查看原因。账号管理与进程代理不受影响。";
            StatusKind = "error";
            return;
        }
        switch (status.State)
        {
            case EnhancementConnectionState.Connected:
                StatusTitle = $"已连接 {status.ConnectedWindows} 个窗口";
                StatusDetail = string.IsNullOrEmpty(status.ClientVersion)
                    ? "脚本已注入，正在读取客户端版本…"
                    : $"Antigravity {status.ClientVersion} · 脚本 v{status.ScriptVersion} · 脚本与页面双向通信正常";
                StatusKind = "success";
                break;
            case EnhancementConnectionState.Incompatible:
                StatusTitle = "与当前 Antigravity 不兼容";
                StatusDetail = string.IsNullOrEmpty(status.CompatibilityError)
                    ? "脚本没能绑定到客户端的内部对象。"
                    : $"{status.CompatibilityError}\n客户端升级后需要重新适配注入脚本，见「维护说明」。";
                StatusKind = "error";
                break;
            case EnhancementConnectionState.MissingDebugPort:
                StatusTitle = "等待 Antigravity";
                if (ClientRunning)
                {
                    StatusDetail = "Antigravity 正在运行，但未开启调试端口（常见于客户端自动更新重启或从外部图标打开）。点「重启以启用」即可重新挂载增强（进行中的对话会中断）。";
                    ShowRestartButton = true;
                }
                else
                {
                    StatusDetail = "请从本软件启动 Antigravity（左侧边栏或仪表盘的启动按钮），启动后脚本会自动注入。";
                }
                StatusKind = "warning";
                break;
            case EnhancementConnectionState.WaitingForClient:
                StatusTitle = "调试接口已就绪";
                StatusDetail = "正在等待 Antigravity 的主窗口加载完成…";
                StatusKind = "info";
                break;
            default:
                StatusTitle = "增强已关闭";
                StatusDetail = "打开总开关后，从本软件启动 Antigravity 即可生效。";
                StatusKind = "muted";
                break;
        }
        RefreshSession();
    }

    private void RefreshSession()
    {
        JsonObject? state = AppServices.EnhancementRpc?.LastState;
        if (state is null || !System.Text.RegularExpressions.Regex.IsMatch(Text(state, "conversationId"), "^[a-zA-Z0-9]"))
        {
            HasCurrentSession = false;
            return;
        }

        HasCurrentSession = true;
        SessionModel = Text(state, "modelName");
        double used = Number(state["contextWindow"]?["usedTokens"]) ?? 0;
        double? max = Number(state["contextWindow"]?["maxTokens"]);
        double percent = Number(state["contextWindow"]?["usedPercent"]) ?? 0;
        SessionContextPercent = Math.Clamp(percent, 0, 100);
        SessionContextText = max is { } limit
            ? $"{Compact(used)} / {Compact(limit)} tokens（{percent:0.#}%）"
            : $"{Compact(used)} tokens（上限未知）";
        JsonObject? telemetry = state["telemetry"] as JsonObject;
        double? tps = Number(telemetry?["tps"]);
        double? ttft = Number(telemetry?["avgTtftMs"]);
        SessionSpeed = tps is { } speed
            ? $"{speed:0.0} tok/s · 峰值 {Number(telemetry?["peakTps"]) ?? speed:0.0} · 缓存命中 {Number(telemetry?["cacheHitPercent"]) ?? 0:0.#}%"
            : "暂无速度数据";
        SessionTiming = ttft is { } firstToken
            ? $"首字 {firstToken / 1000:0.00} s · 模型 {Compact(Number(telemetry?["modelTimeMs"]) ?? 0)} ms · 工具 {Compact(Number(telemetry?["toolTimeMs"]) ?? 0)} ms"
            : "暂无计时数据";
        JsonObject? progress = state["progress"] as JsonObject;
        string phase = Text(progress, "phase");
        string statusText = Text(progress, "status");
        string phaseDetail = Text(progress, "phaseDetail");
        SessionPhase = phase.Length == 0
            ? (statusText == "running" ? "运行中" : statusText == "error" ? "出错" : statusText == "canceling" ? "正在取消" : "空闲")
            : PhaseLabel(phase) + (phaseDetail.Length > 0 ? $" · {phaseDetail}" : "");
        double total = Number(progress?["total"]) ?? 0;
        SessionProgress = total > 0
            ? $"任务清单 {Number(progress?["completed"]) ?? 0:0} / {total:0} 已完成"
            : $"{Number(telemetry?["turnCount"]) ?? 0:0} 轮对话 · {Number(telemetry?["requestCount"]) ?? 0:0} 次请求";
        double? cost = Number(state["costUsd"]);
        SessionCost = cost is { } dollars && dollars > 0 ? $"本会话参考费用 ≈ ${dollars:0.0000}" : "本会话暂无参考费用";
    }

    private static string PhaseLabel(string phase) => phase switch
    {
        "thinking" => "思考中",
        "streaming" => "生成中",
        "tool" => "调用工具",
        "waiting" => "等待确认",
        "retrying" => "重试中",
        "subagent" => "子智能体运行中",
        "background" => "后台任务中",
        _ => phase,
    };

    /// <summary>从设置存储回填界面（不触发写入）。</summary>
    public void ReloadFromSettings()
    {
        EnhancementSettings settings = AppServices.EnhancementSettings?.Get() ?? new EnhancementSettings();
        _suppressWrites = true;
        try
        {
            // 增强功能没能初始化时总开关显示为关闭：设置里的默认值虽然是开启，但这时打开也没有效果
            IsEnabled = AppServices.EnhancementSettings is not null && settings.Enabled;
            SelectedLanguage = Pick(Languages, settings.Language);
            SelectedPricingMode = Pick(PricingModes, settings.PricingMode);
            SelectedHaloWindow = Pick(HaloWindows, settings.ComposerQuotaHaloWindow);
            SelectedBeamPalette = Pick(BeamPalettes, settings.ComposerWorkingBeamPalette);
            SelectedContextLimit = Pick(ContextLimits, settings.ContextLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SelectedSidebarProjectLimit = Pick(SidebarProjectLimits, settings.SidebarProjectLimit.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SelectedOverviewRange = Pick(OverviewRanges, settings.OverviewRange);
            SelectedBubblePreset = Pick(BubblePresets, settings.UserBubblePreset);
            BubbleColor = settings.UserBubbleColor;
            BubbleStrength = settings.UserBubbleStrength;
            foreach (var feature in Features) feature.IsOn = ReadBool(settings, feature.Key);
        }
        finally
        {
            _suppressWrites = false;
        }
    }

    private static OptionVm Pick(IReadOnlyList<OptionVm> options, string value) =>
        options.FirstOrDefault(option => option.Value == value) ?? options[0];

    private static bool ReadBool(EnhancementSettings settings, string key) => key switch
    {
        "contextRing" => settings.ContextRing,
        "speedStats" => settings.SpeedStats,
        "timing" => settings.Timing,
        "progress" => settings.Progress,
        "subagentTelemetry" => settings.SubagentTelemetry,
        "responseBranch" => settings.ResponseBranch,
        "messageEdit" => settings.MessageEdit,
        "composerQuotaHalo" => settings.ComposerQuotaHalo,
        "composerWorkingBeam" => settings.ComposerWorkingBeam,
        "overviewQuota" => settings.OverviewQuota,
        "titlebarQuickPanel" => settings.TitlebarQuickPanel,
        "compact" => settings.Compact,
        "toolDetails" => settings.ToolDetails,
        "userBubbleTint" => settings.UserBubbleTint,
        "keepTurnOutline" => settings.KeepTurnOutline,
        "keepOverviewOpen" => settings.KeepOverviewOpen,
        "taskbarBadge" => settings.TaskbarBadge,
        "sshCommandPaste" => settings.SshCommandPaste,
        "fileContextMenu" => settings.FileContextMenu,
        "sessionSearch" => settings.SessionSearch,
        "stageUpdates" => settings.StageUpdates,
        "efficientIO" => settings.EfficientIO,
        _ => false,
    };

    private void OnFeatureToggled(FeatureToggleVm feature) => _ = SetAsync(feature.Key, JsonValue.Create(feature.IsOn));

    private void ApplyString(string key, OptionVm? option, Func<EnhancementSettings, string> current)
    {
        if (_suppressWrites || option is null || AppServices.EnhancementSettings is null || option.Value == current(AppServices.EnhancementSettings.Get())) return;
        _ = SetAsync(key, JsonValue.Create(option.Value));
    }

    private async Task SetAsync(string key, JsonNode value)
    {
        if (_suppressWrites) return;
        if (!await AppServices.SetEnhancementSettingAsync(key, value))
        {
            // 值不合法：回到存储里的值
            ReloadFromSettings();
        }
    }

    [RelayCommand]
    public async Task RestartClientAsync()
    {
        if (IsRestarting) return;
        var target = await Task.Run(() => ClientDiscoveryService.DiscoverDesktop(AppServices.Config?.Paths.ClassicExecutable));
        if (!target.IsFound || string.IsNullOrEmpty(target.PrimaryPath))
        {
            _toast?.Invoke("未找到 Antigravity Desktop，无法重启");
            return;
        }
        if (MessageBox.Show(
                "将关闭并重新启动 Antigravity（带调试端口），正在进行的对话或任务会被中断。\n\n继续吗？",
                "重启 Antigravity 以启用增强", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        IsRestarting = true;
        try
        {
            await ClientLauncherService.LaunchAsync(SwitchTarget.Classic, target.PrimaryPath, _startProxyAsync, _toast, closeRunningFirst: true);
        }
        finally
        {
            IsRestarting = false;
        }
    }

    [RelayCommand]
    public async Task ReinjectAsync()
    {
        RefreshScriptOverrideInfo();
        if (AppServices.EnhancementHost is not { } host)
        {
            _toast?.Invoke("增强已关闭，请先打开总开关");
            return;
        }
        await host.ReinjectAllAsync();
        RefreshScriptOverrideInfo();
        _toast?.Invoke(HasScriptOverrides ? $"已重新注入热覆盖脚本（v{ScriptVersion}）" : "已重新注入内置脚本");
    }

    public void RefreshScriptOverrideInfo()
    {
        var info = InjectionBundle.GetOverrideInfo(AppServices.EnhancementScriptOverrideDirectory);
        HasScriptOverrides = info.IsActive;
        ScriptVersion = info.EffectiveVersion;
        ScriptSourceSummary = info.IsActive
            ? $"当前：热覆盖脚本 v{info.EffectiveVersion}（覆盖 {info.OverriddenFiles.Count} 个文件，内置 v{info.EmbeddedVersion}）"
            : $"当前：软件内置脚本 v{info.EmbeddedVersion}（可放文件到热覆盖目录免编译调试）";
    }

    [RelayCommand]
    public async Task CheckUpstreamUpdateAsync()
    {
        if (IsCheckingUpstream) return;
        if (AppServices.EnhancementRpc is null)
        {
            UpstreamUpdateText = "增强功能没有初始化成功，无法检查上游更新";
            return;
        }
        IsCheckingUpstream = true;
        try
        {
            JsonObject result = await AppServices.EnhancementRpc.CheckUpstreamAsync();
            string status = Text(result, "status");
            string currentVer = AppServices.EnhancementRpc.EffectiveScriptVersion;
            UpstreamUpdateText = status switch
            {
                "available" => $"上游参考项目已发布 v{Text(result, "version")}（当前 v{currentVer}），可参考适配变动或用热覆盖试跑。\n{Text(result, "releaseUrl")}",
                "current" => $"当前脚本（v{currentVer}）与上游最新版本一致",
                "rate-limited" => "GitHub 接口限流，请稍后再试",
                "no-release" => "上游仓库暂时没有发布版本",
                _ => "上游的发布信息无法识别",
            };
        }
        catch (Exception ex)
        {
            UpstreamUpdateText = $"检查失败：{ex.Message}";
        }
        finally
        {
            IsCheckingUpstream = false;
        }
    }

    [RelayCommand]
    public async Task SyncUpstreamScriptsAsync()
    {
        if (IsSyncingUpstream) return;
        if (AppServices.EnhancementRpc is null)
        {
            UpstreamUpdateText = "增强功能没有初始化成功，无法拉取热覆盖脚本";
            return;
        }
        if (MessageBox.Show(
                "将从上游参考仓库拉取最新 11 个脚本到「热覆盖目录」，用于紧急适配或测试新版本。\n\n• 不会修改软件内置脚本，随时可点「恢复内置」回滚\n• 如果您已有本地热覆盖修改，将会被覆盖\n\n继续吗？",
                "拉取上游脚本到热覆盖目录", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        IsSyncingUpstream = true;
        UpstreamUpdateText = "正在从 GitHub 拉取并校验上游脚本…";
        try
        {
            var res = await AppServices.EnhancementRpc.SyncUpstreamScriptsAsync();
            RefreshScriptOverrideInfo();
            if (AppServices.EnhancementHost is { } host)
                await host.ReinjectAllAsync();
            UpstreamUpdateText = $"已拉取上游 {res.Tag}（v{res.Version}，{res.FileCount} 个脚本）到热覆盖目录并自动重新注入。";
            _toast?.Invoke($"热覆盖脚本已更新至 v{res.Version}");
        }
        catch (Exception ex)
        {
            UpstreamUpdateText = $"拉取失败：{ex.Message}";
        }
        finally
        {
            IsSyncingUpstream = false;
        }
    }

    [RelayCommand]
    public async Task ClearScriptOverridesAsync()
    {
        if (AppServices.EnhancementRpc is null) return;
        int removed = AppServices.EnhancementRpc.ClearScriptOverrides();
        RefreshScriptOverrideInfo();
        if (AppServices.EnhancementHost is { } host)
            await host.ReinjectAllAsync();
        UpstreamUpdateText = removed > 0
            ? $"已清除 {removed} 个热覆盖文件，恢复使用软件内置脚本 v{InjectionBundle.Version}。"
            : $"当前已在使用内置脚本 v{InjectionBundle.Version}。";
        _toast?.Invoke("已恢复内置增强脚本");
    }

    [RelayCommand]
    public void OpenOverrideDirectory()
    {
        try
        {
            string dir = AppServices.EnhancementScriptOverrideDirectory;
            System.IO.Directory.CreateDirectory(dir);
            string readmePath = System.IO.Path.Combine(dir, "README-热覆盖说明.txt");
            if (!System.IO.File.Exists(readmePath))
            {
                System.IO.File.WriteAllText(readmePath,
                    "将修改后的增强脚本（如 native-bindings.js / native-ui.js / native-panels.js / native-i18n.js）放到本目录，\r\n" +
                    "然后在软件「Antigravity 增强」页点击右上角「重新注入」即可免重新编译立刻生效。\r\n" +
                    "清空本目录或在软件里点击「恢复内置」即可立即回退到内置脚本。\r\n",
                    new System.Text.UTF8Encoding(false));
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"打开热覆盖目录失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public void OpenDataDirectory()
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppServices.EnhancementDataDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppServices.EnhancementDataDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _toast?.Invoke($"打开目录失败：{ex.Message}");
        }
    }

    private static string Text(JsonNode? node, string name) => node?[name]?.GetValue<string>() ?? "";
    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) ? number
        : node is JsonValue integer && integer.TryGetValue(out long whole) ? whole
        : null;

    private static string Compact(double value) =>
        value >= 1_000_000 ? $"{value / 1_000_000:0.00}M" : value >= 10_000 ? $"{value / 1000:0.0}K" : $"{value:0}";

    private static bool IsHexColor(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        ClaudeCode.Dispose();
        AppServices.EnhancementSettingsChanged -= OnSettingsChanged;
        AppServices.EnhancementStatusChanged -= OnHostStatusChanged;
        if (_pluginsChangedHandler is not null)
            AppServices.PluginsChanged -= _pluginsChangedHandler;
    }
}
