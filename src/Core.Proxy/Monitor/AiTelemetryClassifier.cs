using Core.Common.Tools;

namespace Core.Proxy.Monitor;

public sealed record TelemetryMatch(bool IsTelemetry, string? ShortTag, string? Description);

/// <summary>
/// AI 客户端遥测、特性开关与崩溃日志域名识别器：
/// 支持由已安装工具插件（ToolManifest.TelemetryRules）动态注入专属遥测域名，并内置 Datadog / Sentry / Segment 等通用遥测规则。
/// </summary>
public static class AiTelemetryClassifier
{
    private static volatile IReadOnlyList<ToolTelemetryRule> _pluginRules =
        ToolPluginRegistry.GetAllBuiltins().SelectMany(m => m.TelemetryRules).ToList();

    /// <summary>同步当前已安装插件的遥测域名词典。</summary>
    public static void UpdatePluginRules(IReadOnlyList<ToolManifest>? installedTools)
    {
        if (installedTools is null)
        {
            _pluginRules = ToolPluginRegistry.GetAllBuiltins().SelectMany(m => m.TelemetryRules).ToList();
            return;
        }
        _pluginRules = installedTools
            .SelectMany(m => m.TelemetryRules ?? Array.Empty<ToolTelemetryRule>())
            .ToList();
    }

    public static TelemetryMatch Classify(string? domainOrHost)
    {
        if (string.IsNullOrWhiteSpace(domainOrHost))
            return new TelemetryMatch(false, null, null);

        var d = domainOrHost.Trim().ToLowerInvariant();

        // 1. 优先匹配已安装插件声明的遥测域名词典
        var rules = _pluginRules;
        for (int i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (string.IsNullOrWhiteSpace(r.DomainPattern)) continue;
            var pat = r.DomainPattern.ToLowerInvariant();
            bool hit = r.ExactMatch
                ? d.Equals(pat, StringComparison.Ordinal) || d.EndsWith("." + pat, StringComparison.Ordinal)
                : r.PrefixMatch
                    ? d.StartsWith(pat, StringComparison.Ordinal)
                    : d.Contains(pat, StringComparison.Ordinal);
            if (hit)
                return new TelemetryMatch(true, "遥测", r.Description);
        }

        // 2. 通用第三方运行日志 / 崩溃 / 埋点遥测基础设施
        if (d.Contains("datadoghq.com", StringComparison.Ordinal)
            || d.Contains("datadoghq.eu", StringComparison.Ordinal))
            return new TelemetryMatch(true, "遥测", "Datadog 运行日志与性能遥测上报");

        if (d.Contains("sentry.io", StringComparison.Ordinal))
            return new TelemetryMatch(true, "遥测", "Sentry 客户端异常与崩溃遥测上报");

        if (d.Contains("segment.io", StringComparison.Ordinal)
            || d.Contains("segment.com", StringComparison.Ordinal)
            || d.Contains("mixpanel.com", StringComparison.Ordinal)
            || d.Contains("amplitude.com", StringComparison.Ordinal))
            return new TelemetryMatch(true, "遥测", "第三方客户端行为分析与埋点上报");

        if (d.StartsWith("telemetry.", StringComparison.Ordinal))
            return new TelemetryMatch(true, "遥测", "客户端遥测指标上报");

        return new TelemetryMatch(false, null, null);
    }
}
