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

    /// <summary>进程代理运行期间是否启用健康监测与断线自动重连（默认开启）。</summary>
    public bool AutoReconnect { get; set; } = true;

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
