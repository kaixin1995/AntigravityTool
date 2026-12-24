using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AntigravityManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.GoogleApi;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Utils;
using Core.Proxy.Controller;
using Core.Proxy.Rules;
using Core.Proxy.Stats;

namespace AntigravityManager.App.ViewModels;

public partial class ProxyViewModel : ObservableObject, IDisposable
{
    private bool _loading;
    private int _disposed;
    private int _discoverySeq;
    private int _processPollTick;
    private ClientDiscoveryResult? _lastDiscovery;
    private AiProcessMonitorSnapshot? _lastProcessSnapshot;
    private CancellationTokenSource? _hotReloadCts;
    private readonly DispatcherTimer? _statusTimer;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isReconnecting;
    [ObservableProperty] private bool _isStopAction;
    [ObservableProperty] private bool _isStarting;
    [ObservableProperty] private bool _isReloadingRules;
    [ObservableProperty] private string _startButtonText = "启动代理";
    [ObservableProperty] private string _powerToggleCaption = "已关闭 · 点击开启";
    [ObservableProperty] private string _proxyStatusText = "已停止";
    [ObservableProperty] private string _heroTitle = "AI 透明代理未开启";
    [ObservableProperty] private string _uptimeText = "开启后自动接管下方已勾选的 AI 工具";
    [ObservableProperty] private string _proxyHealthText = "";
    [ObservableProperty] private string _upstreamBriefText = "SOCKS5  127.0.0.1:1080";
    [ObservableProperty] private string _statusStripSummaryText = "配置已勾选 2/6 款 AI 工具 · 0 款运行中";
    [ObservableProperty] private string _linkModeBadgeText = "TCP/DoH 免 UDP";
    [ObservableProperty] private int _enabledTargetCount = 2;
    [ObservableProperty] private int _runningTargetCount;

    // ----- 6 大 AI 客户端监控与代理目标配置（按 Antigravity / Claude / Codex 排列） -----
    public ObservableCollection<ProxyTargetCardVm> AiTargets { get; } = new();

    private readonly ProxyTargetCardVm _agDesktopTarget;
    private readonly ProxyTargetCardVm _agCliTarget;
    private readonly ProxyTargetCardVm _claudeDesktopTarget;
    private readonly ProxyTargetCardVm _claudeCliTarget;
    private readonly ProxyTargetCardVm _codexDesktopTarget;
    private readonly ProxyTargetCardVm _codexCliTarget;

    // ----- 本程序自身出站网络（OAuth 登录 / Token 刷新 / 配额拉取，完全可选，独立于内核进程代理） -----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelfSystem))]
    [NotifyPropertyChangedFor(nameof(IsSelfUpstream))]
    [NotifyPropertyChangedFor(nameof(IsSelfDirect))]
    private string _selfProxyMode = SelfProxyModes.System;

    [ObservableProperty] private string _selfRouteBadgeText = "自动直连";
    [ObservableProperty] private string _selfRouteBadgeKind = "muted";
    [ObservableProperty] private string _selfRouteSummaryText = "";
    [ObservableProperty] private string _selfConnectivityText = "";
    [ObservableProperty] private bool _selfConnectivityOk;
    [ObservableProperty] private bool _isTestingGoogle;

    public bool IsSelfSystem => string.Equals(SelfProxyMode, SelfProxyModes.System, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfUpstream => string.Equals(SelfProxyMode, SelfProxyModes.Upstream, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfDirect => string.Equals(SelfProxyMode, SelfProxyModes.Direct, StringComparison.OrdinalIgnoreCase);

    // ----- 上游代理（SOCKS5 / HTTP） -----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUpstreamSocks5))]
    [NotifyPropertyChangedFor(nameof(IsUpstreamHttp))]
    private string _upstreamType = "socks5";

    public bool IsUpstreamSocks5 => !IsUpstreamHttp;
    public bool IsUpstreamHttp => string.Equals(UpstreamType, "http", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty] private string _upstreamHost = "127.0.0.1";
    [ObservableProperty] private string _upstreamPortText = "1080";
    [ObservableProperty] private string _upstreamUser = "";
    [ObservableProperty] private string _upstreamPassword = "";
    [ObservableProperty] private bool _showPassword;
    [ObservableProperty] private string _testResult = "";
    [ObservableProperty] private bool _testSucceeded;

    // ----- DNS 与过滤 -----
    [ObservableProperty] private bool _autoReconnect = true;
    [ObservableProperty] private bool _forceHijackAppProxy = true;
    [ObservableProperty] private bool _dnsProxy = true;
    [ObservableProperty] private bool _dnsUseTcpRelay = true;
    [ObservableProperty] private string _dnsHost = "1.1.1.1";
    [ObservableProperty] private string _dnsPort = "53";
    [ObservableProperty] private bool _filterIntranet = false;
    [ObservableProperty] private bool _filterParent = true;
    [ObservableProperty] private bool _filterIcmp = true;
    [ObservableProperty] private string _icmpDelay = "10";

    // ----- 规则引擎 -----
    [ObservableProperty] private ObservableCollection<RuleSetConfig> _ruleSets = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDeleteSelectedRuleSet))]
    private RuleSetConfig? _selectedRuleSet;
    [ObservableProperty] private ObservableCollection<RuleRowVm> _rules = new();
    [ObservableProperty] private string _newRulePattern = "";
    [ObservableProperty] private string _newRuleKind = "Handle";
    [ObservableProperty] private string _newRuleSetName = "";
    [ObservableProperty] private string _effectiveRuleCountText = "";

    public bool CanDeleteSelectedRuleSet => SelectedRuleSet is not null && !SelectedRuleSet.IsBuiltin;

    // ----- 流量遥测与按账号 30 天历史留存 -----
    [ObservableProperty] private string _upSpeedText = "0 B/s";
    [ObservableProperty] private string _downSpeedText = "0 B/s";
    [ObservableProperty] private string _totalUpText = "0 B";
    [ObservableProperty] private string _totalDownText = "0 B";
    [ObservableProperty] private string _trafficText = "↑ 0 B/s   ↓ 0 B/s   （累计 ↑ 0 B  ↓ 0 B）";
    [ObservableProperty] private bool _nativeReady;
    [ObservableProperty] private string _nativeStatusText = "";
    [ObservableProperty] private string _accountTrafficTitle = "按账号流量明细（近 30 天）";
    [ObservableProperty] private bool _hasAccountTrafficHistory;

    public ObservableCollection<AccountTrafficRowVm> AccountTrafficRows { get; } = [];

    public event Action<string>? Toast;
    public event Action? TargetsConfigChanged;
    /// <summary>在异步准备阶段立即同步过渡态（启动中 / 停止中）给仪表盘与侧边栏，避免按钮出现假卡顿。</summary>
    public event Action<ProxyState>? TransitionStateRequested;

    public ProxyViewModel()
    {
        var agDesktopGeo = ParseFrozenGeometry("M12,2 L14.8,9.2 L22,12 L14.8,14.8 L12,22 L9.2,14.8 L2,12 L9.2,9.2 Z");
        var agCliGeo = ParseFrozenGeometry("M4,17 L10,11 L4,5 M12,19 H20");
        var claudeStarGeo = ParseFrozenGeometry("M12,2 V22 M3.34,7 L20.66,17 M20.66,7 L3.34,17 M7,3.34 L17,20.66 M17,3.34 L7,20.66");
        var claudeCliGeo = ParseFrozenGeometry("M4,16 L9,11 L4,6 M14,6 V18 M10.5,9.5 L17.5,14.5 M17.5,9.5 L10.5,14.5");
        var codexHexGeo = ParseFrozenGeometry("M12,2.5 L20,7 V17 L12,21.5 L4,17 V7 Z M9,9.5 L15,9.5 M9,14.5 L15,14.5 M12,9.5 V14.5");
        var codexCliGeo = ParseFrozenGeometry("M4,7 L9,12 L4,17 M12,17 H20 M14,7 L18,11 L14,15");

        _agDesktopTarget = CreateTargetCard(
            key: "antigravity-desktop",
            name: "Antigravity Desktop",
            shortName: "Antigravity",
            kindLabel: "桌面端",
            subtitle: "桌面版 / IDE 与 language_server 子进程",
            isCli: false,
            brandColor: "#6355E8",
            brandSoftBg: "#206355E8",
            iconGeometry: agDesktopGeo,
            pathPlaceholder: "留空自动扫描；可手动浏览 Antigravity.exe 或安装目录",
            fileFilter: "Antigravity 主程序 (*.exe)|*.exe|所有文件 (*.*)|*.*");

        _agCliTarget = CreateTargetCard(
            key: "antigravity-cli",
            name: "Antigravity CLI",
            shortName: "agy CLI",
            kindLabel: "CLI",
            subtitle: "命令行工具（agy.exe / antigravity-cli）",
            isCli: true,
            brandColor: "#0EA5E9",
            brandSoftBg: "#200EA5E9",
            iconGeometry: agCliGeo,
            pathPlaceholder: "留空自动扫描 agy.exe；可手动指定路径",
            fileFilter: "Google Antigravity CLI (agy.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*");

        _claudeDesktopTarget = CreateTargetCard(
            key: "claude-desktop",
            name: "Claude Desktop",
            shortName: "Claude",
            kindLabel: "桌面端",
            subtitle: "Anthropic 桌面客户端（Squirrel / MSIX 及其子进程）",
            isCli: false,
            brandColor: "#D97757",
            brandSoftBg: "#22D97757",
            iconGeometry: claudeStarGeo,
            pathPlaceholder: "留空自动扫描 AnthropicClaude / WindowsApps；可手动指定",
            fileFilter: "Claude Desktop (claude.exe;*.exe)|*.exe|所有文件 (*.*)|*.*");

        _claudeCliTarget = CreateTargetCard(
            key: "claude-cli",
            name: "Claude Code CLI",
            shortName: "Claude CLI",
            kindLabel: "CLI",
            subtitle: "原生 claude.exe 二进制（智能规避误拦全局 node.exe）",
            isCli: true,
            brandColor: "#E06D44",
            brandSoftBg: "#22E06D44",
            iconGeometry: claudeCliGeo,
            pathPlaceholder: "留空自动扫描 ~/.local/bin/claude.exe；支持手动指定",
            fileFilter: "Claude Code CLI (claude.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*");

        _codexDesktopTarget = CreateTargetCard(
            key: "codex-desktop",
            name: "Codex Desktop",
            shortName: "Codex",
            kindLabel: "桌面端",
            subtitle: "OpenAI Codex 桌面应用（Microsoft Store / 独立安装）",
            isCli: false,
            brandColor: "#10A37F",
            brandSoftBg: "#2210A37F",
            iconGeometry: codexHexGeo,
            pathPlaceholder: "留空自动扫描 OpenAI.Codex；可手动指定 Codex.exe",
            fileFilter: "Codex Desktop (Codex.exe;*.exe)|*.exe|所有文件 (*.*)|*.*");

        _codexCliTarget = CreateTargetCard(
            key: "codex-cli",
            name: "Codex CLI",
            shortName: "Codex CLI",
            kindLabel: "CLI",
            subtitle: "Rust 原生 codex.exe（自动深挖 npm @openai/codex 原生二进制）",
            isCli: true,
            brandColor: "#14B8A6",
            brandSoftBg: "#2214B8A6",
            iconGeometry: codexCliGeo,
            pathPlaceholder: "留空自动扫描 codex.exe；支持手动指定路径",
            fileFilter: "Codex CLI (codex.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*");

        AiTargets.Add(_agDesktopTarget);
        AiTargets.Add(_agCliTarget);
        AiTargets.Add(_claudeDesktopTarget);
        AiTargets.Add(_claudeCliTarget);
        AiTargets.Add(_codexDesktopTarget);
        AiTargets.Add(_codexCliTarget);

        if (AppServices.Proxy is not null)
        {
            AppServices.Proxy.StateChanged += OnStateChanged;
            AppServices.Proxy.HealthMessageChanged += OnHealthMessageChanged;
            AppServices.Proxy.Reconnected += OnReconnected;
            ProxyHealthText = AppServices.Proxy.HealthMessage;
        }
        if (AppServices.TrafficStats is not null)
            AppServices.TrafficStats.Sampled += OnTraffic;

        if (Application.Current is not null)
        {
            _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _statusTimer.Tick += OnStatusTimerTick;
        }
    }

    /// <summary>仅当窗口可见且位于「进程代理」页时运行 2 秒状态/进程轮询，切走页面或最小化到托盘后零唤醒。</summary>
    public void SetActive(bool active)
    {
        if (Volatile.Read(ref _disposed) != 0 || _statusTimer is null) return;
        if (active)
        {
            UpdateUptimeLabel();
            _ = RefreshRunningProcessesAsync();
            if (!_statusTimer.IsEnabled) _statusTimer.Start();
        }
        else
        {
            if (_statusTimer.IsEnabled) _statusTimer.Stop();
        }
    }

    private ProxyTargetCardVm CreateTargetCard(
        string key,
        string name,
        string shortName,
        string kindLabel,
        string subtitle,
        bool isCli,
        string brandColor,
        string brandSoftBg,
        Geometry iconGeometry,
        string pathPlaceholder,
        string fileFilter)
    {
        var card = new ProxyTargetCardVm(
            key, name, shortName, kindLabel, subtitle, isCli,
            brandColor, brandSoftBg, iconGeometry, pathPlaceholder, fileFilter);

        card.EnabledToggled += OnTargetEnabledToggled;
        card.ManualPathEdited += OnTargetManualPathEdited;
        return card;
    }

    private static Geometry ParseFrozenGeometry(string data)
    {
        var g = Geometry.Parse(data);
        if (g.CanFreeze) g.Freeze();
        return g;
    }

    private void OnStatusTimerTick(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        UpdateUptimeLabel();

        _processPollTick++;
        if (_processPollTick % 2 == 0)
            _ = RefreshRunningProcessesAsync();
    }

    private void UpdateUptimeLabel()
    {
        if (IsRunning && AppServices.Proxy?.LastStartedAt is { } startedAt)
        {
            var span = DateTimeOffset.UtcNow - startedAt;
            if (span < TimeSpan.Zero) span = TimeSpan.Zero;
            string duration = span.TotalHours >= 1
                ? $"{(int)span.TotalHours} 小时 {span.Minutes} 分 {span.Seconds} 秒"
                : span.TotalMinutes >= 1
                    ? $"{span.Minutes} 分 {span.Seconds} 秒"
                    : $"{span.Seconds} 秒";
            UptimeText = $"已稳定运行 {duration}";
        }
        else if (IsReconnecting)
        {
            UptimeText = "检测到网络波动，看门狗正在自动恢复隧道…";
        }
        else if (IsStarting)
        {
            UptimeText = "正在初始化 netfilter2 内核驱动与中转桥…";
        }
        else
        {
            UptimeText = EnabledTargetCount > 0
                ? $"已勾选 {EnabledTargetCount} 款 AI 工具，点击右侧电源开关即可接管流量"
                : "请先在下方配置区勾选需要走代理的 AI 工具";
        }
    }

    private void OnTargetEnabledToggled(ProxyTargetCardVm card)
    {
        if (_loading || AppServices.Config is null) return;
        SyncTargetsToConfig();
        AppServices.SaveConfigInBackground();
        RefreshTargetComputedStates();
        RebuildComposedRulesPreview();
        TargetsConfigChanged?.Invoke();

        if (IsRunning || IsReconnecting)
            ScheduleHotReloadRules(card.Name, card.IsEnabled);
        else
            Toast?.Invoke(card.IsEnabled ? $"已将 {card.Name} 纳入代理配置" : $"已将 {card.Name} 移出代理配置");
    }

    private void OnTargetManualPathEdited(ProxyTargetCardVm card)
    {
        if (_loading || AppServices.Config is null) return;
        SyncTargetsToConfig();
        ClientDiscoveryService.InvalidateCache();
        _ = RunDiscoveryAsync(forceRefresh: true);
        if (IsRunning)
            ScheduleHotReloadRules(card.Name, card.IsEnabled);
    }

    private void ScheduleHotReloadRules(string changedName, bool enabled)
    {
        _hotReloadCts?.Cancel();
        _hotReloadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _hotReloadCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(450, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null) return;

                await dispatcher.InvokeAsync(async () =>
                {
                    if (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
                    if (!IsRunning && !IsReconnecting) return;

                    IsReloadingRules = true;
                    try
                    {
                        var c = AppServices.Config.Proxy;
                        var discovery = await Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config, forceRefresh: true));
                        ApplyDiscoveryResult(discovery);
                        var selfPath = AppPaths.ExecutablePath ?? AppPaths.AppBaseDirectory;
                        var composed = ProxyRuleComposer.Compose(c, discovery, selfPath, AppServices.Config.QuickLaunch);
                        var handle = composed.Handle.Select(r => r.Pattern).ToList();
                        var bypass = composed.Bypass.Select(r => r.Pattern).ToList();

                        if (handle.Count == 0)
                        {
                            await StopAsync();
                            Toast?.Invoke("已取消全部代理目标，进程代理已自动停止");
                            return;
                        }

                        var upstream = new UpstreamSettings(c.Upstream.Host, c.Upstream.Port, c.Upstream.Username, c.Upstream.Password, c.Upstream.Type);
                        var filters = new FilterSettings(
                            FilterLoopback: false,
                            FilterIntranet: c.Filters.Intranet,
                            FilterParent: c.Filters.Parent,
                            FilterIcmp: c.Filters.Icmp,
                            IcmpDelayMs: c.Filters.IcmpDelayMs,
                            FilterDns: c.Dns.DnsProxy,
                            DnsProxy: c.Dns.DnsProxy,
                            DnsHost: c.Dns.DnsHost,
                            DnsPort: c.Dns.DnsPort,
                            UseLocalDnsBridge: c.Dns.UseTcpRelay || upstream.IsHttp);

                        AppServices.TrafficStats.Stop();
                        await Task.Run(() => AppServices.Proxy.ReloadRules(upstream, filters, handle, bypass));
                        AppServices.TrafficStats.Start();
                        Toast?.Invoke($"已{(enabled ? "纳入" : "移出")} {changedName}，并已原地热重载分流规则（中转桥端口零中断）");
                    }
                    catch (Exception ex)
                    {
                        Toast?.Invoke($"热重载代理规则失败：{ex.Message}");
                    }
                    finally
                    {
                        IsReloadingRules = false;
                    }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _statusTimer?.Stop(); } catch { }
        try { _hotReloadCts?.Cancel(); _hotReloadCts?.Dispose(); } catch { }
        if (AppServices.Proxy is not null)
        {
            AppServices.Proxy.StateChanged -= OnStateChanged;
            AppServices.Proxy.HealthMessageChanged -= OnHealthMessageChanged;
            AppServices.Proxy.Reconnected -= OnReconnected;
        }
        if (AppServices.TrafficStats is not null)
            AppServices.TrafficStats.Sampled -= OnTraffic;
    }

    partial void OnAutoReconnectChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.AutoReconnect = value;
        AppServices.SaveConfigInBackground();
        if (IsStopAction) Toast?.Invoke("断线自动重连开关已保存，下次启动代理生效");
    }

    partial void OnForceHijackAppProxyChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.ForceHijackAppProxy = value;
        AppServices.SaveConfigInBackground();
        Toast?.Invoke(value
            ? "已开启强制接管：从本软件启动 AI 工具时自动覆盖系统代理"
            : "已关闭强制接管：启动 AI 工具时保留其默认系统代理行为");
    }

    partial void OnDnsUseTcpRelayChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Dns.UseTcpRelay = value;
        AppServices.SaveConfigInBackground();
        RefreshUpstreamBrief();
        if (IsStopAction) Toast?.Invoke("DNS 中转模式已保存，重启进程代理后生效");
    }

    partial void OnDnsProxyChanged(bool value)
    {
        if (!_loading) RefreshUpstreamBrief();
    }

    [RelayCommand]
    private void SetUpstreamType(string type)
    {
        var normalized = string.Equals(type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
        if (string.Equals(UpstreamType, normalized, StringComparison.OrdinalIgnoreCase)) return;

        UpstreamType = normalized;
        TestResult = "";
        if (AppServices.Config is not null)
        {
            AppServices.Config.Proxy.Upstream.Type = normalized;
            AppServices.SaveConfigInBackground();
        }
        RefreshSelfRoutePreview();
        RefreshUpstreamBrief();

        var label = normalized == "http" ? "HTTP（自动启用内置 SOCKS5→HTTP 中转桥）" : "SOCKS5";
        Toast?.Invoke(IsStopAction
            ? $"上游协议已切为 {label}，重启进程代理后生效"
            : $"上游协议已切为 {label}");
    }

    partial void OnUpstreamHostChanged(string value)
    {
        if (!_loading)
        {
            RefreshSelfRoutePreview();
            RefreshUpstreamBrief();
        }
    }

    partial void OnUpstreamPortTextChanged(string value)
    {
        if (!_loading)
        {
            RefreshSelfRoutePreview();
            RefreshUpstreamBrief();
        }
    }

    private void RefreshUpstreamBrief()
    {
        var scheme = IsUpstreamHttp ? "HTTP" : "SOCKS5";
        var host = string.IsNullOrWhiteSpace(UpstreamHost) ? "127.0.0.1" : UpstreamHost.Trim();
        var port = string.IsNullOrWhiteSpace(UpstreamPortText) ? "1080" : UpstreamPortText.Trim();
        UpstreamBriefText = $"{scheme}  {host}:{port}";
        LinkModeBadgeText = IsUpstreamHttp
            ? "HTTP 协议桥 · TCP/DoH"
            : (DnsProxy && DnsUseTcpRelay ? "TCP/DoH 免 UDP" : (DnsProxy ? "远程 DNS" : "直连 DNS"));
    }

    [RelayCommand]
    public void SetSelfProxyMode(string mode)
    {
        if (AppServices.Config is null) return;
        var normalized = SelfProxyModes.Normalize(mode);
        SelfProxyMode = normalized;
        SelfConnectivityText = "";

        var c = AppServices.Config.Proxy;
        c.Upstream.Type = IsUpstreamHttp ? "http" : "socks5";
        c.Upstream.Host = UpstreamHost.Trim();
        if (int.TryParse(UpstreamPortText, out var p) && p is > 0 and < 65536)
            c.Upstream.Port = p;
        c.Upstream.Username = UpstreamUser;
        c.Upstream.Password = UpstreamPassword;

        AppServices.SetSelfProxyMode(normalized);
        RefreshSelfRoutePreview();

        Toast?.Invoke(normalized switch
        {
            SelfProxyModes.Upstream => $"本程序自身已切为「上游 {(IsUpstreamHttp ? "HTTP" : "SOCKS5")} 代理」（无需启动进程代理即可生效）",
            SelfProxyModes.Direct => "本程序自身已切为「强制直连」（不使用任何代理）",
            _ => "本程序自身已切为「跟随系统代理」（无系统代理时自动直连）",
        });
    }

    [RelayCommand]
    public async Task TestSelfConnectivityAsync()
    {
        if (IsTestingGoogle || AppServices.Config is null) return;
        IsTestingGoogle = true;
        SelfConnectivityOk = false;
        SelfConnectivityText = "正在测试连通 Google OAuth…";
        try
        {
            SaveFromUi();
            var options = AppServices.GetSelfProxyOptions();
            var result = await Task.Run(() => GoogleApiClientFactory.TestGoogleConnectivityAsync(options));
            SelfConnectivityOk = result.Reachable;
            SelfConnectivityText = (result.Reachable ? "✓ " : "✗ ") + result.Message;
            RefreshSelfRoutePreview();
        }
        catch (Exception ex)
        {
            SelfConnectivityOk = false;
            SelfConnectivityText = $"✗ 测试异常：{ex.Message}";
        }
        finally
        {
            IsTestingGoogle = false;
        }
    }

    public void SyncSelfProxyFromConfig()
    {
        if (AppServices.Config is null) return;
        _loading = true;
        try
        {
            SelfProxyMode = AppServices.Config.Proxy.EffectiveSelfProxyMode;
        }
        finally
        {
            _loading = false;
        }
        RefreshSelfRoutePreview();
    }

    private void RefreshSelfRoutePreview()
    {
        var port = int.TryParse(UpstreamPortText, out var p) && p is > 0 and < 65536 ? p : 0;
        var mode = SelfProxyMode switch
        {
            SelfProxyModes.Upstream => OutboundProxyMode.Upstream,
            SelfProxyModes.Direct => OutboundProxyMode.Direct,
            _ => OutboundProxyMode.System,
        };
        var opts = new OutboundProxyOptions(
            mode,
            UpstreamHost?.Trim(),
            port,
            UpstreamUser,
            UpstreamPassword,
            IsUpstreamHttp ? "http" : "socks5");
        var desc = opts.DescribeEffectiveRoute();
        SelfRouteBadgeText = desc.BadgeText;
        SelfRouteBadgeKind = desc.BadgeKind;
        SelfRouteSummaryText = desc.SummaryText;
    }

    partial void OnSelectedRuleSetChanged(RuleSetConfig? value)
    {
        if (_loading || value is null || AppServices.Config is null) return;
        if (AppServices.Config.Proxy.ActiveRuleSetId != value.Id)
        {
            AppServices.Config.Proxy.ActiveRuleSetId = value.Id;
            AppServices.SaveConfigInBackground();
        }
        RebuildComposedRulesPreview();
    }

    private void OnStateChanged(ProxyState s)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => ApplyProxyStateUi(s));
    }

    private void ApplyProxyStateUi(ProxyState s)
    {
        IsRunning = s == ProxyState.Started;
        IsReconnecting = s == ProxyState.Reconnecting;
        IsStopAction = s is ProxyState.Started or ProxyState.Reconnecting;
        IsStarting = s is ProxyState.Starting or ProxyState.Stopping;
        StartButtonText = s switch
        {
            ProxyState.Started => "停止代理",
            ProxyState.Reconnecting => "停止代理",
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            _ => "启动代理",
        };
        PowerToggleCaption = s switch
        {
            ProxyState.Started => "已开启 · 点击关闭",
            ProxyState.Reconnecting => "重连中 · 点击停止",
            ProxyState.Starting => "正在启动…",
            ProxyState.Stopping => "正在停止…",
            _ => "已关闭 · 点击开启",
        };
        ProxyStatusText = s switch
        {
            ProxyState.Started => "已连接",
            ProxyState.Reconnecting => "重连中…",
            ProxyState.Starting => "启动中",
            ProxyState.Stopping => "停止中",
            _ => "已停止",
        };
        HeroTitle = s switch
        {
            ProxyState.Started => "AI 透明代理运行中",
            ProxyState.Reconnecting => "正在恢复代理通道…",
            ProxyState.Starting => "正在启动透明代理…",
            ProxyState.Stopping => "正在停止透明代理…",
            _ => "AI 透明代理未开启",
        };
        if (s == ProxyState.Stopped)
            ProxyHealthText = "";

        UpdateUptimeLabel();
        RefreshTargetComputedStates();
    }

    private void SyncStateFromProxy()
    {
        var current = AppServices.Proxy?.State ?? ProxyState.Stopped;
        ApplyProxyStateUi(current);
        TransitionStateRequested?.Invoke(current);
    }

    private void OnHealthMessageChanged(string message)
    {
        Application.Current?.Dispatcher.BeginInvoke(() => ProxyHealthText = message);
    }

    private void OnReconnected(int count)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
            Toast?.Invoke($"进程代理链路已自动重连恢复（第 {count} 次）"));
    }

    private void OnTraffic(TrafficSample s)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            UpSpeedText = TrafficStatsService.FormatBytes(s.UpBps);
            DownSpeedText = TrafficStatsService.FormatBytes(s.DownBps);
            TotalUpText = TrafficStatsService.FormatBytesStatic(s.TotalUp);
            TotalDownText = TrafficStatsService.FormatBytesStatic(s.TotalDown);
            TrafficText = $"↑ {UpSpeedText}   ↓ {DownSpeedText}   （累计 ↑ {TotalUpText}  ↓ {TotalDownText}）";
        });
    }

    [RelayCommand]
    public void Refresh()
    {
        if (AppServices.Config is null) return;
        _loading = true;
        try
        {
            var c = AppServices.Config.Proxy;
            c.Targets ??= new ProxyTargetsConfig();

            _agDesktopTarget.SetConfigSilently(c.Targets.ProxyDesktop, c.Targets.DesktopPath ?? "");
            _agCliTarget.SetConfigSilently(c.Targets.ProxyCli, c.Targets.CliPath ?? "");
            _claudeDesktopTarget.SetConfigSilently(c.Targets.ProxyClaudeDesktop, c.Targets.ClaudeDesktopPath ?? "");
            _claudeCliTarget.SetConfigSilently(c.Targets.ProxyClaudeCli, c.Targets.ClaudeCliPath ?? "");
            _codexDesktopTarget.SetConfigSilently(c.Targets.ProxyCodexDesktop, c.Targets.CodexDesktopPath ?? "");
            _codexCliTarget.SetConfigSilently(c.Targets.ProxyCodexCli, c.Targets.CodexCliPath ?? "");

            SelfProxyMode = c.EffectiveSelfProxyMode;

            UpstreamType = string.Equals(c.Upstream.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
            UpstreamHost = c.Upstream.Host;
            UpstreamPortText = c.Upstream.Port.ToString();
            UpstreamUser = c.Upstream.Username;
            UpstreamPassword = c.Upstream.Password;
            AutoReconnect = c.AutoReconnect;
            ForceHijackAppProxy = c.ForceHijackAppProxy;
            DnsProxy = c.Dns.DnsProxy;
            DnsUseTcpRelay = c.Dns.UseTcpRelay;
            DnsHost = c.Dns.DnsHost;
            DnsPort = c.Dns.DnsPort;
            FilterIntranet = c.Filters.Intranet;
            FilterParent = c.Filters.Parent;
            FilterIcmp = c.Filters.Icmp;
            IcmpDelay = c.Filters.IcmpDelayMs.ToString();

            RuleSets = new ObservableCollection<RuleSetConfig>(c.RuleSets);
            SelectedRuleSet = c.RuleSets.FirstOrDefault(r => r.Id == c.ActiveRuleSetId) ?? c.RuleSets.FirstOrDefault();

            NativeReady = GetMissingNativeBinaries().Count == 0;
            NativeStatusText = NativeReady
                ? "netfilter2 原生驱动就绪"
                : $"缺少原生组件（{string.Join(" / ", GetMissingNativeBinaries())}）：请放入 bin\\";

            if (AppServices.Proxy is not null)
            {
                OnStateChanged(AppServices.Proxy.State);
                ProxyHealthText = AppServices.Proxy.HealthMessage;
            }
        }
        finally
        {
            _loading = false;
        }

        RefreshSelfRoutePreview();
        RefreshUpstreamBrief();
        RefreshAccountTraffic();
        RefreshTargetComputedStates();
        _ = RunDiscoveryAsync(forceRefresh: false);
        _ = RefreshRunningProcessesAsync();
    }

    [RelayCommand]
    public void RefreshAccountTraffic()
    {
        int days = AppServices.Config?.General?.EffectiveDataRetentionDays ?? 30;
        AccountTrafficTitle = $"按账号流量明细（保留期 {days} 天）";
        AccountTrafficRows.Clear();
        if (AppServices.TrafficHistory is null)
        {
            HasAccountTrafficHistory = false;
            return;
        }
        var items = AppServices.TrafficHistory.GetAccountSummaries(days);
        foreach (var item in items)
        {
            AccountTrafficRows.Add(new AccountTrafficRowVm(
                item.AccountEmail,
                $"↑ {TrafficStatsService.FormatBytesStatic(item.TotalUpBytes)}",
                $"↓ {TrafficStatsService.FormatBytesStatic(item.TotalDownBytes)}",
                $"合计 {TrafficStatsService.FormatBytesStatic(item.TotalBytes)}",
                $"{item.ActiveDays} 天"));
        }
        HasAccountTrafficHistory = AccountTrafficRows.Count > 0;
    }

    [RelayCommand]
    public async Task RescanClientsAsync()
    {
        if (AppServices.Config is null) return;
        ClientDiscoveryService.InvalidateCache();
        var discovery = await Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config, forceRefresh: true));
        var procSnap = await Task.Run(ClientDiscoveryService.ProbeAllRunningAiProcesses);
        _lastProcessSnapshot = procSnap;
        ApplyDiscoveryResult(discovery);

        var foundParts = AiTargets.Where(t => t.IsInstalled).Select(t => t.ShortName).ToList();
        Toast?.Invoke(foundParts.Count > 0
            ? $"扫描完成：已发现 {foundParts.Count} 款 AI 工具（{string.Join("、", foundParts)}）"
            : "扫描完成：未自动发现标准路径安装，可在对应卡片点击「浏览」手动指定");
    }

    [RelayCommand]
    public async Task RefreshProcessesAsync()
    {
        await RefreshRunningProcessesAsync();
        Toast?.Invoke($"已刷新运行监控：当前 {RunningTargetCount} 款 AI 工具运行中");
    }

    [RelayCommand]
    private void SelectAllInstalledTargets()
    {
        if (AppServices.Config is null) return;
        int changed = 0;
        _loading = true;
        try
        {
            foreach (var card in AiTargets)
            {
                if (card.IsInstalled && !card.IsEnabled)
                {
                    card.SetConfigSilently(true, card.ManualPathInput);
                    changed++;
                }
            }
        }
        finally
        {
            _loading = false;
        }

        if (changed == 0)
        {
            Toast?.Invoke("所有已安装的 AI 工具均已纳入代理配置");
            return;
        }

        SyncTargetsToConfig();
        AppServices.SaveConfigInBackground();
        RefreshTargetComputedStates();
        RebuildComposedRulesPreview();
        TargetsConfigChanged?.Invoke();

        if (IsRunning || IsReconnecting)
            ScheduleHotReloadRules("全部已安装工具", true);
        else
            Toast?.Invoke($"已一键勾选 {changed} 款已安装的 AI 工具");
    }

    private async Task RefreshRunningProcessesAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var snap = await Task.Run(ClientDiscoveryService.ProbeAllRunningAiProcesses);
            if (Volatile.Read(ref _disposed) != 0) return;
            _lastProcessSnapshot = snap;
            RefreshTargetComputedStates();
        }
        catch { /* ignore */ }
    }

    private async Task RunDiscoveryAsync(bool forceRefresh)
    {
        if (AppServices.Config is null || Volatile.Read(ref _disposed) != 0) return;
        int seq = Interlocked.Increment(ref _discoverySeq);
        try
        {
            var cfg = AppServices.Config;
            var discovery = await Task.Run(() => ClientDiscoveryService.Discover(cfg, forceRefresh));
            if (Volatile.Read(ref _disposed) != 0 || seq != Volatile.Read(ref _discoverySeq))
                return;
            ApplyDiscoveryResult(discovery);
        }
        catch { /* ignore */ }
    }

    private void ApplyDiscoveryResult(ClientDiscoveryResult discovery)
    {
        _lastDiscovery = discovery;

        _agDesktopTarget.ApplyDiscovery(discovery.Desktop);
        _agCliTarget.ApplyDiscovery(discovery.Cli);
        _claudeDesktopTarget.ApplyDiscovery(discovery.EffectiveClaudeDesktop);
        _claudeCliTarget.ApplyDiscovery(discovery.EffectiveClaudeCli);
        _codexDesktopTarget.ApplyDiscovery(discovery.EffectiveCodexDesktop);
        _codexCliTarget.ApplyDiscovery(discovery.EffectiveCodexCli);

        RefreshTargetComputedStates();
        RebuildComposedRulesPreview();
    }

    private void RefreshTargetComputedStates()
    {
        var snap = _lastProcessSnapshot;

        var agDeskProc = snap is null
            ? new AiProcessTelemetry(0, 0)
            : new AiProcessTelemetry(
                snap.AntigravityDesktop.ProcessCount + snap.AntigravityIde.ProcessCount,
                snap.AntigravityDesktop.PrimaryPid != 0 ? snap.AntigravityDesktop.PrimaryPid : snap.AntigravityIde.PrimaryPid,
                snap.AntigravityDesktop.HelperCount);

        _agDesktopTarget.ApplyRuntimeState(agDeskProc, IsRunning);
        _agCliTarget.ApplyRuntimeState(snap?.AntigravityCli ?? new AiProcessTelemetry(0, 0), IsRunning);
        _claudeDesktopTarget.ApplyRuntimeState(snap?.ClaudeDesktop ?? new AiProcessTelemetry(0, 0), IsRunning);
        _claudeCliTarget.ApplyRuntimeState(snap?.ClaudeCli ?? new AiProcessTelemetry(0, 0), IsRunning);
        _codexDesktopTarget.ApplyRuntimeState(snap?.CodexDesktop ?? new AiProcessTelemetry(0, 0), IsRunning);
        _codexCliTarget.ApplyRuntimeState(snap?.CodexCli ?? new AiProcessTelemetry(0, 0), IsRunning);

        EnabledTargetCount = AiTargets.Count(t => t.IsEnabled);
        RunningTargetCount = AiTargets.Count(t => t.IsProcessRunning);

        StatusStripSummaryText = IsRunning
            ? $"已接管 {EnabledTargetCount}/{AiTargets.Count} 款 AI 工具 · {RunningTargetCount} 款运行中"
            : $"配置已勾选 {EnabledTargetCount}/{AiTargets.Count} 款 AI 工具 · {RunningTargetCount} 款运行中";

        UpdateUptimeLabel();
    }

    [RelayCommand]
    private void BrowseTargetPath(ProxyTargetCardVm? card)
    {
        if (card is null || AppServices.Config is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = card.FileFilter,
            Title = $"选择 {card.Name} 可执行文件",
        };
        if (dlg.ShowDialog() != true) return;

        card.ManualPathInput = dlg.FileName;
        if (card.Key == "antigravity-desktop" && File.Exists(dlg.FileName))
        {
            if (dlg.FileName.Contains("IDE", StringComparison.OrdinalIgnoreCase))
                AppServices.Config.Paths.IdeExecutable = dlg.FileName;
            else
                AppServices.Config.Paths.ClassicExecutable = dlg.FileName;
        }
        else if (card.Key == "antigravity-cli" && File.Exists(dlg.FileName))
        {
            AppServices.Config.Paths.CliExecutable = dlg.FileName;
        }

        SyncTargetsToConfig();
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        Toast?.Invoke($"已手动指定 {card.Name} 路径");
    }

    [RelayCommand]
    private void ResetTargetPath(ProxyTargetCardVm? card)
    {
        if (card is null || AppServices.Config is null) return;
        card.ManualPathInput = "";
        SyncTargetsToConfig();
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        _ = RunDiscoveryAsync(forceRefresh: true);
        Toast?.Invoke($"已恢复 {card.Name} 自动扫描");
    }

    [RelayCommand]
    private async Task LaunchTargetAsync(ProxyTargetCardVm? card)
    {
        if (card is null) return;
        if (string.IsNullOrWhiteSpace(card.PrimaryExePath) || !File.Exists(card.PrimaryExePath))
        {
            Toast?.Invoke($"{card.Name} 未定位到可执行文件，请先点击「浏览」指定路径");
            return;
        }

        await ClientLauncherService.LaunchClientAsync(
            displayName: card.Name,
            exePath: card.PrimaryExePath,
            isCli: card.IsCli,
            requireProxyGuard: card.IsEnabled,
            startProxyAsync: StartAsync,
            toast: msg => Toast?.Invoke(msg));

        await Task.Delay(800);
        await RefreshRunningProcessesAsync();
    }

    [RelayCommand]
    private void OpenTargetFolder(ProxyTargetCardVm? card)
    {
        if (card is null || string.IsNullOrWhiteSpace(card.PrimaryExePath)) return;
        try
        {
            var trimmed = card.PrimaryExePath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{trimmed}\"",
                    UseShellExecute = true,
                });
                return;
            }
            var dir = Directory.Exists(trimmed) ? trimmed : Path.GetDirectoryName(trimmed);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"打开目录失败：{ex.Message}");
        }
    }

    private void SyncTargetsToConfig()
    {
        if (AppServices.Config is null) return;
        var t = AppServices.Config.Proxy.Targets ??= new ProxyTargetsConfig();

        t.ProxyDesktop = _agDesktopTarget.IsEnabled;
        t.DesktopPath = NormalizeManualPath(_agDesktopTarget.ManualPathInput);

        t.ProxyCli = _agCliTarget.IsEnabled;
        t.CliPath = NormalizeManualPath(_agCliTarget.ManualPathInput);

        t.ProxyClaudeDesktop = _claudeDesktopTarget.IsEnabled;
        t.ClaudeDesktopPath = NormalizeManualPath(_claudeDesktopTarget.ManualPathInput);

        t.ProxyClaudeCli = _claudeCliTarget.IsEnabled;
        t.ClaudeCliPath = NormalizeManualPath(_claudeCliTarget.ManualPathInput);

        t.ProxyCodexDesktop = _codexDesktopTarget.IsEnabled;
        t.CodexDesktopPath = NormalizeManualPath(_codexDesktopTarget.ManualPathInput);

        t.ProxyCodexCli = _codexCliTarget.IsEnabled;
        t.CodexCliPath = NormalizeManualPath(_codexCliTarget.ManualPathInput);
    }

    private static List<string> GetMissingNativeBinaries()
    {
        var missing = new List<string>(3);
        if (!File.Exists(AppPaths.RedirectorDllPath)) missing.Add("Redirector.bin");
        if (!File.Exists(AppPaths.NfApiDllPath)) missing.Add("nfapi.dll");
        if (!File.Exists(AppPaths.NfDriverSysPath)) missing.Add("nfdriver.sys");
        return missing;
    }

    private static string? NormalizeManualPath(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private void RebuildComposedRulesPreview()
    {
        if (AppServices.Config is null) return;
        if (_lastDiscovery is null)
        {
            _ = RunDiscoveryAsync(forceRefresh: false);
            return;
        }
        var selfPath = AppPaths.ExecutablePath ?? AppPaths.AppBaseDirectory;
        var composed = ProxyRuleComposer.Compose(AppServices.Config.Proxy, _lastDiscovery, selfPath, AppServices.Config.QuickLaunch);
        ApplyComposedRulesPreview(composed);
    }

    private void ApplyComposedRulesPreview(ComposedProxyRules composed)
    {
        var rows = composed.Handle
            .Select(r => new RuleRowVm(r.Pattern, r.Kind, r.Source, r.IsAutoGenerated))
            .Concat(composed.Bypass.Select(r => new RuleRowVm(r.Pattern, r.Kind, r.Source, r.IsAutoGenerated)))
            .ToList();

        Rules = new ObservableCollection<RuleRowVm>(rows);
        EffectiveRuleCountText = $"生效规则：Handle {composed.Handle.Count} 条 · Bypass {composed.Bypass.Count} 条";
    }

    [RelayCommand]
    private void CreateRuleSet()
    {
        if (AppServices.Config is null) return;
        var name = NewRuleSetName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Toast?.Invoke("请先输入新建规则组的名称");
            return;
        }
        if (AppServices.Config.Proxy.RuleSets.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Toast?.Invoke($"已存在同名规则组：{name}");
            return;
        }
        var created = new RuleSetConfig
        {
            Id = "custom-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            Enabled = true,
            IsBuiltin = false,
        };
        AppServices.Config.Proxy.RuleSets.Add(created);
        AppServices.Config.Proxy.ActiveRuleSetId = created.Id;
        AppServices.SaveConfigInBackground();

        _loading = true;
        try
        {
            RuleSets = new ObservableCollection<RuleSetConfig>(AppServices.Config.Proxy.RuleSets);
            SelectedRuleSet = created;
            NewRuleSetName = "";
        }
        finally { _loading = false; }

        RebuildComposedRulesPreview();
        Toast?.Invoke($"已新建并切换到自定义规则组：{name}");
    }

    [RelayCommand]
    private void DeleteSelectedRuleSet()
    {
        if (AppServices.Config is null || SelectedRuleSet is null || SelectedRuleSet.IsBuiltin) return;
        var target = SelectedRuleSet;
        var confirm = MessageBox.Show(
            $"确定删除自定义规则组「{target.Name}」吗？",
            "删除规则组", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        AppServices.Config.Proxy.RuleSets.RemoveAll(r => r.Id == target.Id);
        var fallback = AppServices.Config.Proxy.RuleSets.FirstOrDefault(r => r.Id == BuiltinRules.AntigravityId)
            ?? AppServices.Config.Proxy.RuleSets.FirstOrDefault();
        if (fallback is not null)
            AppServices.Config.Proxy.ActiveRuleSetId = fallback.Id;
        AppServices.SaveConfigInBackground();

        _loading = true;
        try
        {
            RuleSets = new ObservableCollection<RuleSetConfig>(AppServices.Config.Proxy.RuleSets);
            SelectedRuleSet = fallback;
        }
        finally { _loading = false; }

        RebuildComposedRulesPreview();
        Toast?.Invoke($"已删除规则组：{target.Name}");
    }

    [RelayCommand]
    private void AddRule()
    {
        var active = SelectedRuleSet;
        if (active is null) return;
        var pattern = NewRulePattern.Trim();
        var check = RuleValidator.ValidatePattern(pattern);
        if (!check.Valid)
        {
            Toast?.Invoke($"规则语法无效：{check.Error}");
            return;
        }
        var targetList = string.Equals(NewRuleKind, "Bypass", StringComparison.OrdinalIgnoreCase)
            ? active.Bypass : active.Handle;
        if (!targetList.Contains(pattern))
        {
            targetList.Add(pattern);
            AppServices.SaveConfigInBackground();
            RebuildComposedRulesPreview();
            NewRulePattern = "";
            Toast?.Invoke($"已添加 {NewRuleKind} 自定义规则");
        }
    }

    [RelayCommand]
    private void RemoveRule(RuleRowVm? row)
    {
        var active = SelectedRuleSet;
        if (active is null || row is null || row.IsAutoGenerated) return;
        if (row.Kind == "Bypass") active.Bypass.Remove(row.Pattern);
        else active.Handle.Remove(row.Pattern);
        AppServices.SaveConfigInBackground();
        RebuildComposedRulesPreview();
        Toast?.Invoke("已移除自定义规则");
    }

    [RelayCommand]
    private void SaveSettings()
    {
        SaveFromUi();
        ClientDiscoveryService.InvalidateCache();
        _ = RunDiscoveryAsync(forceRefresh: true);
        TargetsConfigChanged?.Invoke();
        Toast?.Invoke("代理与 AI 工具配置已保存");
    }

    private void ApplyUiToConfig()
    {
        var c = AppServices.Config.Proxy;
        SyncTargetsToConfig();
        c.SetSelfProxyMode(SelfProxyMode);

        c.Upstream.Type = IsUpstreamHttp ? "http" : "socks5";
        c.Upstream.Host = UpstreamHost.Trim();
        c.Upstream.Port = int.TryParse(UpstreamPortText, out var p) && p is > 0 and < 65536 ? p : 1080;
        c.Upstream.Username = UpstreamUser;
        c.Upstream.Password = UpstreamPassword;
        c.AutoReconnect = AutoReconnect;
        c.ForceHijackAppProxy = ForceHijackAppProxy;
        c.Dns.DnsProxy = DnsProxy;
        c.Dns.UseTcpRelay = DnsUseTcpRelay;
        c.Dns.DnsHost = DnsHost.Trim();
        c.Dns.DnsPort = DnsPort.Trim();
        c.Filters.Intranet = FilterIntranet;
        c.Filters.Parent = FilterParent;
        c.Filters.Icmp = FilterIcmp;
        c.Filters.IcmpDelayMs = int.TryParse(IcmpDelay, out var d) ? Math.Clamp(d, 0, 2000) : 10;
        if (SelectedRuleSet is not null) c.ActiveRuleSetId = SelectedRuleSet.Id;
    }

    private void SaveFromUi()
    {
        ApplyUiToConfig();
        AppServices.SaveConfigInBackground();
    }

    [RelayCommand]
    public async Task ToggleAsync()
    {
        if (IsStarting) return;
        var state = AppServices.Proxy?.State ?? ProxyState.Stopped;
        if (state is ProxyState.Starting or ProxyState.Stopping)
            return;

        if (IsStopAction || (AppServices.Proxy?.IsActiveOrReconnecting ?? false))
        {
            await StopAsync();
            return;
        }
        await StartAsync();
    }

    public async Task StartAsync()
    {
        if (IsStarting) return;

        // 1. 先在 UI 线程完成微秒级内存回填并立即切换过渡态，绝不在 UI 线程做磁盘写入/扫描/规则编译
        ApplyUiToConfig();
        ApplyProxyStateUi(ProxyState.Starting);
        TransitionStateRequested?.Invoke(ProxyState.Starting);
        await Task.Yield();

        try
        {
            var cfg = AppServices.Config;
            var c = cfg.Proxy;
            var ruleSetName = SelectedRuleSet?.Name ?? "代理规则";
            var selfPath = AppPaths.ExecutablePath ?? AppPaths.AppBaseDirectory;

            var prep = await Task.Run(() =>
            {
                AppServices.SaveConfigInBackground();
                var missingNative = GetMissingNativeBinaries();
                if (missingNative.Count > 0)
                    return (missingNative, discovery: (ClientDiscoveryResult?)null, composed: (ComposedProxyRules?)null, handle: new List<string>(), bypass: new List<string>(), errors: (IReadOnlyList<RuleValidationResult>)Array.Empty<RuleValidationResult>());

                var discovery = ClientDiscoveryService.Discover(cfg);
                var composed = ProxyRuleComposer.Compose(c, discovery, selfPath, cfg.QuickLaunch);
                var handle = composed.Handle.Select(r => r.Pattern).ToList();
                var bypass = composed.Bypass.Select(r => r.Pattern).ToList();
                var errors = handle.Count > 0
                    ? RuleValidator.ValidateRuleSet(ruleSetName, handle, bypass)
                    : (IReadOnlyList<RuleValidationResult>)Array.Empty<RuleValidationResult>();
                return (missingNative, discovery: (ClientDiscoveryResult?)discovery, composed: (ComposedProxyRules?)composed, handle, bypass, errors);
            });

            NativeReady = prep.missingNative.Count == 0;
            NativeStatusText = NativeReady
                ? "netfilter2 原生驱动就绪"
                : $"缺少原生组件（{string.Join(" / ", prep.missingNative)}）：请放入 bin\\";
            if (!NativeReady)
            {
                Toast?.Invoke($"无法启动进程代理：缺少 {string.Join("、", prep.missingNative)}，请放入 {AppPaths.NativeBinDirectory}");
                return;
            }

            if (prep.discovery is not null)
            {
                ApplyDiscoveryResult(prep.discovery);
                if (prep.composed is not null)
                    ApplyComposedRulesPreview(prep.composed);
            }

            foreach (var card in AiTargets)
            {
                if (card.IsEnabled && card.DetectionStatus == ClientDetectionStatus.ManualMissing)
                {
                    Toast?.Invoke($"{card.Name} 手动路径不存在：{card.ManualPathInput}");
                    return;
                }
            }

            if (prep.handle.Count == 0)
            {
                Toast?.Invoke("请至少在下方配置中勾选一个 AI 工具，或添加自定义 Handle 规则");
                return;
            }

            if (prep.errors.Count > 0)
            {
                Toast?.Invoke(string.Join("\n", prep.errors.Select(e => e.Error)));
                return;
            }

            var upstream = new UpstreamSettings(c.Upstream.Host, c.Upstream.Port, c.Upstream.Username, c.Upstream.Password, c.Upstream.Type);
            var filters = new FilterSettings(
                FilterLoopback: false,
                FilterIntranet: c.Filters.Intranet,
                FilterParent: c.Filters.Parent,
                FilterIcmp: c.Filters.Icmp,
                IcmpDelayMs: c.Filters.IcmpDelayMs,
                FilterDns: c.Dns.DnsProxy,
                DnsProxy: c.Dns.DnsProxy,
                DnsHost: c.Dns.DnsHost,
                DnsPort: c.Dns.DnsPort,
                UseLocalDnsBridge: c.Dns.UseTcpRelay || upstream.IsHttp);

            await Task.Run(() => AppServices.Proxy.Start(upstream, filters, prep.handle, prep.bypass, autoReconnect: c.AutoReconnect));
            AppServices.TrafficStats.Start();

            var enabledNames = c.Targets.GetEnabledDisplayNames();
            var label = enabledNames.Count > 0 ? $"（已接管 {enabledNames.Count} 款：{string.Join(" / ", enabledNames)}）" : "";
            var bridgeNotes = new List<string>();
            if (AppServices.Proxy.IsHttpRelayActive) bridgeNotes.Add("HTTP中转");
            if (AppServices.Proxy.IsDnsTcpRelayActive) bridgeNotes.Add("TCP/DoH DNS中转");
            var bridgeSuffix = bridgeNotes.Count > 0 ? $" · {string.Join(" + ", bridgeNotes)}" : "";
            Toast?.Invoke($"进程代理已启动{label}{bridgeSuffix}");
        }
        catch (Exception ex)
        {
            AppServices.TrafficStats.Stop();
            Toast?.Invoke($"启动失败：{ex.Message}");
        }
        finally
        {
            SyncStateFromProxy();
        }
    }

    public async Task StopAsync()
    {
        if (AppServices.Proxy is null || IsStarting) return;
        ApplyProxyStateUi(ProxyState.Stopping);
        TransitionStateRequested?.Invoke(ProxyState.Stopping);
        await Task.Yield();
        try
        {
            AppServices.TrafficStats.Stop();
            int retentionDays = AppServices.Config?.General?.EffectiveDataRetentionDays ?? 30;
            await Task.Run(() =>
            {
                AppServices.TrafficHistory?.Flush(retentionDays);
                AppServices.Proxy.Stop();
            });
            RefreshAccountTraffic();
            Toast?.Invoke("进程代理已停止");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"停止失败：{ex.Message}");
        }
        finally
        {
            SyncStateFromProxy();
        }
    }

    [RelayCommand]
    private async Task UninstallDriverAsync()
    {
        var confirm = MessageBox.Show(
            "确定要停止并卸载 netfilter2 内核驱动服务吗？\n下次启动进程代理时会自动重新安装。",
            "卸载驱动", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;
        try
        {
            if (IsStopAction || (AppServices.Proxy?.IsActiveOrReconnecting ?? false))
                await StopAsync();
            await Task.Run(() => AppServices.DriverService.Uninstall());
            Toast?.Invoke("netfilter2 驱动已卸载");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"驱动卸载失败：{ex.Message}");
        }
    }

    [RelayCommand]
    public async Task TestUpstreamAsync()
    {
        SaveFromUi();
        var c = AppServices.Config.Proxy.Upstream;
        var upstream = new UpstreamSettings(c.Host, c.Port, c.Username, c.Password, c.Type);
        TestResult = upstream.IsHttp ? "正在测试 HTTP CONNECT 隧道…" : "正在测试 SOCKS5 握手与 UDP 能力…";
        TestSucceeded = false;
        try
        {
            var probe = await Task.Run(() => Socks5UpstreamProber.Default.ProbeAsync(upstream, CancellationToken.None));
            TestSucceeded = probe.Healthy;
            if (!probe.Healthy)
            {
                TestResult = $"✗ {probe.Reason}";
                return;
            }

            var authMode = string.IsNullOrEmpty(c.Username) ? "免认证" : "账密认证";
            string handshakeText;
            if (upstream.IsHttp)
            {
                handshakeText = $"✓ HTTP CONNECT 正常（{authMode}，{probe.ResolvedIp}:{c.Port} → 自动走内置中转桥）";
            }
            else
            {
                var udpOk = await Task.Run(() => Socks5UpstreamProber.Default.ProbeSocks5UdpAssociateAsync(upstream, CancellationToken.None));
                handshakeText = udpOk
                    ? $"✓ SOCKS5 握手成功（{authMode}，{probe.ResolvedIp}:{c.Port}，支持 UDP）"
                    : $"✓ SOCKS5 TCP 正常（{authMode}，{probe.ResolvedIp}:{c.Port}，无 UDP → 内置 TCP/DoH DNS 中转兼容）";
            }

            // 握手通过只说明端口通；再经代理真正向 Antigravity 依赖的 Google API 建一条隧道，确认代理端能转发
            TestResult = handshakeText + Environment.NewLine + "正在经代理连接 Google API…";
            int? relayPort = AppServices.Proxy is { State: ProxyState.Started } running ? running.ActiveRelayPort : null;
            string credentials = string.IsNullOrEmpty(c.Username) ? "" : $"{Uri.EscapeDataString(c.Username)}:{Uri.EscapeDataString(c.Password)}@";
            string probeTarget = relayPort is { } local
                ? $"socks5://127.0.0.1:{local}"
                : $"{(upstream.IsHttp ? "http" : "socks5")}://{credentials}{c.Host.Trim()}:{c.Port}";
            var tunnel = await Core.Enhancement.Rpc.ProxyProbe.ProbeConnectivityAsync(probeTarget);
            if (tunnel.Ok)
            {
                TestSucceeded = true;
                TestResult = $"{handshakeText}{Environment.NewLine}✓ 已通过代理连通 Google API（{tunnel.LatencyMs:0} ms{(relayPort is null ? "" : "，经本地中继，与 Antigravity 实际路径一致")}）";
            }
            else
            {
                TestSucceeded = false;
                TestResult = $"{handshakeText}{Environment.NewLine}✗ 连不上 Google API：{tunnel.Error}";
            }
        }
        catch (Exception ex)
        {
            TestSucceeded = false;
            TestResult = $"✗ {ex.Message}";
        }
    }
}

/// <summary>单个 AI 客户端的监控 + 代理配置 + 状态条图标绑定模型。</summary>
public partial class ProxyTargetCardVm : ObservableObject
{
    private bool _suppressEvents;

    public string Key { get; }
    public string Name { get; }
    public string ShortName { get; }
    public string KindLabel { get; }
    public string Subtitle { get; }
    public bool IsCli { get; }
    public string BrandColor { get; }
    public string BrandSoftBg { get; }
    public Geometry IconGeometry { get; }
    public string PathPlaceholder { get; }
    public string FileFilter { get; }

    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private string _manualPathInput = "";
    [ObservableProperty] private bool _hasManualPath;

    [ObservableProperty] private ClientDetectionStatus _detectionStatus = ClientDetectionStatus.NotFound;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _canLaunch;
    [ObservableProperty] private string? _primaryExePath;
    [ObservableProperty] private string _detectionBadgeText = "检测中";
    [ObservableProperty] private string _detectionBadgeKind = "muted";
    [ObservableProperty] private string _summaryText = "正在扫描本机安装…";
    [ObservableProperty] private string _detectedDisplay = "";
    [ObservableProperty] private string _detectedTooltip = "";
    [ObservableProperty] private bool _isNpmWrapperWarning;

    [ObservableProperty] private bool _isProcessRunning;
    [ObservableProperty] private string _processBadgeText = "○ 未运行";
    [ObservableProperty] private string _processBadgeFg = "#64748B";
    [ObservableProperty] private string _processBadgeBg = "#1A64748B";

    [ObservableProperty] private bool _isActivelyProxied;
    [ObservableProperty] private string _proxyBadgeText = "直连";
    [ObservableProperty] private string _proxyBadgeFg = "#64748B";
    [ObservableProperty] private string _proxyBadgeBg = "#1A64748B";
    [ObservableProperty] private double _statusStripOpacity = 0.35;
    [ObservableProperty] private string _statusStripDotColor = "#64748B";
    [ObservableProperty] private bool _showStatusStripDot;
    [ObservableProperty] private string _statusStripTooltip = "";

    public event Action<ProxyTargetCardVm>? EnabledToggled;
    public event Action<ProxyTargetCardVm>? ManualPathEdited;

    public ProxyTargetCardVm(
        string key,
        string name,
        string shortName,
        string kindLabel,
        string subtitle,
        bool isCli,
        string brandColor,
        string brandSoftBg,
        Geometry iconGeometry,
        string pathPlaceholder,
        string fileFilter)
    {
        Key = key;
        Name = name;
        ShortName = shortName;
        KindLabel = kindLabel;
        Subtitle = subtitle;
        IsCli = isCli;
        BrandColor = brandColor;
        BrandSoftBg = brandSoftBg;
        IconGeometry = iconGeometry;
        PathPlaceholder = pathPlaceholder;
        FileFilter = fileFilter;
    }

    public void SetConfigSilently(bool enabled, string manualPath)
    {
        _suppressEvents = true;
        try
        {
            IsEnabled = enabled;
            ManualPathInput = manualPath;
            HasManualPath = !string.IsNullOrWhiteSpace(manualPath);
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_suppressEvents)
            EnabledToggled?.Invoke(this);
    }

    partial void OnManualPathInputChanged(string value)
    {
        HasManualPath = !string.IsNullOrWhiteSpace(value);
        if (!_suppressEvents)
            ManualPathEdited?.Invoke(this);
    }

    public void ApplyDiscovery(ClientTargetDiscovery d)
    {
        DetectionStatus = d.Status;
        IsInstalled = d.IsFound;
        PrimaryExePath = d.PrimaryPath;
        CanLaunch = d.IsFound && !string.IsNullOrWhiteSpace(d.PrimaryPath) && File.Exists(d.PrimaryPath);
        IsNpmWrapperWarning = d.IsNpmWrapperOnly;

        (DetectionBadgeText, DetectionBadgeKind) = d.Status switch
        {
            ClientDetectionStatus.AutoDetected when d.IsNpmWrapperOnly => ("npm 脚本版", "warning"),
            ClientDetectionStatus.AutoDetected => ("自动发现", "success"),
            ClientDetectionStatus.ManualValid when d.IsNpmWrapperOnly => ("npm 脚本版", "warning"),
            ClientDetectionStatus.ManualValid => ("手动指定", "info"),
            ClientDetectionStatus.ManualMissing => ("路径无效", "error"),
            _ => ("未检测到", "muted"),
        };

        SummaryText = d.SourceHint;
        DetectedDisplay = d.DetectedPaths.Count switch
        {
            0 => "",
            1 => d.DetectedPaths[0],
            _ => $"{d.DetectedPaths[0]}  （另有 {d.DetectedPaths.Count - 1} 处）",
        };
        DetectedTooltip = d.DetectedPaths.Count > 0 ? string.Join("\n", d.DetectedPaths) : d.SourceHint;
    }

    public void ApplyRuntimeState(AiProcessTelemetry proc, bool proxyRunning)
    {
        IsProcessRunning = proc.IsRunning;
        IsActivelyProxied = proxyRunning && IsEnabled;

        if (proc.IsRunning)
        {
            ProcessBadgeText = $"● 运行中 · {proc.TotalCount} 进程 (PID {proc.PrimaryPid})";
            ProcessBadgeFg = "#10B981";
            ProcessBadgeBg = "#2010B981";
        }
        else if (!IsInstalled)
        {
            ProcessBadgeText = "未安装";
            ProcessBadgeFg = "#64748B";
            ProcessBadgeBg = "#1864748B";
        }
        else if (IsCli)
        {
            ProcessBadgeText = "⌘ 终端就绪";
            ProcessBadgeFg = "#0EA5E9";
            ProcessBadgeBg = "#1E0EA5E9";
        }
        else
        {
            ProcessBadgeText = "○ 未运行";
            ProcessBadgeFg = "#64748B";
            ProcessBadgeBg = "#1A64748B";
        }

        if (proxyRunning && IsEnabled)
        {
            ProxyBadgeText = "⚡ 代理分流中";
            ProxyBadgeFg = "#10B981";
            ProxyBadgeBg = "#2010B981";
            StatusStripOpacity = 1.0;
            ShowStatusStripDot = true;
            StatusStripDotColor = "#10B981";
        }
        else if (IsEnabled)
        {
            ProxyBadgeText = "🛡 已纳入配置";
            ProxyBadgeFg = BrandColor;
            ProxyBadgeBg = BrandSoftBg;
            StatusStripOpacity = IsInstalled ? 0.84 : 0.62;
            ShowStatusStripDot = proc.IsRunning;
            StatusStripDotColor = "#F59E0B";
        }
        else
        {
            ProxyBadgeText = "未启用代理";
            ProxyBadgeFg = "#64748B";
            ProxyBadgeBg = "#1864748B";
            StatusStripOpacity = 0.30;
            ShowStatusStripDot = false;
            StatusStripDotColor = "#64748B";
        }

        var pathLine = string.IsNullOrWhiteSpace(PrimaryExePath) ? "路径：未检测到" : $"路径：{PrimaryExePath}";
        StatusStripTooltip = $"{Name}（{KindLabel}）\n运行状态：{ProcessBadgeText}\n代理状态：{ProxyBadgeText}\n{pathLine}";
    }
}

public record RuleRowVm(string Pattern, string Kind, string Source = "规则组", bool IsAutoGenerated = false)
{
    public bool IsBypass => string.Equals(Kind, "Bypass", StringComparison.OrdinalIgnoreCase);
    public bool CanRemove => !IsAutoGenerated;
}

public sealed record AccountTrafficRowVm(
    string AccountEmail,
    string UpText,
    string DownText,
    string TotalText,
    string DaysText);
