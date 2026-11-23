using System.Net;
using System.Net.Sockets;
using Core.Common.Logging;
using Core.Common.Utils;
using Core.Proxy.Driver;
using Core.Proxy.Interop;

namespace Core.Proxy.Controller;

public enum ProxyState { Stopped, Starting, Started, Stopping }

public record UpstreamSettings(string Host, int Port, string Username, string Password);

public record FilterSettings(
    bool FilterLoopback, bool FilterIntranet, bool FilterParent,
    bool FilterIcmp, int IcmpDelayMs,
    bool FilterDns, bool DnsProxy, string DnsHost, string DnsPort);

/// <summary>
/// 代理启停状态机（对齐 netch NFController.StartAsync + aio_init 序列）。
/// 启动序列：管理员自检 → 驱动就绪 → Filter 开关 → DNS → 上游 SOCKS5 → 规则 → aio_init。
/// </summary>
public class ProxyController : IDisposable
{
    private readonly IAioInterop _aio;
    private readonly INetFilterDriverService _driver;
    private readonly object _gate = new();

    private ProxyState _state = ProxyState.Stopped;
    public ProxyState State
    {
        get { lock (_gate) return _state; }
    }
    public event Action<ProxyState>? StateChanged;

    public ProxyController(IAioInterop aio, INetFilterDriverService driver)
    {
        _aio = aio;
        _driver = driver;
    }

    private void SetState(ProxyState s)
    {
        lock (_gate) _state = s;
        try { StateChanged?.Invoke(s); } catch { /* 避免 UI 关闭阶段订阅方异常中断释放流程 */ }
    }

    /// <summary>启动拦截。失败抛异常并回滚到 Stopped。</summary>
    public void Start(UpstreamSettings upstream, FilterSettings filters, IReadOnlyList<string> handle, IReadOnlyList<string> bypass)
    {
        if (!AdminCheck.IsAdministrator())
            throw new UnauthorizedAccessException("进程代理需要管理员权限（拦截系统网络流量必须提权）");
        if (string.IsNullOrWhiteSpace(upstream.Host))
            throw new ArgumentException("上游代理地址为空");
        if (upstream.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(upstream), "上游代理端口必须在 1~65535 之间");

        lock (_gate)
        {
            if (_state is ProxyState.Started or ProxyState.Starting or ProxyState.Stopping)
                throw new InvalidOperationException("代理正在运行或状态切换中");
            _state = ProxyState.Starting;
        }
        StateChanged?.Invoke(ProxyState.Starting);

        try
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

            SetState(ProxyState.Started);
            AppLog.Info($"进程代理已启动 → socks5://{upstream.Host}:{upstream.Port}（Handle {handle.Count} 条 / Bypass {bypass.Count} 条）");
        }
        catch (Exception ex)
        {
            AppLog.Error($"进程代理启动失败：{ex.Message}", ex);
            try { _aio.Free(); } catch { /* ignore */ }
            SetState(ProxyState.Stopped);
            throw;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_state is not (ProxyState.Started or ProxyState.Starting)) return;
            _state = ProxyState.Stopping;
        }
        StateChanged?.Invoke(ProxyState.Stopping);

        try
        {
            _aio.Free();
            AppLog.Info("进程代理已停止");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"aio_free 异常：{ex.Message}");
        }
        SetState(ProxyState.Stopped);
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
