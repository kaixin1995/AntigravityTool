namespace Core.Proxy.Monitor;

public sealed record TelemetryMatch(bool IsTelemetry, string? ShortTag, string? Description);

/// <summary>
/// AI 客户端遥测、特性开关与崩溃日志域名识别器：
/// 用于在「连接监控」中对后台遥测请求打上清晰标识，帮助确认遥测是否与主 API 走同一代理出口。
/// </summary>
public static class AiTelemetryClassifier
{
    public static TelemetryMatch Classify(string? domainOrHost)
    {
        if (string.IsNullOrWhiteSpace(domainOrHost))
            return new TelemetryMatch(false, null, null);

        var d = domainOrHost.Trim().ToLowerInvariant();

        // Statsig / A/B 特性开关与风控设备指纹上报（Claude & OpenAI / Codex）
        if (d.Contains("statsig.anthropic.com", StringComparison.Ordinal)
            || d.Contains("statsigapi.net", StringComparison.Ordinal)
            || d.Contains("featuregates.org", StringComparison.Ordinal)
            || d.Equals("ab.chatgpt.com", StringComparison.Ordinal)
            || d.EndsWith(".ab.chatgpt.com", StringComparison.Ordinal))
        {
            return new TelemetryMatch(true, "遥测", "Statsig 特性开关与客户端环境指纹上报");
        }

        // Datadog 运行日志遥测（Claude Code CLI / Codex / 桌面端）
        if (d.Contains("datadoghq.com", StringComparison.Ordinal)
            || d.Contains("datadoghq.eu", StringComparison.Ordinal))
        {
            return new TelemetryMatch(true, "遥测", "Datadog 运行日志与性能遥测上报");
        }

        // Sentry 异常与崩溃上报
        if (d.Contains("sentry.io", StringComparison.Ordinal))
        {
            return new TelemetryMatch(true, "遥测", "Sentry 客户端异常与崩溃遥测上报");
        }

        // Segment / Intercom / Mixpanel / Amplitude 通用客户端埋点
        if (d.Contains("segment.io", StringComparison.Ordinal)
            || d.Contains("segment.com", StringComparison.Ordinal)
            || d.Contains("mixpanel.com", StringComparison.Ordinal)
            || d.Contains("amplitude.com", StringComparison.Ordinal))
        {
            return new TelemetryMatch(true, "遥测", "第三方客户端行为分析与埋点上报");
        }

        // Google / Antigravity 遥测、日志与 Unleash 特性开关
        if (d.Equals("play.googleapis.com", StringComparison.Ordinal)
            || d.Contains("telemetry.googleapis.com", StringComparison.Ordinal)
            || d.Contains("firebaselogging", StringComparison.Ordinal)
            || d.Contains("crashlytics", StringComparison.Ordinal)
            || d.Contains("clientmetrics", StringComparison.Ordinal)
            || d.Contains("antigravity-unleash.goog", StringComparison.Ordinal)
            || d.StartsWith("telemetry.", StringComparison.Ordinal))
        {
            return new TelemetryMatch(true, "遥测", "Google / Antigravity 客户端日志与特性开关遥测");
        }

        return new TelemetryMatch(false, null, null);
    }
}
