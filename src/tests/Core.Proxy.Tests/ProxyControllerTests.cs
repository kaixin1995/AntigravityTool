using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Core.Proxy.Controller;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Core.Proxy.Stats;
using Xunit;

namespace Core.Proxy.Tests;

/// <summary>Mock AIO 互操作：记录调用序列用于验证启动顺序。</summary>
internal class MockAio : IAioInterop
{
    public List<(AioType Type, string Value)> Dials { get; } = new();
    public AioType? FailOnDial { get; set; }
    public bool RegisterCalled { get; private set; }
    public bool InitCalled => InitCount > 0;
    public bool FreeCalled => FreeCount > 0;
    public int InitCount { get; private set; }
    public int FreeCount { get; private set; }
    public bool InitResult { get; set; } = true;
    public ulong Up { get; set; }
    public ulong Down { get; set; }

    public bool Register(string driverName) { RegisterCalled = true; return true; }
    public bool Unregister(string driverName) => true;
    public bool Dial(AioType type, string value)
    {
        Dials.Add((type, value));
        return FailOnDial != type;
    }
    public bool Init() { InitCount++; return InitResult; }
    public void Free() { FreeCount++; }
    public ulong GetUploadedBytes() => Up;
    public ulong GetDownloadedBytes() => Down;
}

/// <summary>安全 Mock 驱动服务：单元测试绝不触碰宿主机 System32 或 SCM。</summary>
internal class MockDriverService : INetFilterDriverService
{
    public bool EnsureCalled { get; private set; }
    public bool IsRunning { get; set; } = true;
    public bool EnsureInstalled() { EnsureCalled = true; return true; }
    public void Uninstall() { }
    public bool IsServiceInstalled() => true;
    public bool IsServiceRunning() => IsRunning;
}

internal class SequenceUpstreamProber : IUpstreamProber
{
    private readonly Func<int, UpstreamProbeResult> _responder;
    private int _calls;

    public int CallCount => Volatile.Read(ref _calls);

    public SequenceUpstreamProber(Func<int, UpstreamProbeResult> responder) => _responder = responder;

    public Task<UpstreamProbeResult> ProbeAsync(UpstreamSettings upstream, CancellationToken ct)
    {
        int n = Interlocked.Increment(ref _calls);
        return Task.FromResult(_responder(n));
    }
}

public class ProxyControllerTests
{
    private static UpstreamSettings Upstream => new("1.2.3.4", 1080, "", "");
    private static FilterSettings Filters => new(
        FilterLoopback: false, FilterIntranet: true, FilterParent: true,
        FilterIcmp: true, IcmpDelayMs: 10,
        FilterDns: true, DnsProxy: true, DnsHost: "1.1.1.1", DnsPort: "53");

    [Fact]
    public void Start_DialsInOrder_FilterFlagsThenUpstreamThenRules()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var controller = new ProxyController(aio, driver, isAdministrator: () => true);

        controller.Start(Upstream, Filters,
            new List<string> { "game.exe" }, new List<string> { "updater" }, autoReconnect: false);

        Assert.True(driver.EnsureCalled);
        Assert.True(aio.InitCalled);

        // 上游顺序：TgtHost → TgtPort → TgtUser → TgtPass（即使为空也显式下发，防 C++ 残留）
        int hostIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtHost);
        int portIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtPort);
        int userIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtUser);
        int passIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtPass);
        Assert.True(hostIdx >= 0 && portIdx == hostIdx + 1 && userIdx == portIdx + 1 && passIdx == userIdx + 1);
        Assert.Equal("1.2.3.4", aio.Dials[hostIdx].Value);
        Assert.Equal("1080", aio.Dials[portIdx].Value);
        Assert.Equal("", aio.Dials[userIdx].Value);
        Assert.Equal("", aio.Dials[passIdx].Value);

        // DNS 即使 DnsProxy=true 也会显式下发 DnsOnly / DnsHost / DnsPort
        Assert.Contains(aio.Dials, d => d.Type == AioType.DnsOnly && d.Value == "false");
        Assert.Contains(aio.Dials, d => d.Type == AioType.DnsHost && d.Value == "1.1.1.1");
        Assert.Contains(aio.Dials, d => d.Type == AioType.DnsPort && d.Value == "53");

        // 规则：ClrName → Bypass → AddName
        int clr = aio.Dials.FindIndex(d => d.Type == AioType.ClrName);
        int byp = aio.Dials.FindIndex(d => d.Type == AioType.BypName);
        int add = aio.Dials.FindIndex(d => d.Type == AioType.AddName);
        Assert.True(clr < byp && byp < add);

        // 布尔值序列化协议："true"/"false"
        Assert.Equal("true", aio.Dials.First(d => d.Type == AioType.FilterTcp).Value);
        Assert.Equal("false", aio.Dials.First(d => d.Type == AioType.FilterLoopback).Value);

        Assert.Equal(ProxyState.Started, controller.State);
        controller.Stop();
        Assert.True(aio.FreeCalled);
        Assert.Equal(ProxyState.Stopped, controller.State);
    }

    [Fact]
    public void Start_TgtPassFailure_RedactsSecretInException()
    {
        var aio = new MockAio { FailOnDial = AioType.TgtPass };
        var controller = new ProxyController(aio, new MockDriverService(), isAdministrator: () => true);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            controller.Start(new UpstreamSettings("1.2.3.4", 1080, "u", "super-secret-pwd"), Filters,
                Array.Empty<string>(), Array.Empty<string>(), autoReconnect: false));
        Assert.DoesNotContain("super-secret-pwd", ex.Message);
        Assert.Contains("***", ex.Message);
        Assert.Equal(ProxyState.Stopped, controller.State);
    }

    [Fact]
    public void Start_InvalidPort_Throws()
    {
        var controller = new ProxyController(new MockAio(), new MockDriverService(), isAdministrator: () => true);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            controller.Start(new UpstreamSettings("1.2.3.4", 0, "", ""), Filters,
                Array.Empty<string>(), Array.Empty<string>(), autoReconnect: false));
    }

    [Fact]
    public void Start_NonAdmin_Throws()
    {
        var controller = new ProxyController(new MockAio(), new MockDriverService(), isAdministrator: () => false);
        Assert.Throws<UnauthorizedAccessException>(() =>
            controller.Start(Upstream, Filters, Array.Empty<string>(), Array.Empty<string>(), autoReconnect: false));
    }

    [Fact]
    public void TrafficStats_CounterReset_DoesNotUnderflow()
    {
        var aio = new MockAio { Up = 100_000, Down = 500_000 };
        using var stats = new TrafficStatsService(aio, intervalSeconds: 60);

        // 首次采样建基线
        var s1 = stats.SampleOnce();
        Assert.NotNull(s1);
        Assert.Equal(0, s1!.UpBps);

        Thread.Sleep(25);
        // 模拟代理重启导致原生计数器归零再少量增长
        aio.Up = 512;
        aio.Down = 1024;
        var s2 = stats.SampleOnce();
        Assert.NotNull(s2);
        Assert.True(s2!.UpBps >= 0 && s2.UpBps < 1_000_000_000, $"速率异常（疑似无符号下溢）：{s2.UpBps}");
        Assert.True(s2.DownBps >= 0 && s2.DownBps < 1_000_000_000, $"速率异常（疑似无符号下溢）：{s2.DownBps}");
    }

    [Fact]
    public void TrafficStats_FormatBytes()
    {
        Assert.Equal("0 B/s", TrafficStatsService.FormatBytes(0));
        Assert.Equal("512 B/s", TrafficStatsService.FormatBytes(512));
        Assert.Equal("1 KiB/s", TrafficStatsService.FormatBytes(1024));
        Assert.Equal("1.5 MiB/s", TrafficStatsService.FormatBytes(1.5 * 1024 * 1024));
        Assert.Equal("1 GiB", TrafficStatsService.FormatBytesStatic(1024L * 1024 * 1024));
    }

    [Fact]
    public async Task Watchdog_UpstreamDropsThenRecovers_TransitionsToReconnectingAndRecyclesEngine()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        // 第 1、2、3 次探活失败（触发进入 Reconnecting 并重试），第 4 次起恢复
        var prober = new SequenceUpstreamProber(n => n <= 3
            ? new UpstreamProbeResult(false, "1.2.3.4", "connection refused")
            : new UpstreamProbeResult(true, "1.2.3.4", "OK"));

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromMilliseconds(35),
            retryQuickInterval: TimeSpan.FromMilliseconds(25),
            isAdministrator: () => true);

        var seenStates = new List<ProxyState>();
        var reconnectedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.StateChanged += s => { lock (seenStates) seenStates.Add(s); };
        controller.Reconnected += count => reconnectedTcs.TrySetResult(count);

        controller.Start(Upstream, Filters, new[] { "Antigravity.exe" }, Array.Empty<string>(), autoReconnect: true);

        var completed = await Task.WhenAny(reconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(reconnectedTcs.Task, completed);
        Assert.Equal(1, await reconnectedTcs.Task);
        Assert.Equal(ProxyState.Started, controller.State);
        Assert.True(aio.FreeCount >= 1, "重连重建引擎前必须先 aio_free");
        Assert.True(aio.InitCount >= 2, "重连恢复后必须重新 aio_init");
        lock (seenStates)
        {
            Assert.Contains(ProxyState.Reconnecting, seenStates);
        }

        controller.Stop();
        Assert.Equal(ProxyState.Stopped, controller.State);
    }

    [Fact]
    public async Task Watchdog_PowerResumeNotification_RecyclesEngineAndRecovers()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "1.2.3.4", "OK"));

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromSeconds(10),
            retryQuickInterval: TimeSpan.FromMilliseconds(25),
            isAdministrator: () => true);

        var reconnectedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Reconnected += count => reconnectedTcs.TrySetResult(count);

        controller.Start(Upstream, Filters, new[] { "Antigravity.exe" }, Array.Empty<string>(), autoReconnect: true);
        Assert.Equal(1, aio.InitCount);

        controller.NotifyNetworkOrPowerResume("系统休眠唤醒");

        var completed = await Task.WhenAny(reconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(reconnectedTcs.Task, completed);
        Assert.Equal(ProxyState.Started, controller.State);
        Assert.True(aio.FreeCount >= 1);
        Assert.True(aio.InitCount >= 2);
    }

    [Fact]
    public async Task Watchdog_StopWhileReconnecting_StopsCleanly()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(false, "1.2.3.4", "network down"));

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromMilliseconds(30),
            retryQuickInterval: TimeSpan.FromMilliseconds(20),
            isAdministrator: () => true);

        var reconnectingTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.StateChanged += s => { if (s == ProxyState.Reconnecting) reconnectingTcs.TrySetResult(); };

        controller.Start(Upstream, Filters, new[] { "Antigravity.exe" }, Array.Empty<string>(), autoReconnect: true);

        var entered = await Task.WhenAny(reconnectingTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(reconnectingTcs.Task, entered);
        Assert.Equal(ProxyState.Reconnecting, controller.State);
        Assert.True(controller.IsActiveOrReconnecting);

        controller.Stop();
        Assert.Equal(ProxyState.Stopped, controller.State);
        Assert.False(controller.IsActiveOrReconnecting);
        Assert.True(aio.FreeCalled);
    }

    [Fact]
    public async Task TrafficStats_SetPaused_StopsBackgroundPollingAndResumesWithoutSpike()
    {
        var aio = new MockAio { Up = 1000, Down = 2000 };
        using var stats = new TrafficStatsService(aio, intervalSeconds: 0.03);

        int sampleCount = 0;
        TrafficSample? last = null;
        stats.Sampled += s => { Interlocked.Increment(ref sampleCount); last = s; };

        stats.SetPaused(true);
        stats.Start();
        await Task.Delay(110);
        Assert.Equal(0, Volatile.Read(ref sampleCount)); // 托盘暂停态零后台采样

        // 模拟暂停期间累计跑了大量流量
        aio.Up = 5_000_000;
        aio.Down = 8_000_000;
        stats.SetPaused(false);
        await Task.Delay(120);

        Assert.True(Volatile.Read(ref sampleCount) >= 1);
        Assert.NotNull(last);
        Assert.Equal(5_000_000UL, last!.TotalUp);
        Assert.Equal(8_000_000UL, last.TotalDown);
        stats.Stop();
    }

    [Fact]
    public async Task Watchdog_HttpUpstream_SkipsActiveProbeWhileDownloadTrafficFlows()
    {
        var aio = new MockAio { Down = 100 };
        var driver = new MockDriverService();
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "10.0.0.2", "OK"));

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromMilliseconds(60),
            retryQuickInterval: TimeSpan.FromMilliseconds(20),
            isAdministrator: () => true);

        var httpUpstream = new UpstreamSettings("10.0.0.2", 7890, "", "", "http");
        aio.Down += 4096;
        controller.Start(httpUpstream, Filters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: true);
        try
        {
            // 持续增长下行流量：HTTP 看门狗应识别为链路活跃并跳过主动外网 CONNECT 探活
            for (int i = 0; i < 8; i++)
            {
                aio.Down += 4096;
                await Task.Delay(15);
            }
            Assert.Equal(0, prober.CallCount);

            // 停止流量增长后进入空闲态：应恢复主动探活
            await Task.Delay(180);
            Assert.True(prober.CallCount >= 1);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public void ClientDiscoveryService_CachesWithinTtlAndInvalidatesCleanly()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Discovery.ClientDiscoveryService.InvalidateCache();

        var first = Core.Common.Discovery.ClientDiscoveryService.DiscoverInstalledClients(cfg);
        var second = Core.Common.Discovery.ClientDiscoveryService.DiscoverInstalledClients(cfg);
        Assert.Same(first, second); // 命中短时内存缓存（同一实例）

        Core.Common.Discovery.ClientDiscoveryService.InvalidateCache();
        var third = Core.Common.Discovery.ClientDiscoveryService.DiscoverInstalledClients(cfg);
        Assert.NotSame(first, third); // 失效后重新扫描
    }

    [Fact]
    public async Task Watchdog_ZeroDownlinkBlackhole_AutoRecyclesEngineAndRecovers()
    {
        var aio = new MockAio { Up = 1000, Down = 0 };
        var driver = new MockDriverService();
        // 探活器回报的 IP 必须与上游地址一致。否则每个检测周期都会因"上游 IP 变更"触发重连：
        // 既轮不到"有上行无下行"黑洞生效，恢复后下一个周期又会再次重连，断言只能靠抢在它前面通过
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "1.2.3.4", "OK"));

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromMilliseconds(35),
            retryQuickInterval: TimeSpan.FromMilliseconds(20),
            isAdministrator: () => true);

        var reconnectedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reconnects = 0;
        var healthMessages = new System.Collections.Concurrent.ConcurrentQueue<string>();
        controller.Reconnected += count =>
        {
            Interlocked.Increment(ref reconnects);
            reconnectedTcs.TrySetResult(count);
        };
        controller.HealthMessageChanged += healthMessages.Enqueue;

        controller.Start(Upstream, Filters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: true);
        try
        {
            // 模拟截图场景：上游探活仍返回 Healthy，但连续多个周期仅有上传增量（↑ >= 1 KiB）且下载恒为 0 B。
            // 一直加到看门狗动手为止。看门狗的检测周期和这里的延时受同一个定时器精度约束（Windows 上约 15ms），
            // 只加固定几次的话，它的读数可能次次落在两次增量之间，凑不满"连续 2 个周期"；
            // 而且看门狗是在线程池上起步的，起步前的增量会被算进它的起始读数
            var clock = Stopwatch.StartNew();
            while (!reconnectedTcs.Task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(2.5))
            {
                aio.Up += 2048;
                await Task.Delay(35);
            }

            var completed = await Task.WhenAny(reconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.Same(reconnectedTcs.Task, completed);
            Assert.Equal(1, await reconnectedTcs.Task);
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.True(aio.FreeCount >= 1);
            Assert.True(aio.InitCount >= 2);
            // 触发重连的确实是黑洞检测，而不是别的链路异常
            Assert.Contains(healthMessages, message => message.Contains("假死黑洞", StringComparison.Ordinal));

            // 恢复之后流量不再增长：再多等几个检测周期，看门狗不应再次重连
            await Task.Delay(150);
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.Equal(1, reconnects);
            Assert.Equal(2, aio.InitCount);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public async Task Watchdog_PowerResumeAndReconnect_PreservesLocalRelayPort()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "1.2.3.4", "OK"));

        var relayFilters = Filters with { UseLocalDnsBridge = true };
        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromSeconds(10),
            retryQuickInterval: TimeSpan.FromMilliseconds(25),
            isAdministrator: () => true);

        var reconnectedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Reconnected += count => reconnectedTcs.TrySetResult(count);

        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: true);
        try
        {
            Assert.NotNull(controller.ActiveRelayPort);
            int initialPort = controller.ActiveRelayPort!.Value;

            controller.NotifyNetworkOrPowerResume("系统休眠唤醒", forceRecycle: true);

            var completed = await Task.WhenAny(reconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(reconnectedTcs.Task, completed);
            Assert.Equal(1, await reconnectedTcs.Task);
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.True(aio.InitCount >= 2);

            // 重连重建内核拦截引擎后，本地中转桥端口必须保持不变
            Assert.Equal(initialPort, controller.ActiveRelayPort);
            var dialedPorts = aio.Dials.Where(d => d.Type == AioType.TgtPort).Select(d => d.Value).ToList();
            Assert.True(dialedPorts.Count >= 2);
            Assert.All(dialedPorts, p => Assert.Equal(initialPort.ToString(), p));

            // 已启动的客户端继续连接原端口应能立即完成 SOCKS5 握手
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, initialPort);
            await using var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            var resp = new byte[2];
            await stream.ReadExactlyAsync(resp);
            Assert.Equal(new byte[] { 0x05, 0x00 }, resp);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public void StopThenStart_ReusesSameLocalRelayPort()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var relayFilters = Filters with { UseLocalDnsBridge = true };

        using var controller = new ProxyController(aio, driver, isAdministrator: () => true);

        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        Assert.NotNull(controller.ActiveRelayPort);
        int firstPort = controller.ActiveRelayPort!.Value;

        controller.Stop();
        Assert.Null(controller.ActiveRelayPort);

        // 模拟规则热重载或用户手动停止后再次启动：应复用同一个中转桥端口
        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$", "claude\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            Assert.Equal(firstPort, controller.ActiveRelayPort);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public async Task Watchdog_NetworkAddressChangedWhileHealthy_DoesNotRecycleEngineOrChangePort()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "1.2.3.4", "OK"));
        var relayFilters = Filters with { UseLocalDnsBridge = true };

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromSeconds(10),
            retryQuickInterval: TimeSpan.FromMilliseconds(25),
            isAdministrator: () => true);

        int reconnects = 0;
        controller.Reconnected += _ => Interlocked.Increment(ref reconnects);

        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: true);
        try
        {
            Assert.NotNull(controller.ActiveRelayPort);
            int initialPort = controller.ActiveRelayPort!.Value;

            // 模拟 Windows 频繁抛出本机网络地址变更，但上游与驱动实际均健康
            for (int i = 0; i < 3; i++)
            {
                controller.NotifyNetworkOrPowerResume("本机网络地址变更", forceRecycle: false);
                await Task.Delay(50);
            }

            var waitClock = Stopwatch.StartNew();
            while (prober.CallCount == 0 && waitClock.Elapsed < TimeSpan.FromSeconds(2))
                await Task.Delay(20);

            Assert.True(prober.CallCount >= 1, "网络地址变更后看门狗应执行了真实健康体检");
            await Task.Delay(80);
            Assert.Equal(0, Volatile.Read(ref reconnects));
            Assert.Equal(0, aio.FreeCount);
            Assert.Equal(1, aio.InitCount);
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.Equal(initialPort, controller.ActiveRelayPort);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public async Task Watchdog_NetworkAddressChangedWhenUpstreamIpChanges_RecyclesEngineButKeepsRelayPort()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        // 首次网络变更体检回报新解析 IP，触发看门狗按需重连
        var prober = new SequenceUpstreamProber(_ => new UpstreamProbeResult(true, "5.6.7.8", "OK"));
        var relayFilters = Filters with { UseLocalDnsBridge = true };

        using var controller = new ProxyController(
            aio, driver, prober,
            healthCheckInterval: TimeSpan.FromSeconds(10),
            retryQuickInterval: TimeSpan.FromMilliseconds(25),
            isAdministrator: () => true);

        var reconnectedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Reconnected += count => reconnectedTcs.TrySetResult(count);

        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: true);
        try
        {
            Assert.NotNull(controller.ActiveRelayPort);
            int initialPort = controller.ActiveRelayPort!.Value;

            controller.NotifyNetworkOrPowerResume("本机网络地址变更", forceRecycle: false);

            var completed = await Task.WhenAny(reconnectedTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(reconnectedTcs.Task, completed);
            Assert.Equal(1, await reconnectedTcs.Task);
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.True(aio.InitCount >= 2);
            Assert.Equal(initialPort, controller.ActiveRelayPort);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public void SwitchUpstream_WithActiveRelayBridge_HotSwapsWithoutAioFree()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var relayFilters = Filters with { UseLocalDnsBridge = true };

        using var controller = new ProxyController(
            aio, driver,
            isAdministrator: () => true);

        controller.Start(Upstream, relayFilters, new[] { "claude\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            Assert.Equal(ProxyState.Started, controller.State);
            Assert.Equal(1, aio.InitCount);
            Assert.Equal(0, aio.FreeCount);
            int initialRelayPort = controller.ActiveRelayPort!.Value;

            // 切号联动切换至新静态代理：本地中转桥原地热更新，内核驱动零卸载（aio_free 次数恒为 0）
            var nextUpstream = new UpstreamSettings("5.6.7.8", 1081, "u1", "p1", "http");
            controller.SwitchUpstream(nextUpstream);

            Assert.Equal(ProxyState.Started, controller.State);
            Assert.Equal(0, aio.FreeCount);
            Assert.Equal(1, aio.InitCount);
            Assert.Equal(initialRelayPort, controller.ActiveRelayPort);
            Assert.True(controller.IsHttpRelayActive);
            Assert.Equal("5.6.7.8", controller.ActiveUpstream?.Host);
            Assert.Equal(1081, controller.ActiveUpstream?.Port);
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public void ReloadRules_WithActiveRelayBridge_PreservesRelayListenPort()
    {
        var aio = new MockAio();
        var driver = new MockDriverService();
        var relayFilters = Filters with { UseLocalDnsBridge = true };

        using var controller = new ProxyController(
            aio, driver,
            isAdministrator: () => true);

        controller.Start(Upstream, relayFilters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            int initialRelayPort = controller.ActiveRelayPort!.Value;

            controller.ReloadRules(Upstream, relayFilters, new[] { "Antigravity\\.exe$", "claude\\.exe$" }, Array.Empty<string>());

            Assert.Equal(ProxyState.Started, controller.State);
            Assert.Equal(initialRelayPort, controller.ActiveRelayPort);
            Assert.Equal(2, aio.InitCount);
            Assert.Contains(aio.Dials, d => d.Type == AioType.AddName && d.Value == "claude\\.exe$");
        }
        finally
        {
            controller.Stop();
        }
    }
}
