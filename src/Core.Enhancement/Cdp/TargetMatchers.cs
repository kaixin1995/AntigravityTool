using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Cdp;

/// <summary>调试接口 /json/list 返回的一个调试目标。</summary>
public sealed record TargetInfo(string Id, string Type, string Title, string Url, string WebSocketDebuggerUrl)
{
    public bool IsPage => Type == "page";
    public string Origin => UrlOrigin(Url);

    public static TargetInfo? FromJson(JsonElement target)
    {
        if (target.ValueKind != JsonValueKind.Object) return null;
        string Get(string name) => target.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        string id = Get("id");
        string url = Get("url");
        return id.Length == 0 || url.Length == 0 ? null : new TargetInfo(id, Get("type"), Get("title"), url, Get("webSocketDebuggerUrl"));
    }

    public static IReadOnlyList<TargetInfo> ListFromJson(JsonElement targets)
    {
        var result = new List<TargetInfo>();
        if (targets.ValueKind != JsonValueKind.Array) return result;
        foreach (var target in targets.EnumerateArray())
        {
            if (TargetInfo.FromJson(target) is { } info) result.Add(info);
        }
        return result;
    }

    /// <summary>URL 的 origin 部分（https://127.0.0.1:PORT 或 2.40.0+ 的 http://127.0.0.1:PORT），解析失败返回空串。</summary>
    public static string UrlOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.GetLeftPart(UriPartial.Authority) : "";
}

/// <summary>
/// 调试目标识别规则（移植上游 native-host.mjs 并适配 Antigravity 2.40.0+）：
/// 主窗口 = 回环 https/http 页面且标题像 Antigravity 主窗口，或路径是会话/管理页；Swarm = plugin://swarm--swarm_board- 的 iframe。
/// </summary>
public static class TargetMatchers
{
    private static readonly Regex HubTitlePattern = new(
        @"(?:(?:^| - |\(\d+\) )Antigravity(?:\s*(?:\([^)]+\)|\[[^\]]+\]))?|(?:\s|^)(?:\((?:SSH|WSL):\s*[^)]+\)|\[(?:SSH|WSL):\s*[^\]]+\]))$",
        RegexOptions.Compiled);

    private static readonly Regex HubPathPattern = new(
        @"^\/(?:c\/[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}|powertools|customizations|automations)(?:\/|$)",
        RegexOptions.Compiled);

    private static readonly Regex SwarmUrlPattern = new(@"^plugin:\/\/swarm--swarm_board-", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] LoopbackHosts = { "127.0.0.1", "localhost", "[::1]" };

    public static bool IsLoopbackPage(TargetInfo target)
    {
        if (!target.IsPage || !Uri.TryCreate(target.Url, UriKind.Absolute, out var url)) return false;
        return url.Scheme is "https" or "http" && LoopbackHosts.Contains(url.Host);
    }

    public static bool IsLoopbackHttpsPage(TargetInfo target)
    {
        if (!target.IsPage || !Uri.TryCreate(target.Url, UriKind.Absolute, out var url)) return false;
        return url.Scheme == "https" && LoopbackHosts.Contains(url.Host);
    }

    public static bool IsHubTarget(TargetInfo target)
    {
        if (!IsLoopbackPage(target)) return false;
        var url = new Uri(target.Url, UriKind.Absolute);
        return HubTitlePattern.IsMatch(target.Title ?? "") || HubPathPattern.IsMatch(url.AbsolutePath);
    }

    public static bool IsSwarmTarget(TargetInfo target) =>
        target.Type == "iframe" && SwarmUrlPattern.IsMatch(target.Url ?? "");
}
