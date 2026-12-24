using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;
using Core.Common.Utils;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Core.Proxy.Monitor;
using Core.Proxy.Relay;

namespace Core.Proxy.Controller;

public enum ProxyState { Stopped, Starting, Started, Reconnecting, Stopping }

public record UpstreamSettings(string Host, int Port, string Username, string Password, string Scheme = "socks5")
{
    public string NormalizedScheme =>
        string.Equals(Scheme?.Trim(), "http", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Scheme?.Trim(), "https", StringComparison.OrdinalIgnoreCase)
            ? "http"
            : "socks5";

    public bool IsHttp => NormalizedScheme == "http";
}

public record FilterSettings(
    bool FilterLoopback, bool FilterIntranet, bool FilterParent,
    bool FilterIcmp, int IcmpDelayMs,
    bool FilterDns, bool DnsProxy, string DnsHost, string DnsPort,
    bool UseLocalDnsBridge = false);

public record UpstreamProbeResult(bool Healthy, string? ResolvedIp, string Reason);

/// <summary>上游代理探活接口（支持 SOCKS5 与 HTTP CONNECT，便于单元测试 mock）。</summary>
public interface IUpstreamProber
{
    Task<UpstreamProbeResult> ProbeAsync(UpstreamSettings upstream, CancellationToken ct);
}

/// <summary>默认上游代理探活器（纯 IPv4 优先建连 + SOCKS5 握手或 HTTP CONNECT 握手 + 账密认证，4s 超时）。</summary>
public sealed class Socks5UpstreamProber : IUpstreamProber
{
    public static Socks5UpstreamProber Default { get; } = new();

    public async Task<UpstreamProbeResult> ProbeAsync(UpstreamSettings upstream, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(upstream.Host) || upstream.Port is <= 0 or > 65535)
            return new UpstreamProbeResult(false, null, "上游代理地址或端口无效");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));

        IPAddress? targetIp = null;
        try
        {
            if (IPAddress.TryParse(upstream.Host.Trim(), out var literal))
            {
                targetIp = literal;
            }
            else
            {
                var addrs = await Dns.GetHostAddressesAsync(upstream.Host.Trim(), cts.Token).ConfigureAwait(false);
                targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                    ?? addrs.FirstOrDefault();
                if (targetIp is null)
                    return new UpstreamProbeResult(false, null, $"域名无法解析：{upstream.Host}");
            }

            using var socket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };
            await socket.ConnectAsync(targetIp, upstream.Port, cts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            if (upstream.IsHttp)
                return await ProbeHttpConnectAsync(stream, targetIp.ToString(), upstream, cts.Token).ConfigureAwait(false);

            bool hasAuth = !string.IsNullOrEmpty(upstream.Username);
            byte[] hello = hasAuth
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };
            await stream.WriteAsync(hello, cts.Token).ConfigureAwait(false);

            var resp = new byte[2];
            await stream.ReadExactlyAsync(resp, cts.Token).ConfigureAwait(false);
            if (resp[0] != 0x05)
                return new UpstreamProbeResult(false, targetIp.ToString(), "非标准 SOCKS5 应答（若该端口是 HTTP 代理，请把上方协议切为 HTTP）");
            if (resp[1] == 0xFF)
                return new UpstreamProbeResult(false, targetIp.ToString(), "上游拒绝当前认证方式");

            if (resp[1] == 0x02)
            {
                var uBytes = Encoding.UTF8.GetBytes(upstream.Username ?? "");
                var pBytes = Encoding.UTF8.GetBytes(upstream.Password ?? "");
                if (uBytes.Length > 255 || pBytes.Length > 255)
                    return new UpstreamProbeResult(false, targetIp.ToString(), "用户名或密码超长");
                var auth = new byte[3 + uBytes.Length + pBytes.Length];
                auth[0] = 0x01;
                auth[1] = (byte)uBytes.Length;
                Buffer.BlockCopy(uBytes, 0, auth, 2, uBytes.Length);
                auth[2 + uBytes.Length] = (byte)pBytes.Length;
                Buffer.BlockCopy(pBytes, 0, auth, 3 + uBytes.Length, pBytes.Length);
                await stream.WriteAsync(auth, cts.Token).ConfigureAwait(false);

                var authResp = new byte[2];
                await stream.ReadExactlyAsync(authResp, cts.Token).ConfigureAwait(false);
                if (authResp[1] != 0x00)
                    return new UpstreamProbeResult(false, targetIp.ToString(), "SOCKS5 账密认证失败");
            }
            else if (resp[1] != 0x00)
            {
                return new UpstreamProbeResult(false, targetIp.ToString(), $"不支持的 SOCKS5 认证方法 0x{resp[1]:X2}");
            }

            return new UpstreamProbeResult(true, targetIp.ToString(), "OK");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpstreamProbeResult(false, targetIp?.ToString(), upstream.IsHttp ? "上游 HTTP 代理握手超时" : "上游 SOCKS5 握手超时");
        }
        catch (Exception ex)
        {
            return new UpstreamProbeResult(false, targetIp?.ToString(), ex.Message);
        }
    }

    /// <summary>检测 SOCKS5 上游是否支持 UDP ASSOCIATE（供 UI 诊断提示，即使不支持也可由内置 TCP/DoH DNS 中转桥完全接管）。</summary>
    public async Task<bool> ProbeSocks5UdpAssociateAsync(UpstreamSettings upstream, CancellationToken ct)
    {
        if (upstream.IsHttp) return false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var socket = await LocalSocks5RelayBridge.ConnectIpv4FirstAsync(upstream.Host, upstream.Port, cts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket, ownsSocket: false);

            bool hasAuth = !string.IsNullOrEmpty(upstream.Username);
            await stream.WriteAsync(hasAuth ? new byte[] { 0x05, 0x02, 0x00, 0x02 } : new byte[] { 0x05, 0x01, 0x00 }, cts.Token).ConfigureAwait(false);
            var h = new byte[2];
            await stream.ReadExactlyAsync(h, cts.Token).ConfigureAwait(false);
            if (h[0] != 0x05) return false;
            if (h[1] == 0x02)
            {
                var u = Encoding.UTF8.GetBytes(upstream.Username ?? "");
                var p = Encoding.UTF8.GetBytes(upstream.Password ?? "");
                var auth = new byte[3 + u.Length + p.Length];
                auth[0] = 0x01; auth[1] = (byte)u.Length;
                Buffer.BlockCopy(u, 0, auth, 2, u.Length);
                auth[2 + u.Length] = (byte)p.Length;
                Buffer.BlockCopy(p, 0, auth, 3 + u.Length, p.Length);
                await stream.WriteAsync(auth, cts.Token).ConfigureAwait(false);
                var ar = new byte[2];
                await stream.ReadExactlyAsync(ar, cts.Token).ConfigureAwait(false);
                if (ar[1] != 0x00) return false;
            }
            else if (h[1] != 0x00) return false;

            await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, cts.Token).ConfigureAwait(false);
            var rep = new byte[4];
            await stream.ReadExactlyAsync(rep, cts.Token).ConfigureAwait(false);
            return rep[0] == 0x05 && rep[1] == 0x00;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<UpstreamProbeResult> ProbeHttpConnectAsync(
        Stream stream, string resolvedIp, UpstreamSettings upstream, CancellationToken ct)
    {
        var sb = new StringBuilder(192);
        sb.Append("CONNECT oauth2.googleapis.com:443 HTTP/1.1\r\nHost: oauth2.googleapis.com:443\r\n");
        if (!string.IsNullOrEmpty(upstream.Username))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{upstream.Username}:{upstream.Password}"));
            sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
        }
        sb.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);

        var buf = new byte[4096];
        int filled = 0;
        int lineEnd = -1;
        while (filled < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(filled, buf.Length - filled), ct).ConfigureAwait(false);
            if (n <= 0) break;
            filled += n;
            lineEnd = Array.IndexOf(buf, (byte)'\n', 0, filled);
            if (lineEnd >= 0) break;
        }
        if (filled <= 0)
            return new UpstreamProbeResult(false, resolvedIp, "上游 HTTP 代理提前关闭连接");

        var firstLine = Encoding.ASCII.GetString(buf, 0, lineEnd >= 0 ? lineEnd : filled).Trim();
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) || !int.TryParse(parts[1], out int status))
            return new UpstreamProbeResult(false, resolvedIp, "非标准 HTTP 代理应答（若该端口是 SOCKS5，请切回 SOCKS5）");

        if (status is >= 200 and < 300)
            return new UpstreamProbeResult(true, resolvedIp, "OK");
        if (status == 407)
            return new UpstreamProbeResult(false, resolvedIp, "HTTP 代理账密认证失败（407）");
        return new UpstreamProbeResult(false, resolvedIp, $"HTTP CONNECT 被拒（HTTP {status}）");
    }
}

/// <summary>
/// 代理启停状态机 + 健康看门狗与断线自动重连：
/// - 启动序列：管理员自检 → 驱动就绪 → Filter 开关 → DNS → 上游 SOCKS5 → 规则 → aio_init；
/// - 运行期看门狗：周期性检测 netfilter2 服务与上游 SOCKS5 握手、监听系统网络变化与休眠唤醒；
/// - 异常自愈：连续探测失败或网络/休眠恢复后自动切入 Reconnecting，待上游可用后干净重建 aio_free → aio_init。
/// </summary>
public class ProxyController : IDisposable
{
    private sealed record ActiveProfile(
        UpstreamSettings Upstream,
        FilterSettings Filters,
        IReadOnlyList<string> Handle,
        IReadOnlyList<string> Bypass,
        bool AutoReconnect,
        string ResolvedUpstreamIp);

    private readonly IAioInterop _aio;
    private readonly INetFilterDriverService _driver;
    private readonly IUpstreamProber _prober;
    private readonly ProxyConnectionTracker? _connectionTracker;
    private readonly Func<bool> _isAdministrator;
    private readonly TimeSpan _healthCheckInterval;
    private readonly bool _hasCustomHealthInterval;
    private readonly TimeSpan _retryQuickInterval;
    private readonly object _gate = new();
    private readonly object _engineGate = new();

    private ProxyState _state = ProxyState.Stopped;
    private string _healthMessage = "";
    private ActiveProfile? _activeProfile;
    private CancellationTokenSource? _watchdogCts;
    private SemaphoreSlim? _wakeSignal;
    private volatile bool _forceRecycleFlag;
    private volatile bool _probeRequestedFlag;
    private bool _networkEventsHooked;
    private int _reconnectCount;
    private long _lastNetworkEventUtcTicks;
    private DateTimeOffset? _lastStartedAt;
    private int _stickyRelayPort;
    private LocalSocks5RelayBridge? _relayBridge;

    public int? ActiveRelayPort { get { lock (_engineGate) return _relayBridge?.ListenPort; } }
    public bool IsHttpRelayActive { get { lock (_engineGate) return _relayBridge?.IsHttpRelay == true; } }
    public bool IsDnsTcpRelayActive { get { lock (_engineGate) return _relayBridge?.IsDnsTcpRelay == true; } }
    public DateTimeOffset? LastStartedAt { get { lock (_gate) return _lastStartedAt; } }
    public UpstreamSettings? ActiveUpstream { get { lock (_gate) return _activeProfile?.Upstream; } }

    public ProxyState State
    {
        get { lock (_gate) return _state; }
    }

    public string HealthMessage
    {
        get { lock (_gate) return _healthMessage; }
    }

    public bool IsActiveOrReconnecting => State is ProxyState.Started or ProxyState.Starting or ProxyState.Reconnecting;

    public event Action<ProxyState>? StateChanged;
    public event Action<string>? HealthMessageChanged;
    public event Action<int>? Reconnected;

    public ProxyController(
        IAioInterop aio,
        INetFilterDriverService driver,
        IUpstreamProber? prober = null,
        TimeSpan? healthCheckInterval = null,
        TimeSpan? retryQuickInterval = null,
        Func<bool>? isAdministrator = null,
        ProxyConnectionTracker? connectionTracker = null,
        int preferredRelayPort = 0)
    {
        _aio = aio;
        _driver = driver;
        _prober = prober ?? Socks5UpstreamProber.Default;
        _connectionTracker = connectionTracker;
        _isAdministrator = isAdministrator ?? AdminCheck.IsAdministrator;
        _hasCustomHealthInterval = healthCheckInterval.HasValue;
        _healthCheckInterval = healthCheckInterval ?? TimeSpan.FromSeconds(8);
        _retryQuickInterval = retryQuickInterval ?? TimeSpan.FromSeconds(2);
        _stickyRelayPort = preferredRelayPort is > 0 and <= 65535 ? preferredRelayPort : 0;
    }

    private void SetState(ProxyState s, string? healthMessage = null)
    {
        bool msgChanged = false;
        lock (_gate)
        {
            _state = s;
            if (healthMessage is not null && _healthMessage != healthMessage)
            {
                _healthMessage = healthMessage;
                msgChanged = true;
            }
        }
        try { StateChanged?.Invoke(s); } catch { /* 避免 UI 关闭阶段订阅方异常中断释放流程 */ }
        if (msgChanged)
        {
            try { HealthMessageChanged?.Invoke(healthMessage!); } catch { }
        }
    }

    private void SetHealthMessage(string message)
    {
        lock (_gate)
        {
            if (_healthMessage == message) return;
            _healthMessage = message;
        }
        try { HealthMessageChanged?.Invoke(message); } catch { }
    }

    /// <summary>启动拦截。失败抛异常并回滚到 Stopped。</summary>
    public void Start(
        UpstreamSettings upstream,
        FilterSettings filters,
        IReadOnlyList<string> handle,
        IReadOnlyList<string> bypass,
        bool autoReconnect = true)
    {
        if (!_isAdministrator())
            throw new UnauthorizedAccessException("进程代理需要管理员权限（拦截系统网络流量必须提权）");
        if (string.IsNullOrWhiteSpace(upstream.Host))
            throw new ArgumentException("上游代理地址为空");
        if (upstream.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstream), "上游代理端口必须在 1~65535 之间");

        lock (_gate)
        {
            if (_state is ProxyState.Started or ProxyState.Starting or ProxyState.Reconnecting or ProxyState.Stopping)
                throw new InvalidOperationException("代理正在运行或状态切换中");
            _state = ProxyState.Starting;
            _healthMessage = "正在初始化驱动与拦截规则…";
        }
        try { StateChanged?.Invoke(ProxyState.Starting); } catch { }
        try { HealthMessageChanged?.Invoke("正在初始化驱动与拦截规则…"); } catch { }

        try
        {
            string resolvedIp;
            lock (_engineGate)
            {
                resolvedIp = InitializeEngineLocked(upstream, filters, handle, bypass);
            }

            var profile = new ActiveProfile(
                upstream, filters, handle.ToList(), bypass.ToList(), autoReconnect, resolvedIp);

            lock (_gate)
            {
                _activeProfile = profile;
                _reconnectCount = 0;
                _forceRecycleFlag = false;
                _probeRequestedFlag = false;
                _lastStartedAt = DateTimeOffset.UtcNow;
            }

            var modeTags = new List<string>();
            if (IsHttpRelayActive) modeTags.Add("HTTP→SOCKS5 内置中转");
            if (IsDnsTcpRelayActive) modeTags.Add("DNS TCP/DoH 中转（免上游 UDP）");
            if (autoReconnect) modeTags.Add("断线自动重连");
            var health = modeTags.Count > 0
                ? $"链路正常（{string.Join(" · ", modeTags)}）"
                : "链路正常";

            SetState(ProxyState.Started, health);
            AppLog.Info($"进程代理已启动 → {upstream.NormalizedScheme}://{upstream.Host}:{upstream.Port}（Handle {handle.Count} 条 / Bypass {bypass.Count} 条，{health}）");

            if (autoReconnect)
                StartWatchdog(profile);
        }
        catch (Exception ex)
        {
            AppLog.Error($"进程代理启动失败：{ex.Message}", ex);
            lock (_engineGate)
            {
                DisposeBridgesLocked();
                try { _aio.Free(); } catch { /* ignore */ }
            }
            SetState(ProxyState.Stopped, "");
            throw;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_state == ProxyState.Stopped || _state == ProxyState.Stopping) return;
            _state = ProxyState.Stopping;
            _activeProfile = null;
        }
        try { StateChanged?.Invoke(ProxyState.Stopping); } catch { }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        StopWatchdog();

        lock (_engineGate)
        {
            // 先强制断开本地中转桥与全部活跃回环套接字，让 Redirector.bin 立刻感知连接结束、加速 aio_free 退出
            DisposeBridgesLocked();
            try
            {
                _aio.Free();
                AppLog.Info($"进程代理已停止（耗时 {sw.ElapsedMilliseconds}ms）");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"aio_free 异常：{ex.Message}");
            }
        }
        SetState(ProxyState.Stopped, "");
    }

    /// <summary>
    /// 零内核空窗期无缝切换上游代理（用于“一账号一静态出口”切号联动）：
    /// 当本地混合中转桥运行中时，原地原子热更新中转桥的上游目标并切断旧存量长连接，
    /// 全程不卸载 netfilter2 内核驱动（绝不调用 aio_free），彻底杜绝切换瞬间直连漏包。
    /// </summary>
    public void SwitchUpstream(UpstreamSettings newUpstream)
    {
        if (string.IsNullOrWhiteSpace(newUpstream.Host))
            throw new ArgumentException("上游代理地址为空", nameof(newUpstream));
        if (newUpstream.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(newUpstream), "上游代理端口必须在 1~65535 之间");

        ActiveProfile? profile;
        lock (_gate)
        {
            if (_state != ProxyState.Started || _activeProfile is null)
                return;
            profile = _activeProfile;
        }

        if (string.Equals(profile.Upstream.Host, newUpstream.Host, StringComparison.OrdinalIgnoreCase)
            && profile.Upstream.Port == newUpstream.Port
            && string.Equals(profile.Upstream.Username ?? "", newUpstream.Username ?? "", StringComparison.Ordinal)
            && string.Equals(profile.Upstream.Password ?? "", newUpstream.Password ?? "", StringComparison.Ordinal)
            && string.Equals(profile.Upstream.NormalizedScheme, newUpstream.NormalizedScheme, StringComparison.Ordinal))
        {
            return;
        }

        string newIp = ResolveUpstream(newUpstream.Host);
        var resolved = newUpstream with { Host = newIp };

        lock (_engineGate)
        {
            if (_relayBridge is { IsAcceptLoopAlive: true })
            {
                var filters = profile.Filters;
                bool useDnsTcpRelay = filters.FilterDns && filters.DnsProxy
                    && (filters.UseLocalDnsBridge || newUpstream.IsHttp || _connectionTracker is not null);
                string dnsHost = string.IsNullOrWhiteSpace(filters.DnsHost) ? "1.1.1.1" : filters.DnsHost.Trim();
                int dnsPortInt = int.TryParse(filters.DnsPort?.Trim(), out var dp) && dp is > 0 and <= 65535 ? dp : 53;

                _relayBridge.UpdateTarget(
                    resolved,
                    enableDnsOverTcp: useDnsTcpRelay,
                    primaryDnsHost: dnsHost,
                    primaryDnsPort: dnsPortInt,
                    displayUpstreamHost: newUpstream.Host);
                // 切断旧账号/旧上游的存量 TCP 连接，防止复用到旧出口 IP；本地监听端口与内核驱动零中断
                _relayBridge.DisconnectAllActiveConnections();
            }
            else
            {
                try { _aio.Free(); } catch { /* ignore */ }
                newIp = InitializeEngineLocked(newUpstream, profile.Filters, profile.Handle, profile.Bypass);
            }
        }

        lock (_gate)
        {
            if (_activeProfile is not null)
                _activeProfile = _activeProfile with { Upstream = newUpstream, ResolvedUpstreamIp = newIp };
        }

        var msg = $"已无缝切换上游 → {newUpstream.NormalizedScheme.ToUpperInvariant()} {newUpstream.Host}:{newUpstream.Port}";
        SetHealthMessage(msg);
        AppLog.Info($"[进程代理] {msg}");
        WakeWatchdog();
    }

    /// <summary>
    /// 热重载拦截规则：保留本地混合中转桥监听端口持续存活（不断开已绑定代理环境变量的客户端通道），
    /// 避免 Stop() + Start() 销毁桥端口导致的连接被拒与更长空窗期。
    /// </summary>
    public void ReloadRules(
        UpstreamSettings upstream,
        FilterSettings filters,
        IReadOnlyList<string> handle,
        IReadOnlyList<string> bypass)
    {
        if (!_isAdministrator())
            throw new UnauthorizedAccessException("进程代理需要管理员权限（拦截系统网络流量必须提权）");
        if (string.IsNullOrWhiteSpace(upstream.Host))
            throw new ArgumentException("上游代理地址为空");
        if (upstream.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstream), "上游代理端口必须在 1~65535 之间");

        bool autoReconnect;
        lock (_gate)
        {
            if (_state != ProxyState.Started || _activeProfile is null)
            {
                autoReconnect = _activeProfile?.AutoReconnect ?? true;
                goto FallbackFullRestart;
            }
            autoReconnect = _activeProfile.AutoReconnect;
        }

        string resolvedIp;
        lock (_engineGate)
        {
            bool preserveBridge = _relayBridge is { IsAcceptLoopAlive: true };
            if (preserveBridge)
                _relayBridge!.DisconnectAllActiveConnections();
            else
                DisposeBridgesLocked();

            try { _aio.Free(); } catch { /* ignore */ }

            resolvedIp = InitializeEngineLocked(
                upstream, filters, handle, bypass,
                reuseHealthyRelayBridge: preserveBridge);
        }

        lock (_gate)
        {
            _activeProfile = new ActiveProfile(
                upstream, filters, handle.ToList(), bypass.ToList(), autoReconnect, resolvedIp);
        }

        AppLog.Info($"[进程代理] 热重载内核规则完成（Handle {handle.Count} 条 / Bypass {bypass.Count} 条，中转桥端口保持 {ActiveRelayPort?.ToString() ?? "直连"}）");
        WakeWatchdog();
        return;

    FallbackFullRestart:
        Stop();
        Start(upstream, filters, handle, bypass, autoReconnect);
    }

    /// <summary>
    /// 外部通知系统刚从睡眠/休眠唤醒或网络切换，立刻触发看门狗体检与按需重建。
    /// forceRecycle=true（休眠唤醒/断网恢复）会强制重建内核拦截通道；
    /// forceRecycle=false（普通本机网络地址变更）会立即执行完整健康体检，仅在异常或上游 IP 变更时重连，避免无谓抖动。
    /// </summary>
    public void NotifyNetworkOrPowerResume(string reason = "系统休眠唤醒/网络变更", bool forceRecycle = true)
    {
        if (State is not (ProxyState.Started or ProxyState.Reconnecting)) return;
        if (forceRecycle)
        {
            AppLog.Info($"[代理看门狗] 捕获事件：{reason}，立即检查链路并重建通道");
            _forceRecycleFlag = true;
        }
        else
        {
            AppLog.Info($"[代理看门狗] 捕获事件：{reason}，立即体检链路（健康则保持现有连接）");
            _probeRequestedFlag = true;
        }
        WakeWatchdog();
    }

    // ---------- 看门狗与自动重连 ----------

    private void StartWatchdog(ActiveProfile profile)
    {
        StopWatchdog();
        var cts = new CancellationTokenSource();
        var wake = new SemaphoreSlim(0, 1);

        lock (_gate)
        {
            _watchdogCts = cts;
            _wakeSignal = wake;
        }

        HookNetworkEvents();
        _ = Task.Run(() => RunWatchdogLoopAsync(profile, wake, cts.Token));
    }

    private void StopWatchdog()
    {
        CancellationTokenSource? cts;
        SemaphoreSlim? wake;
        lock (_gate)
        {
            cts = _watchdogCts; _watchdogCts = null;
            wake = _wakeSignal; _wakeSignal = null;
        }
        // 先立刻唤醒并取消看门狗线程，再卸载系统网络监听，减少锁竞争等待
        try { cts?.Cancel(); } catch { }
        try { wake?.Release(); } catch { }
        try { cts?.Dispose(); } catch { }
        UnhookNetworkEvents();
    }

    private void WakeWatchdog()
    {
        SemaphoreSlim? wake;
        lock (_gate) wake = _wakeSignal;
        try
        {
            if (wake is not null && wake.CurrentCount == 0)
                wake.Release();
        }
        catch { /* ignore */ }
    }

    private void HookNetworkEvents()
    {
        lock (_gate)
        {
            if (_networkEventsHooked) return;
            _networkEventsHooked = true;
        }
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
        catch { /* ignore */ }
    }

    private void UnhookNetworkEvents()
    {
        lock (_gate)
        {
            if (!_networkEventsHooked) return;
            _networkEventsHooked = false;
        }
        try
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
        catch { /* ignore */ }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        long now = DateTimeOffset.UtcNow.UtcTicks;
        long prev = Interlocked.Read(ref _lastNetworkEventUtcTicks);
        if (now - prev < TimeSpan.FromSeconds(6).Ticks)
            return;
        Interlocked.Exchange(ref _lastNetworkEventUtcTicks, now);
        // Windows 虚拟网卡/IPv6/DHCP 续租会高频触发地址变更：仅触发立即体检，健康时不强制拆建通道
        NotifyNetworkOrPowerResume("本机网络地址变更", forceRecycle: false);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => NotifyNetworkOrPowerResume(e.IsAvailable ? "网络连接已恢复" : "本机网络暂时断开", forceRecycle: true);

    private ulong SafeGetUploadedBytes()
    {
        try { return _aio.GetUploadedBytes(); }
        catch { return 0; }
    }

    private ulong SafeGetDownloadedBytes()
    {
        try { return _aio.GetDownloadedBytes(); }
        catch { return 0; }
    }

    private async Task<(bool Healthy, string Reason)> VerifyLocalRelayHealthyAsync(CancellationToken ct)
    {
        LocalSocks5RelayBridge? bridge;
        lock (_engineGate) bridge = _relayBridge;
        if (bridge is null) return (true, "OK");
        if (!bridge.IsAcceptLoopAlive)
            return (false, "本地中转桥监听已中断");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await sock.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token).ConfigureAwait(false);
            using var stream = new NetworkStream(sock, ownsSocket: false);
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token).ConfigureAwait(false);
            var resp = new byte[2];
            await stream.ReadExactlyAsync(resp, cts.Token).ConfigureAwait(false);
            return resp[0] == 0x05 && resp[1] == 0x00
                ? (true, "OK")
                : (false, "本地中转桥握手应答异常");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "本地中转桥握手超时");
        }
        catch (Exception ex)
        {
            return (false, $"本地中转桥连接异常：{ex.Message}");
        }
    }

    private async Task RunWatchdogLoopAsync(ActiveProfile profile, SemaphoreSlim wake, CancellationToken ct)
    {
        int consecutiveFailures = 0;
        int zeroDownlinkStallCycles = 0;
        var currentProfile = profile;
        ulong lastUploadedBytes = SafeGetUploadedBytes();
        ulong lastDownloadedBytes = SafeGetDownloadedBytes();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // HTTP 上游默认 30s 探活一次（避免高频外网 CONNECT 建连消耗住宅代理配额），SOCKS5 保持 8s 本地节点握手
                var normalInterval = !_hasCustomHealthInterval && currentProfile.Upstream.IsHttp
                    ? TimeSpan.FromSeconds(30)
                    : _healthCheckInterval;
                var waitDelay = consecutiveFailures > 0 ? _retryQuickInterval : normalInterval;
                await WaitOrWakeAsync(wake, waitDelay, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                if (State is ProxyState.Stopped or ProxyState.Stopping) break;

                // 同步外部 SwitchUpstream / ReloadRules 原子更新后的最新活动配置，防止看门狗沿用旧上游引发误重连
                lock (_gate)
                {
                    if (_activeProfile is not null)
                        currentProfile = _activeProfile;
                }

                bool forceRecycle = _forceRecycleFlag;
                _forceRecycleFlag = false;
                bool immediateProbe = _probeRequestedFlag;
                _probeRequestedFlag = false;

                bool driverRunning = false;
                try { driverRunning = _driver.IsServiceRunning(); } catch { driverRunning = false; }

                // 统计本周期真实上下行增量：
                // 1) 若有真实下行流量，说明端到端隧道正在正常回传数据；
                // 2) 若连续 2 个周期持续有上行请求（deltaUp >= 1024 B）但下行恒为 0 B（有上传无下载黑洞），自动触发全量停启自愈！
                ulong nowUploadedBytes = SafeGetUploadedBytes();
                ulong nowDownloadedBytes = SafeGetDownloadedBytes();
                ulong deltaUp = nowUploadedBytes >= lastUploadedBytes ? nowUploadedBytes - lastUploadedBytes : 0;
                ulong deltaDown = nowDownloadedBytes >= lastDownloadedBytes ? nowDownloadedBytes - lastDownloadedBytes : 0;
                lastUploadedBytes = nowUploadedBytes;
                lastDownloadedBytes = nowDownloadedBytes;

                bool hasFreshDownload = deltaDown > 0;
                bool trafficBlackhole = false;
                if (hasFreshDownload)
                {
                    zeroDownlinkStallCycles = 0;
                }
                else if (deltaUp >= 1024)
                {
                    zeroDownlinkStallCycles++;
                    if (zeroDownlinkStallCycles >= 2)
                    {
                        trafficBlackhole = true;
                        zeroDownlinkStallCycles = 0;
                    }
                }
                else
                {
                    zeroDownlinkStallCycles = 0;
                }

                var (localRelayHealthy, localRelayReason) = await VerifyLocalRelayHealthyAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                // HTTP 上游在驱动正常、本地中转桥正常、无网络切换且本周期有真实下行响应流量回传时，跳过主动外网 CONNECT 探活
                if (driverRunning && localRelayHealthy && !trafficBlackhole && !forceRecycle && !immediateProbe && consecutiveFailures == 0
                    && currentProfile.Upstream.IsHttp && hasFreshDownload)
                {
                    continue;
                }

                var probe = await _prober.ProbeAsync(currentProfile.Upstream, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                bool upstreamIpChanged = probe.Healthy
                    && !string.IsNullOrEmpty(probe.ResolvedIp)
                    && !string.Equals(probe.ResolvedIp, currentProfile.ResolvedUpstreamIp, StringComparison.OrdinalIgnoreCase);

                if (driverRunning && localRelayHealthy && !trafficBlackhole && probe.Healthy && !forceRecycle && !upstreamIpChanged)
                {
                    if (immediateProbe)
                        AppLog.Debug("[代理看门狗] 网络地址变更后体检通过，链路与上游均健康，保持现有中转桥不断流");
                    consecutiveFailures = 0;
                    continue;
                }

                // 仅上游偶发抖动 1 次且驱动与本地中转桥均正常：2 秒后快速复检，避免 1 秒闪断触发不必要重连
                if (driverRunning && localRelayHealthy && !trafficBlackhole && !probe.Healthy && !forceRecycle && consecutiveFailures == 0)
                {
                    consecutiveFailures = 1;
                    AppLog.Debug($"[代理看门狗] 上游探活首次异常（{probe.Reason}），{_retryQuickInterval.TotalSeconds:0.#}s 后复检");
                    continue;
                }

                var triggerReason = !driverRunning ? "netfilter2 驱动未运行"
                    : !localRelayHealthy ? localRelayReason
                    : trafficBlackhole ? "检测到有上行无下行假死黑洞，自动执行全量停启恢复"
                    : upstreamIpChanged ? $"上游域名解析 IP 变更为 {probe.ResolvedIp}"
                    : forceRecycle ? "系统网络变更或休眠唤醒"
                    : probe.Reason;

                AppLog.Warn($"[代理看门狗] 检测到代理链路异常（{triggerReason}），进入自动重连流程");
                SetState(ProxyState.Reconnecting, $"链路中断（{triggerReason}），正在等待恢复并自动重连…");

                // 持续退避重连，直到上游恢复且 aio_init 重建成功，或用户手动停止代理
                bool bridgeNeedsRecreate = !localRelayHealthy;
                int attempt = 0;
                int[] backoffSecs = { 2, 4, 6, 10, 15 };

                while (!ct.IsCancellationRequested && State == ProxyState.Reconnecting)
                {
                    attempt++;
                    var recheck = await _prober.ProbeAsync(currentProfile.Upstream, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;

                    if (recheck.Healthy)
                    {
                        SetHealthMessage($"上游已恢复，正在重建拦截引擎（第 {attempt} 次）…");
                        try
                        {
                            // 若本地中转桥自身健康：仅强断旧活跃回环连接以加速 aio_free，保留 127.0.0.1:{ListenPort} 监听不换端口；
                            // 若中转桥自身已异常：释放旧桥并在新建时优先复用原端口
                            bool preserveBridge = false;
                            lock (_engineGate)
                            {
                                if (ct.IsCancellationRequested || State != ProxyState.Reconnecting) break;
                                if (!bridgeNeedsRecreate && _relayBridge is { IsAcceptLoopAlive: true })
                                {
                                    _relayBridge.DisconnectAllActiveConnections();
                                    preserveBridge = true;
                                }
                                else
                                {
                                    DisposeBridgesLocked();
                                }
                                try { _aio.Free(); } catch { /* ignore */ }
                            }

                            // 生产环境下留出 200ms 供内核驱动与回环套接字彻底排空，再执行全新 aio_init（等同于手动再点「启动代理」）
                            if (_retryQuickInterval >= TimeSpan.FromSeconds(1))
                            {
                                await Task.Delay(200, ct).ConfigureAwait(false);
                            }

                            string newIp;
                            lock (_engineGate)
                            {
                                if (ct.IsCancellationRequested || State != ProxyState.Reconnecting) break;
                                newIp = InitializeEngineLocked(
                                    currentProfile.Upstream,
                                    currentProfile.Filters,
                                    currentProfile.Handle,
                                    currentProfile.Bypass,
                                    reuseHealthyRelayBridge: preserveBridge);
                            }

                            if (ct.IsCancellationRequested || State != ProxyState.Reconnecting) break;

                            currentProfile = currentProfile with { ResolvedUpstreamIp = newIp };
                            int totalReconnects;
                            lock (_gate)
                            {
                                _activeProfile = currentProfile;
                                _reconnectCount++;
                                totalReconnects = _reconnectCount;
                            }

                            consecutiveFailures = 0;
                            zeroDownlinkStallCycles = 0;
                            lastUploadedBytes = SafeGetUploadedBytes();
                            lastDownloadedBytes = SafeGetDownloadedBytes();
                            _forceRecycleFlag = false;
                            _probeRequestedFlag = false;
                            var okMsg = $"已于 {DateTime.Now:HH:mm:ss} 自动重连恢复（累计恢复 {totalReconnects} 次）";
                            SetState(ProxyState.Started, okMsg);
                            AppLog.Info($"[代理看门狗] 进程代理重连成功 → {currentProfile.Upstream.NormalizedScheme}://{currentProfile.Upstream.Host}:{currentProfile.Upstream.Port}");
                            try { Reconnected?.Invoke(totalReconnects); } catch { }
                            break;
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn($"[代理看门狗] 第 {attempt} 次重建拦截引擎失败：{ex.Message}");
                            SetHealthMessage($"自动重连第 {attempt} 次失败（{ex.Message}），即将重试…");
                        }
                    }
                    else
                    {
                        SetHealthMessage($"等待上游 {currentProfile.Upstream.NormalizedScheme.ToUpperInvariant()} 恢复（第 {attempt} 次：{recheck.Reason}）…");
                    }

                    int waitSec = backoffSecs[Math.Min(attempt - 1, backoffSecs.Length - 1)];
                    // 单元测试短周期场景按比例缩短退避等待
                    var delay = _retryQuickInterval < TimeSpan.FromSeconds(1)
                        ? _retryQuickInterval
                        : TimeSpan.FromSeconds(waitSec);
                    await WaitOrWakeAsync(wake, delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        catch (Exception ex)
        {
            AppLog.Error($"[代理看门狗] 异常退出：{ex.Message}", ex);
        }
    }

    private static async Task WaitOrWakeAsync(SemaphoreSlim wake, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await wake.WaitAsync(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    // ---------- 底层 aio 初始化序列 ----------

    private void DisposeBridgesLocked()
    {
        if (_relayBridge is { ListenPort: > 0 } existing && _stickyRelayPort <= 0)
            _stickyRelayPort = existing.ListenPort;
        try { _relayBridge?.Dispose(); } catch { }
        _relayBridge = null;
    }

    private string InitializeEngineLocked(
        UpstreamSettings upstream,
        FilterSettings filters,
        IReadOnlyList<string> handle,
        IReadOnlyList<string> bypass,
        bool reuseHealthyRelayBridge = false)
    {
        bool createdBridgeThisCall = false;
        if (!reuseHealthyRelayBridge)
        {
            // 非原地复用路径：先释放旧中转桥（重连重建时不遗留端口）
            DisposeBridgesLocked();
        }

        try
        {
            // 1. 驱动就绪（安装/升级 netfilter2）
            _driver.EnsureInstalled();

            // 2. 先解析上游地址；当上游是 HTTP 或启用了 DNS TCP/DoH 中转时，拉起统一本地 SOCKS5 中转桥
            var upstreamIp = ResolveUpstream(upstream.Host);
            var resolvedUpstream = upstream with { Host = upstreamIp };

            bool useDnsTcpRelay = filters.FilterDns && filters.DnsProxy && (filters.UseLocalDnsBridge || upstream.IsHttp || _connectionTracker is not null);
            bool useLocalRelay = upstream.IsHttp || useDnsTcpRelay || _connectionTracker is not null;

            // 3. 过滤开关（布尔值按 netch 协议传 "true"/"false" 字符串）
            DialFlag(AioType.FilterLoopback, filters.FilterLoopback);
            DialFlag(AioType.FilterIntranet, filters.FilterIntranet);
            DialFlag(AioType.FilterParent, filters.FilterParent);
            DialFlag(AioType.FilterIcmp, filters.FilterIcmp);
            DialFlag(AioType.FilterTcp, filterValue: true);
            DialFlag(AioType.FilterUdp, filterValue: true);
            DialFlag(AioType.FilterDns, filters.FilterDns);

            // 4. ICMP 伪装延迟
            if (filters.FilterIcmp)
                DialOrThrow(AioType.Icmping, Math.Max(0, filters.IcmpDelayMs).ToString());

            // 5. DNS 出口：
            //    始终走 Redirector.bin 原生验证过的 DnsProx=true（H DNS → SOCKS5 UDP ASSOCIATE → nf_udpPostReceive 回填原 DNS IP）；
            //    启用本地中转桥后，Redirector.bin 的 UDP ASSOCIATE 终结在本机 127.0.0.1 桥内，桥对外全部走纯 TCP DNS / DoH 443，
            //    彻底规避 DnsProx=false 跨网卡重写目标到 127.0.0.1 被 Windows 丢包的缺陷。
            string dnsHost = "1.1.1.1";
            int dnsPortInt = 53;
            DialFlag(AioType.DnsOnly, filterValue: false);
            if (filters.FilterDns)
            {
                dnsHost = string.IsNullOrWhiteSpace(filters.DnsHost) ? "1.1.1.1" : filters.DnsHost.Trim();
                if (!IPAddress.TryParse(dnsHost, out _))
                    throw new ArgumentException($"DNS 地址必须是有效 IP：{dnsHost}");
                dnsPortInt = int.TryParse(filters.DnsPort?.Trim(), out var dp) && dp is > 0 and <= 65535 ? dp : 53;

                DialFlag(AioType.DnsProx, filters.DnsProxy);
                DialOrThrow(AioType.DnsHost, dnsHost);
                DialOrThrow(AioType.DnsPort, dnsPortInt.ToString());
            }
            else
            {
                DialFlag(AioType.DnsProx, filterValue: false);
            }

            // 6. 上游连接（需要本地中转桥时让 Redirector.bin 连 127.0.0.1:<桥端口>，否则直连上游 SOCKS5）
            if (useLocalRelay)
            {
                if (reuseHealthyRelayBridge && _relayBridge is { IsAcceptLoopAlive: true })
                {
                    _relayBridge.UpdateTarget(
                        resolvedUpstream,
                        enableDnsOverTcp: useDnsTcpRelay,
                        primaryDnsHost: dnsHost,
                        primaryDnsPort: dnsPortInt,
                        displayUpstreamHost: upstream.Host);
                }
                else
                {
                    DisposeBridgesLocked();
                    _relayBridge = new LocalSocks5RelayBridge(
                        resolvedUpstream,
                        enableDnsOverTcp: useDnsTcpRelay,
                        primaryDnsHost: dnsHost,
                        primaryDnsPort: dnsPortInt,
                        tracker: _connectionTracker,
                        displayUpstreamHost: upstream.Host,
                        preferredPort: _stickyRelayPort);
                    createdBridgeThisCall = true;
                }

                _stickyRelayPort = _relayBridge.ListenPort;
                DialOrThrow(AioType.TgtHost, "127.0.0.1");
                DialOrThrow(AioType.TgtPort, _relayBridge.ListenPort.ToString());
                DialOrThrow(AioType.TgtUser, "");
                DialOrThrow(AioType.TgtPass, "");
            }
            else
            {
                DisposeBridgesLocked();
                DialOrThrow(AioType.TgtHost, upstreamIp);
                DialOrThrow(AioType.TgtPort, upstream.Port.ToString());
                DialOrThrow(AioType.TgtUser, upstream.Username ?? "");
                DialOrThrow(AioType.TgtPass, upstream.Password ?? "");
            }

            // 7. 规则名单
            _aio.Dial(AioType.ClrName, "");
            foreach (var b in bypass)
                DialOrThrow(AioType.BypName, b);
            foreach (var h in handle)
                DialOrThrow(AioType.AddName, h);

            // 8. 启动（aio_init 内部：WSAStartup → 提权 → 监听线程 → nf_init → 内核规则）
            if (!_aio.Init())
                throw new InvalidOperationException("aio_init 失败：拦截引擎启动被拒绝");

            return upstreamIp;
        }
        catch
        {
            if (!reuseHealthyRelayBridge || createdBridgeThisCall)
                DisposeBridgesLocked();
            throw;
        }
    }

    /// <summary>上游地址：域名解析为 IP；已是 IP 原样返回。</summary>
    private static string ResolveUpstream(string host)
    {
        if (IPAddress.TryParse(host, out _)) return host;
        var task = Dns.GetHostAddressesAsync(host);
        if (!task.Wait(TimeSpan.FromSeconds(5)))
            throw new InvalidOperationException($"上游代理域名解析超时：{host}");
        var addrs = task.Result;
        var v4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        return (v4 ?? addrs.FirstOrDefault())?.ToString() ?? throw new InvalidOperationException($"上游代理域名解析失败：{host}");
    }

    private void DialFlag(AioType type, bool filterValue)
    {
        // netch 协议：传 "true"/"false" 字符串（C++ 侧 find("false")==npos 判真）
        if (!_aio.Dial(type, filterValue ? "true" : "false"))
            throw new InvalidOperationException($"aio_dial({type}) 失败");
    }

    private void DialOrThrow(AioType type, string value)
    {
        if (!_aio.Dial(type, value))
        {
            var safeValue = type == AioType.TgtPass ? "***" : value;
            throw new InvalidOperationException($"aio_dial({type}, {safeValue}) 失败");
        }
    }

    public void Dispose() => Stop();
}
