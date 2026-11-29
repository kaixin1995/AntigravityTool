using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Core.Common.Discovery;
using Core.Common.Tools;

namespace Core.Proxy.Monitor;

public enum ConnectionRouteKind
{
    /// <summary>经本软件 netfilter2 内核驱动 + 本地中转桥接管并转发至上游代理。</summary>
    TransparentProxy,
    /// <summary>未经内核中转桥，但目标进程自身连接到了本地代理端口（如系统代理 / 环境变量代理）。</summary>
    AppLocalProxy,
    /// <summary>目标 AI 进程直接连接公网 IP（未走代理）。</summary>
    DirectPublic,
}

public enum TrackedConnectionState
{
    Connecting,
    Active,
    Completed,
    Failed,
}

public sealed record TrackedConnectionSnapshot(
    long Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? ClosedAt,
    string AiFamily,
    string ProcessLabel,
    int ProcessPid,
    string? TargetDomain,
    string TargetHost,
    int TargetPort,
    ConnectionRouteKind RouteKind,
    string ViaProxyEndpoint,
    string? DownstreamNodeChain,
    int? ConnectLatencyMs,
    long UploadedBytes,
    long DownloadedBytes,
    TrackedConnectionState State,
    string? ErrorNote,
    double UpBytesPerSec = 0,
    double DownBytesPerSec = 0,
    bool IsTelemetry = false,
    string? TelemetryDescription = null,
    string? ProcessExePath = null)
{
    public string DisplayTarget => !string.IsNullOrWhiteSpace(TargetDomain) && !string.Equals(TargetDomain, TargetHost, StringComparison.OrdinalIgnoreCase)
        ? $"{TargetDomain}:{TargetPort} ({TargetHost})"
        : $"{TargetHost}:{TargetPort}";

    public string PrimaryHostOrDomain => !string.IsNullOrWhiteSpace(TargetDomain) ? TargetDomain : TargetHost;
}

/// <summary>
/// 实时代理连接追踪与系统进程连接关联中心：
/// 1. 记录经过 LocalSocks5RelayBridge 的每一条连接（含 TLS SNI 域名、DNS 反查域名、上游代理、实时字节数、实时网速与握手延迟）；
/// 2. 通过 Win32 GetExtendedTcpTable (IPv4 + IPv6 双栈) 扫描本机 AI 进程的活跃 TCP 连接，将连接关联到具体进程 PID，
///    识别本进程 Redirector 存量连接，并揪出未走透明代理的「直连公网 / 自带代理」连接；
/// 3. 可选结合 LocalClashInspector 自动补齐下游 Clash 实际命中的策略组与落地节点名。
/// </summary>
public sealed class ProxyConnectionTracker
{
    public const int MaxRetainedSessions = 250;

    private sealed class MutableRelaySession
    {
        public required long Id { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset? ClosedAt;
        public string AiFamily = "AI";
        public string ProcessLabel = "AI 客户端";
        public int ProcessPid;
        public string? TargetDomain;
        public required string TargetHost { get; init; }
        public required int TargetPort { get; init; }
        public required string ViaProxyEndpoint { get; init; }
        public string? DownstreamNodeChain;
        public int? ConnectLatencyMs;
        public long UploadedBytes;
        public long DownloadedBytes;
        public long LastSampleTicks;
        public long LastSampleUp;
        public long LastSampleDown;
        public double CurrentUpBps;
        public double CurrentDownBps;
        public TrackedConnectionState State = TrackedConnectionState.Connecting;
        public string? ErrorNote;
    }

    private readonly ConcurrentDictionary<string, string> _ipToDomain = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, MutableRelaySession> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _externalFirstSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<long> _sessionOrder = new();
    private long _nextId;

    // 缓存最近一次 AI 进程快照、旁路连接、已安装插件清单与自定义品牌可执行路径，供高频会话归属复用
    private volatile IReadOnlyList<SystemAiTcpEntry> _latestSystemTcp = Array.Empty<SystemAiTcpEntry>();
    private volatile AiProcessMonitorSnapshot? _latestAiProcs;
    private volatile IReadOnlyList<ToolManifest>? _installedTools;
    private volatile IReadOnlyList<(string BrandName, string ExeStem, string? DirPrefix)> _customBrandMatchers =
        Array.Empty<(string, string, string?)>();

    /// <summary>同步当前已安装的工具插件清单与手动路径，使连接监控严格按已安装插件归属进程与域名。</summary>
    public void UpdateInstalledTools(
        IReadOnlyList<ToolManifest>? installedTools,
        IReadOnlyDictionary<string, ToolPluginLocalSettings>? localSettingsByTool = null)
    {
        _installedTools = installedTools;
        if (installedTools is null || localSettingsByTool is null) return;

        var list = new List<(string BrandName, string ExeStem, string? DirPrefix)>();
        foreach (var tool in installedTools)
        {
            if (!localSettingsByTool.TryGetValue(tool.Id, out var local)) continue;
            foreach (var (_, tCfg) in local.Targets)
            {
                if (string.IsNullOrWhiteSpace(tCfg.ManualPath)) continue;
                var trimmed = tCfg.ManualPath.Trim().Trim('"');
                var stem = Path.GetFileNameWithoutExtension(trimmed);
                if (string.IsNullOrWhiteSpace(stem)) continue;
                if (stem.Equals("node", StringComparison.OrdinalIgnoreCase) || stem.Equals("cmd", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dir = Path.GetDirectoryName(trimmed);
                list.Add((tool.FamilyName, stem, string.IsNullOrWhiteSpace(dir) ? null : dir));
            }
        }
        if (list.Count > 0)
            _customBrandMatchers = list;
    }

    /// <summary>同步用户在「快速启动管理」中配置的自定义品牌路径，使连接监控能自动识别新品牌进程。</summary>
    public void UpdateCustomBrands(Core.Common.Config.QuickLaunchConfig? quickLaunch)
    {
        if (quickLaunch?.Brands is not { Count: > 0 })
        {
            _customBrandMatchers = Array.Empty<(string, string, string?)>();
            return;
        }

        var list = new List<(string BrandName, string ExeStem, string? DirPrefix)>();
        foreach (var brand in quickLaunch.Brands)
        {
            if (brand.IsBuiltin || brand.Items is null) continue;
            foreach (var item in brand.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ExecutablePath)) continue;
                var trimmed = item.ExecutablePath.Trim().Trim('"');
                var stem = Path.GetFileNameWithoutExtension(trimmed);
                if (string.IsNullOrWhiteSpace(stem)) continue;
                if (stem.Equals("node", StringComparison.OrdinalIgnoreCase) || stem.Equals("cmd", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dir = Path.GetDirectoryName(trimmed);
                list.Add((brand.Name, stem, string.IsNullOrWhiteSpace(dir) ? null : dir));
            }
        }
        _customBrandMatchers = list;
    }

    public void Clear()
    {
        _sessions.Clear();
        _externalFirstSeen.Clear();
        while (_sessionOrder.TryDequeue(out _)) { }
    }

    /// <summary>记录 DNS 响应中的 IP → 域名映射，供后续纯 IP TCP 连接反查真实域名。</summary>
    public void RecordDnsResponse(ReadOnlySpan<byte> dnsResponsePacket)
    {
        var (domain, ips) = TlsSniExtractor.ExtractDnsAnswers(dnsResponsePacket);
        if (string.IsNullOrWhiteSpace(domain) || ips.Count == 0) return;

        if (_ipToDomain.Count > 2048)
            _ipToDomain.Clear();

        foreach (var ip in ips)
            _ipToDomain[ip] = domain;
    }

    public string? TryLookupDomainByIp(string hostOrIp)
        => _ipToDomain.TryGetValue(hostOrIp, out var domain) ? domain : null;

    public long BeginRelaySession(string targetHost, int targetPort, string viaProxyEndpoint)
    {
        long id = Interlocked.Increment(ref _nextId);
        bool isLiteralIp = IPAddress.TryParse(targetHost, out _);
        string? domain = isLiteralIp ? TryLookupDomainByIp(targetHost) : targetHost.ToLowerInvariant();

        var (family, procLabel, pid) = InferProcessAttribution(domain, targetHost, targetPort);
        var session = new MutableRelaySession
        {
            Id = id,
            StartedAt = DateTimeOffset.Now,
            AiFamily = family,
            ProcessLabel = procLabel,
            ProcessPid = pid,
            TargetDomain = domain,
            TargetHost = targetHost,
            TargetPort = targetPort,
            ViaProxyEndpoint = viaProxyEndpoint,
            LastSampleTicks = Stopwatch.GetTimestamp(),
        };

        _sessions[id] = session;
        _sessionOrder.Enqueue(id);
        TrimExcessSessions();
        return id;
    }

    public void UpdateSessionSni(long sessionId, string? sniDomain)
    {
        if (string.IsNullOrWhiteSpace(sniDomain)) return;
        if (!_sessions.TryGetValue(sessionId, out var session)) return;

        var normalized = sniDomain.Trim().ToLowerInvariant();
        session.TargetDomain = normalized;
        if (IPAddress.TryParse(session.TargetHost, out _))
            _ipToDomain[session.TargetHost] = normalized;

        var (family, procLabel, pid) = InferProcessAttribution(normalized, session.TargetHost, session.TargetPort);
        session.AiFamily = family;
        session.ProcessLabel = procLabel;
        if (pid != 0) session.ProcessPid = pid;
    }

    public void MarkSessionConnected(long sessionId, int latencyMs)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return;
        session.ConnectLatencyMs = Math.Max(0, latencyMs);
        session.State = TrackedConnectionState.Active;
    }

    public void MarkSessionFailed(long sessionId, string? reason)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return;
        session.State = TrackedConnectionState.Failed;
        session.ErrorNote = reason;
        session.ClosedAt = DateTimeOffset.Now;
    }

    public void AddUploadedBytes(long sessionId, int count)
    {
        if (count <= 0 || !_sessions.TryGetValue(sessionId, out var session)) return;
        Interlocked.Add(ref session.UploadedBytes, count);
    }

    public void AddDownloadedBytes(long sessionId, int count)
    {
        if (count <= 0 || !_sessions.TryGetValue(sessionId, out var session)) return;
        Interlocked.Add(ref session.DownloadedBytes, count);
    }

    public void CompleteSession(long sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session)) return;
        if (session.State is TrackedConnectionState.Connecting or TrackedConnectionState.Active)
            session.State = TrackedConnectionState.Completed;
        session.CurrentUpBps = 0;
        session.CurrentDownBps = 0;
        session.ClosedAt ??= DateTimeOffset.Now;
    }

    /// <summary>
    /// 异步刷新系统 AI 进程 TCP 快照与本地 Clash 节点链关联，并返回合并后的最新连接视图列表（按活跃优先+时间倒序）。
    /// </summary>
    public async Task<IReadOnlyList<TrackedConnectionSnapshot>> CaptureEnrichedSnapshotsAsync(
        bool isTransparentProxyRunning,
        int? activeRelayPort,
        int configuredUpstreamPort,
        CancellationToken ct = default)
    {
        var procSnapTask = Task.Run(ClientDiscoveryService.ProbeAllRunningAiProcesses, ct);
        var clashTask = LocalClashInspector.TrySnapshotActiveRoutesAsync(ct);

        var procSnap = await procSnapTask.ConfigureAwait(false);
        _latestAiProcs = procSnap;

        var (sysTcp, selfListenPorts) = await Task.Run(() => ScanSystemAiTcpConnections(_installedTools, _customBrandMatchers), ct).ConfigureAwait(false);
        _latestSystemTcp = sysTcp;

        var clashRoutes = await clashTask.ConfigureAwait(false);

        var list = new List<TrackedConnectionSnapshot>(_sessions.Count + sysTcp.Count);
        long nowTicks = Stopwatch.GetTimestamp();

        // 1. 收集所有经过本软件透明代理中转桥的高精度连接记录
        foreach (var s in _sessions.Values)
        {
            if (string.IsNullOrEmpty(s.TargetDomain) && IPAddress.TryParse(s.TargetHost, out _)
                && _ipToDomain.TryGetValue(s.TargetHost, out var mappedDom))
            {
                s.TargetDomain = mappedDom;
            }

            if (s.ProcessPid == 0 || s.AiFamily == "AI")
            {
                var (fam, label, pid) = InferProcessAttribution(s.TargetDomain, s.TargetHost, s.TargetPort);
                if (fam != "AI") s.AiFamily = fam;
                if (pid != 0) { s.ProcessLabel = label; s.ProcessPid = pid; }
            }

            if (clashRoutes.Count > 0 && string.IsNullOrEmpty(s.DownstreamNodeChain))
            {
                if (!string.IsNullOrEmpty(s.TargetDomain) && clashRoutes.TryGetValue(s.TargetDomain, out var byHost))
                    s.DownstreamNodeChain = byHost;
                else if (clashRoutes.TryGetValue($"{s.TargetHost}:{s.TargetPort}", out var byIpPort))
                    s.DownstreamNodeChain = byIpPort;
            }

            long up = Interlocked.Read(ref s.UploadedBytes);
            long down = Interlocked.Read(ref s.DownloadedBytes);
            double upBps = 0, downBps = 0;

            if (s.State == TrackedConnectionState.Active)
            {
                double dt = (nowTicks - s.LastSampleTicks) / (double)Stopwatch.Frequency;
                if (s.LastSampleTicks > 0 && dt >= 0.25)
                {
                    s.CurrentUpBps = Math.Max(0, (up - s.LastSampleUp) / dt);
                    s.CurrentDownBps = Math.Max(0, (down - s.LastSampleDown) / dt);
                    s.LastSampleTicks = nowTicks;
                    s.LastSampleUp = up;
                    s.LastSampleDown = down;
                }
                upBps = s.CurrentUpBps;
                downBps = s.CurrentDownBps;
            }
            else
            {
                s.CurrentUpBps = 0;
                s.CurrentDownBps = 0;
            }

            var telemetry = AiTelemetryClassifier.Classify(s.TargetDomain ?? s.TargetHost);
            string? procPath = ResolveExePathByPid(s.ProcessPid);
            list.Add(new TrackedConnectionSnapshot(
                Id: s.Id,
                StartedAt: s.StartedAt,
                ClosedAt: s.ClosedAt,
                AiFamily: s.AiFamily,
                ProcessLabel: s.ProcessLabel,
                ProcessPid: s.ProcessPid,
                TargetDomain: s.TargetDomain,
                TargetHost: s.TargetHost,
                TargetPort: s.TargetPort,
                RouteKind: ConnectionRouteKind.TransparentProxy,
                ViaProxyEndpoint: s.ViaProxyEndpoint,
                DownstreamNodeChain: s.DownstreamNodeChain,
                ConnectLatencyMs: s.ConnectLatencyMs,
                UploadedBytes: up,
                DownloadedBytes: down,
                State: s.State,
                ErrorNote: s.ErrorNote,
                UpBytesPerSec: upBps,
                DownBytesPerSec: downBps,
                IsTelemetry: telemetry.IsTelemetry,
                TelemetryDescription: telemetry.Description,
                ProcessExePath: procPath));
        }

        // 2. 补充系统 TCP 表中发现的「存量驱动连接 / 进程自带本地代理 / 直连公网」连接
        int unmatchedRelayQuota = _sessions.Values.Count(s => s.State is TrackedConnectionState.Connecting or TrackedConnectionState.Active);
        var relayTargets = _sessions.Values
            .Where(s => s.State is TrackedConnectionState.Connecting or TrackedConnectionState.Active)
            .Select(s => $"{s.TargetHost}:{s.TargetPort}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var activeExternalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long syntheticIdBase = 1_000_000_000L;

        foreach (var tcp in sysTcp)
        {
            string extKey = $"{tcp.Pid}:{tcp.LocalPort}->{tcp.RemoteIp}:{tcp.RemotePort}";
            bool isLoopbackRemote = IPAddress.IsLoopback(tcp.RemoteIp);

            if (isLoopbackRemote)
            {
                // 若连向本软件自身的 LocalSocks5RelayBridge 监听口，已在上方 _sessions 中有完整记录
                if (activeRelayPort.HasValue && tcp.RemotePort == activeRelayPort.Value)
                    continue;

                // 若连向本软件自身进程（如 Redirector.bin 监听在 :: 上的随机接管端口）：
                // 每 1 条已在桥内活跃展示的连接抵扣 1 个配额；超出的说明是未经过桥的存量透明长连接，直接展示不遗漏
                if (isTransparentProxyRunning && selfListenPorts.Contains(tcp.RemotePort))
                {
                    if (activeRelayPort.HasValue && unmatchedRelayQuota > 0)
                    {
                        unmatchedRelayQuota--;
                        continue;
                    }

                    activeExternalKeys.Add(extKey);
                    var seenAt = _externalFirstSeen.GetOrAdd(extKey, _ => DateTimeOffset.Now);
                    list.Add(new TrackedConnectionSnapshot(
                        Id: ++syntheticIdBase,
                        StartedAt: seenAt,
                        ClosedAt: null,
                        AiFamily: tcp.AiFamily,
                        ProcessLabel: tcp.ProcessLabel,
                        ProcessPid: tcp.Pid,
                        TargetDomain: $"透明拦截长连接 (本地口 :{tcp.LocalPort})",
                        TargetHost: "127.0.0.1",
                        TargetPort: tcp.RemotePort,
                        RouteKind: ConnectionRouteKind.TransparentProxy,
                        ViaProxyEndpoint: $"netfilter2 接管 → 上游 :{configuredUpstreamPort}",
                        DownstreamNodeChain: null,
                        ConnectLatencyMs: null,
                        UploadedBytes: 0,
                        DownloadedBytes: 0,
                        State: TrackedConnectionState.Active,
                        ErrorNote: "存量直通隧道；重开一次进程代理即可捕获完整 SNI 域名与实时流量",
                        ProcessExePath: tcp.ExePath));
                    continue;
                }

                // 跳过本机 CDP 调试端口 / 语言服务 IPC 高位随机端口；仅保留连向常见本地代理端口或配置上游端口的连接
                bool looksLikeLocalProxy = tcp.RemotePort == configuredUpstreamPort
                    || tcp.RemotePort is 7890 or 7891 or 7897 or 1080 or 10808 or 10809 or 2080 or 20171;
                if (!looksLikeLocalProxy)
                    continue;

                activeExternalKeys.Add(extKey);
                var proxySeenAt = _externalFirstSeen.GetOrAdd(extKey, _ => DateTimeOffset.Now);
                list.Add(new TrackedConnectionSnapshot(
                    Id: ++syntheticIdBase,
                    StartedAt: proxySeenAt,
                    ClosedAt: null,
                    AiFamily: tcp.AiFamily,
                    ProcessLabel: tcp.ProcessLabel,
                    ProcessPid: tcp.Pid,
                    TargetDomain: $"本地端口 :{tcp.LocalPort} → 代理 :{tcp.RemotePort}",
                    TargetHost: tcp.RemoteIp.ToString(),
                    TargetPort: tcp.RemotePort,
                    RouteKind: ConnectionRouteKind.AppLocalProxy,
                    ViaProxyEndpoint: $"进程自带代理 → 127.0.0.1:{tcp.RemotePort}",
                    DownstreamNodeChain: null,
                    ConnectLatencyMs: null,
                    UploadedBytes: 0,
                    DownloadedBytes: 0,
                    State: TrackedConnectionState.Active,
                    ErrorNote: "由客户端自身代理设置发起（未经内核透明桥）",
                    ProcessExePath: tcp.ExePath));
                continue;
            }

            // 远端是公网 IP：若该目标已在透明代理桥会话中，不重复计为直连
            var remoteKey = $"{tcp.RemoteIp}:{tcp.RemotePort}";
            if (isTransparentProxyRunning && relayTargets.Contains(remoteKey))
                continue;

            // 忽略局域网私有地址（如内网 GitLab / 局域网 MCP）
            if (IsPrivateNetwork(tcp.RemoteIp))
                continue;

            activeExternalKeys.Add(extKey);
            var directSeenAt = _externalFirstSeen.GetOrAdd(extKey, _ => DateTimeOffset.Now);
            _ipToDomain.TryGetValue(tcp.RemoteIp.ToString(), out var dom);
            var directTelemetry = AiTelemetryClassifier.Classify(dom);
            list.Add(new TrackedConnectionSnapshot(
                Id: ++syntheticIdBase,
                StartedAt: directSeenAt,
                ClosedAt: null,
                AiFamily: tcp.AiFamily,
                ProcessLabel: tcp.ProcessLabel,
                ProcessPid: tcp.Pid,
                TargetDomain: dom,
                TargetHost: tcp.RemoteIp.ToString(),
                TargetPort: tcp.RemotePort,
                RouteKind: isTransparentProxyRunning && activeRelayPort is null
                    ? ConnectionRouteKind.TransparentProxy
                    : ConnectionRouteKind.DirectPublic,
                ViaProxyEndpoint: isTransparentProxyRunning && activeRelayPort is null
                    ? "netfilter2 原生直通上游"
                    : "本机直连公网（未走代理）",
                DownstreamNodeChain: null,
                ConnectLatencyMs: null,
                UploadedBytes: 0,
                DownloadedBytes: 0,
                State: TrackedConnectionState.Active,
                ErrorNote: null,
                IsTelemetry: directTelemetry.IsTelemetry,
                TelemetryDescription: directTelemetry.Description,
                ProcessExePath: tcp.ExePath));
        }

        // 清理已断开的外部连接首次发现时间缓存
        if (_externalFirstSeen.Count > 512)
        {
            foreach (var k in _externalFirstSeen.Keys)
            {
                if (!activeExternalKeys.Contains(k))
                    _externalFirstSeen.TryRemove(k, out _);
            }
        }

        return list
            .OrderByDescending(x => x.State is TrackedConnectionState.Active or TrackedConnectionState.Connecting ? 1 : 0)
            .ThenByDescending(x => x.StartedAt)
            .ThenByDescending(x => x.Id)
            .ToList();
    }

    private void TrimExcessSessions()
    {
        while (_sessions.Count > MaxRetainedSessions && _sessionOrder.TryDequeue(out var oldestId))
        {
            if (_sessions.TryGetValue(oldestId, out var s) && s.State is TrackedConnectionState.Active or TrackedConnectionState.Connecting)
            {
                _sessionOrder.Enqueue(oldestId);
                break;
            }
            _sessions.TryRemove(oldestId, out _);
        }
    }

    private (string Family, string ProcessLabel, int Pid) InferProcessAttribution(string? domain, string targetHost, int targetPort)
    {
        foreach (var entry in _latestSystemTcp)
        {
            if (entry.RemotePort == targetPort && string.Equals(entry.RemoteIp.ToString(), targetHost, StringComparison.OrdinalIgnoreCase))
                return (entry.AiFamily, entry.ProcessLabel, entry.Pid);
        }

        var d = (domain ?? "").ToLowerInvariant();
        var procs = _latestAiProcs;
        var tools = _installedTools;

        // 若已绑定插件列表，优先按已安装插件的 ApiDomainSuffixes 归属（彻底脱离硬编码）
        if (tools is not null && !string.IsNullOrEmpty(d))
        {
            foreach (var tool in tools)
            {
                if (tool.ApiDomainSuffixes is null || tool.ApiDomainSuffixes.Length == 0) continue;
                if (tool.ApiDomainSuffixes.Any(sfx => !string.IsNullOrWhiteSpace(sfx) && d.Contains(sfx, StringComparison.OrdinalIgnoreCase)))
                {
                    if (string.Equals(tool.Id, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (procs?.ClaudeCli.IsRunning == true && procs.ClaudeDesktop.IsRunning == false)
                            return (tool.FamilyName, "Claude Code CLI", procs.ClaudeCli.PrimaryPid);
                        if (procs?.ClaudeDesktop.IsRunning == true && procs.ClaudeCli.IsRunning == false)
                            return (tool.FamilyName, "Claude Desktop", procs.ClaudeDesktop.PrimaryPid);
                        if (procs?.ClaudeCli.IsRunning == true)
                            return (tool.FamilyName, "Claude (CLI/Desktop)", procs.ClaudeCli.PrimaryPid);
                        return (tool.FamilyName, "Claude 客户端", 0);
                    }
                    if (string.Equals(tool.Id, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (procs?.AntigravityDesktop.IsRunning == true)
                            return (tool.FamilyName, "Antigravity Desktop", procs.AntigravityDesktop.PrimaryPid);
                        if (procs?.AntigravityIde.IsRunning == true)
                            return (tool.FamilyName, "Antigravity IDE", procs.AntigravityIde.PrimaryPid);
                        if (procs?.AntigravityCli.IsRunning == true)
                            return (tool.FamilyName, "agy CLI", procs.AntigravityCli.PrimaryPid);
                        return (tool.FamilyName, "Antigravity", 0);
                    }
                    if (string.Equals(tool.Id, ToolPluginRegistry.CodexId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (procs?.CodexCli.IsRunning == true && procs.CodexDesktop.IsRunning == false)
                            return (tool.FamilyName, "Codex CLI", procs.CodexCli.PrimaryPid);
                        if (procs?.CodexDesktop.IsRunning == true && procs.CodexCli.IsRunning == false)
                            return (tool.FamilyName, "Codex Desktop", procs.CodexDesktop.PrimaryPid);
                        return (tool.FamilyName, "Codex 客户端", procs?.CodexCli.PrimaryPid ?? 0);
                    }
                    return (tool.FamilyName, tool.Name, 0);
                }
            }
        }

        if (d.Contains("anthropic.com") || d.Contains("claude.ai") || d.Contains("claude.com") || d.Contains("claudeusercontent.com"))
        {
            if (procs?.ClaudeCli.IsRunning == true && procs.ClaudeDesktop.IsRunning == false)
                return ("Claude", "Claude Code CLI", procs.ClaudeCli.PrimaryPid);
            if (procs?.ClaudeDesktop.IsRunning == true && procs.ClaudeCli.IsRunning == false)
                return ("Claude", "Claude Desktop", procs.ClaudeDesktop.PrimaryPid);
            if (procs?.ClaudeCli.IsRunning == true)
                return ("Claude", "Claude (CLI/Desktop)", procs.ClaudeCli.PrimaryPid);
            return ("Claude", "Claude 客户端", 0);
        }

        if (d.Contains("openai.com") || d.Contains("chatgpt.com") || d.Contains("oaistatic.com") || d.Contains("oaiusercontent.com"))
        {
            if (procs?.CodexCli.IsRunning == true && procs.CodexDesktop.IsRunning == false)
                return ("Codex", "Codex CLI", procs.CodexCli.PrimaryPid);
            if (procs?.CodexDesktop.IsRunning == true && procs.CodexCli.IsRunning == false)
                return ("Codex", "Codex Desktop", procs.CodexDesktop.PrimaryPid);
            if (procs?.CodexCli.IsRunning == true)
                return ("Codex", "Codex (CLI/Desktop)", procs.CodexCli.PrimaryPid);
            return ("Codex", "Codex 客户端", 0);
        }

        if (d.Contains("googleapis.com") || d.Contains("google.com") || d.Contains("gstatic.com")
            || d.Contains("gvt1.com") || d.EndsWith(".goog", StringComparison.Ordinal))
        {
            if (procs?.AntigravityDesktop.IsRunning == true)
                return ("Antigravity", "Antigravity Desktop", procs.AntigravityDesktop.PrimaryPid);
            if (procs?.AntigravityIde.IsRunning == true)
                return ("Antigravity", "Antigravity IDE", procs.AntigravityIde.PrimaryPid);
            if (procs?.AntigravityCli.IsRunning == true)
                return ("Antigravity", "agy CLI", procs.AntigravityCli.PrimaryPid);
            return ("Antigravity", "Antigravity", 0);
        }

        if (procs is not null)
        {
            var running = new List<(string Fam, string Label, int Pid)>();
            if (procs.AntigravityDesktop.IsRunning) running.Add(("Antigravity", "Antigravity Desktop", procs.AntigravityDesktop.PrimaryPid));
            if (procs.AntigravityIde.IsRunning) running.Add(("Antigravity", "Antigravity IDE", procs.AntigravityIde.PrimaryPid));
            if (procs.AntigravityCli.IsRunning) running.Add(("Antigravity", "agy CLI", procs.AntigravityCli.PrimaryPid));
            if (procs.ClaudeDesktop.IsRunning) running.Add(("Claude", "Claude Desktop", procs.ClaudeDesktop.PrimaryPid));
            if (procs.ClaudeCli.IsRunning) running.Add(("Claude", "Claude Code CLI", procs.ClaudeCli.PrimaryPid));
            if (procs.CodexDesktop.IsRunning) running.Add(("Codex", "Codex Desktop", procs.CodexDesktop.PrimaryPid));
            if (procs.CodexCli.IsRunning) running.Add(("Codex", "Codex CLI", procs.CodexCli.PrimaryPid));

            if (running.Count == 1)
                return running[0];
        }

        return ("AI", "受控 AI 进程", 0);
    }

    private static bool IsPrivateNetwork(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254);
    }

    private string? ResolveExePathByPid(int pid)
    {
        if (pid <= 0) return null;
        foreach (var e in _latestSystemTcp)
        {
            if (e.Pid == pid && !string.IsNullOrEmpty(e.ExePath))
                return e.ExePath;
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainModule?.FileName;
        }
        catch { return null; }
    }

    // ==================== Win32 GetExtendedTcpTable (IPv4 + IPv6 双栈) ====================

    private sealed record SystemAiTcpEntry(int Pid, string AiFamily, string ProcessLabel, string? ExePath, int LocalPort, IPAddress RemoteIp, int RemotePort);

    private static (IReadOnlyList<SystemAiTcpEntry> Connections, HashSet<int> SelfListenPorts) ScanSystemAiTcpConnections(
        IReadOnlyList<ToolManifest>? installedTools,
        IReadOnlyList<(string BrandName, string ExeStem, string? DirPrefix)> customMatchers)
    {
        var results = new List<SystemAiTcpEntry>();
        var selfListenPorts = new HashSet<int>();
        if (!OperatingSystem.IsWindows()) return (results, selfListenPorts);

        int selfPid = Environment.ProcessId;
        var aiPids = CollectRunningAiPidMap(selfPid, installedTools, customMatchers);
        if (aiPids.Count == 0) return (results, selfListenPorts);

        var seenTriples = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ScanTcp4Table(selfPid, aiPids, results, selfListenPorts, seenTriples);
        ScanTcp6Table(selfPid, aiPids, results, selfListenPorts, seenTriples);

        return (results, selfListenPorts);
    }

    private static void ScanTcp4Table(
        int selfPid,
        Dictionary<int, (string Family, string Label, string? ExePath)> aiPids,
        List<SystemAiTcpEntry> results,
        HashSet<int> selfListenPorts,
        HashSet<string> seen)
    {
        try
        {
            uint size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
            if (size == 0) return;

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidAll, 0) != 0)
                    return;

                int count = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, 4);
                int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                    rowPtr = IntPtr.Add(rowPtr, rowSize);

                    int pid = (int)row.OwningPid;
                    int localPort = DecodeNetworkPort(row.LocalPort);

                    if (row.State == 2u && pid == selfPid && localPort > 0)
                    {
                        selfListenPorts.Add(localPort);
                        continue;
                    }

                    if (row.State is not (3u or 5u) || !aiPids.TryGetValue(pid, out var meta))
                        continue;

                    int remotePort = DecodeNetworkPort(row.RemotePort);
                    if (remotePort <= 0) continue;

                    var remoteIp = new IPAddress(row.RemoteAddr);
                    if (remoteIp.Equals(IPAddress.Any)) continue;

                    if (seen.Add($"{pid}:{localPort}->{remoteIp}:{remotePort}"))
                        results.Add(new SystemAiTcpEntry(pid, meta.Family, meta.Label, meta.ExePath, localPort, remoteIp, remotePort));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { /* ignore */ }
    }

    private static void ScanTcp6Table(
        int selfPid,
        Dictionary<int, (string Family, string Label, string? ExePath)> aiPids,
        List<SystemAiTcpEntry> results,
        HashSet<int> selfListenPorts,
        HashSet<string> seen)
    {
        try
        {
            uint size = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet6, TcpTableOwnerPidAll, 0);
            if (size == 0) return;

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetExtendedTcpTable(buffer, ref size, false, AfInet6, TcpTableOwnerPidAll, 0) != 0)
                    return;

                int count = Marshal.ReadInt32(buffer);
                IntPtr rowPtr = IntPtr.Add(buffer, 4);
                int rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();

                for (int i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(rowPtr);
                    rowPtr = IntPtr.Add(rowPtr, rowSize);

                    int pid = (int)row.OwningPid;
                    int localPort = DecodeNetworkPort(row.LocalPort);

                    if (row.State == 2u && pid == selfPid && localPort > 0)
                    {
                        selfListenPorts.Add(localPort);
                        continue;
                    }

                    if (row.State is not (3u or 5u) || !aiPids.TryGetValue(pid, out var meta))
                        continue;

                    int remotePort = DecodeNetworkPort(row.RemotePort);
                    if (remotePort <= 0 || row.RemoteAddr is null) continue;

                    var rawIp = new IPAddress(row.RemoteAddr);
                    var remoteIp = rawIp.IsIPv4MappedToIPv6 ? rawIp.MapToIPv4() : rawIp;
                    if (remoteIp.Equals(IPAddress.IPv6Any) || remoteIp.Equals(IPAddress.Any)) continue;

                    if (seen.Add($"{pid}:{localPort}->{remoteIp}:{remotePort}"))
                        results.Add(new SystemAiTcpEntry(pid, meta.Family, meta.Label, meta.ExePath, localPort, remoteIp, remotePort));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { /* ignore */ }
    }

    private static int DecodeNetworkPort(uint rawPort)
        => ((int)(rawPort & 0xFF) << 8) | (int)((rawPort >> 8) & 0xFF);

    private static Dictionary<int, (string Family, string Label, string? ExePath)> CollectRunningAiPidMap(
        int selfPid,
        IReadOnlyList<ToolManifest>? installedTools,
        IReadOnlyList<(string BrandName, string ExeStem, string? DirPrefix)> customMatchers)
    {
        var map = new Dictionary<int, (string Family, string Label, string? ExePath)>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; } catch { continue; }

                    if (name.Equals("AntigravityManager", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 插件化模式：严格按已安装插件的 ProcessMatchers 识别，未安装插件进程不纳入监控
                    if (installedTools is not null)
                    {
                        string? exe = null;
                        bool exeResolved = false;
                        string? GetExe()
                        {
                            if (!exeResolved)
                            {
                                exeResolved = true;
                                try { exe = p.MainModule?.FileName; } catch { }
                            }
                            return exe;
                        }

                        bool matchedPlugin = false;
                        foreach (var tool in installedTools)
                        {
                            if (!tool.HasCapability(ToolCapabilities.ConnectionMonitor)) continue;
                            foreach (var m in tool.ProcessMatchers)
                            {
                                bool nameHit = m.ExactProcessNames.Any(en => name.Equals(en, StringComparison.OrdinalIgnoreCase))
                                    || m.ProcessNamePrefixes.Any(pr => name.StartsWith(pr, StringComparison.OrdinalIgnoreCase));
                                if (!nameHit) continue;

                                string? procExe = (m.PathContainsAny.Length > 0 || m.ExcludePathContainsAny.Length > 0)
                                    ? GetExe()
                                    : null;

                                if (m.PathContainsAny.Length > 0
                                    && (string.IsNullOrEmpty(procExe) || !m.PathContainsAny.Any(k => procExe.Contains(k, StringComparison.OrdinalIgnoreCase))))
                                    continue;

                                if (m.ExcludePathContainsAny.Length > 0
                                    && !string.IsNullOrEmpty(procExe)
                                    && m.ExcludePathContainsAny.Any(k => procExe.Contains(k, StringComparison.OrdinalIgnoreCase)))
                                    continue;

                                map[p.Id] = (tool.FamilyName, m.ProcessLabel, GetExe());
                                matchedPlugin = true;
                                break;
                            }
                            if (matchedPlugin) break;
                        }

                        if (!matchedPlugin && customMatchers.Count > 0)
                        {
                            foreach (var (brandName, exeStem, dirPrefix) in customMatchers)
                            {
                                if (!name.Equals(exeStem, StringComparison.OrdinalIgnoreCase)) continue;
                                var procExe = GetExe();
                                if (dirPrefix is null || procExe is null || procExe.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                                {
                                    map[p.Id] = (brandName, $"{brandName} ({name})", procExe);
                                    break;
                                }
                            }
                        }
                        continue;
                    }

                    if (name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrEmpty(exe) && exe.Contains("\\Devin\\", StringComparison.OrdinalIgnoreCase))
                            map[p.Id] = ("Devin", "language_server (Devin)", exe);
                        else if (!string.IsNullOrEmpty(exe) && (exe.Contains("\\Windsurf\\", StringComparison.OrdinalIgnoreCase) || exe.Contains("\\Codeium\\", StringComparison.OrdinalIgnoreCase)))
                            map[p.Id] = ("Windsurf", "language_server (Windsurf)", exe);
                        else
                            map[p.Id] = ("Antigravity", "language_server", exe);
                        continue;
                    }
                    if (name.Equals("agy", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("antigravity-cli", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        map[p.Id] = ("Antigravity", "agy CLI", exe);
                        continue;
                    }
                    if (name.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        map[p.Id] = name.Contains("IDE", StringComparison.OrdinalIgnoreCase)
                            ? ("Antigravity", "Antigravity IDE", exe)
                            : ("Antigravity", "Antigravity Desktop", exe);
                        continue;
                    }
                    if (name.Equals("claude", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("claude-code", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        map[p.Id] = ClientDiscoveryService.IsClaudeDesktopPath(exe)
                            ? ("Claude", "Claude Desktop", exe)
                            : ("Claude", "Claude Code CLI", exe);
                        continue;
                    }
                    if (name.Equals("codex", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("codex-", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        map[p.Id] = ClientDiscoveryService.IsCodexDesktopPath(exe)
                            ? ("Codex", "Codex Desktop", exe)
                            : ("Codex", "Codex CLI", exe);
                        continue;
                    }
                    if (name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        map[p.Id] = ("Codex", "ChatGPT Desktop", exe);
                        continue;
                    }
                    if (name.Equals("node", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrEmpty(exe))
                        {
                            if (exe.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                                map[p.Id] = ("Codex", "Codex Runtime (Node)", exe);
                            else if (exe.Contains("AnthropicClaude", StringComparison.OrdinalIgnoreCase)
                                     || exe.Contains("\\Claude\\", StringComparison.OrdinalIgnoreCase))
                                map[p.Id] = ("Claude", "Claude Runtime (Node)", exe);
                        }
                        continue;
                    }

                    // 自定义扩展品牌进程识别
                    if (customMatchers.Count > 0)
                    {
                        foreach (var (brandName, exeStem, dirPrefix) in customMatchers)
                        {
                            if (!name.Equals(exeStem, StringComparison.OrdinalIgnoreCase)) continue;
                            string? exe = null;
                            try { exe = p.MainModule?.FileName; } catch { }
                            if (dirPrefix is null || exe is null || exe.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                map[p.Id] = (brandName, $"{brandName} ({name})", exe);
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }
        return map;
    }

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5; // TCP_TABLE_OWNER_PID_ALL

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref uint pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);
}
