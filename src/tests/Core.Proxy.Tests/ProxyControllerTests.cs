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
    public bool InitCalled { get; private set; }
    public bool FreeCalled { get; private set; }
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
    public bool Init() { InitCalled = true; return InitResult; }
    public void Free() { FreeCalled = true; }
    public ulong GetUploadedBytes() => Up;
    public ulong GetDownloadedBytes() => Down;
}

/// <summary>安全 Mock 驱动服务：单元测试绝不触碰宿主机 System32 或 SCM。</summary>
internal class MockDriverService : INetFilterDriverService
{
    public bool EnsureCalled { get; private set; }
    public bool EnsureInstalled() { EnsureCalled = true; return true; }
    public void Uninstall() { }
    public bool IsServiceInstalled() => true;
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
        if (!Core.Common.Utils.AdminCheck.IsAdministrator())
            return; // 非管理员环境跳过启动链路断言

        var aio = new MockAio();
        var driver = new MockDriverService();
        var controller = new ProxyController(aio, driver);

        controller.Start(Upstream, Filters,
            new List<string> { "game.exe" }, new List<string> { "updater" });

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
        if (!Core.Common.Utils.AdminCheck.IsAdministrator())
            return;

        var aio = new MockAio { FailOnDial = AioType.TgtPass };
        var controller = new ProxyController(aio, new MockDriverService());
        var ex = Assert.Throws<InvalidOperationException>(() =>
            controller.Start(new UpstreamSettings("1.2.3.4", 1080, "u", "super-secret-pwd"), Filters,
                Array.Empty<string>(), Array.Empty<string>()));
        Assert.DoesNotContain("super-secret-pwd", ex.Message);
        Assert.Contains("***", ex.Message);
        Assert.Equal(ProxyState.Stopped, controller.State);
    }

    [Fact]
    public void Start_InvalidPort_Throws()
    {
        if (!Core.Common.Utils.AdminCheck.IsAdministrator())
            return;

        var controller = new ProxyController(new MockAio(), new MockDriverService());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            controller.Start(new UpstreamSettings("1.2.3.4", 0, "", ""), Filters,
                Array.Empty<string>(), Array.Empty<string>()));
    }

    [Fact]
    public void Start_NonAdmin_Throws()
    {
        if (Core.Common.Utils.AdminCheck.IsAdministrator())
            return;

        var controller = new ProxyController(new MockAio(), new MockDriverService());
        Assert.Throws<UnauthorizedAccessException>(() =>
            controller.Start(Upstream, Filters, Array.Empty<string>(), Array.Empty<string>()));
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
}
