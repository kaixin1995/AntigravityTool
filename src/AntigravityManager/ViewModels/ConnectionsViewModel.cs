using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Tools;
using Core.Proxy.Controller;
using Core.Proxy.Monitor;
using Core.Proxy.Stats;

namespace AntigravityManager.App.ViewModels;

public sealed partial class PlatformExitCardVm : ObservableObject
{
    public string PlatformKey { get; }
    public string PlatformName { get; }
    public Brush AccentBrush { get; }
    public Thickness CardMargin { get; }

    [ObservableProperty] private string _statusBadgeText = "待检测";
    [ObservableProperty] private string _statusKind = "muted";
    [ObservableProperty] private string _exitIpDisplay = "正在准备自动检测…";
    [ObservableProperty] private string _regionDisplay = "";
    [ObservableProperty] private string _routeChainDisplay = "将经当前代理配置自动测试真实落地出口";
    [ObservableProperty] private string _statusDetailText = "支持自动识别下游分流规则与实际出口国家/地区";
    [ObservableProperty] private string _detailTooltip = "进入页面后会自动检测三大 AI 平台实际走哪个代理出口出去，也可点击右上角手动重测";

    public PlatformExitCardVm(string key, string name, string accentHex, Thickness cardMargin)
    {
        PlatformKey = key;
        PlatformName = name;
        AccentBrush = ConnectionsViewModel.CreateFrozenBrush(accentHex);
        CardMargin = cardMargin;
    }

    public void SetProbing(string viaSummary)
    {
        StatusBadgeText = "探测中…";
        StatusKind = "info";
        ExitIpDisplay = "正在握手…";
        RegionDisplay = "";
        RouteChainDisplay = viaSummary;
        StatusDetailText = "正在经代理建立 TLS 隧道并查询落地出口…";
    }

    public void ApplyResult(PlatformExitRouteResult r)
    {
        if (r.Success)
        {
            if (r.HasRouteSplitWarning)
            {
                StatusBadgeText = "分流告警";
                StatusKind = "warning";
            }
            else
            {
                StatusBadgeText = $"{r.LatencyMs} ms";
                StatusKind = "success";
            }
            ExitIpDisplay = !string.IsNullOrWhiteSpace(r.ExitIp) ? r.ExitIp : "隧道已连通";
            RegionDisplay = !string.IsNullOrWhiteSpace(r.CountryDisplay)
                ? (!string.IsNullOrWhiteSpace(r.EdgeColo) ? $"{r.CountryDisplay} · {r.EdgeColo}" : r.CountryDisplay)
                : (r.EdgeColo ?? "");
        }
        else
        {
            StatusBadgeText = "不可达";
            StatusKind = "error";
            ExitIpDisplay = "连接失败";
            RegionDisplay = "";
        }

        RouteChainDisplay = !string.IsNullOrWhiteSpace(r.DownstreamNodeChain)
            ? $"{r.ViaProxySummary} · 节点: {r.DownstreamNodeChain}"
            : r.ViaProxySummary;

        StatusDetailText = r.StatusMessage;

        var tipLines = new List<string>
        {
            $"平台：{r.PlatformName}",
            $"探测域名：{r.TargetDomain}:443",
            $"代理路径：{r.ViaProxySummary}",
        };
        if (!string.IsNullOrWhiteSpace(r.DownstreamNodeChain))
            tipLines.Add($"下游命中节点：{r.DownstreamNodeChain}");
        if (!string.IsNullOrWhiteSpace(r.ExitIp))
            tipLines.Add($"公网出口 IP：{r.ExitIp}");
        if (!string.IsNullOrWhiteSpace(r.CountryDisplay))
            tipLines.Add($"出口国家/地区：{r.CountryDisplay}" + (string.IsNullOrWhiteSpace(r.EdgeColo) ? "" : $"（边缘机房 {r.EdgeColo}）"));
        if (r.HasRouteSplitWarning && !string.IsNullOrWhiteSpace(r.RouteSplitWarning))
            tipLines.Add($"风控告警：{r.RouteSplitWarning}");
        tipLines.Add($"耗时：{r.LatencyMs} ms");
        tipLines.Add($"状态：{r.StatusMessage}");
        DetailTooltip = string.Join('\n', tipLines);
    }
}

public sealed partial class ConnectionRowVm : ObservableObject
{
    private static readonly Brush BrushAntigravity = ConnectionsViewModel.CreateFrozenBrush("#7C6CFF");
    private static readonly Brush BrushClaude = ConnectionsViewModel.CreateFrozenBrush("#D97757");
    private static readonly Brush BrushCodex = ConnectionsViewModel.CreateFrozenBrush("#10A37F");
    private static readonly Brush BrushGenericAi = ConnectionsViewModel.CreateFrozenBrush("#64748B");

    private static readonly Brush BrushRouteProxy = ConnectionsViewModel.CreateFrozenBrush("#10B981");
    private static readonly Brush BrushRouteAppLocal = ConnectionsViewModel.CreateFrozenBrush("#F59E0B");
    private static readonly Brush BrushRouteDirect = ConnectionsViewModel.CreateFrozenBrush("#EF4444");

    public long Id { get; }
    public string StableKey { get; }
    public string AiFamily { get; }
    public ConnectionRouteKind RouteKind { get; }
    public TrackedConnectionState State { get; }
    public bool IsTelemetry { get; }
    public string TelemetryTooltip { get; }
    public string TimeText { get; }
    public Brush FamilyBrush { get; }
    public string ProcessNameText { get; }
    public string PidSubText { get; }
    public string PrimaryTargetText { get; }
    public string SecondaryTargetText { get; }
    public string ViaProxyText { get; }
    public Brush RouteBrush { get; }
    public string DownstreamChainText { get; }
    public string TrafficPrimaryText { get; }
    public string TrafficSubText { get; }
    public string StateBadgeText { get; }
    public string StateKind { get; }
    public bool IsDirectUnproxied => RouteKind == ConnectionRouteKind.DirectPublic;
    public string LatencySubText { get; }
    public string RowTooltip { get; }
    public string SearchCorpus { get; }

    // 点击展开后可见的完整可复制详情字段
    public string DetailProcessFullText { get; }
    public string DetailExePathText { get; }
    public string DetailTargetFullText { get; }
    public string DetailRouteFullText { get; }
    public string DetailMetricsText { get; }
    public string CopyableSummary { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandGlyph))]
    private bool _isExpanded;

    public string ExpandGlyph => IsExpanded ? "▾" : "▸";

    public ConnectionRowVm(TrackedConnectionSnapshot s, bool isExpanded = false)
    {
        Id = s.Id;
        StableKey = s.Id < 1_000_000_000L
            ? $"relay:{s.Id}"
            : $"ext:{s.ProcessPid}:{s.RouteKind}:{s.TargetHost}:{s.TargetPort}:{s.TargetDomain}";
        _isExpanded = isExpanded;
        AiFamily = s.AiFamily;
        RouteKind = s.RouteKind;
        State = s.State;
        IsTelemetry = s.IsTelemetry;
        TelemetryTooltip = s.TelemetryDescription ?? "客户端遥测 / 特性开关上报";
        TimeText = s.StartedAt.ToLocalTime().ToString("HH:mm:ss");

        FamilyBrush = ResolveFamilyBrush(s.AiFamily);

        ProcessNameText = s.ProcessLabel;
        PidSubText = s.ProcessPid > 0 ? $"PID {s.ProcessPid} · {s.AiFamily}" : s.AiFamily;

        bool hasDistinctDomain = !string.IsNullOrWhiteSpace(s.TargetDomain)
                                 && !string.Equals(s.TargetDomain, s.TargetHost, StringComparison.OrdinalIgnoreCase);
        PrimaryTargetText = !string.IsNullOrWhiteSpace(s.TargetDomain)
            ? (s.TargetDomain.Contains(':') ? s.TargetDomain : $"{s.TargetDomain}:{s.TargetPort}")
            : $"{s.TargetHost}:{s.TargetPort}";
        SecondaryTargetText = hasDistinctDomain && !s.TargetDomain!.Contains(':') ? $"远端 IP: {s.TargetHost}" : "";

        ViaProxyText = s.ViaProxyEndpoint;
        RouteBrush = s.RouteKind switch
        {
            ConnectionRouteKind.TransparentProxy => BrushRouteProxy,
            ConnectionRouteKind.AppLocalProxy => BrushRouteAppLocal,
            _ => BrushRouteDirect,
        };

        DownstreamChainText = !string.IsNullOrWhiteSpace(s.DownstreamNodeChain)
            ? $"节点: {s.DownstreamNodeChain}"
            : (s.ErrorNote ?? "");

        bool hasBytes = s.UploadedBytes > 0 || s.DownloadedBytes > 0;
        bool isFlowing = s.DownBytesPerSec >= 10 || s.UpBytesPerSec >= 10;
        if (isFlowing)
        {
            TrafficPrimaryText = s.DownBytesPerSec >= s.UpBytesPerSec
                ? $"↓ {TrafficStatsService.FormatBytes(s.DownBytesPerSec)}"
                : $"↑ {TrafficStatsService.FormatBytes(s.UpBytesPerSec)}";
            ulong totalBytes = (ulong)Math.Max(0, s.UploadedBytes) + (ulong)Math.Max(0, s.DownloadedBytes);
            TrafficSubText = $"共 {TrafficStatsService.FormatBytesStatic(totalBytes)}";
        }
        else if (hasBytes)
        {
            TrafficPrimaryText = $"↓ {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.DownloadedBytes))}";
            TrafficSubText = $"↑ {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.UploadedBytes))}";
        }
        else
        {
            TrafficPrimaryText = "—";
            TrafficSubText = "";
        }

        (StateBadgeText, StateKind) = s.State switch
        {
            TrackedConnectionState.Connecting => ("握手中", "warning"),
            TrackedConnectionState.Active => s.RouteKind switch
            {
                ConnectionRouteKind.TransparentProxy => ("代理中", "success"),
                ConnectionRouteKind.AppLocalProxy => ("自带代理", "warning"),
                _ => ("未走代理", "error"),
            },
            TrackedConnectionState.Failed => ("失败", "error"),
            _ => ("已完成", "muted"),
        };

        LatencySubText = s.ConnectLatencyMs.HasValue ? $"{s.ConnectLatencyMs.Value} ms" : "";

        var tip = new List<string>
        {
            $"发起时间：{s.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            $"归属程序：{s.ProcessLabel}" + (s.ProcessPid > 0 ? $" (PID {s.ProcessPid})" : ""),
            $"目标地址：{s.DisplayTarget}",
            $"出站通道：{s.ViaProxyEndpoint}",
        };
        if (!string.IsNullOrWhiteSpace(s.DownstreamNodeChain))
            tip.Add($"下游命中节点：{s.DownstreamNodeChain}");
        if (hasBytes)
            tip.Add($"累计流量：上行 {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.UploadedBytes))} / 下行 {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.DownloadedBytes))}");
        if (isFlowing)
            tip.Add($"实时速率：上行 {TrafficStatsService.FormatBytes(s.UpBytesPerSec)} / 下行 {TrafficStatsService.FormatBytes(s.DownBytesPerSec)}");
        if (s.ConnectLatencyMs.HasValue)
            tip.Add($"代理握手延迟：{s.ConnectLatencyMs.Value} ms");
        if (s.ClosedAt.HasValue)
            tip.Add($"结束时间：{s.ClosedAt.Value.ToLocalTime():HH:mm:ss}");
        if (!string.IsNullOrWhiteSpace(s.TelemetryDescription))
            tip.Add($"遥测识别：{s.TelemetryDescription}");
        if (!string.IsNullOrWhiteSpace(s.ProcessExePath))
            tip.Add($"程序路径：{s.ProcessExePath}");
        if (!string.IsNullOrWhiteSpace(s.ErrorNote))
            tip.Add($"备注：{s.ErrorNote}");
        RowTooltip = string.Join('\n', tip);
        CopyableSummary = RowTooltip;

        DetailProcessFullText = s.ProcessPid > 0
            ? $"{s.ProcessLabel}（PID {s.ProcessPid} · 分类：{s.AiFamily}）"
            : $"{s.ProcessLabel}（分类：{s.AiFamily}）";
        DetailExePathText = !string.IsNullOrWhiteSpace(s.ProcessExePath)
            ? s.ProcessExePath
            : "（未捕获进程路径：可能已退出或由中转桥按域名归属）";
        DetailTargetFullText = s.IsTelemetry
            ? $"{s.DisplayTarget}  [遥测：{s.TelemetryDescription}]"
            : s.DisplayTarget;
        var routeParts = new List<string> { s.ViaProxyEndpoint };
        if (!string.IsNullOrWhiteSpace(s.DownstreamNodeChain))
            routeParts.Add($"下游命中节点：{s.DownstreamNodeChain}");
        if (!string.IsNullOrWhiteSpace(s.ErrorNote))
            routeParts.Add($"说明：{s.ErrorNote}");
        DetailRouteFullText = string.Join("  |  ", routeParts);

        var metricParts = new List<string>
        {
            $"发起 {s.StartedAt.ToLocalTime():HH:mm:ss}",
            $"状态 {StateBadgeText}",
        };
        if (s.ClosedAt.HasValue) metricParts.Add($"结束 {s.ClosedAt.Value.ToLocalTime():HH:mm:ss}");
        if (s.ConnectLatencyMs.HasValue) metricParts.Add($"握手 {s.ConnectLatencyMs.Value} ms");
        if (hasBytes)
            metricParts.Add($"上行 {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.UploadedBytes))} / 下行 {TrafficStatsService.FormatBytesStatic((ulong)Math.Max(0, s.DownloadedBytes))}");
        if (isFlowing)
            metricParts.Add($"速率 ↑{TrafficStatsService.FormatBytes(s.UpBytesPerSec)} ↓{TrafficStatsService.FormatBytes(s.DownBytesPerSec)}");
        DetailMetricsText = string.Join("  ·  ", metricParts);

        SearchCorpus = $"{s.AiFamily} {s.ProcessLabel} {s.ProcessExePath} {s.ProcessPid} {s.TargetDomain} {s.TargetHost}:{s.TargetPort} {s.ViaProxyEndpoint} {s.DownstreamNodeChain} {StateBadgeText} {(s.IsTelemetry ? "遥测 telemetry" : "")}";
    }

    private static Brush ResolveFamilyBrush(string? family)
    {
        if (string.IsNullOrWhiteSpace(family)) return BrushGenericAi;
        return family switch
        {
            "Antigravity" => BrushAntigravity,
            "Claude" => BrushClaude,
            "Codex" => BrushCodex,
            _ => LookupPluginBrush(family),
        };
    }

    private static Brush LookupPluginBrush(string family)
    {
        var tool = ToolPluginRegistry.GetAllAvailableManifests(AppServices.Config)
            .FirstOrDefault(m => string.Equals(m.FamilyName, family, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(m.Name, family, StringComparison.OrdinalIgnoreCase));
        if (tool is not null && !string.IsNullOrWhiteSpace(tool.AccentColor))
        {
            try { return ConnectionsViewModel.CreateFrozenBrush(tool.AccentColor); }
            catch { }
        }
        return BrushGenericAi;
    }
}

public partial class ConnectionsViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer? _pollTimer;
    private readonly Action<ProxyState>? _proxyStateHandler;
    private readonly Action? _pluginsChangedHandler;
    private List<ToolExitProbeBlueprint> _activeProbes = new();
    private HashSet<string> _knownFamilies = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _activePageCts;
    private DateTimeOffset _lastAutoRouteProbeAt = DateTimeOffset.MinValue;
    private IReadOnlyList<TrackedConnectionSnapshot> _latestRawSnapshots = Array.Empty<TrackedConnectionSnapshot>();
    private bool _isPageActive;
    private int _refreshing;
    private int _disposed;

    [ObservableProperty] private bool _isProxyActive;
    [ObservableProperty] private string _proxyModeBadgeText = "透明代理未开启";
    [ObservableProperty] private string _autoRefreshBadgeText = "实时刷新 · 1s";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanProbeRoutes))]
    [NotifyPropertyChangedFor(nameof(ProbeButtonText))]
    private bool _isProbingRoutes;

    [ObservableProperty] private string _exitRouteSubtitle = "每秒自动刷新已安装 AI 插件进程连接与实时流量，自动检测各平台真实落地出口 IP 与下游分流节点";
    [ObservableProperty] private int _platformRouteColumns = 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseButtonText))]
    private bool _isPaused;

    [ObservableProperty] private string _filterKey = "all";
    [ObservableProperty] private string _selectedFamilyFilter = "全部程序";
    [ObservableProperty] private string _searchKeyword = "";

    // 表头与行共享的可自由拖拽列宽（支持表头 GridSplitter 实时拉宽展开）
    [ObservableProperty] private GridLength _colTimeWidth = new(82);
    [ObservableProperty] private GridLength _colProcWidth = new(146);
    [ObservableProperty] private GridLength _colTargetWidth = new(1.25, GridUnitType.Star);
    [ObservableProperty] private GridLength _colRouteWidth = new(1.15, GridUnitType.Star);
    [ObservableProperty] private GridLength _colTrafficWidth = new(130);
    [ObservableProperty] private GridLength _colStateWidth = new(88);

    private string? _expandedRowKey;

    [ObservableProperty] private int _activeConnectionCount;
    [ObservableProperty] private int _totalCapturedCount;
    [ObservableProperty] private int _telemetryConnectionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDirectUnproxied))]
    [NotifyPropertyChangedFor(nameof(HasBypassConnections))]
    private int _directUnproxiedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAppLocalProxy))]
    [NotifyPropertyChangedFor(nameof(HasBypassConnections))]
    private int _appLocalProxyCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBypassConnections))]
    private int _directBypassCount;

    [ObservableProperty] private bool _isHijackingBypass;
    [ObservableProperty] private bool _hasConnections;
    [ObservableProperty] private string _emptyStateTitle = "暂无匹配的连接记录";
    [ObservableProperty] private string _emptyStateHint = "开启「进程代理」后，受控 AI 客户端发起的每一次连接（含 TLS SNI 域名、经由代理端口、下游节点与实时网速）都会在此每秒自动刷新。";

    public bool CanProbeRoutes => !IsProbingRoutes;
    public string ProbeButtonText => IsProbingRoutes ? "正在检测出口…" : "重测出口线路";
    public string PauseButtonText => IsPaused ? "继续刷新" : "暂停刷新";
    public bool HasDirectUnproxied => DirectUnproxiedCount > 0;
    public bool HasAppLocalProxy => AppLocalProxyCount > 0;
    public bool HasBypassConnections => DirectBypassCount > 0;

    public ObservableCollection<string> FamilyFilterOptions { get; } = new();

    public ObservableCollection<PlatformExitCardVm> PlatformRoutes { get; } = new();
    public ObservableCollection<ConnectionRowVm> FilteredConnections { get; } = new();

    public event Action<string>? Toast;
    public Func<Task>? StartProxyHandler { get; set; }

    public ConnectionsViewModel()
    {
        RebuildFromInstalledPlugins();

        SyncProxyStateBanner();

        _pluginsChangedHandler = () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            RebuildFromInstalledPlugins();
            _lastAutoRouteProbeAt = DateTimeOffset.MinValue;
            ApplyFilterToSnapshot();
        });
        AppServices.PluginsChanged += _pluginsChangedHandler;

        if (AppServices.Proxy is not null)
        {
            _proxyStateHandler = st => Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                SyncProxyStateBanner();
                if (st is ProxyState.Started or ProxyState.Stopped)
                    _lastAutoRouteProbeAt = DateTimeOffset.MinValue;
            });
            AppServices.Proxy.StateChanged += _proxyStateHandler;
        }

        if (Application.Current is not null)
        {
            _pollTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _pollTimer.Tick += async (_, _) =>
            {
                if (_isPageActive && !IsPaused)
                    await RefreshSnapshotAsync().ConfigureAwait(true);
            };
        }
    }

    public void RebuildFromInstalledPlugins()
    {
        var installed = AppServices.GetInstalledTools();
        _activeProbes = installed
            .Where(t => t.ExitProbe is not null)
            .Select(t => t.ExitProbe!)
            .ToList();

        PlatformRoutes.Clear();
        int count = _activeProbes.Count;
        PlatformRouteColumns = count switch
        {
            <= 1 => 1,
            2 => 2,
            _ => 3,
        };

        for (int i = 0; i < count; i++)
        {
            var probe = _activeProbes[i];
            int col = i % PlatformRouteColumns;
            double left = col == 0 ? 0 : 4;
            double right = col == PlatformRouteColumns - 1 ? 0 : 4;
            double bottom = count > PlatformRouteColumns ? 8 : 0;
            PlatformRoutes.Add(new PlatformExitCardVm(
                probe.PlatformKey,
                probe.PlatformName,
                probe.AccentColor,
                new Thickness(left, 0, right, bottom)));
        }

        _knownFamilies = new HashSet<string>(
            installed.Select(t => t.FamilyName).Where(f => !string.IsNullOrWhiteSpace(f)),
            StringComparer.OrdinalIgnoreCase);

        var prevSelected = SelectedFamilyFilter;
        FamilyFilterOptions.Clear();
        FamilyFilterOptions.Add("全部程序");
        foreach (var fam in installed.Select(t => t.FamilyName).Distinct(StringComparer.OrdinalIgnoreCase))
            FamilyFilterOptions.Add(fam);
        FamilyFilterOptions.Add("其他进程");

        SelectedFamilyFilter = FamilyFilterOptions.Contains(prevSelected) ? prevSelected : "全部程序";
    }

    internal static Brush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex)!;
        brush.Freeze();
        return brush;
    }

    public void SetActive(bool active)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_isPageActive == active)
        {
            if (active && !IsPaused && _pollTimer is { IsEnabled: false })
                _pollTimer.Start();
            return;
        }

        _isPageActive = active;
        SyncProxyStateBanner();

        try { _activePageCts?.Cancel(); } catch { }
        try { _activePageCts?.Dispose(); } catch { }
        _activePageCts = null;

        if (active)
        {
            if (!IsPaused)
                _pollTimer?.Start();
            _ = RefreshSnapshotAsync();

            if (Application.Current is not null)
            {
                var cts = new CancellationTokenSource();
                _activePageCts = cts;
                _ = RunPageAutoProbeLoopAsync(cts.Token);
            }
        }
        else
        {
            _pollTimer?.Stop();
        }
    }

    private async Task RunPageAutoProbeLoopAsync(CancellationToken ct)
    {
        try
        {
            // 停留满 250ms 后自动触发出口检测（避免排版单元测试或快速划过菜单时发起真实请求）
            await Task.Delay(250, ct).ConfigureAwait(true);
            while (!ct.IsCancellationRequested && _isPageActive)
            {
                if (!IsPaused && !IsProbingRoutes && (DateTimeOffset.UtcNow - _lastAutoRouteProbeAt) >= TimeSpan.FromSeconds(45))
                {
                    await ProbeExitRoutesCoreAsync(showToast: false).ConfigureAwait(true);
                }
                await Task.Delay(3000, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void SyncProxyStateBanner()
    {
        var proxy = AppServices.Proxy;
        var up = AppServices.Config?.Proxy?.Upstream;
        string upText = up is not null ? $"{up.Type.ToUpperInvariant()} {up.Host}:{up.Port}" : "未配置";

        if (proxy is not null && proxy.State == ProxyState.Started)
        {
            IsProxyActive = true;
            ProxyModeBadgeText = proxy.ActiveRelayPort is > 0
                ? "透明代理运行中"
                : "驱动直通运行中";
        }
        else if (proxy is not null && proxy.State == ProxyState.Reconnecting)
        {
            IsProxyActive = false;
            ProxyModeBadgeText = "代理重连中…";
        }
        else
        {
            IsProxyActive = false;
            ProxyModeBadgeText = $"透明代理未开启（上游 {upText}）";
        }
    }

    partial void OnSearchKeywordChanged(string value) => ApplyFilterToSnapshot();
    partial void OnSelectedFamilyFilterChanged(string value) => ApplyFilterToSnapshot();

    [RelayCommand]
    private void SetFilter(string? key)
    {
        FilterKey = string.IsNullOrWhiteSpace(key) ? "all" : key.Trim().ToLowerInvariant();
        ApplyFilterToSnapshot();
    }

    [RelayCommand]
    private void ToggleExpandRow(ConnectionRowVm? row)
    {
        if (row is null) return;
        bool willExpand = !row.IsExpanded;
        _expandedRowKey = willExpand ? row.StableKey : null;
        foreach (var item in FilteredConnections)
            item.IsExpanded = willExpand && string.Equals(item.StableKey, _expandedRowKey, StringComparison.Ordinal);
    }

    [RelayCommand]
    private void CopyRowDetail(ConnectionRowVm? row)
    {
        if (row is null) return;
        try
        {
            Clipboard.SetText(row.CopyableSummary);
            Toast?.Invoke("已复制该条连接的完整详情到剪贴板");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"复制失败：{ex.Message}");
        }
    }

    [RelayCommand]
    private void ResetColumnWidths()
    {
        ColTimeWidth = new GridLength(82);
        ColProcWidth = new GridLength(146);
        ColTargetWidth = new GridLength(1.25, GridUnitType.Star);
        ColRouteWidth = new GridLength(1.15, GridUnitType.Star);
        ColTrafficWidth = new GridLength(130);
        ColStateWidth = new GridLength(88);
    }

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        if (IsPaused)
        {
            _pollTimer?.Stop();
            AutoRefreshBadgeText = "已暂停自动刷新";
            Toast?.Invoke("已暂停连接监控自动刷新");
        }
        else
        {
            AutoRefreshBadgeText = $"自动刷新 · {DateTime.Now:HH:mm:ss}";
            if (_isPageActive) _pollTimer?.Start();
            _ = RefreshSnapshotAsync(forceEvenIfPaused: true);
            Toast?.Invoke("已恢复每秒实时监控");
        }
    }

    [RelayCommand]
    private void ClearHistory()
    {
        AppServices.ConnectionTracker?.Clear();
        _ = RefreshSnapshotAsync(forceEvenIfPaused: true);
        Toast?.Invoke("已清空历史代理连接记录");
    }

    [RelayCommand]
    private Task RefreshNowAsync() => RefreshSnapshotAsync(forceEvenIfPaused: true);

    [RelayCommand]
    private async Task RestartBypassClientsAsync()
    {
        if (IsHijackingBypass) return;
        var bypassed = _latestRawSnapshots
            .Where(x => x.RouteKind != ConnectionRouteKind.TransparentProxy)
            .ToList();
        if (bypassed.Count == 0)
        {
            Toast?.Invoke("当前没有检测到旁路 AI 连接");
            return;
        }

        IsHijackingBypass = true;
        try
        {
            Func<Task> startProxy = StartProxyHandler ?? (() => Task.CompletedTask);
            await AntigravityManager.App.Services.ClientLauncherService
                .RestartBypassedDesktopClientsAsync(bypassed, startProxy, msg => Toast?.Invoke(msg))
                .ConfigureAwait(true);

            await Task.Delay(900).ConfigureAwait(true);
            await RefreshSnapshotAsync(forceEvenIfPaused: true).ConfigureAwait(true);
        }
        finally
        {
            IsHijackingBypass = false;
        }
    }

    [RelayCommand]
    public Task ProbeExitRoutesAsync() => ProbeExitRoutesCoreAsync(showToast: true);

    private async Task ProbeExitRoutesCoreAsync(bool showToast)
    {
        if (IsProbingRoutes) return;
        var upCfg = AppServices.Config?.Proxy?.Upstream;
        if (upCfg is null || string.IsNullOrWhiteSpace(upCfg.Host) || upCfg.Port is <= 0 or > 65535)
        {
            if (showToast)
                Toast?.Invoke("请先在「进程代理」页填写有效的上游代理地址与端口");
            return;
        }

        IsProbingRoutes = true;
        _lastAutoRouteProbeAt = DateTimeOffset.UtcNow;
        try
        {
            var upstream = new UpstreamSettings(upCfg.Host.Trim(), upCfg.Port, upCfg.Username ?? "", upCfg.Password ?? "", upCfg.Type ?? "socks5");
            int? relayPort = AppServices.Proxy?.State == ProxyState.Started ? AppServices.Proxy.ActiveRelayPort : null;
            string viaHint = relayPort is > 0
                ? $"透明代理桥 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}"
                : $"上游配置 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}";

            foreach (var card in PlatformRoutes)
                card.SetProbing(viaHint);

            var results = await AiExitRouteProber.ProbePluginsAsync(_activeProbes, upstream, relayPort).ConfigureAwait(true);
            foreach (var res in results)
            {
                var card = PlatformRoutes.FirstOrDefault(c => string.Equals(c.PlatformKey, res.PlatformKey, StringComparison.OrdinalIgnoreCase));
                card?.ApplyResult(res);
            }

            int okCount = results.Count(r => r.Success);
            ExitRouteSubtitle = $"出口检测 {DateTime.Now:HH:mm:ss}（每 45s 自动复检） · {okCount}/{results.Count} 个已安装平台可达（{viaHint}）";
            if (showToast)
            {
                Toast?.Invoke(okCount == results.Count
                    ? $"已安装的 {results.Count} 个 AI 平台出口线路检测完成"
                    : $"出口检测完成：{okCount}/{results.Count} 个平台可达");
            }

            await RefreshSnapshotAsync(forceEvenIfPaused: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (showToast)
                Toast?.Invoke($"检测出口线路失败：{ex.Message}");
        }
        finally
        {
            IsProbingRoutes = false;
        }
    }

    public async Task RefreshSnapshotAsync(bool forceEvenIfPaused = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (IsPaused && !forceEvenIfPaused) return;
        if (AppServices.ConnectionTracker is null) return;
        if (Interlocked.Exchange(ref _refreshing, 1) != 0) return;

        try
        {
            SyncProxyStateBanner();
            bool proxyRunning = AppServices.Proxy?.State == ProxyState.Started;
            int? relayPort = proxyRunning ? AppServices.Proxy?.ActiveRelayPort : null;
            int upPort = AppServices.Config?.Proxy?.Upstream?.Port ?? 1080;

            var snapshots = await AppServices.ConnectionTracker
                .CaptureEnrichedSnapshotsAsync(proxyRunning, relayPort, upPort)
                .ConfigureAwait(true);

            if (Volatile.Read(ref _disposed) != 0) return;
            LoadSnapshotsForView(snapshots);
            if (!IsPaused)
                AutoRefreshBadgeText = $"自动刷新 · {DateTime.Now:HH:mm:ss}";
        }
        catch
        {
            // 界面轮询静默容错
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    /// <summary>将快照列表同步至界面视图并应用当前筛选条件（同时供排版单测直接注入极限样本）。</summary>
    public void LoadSnapshotsForView(IReadOnlyList<TrackedConnectionSnapshot> snapshots)
    {
        _latestRawSnapshots = snapshots ?? Array.Empty<TrackedConnectionSnapshot>();
        TotalCapturedCount = _latestRawSnapshots.Count;
        ActiveConnectionCount = _latestRawSnapshots.Count(x => x.State is TrackedConnectionState.Active or TrackedConnectionState.Connecting);
        DirectUnproxiedCount = _latestRawSnapshots.Count(x => x.RouteKind == ConnectionRouteKind.DirectPublic);
        AppLocalProxyCount = _latestRawSnapshots.Count(x => x.RouteKind == ConnectionRouteKind.AppLocalProxy);
        DirectBypassCount = DirectUnproxiedCount + AppLocalProxyCount;
        TelemetryConnectionCount = _latestRawSnapshots.Count(x => x.IsTelemetry);
        ApplyFilterToSnapshot();
    }

    private void ApplyFilterToSnapshot()
    {
        var query = (SearchKeyword ?? "").Trim();
        IEnumerable<TrackedConnectionSnapshot> seq = _latestRawSnapshots;

        // 1. 按代理路径/运行状态筛选
        seq = FilterKey switch
        {
            "proxied" => seq.Where(x => x.RouteKind == ConnectionRouteKind.TransparentProxy),
            "direct" => seq.Where(x => x.RouteKind == ConnectionRouteKind.DirectPublic),
            "applocal" => seq.Where(x => x.RouteKind == ConnectionRouteKind.AppLocalProxy),
            "telemetry" => seq.Where(x => x.IsTelemetry),
            "active" => seq.Where(x => x.State is TrackedConnectionState.Active or TrackedConnectionState.Connecting),
            "bypass" => seq.Where(x => x.RouteKind != ConnectionRouteKind.TransparentProxy),
            _ => seq,
        };

        // 2. 叠加按已安装 AI 插件家族交叉筛选
        if (string.Equals(SelectedFamilyFilter, "其他进程", StringComparison.Ordinal))
        {
            seq = seq.Where(x => !_knownFamilies.Contains(x.AiFamily));
        }
        else if (!string.IsNullOrWhiteSpace(SelectedFamilyFilter)
                 && !string.Equals(SelectedFamilyFilter, "全部程序", StringComparison.Ordinal))
        {
            seq = seq.Where(x => string.Equals(x.AiFamily, SelectedFamilyFilter, StringComparison.OrdinalIgnoreCase));
        }

        var rows = seq.Select(s =>
        {
            var r = new ConnectionRowVm(s);
            if (_expandedRowKey is not null && string.Equals(r.StableKey, _expandedRowKey, StringComparison.Ordinal))
                r.IsExpanded = true;
            return r;
        }).ToList();
        if (!string.IsNullOrEmpty(query))
        {
            rows = rows
                .Where(r => r.SearchCorpus.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        FilteredConnections.Clear();
        foreach (var row in rows)
            FilteredConnections.Add(row);

        HasConnections = FilteredConnections.Count > 0;
        if (!HasConnections)
        {
            if (FilterKey == "direct" && DirectUnproxiedCount == 0)
            {
                EmptyStateTitle = "太棒了！当前没有未走代理的直连公网连接";
                EmptyStateHint = "所有受监控 AI 程序的公网请求均已走入代理通道，未发现直连公网泄漏。";
            }
            else if (_latestRawSnapshots.Count == 0)
            {
                EmptyStateTitle = IsProxyActive ? "正在每秒监听 AI 进程连接…" : "当前没有活跃的受控 AI 连接";
                EmptyStateHint = IsProxyActive
                    ? "透明代理已就绪！当 Antigravity、Claude 或 Codex 发起请求时，这里将每秒自动刷新目标域名、经由代理端口、下游节点及实时网速。"
                    : "开启左侧「进程代理」后可捕获每一条经过代理的域名与流量明细；未开启时若本机 AI 客户端正在连网，也会在此自动显示其直连或自带代理连接。";
            }
            else
            {
                EmptyStateTitle = "当前筛选条件下无匹配连接";
                EmptyStateHint = "尝试切换回「全部」或「全部程序」分类，或清空右侧搜索关键词。";
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _isPageActive = false;
        try { _activePageCts?.Cancel(); } catch { }
        try { _activePageCts?.Dispose(); } catch { }
        try { _pollTimer?.Stop(); } catch { }
        if (_proxyStateHandler is not null && AppServices.Proxy is not null)
            AppServices.Proxy.StateChanged -= _proxyStateHandler;
        if (_pluginsChangedHandler is not null)
            AppServices.PluginsChanged -= _pluginsChangedHandler;
    }
}
