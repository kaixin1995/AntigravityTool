using System.Text.Json.Serialization;

namespace Core.Common.Config;

public class AppConfig
{
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "dark";          // dark | light
    public AutoRefreshConfig AutoRefresh { get; set; } = new();
    public SwitchConfig Switch { get; set; } = new();
    public ClientPathsConfig Paths { get; set; } = new();
    public GeneralConfig General { get; set; } = new();
    public ProxySectionConfig Proxy { get; set; } = new();
    public UserAgentConfig UserAgent { get; set; } = new();
    public QuickLaunchConfig QuickLaunch { get; set; } = new();
}

public class AutoRefreshConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 5;
    public int Concurrency { get; set; } = 5;
    public int SlideDelayMs { get; set; } = 200;
}

public class SwitchConfig
{
    // 各目标端独立记忆的当前账号 ID（对齐 AM current_{classic,ide,agy}_account_id）
    public string? CurrentClassicAccountId { get; set; }
    public string? CurrentIdeAccountId { get; set; }
    public string? CurrentAgyAccountId { get; set; }

    /// <summary>桌面端/IDE 运行中优先尝试无感热切号；当热切未命中子进程或超时未拉起时，是否自动重启目标客户端兜底。</summary>
    public bool AutoRestartOnHotSwitchFail { get; set; } = true;
}

public class ClientPathsConfig
{
    public string? IdeExecutable { get; set; }
    public string? CliExecutable { get; set; }
    public string? ClassicExecutable { get; set; }
}

public class GeneralConfig
{
    public bool AutoStart { get; set; }
    public bool QuietStart { get; set; }
    public bool AutoStartProxy { get; set; }

    /// <summary>运行日志、代理流量明细、额度观测样本与用量明细的保留天数（默认 30 天，支持 1 ~ 365 自定义）。</summary>
    public int DataRetentionDays { get; set; } = 30;

    public int EffectiveDataRetentionDays => Math.Clamp(DataRetentionDays <= 0 ? 30 : DataRetentionDays, 1, 365);
}

public class ProxySectionConfig
{
    public bool Enabled { get; set; }
    public UpstreamProxyConfig Upstream { get; set; } = new();
    public DnsConfig Dns { get; set; } = new();
    public FilterConfig Filters { get; set; } = new();
    public ProxyTargetsConfig Targets { get; set; } = new();
    public string ActiveRuleSetId { get; set; } = "builtin-antigravity";
    public List<RuleSetConfig> RuleSets { get; set; } = new();

    /// <summary>
    /// 本程序自身（OAuth 登录、Token 刷新、配额拉取）的出站代理模式（完全可选，非强制）：
    /// "system"（默认，自动跟随系统代理，无系统代理时直连）| "upstream"（经由上方配置的上游 SOCKS5 代理）| "direct"（强制直连，忽略系统与上游代理）。
    /// </summary>
    public string? SelfProxyMode { get; set; }

    /// <summary>兼容旧版配置字段；与 SelfProxyMode == "upstream" 保持双向同步。</summary>
    public bool ManageThroughProxy { get; set; }

    /// <summary>默认本地混合中转桥监听端口（避开常见代理端口与 49152~65535 动态端口池，冲突时自动回退空闲端口）。</summary>
    public const int DefaultLocalRelayPort = 27890;

    /// <summary>进程代理运行期间是否启用健康监测与断线自动重连（默认开启）。</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>从本软件启动受控 AI 客户端时，强制注入进程级代理环境指向本地混合监控桥（覆盖系统代理，防止旁路偷连）。</summary>
    public bool ForceHijackAppProxy { get; set; } = true;

    /// <summary>
    /// 本地混合中转桥期望固定监听端口（默认 27890；端口被占用或受系统保留时自动回退随机空闲端口）。
    /// 保持端口稳定可避免看门狗重连、规则热重载或重启管理器后，已启动的强接管 AI 客户端断网。
    /// </summary>
    public int LocalRelayPort { get; set; } = DefaultLocalRelayPort;

    [JsonIgnore]
    public int EffectiveLocalRelayPort => LocalRelayPort is > 0 and <= 65535 ? LocalRelayPort : DefaultLocalRelayPort;

    [JsonIgnore]
    public string EffectiveSelfProxyMode => SelfProxyModes.Normalize(SelfProxyMode, ManageThroughProxy);

    public void SetSelfProxyMode(string? mode)
    {
        var normalized = SelfProxyModes.Normalize(mode, ManageThroughProxy);
        SelfProxyMode = normalized;
        ManageThroughProxy = normalized == SelfProxyModes.Upstream;
    }

    public static RuleSetConfig[] BuildDefaults() => new[] { BuiltinRules.Antigravity, BuiltinRules.BypassUpdaters };
}

/// <summary>本程序自身出站代理模式常量与归一化工具。</summary>
public static class SelfProxyModes
{
    public const string System = "system";
    public const string Upstream = "upstream";
    public const string Direct = "direct";

    public static string Normalize(string? mode, bool legacyManageThroughProxy = false)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return legacyManageThroughProxy ? Upstream : System;

        return mode.Trim().ToLowerInvariant() switch
        {
            Upstream => Upstream,
            Direct => Direct,
            System => System,
            _ => legacyManageThroughProxy ? Upstream : System,
        };
    }
}

/// <summary>
/// 进程代理目标客户端配置：支持 Antigravity / Claude / Codex 共 6 个桌面端与 CLI 的独立开关及手动路径覆写。
/// 路径留空时自动扫描本机安装；若便携版/自定义目录未扫到，可手动指定 .exe 或安装目录。
/// </summary>
public class ProxyTargetsConfig
{
    public bool ProxyDesktop { get; set; } = true;
    public string? DesktopPath { get; set; }

    public bool ProxyCli { get; set; } = true;
    public string? CliPath { get; set; }

    public bool ProxyClaudeDesktop { get; set; } = false;
    public string? ClaudeDesktopPath { get; set; }

    public bool ProxyClaudeCli { get; set; } = false;
    public string? ClaudeCliPath { get; set; }

    public bool ProxyCodexDesktop { get; set; } = false;
    public string? CodexDesktopPath { get; set; }

    public bool ProxyCodexCli { get; set; } = false;
    public string? CodexCliPath { get; set; }

    public int CountEnabled()
    {
        int count = 0;
        if (ProxyDesktop) count++;
        if (ProxyCli) count++;
        if (ProxyClaudeDesktop) count++;
        if (ProxyClaudeCli) count++;
        if (ProxyCodexDesktop) count++;
        if (ProxyCodexCli) count++;
        return count;
    }

    public List<string> GetEnabledDisplayNames()
    {
        var list = new List<string>(6);
        if (ProxyDesktop) list.Add("Antigravity Desktop");
        if (ProxyCli) list.Add("agy CLI");
        if (ProxyClaudeDesktop) list.Add("Claude Desktop");
        if (ProxyClaudeCli) list.Add("Claude Code CLI");
        if (ProxyCodexDesktop) list.Add("Codex Desktop");
        if (ProxyCodexCli) list.Add("Codex CLI");
        return list;
    }
}

public class UpstreamProxyConfig
{
    public string Type { get; set; } = "socks5";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1080;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public class DnsConfig
{
    public bool DnsProxy { get; set; } = true;
    /// <summary>启用内置本地 DNS 中转桥（UDP→TCP/DoH）：彻底摆脱对上游 UDP 转发的依赖，同时兼容 HTTP 上游代理。</summary>
    public bool UseTcpRelay { get; set; } = true;
    public string DnsHost { get; set; } = "1.1.1.1";
    public string DnsPort { get; set; } = "53";
}

public class FilterConfig
{
    public bool Loopback { get; set; } = false;   // false = 放行回环（防死循环，对齐 netch 默认）
    public bool Intranet { get; set; } = false;   // false = 放行局域网（避免误拦内网路由器 DNS 与内网服务）
    public bool Parent { get; set; } = true;
    public bool Icmp { get; set; } = true;
    public int IcmpDelayMs { get; set; } = 10;
}

public class RuleSetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<string> Handle { get; set; } = new();
    public List<string> Bypass { get; set; } = new();
    public bool IsBuiltin { get; set; }
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

/// <summary>内置规则组（默认配置）。</summary>
public static class BuiltinRules
{
    public const string AntigravityId = "builtin-antigravity";
    public const string BypassUpdatersId = "builtin-bypass-updaters";

    public static RuleSetConfig Antigravity => new()
    {
        Id = AntigravityId,
        Name = "Antigravity",
        IsBuiltin = true,
        Handle = new List<string>
        {
            @"\\Antigravity\\.*",
            @"language_server(\.exe)?$",
            @"(^|\\)agy(\.exe)?$",
        },
        Bypass = new List<string>(),
    };

    public static RuleSetConfig BypassUpdaters => new()
    {
        Id = BypassUpdatersId,
        Name = "Bypass Updaters（示例：绕过更新器）",
        IsBuiltin = true,
        Handle = new List<string>(),
        Bypass = new List<string> { @"\\update|updater" },
    };
}

public class UserAgentConfig
{
    /// <summary>用户自定义 UA（null = 使用内置基线）。版本与 CL 必须成对同源。</summary>
    public string? Override { get; set; }
    public string? Saved { get; set; }
}

/// <summary>左侧边栏多品牌快速启动配置（持久化在 config.json，支持自由配置品牌小卡片与启动项数量）。</summary>
public class QuickLaunchConfig
{
    public List<QuickLaunchBrandConfig> Brands { get; set; } = new();

    /// <summary>若配置为空（首次升级或全新安装），自动填充内置的 Antigravity / Claude / Codex 三个默认品牌卡片。</summary>
    public void EnsureInitialized()
    {
        Brands ??= new List<QuickLaunchBrandConfig>();
        if (Brands.Count > 0) return;
        Brands.AddRange(BuildDefaultBrands());
    }

    public static List<QuickLaunchBrandConfig> BuildDefaultBrands() => new()
    {
        new QuickLaunchBrandConfig
        {
            Id = "antigravity",
            Name = "Antigravity",
            AccentColor = "#7C6CFF",
            Visible = true,
            IsBuiltin = true,
            Items = new List<QuickLaunchItemConfig>
            {
                new() { Id = "ag-desktop", Label = "桌面版", BuiltinTargetKey = "classic", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "ag-ide", Label = "IDE", BuiltinTargetKey = "ide", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "ag-cli", Label = "CLI", BuiltinTargetKey = "cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
            },
        },
        new QuickLaunchBrandConfig
        {
            Id = "claude",
            Name = "Claude",
            AccentColor = "#D97757",
            Visible = true,
            IsBuiltin = true,
            Items = new List<QuickLaunchItemConfig>
            {
                new() { Id = "claude-desktop", Label = "桌面版", BuiltinTargetKey = "claude-desktop", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "claude-cli", Label = "CLI", BuiltinTargetKey = "claude-cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
            },
        },
        new QuickLaunchBrandConfig
        {
            Id = "codex",
            Name = "Codex",
            AccentColor = "#10A37F",
            Visible = true,
            IsBuiltin = true,
            Items = new List<QuickLaunchItemConfig>
            {
                new() { Id = "codex-desktop", Label = "桌面版", BuiltinTargetKey = "codex-desktop", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "codex-cli", Label = "CLI", BuiltinTargetKey = "codex-cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
            },
        },
    };
}

public class QuickLaunchBrandConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新品牌";
    public string AccentColor { get; set; } = "#38BDF8";
    public bool Visible { get; set; } = true;
    public bool IsBuiltin { get; set; }
    public List<QuickLaunchItemConfig> Items { get; set; } = new();
}

public class QuickLaunchItemConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "桌面版";
    /// <summary>自定义可执行文件或脚本路径；内置项留空时自动跟随系统探测路径。</summary>
    public string? ExecutablePath { get; set; }
    public bool IsCli { get; set; }
    public bool EnableProxyGuard { get; set; } = true;
    /// <summary>是否自动把自定义项的路径合成到进程代理 Handle 拦截规则中。</summary>
    public bool AutoAddProxyRule { get; set; } = true;
    public string? ExtraArguments { get; set; }
    /// <summary>内置自动扫描绑定键（classic / ide / cli / claude-desktop / claude-cli / codex-desktop / codex-cli）。</summary>
    public string? BuiltinTargetKey { get; set; }
}

public static class ProxyDefaults
{
    /// <summary>首次加载配置时确保内置规则组与子配置节点就绪（不覆盖用户修改）。</summary>
    public static void EnsureBuiltinRuleSets(AppConfig config)
    {
        config.Proxy ??= new ProxySectionConfig();
        config.Proxy.Upstream ??= new UpstreamProxyConfig();
        config.Proxy.Dns ??= new DnsConfig();
        config.Proxy.Filters ??= new FilterConfig();
        config.Proxy.Targets ??= new ProxyTargetsConfig();
        config.Proxy.RuleSets ??= new List<RuleSetConfig>();
        config.Proxy.SetSelfProxyMode(config.Proxy.EffectiveSelfProxyMode);
        config.QuickLaunch ??= new QuickLaunchConfig();
        config.QuickLaunch.EnsureInitialized();

        foreach (var builtin in new[] { BuiltinRules.Antigravity, BuiltinRules.BypassUpdaters })
        {
            if (!config.Proxy.RuleSets.Any(r => r.Id == builtin.Id))
            {
                config.Proxy.RuleSets.Add(builtin);
            }
        }
        if (!config.Proxy.RuleSets.Any(r => r.Id == config.Proxy.ActiveRuleSetId))
            config.Proxy.ActiveRuleSetId = BuiltinRules.AntigravityId;
    }
}
