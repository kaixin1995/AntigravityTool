using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Core.Proxy.Controller;
using Core.Proxy.Monitor;
using Core.Proxy.Relay;
using Xunit;

namespace Core.Proxy.Tests;

public class ConnectionMonitorTests
{
    [Fact]
    public void TlsSniExtractor_ExtractsServerNameFromClientHello()
    {
        byte[] packet = BuildMinimalTlsClientHello("api.anthropic.com");
        string? sni = TlsSniExtractor.TryExtractSni(packet);
        Assert.Equal("api.anthropic.com", sni);
    }

    [Fact]
    public void TlsSniExtractor_ReturnsNullForPlainHttpPacket()
    {
        var http = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n");
        Assert.Null(TlsSniExtractor.TryExtractSni(http));
    }

    [Fact]
    public void TlsSniExtractor_ExtractsDnsQueryDomainAndIpv4Answers()
    {
        byte[] dnsResp = BuildMinimalDnsAResponse("daily-cloudcode-pa.googleapis.com", IPAddress.Parse("142.250.188.106"));
        var (domain, ips) = TlsSniExtractor.ExtractDnsAnswers(dnsResp);

        Assert.Equal("daily-cloudcode-pa.googleapis.com", domain);
        Assert.Single(ips);
        Assert.Equal("142.250.188.106", ips[0]);
    }

    [Fact]
    public void AiExitRouteProber_ParsesCloudflareTraceAndCountry()
    {
        const string sample = "fl=29f12\nh=claude.ai\nip=104.28.192.15\nts=1732700000.123\nvisit_scheme=https\nloc=us\ncolo=sjc\n";
        var (ip, loc, colo) = AiExitRouteProber.ParseCloudflareTrace(sample);

        Assert.Equal("104.28.192.15", ip);
        Assert.Equal("US", loc);
        Assert.Equal("SJC", colo);
        Assert.Equal("美国 (US)", AiExitRouteProber.FormatCountryDisplay(loc));
    }

    [Fact]
    public void LocalClashInspector_ParsesExternalControllerAndSecretFromYaml()
    {
        string tempYaml = Path.Combine(Path.GetTempPath(), $"clash-test-{Guid.NewGuid():N}.yaml");
        try
        {
            File.WriteAllText(tempYaml, """
                mixed-port: 7897
                allow-lan: false
                external-controller: '127.0.0.1:9097' # local api
                secret: "my-local-token"
                """);

            var (ctrl, secret) = LocalClashInspector.ParseClashYamlController(tempYaml);
            Assert.Equal("127.0.0.1:9097", ctrl);
            Assert.Equal("my-local-token", secret);
        }
        finally
        {
            try { File.Delete(tempYaml); } catch { }
        }
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_RecordsSessionSniBytesAndCompletionInTracker()
    {
        // 1. 启动模拟目标远端回显服务器
        using var targetServer = new TcpListener(IPAddress.Loopback, 0);
        targetServer.Start();
        int targetPort = ((IPEndPoint)targetServer.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var s = await targetServer.AcceptSocketAsync();
            using var ns = new NetworkStream(s, ownsSocket: false);
            var buf = new byte[512];
            int n = await ns.ReadAsync(buf);
            Assert.True(n > 0);
            await ns.WriteAsync(Encoding.ASCII.GetBytes("SERVER_PONG_PAYLOAD_123456"));
            s.Shutdown(SocketShutdown.Send);
        });

        // 2. 启动模拟上游 HTTP CONNECT 代理，转发到 targetServer
        using var upstreamProxy = new TcpListener(IPAddress.Loopback, 0);
        upstreamProxy.Start();
        int upstreamPort = ((IPEndPoint)upstreamProxy.LocalEndpoint).Port;

        var upstreamTask = Task.Run(async () =>
        {
            using var clientSock = await upstreamProxy.AcceptSocketAsync();
            using var clientStream = new NetworkStream(clientSock, ownsSocket: false);
            var reqBuf = new byte[512];
            int reqRead = await clientStream.ReadAsync(reqBuf);
            string reqText = Encoding.ASCII.GetString(reqBuf, 0, reqRead);
            Assert.Contains("CONNECT", reqText);

            await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));

            using var destSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await destSock.ConnectAsync(IPAddress.Loopback, targetPort);
            using var destStream = new NetworkStream(destSock, ownsSocket: false);

            var t1 = clientStream.CopyToAsync(destStream).ContinueWith(_ => { try { destSock.Shutdown(SocketShutdown.Send); } catch { } });
            var t2 = destStream.CopyToAsync(clientStream).ContinueWith(_ => { try { clientSock.Shutdown(SocketShutdown.Send); } catch { } });
            await Task.WhenAll(t1, t2);
        });

        // 3. 启动挂载了 ProxyConnectionTracker 的 LocalSocks5RelayBridge
        var tracker = new ProxyConnectionTracker();
        tracker.RecordDnsResponse(BuildMinimalDnsAResponse("chatgpt.com", IPAddress.Loopback));

        var upstreamSettings = new UpstreamSettings("127.0.0.1", upstreamPort, "", "", "http");
        using var bridge = new LocalSocks5RelayBridge(
            upstreamSettings,
            enableDnsOverTcp: false,
            tracker: tracker,
            displayUpstreamHost: "127.0.0.1");

        // 4. 客户端经本地 SOCKS5 桥连接 127.0.0.1:targetPort，并发送带 TLS SNI ("api.openai.com") 的首包
        byte[] clientHello = BuildMinimalTlsClientHello("api.openai.com");
        using (var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort);
            using var stream = new NetworkStream(client, ownsSocket: false);

            // SOCKS5 greeting
            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 });
            var greetResp = new byte[2];
            await stream.ReadExactlyAsync(greetResp);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greetResp);

            // SOCKS5 CONNECT to 127.0.0.1:targetPort
            var connReq = new byte[]
            {
                0x05, 0x01, 0x00, 0x01,
                127, 0, 0, 1,
                (byte)(targetPort >> 8), (byte)(targetPort & 0xFF),
            };
            await stream.WriteAsync(connReq);
            var connResp = new byte[10];
            await stream.ReadExactlyAsync(connResp);
            Assert.Equal(0x00, connResp[1]);

            await stream.WriteAsync(clientHello);
            client.Shutdown(SocketShutdown.Send);

            var replyBuf = new byte[128];
            int r = await stream.ReadAsync(replyBuf);
            Assert.Equal("SERVER_PONG_PAYLOAD_123456", Encoding.ASCII.GetString(replyBuf, 0, r));
        }

        await Task.WhenAll(serverTask, upstreamTask);

        // 等待桥协程完成会话收尾
        await Task.Delay(80);
        var snapshots = await tracker.CaptureEnrichedSnapshotsAsync(
            isTransparentProxyRunning: true,
            activeRelayPort: bridge.ListenPort,
            configuredUpstreamPort: upstreamPort);

        var relaySnap = Assert.Single(snapshots, s => s.RouteKind == ConnectionRouteKind.TransparentProxy);
        Assert.Equal("api.openai.com", relaySnap.TargetDomain);
        Assert.Equal("Codex", relaySnap.AiFamily);
        Assert.Equal($"HTTP 127.0.0.1:{upstreamPort}", relaySnap.ViaProxyEndpoint);
        Assert.Equal(clientHello.Length, relaySnap.UploadedBytes);
        Assert.Equal(26, relaySnap.DownloadedBytes);
        Assert.Equal(TrackedConnectionState.Completed, relaySnap.State);
    }

    [Fact]
    public void AiTelemetryClassifier_ClassifiesTelemetryAndNormalDomainsCorrectly()
    {
        Assert.True(AiTelemetryClassifier.Classify("statsig.anthropic.com").IsTelemetry);
        Assert.True(AiTelemetryClassifier.Classify("http-intake.logs.us5.datadoghq.com").IsTelemetry);
        Assert.True(AiTelemetryClassifier.Classify("ab.chatgpt.com").IsTelemetry);
        Assert.True(AiTelemetryClassifier.Classify("o33249.ingest.sentry.io").IsTelemetry);
        Assert.True(AiTelemetryClassifier.Classify("antigravity-unleash.goog").IsTelemetry);

        Assert.False(AiTelemetryClassifier.Classify("api.anthropic.com").IsTelemetry);
        Assert.False(AiTelemetryClassifier.Classify("chatgpt.com").IsTelemetry);
        Assert.False(AiTelemetryClassifier.Classify("daily-cloudcode-pa.googleapis.com").IsTelemetry);
    }

    [Fact]
    public async Task LocalSocks5RelayBridge_HandlesHttpConnectInboundAndTracksTelemetryDomain()
    {
        // 1. 目标回显服务
        using var targetServer = new TcpListener(IPAddress.Loopback, 0);
        targetServer.Start();
        int targetPort = ((IPEndPoint)targetServer.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var s = await targetServer.AcceptSocketAsync();
            using var ns = new NetworkStream(s, ownsSocket: false);
            var buf = new byte[128];
            int n = await ns.ReadAsync(buf);
            Assert.Equal("PING_TELEMETRY", Encoding.ASCII.GetString(buf, 0, n));
            await ns.WriteAsync(Encoding.ASCII.GetBytes("OK_200"));
            s.Shutdown(SocketShutdown.Send);
        });

        // 2. 模拟上游 HTTP CONNECT 代理（验证桥接收到 CONNECT statsig.anthropic.com:<port> 并转发给上游）
        using var upstreamProxy = new TcpListener(IPAddress.Loopback, 0);
        upstreamProxy.Start();
        int upstreamPort = ((IPEndPoint)upstreamProxy.LocalEndpoint).Port;

        string? receivedUpstreamConnect = null;
        var upstreamTask = Task.Run(async () =>
        {
            using var clientSock = await upstreamProxy.AcceptSocketAsync();
            using var clientStream = new NetworkStream(clientSock, ownsSocket: false);
            var reqBuf = new byte[512];
            int reqRead = await clientStream.ReadAsync(reqBuf);
            receivedUpstreamConnect = Encoding.ASCII.GetString(reqBuf, 0, reqRead);

            await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));

            using var destSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await destSock.ConnectAsync(IPAddress.Loopback, targetPort);
            using var destStream = new NetworkStream(destSock, ownsSocket: false);

            var t1 = clientStream.CopyToAsync(destStream).ContinueWith(_ => { try { destSock.Shutdown(SocketShutdown.Send); } catch { } });
            var t2 = destStream.CopyToAsync(clientStream).ContinueWith(_ => { try { clientSock.Shutdown(SocketShutdown.Send); } catch { } });
            await Task.WhenAll(t1, t2);
        });

        // 3. 启动混合监听桥
        var tracker = new ProxyConnectionTracker();
        var upstreamSettings = new UpstreamSettings("127.0.0.1", upstreamPort, "", "", "http");
        using var bridge = new LocalSocks5RelayBridge(upstreamSettings, enableDnsOverTcp: false, tracker: tracker);

        // 4. 模拟客户端通过 HTTPS_PROXY=http://127.0.0.1:<bridgePort> 发送 HTTP CONNECT 请求
        using (var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            await client.ConnectAsync(IPAddress.Loopback, bridge.ListenPort);
            using var stream = new NetworkStream(client, ownsSocket: false);

            string connectReq = $"CONNECT statsig.anthropic.com:{targetPort} HTTP/1.1\r\nHost: statsig.anthropic.com:{targetPort}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(connectReq));

            var respBuf = new byte[256];
            int respLen = await stream.ReadAsync(respBuf);
            string respLine = Encoding.ASCII.GetString(respBuf, 0, respLen);
            Assert.StartsWith("HTTP/1.1 200", respLine);

            await stream.WriteAsync(Encoding.ASCII.GetBytes("PING_TELEMETRY"));
            client.Shutdown(SocketShutdown.Send);

            var bodyBuf = new byte[64];
            int bodyLen = await stream.ReadAsync(bodyBuf);
            Assert.Equal("OK_200", Encoding.ASCII.GetString(bodyBuf, 0, bodyLen));
        }

        await Task.WhenAll(serverTask, upstreamTask);
        Assert.NotNull(receivedUpstreamConnect);
        Assert.Contains($"CONNECT statsig.anthropic.com:{targetPort}", receivedUpstreamConnect);

        await Task.Delay(80);
        var snapshots = await tracker.CaptureEnrichedSnapshotsAsync(true, bridge.ListenPort, upstreamPort);
        var snap = Assert.Single(snapshots, s => s.RouteKind == ConnectionRouteKind.TransparentProxy);
        Assert.Equal("statsig.anthropic.com", snap.TargetDomain);
        Assert.Equal("Claude", snap.AiFamily);
        Assert.True(snap.IsTelemetry);
        Assert.Equal(14, snap.UploadedBytes);
        Assert.Equal(6, snap.DownloadedBytes);
    }

    [Fact]
    public void QuickLaunchConfig_EnsureInitialized_SeedsDefaultAntigravityCoreBrand()
    {
        var cfg = new Core.Common.Config.QuickLaunchConfig();
        cfg.EnsureInitialized();

        Assert.Single(cfg.Brands);
        Assert.Equal("Antigravity", cfg.Brands[0].Name);
        Assert.Equal(3, cfg.Brands[0].Items.Count);
    }

    [Fact]
    public void ProxyRuleComposer_ComposeForPlugins_OnlyIncludesInstalledAndEnabledTools()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "agm-plugin-proxy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var cfg = new Core.Common.Config.AppConfig();
            Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
            var store = new Core.Common.Tools.ToolPluginSettingsStore(tmp);
            store.EnsureInitializedAndMigrate(cfg);

            // 默认仅安装 Antigravity，未安装 Claude Code 与 Codex
            var installed = Core.Common.Tools.ToolPluginRegistry.GetInstalledManifests(cfg);
            Assert.DoesNotContain(installed, t => t.Id == Core.Common.Tools.ToolPluginRegistry.ClaudeCodeId);
            Assert.DoesNotContain(installed, t => t.Id == Core.Common.Tools.ToolPluginRegistry.CodexId);

            var localMap = installed.ToDictionary(
                t => t.Id,
                t => store.LoadToolSettings(t.Id, cfg),
                StringComparer.OrdinalIgnoreCase);

            var emptyDiscoveries = new Dictionary<string, Core.Common.Discovery.ClientTargetDiscovery>(StringComparer.OrdinalIgnoreCase);
            var composedDefault = Core.Proxy.Rules.ProxyRuleComposer.ComposeForPlugins(
                cfg.Proxy, installed, localMap, emptyDiscoveries, @"D:\Apps\AntigravityManager.exe");

            Assert.Contains(composedDefault.Handle, r => r.Source.Contains("Antigravity"));
            Assert.DoesNotContain(composedDefault.Handle, r => r.Source.Contains("Codex"));

            // 安装 Codex 后立即生成 Codex 代理规则；卸载后立即移除
            Assert.True(store.InstallTool(cfg, Core.Common.Tools.ToolPluginRegistry.CodexId));
            var installedWithCodex = Core.Common.Tools.ToolPluginRegistry.GetInstalledManifests(cfg);
            var localMapWithCodex = installedWithCodex.ToDictionary(
                t => t.Id,
                t => store.LoadToolSettings(t.Id, cfg),
                StringComparer.OrdinalIgnoreCase);
            var composedWithCodex = Core.Proxy.Rules.ProxyRuleComposer.ComposeForPlugins(
                cfg.Proxy, installedWithCodex, localMapWithCodex, emptyDiscoveries, @"D:\Apps\AntigravityManager.exe");
            Assert.Contains(composedWithCodex.Handle, r => r.Source.Contains("Codex"));

            Assert.True(store.UninstallTool(cfg, Core.Common.Tools.ToolPluginRegistry.CodexId, deleteLocalData: true));
            var afterUninstall = Core.Common.Tools.ToolPluginRegistry.GetInstalledManifests(cfg);
            Assert.DoesNotContain(afterUninstall, t => t.Id == Core.Common.Tools.ToolPluginRegistry.CodexId);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void ProxyRuleComposer_IncludesCustomQuickLaunchBrandHandleRule()
    {
        var proxyCfg = new Core.Common.Config.ProxySectionConfig();
        var discovery = new Core.Common.Discovery.ClientDiscoveryResult(
            Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            Core.Common.Discovery.ClientTargetDiscovery.Empty());
        var ql = new Core.Common.Config.QuickLaunchConfig();
        ql.EnsureInitialized();
        ql.Brands.Add(new Core.Common.Config.QuickLaunchBrandConfig
        {
            Id = "devin",
            Name = "Devin",
            Visible = true,
            IsBuiltin = false,
            Items = new List<Core.Common.Config.QuickLaunchItemConfig>
            {
                new()
                {
                    Label = "桌面版",
                    ExecutablePath = @"C:\Users\admin\AppData\Local\Programs\Devin\Devin.exe",
                    IsCli = false,
                    AutoAddProxyRule = true,
                },
            },
        });

        var composed = Core.Proxy.Rules.ProxyRuleComposer.Compose(proxyCfg, discovery, @"C:\Tools\AntigravityManager.exe", ql);
        Assert.Contains(composed.Handle, r => r.Source == "Devin (桌面版)" && r.Pattern.Contains("Devin", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EvaluateClashRouteConsistency_DetectsDirectLeakSplitNodesAndDynamicGroups()
    {
        var consistencyHosts = new[] { "api.anthropic.com", "statsig.anthropic.com" };

        // 1. 全部命中同一固定静态节点：零告警
        var cleanRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude.ai"] = "Claude专线 → 美国静态01 [DOMAIN-SUFFIX:claude.ai]",
            ["api.anthropic.com"] = "Claude专线 → 美国静态01 [DOMAIN-SUFFIX:anthropic.com]",
            ["statsig.anthropic.com"] = "Claude专线 → 美国静态01 [DOMAIN-SUFFIX:anthropic.com]",
        };
        var (okWarn, _) = AiExitRouteProber.EvaluateClashRouteConsistency("claude.ai", consistencyHosts, cleanRoutes);
        Assert.False(okWarn);

        // 2. 遥测域名走了 DIRECT 直连：立刻触发直连泄漏告警
        var directLeakRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude.ai"] = "Claude专线 → 美国静态01",
            ["api.anthropic.com"] = "Claude专线 → 美国静态01",
            ["statsig.anthropic.com"] = "DIRECT [Match]",
        };
        var (directWarn, directMsg) = AiExitRouteProber.EvaluateClashRouteConsistency("claude.ai", consistencyHosts, directLeakRoutes);
        Assert.True(directWarn);
        Assert.Contains("DIRECT", directMsg);

        // 3. 推理域名与遥测域名落到了不同国家节点：触发分流分裂告警
        var splitRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude.ai"] = "Claude专线 → 美国静态01",
            ["api.anthropic.com"] = "Claude专线 → 美国静态01",
            ["statsig.anthropic.com"] = "默认出口 → 香港节点02",
        };
        var (splitWarn, splitMsg) = AiExitRouteProber.EvaluateClashRouteConsistency("claude.ai", consistencyHosts, splitRoutes);
        Assert.True(splitWarn);
        Assert.Contains("分流不一致", splitMsg);

        // 4. 命中自动测速 / URLTest 动态跳 IP 策略组：触发动态组告警
        var dynamicRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude.ai"] = "自动选择 (URLTest) → 美国03",
            ["api.anthropic.com"] = "自动选择 (URLTest) → 美国03",
            ["statsig.anthropic.com"] = "自动选择 (URLTest) → 美国03",
        };
        var (dynWarn, dynMsg) = AiExitRouteProber.EvaluateClashRouteConsistency("claude.ai", consistencyHosts, dynamicRoutes);
        Assert.True(dynWarn);
        Assert.Contains("动态跳 IP", dynMsg);
    }

    private static byte[] BuildMinimalTlsClientHello(string serverName)
    {
        byte[] hostBytes = Encoding.ASCII.GetBytes(serverName);
        int sniExtDataLen = 2 + 1 + 2 + hostBytes.Length;
        int extensionsLen = 4 + sniExtDataLen;
        int hsBodyLen = 2 + 32 + 1 + 2 + 2 + 1 + 1 + 2 + extensionsLen;
        int recordLen = 4 + hsBodyLen;

        var buf = new byte[5 + recordLen];
        int p = 0;
        buf[p++] = 0x16; // Handshake
        buf[p++] = 0x03;
        buf[p++] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), (ushort)recordLen);
        p += 2;

        buf[p++] = 0x01; // ClientHello
        buf[p++] = (byte)((hsBodyLen >> 16) & 0xFF);
        buf[p++] = (byte)((hsBodyLen >> 8) & 0xFF);
        buf[p++] = (byte)(hsBodyLen & 0xFF);

        // Version TLS 1.2 + 32-byte Random
        buf[p++] = 0x03;
        buf[p++] = 0x03;
        p += 32;

        // SessionId length = 0
        buf[p++] = 0x00;

        // CipherSuites length = 2 (TLS_AES_128_GCM_SHA256 = 0x1301)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), 2);
        p += 2;
        buf[p++] = 0x13;
        buf[p++] = 0x01;

        // Compression methods length = 1 (null)
        buf[p++] = 0x01;
        buf[p++] = 0x00;

        // Extensions total length
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), (ushort)extensionsLen);
        p += 2;

        // Extension type = 0x0000 (server_name)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), 0x0000);
        p += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), (ushort)sniExtDataLen);
        p += 2;

        // ServerNameList length
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), (ushort)(1 + 2 + hostBytes.Length));
        p += 2;
        buf[p++] = 0x00; // host_name
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(p, 2), (ushort)hostBytes.Length);
        p += 2;
        hostBytes.CopyTo(buf.AsSpan(p));

        return buf;
    }

    private static byte[] BuildMinimalDnsAResponse(string domain, IPAddress ipv4)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], 0x1234);
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2, 2), 0x8180);
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(4, 2), 1); // QDCOUNT
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(6, 2), 1); // ANCOUNT
        ms.Write(header);

        foreach (var label in domain.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0x00);

        Span<byte> qTail = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(qTail[..2], 1); // A
        BinaryPrimitives.WriteUInt16BigEndian(qTail.Slice(2, 2), 1); // IN
        ms.Write(qTail);

        // Answer: pointer to offset 12 (0xC00C)
        Span<byte> ansHead = stackalloc byte[12];
        ansHead[0] = 0xC0;
        ansHead[1] = 0x0C;
        BinaryPrimitives.WriteUInt16BigEndian(ansHead.Slice(2, 2), 1); // TYPE A
        BinaryPrimitives.WriteUInt16BigEndian(ansHead.Slice(4, 2), 1); // CLASS IN
        BinaryPrimitives.WriteUInt32BigEndian(ansHead.Slice(6, 4), 60); // TTL
        BinaryPrimitives.WriteUInt16BigEndian(ansHead.Slice(10, 2), 4); // RDLENGTH
        ms.Write(ansHead);
        ms.Write(ipv4.GetAddressBytes());

        return ms.ToArray();
    }
}
