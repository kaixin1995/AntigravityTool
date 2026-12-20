using System.Text.Json.Serialization;

namespace Core.Common.Tools;

/// <summary>AI 工具插件声明支持的能力位掩码。</summary>
[Flags]
public enum ToolCapabilities
{
    None = 0,
    QuickLaunch = 1 << 0,
    TransparentProxy = 1 << 1,
    ConnectionMonitor = 1 << 2,
    AccountManagement = 1 << 3,
    Enhancement = 1 << 4,
    UsageStats = 1 << 5,
}

/// <summary>插件内单个可执行客户端目标蓝图（如桌面端或 CLI）。</summary>
public sealed record ToolTargetBlueprint(
    string TargetKey,
    string ToolId,
    string DisplayName,
    string ShortName,
    string KindLabel,
    string Subtitle,
    bool IsCli,
    string BrandColor,
    string BrandSoftBg,
    string IconGeometryData,
    string PathPlaceholder,
    string FileFilter,
    bool DefaultProxyEnabled,
    string[] DesktopExePaths,
    string[] WindowsAppsSpecs,
    string[] CliCommandNames,
    string[] RunningProcessNames,
    string[] FallbackHandlePatterns,
    string? BuiltinQuickLaunchKey = null);

/// <summary>插件连接监控顶部的真实出口线路探测声明。</summary>
public sealed record ToolExitProbeBlueprint(
    string PlatformKey,
    string PlatformName,
    string ProbeHost,
    string ProbePath,
    string AccentColor,
    string[] ClashDomainKeywords,
    bool UseCloudflareTraceFallback = false,
    string[]? ConsistencyCheckHosts = null);

/// <summary>插件专属遥测域名识别规则。</summary>
public sealed record ToolTelemetryRule(
    string DomainPattern,
    string Description,
    bool ExactMatch = false,
    bool PrefixMatch = false);

/// <summary>插件进程归属匹配规则。</summary>
public sealed record ToolProcessMatcher(
    string ProcessLabel,
    string[] ExactProcessNames,
    string[] ProcessNamePrefixes,
    string[] PathContainsAny,
    string[] ExcludePathContainsAny);

/// <summary>单个 AI 工具插件的完整声明式清单（Manifest）。</summary>
public sealed record ToolManifest(
    string Id,
    string Name,
    string Subtitle,
    string Description,
    string Category,
    string AccentColor,
    string IconGeometryData,
    bool DefaultInstalled,
    bool IsCustom,
    ToolCapabilities Capabilities,
    string FamilyName,
    string[] ApiDomainSuffixes,
    IReadOnlyList<ToolTargetBlueprint> Targets,
    ToolExitProbeBlueprint? ExitProbe,
    IReadOnlyList<ToolTelemetryRule> TelemetryRules,
    IReadOnlyList<ToolProcessMatcher> ProcessMatchers)
{
    public bool HasCapability(ToolCapabilities cap) => (Capabilities & cap) == cap;
}

/// <summary>保存在 config.json 中的插件安装状态与用户自定义工具声明。</summary>
public class ToolPluginsConfig
{
    /// <summary>当前已安装并激活的工具插件 ID 列表（首次安装默认仅含 antigravity）。</summary>
    public List<string> InstalledToolIds { get; set; } = new();

    /// <summary>标记是否已经完成插件安装列表的首次初始化/旧配置迁移。</summary>
    public bool Initialized { get; set; }

    /// <summary>用户通过「工具插件中心」手动添加的自定义进程工具定义。</summary>
    public List<CustomToolPluginConfig> CustomTools { get; set; } = new();
}

/// <summary>用户自定义的轻量 AI 工具插件定义。</summary>
public class CustomToolPluginConfig
{
    public string Id { get; set; } = "custom-" + Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "自定义工具";
    public string AccentColor { get; set; } = "#38BDF8";
    public string ExecutablePath { get; set; } = "";
    public bool IsCli { get; set; }
    public string? ProbeDomain { get; set; }
    public List<string> ApiDomainSuffixes { get; set; } = new();
    public bool ProxyEnabled { get; set; } = true;
    public string? ExtraArguments { get; set; }
}

/// <summary>保存在 data/tools/&lt;tool-id&gt;/settings.json 中的单个插件隔离配置。</summary>
public class ToolPluginLocalSettings
{
    public string ToolId { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>按 TargetKey 存储各子客户端的透明代理开关与手动路径覆写。</summary>
    public Dictionary<string, ToolTargetUserConfig> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>该插件是否在快速启动侧栏显示。</summary>
    public bool ShowInQuickLaunch { get; set; } = true;
}

public class ToolTargetUserConfig
{
    public bool ProxyEnabled { get; set; }
    public string? ManualPath { get; set; }
}
