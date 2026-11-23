using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Core.Common.Logging;
using Core.Common.Utils;
using Core.Proxy.Driver;
using Core.Proxy.Interop;

namespace Core.Proxy.Controller;

public enum ProxyState { Stopped, Starting, Started, Reconnecting, Stopping }

public record UpstreamSettings(string Host, int Port, string Username, string Password);

public record FilterSettings(
    bool FilterLoopback, bool FilterIntranet, bool FilterParent,
    bool FilterIcmp, int IcmpDelayMs,
    bool FilterDns, bool DnsProxy, string DnsHost, string DnsPort);

public record UpstreamProbeResult(bool Healthy, string? ResolvedIp, string Reason);

/// <summary>上游 SOCKS5 探活接口（便于单元测试 mock）。</summary>
public interface IUpstreamProber
{
    Task<UpstreamProbeResult> ProbeAsync(UpstreamSettings upstream, CancellationToken ct);
}

/// <summary>默认 SOCKS5 真实握手探活（纯 IPv4 优先建连 + RFC 1928 握手 + 可选账密认证，4s 超时）。</summary>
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

            bool hasAuth = !string.IsNullOrEmpty(upstream.Username);
            byte[] hello = hasAuth
                ? new byte[] { 0x05, 0x02, 0x00, 0x02 }
                : new byte[] { 0x05, 0x01, 0x00 };
            await stream.WriteAsync(hello, cts.Token).ConfigureAwait(false);

            var resp = new byte[2];
            await stream.ReadExactlyAsync(resp, cts.Token).ConfigureAwait(false);
            if (resp[0] != 0x05)
                return new UpstreamProbeResult(false, targetIp.ToString(), "非标准 SOCKS5 应答");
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
            return new UpstreamProbeResult(false, targetIp?.ToString(), "上游 SOCKS5 握手超时");
        }
        catch (Exception ex)
        {
            return new UpstreamProbeResult(false, targetIp?.ToString(), ex.Message);
        }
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
    private readonly Func<bool> _isAdministrator;
    private readonly TimeSpan _healthCheckInterval;
    private readonly TimeSpan _retryQuickInterval;
    private readonly object _gate = new();
    private readonly object _engineGate = new();

    private ProxyState _state = ProxyState.Stopped;
    private string _healthMessage = "";
    private ActiveProfile? _activeProfile;
    private CancellationTokenSource? _watchdogCts;
    private SemaphoreSlim? _wakeSignal;
    private volatile bool _networkChangedFlag;
    private bool _networkEventsHooked;
    private int _reconnectCount;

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
        Func<bool>? isAdministrator = null)
    {
        _aio = aio;
        _driver = driver;
        _prober = prober ?? Socks5UpstreamProber.Default;
        _isAdministrator = isAdministrator ?? AdminCheck.IsAdministrator;
        _healthCheckInterval = healthCheckInterval ?? TimeSpan.FromSeconds(8);
        _retryQuickInterval = retryQuickInterval ?? TimeSpan.FromSeconds(2);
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
                _networkChangedFlag = false;
            }

            SetState(ProxyState.Started, autoReconnect
                ? "链路正常（已开启断线自动重连监测）"
                : "链路正常");
            AppLog.Info($"进程代理已启动 → socks5://{upstream.Host}:{upstream.Port}（Handle {handle.Count} 条 / Bypass {bypass.Count} 条，自动重连：{(autoReconnect ? "开" : "关")}）");

            if (autoReconnect)
                StartWatchdog(profile);
        }
        catch (Exception ex)
        {
            AppLog.Error($"进程代理启动失败：{ex.Message}", ex);
            lock (_engineGate)
            {
                try { _aio.Free(); } catch { /* ignore */ }
            }
            SetState(ProxyState.Stopped, "");
            throw;
        }
    }

    public void Stop()
    {
        StopWatchdog();

        lock (_gate)
        {
            if (_state == ProxyState.Stopped || _state == ProxyState.Stopping) return;
            _state = ProxyState.Stopping;
            _activeProfile = null;
        }
        try { StateChanged?.Invoke(ProxyState.Stopping); } catch { }

        lock (_engineGate)
        {
            try
            {
                _aio.Free();
                AppLog.Info("进程代理已停止");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"aio_free 异常：{ex.Message}");
            }
        }
        SetState(ProxyState.Stopped, "");
    }

    /// <summary>外部通知系统刚从睡眠/休眠唤醒或网络切换，立刻触发看门狗体检与按需重建。</summary>
    public void NotifyNetworkOrPowerResume(string reason = "系统休眠唤醒/网络变更")
    {
        if (State is not (ProxyState.Started or ProxyState.Reconnecting)) return;
        AppLog.Info($"[代理看门狗] 捕获事件：{reason}，立即检查链路并按需重连");
        _networkChangedFlag = true;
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
        UnhookNetworkEvents();
        CancellationTokenSource? cts;
        SemaphoreSlim? wake;
        lock (_gate)
        {
            cts = _watchdogCts; _watchdogCts = null;
            wake = _wakeSignal; _wakeSignal = null;
        }
        try { cts?.Cancel(); } catch { }
        try { wake?.Release(); } catch { }
        try { cts?.Dispose(); } catch { }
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
        => NotifyNetworkOrPowerResume("本机网络地址变更");

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
        => NotifyNetworkOrPowerResume(e.IsAvailable ? "网络连接已恢复" : "本机网络暂时断开");

    private async Task RunWatchdogLoopAsync(ActiveProfile profile, SemaphoreSlim wake, CancellationToken ct)
    {
        int consecutiveFailures = 0;
        var currentProfile = profile;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var waitDelay = consecutiveFailures > 0 ? _retryQuickInterval : _healthCheckInterval;
                await WaitOrWakeAsync(wake, waitDelay, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                if (State is ProxyState.Stopped or ProxyState.Stopping) break;

                bool forceRecycle = _networkChangedFlag;
                _networkChangedFlag = false;

                bool driverRunning = false;
                try { driverRunning = _driver.IsServiceRunning(); } catch { driverRunning = false; }

                var probe = await _prober.ProbeAsync(currentProfile.Upstream, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                bool upstreamIpChanged = probe.Healthy
                    && !string.IsNullOrEmpty(probe.ResolvedIp)
                    && !string.Equals(probe.ResolvedIp, currentProfile.ResolvedUpstreamIp, StringComparison.OrdinalIgnoreCase);

                if (driverRunning && probe.Healthy && !forceRecycle && !upstreamIpChanged)
                {
                    consecutiveFailures = 0;
                    continue;
                }

                // 仅上游偶发抖动 1 次且驱动仍在运行：2 秒后快速复检，避免 1 秒闪断触发不必要重连
                if (driverRunning && !probe.Healthy && !forceRecycle && consecutiveFailures == 0)
                {
                    consecutiveFailures = 1;
                    AppLog.Debug($"[代理看门狗] 上游探活首次异常（{probe.Reason}），{_retryQuickInterval.TotalSeconds:0.#}s 后复检");
                    continue;
                }

                var triggerReason = !driverRunning ? "netfilter2 驱动未运行"
                    : upstreamIpChanged ? $"上游域名解析 IP 变更为 {probe.ResolvedIp}"
                    : forceRecycle ? "系统网络变更或休眠唤醒"
                    : probe.Reason;

                AppLog.Warn($"[代理看门狗] 检测到代理链路异常（{triggerReason}），进入自动重连流程");
                SetState(ProxyState.Reconnecting, $"链路中断（{triggerReason}），正在等待恢复并自动重连…");

                // 持续退避重连，直到上游恢复且 aio_init 重建成功，或用户手动停止代理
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
                            string newIp;
                            lock (_engineGate)
                            {
                                if (ct.IsCancellationRequested || State != ProxyState.Reconnecting) break;
                                try { _aio.Free(); } catch { /* ignore */ }
                                newIp = InitializeEngineLocked(
                                    currentProfile.Upstream,
                                    currentProfile.Filters,
                                    currentProfile.Handle,
                                    currentProfile.Bypass);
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
                            _networkChangedFlag = false;
                            var okMsg = $"已于 {DateTime.Now:HH:mm:ss} 自动重连恢复（累计恢复 {totalReconnects} 次）";
                            SetState(ProxyState.Started, okMsg);
                            AppLog.Info($"[代理看门狗] 进程代理重连成功 → socks5://{currentProfile.Upstream.Host}:{currentProfile.Upstream.Port}");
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
                        SetHealthMessage($"等待上游 SOCKS5 恢复（第 {attempt} 次：{recheck.Reason}）…");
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

    private string InitializeEngineLocked(
        UpstreamSettings upstream,
        FilterSettings filters,
        IReadOnlyList<string> handle,
        IReadOnlyList<string> bypass)
    {
        // 1. 驱动就绪（安装/升级 netfilter2）
        _driver.EnsureInstalled();

        // 2. 过滤开关（布尔值按 netch 协议传 "true"/"false" 字符串）
        DialFlag(AioType.FilterLoopback, filters.FilterLoopback);
        DialFlag(AioType.FilterIntranet, filters.FilterIntranet);
        DialFlag(AioType.FilterParent, filters.FilterParent);
        DialFlag(AioType.FilterIcmp, filters.FilterIcmp);
        DialFlag(AioType.FilterTcp, filterValue: true);
        DialFlag(AioType.FilterUdp, filterValue: true);
        DialFlag(AioType.FilterDns, filters.FilterDns);

        // 3. ICMP 伪装延迟
        if (filters.FilterIcmp)
            DialOrThrow(AioType.Icmping, Math.Max(0, filters.IcmpDelayMs).ToString());

        // 4. DNS 出口（始终显式下发 DnsOnly / DnsHost / DnsPort，避免二次启动残留旧全局值）
        DialFlag(AioType.DnsOnly, filterValue: false);
        DialFlag(AioType.DnsProx, filters.DnsProxy);
        if (filters.FilterDns)
        {
            var dnsHost = string.IsNullOrWhiteSpace(filters.DnsHost) ? "1.1.1.1" : filters.DnsHost.Trim();
            if (!IPAddress.TryParse(dnsHost, out _))
                throw new ArgumentException($"DNS 地址必须是有效 IP：{dnsHost}");
            var dnsPort = int.TryParse(filters.DnsPort?.Trim(), out var dp) && dp is > 0 and <= 65535 ? dp.ToString() : "53";
            DialOrThrow(AioType.DnsHost, dnsHost);
            DialOrThrow(AioType.DnsPort, dnsPort);
        }

        // 5. 上游 SOCKS5（始终显式下发 TgtUser / TgtPass，空值传 "" 覆盖旧值）
        var upstreamIp = ResolveUpstream(upstream.Host);
        DialOrThrow(AioType.TgtHost, upstreamIp);
        DialOrThrow(AioType.TgtPort, upstream.Port.ToString());
        DialOrThrow(AioType.TgtUser, upstream.Username ?? "");
        DialOrThrow(AioType.TgtPass, upstream.Password ?? "");

        // 6. 规则名单
        _aio.Dial(AioType.ClrName, "");
        foreach (var b in bypass)
            DialOrThrow(AioType.BypName, b);
        foreach (var h in handle)
            DialOrThrow(AioType.AddName, h);

        // 7. 启动（aio_init 内部：WSAStartup → 提权 → 监听线程 → nf_init → 内核规则）
        if (!_aio.Init())
            throw new InvalidOperationException("aio_init 失败：拦截引擎启动被拒绝");

        return upstreamIp;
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
