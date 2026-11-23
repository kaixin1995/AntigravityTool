using Core.Proxy.Stats;
using Core.Proxy.Controller;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Xunit;

namespace Core.Proxy.Tests;

/// <summary>Mock AIO 互操作：记录调用序列用于验证启动顺序。</summary>
internal class MockAio : IAioInterop
{
    public List<(AioType Type, string Value)> Dials { get; } = new();
    public bool RegisterCalled { get; private set; }
    public bool InitCalled { get; private set; }
    public bool FreeCalled { get; private set; }
    public bool InitResult { get; set; } = true;
    public ulong Up { get; set; }
    public ulong Down { get; set; }

    public bool Register(string driverName) { RegisterCalled = true; return true; }
    public bool Unregister(string driverName) => true;
    public bool Dial(AioType type, string value) { Dials.Add((type, value)); return true; }
    public bool Init() { InitCalled = true; return InitResult; }
    public void Free() { FreeCalled = true; }
    public ulong GetUploadedBytes() => Up;
    public ulong GetDownloadedBytes() => Down;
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
        var driver = new NetFilterDriverService(Path.Combine(Path.GetTempPath(), "nofile.sys"), aio);
        var controller = new ProxyController(aio, driver);

        // 驱动文件缺失会抛异常——先放一个假文件
        var sysPath = Path.Combine(Path.GetTempPath(), "agm-tests", $"drv-{Guid.NewGuid():N}.sys");
        Directory.CreateDirectory(Path.GetDirectoryName(sysPath)!);
        File.WriteAllBytes(sysPath, new byte[] { 1 });
        var driver2 = new NetFilterDriverService(sysPath, aio);
        var controller2 = new ProxyController(aio, driver2);

        try
        {
            // 注：EnsureInstalled 会走 aio.Unregister + 文件复制到 System32（需要管理员）+ aio.Register。
            // 单测环境通常已是管理员（本仓库 CI 为 Windows runner）；若非管理员则跳过该用例。
            if (!new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                return; // 无管理员权限时跳过启动链路断言
            }

            controller2.Start(Upstream, Filters,
                new List<string> { "game.exe" }, new List<string> { "updater" });

            Assert.True(aio.InitCalled);
            // 上游顺序：TgtHost → TgtPort
            int hostIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtHost);
            int portIdx = aio.Dials.FindIndex(d => d.Type == AioType.TgtPort);
            Assert.True(hostIdx >= 0 && portIdx == hostIdx + 1);
            Assert.Equal("1.2.3.4", aio.Dials[hostIdx].Value);
            Assert.Equal("1080", aio.Dials[portIdx].Value);

            // 规则：ClrName → Bypass → AddName
            int clr = aio.Dials.FindIndex(d => d.Type == AioType.ClrName);
            int byp = aio.Dials.FindIndex(d => d.Type == AioType.BypName);
            int add = aio.Dials.FindIndex(d => d.Type == AioType.AddName);
            Assert.True(clr < byp && byp < add);

            // 布尔值序列化协议："true"/"false"
            var tcpFlag = aio.Dials.First(d => d.Type == AioType.FilterTcp);
            Assert.Equal("true", tcpFlag.Value);
            var loopback = aio.Dials.First(d => d.Type == AioType.FilterLoopback);
            Assert.Equal("false", loopback.Value);

            Assert.Equal(ProxyState.Started, controller2.State);
            controller2.Stop();
            Assert.True(aio.FreeCalled);
            Assert.Equal(ProxyState.Stopped, controller2.State);
        }
        finally
        {
            try { File.Delete(sysPath); } catch { }
        }
    }

    [Fact]
    public void Start_NonAdmin_Throws()
    {
        var aio = new MockAio();
        var driver = new NetFilterDriverService("x.sys", aio);
        var controller = new ProxyController(aio, driver);
        if (new System.Security.Principal.WindowsPrincipal(
                System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            return; // 管理员环境下跳过
        Assert.Throws<UnauthorizedAccessException>(() =>
            controller.Start(Upstream, Filters, new List<string>(), new List<string>()));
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
