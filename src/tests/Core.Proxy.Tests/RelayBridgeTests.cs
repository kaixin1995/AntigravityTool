using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Proxy.Controller;
using Core.Proxy.Interop;
using Core.Proxy.Relay;
using Core.Proxy.Rules;
using Xunit;

namespace Core.Proxy.Tests;

public class RelayBridgeTests
{
    [Fact]
    public async Task LocalSocks5RelayBridge_HttpUpstream_ForwardsTcpWithAuth()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        int echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        var echoTask = RunEchoServerAsync(echoListener, cts.Token);

        using var httpProxyListener = new TcpListener(IPAddress.Loopback, 0);
        httpProxyListener.Start();
        int httpProxyPort = ((IPEndPoint)httpProxyListener.LocalEndpoint).Port;
        string? observedConnectLine = null;
        string? observedAuthHeader = null;
        var httpProxyTask = RunMockHttpConnectProxyAsync(
            httpProxyListener,
            expectedAuth: "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")),
            onRequest: (reqLine, auth) => { observedConnectLine = reqLine; observedAuthHeader = auth; },
            cts.Token);

        var upstream = new UpstreamSettings("127.0.0.1", httpProxyPort, "user", "pass", "http");
        using var bridge = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: false);
        Assert.InRange(bridge.ListenPort, 1, 65535);
        Assert.True(bridge.IsHttpRelay);
        Assert.False(bridge.IsDnsTcpRelay);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var stream = client.GetStream();

        await Socks5ClientConnectAsync(stream, echoPort, cts.Token);

        var payload = Encoding.UTF8.GetBytes("hello-antigravity-http-bridge");
        await stream.WriteAsync(payload, cts.Token);
        var echoed = new byte[payload.Length];
        await ReadExactAsync(stream, echoed, cts.Token);
        Assert.Equal(payload, echoed);

        Assert.Equal($"CONNECT 127.0.0.1:{echoPort} HTTP/1.1", observedConnectLine);
        Assert.NotNull(observedAuthHeader);

        cts.Cancel();
        echoListener.Stop();
        httpProxyListener.Stop();
        await Task.WhenAll(IgnoreCancel(echoTask), IgnoreCancel(httpProxyTask));
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_Socks5Upstream_ForwardsTcpWithAuth()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        int echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        var echoTask = RunEchoServerAsync(echoListener, cts.Token);

        using var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        int socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;
        var socksTask = RunMockSocks5ProxyAsync(socksListener, allowUdpAssociate: false, expectedUser: "u1", expectedPass: "p1", cts.Token);

        var upstream = new UpstreamSettings("127.0.0.1", socksPort, "u1", "p1", "socks5");
        using var bridge = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: true);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var stream = client.GetStream();

        await Socks5ClientConnectAsync(stream, echoPort, cts.Token);

        var payload = Encoding.UTF8.GetBytes("hello-socks5-tcp-relay");
        await stream.WriteAsync(payload, cts.Token);
        var echoed = new byte[payload.Length];
        await ReadExactAsync(stream, echoed, cts.Token);
        Assert.Equal(payload, echoed);

        cts.Cancel();
        echoListener.Stop();
        socksListener.Stop();
        await Task.WhenAll(IgnoreCancel(echoTask), IgnoreCancel(socksTask));
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_PreservesHalfCloseResponse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var backendListener = new TcpListener(IPAddress.Loopback, 0);
        backendListener.Start();
        int backendPort = ((IPEndPoint)backendListener.LocalEndpoint).Port;
        var backendTask = Task.Run(async () =>
        {
            using var s = await backendListener.AcceptTcpClientAsync(cts.Token);
            await using var ns = s.GetStream();
            var buf = new byte[256];
            while (await ns.ReadAsync(buf, cts.Token) > 0) { }
            await Task.Delay(60, cts.Token);
            await ns.WriteAsync(Encoding.UTF8.GetBytes("delayed-half-close-response"), cts.Token);
            s.Client.Shutdown(SocketShutdown.Send);
        }, cts.Token);

        using var httpProxyListener = new TcpListener(IPAddress.Loopback, 0);
        httpProxyListener.Start();
        int httpPort = ((IPEndPoint)httpProxyListener.LocalEndpoint).Port;
        var httpTask = RunMockHttpConnectProxyAsync(httpProxyListener, expectedAuth: null, onRequest: null, cts.Token);

        using var bridge = new LocalSocks5RelayBridge(new UpstreamSettings("127.0.0.1", httpPort, "", "", "http"), enableDnsOverTcp: false);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var stream = client.GetStream();

        await Socks5ClientConnectAsync(stream, backendPort, cts.Token);

        await stream.WriteAsync(Encoding.UTF8.GetBytes("req"), cts.Token);
        client.Client.Shutdown(SocketShutdown.Send);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cts.Token);
        Assert.Equal("delayed-half-close-response", Encoding.UTF8.GetString(ms.ToArray()));

        cts.Cancel();
        backendListener.Stop();
        httpProxyListener.Stop();
        await Task.WhenAll(IgnoreCancel(backendTask), IgnoreCancel(httpTask));
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_RejectsUdpAssociateWhenDnsRelayDisabled()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var bridge = new LocalSocks5RelayBridge(new UpstreamSettings("127.0.0.1", 65000, "", "", "http"), enableDnsOverTcp: false);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, cts.Token);
        var greet = new byte[2];
        await ReadExactAsync(stream, greet, cts.Token);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greet);

        await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, cts.Token);
        var rep = new byte[10];
        await ReadExactAsync(stream, rep, cts.Token);
        Assert.Equal(0x05, rep[0]);
        Assert.Equal(0x07, rep[1]);
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_UdpAssociate_ResolvesDnsOverTcpOnlySocks5AndCachesWithPatchedTxId()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Mock TCP DNS 服务端（返回 172.217.115.4）
        using var dnsListener = new TcpListener(IPAddress.Loopback, 0);
        dnsListener.Start();
        int dnsPort = ((IPEndPoint)dnsListener.LocalEndpoint).Port;
        int dnsHits = 0;
        var expectedIp = new byte[] { 172, 217, 115, 4 };
        var dnsTask = RunMockTcpDnsServerAsync(dnsListener, expectedIp, () => Interlocked.Increment(ref dnsHits), cts.Token);

        // 2. Mock 纯 TCP SOCKS5 上游（显式拒绝 CMD=0x03 UDP ASSOCIATE，仅支持 CMD=0x01）
        using var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        int socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;
        var socksTask = RunMockSocks5ProxyAsync(socksListener, allowUdpAssociate: false, expectedUser: null, expectedPass: null, cts.Token);

        // 3. 启动统一本地 SOCKS5 中转桥（模拟 Redirector.bin 连入本地桥并走 H DNS → UDP ASSOCIATE）
        var upstream = new UpstreamSettings("127.0.0.1", socksPort, "", "", "socks5");
        using var bridge = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: true, primaryDnsHost: "127.0.0.1", primaryDnsPort: dnsPort);

        // 4. 模拟 Redirector.bin：建立 TCP 控制连接 + 发送 CMD=0x03 UDP ASSOCIATE
        using var controlTcp = new TcpClient();
        await controlTcp.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var ctrlStream = controlTcp.GetStream();
        var udpRelayEp = await Socks5ClientUdpAssociateAsync(ctrlStream, cts.Token);
        Assert.Equal(IPAddress.Loopback, udpRelayEp.Address);

        using var udp = new UdpClient();

        // 第 1 次查询：封装为 RFC 1928 SOCKS5 UDP 数据报（目标 1.1.1.1:53）
        var q1 = BuildDnsAQuery(0x1234, "daily-cloudcode-pa.googleapis.com");
        var pkt1 = WrapSocks5UdpIpv4(IPAddress.Parse("1.1.1.1"), 53, q1);
        await udp.SendAsync(pkt1, pkt1.Length, udpRelayEp);
        var r1 = (await udp.ReceiveAsync(cts.Token)).Buffer;

        // 验证 10 字节 SOCKS5 UDP 头原样回填 + DNS 应答体匹配 txId=0x1234 与 IP
        Assert.Equal(pkt1[..10], r1[..10]);
        var dnsAns1 = r1[10..];
        Assert.Equal(0x12, dnsAns1[0]);
        Assert.Equal(0x34, dnsAns1[1]);
        Assert.Equal(0, dnsAns1[3] & 0x0F);
        Assert.Equal(expectedIp, dnsAns1[^4..]);
        Assert.Equal(1, Volatile.Read(ref dnsHits));

        // 第 2 次相同域名（新 txId=0xABCD）：应命中内存缓存并改写 txId，上游 TCP DNS 命中数保持 1
        var q2 = BuildDnsAQuery(0xABCD, "daily-cloudcode-pa.googleapis.com");
        var pkt2 = WrapSocks5UdpIpv4(IPAddress.Parse("1.1.1.1"), 53, q2);
        await udp.SendAsync(pkt2, pkt2.Length, udpRelayEp);
        var r2 = (await udp.ReceiveAsync(cts.Token)).Buffer;

        Assert.Equal(pkt2[..10], r2[..10]);
        var dnsAns2 = r2[10..];
        Assert.Equal(0xAB, dnsAns2[0]);
        Assert.Equal(0xCD, dnsAns2[1]);
        Assert.Equal(expectedIp, dnsAns2[^4..]);
        Assert.Equal(1, Volatile.Read(ref dnsHits));

        // 发送非 DNS UDP 包（如 QUIC 443）：应静默丢弃而不影响后续 DNS 查询
        var nonDns = WrapSocks5UdpIpv4(IPAddress.Parse("142.250.190.78"), 443, new byte[] { 1, 2, 3, 4 });
        await udp.SendAsync(nonDns, nonDns.Length, udpRelayEp);

        var q3 = BuildDnsAQuery(0x7777, "daily-cloudcode-pa.googleapis.com");
        var pkt3 = WrapSocks5UdpIpv4(IPAddress.Parse("1.1.1.1"), 53, q3);
        await udp.SendAsync(pkt3, pkt3.Length, udpRelayEp);
        var r3 = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Assert.Equal(0x77, r3[10]);
        Assert.Equal(0x77, r3[11]);

        cts.Cancel();
        dnsListener.Stop();
        socksListener.Stop();
        await Task.WhenAll(IgnoreCancel(dnsTask), IgnoreCancel(socksTask));
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_UdpAssociate_ResolvesDnsOverHttpConnectProxy()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var dnsListener = new TcpListener(IPAddress.Loopback, 0);
        dnsListener.Start();
        int dnsPort = ((IPEndPoint)dnsListener.LocalEndpoint).Port;
        var expectedIp = new byte[] { 142, 250, 190, 78 };
        var dnsTask = RunMockTcpDnsServerAsync(dnsListener, expectedIp, () => { }, cts.Token);

        using var httpProxyListener = new TcpListener(IPAddress.Loopback, 0);
        httpProxyListener.Start();
        int httpPort = ((IPEndPoint)httpProxyListener.LocalEndpoint).Port;
        var httpTask = RunMockHttpConnectProxyAsync(
            httpProxyListener,
            expectedAuth: "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")),
            onRequest: null,
            cts.Token);

        var upstream = new UpstreamSettings("127.0.0.1", httpPort, "alice", "secret", "http");
        using var bridge = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: true, primaryDnsHost: "127.0.0.1", primaryDnsPort: dnsPort);

        using var controlTcp = new TcpClient();
        await controlTcp.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var ctrlStream = controlTcp.GetStream();
        var udpRelayEp = await Socks5ClientUdpAssociateAsync(ctrlStream, cts.Token);

        using var udp = new UdpClient();
        var q = BuildDnsAQuery(0x5678, "oauth2.googleapis.com");
        var pkt = WrapSocks5UdpIpv4(IPAddress.Parse("8.8.8.8"), 53, q);
        await udp.SendAsync(pkt, pkt.Length, udpRelayEp);
        var r = (await udp.ReceiveAsync(cts.Token)).Buffer;

        Assert.Equal(pkt[..10], r[..10]);
        Assert.Equal(0x56, r[10]);
        Assert.Equal(0x78, r[11]);
        Assert.Equal(expectedIp, r[^4..]);

        cts.Cancel();
        dnsListener.Stop();
        httpProxyListener.Stop();
        await Task.WhenAll(IgnoreCancel(dnsTask), IgnoreCancel(httpTask));
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_UdpAssociate_FallsBackToDohWhenPort53BlockedAndSticksToDoh()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 模拟拒绝 TCP:53 的 SOCKS5 代理（返回 0x02 Connection not allowed）
        using var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        int socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;
        int tcp53Hits = 0;
        var socksTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var c = await socksListener.AcceptTcpClientAsync(cts.Token);
                _ = Task.Run(async () =>
                {
                    using (c)
                    await using (var s = c.GetStream())
                    {
                        var head = new byte[2];
                        await ReadExactAsync(s, head, cts.Token);
                        await ReadExactAsync(s, new byte[head[1]], cts.Token);
                        await s.WriteAsync(new byte[] { 0x05, 0x00 }, cts.Token);

                        var req = new byte[4];
                        await ReadExactAsync(s, req, cts.Token);
                        int addrLen = req[3] == 0x01 ? 4 : req[3] == 0x04 ? 16 : 0;
                        await ReadExactAsync(s, new byte[addrLen + 2], cts.Token);
                        Interlocked.Increment(ref tcp53Hits);
                        await s.WriteAsync(new byte[] { 0x05, 0x02, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, cts.Token);
                    }
                }, cts.Token);
            }
        }, cts.Token);

        var expectedIp = new byte[] { 198, 51, 100, 7 };
        int dohHits = 0;
        using var dohClient = new HttpClient(new StubDohHandler(expectedIp, () => Interlocked.Increment(ref dohHits)));

        var upstream = new UpstreamSettings("127.0.0.1", socksPort, "", "", "socks5");
        var resolver = new DnsTcpResolver(
            upstream,
            primaryDnsHost: "1.1.1.1",
            primaryDnsPort: 53,
            enableDohFallback: true,
            dohClientOverride: dohClient,
            dohEndpointsOverride: new[] { "https://mock-doh.local/dns-query" });
        using var bridge = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: true, resolver);

        using var controlTcp = new TcpClient();
        await controlTcp.ConnectAsync(IPAddress.Loopback, bridge.ListenPort, cts.Token);
        await using var ctrlStream = controlTcp.GetStream();
        var udpRelayEp = await Socks5ClientUdpAssociateAsync(ctrlStream, cts.Token);

        using var udp = new UdpClient();

        // 第 1 个域名：主 TCP:53 被拒 → 自动切 DoH 成功
        var q1 = BuildDnsAQuery(0x2222, "a.googleapis.com");
        var pkt1 = WrapSocks5UdpIpv4(IPAddress.Parse("1.1.1.1"), 53, q1);
        await udp.SendAsync(pkt1, pkt1.Length, udpRelayEp);
        var r1 = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Assert.Equal(0x22, r1[10]);
        Assert.Equal(0x22, r1[11]);
        Assert.Equal(expectedIp, r1[^4..]);
        Assert.Equal(1, Volatile.Read(ref tcp53Hits));
        Assert.Equal(1, Volatile.Read(ref dohHits));

        // 第 2 个全新域名：因已记住 DoH 优先，应跳过 TCP:53 直接走 DoH
        var q2 = BuildDnsAQuery(0x3333, "b.googleapis.com");
        var pkt2 = WrapSocks5UdpIpv4(IPAddress.Parse("1.1.1.1"), 53, q2);
        await udp.SendAsync(pkt2, pkt2.Length, udpRelayEp);
        var r2 = (await udp.ReceiveAsync(cts.Token)).Buffer;
        Assert.Equal(0x33, r2[10]);
        Assert.Equal(0x33, r2[11]);
        Assert.Equal(expectedIp, r2[^4..]);
        Assert.Equal(1, Volatile.Read(ref tcp53Hits));
        Assert.Equal(2, Volatile.Read(ref dohHits));

        cts.Cancel();
        socksListener.Stop();
        await IgnoreCancel(socksTask);
    }

    [Fact]
    public async Task UpstreamProber_DetectsHttpConnectAuthAndSocks5UdpCapability()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        int httpPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;
        var httpTask = RunMockHttpConnectStatusResponderAsync(
            httpListener,
            expectedAuth: "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p")),
            cts.Token);

        var prober = Socks5UpstreamProber.Default;
        var okHttp = await prober.ProbeAsync(new UpstreamSettings("127.0.0.1", httpPort, "u", "p", "http"), cts.Token);
        Assert.True(okHttp.Healthy);

        var badHttp = await prober.ProbeAsync(new UpstreamSettings("127.0.0.1", httpPort, "u", "wrong", "http"), cts.Token);
        Assert.False(badHttp.Healthy);
        Assert.Contains("认证", badHttp.Reason);

        using var tcpOnlySocks = new TcpListener(IPAddress.Loopback, 0);
        tcpOnlySocks.Start();
        int tcpOnlyPort = ((IPEndPoint)tcpOnlySocks.LocalEndpoint).Port;
        var tcpOnlyTask = RunMockSocks5ProxyAsync(tcpOnlySocks, allowUdpAssociate: false, expectedUser: null, expectedPass: null, cts.Token);

        var sTcp = new UpstreamSettings("127.0.0.1", tcpOnlyPort, "", "", "socks5");
        Assert.True((await prober.ProbeAsync(sTcp, cts.Token)).Healthy);
        Assert.False(await prober.ProbeSocks5UdpAssociateAsync(sTcp, cts.Token));

        using var udpSocks = new TcpListener(IPAddress.Loopback, 0);
        udpSocks.Start();
        int udpSocksPort = ((IPEndPoint)udpSocks.LocalEndpoint).Port;
        var udpSocksTask = RunMockSocks5ProxyAsync(udpSocks, allowUdpAssociate: true, expectedUser: null, expectedPass: null, cts.Token);

        var sUdp = new UpstreamSettings("127.0.0.1", udpSocksPort, "", "", "socks5");
        Assert.True((await prober.ProbeAsync(sUdp, cts.Token)).Healthy);
        Assert.True(await prober.ProbeSocks5UdpAssociateAsync(sUdp, cts.Token));

        cts.Cancel();
        httpListener.Stop();
        tcpOnlySocks.Stop();
        udpSocks.Stop();
        await Task.WhenAll(IgnoreCancel(httpTask), IgnoreCancel(tcpOnlyTask), IgnoreCancel(udpSocksTask));
    }

    [Fact]
    public void ProxyController_UseLocalDnsBridge_StartsLocalSocks5RelayAndDialsDnsProxTrue()
    {
        var aio = new MockAio();
        var controller = new ProxyController(aio, new MockDriverService(), isAdministrator: () => true);

        var upstream = new UpstreamSettings("1.2.3.4", 1080, "u", "p", "socks5");
        var filters = new FilterSettings(
            FilterLoopback: false, FilterIntranet: false, FilterParent: true,
            FilterIcmp: true, IcmpDelayMs: 10,
            FilterDns: true, DnsProxy: true, DnsHost: "1.1.1.1", DnsPort: "53",
            UseLocalDnsBridge: true);

        controller.Start(upstream, filters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            Assert.NotNull(controller.ActiveRelayPort);
            Assert.True(controller.IsDnsTcpRelayActive);
            Assert.False(controller.IsHttpRelayActive);

            // 必须走 Redirector.bin 原生 H DNS 通道（DnsProx=true），并把 TgtHost/TgtPort 指到本地中转桥
            Assert.Contains(aio.Dials, d => d.Type == AioType.FilterDns && d.Value == "true");
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsProx && d.Value == "true");
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsHost && d.Value == "1.1.1.1");
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsPort && d.Value == "53");
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtHost && d.Value == "127.0.0.1");
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtPort && d.Value == controller.ActiveRelayPort.ToString());
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtUser && d.Value == "");
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtPass && d.Value == "");
        }
        finally
        {
            controller.Stop();
        }

        Assert.Null(controller.ActiveRelayPort);
        Assert.False(controller.IsDnsTcpRelayActive);
    }

    [Fact]
    public void ProxyController_HttpUpstream_StartsLocalSocks5RelayAndCleansUpOnStop()
    {
        var aio = new MockAio();
        var controller = new ProxyController(aio, new MockDriverService(), isAdministrator: () => true);

        var upstream = new UpstreamSettings("10.0.0.2", 7890, "bob", "pw", "http");
        var filters = new FilterSettings(
            FilterLoopback: false, FilterIntranet: false, FilterParent: true,
            FilterIcmp: true, IcmpDelayMs: 10,
            FilterDns: true, DnsProxy: true, DnsHost: "8.8.8.8", DnsPort: "53",
            UseLocalDnsBridge: false); // HTTP 上游自动强制启用本地 DNS TCP/DoH 桥

        controller.Start(upstream, filters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            Assert.NotNull(controller.ActiveRelayPort);
            Assert.True(controller.IsHttpRelayActive);
            Assert.True(controller.IsDnsTcpRelayActive);

            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtHost && d.Value == "127.0.0.1");
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtPort && d.Value == controller.ActiveRelayPort.ToString());
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsProx && d.Value == "true");
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsHost && d.Value == "8.8.8.8");
        }
        finally
        {
            controller.Stop();
        }

        Assert.Null(controller.ActiveRelayPort);
        Assert.False(controller.IsHttpRelayActive);
        Assert.False(controller.IsDnsTcpRelayActive);
    }

    [Fact]
    public void ProxyController_FilterDnsFalse_DialsDnsDisabledWithoutRelayForSocks5()
    {
        var aio = new MockAio();
        var controller = new ProxyController(aio, new MockDriverService(), isAdministrator: () => true);

        var upstream = new UpstreamSettings("1.2.3.4", 1080, "", "", "socks5");
        var filters = new FilterSettings(
            FilterLoopback: false, FilterIntranet: false, FilterParent: true,
            FilterIcmp: true, IcmpDelayMs: 10,
            FilterDns: false, DnsProxy: false, DnsHost: "1.1.1.1", DnsPort: "53",
            UseLocalDnsBridge: true);

        controller.Start(upstream, filters, new[] { "Antigravity\\.exe$" }, Array.Empty<string>(), autoReconnect: false);
        try
        {
            Assert.Null(controller.ActiveRelayPort);
            Assert.Contains(aio.Dials, d => d.Type == AioType.FilterDns && d.Value == "false");
            Assert.Contains(aio.Dials, d => d.Type == AioType.DnsProx && d.Value == "false");
            Assert.Contains(aio.Dials, d => d.Type == AioType.TgtHost && d.Value == "1.2.3.4");
        }
        finally
        {
            controller.Stop();
        }
    }

    [Fact]
    public void ProxyRuleComposer_DesktopFallbackExePattern_MatchesCustomInstallDirectory()
    {
        var cfg = new ProxySectionConfig();
        cfg.Targets.ProxyDesktop = true;
        cfg.Targets.ProxyCli = false;

        var emptyDiscovery = new ClientDiscoveryResult(
            new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), ""),
            new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), ""));

        var composed = ProxyRuleComposer.Compose(cfg, emptyDiscovery, @"C:\Tools\AntigravityManager.exe");

        Assert.Contains(composed.Handle, r => r.Pattern == ProxyRuleComposer.DesktopFallbackExePattern);

        var rx = new Regex(ProxyRuleComposer.DesktopFallbackExePattern, RegexOptions.IgnoreCase);
        Assert.Matches(rx, @"D:\Soft\CustomDir\Antigravity.exe");
        Assert.Matches(rx, @"E:\Apps\AG\AntigravityDesktop.exe");
        Assert.Matches(rx, @"E:\Apps\AG\Antigravity-IDE.exe");
        Assert.DoesNotMatch(rx, @"D:\Tools\AntigravityManager.exe");
        Assert.DoesNotMatch(rx, @"C:\Windows\System32\notepad.exe");
        Assert.DoesNotMatch(rx, @"D:\Code\AntigravityTool\readme.txt");
    }

    [Fact]
    public void LocalSocks5RelayBridge_PreferredPort_BindsRequestedPortAndFallsBackWhenOccupied()
    {
        int freePort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
        }

        var upstream = new UpstreamSettings("127.0.0.1", 10808, "", "", "socks5");
        using var bridge1 = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: false, preferredPort: freePort);
        Assert.Equal(freePort, bridge1.ListenPort);

        // 同一期望端口被占用时，应安全回退至其他随机空闲端口而不抛异常
        using var bridge2 = new LocalSocks5RelayBridge(upstream, enableDnsOverTcp: false, preferredPort: freePort);
        Assert.InRange(bridge2.ListenPort, 1, 65535);
        Assert.NotEqual(freePort, bridge2.ListenPort);
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_UpdateTarget_KeepsListenPortAndRoutesToNewUpstream()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        int echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
        var echoTask = RunEchoServerAsync(echoListener, cts.Token);

        using var socksListener = new TcpListener(IPAddress.Loopback, 0);
        socksListener.Start();
        int socksPort = ((IPEndPoint)socksListener.LocalEndpoint).Port;
        var socksTask = RunMockSocks5ProxyAsync(socksListener, allowUdpAssociate: false, "u1", "p1", cts.Token);

        using var httpListener = new TcpListener(IPAddress.Loopback, 0);
        httpListener.Start();
        int httpPort = ((IPEndPoint)httpListener.LocalEndpoint).Port;
        int httpHits = 0;
        var httpTask = RunMockHttpConnectProxyAsync(httpListener, expectedAuth: null, (_, _) => Interlocked.Increment(ref httpHits), cts.Token);

        var initialUpstream = new UpstreamSettings("127.0.0.1", socksPort, "u1", "p1", "socks5");
        using var bridge = new LocalSocks5RelayBridge(initialUpstream, enableDnsOverTcp: false);
        int originalPort = bridge.ListenPort;
        Assert.False(bridge.IsHttpRelay);

        // 1. 初始走 SOCKS5 上游连通
        using (var c1 = new TcpClient())
        {
            await c1.ConnectAsync(IPAddress.Loopback, originalPort, cts.Token);
            await using var s1 = c1.GetStream();
            await Socks5ClientConnectAsync(s1, echoPort, cts.Token);
            var payload = Encoding.UTF8.GetBytes("before-update");
            await s1.WriteAsync(payload, cts.Token);
            var resp = new byte[payload.Length];
            await ReadExactAsync(s1, resp, cts.Token);
            Assert.Equal("before-update", Encoding.UTF8.GetString(resp));
        }
        Assert.Equal(0, Volatile.Read(ref httpHits));

        // 2. 断开旧连接并原地热更新至新 HTTP 上游（不关闭监听端口、不换号）
        bridge.DisconnectAllActiveConnections();
        var nextUpstream = new UpstreamSettings("127.0.0.1", httpPort, "", "", "http");
        bridge.UpdateTarget(nextUpstream, enableDnsOverTcp: false);

        Assert.Equal(originalPort, bridge.ListenPort);
        Assert.True(bridge.IsAcceptLoopAlive);
        Assert.True(bridge.IsHttpRelay);

        // 3. 客户端继续连接同一个旧端口，应无缝经新上游转发
        using (var c2 = new TcpClient())
        {
            await c2.ConnectAsync(IPAddress.Loopback, originalPort, cts.Token);
            await using var s2 = c2.GetStream();
            await Socks5ClientConnectAsync(s2, echoPort, cts.Token);
            var payload = Encoding.UTF8.GetBytes("after-update");
            await s2.WriteAsync(payload, cts.Token);
            var resp = new byte[payload.Length];
            await ReadExactAsync(s2, resp, cts.Token);
            Assert.Equal("after-update", Encoding.UTF8.GetString(resp));
        }
        Assert.Equal(1, Volatile.Read(ref httpHits));

        cts.Cancel();
        echoListener.Stop();
        socksListener.Stop();
        httpListener.Stop();
        await Task.WhenAll(IgnoreCancel(echoTask), IgnoreCancel(socksTask), IgnoreCancel(httpTask));
    }

    // ---------- 测试辅助：SOCKS5 客户端协议与 Mock 服务端 ----------

    private static async Task Socks5ClientConnectAsync(Stream stream, int targetLoopbackPort, CancellationToken ct)
    {
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        var greet = new byte[2];
        await ReadExactAsync(stream, greet, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greet);

        var req = new byte[]
        {
            0x05, 0x01, 0x00, 0x01,
            127, 0, 0, 1,
            (byte)(targetLoopbackPort >> 8), (byte)(targetLoopbackPort & 0xFF),
        };
        await stream.WriteAsync(req, ct);
        var rep = new byte[10];
        await ReadExactAsync(stream, rep, ct);
        Assert.Equal(0x05, rep[0]);
        Assert.Equal(0x00, rep[1]);
    }

    private static async Task<IPEndPoint> Socks5ClientUdpAssociateAsync(Stream stream, CancellationToken ct)
    {
        await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        var greet = new byte[2];
        await ReadExactAsync(stream, greet, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greet);

        await stream.WriteAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
        var rep = new byte[10];
        await ReadExactAsync(stream, rep, ct);
        Assert.Equal(0x05, rep[0]);
        Assert.Equal(0x00, rep[1]);
        Assert.Equal(0x01, rep[3]);
        var ip = new IPAddress(rep[4..8]);
        int port = (rep[8] << 8) | rep[9];
        return new IPEndPoint(ip, port);
    }

    private static byte[] WrapSocks5UdpIpv4(IPAddress dstIp, int dstPort, byte[] payload)
    {
        var ipBytes = dstIp.GetAddressBytes();
        var pkt = new byte[10 + payload.Length];
        pkt[0] = 0x00; pkt[1] = 0x00; pkt[2] = 0x00; pkt[3] = 0x01;
        Buffer.BlockCopy(ipBytes, 0, pkt, 4, 4);
        pkt[8] = (byte)(dstPort >> 8);
        pkt[9] = (byte)(dstPort & 0xFF);
        Buffer.BlockCopy(payload, 0, pkt, 10, payload.Length);
        return pkt;
    }

    private static byte[] BuildDnsAQuery(ushort txId, string host)
    {
        var ms = new MemoryStream();
        ms.WriteByte((byte)(txId >> 8));
        ms.WriteByte((byte)(txId & 0xFF));
        ms.Write(new byte[] { 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
        foreach (var label in host.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00);
        ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x01 });
        return ms.ToArray();
    }

    private static async Task RunEchoServerAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var s = client.GetStream())
                {
                    var buf = new byte[1024];
                    int n;
                    while ((n = await s.ReadAsync(buf, ct)) > 0)
                        await s.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }, ct);
        }
    }

    private static async Task RunMockHttpConnectProxyAsync(
        TcpListener listener,
        string? expectedAuth,
        Action<string, string?>? onRequest,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var cStream = client.GetStream())
                {
                    var headerText = await ReadHttpHeadersAsync(cStream, ct);
                    var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return;

                    string? auth = lines.FirstOrDefault(l => l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                        ?.Split(':', 2)[1].Trim();
                    onRequest?.Invoke(lines[0], auth);

                    if (!string.IsNullOrEmpty(expectedAuth) && !string.Equals(auth, expectedAuth, StringComparison.Ordinal))
                    {
                        await cStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"), ct);
                        return;
                    }

                    var parts = lines[0].Split(' ');
                    var hostPort = parts[1].Split(':');
                    using var target = new TcpClient();
                    await target.ConnectAsync(hostPort[0], int.Parse(hostPort[1]), ct);
                    await using var tStream = target.GetStream();

                    await cStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), ct);
                    var t1 = Task.Run(async () =>
                    {
                        try { await cStream.CopyToAsync(tStream, ct); target.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    var t2 = Task.Run(async () =>
                    {
                        try { await tStream.CopyToAsync(cStream, ct); client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    await Task.WhenAll(t1, t2);
                }
            }, ct);
        }
    }

    private static async Task RunMockHttpConnectStatusResponderAsync(TcpListener listener, string expectedAuth, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var s = client.GetStream())
                {
                    var headerText = await ReadHttpHeadersAsync(s, ct);
                    var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                    string? auth = lines.FirstOrDefault(l => l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                        ?.Split(':', 2)[1].Trim();
                    var resp = string.Equals(auth, expectedAuth, StringComparison.Ordinal)
                        ? "HTTP/1.1 200 Connection Established\r\n\r\n"
                        : "HTTP/1.1 407 Proxy Authentication Required\r\n\r\n";
                    await s.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
                }
            }, ct);
        }
    }

    private static async Task RunMockSocks5ProxyAsync(
        TcpListener listener, bool allowUdpAssociate, string? expectedUser, string? expectedPass, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var cStream = client.GetStream())
                {
                    var head = new byte[2];
                    await ReadExactAsync(cStream, head, ct);
                    var methods = new byte[head[1]];
                    await ReadExactAsync(cStream, methods, ct);

                    if (!string.IsNullOrEmpty(expectedUser))
                    {
                        await cStream.WriteAsync(new byte[] { 0x05, 0x02 }, ct);
                        var ah = new byte[2];
                        await ReadExactAsync(cStream, ah, ct);
                        var u = new byte[ah[1]];
                        await ReadExactAsync(cStream, u, ct);
                        var pl = new byte[1];
                        await ReadExactAsync(cStream, pl, ct);
                        var p = new byte[pl[0]];
                        await ReadExactAsync(cStream, p, ct);
                        bool ok = Encoding.UTF8.GetString(u) == expectedUser && Encoding.UTF8.GetString(p) == (expectedPass ?? "");
                        await cStream.WriteAsync(new byte[] { 0x01, ok ? (byte)0x00 : (byte)0x01 }, ct);
                        if (!ok) return;
                    }
                    else
                    {
                        await cStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);
                    }

                    var req = new byte[4];
                    await ReadExactAsync(cStream, req, ct);
                    byte cmd = req[1];
                    byte atyp = req[3];

                    string dstHost;
                    if (atyp == 0x01)
                    {
                        var ip = new byte[4];
                        await ReadExactAsync(cStream, ip, ct);
                        dstHost = new IPAddress(ip).ToString();
                    }
                    else
                    {
                        var len = new byte[1];
                        await ReadExactAsync(cStream, len, ct);
                        var dom = new byte[len[0]];
                        await ReadExactAsync(cStream, dom, ct);
                        dstHost = Encoding.ASCII.GetString(dom);
                    }
                    var portBytes = new byte[2];
                    await ReadExactAsync(cStream, portBytes, ct);
                    int dstPort = (portBytes[0] << 8) | portBytes[1];

                    if (cmd == 0x03)
                    {
                        byte rep = allowUdpAssociate ? (byte)0x00 : (byte)0x07;
                        await cStream.WriteAsync(new byte[] { 0x05, rep, 0x00, 0x01, 127, 0, 0, 1, 0x20, 0x00 }, ct);
                        return;
                    }

                    if (cmd != 0x01)
                    {
                        await cStream.WriteAsync(new byte[] { 0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
                        return;
                    }

                    using var target = new TcpClient();
                    await target.ConnectAsync(dstHost, dstPort, ct);
                    await using var tStream = target.GetStream();
                    await cStream.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);

                    var t1 = Task.Run(async () =>
                    {
                        try { await cStream.CopyToAsync(tStream, ct); target.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    var t2 = Task.Run(async () =>
                    {
                        try { await tStream.CopyToAsync(cStream, ct); client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    await Task.WhenAll(t1, t2);
                }
            }, ct);
        }
    }

    private static async Task RunMockTcpDnsServerAsync(TcpListener listener, byte[] answerIpv4, Action onHit, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            _ = Task.Run(async () =>
            {
                using (client)
                await using (var s = client.GetStream())
                {
                    var lenBuf = new byte[2];
                    await ReadExactAsync(s, lenBuf, ct);
                    int qLen = (lenBuf[0] << 8) | lenBuf[1];
                    var q = new byte[qLen];
                    await ReadExactAsync(s, q, ct);
                    onHit();

                    var resp = new MemoryStream();
                    resp.WriteByte(q[0]);
                    resp.WriteByte(q[1]);
                    resp.Write(new byte[] { 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00 });
                    resp.Write(q, 12, q.Length - 12);
                    resp.Write(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 120, 0x00, 0x04 });
                    resp.Write(answerIpv4);

                    var payload = resp.ToArray();
                    var framed = new byte[2 + payload.Length];
                    framed[0] = (byte)(payload.Length >> 8);
                    framed[1] = (byte)(payload.Length & 0xFF);
                    Buffer.BlockCopy(payload, 0, framed, 2, payload.Length);
                    await s.WriteAsync(framed, ct);
                }
            }, ct);
        }
    }

    private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var one = new byte[1];
        int match = 0;
        while (true)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n <= 0) break;
            byte b = one[0];
            ms.WriteByte(b);
            match = (match, b) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0,
            };
            if (match == 4) break;
        }
        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(offset, buf.Length - offset), ct);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private static async Task IgnoreCancel(Task t)
    {
        try { await t; }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private sealed class StubDohHandler(byte[] answerIpv4, Action onHit) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onHit();
            Assert.Equal("application/dns-message", request.Content?.Headers.ContentType?.MediaType);
            var q = await request.Content!.ReadAsByteArrayAsync(ct);

            var resp = new MemoryStream();
            resp.WriteByte(q[0]);
            resp.WriteByte(q[1]);
            resp.Write(new byte[] { 0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00 });
            resp.Write(q, 12, q.Length - 12);
            resp.Write(new byte[] { 0xC0, 0x0C, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 120, 0x00, 0x04 });
            resp.Write(answerIpv4);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(resp.ToArray()),
            };
        }
    }
}
