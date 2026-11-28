using System.Net.Http.Headers;
using System.Text.Json;

namespace Core.Proxy.Monitor;

/// <summary>
/// 本地 Clash / Mihomo / Clash Verge 外部控制接口静默探测器（完全可选）：
/// - 若用户本机运行了 Clash 系列客户端并开启了 external-controller，自动匹配各目标域名/IP 实际走的具体节点链路（chains）；
/// - 严格遵循零打扰纪律：直连 127.0.0.1、350ms 超时、失败静默降级并冷却 30 秒，绝不抛异常或污染运行日志。
/// </summary>
public static class LocalClashInspector
{
    private static readonly object Gate = new();
    private static (string BaseUrl, string? Secret)? _cachedEndpoint;
    private static DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;
    private static readonly HttpClient DirectLoopbackClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(250),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromMilliseconds(450),
    };

    /// <summary>
    /// 尝试获取本机 Clash 当前活跃连接中的「目标域名或 IP:Port → 节点链路（如 AI专线 → 美国01）」映射。
    /// 若本机未使用 Clash 或未开启控制口，立即返回空字典。
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> TrySnapshotActiveRoutesAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (DateTimeOffset.UtcNow < _cooldownUntil)
            return result;

        var candidates = DiscoverCandidateControllers();
        foreach (var candidate in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{candidate.BaseUrl}/connections");
                if (!string.IsNullOrEmpty(candidate.Secret))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate.Secret);

                using var resp = await DirectLoopbackClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

                lock (Gate) _cachedEndpoint = candidate;

                if (!doc.RootElement.TryGetProperty("connections", out var conns) || conns.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (var item in conns.EnumerateArray())
                {
                    if (!item.TryGetProperty("chains", out var chainsEl) || chainsEl.ValueKind != JsonValueKind.Array)
                        continue;

                    var chainParts = new List<string>(4);
                    foreach (var c in chainsEl.EnumerateArray())
                    {
                        var s = c.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) chainParts.Add(s);
                    }
                    if (chainParts.Count == 0) continue;

                    // Clash chains 数组通常逆序（[最终节点, 策略组, ...]），反转为直观的「策略组 → 最终落地节点」
                    chainParts.Reverse();
                    string chainDisplay = string.Join(" → ", chainParts);

                    if (item.TryGetProperty("rule", out var ruleEl) && ruleEl.GetString() is { Length: > 0 } ruleName
                        && !string.Equals(ruleName, "Match", StringComparison.OrdinalIgnoreCase))
                    {
                        string payload = item.TryGetProperty("rulePayload", out var rp) ? rp.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(payload))
                            chainDisplay = $"{chainDisplay} [{ruleName}:{payload}]";
                    }

                    if (item.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
                    {
                        string host = meta.TryGetProperty("host", out var h) ? h.GetString() ?? "" : "";
                        string dstIp = meta.TryGetProperty("destinationIP", out var ip) ? ip.GetString() ?? "" : "";
                        string dstPort = meta.TryGetProperty("destinationPort", out var p) ? p.ToString() : "";

                        if (!string.IsNullOrWhiteSpace(host))
                            result[host] = chainDisplay;
                        if (!string.IsNullOrWhiteSpace(dstIp) && !string.IsNullOrWhiteSpace(dstPort))
                            result[$"{dstIp}:{dstPort}"] = chainDisplay;
                    }
                }

                return result;
            }
            catch
            {
                // 静默尝试下一个候选端口
            }
        }

        lock (Gate)
        {
            _cachedEndpoint = null;
            _cooldownUntil = DateTimeOffset.UtcNow.AddSeconds(30);
        }
        return result;
    }

    private static List<(string BaseUrl, string? Secret)> DiscoverCandidateControllers()
    {
        var list = new List<(string BaseUrl, string? Secret)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? hostPort, string? secret)
        {
            if (string.IsNullOrWhiteSpace(hostPort)) return;
            var cleaned = hostPort.Trim().Trim('"', '\'');
            if (cleaned.StartsWith("0.0.0.0:", StringComparison.Ordinal))
                cleaned = "127.0.0.1:" + cleaned["0.0.0.0:".Length..];
            else if (cleaned.StartsWith(":", StringComparison.Ordinal))
                cleaned = "127.0.0.1" + cleaned;

            if (!cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && !cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = "http://" + cleaned;
            }

            // 安全边界：只访问本机回环控制口
            if (!Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) || !uri.IsLoopback)
                return;

            var baseUrl = $"{uri.Scheme}://127.0.0.1:{uri.Port}";
            var key = $"{baseUrl}|{secret}";
            if (seen.Add(key))
                list.Add((baseUrl, string.IsNullOrWhiteSpace(secret) ? null : secret));
        }

        lock (Gate)
        {
            if (_cachedEndpoint is { } cached)
                list.Add(cached);
        }

        // 从常见 Clash / Clash Verge / Mihomo / FlClash 配置文件提取 external-controller 与 secret
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var yamlPaths = new List<string>();

            if (!string.IsNullOrEmpty(appData))
            {
                yamlPaths.Add(Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev", "clash-verge.yaml"));
                yamlPaths.Add(Path.Combine(appData, "io.github.clash-verge-rev.clash-verge-rev", "config.yaml"));
                yamlPaths.Add(Path.Combine(appData, "mihomo-party", "work", "config.yaml"));
                yamlPaths.Add(Path.Combine(appData, "com.follow.clash", "config.yaml"));
            }
            if (!string.IsNullOrEmpty(home))
            {
                yamlPaths.Add(Path.Combine(home, ".config", "clash", "config.yaml"));
                yamlPaths.Add(Path.Combine(home, ".config", "mihomo", "config.yaml"));
                yamlPaths.Add(Path.Combine(home, ".config", "clash-verge", "config.yaml"));
            }

            foreach (var path in yamlPaths)
            {
                if (!File.Exists(path)) continue;
                var (ctrl, secret) = ParseClashYamlController(path);
                AddCandidate(ctrl, secret);
            }
        }
        catch { /* ignore */ }

        // 常见默认无密回环端口兜底
        AddCandidate("127.0.0.1:9097", null);
        AddCandidate("127.0.0.1:9090", null);
        return list;
    }

    internal static (string? Controller, string? Secret) ParseClashYamlController(string yamlPath)
    {
        string? ctrl = null, secret = null;
        try
        {
            foreach (var raw in File.ReadLines(yamlPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line.StartsWith("external-controller:", StringComparison.OrdinalIgnoreCase))
                    ctrl = StripYamlScalar(line["external-controller:".Length..]);
                else if (line.StartsWith("secret:", StringComparison.OrdinalIgnoreCase))
                    secret = StripYamlScalar(line["secret:".Length..]);

                if (ctrl is not null && secret is not null) break;
            }
        }
        catch { /* ignore */ }
        return (ctrl, secret);
    }

    private static string? StripYamlScalar(string raw)
    {
        var s = raw.Trim();
        int commentIdx = s.IndexOf(" #", StringComparison.Ordinal);
        if (commentIdx >= 0) s = s[..commentIdx].Trim();
        s = s.Trim('"', '\'').Trim();
        return s.Length == 0 ? null : s;
    }
}
