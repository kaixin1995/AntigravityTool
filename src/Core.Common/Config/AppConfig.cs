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
    public int IntervalMinutes { get; set; } = 30;
    public int Concurrency { get; set; } = 5;
    public int SlideDelayMs { get; set; } = 200;
}

public class SwitchConfig
{
    // 各目标端独立记忆的当前账号 ID（对齐 AM current_{classic,ide,agy}_account_id）
    public string? CurrentClassicAccountId { get; set; }
    public string? CurrentIdeAccountId { get; set; }
    public string? CurrentAgyAccountId { get; set; }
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
    public bool ManageThroughProxy { get; set; }

    public static RuleSetConfig[] BuildDefaults() => new[] { BuiltinRules.Antigravity, BuiltinRules.BypassUpdaters };
}

/// <summary>
/// 进程代理目标客户端配置：支持 Antigravity Desktop 与 Google Antigravity CLI 独立开关及手动路径覆写。
/// 路径留空时自动扫描本机安装；若便携版/自定义目录未扫到，可手动指定 .exe 或安装目录。
/// </summary>
public class ProxyTargetsConfig
{
    public bool ProxyDesktop { get; set; } = true;
    public string? DesktopPath { get; set; }

    public bool ProxyCli { get; set; } = true;
    public string? CliPath { get; set; }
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
    public string DnsHost { get; set; } = "1.1.1.1";
    public string DnsPort { get; set; } = "53";
}

public class FilterConfig
{
    public bool Loopback { get; set; } = false;   // false = 放行回环（防死循环，对齐 netch 默认）
    public bool Intranet { get; set; } = true;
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
    /// <summary>首次加载配置时确保内置规则组存在（不覆盖用户修改）。</summary>
    public static void EnsureBuiltinRuleSets(AppConfig config)
    {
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
