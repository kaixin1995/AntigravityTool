using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Core.Common.Tools;
using Core.Proxy.Controller;
using Core.Proxy.Relay;

namespace Core.Proxy.Monitor;

public sealed record PlatformExitRouteResult(
    string PlatformKey,
    string PlatformName,
    string TargetDomain,
    bool Success,
    string ViaProxySummary,
    string? ExitIp,
    string? CountryCode,
    string? CountryDisplay,
    string? EdgeColo,
    string? DownstreamNodeChain,
    int LatencyMs,
    string StatusMessage,
    bool HasRouteSplitWarning = false,
    string? RouteSplitWarning = null);

/// <summary>
/// 三大 AI 平台（Antigravity / Claude / Codex）真实出口线路查询器：
/// 经当前生效的代理通道向各平台真实生产域名发起 HTTPS 探测，触发下游代理（如 Clash / v2rayN）针对不同域名的分流规则，
/// 直接获取访问对应 AI 服务时的真实公网出口 IP、所在国家/地区、边缘机房及下游节点名。
/// </summary>
public static class AiExitRouteProber
{
    /// <summary>
    /// 按已安装插件声明的出口探测清单动态并发探测真实公网出口 IP、国家/地区与下游 Clash 节点链。
    /// </summary>
    public static async Task<IReadOnlyList<PlatformExitRouteResult>> ProbePluginsAsync(
        IReadOnlyList<ToolExitProbeBlueprint> probes,
        UpstreamSettings upstream,
        int? activeLocalRelayPort,
        CancellationToken ct = default)
    {
        if (probes is null || probes.Count == 0)
            return Array.Empty<PlatformExitRouteResult>();

        var dialEndpoint = activeLocalRelayPort is > 0
            ? new UpstreamSettings("127.0.0.1", activeLocalRelayPort.Value, "", "", "socks5")
            : upstream;

        string viaText = activeLocalRelayPort is > 0
            ? $"透明代理桥 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}"
            : $"上游配置 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}";

        var probeTasks = probes.Select(p => ProbeBlueprintAsync(p, dialEndpoint, viaText, ct)).ToList();

        // 对声明了多域名分流一致性检测的平台（如 Claude：api.anthropic.com + statsig.anthropic.com），
        // 并发发起纯 TLS 握手（零 HTTP 业务报文）并在握手保活期间抓取本地 Clash 活跃连接快照，核查推理与遥测是否落到同一出口节点
        var consistencyTargets = new List<(int ProbeIndex, string Host, Task<TlsHoldProbeResult> Task)>();
        for (int i = 0; i < probes.Count; i++)
        {
            var hosts = probes[i].ConsistencyCheckHosts;
            if (hosts is null || hosts.Length == 0) continue;
            foreach (var h in hosts)
            {
                if (string.IsNullOrWhiteSpace(h)) continue;
                consistencyTargets.Add((i, h.Trim(), OpenTlsTunnelHoldAsync(dialEndpoint, h.Trim(), timeoutMs: 5500, ct)));
            }
        }

        IReadOnlyDictionary<string, string> clashRoutes;
        try
        {
            var allTasks = probeTasks.Cast<Task>()
                .Concat(consistencyTargets.Select(x => (Task)x.Task))
                .ToList();
            await Task.WhenAll(allTasks).ConfigureAwait(false);

            // 在一致性 TLS 连接仍处于活跃状态时抓取 Clash /connections，准确命中各域名真实落地节点
            clashRoutes = await LocalClashInspector.TrySnapshotActiveRoutesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var item in consistencyTargets)
            {
                if (item.Task.IsCompletedSuccessfully)
                    item.Task.Result.HeldConnection?.Dispose();
            }
        }

        var results = new List<PlatformExitRouteResult>(probes.Count);
        for (int i = 0; i < probes.Count; i++)
        {
            var raw = await probeTasks[i].ConfigureAwait(false);
            var enriched = AttachClashHint(raw, clashRoutes, probes[i].ClashDomainKeywords);
            enriched = ApplyConsistencyChecks(probes[i], enriched, consistencyTargets.Where(x => x.ProbeIndex == i), clashRoutes);
            results.Add(enriched);
        }
        return results;
    }

    private static Task<PlatformExitRouteResult> ProbeBlueprintAsync(
        ToolExitProbeBlueprint probe,
        UpstreamSettings dialEndpoint,
        string viaText,
        CancellationToken ct)
    {
        if (!probe.UseCloudflareTraceFallback && string.Equals(probe.ProbePath, "/cdn-cgi/trace", StringComparison.OrdinalIgnoreCase))
        {
            return ProbeCloudflareTraceExitAsync(
                platformKey: probe.PlatformKey,
                platformName: probe.PlatformName,
                host: probe.ProbeHost,
                dialEndpoint: dialEndpoint,
                viaText: viaText,
                ct: ct);
        }

        return ProbeApiWithTraceFallbackAsync(probe, dialEndpoint, viaText, ct);
    }

    private static async Task<PlatformExitRouteResult> ProbeApiWithTraceFallbackAsync(
        ToolExitProbeBlueprint probe,
        UpstreamSettings dialEndpoint,
        string viaText,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var apiCheck = await SendHttpsGetOverProxyAsync(dialEndpoint, probe.ProbeHost, probe.ProbePath, timeoutMs: 6500, ct).ConfigureAwait(false);
            int latencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            if (!apiCheck.TunnelAndTlsOk)
            {
                return new PlatformExitRouteResult(
                    probe.PlatformKey, probe.PlatformName, probe.ProbeHost, false, viaText,
                    null, null, null, null, null, latencyMs,
                    apiCheck.ErrorMessage ?? $"无法连通 {probe.ProbeHost}");
            }

            var trace = await SendHttpsGetOverProxyAsync(dialEndpoint, "www.cloudflare.com", "/cdn-cgi/trace", timeoutMs: 4500, ct).ConfigureAwait(false);
            var parsed = ParseCloudflareTrace(trace.Body);

            return new PlatformExitRouteResult(
                PlatformKey: probe.PlatformKey,
                PlatformName: probe.PlatformName,
                TargetDomain: probe.ProbeHost,
                Success: true,
                ViaProxySummary: viaText,
                ExitIp: parsed.Ip,
                CountryCode: parsed.Loc,
                CountryDisplay: FormatCountryDisplay(parsed.Loc),
                EdgeColo: parsed.Colo,
                DownstreamNodeChain: null,
                LatencyMs: latencyMs,
                StatusMessage: $"{probe.ProbeHost} 隧道畅通（HTTP {apiCheck.StatusCode}）");
        }
        catch (Exception ex)
        {
            return new PlatformExitRouteResult(
                probe.PlatformKey, probe.PlatformName, probe.ProbeHost, false, viaText,
                null, null, null, null, null, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public static async Task<IReadOnlyList<PlatformExitRouteResult>> ProbeAllPlatformsAsync(
        UpstreamSettings upstream,
        int? activeLocalRelayPort,
        CancellationToken ct = default)
    {
        // 若进程代理本地中转桥正在运行，直接经本地中转桥出站（与 AI 进程走完全一致的链路），否则直接经配置的上游代理探测
        var dialEndpoint = activeLocalRelayPort is > 0
            ? new UpstreamSettings("127.0.0.1", activeLocalRelayPort.Value, "", "", "socks5")
            : upstream;

        string viaText = activeLocalRelayPort is > 0
            ? $"透明代理桥 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}"
            : $"上游配置 → {upstream.NormalizedScheme.ToUpperInvariant()} {upstream.Host}:{upstream.Port}";

        var agTask = ProbeAntigravityExitAsync(dialEndpoint, viaText, ct);
        var claudeTask = ProbeCloudflareTraceExitAsync(
            platformKey: "claude",
            platformName: "Claude (Anthropic)",
            host: "claude.ai",
            dialEndpoint: dialEndpoint,
            viaText: viaText,
            ct: ct);
        var codexTask = ProbeCloudflareTraceExitAsync(
            platformKey: "codex",
            platformName: "Codex (OpenAI)",
            host: "chatgpt.com",
            dialEndpoint: dialEndpoint,
            viaText: viaText,
            ct: ct);

        var claudeConsistencyHosts = new[] { "api.anthropic.com", "statsig.anthropic.com" };
        var claudeApiHoldTask = OpenTlsTunnelHoldAsync(dialEndpoint, "api.anthropic.com", timeoutMs: 5500, ct);
        var claudeStatsigHoldTask = OpenTlsTunnelHoldAsync(dialEndpoint, "statsig.anthropic.com", timeoutMs: 5500, ct);

        IReadOnlyDictionary<string, string> clashRoutes;
        try
        {
            await Task.WhenAll(agTask, claudeTask, codexTask, claudeApiHoldTask, claudeStatsigHoldTask).ConfigureAwait(false);
            clashRoutes = await LocalClashInspector.TrySnapshotActiveRoutesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (claudeApiHoldTask.IsCompletedSuccessfully) claudeApiHoldTask.Result.HeldConnection?.Dispose();
            if (claudeStatsigHoldTask.IsCompletedSuccessfully) claudeStatsigHoldTask.Result.HeldConnection?.Dispose();
        }

        var claudeRaw = AttachClashHint(await claudeTask.ConfigureAwait(false), clashRoutes, "claude.ai", "anthropic.com", "statsig.anthropic.com");
        var claudeApiRes = await claudeApiHoldTask.ConfigureAwait(false);
        if (claudeRaw.Success && !claudeApiRes.Ok)
        {
            claudeRaw = claudeRaw with
            {
                Success = false,
                StatusMessage = $"claude.ai 可达，但核心 API api.anthropic.com:443 隧道握手失败：{claudeApiRes.ErrorMessage}",
            };
        }
        else if (claudeRaw.Success)
        {
            var (hasWarn, warnMsg) = EvaluateClashRouteConsistency("claude.ai", claudeConsistencyHosts, clashRoutes);
            if (hasWarn && !string.IsNullOrWhiteSpace(warnMsg))
            {
                claudeRaw = claudeRaw with
                {
                    HasRouteSplitWarning = true,
                    RouteSplitWarning = warnMsg,
                    StatusMessage = $"⚠ {warnMsg}",
                };
            }
        }

        var results = new[]
        {
            AttachClashHint(await agTask.ConfigureAwait(false), clashRoutes, "googleapis.com", "google.com"),
            claudeRaw,
            AttachClashHint(await codexTask.ConfigureAwait(false), clashRoutes, "chatgpt.com", "openai.com"),
        };

        return results;
    }

    private sealed record TlsHoldProbeResult(bool Ok, string? ErrorMessage, IDisposable? HeldConnection);

    private sealed class HeldTlsConnection(SslStream ssl, NetworkStream net, Socket socket) : IDisposable
    {
        public void Dispose()
        {
            try { ssl.Dispose(); } catch { }
            try { net.Dispose(); } catch { }
            try { socket.Dispose(); } catch { }
        }
    }

    private static PlatformExitRouteResult ApplyConsistencyChecks(
        ToolExitProbeBlueprint blueprint,
        PlatformExitRouteResult current,
        IEnumerable<(int ProbeIndex, string Host, Task<TlsHoldProbeResult> Task)> hostProbes,
        IReadOnlyDictionary<string, string> clashRoutes)
    {
        var list = hostProbes.ToList();
        if (list.Count == 0 || !current.Success)
            return current;

        // 首个一致性域名视为核心 API（如 api.anthropic.com），若其 TLS 隧道不通直接报不可达
        var core = list[0];
        if (core.Task.IsCompletedSuccessfully && !core.Task.Result.Ok)
        {
            return current with
            {
                Success = false,
                StatusMessage = $"{blueprint.ProbeHost} 可达，但核心 API {core.Host}:443 隧道握手失败：{core.Task.Result.ErrorMessage}",
            };
        }

        var (hasWarn, warnMsg) = EvaluateClashRouteConsistency(
            blueprint.ProbeHost,
            blueprint.ConsistencyCheckHosts,
            clashRoutes);
        if (hasWarn && !string.IsNullOrWhiteSpace(warnMsg))
        {
            return current with
            {
                HasRouteSplitWarning = true,
                RouteSplitWarning = warnMsg,
                StatusMessage = $"⚠ {warnMsg}",
            };
        }

        return current;
    }

    /// <summary>
    /// 评估下游 Clash 活跃路由快照中，主域名与关键推理/遥测域名是否存在直连泄漏（DIRECT）、
    /// 落地节点分裂（推理 IP ≠ 遥测 IP）或命中自动测速/故障转移跳 IP 策略组。
    /// </summary>
    internal static (bool HasWarning, string? WarningMessage) EvaluateClashRouteConsistency(
        string primaryHost,
        IReadOnlyList<string>? consistencyHosts,
        IReadOnlyDictionary<string, string> clashRoutes)
    {
        if (clashRoutes is null || clashRoutes.Count == 0)
            return (false, null);

        var checkHosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(primaryHost))
            checkHosts.Add(primaryHost.Trim());
        if (consistencyHosts is not null)
        {
            foreach (var h in consistencyHosts)
            {
                if (!string.IsNullOrWhiteSpace(h) && !checkHosts.Any(x => string.Equals(x, h.Trim(), StringComparison.OrdinalIgnoreCase)))
                    checkHosts.Add(h.Trim());
            }
        }
        // 同时将已在活跃连接表里捕获到的常见 Claude 遥测域名纳入对比
        foreach (var extra in new[] { "statsigapi.net", "featuregates.org", "datadoghq.com" })
        {
            if (clashRoutes.Keys.Any(k => k.Contains(extra, StringComparison.OrdinalIgnoreCase))
                && !checkHosts.Any(x => string.Equals(x, extra, StringComparison.OrdinalIgnoreCase)))
            {
                checkHosts.Add(extra);
            }
        }

        var matched = new List<(string Host, string LeafNode, string FullChain)>();
        string? dynamicGroupHit = null;

        foreach (var host in checkHosts)
        {
            string? chain = FindMatchingClashChain(host, clashRoutes);
            if (string.IsNullOrWhiteSpace(chain)) continue;

            var (leaf, segments) = ParseClashChainLeaf(chain);
            if (string.IsNullOrWhiteSpace(leaf)) continue;

            // 1. 最高危：任意核心/遥测域名直接走了 DIRECT 直连
            if (string.Equals(leaf, "DIRECT", StringComparison.OrdinalIgnoreCase))
                return (true, $"直连泄漏风险：{host} 在下游命中 DIRECT 直连");

            matched.Add((host, leaf, chain));

            if (dynamicGroupHit is null)
            {
                foreach (var seg in segments)
                {
                    if (ContainsDynamicProxyGroupKeyword(seg))
                    {
                        dynamicGroupHit = seg;
                        break;
                    }
                }
            }
        }

        // 2. 次高危：多个关键域名最终落到了不同的出口节点（推理 IP 与遥测 IP 分裂）
        if (matched.Count >= 2)
        {
            var first = matched[0];
            for (int i = 1; i < matched.Count; i++)
            {
                if (!string.Equals(first.LeafNode, matched[i].LeafNode, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, $"分流不一致：{first.Host}({first.LeafNode}) ≠ {matched[i].Host}({matched[i].LeafNode})，推理与遥测出口分裂");
                }
            }
        }

        // 3. 中危提示：策略链命中自动测速/负载均衡/故障转移组（易导致单号出口 IP 跳变）
        if (!string.IsNullOrWhiteSpace(dynamicGroupHit))
            return (true, $"动态跳 IP 风险：下游命中自动测速/故障转移组（{dynamicGroupHit}），建议锁定单一静态节点");

        return (false, null);
    }

    private static string? FindMatchingClashChain(string host, IReadOnlyDictionary<string, string> clashRoutes)
    {
        if (clashRoutes.TryGetValue(host, out var exact))
            return exact;
        foreach (var kv in clashRoutes)
        {
            if (kv.Key.Equals(host, StringComparison.OrdinalIgnoreCase)
                || kv.Key.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + kv.Key, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    private static (string Leaf, string[] Segments) ParseClashChainLeaf(string chainDisplay)
    {
        string clean = chainDisplay;
        int ruleBracket = clean.IndexOf(" [", StringComparison.Ordinal);
        if (ruleBracket > 0)
            clean = clean[..ruleBracket];

        var parts = clean.Split(" → ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return ("", Array.Empty<string>());
        return (parts[^1], parts);
    }

    private static bool ContainsDynamicProxyGroupKeyword(string segment)
    {
        return segment.Contains("url-test", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("urltest", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("fallback", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("load-balance", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("loadbalance", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("自动选择", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("自动测速", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("故障转移", StringComparison.OrdinalIgnoreCase)
            || segment.Contains("负载均衡", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<TlsHoldProbeResult> OpenTlsTunnelHoldAsync(
        UpstreamSettings proxy,
        string targetHost,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        Socket? socket = null;
        NetworkStream? netStream = null;
        SslStream? ssl = null;
        try
        {
            socket = await LocalSocks5RelayBridge.ConnectIpv4FirstAsync(proxy.Host, proxy.Port, cts.Token).ConfigureAwait(false);
            netStream = new NetworkStream(socket, ownsSocket: false);

            byte[] leftover = Array.Empty<byte>();
            bool tunnelOk;
            if (proxy.IsHttp)
            {
                (tunnelOk, leftover) = await LocalSocks5RelayBridge.EstablishHttpConnectAsync(
                    netStream, targetHost, 443, proxy.Username, proxy.Password, cts.Token).ConfigureAwait(false);
            }
            else
            {
                tunnelOk = await LocalSocks5RelayBridge.EstablishSocks5TcpConnectAsync(
                    netStream, targetHost, 443, proxy.Username, proxy.Password, cts.Token).ConfigureAwait(false);
            }

            if (!tunnelOk)
            {
                netStream.Dispose();
                socket.Dispose();
                return new TlsHoldProbeResult(false, $"代理拒绝转发至 {targetHost}:443", null);
            }

            Stream inner = leftover.Length > 0 ? new PrefixedStream(leftover, netStream) : netStream;
            ssl = new SslStream(inner, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
            }, cts.Token).ConfigureAwait(false);

            return new TlsHoldProbeResult(true, null, new HeldTlsConnection(ssl, netStream, socket));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { ssl?.Dispose(); } catch { }
            try { netStream?.Dispose(); } catch { }
            try { socket?.Dispose(); } catch { }
            return new TlsHoldProbeResult(false, $"连接 {targetHost}:443 超时", null);
        }
        catch (Exception ex)
        {
            try { ssl?.Dispose(); } catch { }
            try { netStream?.Dispose(); } catch { }
            try { socket?.Dispose(); } catch { }
            return new TlsHoldProbeResult(false, ex.Message, null);
        }
    }

    private static PlatformExitRouteResult AttachClashHint(
        PlatformExitRouteResult raw,
        IReadOnlyDictionary<string, string> clashDomainChains,
        params string[] domainKeywords)
    {
        if (!string.IsNullOrEmpty(raw.DownstreamNodeChain) || clashDomainChains.Count == 0)
            return raw;

        foreach (var kv in clashDomainChains)
        {
            if (domainKeywords.Any(k => kv.Key.Contains(k, StringComparison.OrdinalIgnoreCase)))
                return raw with { DownstreamNodeChain = kv.Value };
        }
        return raw;
    }

    private static async Task<PlatformExitRouteResult> ProbeAntigravityExitAsync(
        UpstreamSettings dialEndpoint,
        string viaText,
        CancellationToken ct)
    {
        const string apiHost = "daily-cloudcode-pa.googleapis.com";
        var sw = Stopwatch.StartNew();
        try
        {
            // 1. 真实连接 Antigravity 核心 API 域名并完成 TLS 握手，验证 Google API 分流可达性与延迟
            var apiCheck = await SendHttpsGetOverProxyAsync(dialEndpoint, apiHost, "/?$alt=json", timeoutMs: 6500, ct).ConfigureAwait(false);
            int latencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            if (!apiCheck.TunnelAndTlsOk)
            {
                return new PlatformExitRouteResult(
                    "antigravity", "Antigravity (Google)", apiHost, false, viaText,
                    null, null, null, null, null, latencyMs,
                    apiCheck.ErrorMessage ?? "无法连通 Google API");
            }

            // 2. 同时经同一代理读取 Cloudflare trace 获取公网出口 IP 与地区（若下游对 Google 与通用海外同组则完全一致）
            var trace = await SendHttpsGetOverProxyAsync(dialEndpoint, "www.cloudflare.com", "/cdn-cgi/trace", timeoutMs: 4500, ct).ConfigureAwait(false);
            var parsed = ParseCloudflareTrace(trace.Body);

            return new PlatformExitRouteResult(
                PlatformKey: "antigravity",
                PlatformName: "Antigravity (Google)",
                TargetDomain: apiHost,
                Success: true,
                ViaProxySummary: viaText,
                ExitIp: parsed.Ip,
                CountryCode: parsed.Loc,
                CountryDisplay: FormatCountryDisplay(parsed.Loc),
                EdgeColo: parsed.Colo,
                DownstreamNodeChain: null,
                LatencyMs: latencyMs,
                StatusMessage: $"Google API 隧道畅通（HTTP {apiCheck.StatusCode}）");
        }
        catch (Exception ex)
        {
            return new PlatformExitRouteResult(
                "antigravity", "Antigravity (Google)", apiHost, false, viaText,
                null, null, null, null, null, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<PlatformExitRouteResult> ProbeCloudflareTraceExitAsync(
        string platformKey,
        string platformName,
        string host,
        UpstreamSettings dialEndpoint,
        string viaText,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var resp = await SendHttpsGetOverProxyAsync(dialEndpoint, host, "/cdn-cgi/trace", timeoutMs: 6500, ct).ConfigureAwait(false);
            int latencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            if (!resp.TunnelAndTlsOk)
            {
                return new PlatformExitRouteResult(
                    platformKey, platformName, host, false, viaText,
                    null, null, null, null, null, latencyMs,
                    resp.ErrorMessage ?? $"无法经代理连接 {host}");
            }

            var parsed = ParseCloudflareTrace(resp.Body);
            if (!string.IsNullOrEmpty(parsed.Ip))
            {
                return new PlatformExitRouteResult(
                    PlatformKey: platformKey,
                    PlatformName: platformName,
                    TargetDomain: host,
                    Success: true,
                    ViaProxySummary: viaText,
                    ExitIp: parsed.Ip,
                    CountryCode: parsed.Loc,
                    CountryDisplay: FormatCountryDisplay(parsed.Loc),
                    EdgeColo: parsed.Colo,
                    DownstreamNodeChain: null,
                    LatencyMs: latencyMs,
                    StatusMessage: string.IsNullOrEmpty(parsed.Colo)
                        ? $"{host} 出口正常"
                        : $"{host} 连通正常（边缘节点 {parsed.Colo}）");
            }

            return new PlatformExitRouteResult(
                platformKey, platformName, host, true, viaText,
                null, null, null, null, null, latencyMs,
                $"{host} TLS 隧道已建立（HTTP {resp.StatusCode}）");
        }
        catch (Exception ex)
        {
            return new PlatformExitRouteResult(
                platformKey, platformName, host, false, viaText,
                null, null, null, null, null, (int)sw.ElapsedMilliseconds, ex.Message);
        }
    }

    public static (string? Ip, string? Loc, string? Colo) ParseCloudflareTrace(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null, null);
        string? ip = null, loc = null, colo = null;
        foreach (var rawLine in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = rawLine.IndexOf('=');
            if (eq <= 0 || eq >= rawLine.Length - 1) continue;
            var k = rawLine[..eq].Trim();
            var v = rawLine[(eq + 1)..].Trim();
            if (k.Equals("ip", StringComparison.OrdinalIgnoreCase)) ip = v;
            else if (k.Equals("loc", StringComparison.OrdinalIgnoreCase)) loc = v.ToUpperInvariant();
            else if (k.Equals("colo", StringComparison.OrdinalIgnoreCase)) colo = v.ToUpperInvariant();
        }
        return (ip, loc, colo);
    }

    public static string? FormatCountryDisplay(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        return code.ToUpperInvariant() switch
        {
            "US" => "美国 (US)",
            "JP" => "日本 (JP)",
            "SG" => "新加坡 (SG)",
            "TW" => "台湾 (TW)",
            "HK" => "香港 (HK)",
            "KR" => "韩国 (KR)",
            "GB" or "UK" => "英国 (GB)",
            "DE" => "德国 (DE)",
            "NL" => "荷兰 (NL)",
            "FR" => "法国 (FR)",
            "CA" => "加拿大 (CA)",
            "AU" => "澳大利亚 (AU)",
            "CN" => "中国大陆 (CN)",
            var other => other,
        };
    }

    private sealed record HttpsProbeResponse(bool TunnelAndTlsOk, int StatusCode, string Body, string? ErrorMessage);

    private static async Task<HttpsProbeResponse> SendHttpsGetOverProxyAsync(
        UpstreamSettings proxy,
        string targetHost,
        string pathAndQuery,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        try
        {
            using var socket = await LocalSocks5RelayBridge.ConnectIpv4FirstAsync(proxy.Host, proxy.Port, cts.Token).ConfigureAwait(false);
            using var netStream = new NetworkStream(socket, ownsSocket: false);

            byte[] leftover = Array.Empty<byte>();
            bool tunnelOk;
            if (proxy.IsHttp)
            {
                (tunnelOk, leftover) = await LocalSocks5RelayBridge.EstablishHttpConnectAsync(
                    netStream, targetHost, 443, proxy.Username, proxy.Password, cts.Token).ConfigureAwait(false);
            }
            else
            {
                tunnelOk = await LocalSocks5RelayBridge.EstablishSocks5TcpConnectAsync(
                    netStream, targetHost, 443, proxy.Username, proxy.Password, cts.Token).ConfigureAwait(false);
            }

            if (!tunnelOk)
                return new HttpsProbeResponse(false, 0, "", $"代理端口 {proxy.Host}:{proxy.Port} 拒绝转发到 {targetHost}:443");

            Stream inner = leftover.Length > 0 ? new PrefixedStream(leftover, netStream) : netStream;
            await using var ssl = new SslStream(inner, leaveInnerStreamOpen: true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
            }, cts.Token).ConfigureAwait(false);

            var req = $"GET {pathAndQuery} HTTP/1.1\r\nHost: {targetHost}\r\nUser-Agent: curl/8.7.1\r\nAccept: */*\r\nConnection: close\r\n\r\n";
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(req), cts.Token).ConfigureAwait(false);

            using var ms = new MemoryStream();
            var buf = new byte[4096];
            while (ms.Length < 32768)
            {
                int n = await ssl.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }

            var rawText = Encoding.UTF8.GetString(ms.ToArray());
            int headerEnd = rawText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            string head = headerEnd >= 0 ? rawText[..headerEnd] : rawText;
            string body = headerEnd >= 0 ? rawText[(headerEnd + 4)..] : "";

            int status = 200;
            var firstLineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
            var firstLine = firstLineEnd >= 0 ? head[..firstLineEnd] : head;
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedStatus))
                status = parsedStatus;

            return new HttpsProbeResponse(true, status, body, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HttpsProbeResponse(false, 0, "", $"连接 {targetHost} 超时（请检查代理节点是否可用）");
        }
        catch (Exception ex)
        {
            return new HttpsProbeResponse(false, 0, "", ex.Message);
        }
    }

    private sealed class PrefixedStream : Stream
    {
        private readonly byte[] _prefix;
        private int _offset;
        private readonly Stream _inner;

        public PrefixedStream(byte[] prefix, Stream inner)
        {
            _prefix = prefix;
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < _prefix.Length)
            {
                int take = Math.Min(count, _prefix.Length - _offset);
                Buffer.BlockCopy(_prefix, _offset, buffer, offset, take);
                _offset += take;
                return take;
            }
            return _inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < _prefix.Length)
            {
                int take = Math.Min(buffer.Length, _prefix.Length - _offset);
                _prefix.AsMemory(_offset, take).CopyTo(buffer);
                _offset += take;
                return ValueTask.FromResult(take);
            }
            return _inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
