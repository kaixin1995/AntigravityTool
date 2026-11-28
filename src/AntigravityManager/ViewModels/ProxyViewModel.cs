using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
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
    private ClientDiscoveryResult? _lastDiscovery;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isReconnecting;
    [ObservableProperty] private bool _isStopAction;
    [ObservableProperty] private bool _isStarting;
    [ObservableProperty] private string _startButtonText = "启动代理";
    [ObservableProperty] private string _proxyStatusText = "已停止";
    [ObservableProperty] private string _proxyHealthText = "";

    // ----- 目标客户端：Antigravity Desktop & Google Antigravity CLI -----
    [ObservableProperty] private bool _proxyDesktop = true;
    [ObservableProperty] private string _desktopPathInput = "";
    [ObservableProperty] private string _desktopBadgeText = "检测中";
    [ObservableProperty] private string _desktopBadgeKind = "muted"; // success | info | warning | error | muted
    [ObservableProperty] private string _desktopSummaryText = "";
    [ObservableProperty] private string _desktopDetectedDisplay = "";
    [ObservableProperty] private string _desktopDetectedTooltip = "";
    [ObservableProperty] private bool _hasManualDesktopPath;

    [ObservableProperty] private bool _proxyCli = true;
    [ObservableProperty] private string _cliPathInput = "";
    [ObservableProperty] private string _cliBadgeText = "检测中";
    [ObservableProperty] private string _cliBadgeKind = "muted";
    [ObservableProperty] private string _cliSummaryText = "";
    [ObservableProperty] private string _cliDetectedDisplay = "";
    [ObservableProperty] private string _cliDetectedTooltip = "";
    [ObservableProperty] private bool _hasManualCliPath;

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

    // ----- 流量遥测 -----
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
    /// <summary>在异步准备阶段立即同步过渡态（启动中 / 停止中）给仪表盘与侧边栏，避免按钮出现假卡顿。</summary>
    public event Action<ProxyState>? TransitionStateRequested;

    public ProxyViewModel()
    {
        if (AppServices.Proxy is not null)
        {
            AppServices.Proxy.StateChanged += OnStateChanged;
            AppServices.Proxy.HealthMessageChanged += OnHealthMessageChanged;
            AppServices.Proxy.Reconnected += OnReconnected;
            ProxyHealthText = AppServices.Proxy.HealthMessage;
        }
        if (AppServices.TrafficStats is not null)
            AppServices.TrafficStats.Sampled += OnTraffic;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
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

    partial void OnDnsUseTcpRelayChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Dns.UseTcpRelay = value;
        AppServices.SaveConfigInBackground();
        if (IsStopAction) Toast?.Invoke("DNS 中转模式已保存，重启进程代理后生效");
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

        var label = normalized == "http" ? "HTTP（自动启用内置 SOCKS5→HTTP 中转桥）" : "SOCKS5";
        Toast?.Invoke(IsStopAction
            ? $"上游协议已切为 {label}，重启进程代理后生效"
            : $"上游协议已切为 {label}");
    }

    partial void OnProxyDesktopChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Targets.ProxyDesktop = value;
        AppServices.SaveConfigInBackground();
        RebuildComposedRulesPreview();
        if (IsRunning) Toast?.Invoke("Desktop 代理开关已更新，重启代理后生效");
    }

    partial void OnProxyCliChanged(bool value)
    {
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Targets.ProxyCli = value;
        AppServices.SaveConfigInBackground();
        RebuildComposedRulesPreview();
        if (IsRunning) Toast?.Invoke("CLI 代理开关已更新，重启代理后生效");
    }

    partial void OnDesktopPathInputChanged(string value)
    {
        HasManualDesktopPath = !string.IsNullOrWhiteSpace(value);
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Targets.DesktopPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        ClientDiscoveryService.InvalidateCache();
        _ = RunDiscoveryAsync(forceRefresh: true);
    }

    partial void OnCliPathInputChanged(string value)
    {
        HasManualCliPath = !string.IsNullOrWhiteSpace(value);
        if (_loading || AppServices.Config is null) return;
        AppServices.Config.Proxy.Targets.CliPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        ClientDiscoveryService.InvalidateCache();
        _ = RunDiscoveryAsync(forceRefresh: true);
    }

    partial void OnUpstreamHostChanged(string value)
    {
        if (!_loading) RefreshSelfRoutePreview();
    }

    partial void OnUpstreamPortTextChanged(string value)
    {
        if (!_loading) RefreshSelfRoutePreview();
    }

    [RelayCommand]
    public void SetSelfProxyMode(string mode)
    {
        if (AppServices.Config is null) return;
        var normalized = SelfProxyModes.Normalize(mode);
        SelfProxyMode = normalized;
        SelfConnectivityText = "";

        // 同步当前界面上填写的上游配置，避免用户改完端口或协议直接点“上游代理”却仍读旧值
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
            ApplyUiToConfig();
            var options = AppServices.GetSelfProxyOptions();
            var result = await Task.Run(() =>
            {
                AppServices.SaveConfigInBackground();
                return GoogleApiClientFactory.TestGoogleConnectivityAsync(options);
            });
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

    /// <summary>配置在其他页面（设置 / 添加账号弹窗）变更后同步本页自身代理显示。</summary>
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
        ProxyStatusText = s switch
        {
            ProxyState.Started => "运行中",
            ProxyState.Reconnecting => "重连中…",
            ProxyState.Starting => "启动中",
            ProxyState.Stopping => "停止中",
            _ => "已停止",
        };
        if (s == ProxyState.Stopped)
            ProxyHealthText = "";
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

            ProxyDesktop = c.Targets.ProxyDesktop;
            DesktopPathInput = c.Targets.DesktopPath ?? "";
            HasManualDesktopPath = !string.IsNullOrWhiteSpace(DesktopPathInput);

            ProxyCli = c.Targets.ProxyCli;
            CliPathInput = c.Targets.CliPath ?? "";
            HasManualCliPath = !string.IsNullOrWhiteSpace(CliPathInput);

            SelfProxyMode = c.EffectiveSelfProxyMode;

            UpstreamType = string.Equals(c.Upstream.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
            UpstreamHost = c.Upstream.Host;
            UpstreamPortText = c.Upstream.Port.ToString();
            UpstreamUser = c.Upstream.Username;
            UpstreamPassword = c.Upstream.Password;
            AutoReconnect = c.AutoReconnect;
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

            NativeReady = AppServices.NativeBinariesPresent;
            NativeStatusText = NativeReady
                ? $"原生组件已就绪（{AppPaths.NativeBinDirectory}）"
                : "缺少原生组件：请将 netch 的 Redirector.bin / nfapi.dll / nfdriver.sys 放入程序目录 bin\\";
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
        RefreshAccountTraffic();
        _ = RunDiscoveryAsync(forceRefresh: false);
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
        ApplyDiscoveryResult(discovery);

        var foundParts = new List<string>();
        if (discovery.Desktop.IsFound) foundParts.Add($"Desktop（{discovery.Desktop.DetectedPaths.Count} 处）");
        if (discovery.Cli.IsFound) foundParts.Add($"CLI（{discovery.Cli.DetectedPaths.Count} 处）");
        Toast?.Invoke(foundParts.Count > 0
            ? $"扫描完成：已定位 {string.Join("、", foundParts)}"
            : "扫描完成：未发现标准路径安装，可点击「浏览」手动指定程序路径");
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

    private void ApplyDiscoveryResult(ClientDiscoveryResult discovery, ComposedProxyRules? precomputed = null)
    {
        _lastDiscovery = discovery;

        // Desktop 展示
        (DesktopBadgeText, DesktopBadgeKind) = MapDetectionBadge(discovery.Desktop.Status);
        DesktopSummaryText = discovery.Desktop.SourceHint;
        DesktopDetectedDisplay = FormatDetectedDisplay(discovery.Desktop);
        DesktopDetectedTooltip = discovery.Desktop.DetectedPaths.Count > 0
            ? string.Join("\n", discovery.Desktop.DetectedPaths)
            : discovery.Desktop.SourceHint;

        // CLI 展示
        (CliBadgeText, CliBadgeKind) = MapDetectionBadge(discovery.Cli.Status);
        CliSummaryText = discovery.Cli.SourceHint;
        CliDetectedDisplay = FormatDetectedDisplay(discovery.Cli);
        CliDetectedTooltip = discovery.Cli.DetectedPaths.Count > 0
            ? string.Join("\n", discovery.Cli.DetectedPaths)
            : discovery.Cli.SourceHint;

        if (precomputed is not null)
            ApplyComposedRulesPreview(precomputed);
        else
            RebuildComposedRulesPreview();
    }

    private static (string Text, string Kind) MapDetectionBadge(ClientDetectionStatus status) => status switch
    {
        ClientDetectionStatus.AutoDetected => ("自动发现", "success"),
        ClientDetectionStatus.ManualValid => ("手动指定", "info"),
        ClientDetectionStatus.ManualMissing => ("路径无效", "error"),
        _ => ("未检测到", "warning"),
    };

    private static string FormatDetectedDisplay(ClientTargetDiscovery d)
    {
        if (d.DetectedPaths.Count == 0) return "";
        if (d.DetectedPaths.Count == 1) return d.DetectedPaths[0];
        return $"{d.DetectedPaths[0]}  （另有 {d.DetectedPaths.Count - 1} 处）";
    }

    [RelayCommand]
    private void BrowseDesktopPath()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Antigravity 主程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            Title = "选择 Antigravity Desktop / IDE 可执行文件",
        };
        if (dlg.ShowDialog() != true) return;
        DesktopPathInput = dlg.FileName;
        // 若选择的是有效 exe，同步回 Paths 以便切号引擎也能复用
        if (File.Exists(dlg.FileName))
        {
            if (dlg.FileName.Contains("IDE", StringComparison.OrdinalIgnoreCase))
                AppServices.Config.Paths.IdeExecutable = dlg.FileName;
            else
                AppServices.Config.Paths.ClassicExecutable = dlg.FileName;
        }
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        Toast?.Invoke("已手动指定 Antigravity Desktop 路径");
    }

    [RelayCommand]
    private void ResetDesktopPath()
    {
        DesktopPathInput = "";
        AppServices.Config.Proxy.Targets.DesktopPath = null;
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        _ = RunDiscoveryAsync(forceRefresh: true);
        Toast?.Invoke("已恢复 Antigravity Desktop 自动扫描");
    }

    [RelayCommand]
    private void BrowseCliPath()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Google Antigravity CLI (agy.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
            Title = "选择 Google Antigravity CLI（agy.exe）",
        };
        if (dlg.ShowDialog() != true) return;
        CliPathInput = dlg.FileName;
        if (File.Exists(dlg.FileName))
            AppServices.Config.Paths.CliExecutable = dlg.FileName;
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        Toast?.Invoke("已手动指定 Google Antigravity CLI 路径");
    }

    [RelayCommand]
    private void ResetCliPath()
    {
        CliPathInput = "";
        AppServices.Config.Proxy.Targets.CliPath = null;
        ClientDiscoveryService.InvalidateCache();
        AppServices.SaveConfigInBackground();
        _ = RunDiscoveryAsync(forceRefresh: true);
        Toast?.Invoke("已恢复 Google Antigravity CLI 自动扫描");
    }

    private void RebuildComposedRulesPreview()
    {
        if (AppServices.Config is null) return;
        if (_lastDiscovery is null)
        {
            // 避免在 UI 线程同步扫描进程/注册表，统一交由后台发现完成后回填
            _ = RunDiscoveryAsync(forceRefresh: false);
            return;
        }
        var selfPath = AppPaths.ExecutablePath ?? AppPaths.AppBaseDirectory;
        var composed = ProxyRuleComposer.Compose(AppServices.Config.Proxy, _lastDiscovery, selfPath);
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
        Toast?.Invoke("代理与客户端路径配置已保存");
    }

    private void ApplyUiToConfig()
    {
        var c = AppServices.Config.Proxy;
        c.Targets ??= new ProxyTargetsConfig();
        c.Targets.ProxyDesktop = ProxyDesktop;
        c.Targets.DesktopPath = string.IsNullOrWhiteSpace(DesktopPathInput) ? null : DesktopPathInput.Trim();
        c.Targets.ProxyCli = ProxyCli;
        c.Targets.CliPath = string.IsNullOrWhiteSpace(CliPathInput) ? null : CliPathInput.Trim();
        c.SetSelfProxyMode(SelfProxyMode);

        c.Upstream.Type = IsUpstreamHttp ? "http" : "socks5";
        c.Upstream.Host = UpstreamHost.Trim();
        c.Upstream.Port = int.TryParse(UpstreamPortText, out var p) && p is > 0 and < 65536 ? p : 1080;
        c.Upstream.Username = UpstreamUser;
        c.Upstream.Password = UpstreamPassword;
        c.AutoReconnect = AutoReconnect;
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

        // 1. 仅在 UI 线程做微秒级内存字段回填并立即切换过渡态，绝不在 UI 线程执行磁盘写入/规则编译/扫描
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
                var discovery = ClientDiscoveryService.Discover(cfg);
                var composed = ProxyRuleComposer.Compose(c, discovery, selfPath);
                var handle = composed.Handle.Select(r => r.Pattern).ToList();
                var bypass = composed.Bypass.Select(r => r.Pattern).ToList();
                var errors = handle.Count > 0
                    ? RuleValidator.ValidateRuleSet(ruleSetName, handle, bypass)
                    : [];
                return (discovery, composed, handle, bypass, errors);
            });

            ApplyDiscoveryResult(prep.discovery, prep.composed);

            // 若用户手动填了路径但文件不存在，提前给出友好提示
            if (c.Targets.ProxyDesktop && prep.discovery.Desktop.Status == ClientDetectionStatus.ManualMissing)
            {
                Toast?.Invoke($"Antigravity Desktop 手动路径不存在：{c.Targets.DesktopPath}");
                return;
            }
            if (c.Targets.ProxyCli && prep.discovery.Cli.Status == ClientDetectionStatus.ManualMissing)
            {
                Toast?.Invoke($"Google Antigravity CLI 手动路径不存在：{c.Targets.CliPath}");
                return;
            }

            if (prep.handle.Count == 0)
            {
                Toast?.Invoke("请至少启用一个进程代理目标（Desktop / CLI）或添加自定义 Handle 规则；若仅需本程序自身代理，选择「上游代理」即可直接生效，无需启动进程代理");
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

            var enabledNames = new List<string>();
            if (c.Targets.ProxyDesktop) enabledNames.Add("Desktop");
            if (c.Targets.ProxyCli) enabledNames.Add("CLI");
            var label = enabledNames.Count > 0 ? $"（目标：{string.Join(" + ", enabledNames)}）" : "";
            var bridgeNotes = new List<string>();
            if (AppServices.Proxy.IsHttpRelayActive) bridgeNotes.Add("HTTP中转");
            if (AppServices.Proxy.IsDnsTcpRelayActive) bridgeNotes.Add("TCP/DoH DNS中转");
            var bridgeSuffix = bridgeNotes.Count > 0 ? $" · 已启用 {string.Join(" + ", bridgeNotes)}" : "";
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
            // 立刻归零速率显示并让 UI 保持完全流畅，把耗时的磁盘 Flush 与原生 aio_free 全部放到后台线程执行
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
        ApplyUiToConfig();
        var c = AppServices.Config.Proxy.Upstream;
        var upstream = new UpstreamSettings(c.Host, c.Port, c.Username, c.Password, c.Type);
        TestResult = upstream.IsHttp ? "正在测试 HTTP CONNECT 隧道…" : "正在测试 SOCKS5 握手与 UDP 能力…";
        TestSucceeded = false;
        try
        {
            var probe = await Task.Run(() =>
            {
                AppServices.SaveConfigInBackground();
                return Socks5UpstreamProber.Default.ProbeAsync(upstream, CancellationToken.None);
            });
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
