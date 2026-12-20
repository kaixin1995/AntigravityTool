using Core.Common.Config;

namespace Core.Common.Tools;

/// <summary>
/// 内置多 AI 工具插件注册表：
/// - 默认仅安装 Antigravity 核心插件；
/// - 其余主流 AI 工具（Claude Code / Codex / Cursor / Windsurf / Gemini CLI / Trae / Kiro / ChatGPT / Devin / OpenCode / Aider）
///   全部作为可选内置插件，由用户在「工具插件中心」按需一键添加与卸载；
/// - 代理规则编排、连接监控、出口探测与侧栏快速启动均以本注册表为唯一真理源。
/// </summary>
public static class ToolPluginRegistry
{
    public const string AntigravityId = "antigravity";
    public const string ClaudeCodeId = "claude-code";
    public const string CodexId = "codex";
    public const string CursorId = "cursor";
    public const string WindsurfId = "windsurf";
    public const string GeminiCliId = "gemini-cli";
    public const string TraeId = "trae";
    public const string KiroId = "kiro";
    public const string ChatGptId = "chatgpt";
    public const string DevinId = "devin";
    public const string OpenCodeId = "opencode";
    public const string AiderId = "aider";

    private const string IconSparkle = "M12,2 L14.8,9.2 L22,12 L14.8,14.8 L12,22 L9.2,14.8 L2,12 L9.2,9.2 Z";
    private const string IconTerminal = "M4,17 L10,11 L4,5 M12,19 H20";
    private const string IconClaude = "M12,2 V22 M3.34,7 L20.66,17 M20.66,7 L3.34,17 M7,3.34 L17,20.66 M17,3.34 L7,20.66";
    private const string IconClaudeCli = "M4,16 L9,11 L4,6 M14,6 V18 M10.5,9.5 L17.5,14.5 M17.5,9.5 L10.5,14.5";
    private const string IconHex = "M12,2.5 L20,7 V17 L12,21.5 L4,17 V7 Z M9,9.5 L15,9.5 M9,14.5 L15,14.5 M12,9.5 V14.5";
    private const string IconCodexCli = "M4,7 L9,12 L4,17 M12,17 H20 M14,7 L18,11 L14,15";
    private const string IconApp = "M4,6 A2,2 0 0,1 6,4 H18 A2,2 0 0,1 20,6 V18 A2,2 0 0,1 18,20 H6 A2,2 0 0,1 4,18 Z M8,9 H16 M8,13 H13";

    private static readonly IReadOnlyList<ToolManifest> Builtins = BuildBuiltinCatalog();

    public static IReadOnlyList<ToolManifest> GetAllBuiltins() => Builtins;

    public static IReadOnlyList<string> DefaultInstalledIds { get; } = new[]
    {
        AntigravityId,
    };

    public static ToolManifest? FindBuiltin(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        return Builtins.FirstOrDefault(m => string.Equals(m.Id, toolId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<ToolManifest> GetAllAvailableManifests(AppConfig? config)
    {
        var list = new List<ToolManifest>(Builtins);
        if (config?.Plugins?.CustomTools is { Count: > 0 } customs)
        {
            foreach (var c in customs)
                list.Add(BuildCustomManifest(c));
        }
        return list;
    }

    public static bool IsInstalled(AppConfig? config, string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return false;
        if (config?.Plugins is not { Initialized: true })
        {
            var builtin = FindBuiltin(toolId);
            return builtin?.DefaultInstalled == true;
        }
        return config.Plugins.InstalledToolIds.Any(id => string.Equals(id, toolId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<ToolManifest> GetInstalledManifests(AppConfig? config)
    {
        var all = GetAllAvailableManifests(config);
        var installedIds = config?.Plugins is { Initialized: true }
            ? config.Plugins.InstalledToolIds
            : DefaultInstalledIds.ToList();

        var set = new HashSet<string>(installedIds, StringComparer.OrdinalIgnoreCase);
        var result = new List<ToolManifest>();
        // 保持已安装顺序
        foreach (var id in installedIds)
        {
            var matched = all.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !result.Any(r => string.Equals(r.Id, matched.Id, StringComparison.OrdinalIgnoreCase)))
                result.Add(matched);
        }
        // 容错：若有自定义工具在 CustomTools 中但列表未包含，不强制展示，除非在 InstalledToolIds
        _ = set;
        return result;
    }

    public static ToolManifest BuildCustomManifest(CustomToolPluginConfig custom)
    {
        var id = string.IsNullOrWhiteSpace(custom.Id) ? "custom-tool" : custom.Id.Trim();
        var name = string.IsNullOrWhiteSpace(custom.Name) ? "自定义工具" : custom.Name.Trim();
        var accent = string.IsNullOrWhiteSpace(custom.AccentColor) ? "#38BDF8" : custom.AccentColor.Trim();
        var softBg = accent.StartsWith('#') && accent.Length == 7 ? "#22" + accent[1..] : "#2238BDF8";
        var exeStem = string.IsNullOrWhiteSpace(custom.ExecutablePath)
            ? ""
            : Path.GetFileNameWithoutExtension(custom.ExecutablePath.Trim().Trim('"'));

        var target = new ToolTargetBlueprint(
            TargetKey: $"{id}-main",
            ToolId: id,
            DisplayName: name,
            ShortName: name,
            KindLabel: custom.IsCli ? "CLI" : "桌面端",
            Subtitle: string.IsNullOrWhiteSpace(custom.ExecutablePath) ? "用户自定义程序" : custom.ExecutablePath,
            IsCli: custom.IsCli,
            BrandColor: accent,
            BrandSoftBg: softBg,
            IconGeometryData: custom.IsCli ? IconTerminal : IconApp,
            PathPlaceholder: "指定可执行文件 (.exe)",
            FileFilter: "可执行文件 (*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
            DefaultProxyEnabled: custom.ProxyEnabled,
            DesktopExePaths: string.IsNullOrWhiteSpace(custom.ExecutablePath) ? Array.Empty<string>() : new[] { custom.ExecutablePath },
            WindowsAppsSpecs: Array.Empty<string>(),
            CliCommandNames: Array.Empty<string>(),
            RunningProcessNames: string.IsNullOrWhiteSpace(exeStem) ? Array.Empty<string>() : new[] { exeStem },
            FallbackHandlePatterns: Array.Empty<string>());

        ToolExitProbeBlueprint? probe = null;
        if (!string.IsNullOrWhiteSpace(custom.ProbeDomain))
        {
            var host = custom.ProbeDomain.Trim().Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                .Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');
            int slash = host.IndexOf('/');
            if (slash > 0) host = host[..slash];
            if (!string.IsNullOrWhiteSpace(host))
            {
                probe = new ToolExitProbeBlueprint(
                    PlatformKey: id,
                    PlatformName: name,
                    ProbeHost: host,
                    ProbePath: "/",
                    AccentColor: accent,
                    ClashDomainKeywords: new[] { host },
                    UseCloudflareTraceFallback: true);
            }
        }

        var procMatchers = string.IsNullOrWhiteSpace(exeStem)
            ? Array.Empty<ToolProcessMatcher>()
            : new[]
            {
                new ToolProcessMatcher(
                    ProcessLabel: name,
                    ExactProcessNames: new[] { exeStem },
                    ProcessNamePrefixes: Array.Empty<string>(),
                    PathContainsAny: Array.Empty<string>(),
                    ExcludePathContainsAny: Array.Empty<string>())
            };

        return new ToolManifest(
            Id: id,
            Name: name,
            Subtitle: custom.IsCli ? "自定义 CLI 工具" : "自定义桌面应用",
            Description: $"用户手动添加的自定义进程工具（{(string.IsNullOrWhiteSpace(custom.ExecutablePath) ? "未配置路径" : custom.ExecutablePath)}）。",
            Category: "自定义",
            AccentColor: accent,
            IconGeometryData: custom.IsCli ? IconTerminal : IconApp,
            DefaultInstalled: false,
            IsCustom: true,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: name,
            ApiDomainSuffixes: custom.ApiDomainSuffixes?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? Array.Empty<string>(),
            Targets: new[] { target },
            ExitProbe: probe,
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: procMatchers);
    }

    private static IReadOnlyList<ToolManifest> BuildBuiltinCatalog() => new[]
    {
        // ==================== 1. Antigravity（默认已安装） ====================
        new ToolManifest(
            Id: AntigravityId,
            Name: "Antigravity",
            Subtitle: "Google Antigravity Desktop / IDE / agy CLI",
            Description: "完整支持多账号 5H & 周配额监控、一键全端切号、netfilter2 透明代理、连接监控、CDP 界面全量汉化与实时 tok/s 增强、本地用量与费用统计。",
            Category: "核心默认",
            AccentColor: "#7C6CFF",
            IconGeometryData: IconSparkle,
            DefaultInstalled: true,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement
                          | ToolCapabilities.Enhancement
                          | ToolCapabilities.UsageStats,
            FamilyName: "Antigravity",
            ApiDomainSuffixes: new[] { "googleapis.com", "google.com", "gstatic.com", "gvt1.com", ".goog" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "antigravity-desktop",
                    ToolId: AntigravityId,
                    DisplayName: "Antigravity Desktop",
                    ShortName: "Antigravity",
                    KindLabel: "桌面端",
                    Subtitle: "桌面版 / IDE 与 language_server 子进程",
                    IsCli: false,
                    BrandColor: "#6355E8",
                    BrandSoftBg: "#206355E8",
                    IconGeometryData: IconSparkle,
                    PathPlaceholder: "留空自动扫描；可手动浏览 Antigravity.exe 或安装目录",
                    FileFilter: "Antigravity 主程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[]
                    {
                        @"%LOCALAPPDATA%\Programs\Antigravity\Antigravity.exe",
                        @"%LOCALAPPDATA%\Programs\Antigravity Desktop\Antigravity Desktop.exe",
                        @"%LOCALAPPDATA%\Programs\Antigravity IDE\Antigravity IDE.exe",
                    },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Antigravity", "Antigravity IDE", "Antigravity Desktop" },
                    FallbackHandlePatterns: new[]
                    {
                        @"\\[Aa]ntigravity([\s._-]*([Ii][Dd][Ee]|[Dd]esktop))?\\",
                        @"(^|\\)[Aa]ntigravity([\s._-]*([Ii][Dd][Ee]|[Dd]esktop|[Cc]lassic))?(\.[Ee][Xx][Ee])?$",
                        @"[Ll]anguage_server[^\\]*(\.[Ee][Xx][Ee])?$",
                    },
                    BuiltinQuickLaunchKey: "classic"),
                new ToolTargetBlueprint(
                    TargetKey: "antigravity-cli",
                    ToolId: AntigravityId,
                    DisplayName: "Antigravity CLI",
                    ShortName: "agy CLI",
                    KindLabel: "CLI",
                    Subtitle: "命令行工具（agy.exe / antigravity-cli）",
                    IsCli: true,
                    BrandColor: "#0EA5E9",
                    BrandSoftBg: "#200EA5E9",
                    IconGeometryData: IconTerminal,
                    PathPlaceholder: "留空自动扫描 agy.exe；可手动指定路径",
                    FileFilter: "Google Antigravity CLI (agy.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "agy.exe", "antigravity-cli.exe", "agy.cmd" },
                    RunningProcessNames: new[] { "agy", "antigravity-cli" },
                    FallbackHandlePatterns: new[]
                    {
                        @"(^|\\)([Aa][Gg][Yy]|[Aa]ntigravity[-_]?[Cc][Ll][Ii])(\.[Ee][Xx][Ee])?$",
                    },
                    BuiltinQuickLaunchKey: "cli"),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "antigravity",
                PlatformName: "Antigravity (Google)",
                ProbeHost: "daily-cloudcode-pa.googleapis.com",
                ProbePath: "/?$alt=json",
                AccentColor: "#7C6CFF",
                ClashDomainKeywords: new[] { "googleapis.com", "google.com" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: new[]
            {
                new ToolTelemetryRule("play.googleapis.com", "Google / Antigravity 客户端日志与特性开关遥测", ExactMatch: true),
                new ToolTelemetryRule("telemetry.googleapis.com", "Google / Antigravity 客户端日志与特性开关遥测"),
                new ToolTelemetryRule("firebaselogging", "Google / Antigravity 客户端日志与特性开关遥测"),
                new ToolTelemetryRule("crashlytics", "Google / Antigravity 客户端日志与特性开关遥测"),
                new ToolTelemetryRule("clientmetrics", "Google / Antigravity 客户端日志与特性开关遥测"),
                new ToolTelemetryRule("antigravity-unleash.goog", "Google / Antigravity 客户端日志与特性开关遥测"),
            },
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Antigravity Desktop", new[] { "Antigravity", "Antigravity Desktop" }, Array.Empty<string>(), Array.Empty<string>(), new[] { "AntigravityManager" }),
                new ToolProcessMatcher("Antigravity IDE", new[] { "Antigravity IDE", "antigravity-ide" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
                new ToolProcessMatcher("agy CLI", new[] { "agy", "antigravity-cli" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
                new ToolProcessMatcher("language_server", Array.Empty<string>(), new[] { "language_server" }, Array.Empty<string>(), new[] { "\\Devin\\", "\\Windsurf\\", "\\Codeium\\" }),
            }),

        // ==================== 2. Claude Code（可选插件） ====================
        new ToolManifest(
            Id: ClaudeCodeId,
            Name: "Claude Code",
            Subtitle: "Claude Code CLI & Claude Desktop",
            Description: "按需添加：支持透明进程代理、Anthropic 出口与遥测连接监控、官方订阅与第三方 API Provider 一键切换，以及基于原生 statusLine 的 5H/周余量进度条与实时 tok/s 增强。",
            Category: "AI 编程助手",
            AccentColor: "#D97757",
            IconGeometryData: IconClaude,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement
                          | ToolCapabilities.Enhancement
                          | ToolCapabilities.UsageStats,
            FamilyName: "Claude",
            ApiDomainSuffixes: new[] { "anthropic.com", "claude.ai", "claude.com", "claudeusercontent.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "claude-desktop",
                    ToolId: ClaudeCodeId,
                    DisplayName: "Claude Desktop",
                    ShortName: "Claude",
                    KindLabel: "桌面端",
                    Subtitle: "Anthropic 桌面客户端（Squirrel / MSIX 及其子进程）",
                    IsCli: false,
                    BrandColor: "#D97757",
                    BrandSoftBg: "#22D97757",
                    IconGeometryData: IconClaude,
                    PathPlaceholder: "留空自动扫描 AnthropicClaude / WindowsApps；可手动指定",
                    FileFilter: "Claude Desktop (claude.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\AnthropicClaude\claude.exe" },
                    WindowsAppsSpecs: new[] { "Claude_|claude.exe" },
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "claude" },
                    FallbackHandlePatterns: new[]
                    {
                        @"\\[Aa]nthropic[Cc]laude\\",
                        @"\\[Ww]indows[Aa]pps\\([Aa]nthropic\.)?[Cc]laude_[^\\]*\\",
                        @"\\[Cc]laude([\s._-]*[Dd]esktop)\\",
                        @"\\[Aa]pp[Dd]ata\\([Rr]oaming|[Ll]ocal)\\[Cc]laude\\",
                        @"\\([Pp]rogram\s*[Ff]iles(\s*\(x86\))?|[Pp]rograms)\\[Cc]laude\\",
                    },
                    BuiltinQuickLaunchKey: "claude-desktop"),
                new ToolTargetBlueprint(
                    TargetKey: "claude-cli",
                    ToolId: ClaudeCodeId,
                    DisplayName: "Claude Code CLI",
                    ShortName: "Claude CLI",
                    KindLabel: "CLI",
                    Subtitle: "原生 claude.exe 二进制（智能规避误拦全局 node.exe）",
                    IsCli: true,
                    BrandColor: "#E06D44",
                    BrandSoftBg: "#22E06D44",
                    IconGeometryData: IconClaudeCli,
                    PathPlaceholder: "留空自动扫描 ~/.local/bin/claude.exe；支持手动指定",
                    FileFilter: "Claude Code CLI (claude.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "claude.exe", "claude-code.exe", "claude.cmd" },
                    RunningProcessNames: new[] { "claude", "claude-code" },
                    FallbackHandlePatterns: new[]
                    {
                        @"(\\.local\\share\\[Cc]laude|\\.[Cc]laude|\\[Cc]laude[-_][Cc]ode|\\scoop\\apps\\claude-code[^\\]*)\\",
                        @"(\\.local\\bin|\\scoop\\shims)\\[Cc]laude(\.[Ee][Xx][Ee])?$",
                        @"(^|\\)[Cc]laude[-_][Cc]ode(\.[Ee][Xx][Ee])?$",
                    },
                    BuiltinQuickLaunchKey: "claude-cli"),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "claude",
                PlatformName: "Claude (Anthropic)",
                ProbeHost: "claude.ai",
                ProbePath: "/cdn-cgi/trace",
                AccentColor: "#D97757",
                ClashDomainKeywords: new[] { "claude.ai", "anthropic.com", "statsig.anthropic.com", "statsigapi.net", "featuregates.org", "datadoghq.com" },
                UseCloudflareTraceFallback: false,
                ConsistencyCheckHosts: new[] { "api.anthropic.com", "statsig.anthropic.com" }),
            TelemetryRules: new[]
            {
                new ToolTelemetryRule("statsig.anthropic.com", "Statsig 特性开关与客户端环境指纹上报"),
                new ToolTelemetryRule("statsigapi.net", "Statsig 特性开关与客户端环境指纹上报"),
                new ToolTelemetryRule("featuregates.org", "Statsig 特性开关与客户端环境指纹上报"),
            },
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Claude Desktop", new[] { "claude", "Update" }, Array.Empty<string>(), new[] { "AnthropicClaude", "WindowsApps\\Claude_", "WindowsApps\\Anthropic.Claude_", "\\AppData\\Roaming\\Claude\\", "\\AppData\\Local\\Claude\\", "\\Programs\\Claude\\", "\\Program Files\\Claude\\" }, new[] { "\\claude-code\\" }),
                new ToolProcessMatcher("Claude Code CLI", new[] { "claude", "claude-code" }, Array.Empty<string>(), Array.Empty<string>(), new[] { "AnthropicClaude", "WindowsApps\\Claude_", "WindowsApps\\Anthropic.Claude_" }),
                new ToolProcessMatcher("Claude Code CLI", Array.Empty<string>(), new[] { "0.", "1.", "2.", "3.", "4.", "5.", "6.", "7.", "8.", "9." }, new[] { "\\.local\\share\\claude\\", "\\.claude\\", "\\claude-code\\" }, Array.Empty<string>()),
                new ToolProcessMatcher("Claude Runtime", new[] { "node", "bun", "uv", "rg" }, Array.Empty<string>(), new[] { "AnthropicClaude", "\\Claude\\", "\\.claude\\", "\\.local\\share\\claude\\", "\\claude-code\\" }, Array.Empty<string>()),
            }),

        // ==================== 3. Codex（可选插件） ====================
        new ToolManifest(
            Id: CodexId,
            Name: "Codex",
            Subtitle: "OpenAI Codex Desktop & CLI",
            Description: "按需添加：自动扫描 OpenAI Codex 桌面端（MSIX）与 Rust 原生 CLI，支持官方 OAuth 多账号切号、CPA JSON 导入导出、设备指纹与专属代理隔离、透明进程代理及 OpenAI 出口监控。",
            Category: "AI 编程助手",
            AccentColor: "#10A37F",
            IconGeometryData: IconHex,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement,
            FamilyName: "Codex",
            ApiDomainSuffixes: new[] { "openai.com", "chatgpt.com", "oaistatic.com", "oaiusercontent.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "codex-desktop",
                    ToolId: CodexId,
                    DisplayName: "Codex Desktop",
                    ShortName: "Codex",
                    KindLabel: "桌面端",
                    Subtitle: "OpenAI Codex 桌面应用（Microsoft Store / 独立安装）",
                    IsCli: false,
                    BrandColor: "#10A37F",
                    BrandSoftBg: "#2210A37F",
                    IconGeometryData: IconHex,
                    PathPlaceholder: "留空自动扫描 OpenAI.Codex；可手动指定 Codex.exe",
                    FileFilter: "Codex Desktop (Codex.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: new[] { "OpenAI.Codex|Codex.exe" },
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Codex" },
                    FallbackHandlePatterns: new[]
                    {
                        @"\\[Ww]indows[Aa]pps\\[Oo]pen[Aa][Ii]\.[Cc]odex[^\\]*\\",
                        @"\\([Oo]pen[Aa][Ii][\s._-]*[Cc]odex|[Cc]odex[\s._-]*[Dd]esktop)\\",
                    },
                    BuiltinQuickLaunchKey: "codex-desktop"),
                new ToolTargetBlueprint(
                    TargetKey: "codex-cli",
                    ToolId: CodexId,
                    DisplayName: "Codex CLI",
                    ShortName: "Codex CLI",
                    KindLabel: "CLI",
                    Subtitle: "Rust 原生 codex.exe（自动深挖 npm @openai/codex 原生二进制）",
                    IsCli: true,
                    BrandColor: "#14B8A6",
                    BrandSoftBg: "#2214B8A6",
                    IconGeometryData: IconCodexCli,
                    PathPlaceholder: "留空自动扫描 codex.exe；支持手动指定路径",
                    FileFilter: "Codex CLI (codex.exe;*.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "codex.exe", "codex.cmd" },
                    RunningProcessNames: new[] { "codex" },
                    FallbackHandlePatterns: new[]
                    {
                        @"(\\.local\\bin|\\.cargo\\bin|\\.codex\\bin|@openai\\codex\\vendor\\[^\\]+(\\[^\\]+)?|\\scoop\\(shims|apps\\codex[^\\]*))\\[Cc]odex(-[^\\]+)?(\.[Ee][Xx][Ee])?$",
                        @"(^|\\)[Cc]odex-[^\\]+(\.[Ee][Xx][Ee])?$",
                    },
                    BuiltinQuickLaunchKey: "codex-cli"),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "codex",
                PlatformName: "Codex (OpenAI)",
                ProbeHost: "chatgpt.com",
                ProbePath: "/cdn-cgi/trace",
                AccentColor: "#10A37F",
                ClashDomainKeywords: new[] { "chatgpt.com", "openai.com" },
                UseCloudflareTraceFallback: false),
            TelemetryRules: new[]
            {
                new ToolTelemetryRule("ab.chatgpt.com", "Statsig 特性开关与客户端环境指纹上报"),
            },
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Codex Desktop", new[] { "Codex" }, Array.Empty<string>(), new[] { "OpenAI.Codex", "Codex Desktop" }, Array.Empty<string>()),
                new ToolProcessMatcher("Codex CLI", new[] { "codex" }, new[] { "codex-" }, Array.Empty<string>(), new[] { "OpenAI.Codex" }),
                new ToolProcessMatcher("Codex Runtime (Node)", new[] { "node" }, Array.Empty<string>(), new[] { "OpenAI.Codex" }, Array.Empty<string>()),
            }),

        // ==================== 4. Cursor（可选插件） ====================
        new ToolManifest(
            Id: CursorId,
            Name: "Cursor",
            Subtitle: "Cursor AI IDE & CLI",
            Description: "自动发现 Cursor 桌面端与命令行入口，支持 state.vscdb 无损多账号快照切号、JSON 令牌导入、机器指纹与专属代理隔离、透明进程代理与出口监控。",
            Category: "AI IDE",
            AccentColor: "#60A5FA",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement,
            FamilyName: "Cursor",
            ApiDomainSuffixes: new[] { "cursor.sh", "cursor.com", "cursorapi.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "cursor-desktop",
                    ToolId: CursorId,
                    DisplayName: "Cursor Desktop",
                    ShortName: "Cursor",
                    KindLabel: "桌面端",
                    Subtitle: "Cursor AI 编辑器主程序与后台服务",
                    IsCli: false,
                    BrandColor: "#60A5FA",
                    BrandSoftBg: "#2260A5FA",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 Cursor.exe；支持手动指定",
                    FileFilter: "Cursor (Cursor.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\cursor\Cursor.exe", @"%PROGRAMFILES%\cursor\Cursor.exe" },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Cursor" },
                    FallbackHandlePatterns: new[] { @"\\[Cc]ursor\\", @"(^|\\)[Cc]ursor(\.[Ee][Xx][Ee])?$" }),
                new ToolTargetBlueprint(
                    TargetKey: "cursor-cli",
                    ToolId: CursorId,
                    DisplayName: "Cursor CLI",
                    ShortName: "Cursor CLI",
                    KindLabel: "CLI",
                    Subtitle: "Cursor 命令行启动入口",
                    IsCli: true,
                    BrandColor: "#3B82F6",
                    BrandSoftBg: "#223B82F6",
                    IconGeometryData: IconTerminal,
                    PathPlaceholder: "留空自动扫描 PATH 中的 cursor.cmd / cursor.exe",
                    FileFilter: "Cursor CLI (cursor.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: false,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "cursor.exe", "cursor.cmd" },
                    RunningProcessNames: Array.Empty<string>(),
                    FallbackHandlePatterns: Array.Empty<string>()),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "cursor",
                PlatformName: "Cursor",
                ProbeHost: "api2.cursor.sh",
                ProbePath: "/",
                AccentColor: "#60A5FA",
                ClashDomainKeywords: new[] { "cursor.sh", "cursor.com" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Cursor", new[] { "Cursor" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        // ==================== 5. Windsurf（可选插件） ====================
        new ToolManifest(
            Id: WindsurfId,
            Name: "Windsurf",
            Subtitle: "Windsurf AI IDE & CLI",
            Description: "自动发现 Windsurf 及内置 language_server，支持 state.vscdb 多账号登录态快照切号、机器指纹隔离、透明代理、Codeium 出口探测与连接归属识别。",
            Category: "AI IDE",
            AccentColor: "#2DD4BF",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement,
            FamilyName: "Windsurf",
            ApiDomainSuffixes: new[] { "codeium.com", "windsurf.com", "exa.ai" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "windsurf-desktop",
                    ToolId: WindsurfId,
                    DisplayName: "Windsurf Desktop",
                    ShortName: "Windsurf",
                    KindLabel: "桌面端",
                    Subtitle: "Windsurf 主程序与 Codeium language_server",
                    IsCli: false,
                    BrandColor: "#2DD4BF",
                    BrandSoftBg: "#222DD4BF",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 Windsurf.exe；支持手动指定",
                    FileFilter: "Windsurf (Windsurf.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\Windsurf\Windsurf.exe", @"%PROGRAMFILES%\Windsurf\Windsurf.exe" },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Windsurf" },
                    FallbackHandlePatterns: new[] { @"\\[Ww]indsurf\\", @"\\[Cc]odeium\\" }),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "windsurf",
                PlatformName: "Windsurf (Codeium)",
                ProbeHost: "server.codeium.com",
                ProbePath: "/",
                AccentColor: "#2DD4BF",
                ClashDomainKeywords: new[] { "codeium.com", "windsurf.com" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Windsurf", new[] { "Windsurf" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
                new ToolProcessMatcher("language_server (Windsurf)", Array.Empty<string>(), new[] { "language_server" }, new[] { "\\Windsurf\\", "\\Codeium\\" }, Array.Empty<string>()),
            }),

        // ==================== 6. Gemini CLI（可选插件） ====================
        new ToolManifest(
            Id: GeminiCliId,
            Name: "Gemini CLI",
            Subtitle: "Google Gemini CLI 终端代理工具",
            Description: "自动发现本机 Gemini CLI，提供快速终端启动、透明代理规则与 Google Generative AI 出口检测。",
            Category: "AI 编程助手",
            AccentColor: "#4285F4",
            IconGeometryData: IconTerminal,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "Gemini CLI",
            ApiDomainSuffixes: new[] { "generativelanguage.googleapis.com", "cloudcode-pa.googleapis.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "gemini-cli-main",
                    ToolId: GeminiCliId,
                    DisplayName: "Gemini CLI",
                    ShortName: "Gemini CLI",
                    KindLabel: "CLI",
                    Subtitle: "Google Gemini 命令行终端",
                    IsCli: true,
                    BrandColor: "#4285F4",
                    BrandSoftBg: "#224285F4",
                    IconGeometryData: IconTerminal,
                    PathPlaceholder: "留空自动扫描 gemini.exe / gemini.cmd",
                    FileFilter: "Gemini CLI (gemini.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "gemini.exe", "gemini.cmd" },
                    RunningProcessNames: new[] { "gemini" },
                    FallbackHandlePatterns: new[] { @"(^|\\)[Gg]emini(\.[Ee][Xx][Ee])?$" }),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "gemini-cli",
                PlatformName: "Gemini CLI (Google)",
                ProbeHost: "generativelanguage.googleapis.com",
                ProbePath: "/",
                AccentColor: "#4285F4",
                ClashDomainKeywords: new[] { "generativelanguage.googleapis.com", "googleapis.com" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Gemini CLI", new[] { "gemini" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        // ==================== 7. Trae（可选插件） ====================
        new ToolManifest(
            Id: TraeId,
            Name: "Trae",
            Subtitle: "Trae / Trae CN AI IDE",
            Description: "自动扫描 Trae 国际版/国内版客户端，支持快速启动、透明进程代理与连接监控。",
            Category: "AI IDE",
            AccentColor: "#F472B6",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "Trae",
            ApiDomainSuffixes: new[] { "trae.ai", "marscode.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "trae-desktop",
                    ToolId: TraeId,
                    DisplayName: "Trae Desktop",
                    ShortName: "Trae",
                    KindLabel: "桌面端",
                    Subtitle: "Trae AI 编辑器主程序",
                    IsCli: false,
                    BrandColor: "#F472B6",
                    BrandSoftBg: "#22F472B6",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 Trae.exe",
                    FileFilter: "Trae (Trae.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\Trae\Trae.exe", @"%LOCALAPPDATA%\Programs\Trae CN\Trae CN.exe" },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Trae", "Trae CN" },
                    FallbackHandlePatterns: new[] { @"\\[Tt]rae(\s+[Cc][Nn])?\\" }),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "trae",
                PlatformName: "Trae",
                ProbeHost: "www.trae.ai",
                ProbePath: "/",
                AccentColor: "#F472B6",
                ClashDomainKeywords: new[] { "trae.ai" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Trae", new[] { "Trae", "Trae CN" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        // ==================== 8. Kiro（可选插件） ====================
        new ToolManifest(
            Id: KiroId,
            Name: "Kiro",
            Subtitle: "AWS Kiro AI IDE & CLI",
            Description: "自动发现 Kiro 客户端与 CLI，支持快速启动、透明进程代理与连接监控。",
            Category: "AI IDE",
            AccentColor: "#A78BFA",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "Kiro",
            ApiDomainSuffixes: new[] { "kiro.dev", "amazonaws.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "kiro-desktop",
                    ToolId: KiroId,
                    DisplayName: "Kiro Desktop",
                    ShortName: "Kiro",
                    KindLabel: "桌面端",
                    Subtitle: "Kiro AI IDE 客户端",
                    IsCli: false,
                    BrandColor: "#A78BFA",
                    BrandSoftBg: "#22A78BFA",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 Kiro.exe",
                    FileFilter: "Kiro (Kiro.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\Kiro\Kiro.exe" },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Kiro" },
                    FallbackHandlePatterns: new[] { @"\\[Kk]iro\\" }),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "kiro",
                PlatformName: "Kiro (AWS)",
                ProbeHost: "kiro.dev",
                ProbePath: "/",
                AccentColor: "#A78BFA",
                ClashDomainKeywords: new[] { "kiro.dev" },
                UseCloudflareTraceFallback: true),
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Kiro", new[] { "Kiro" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        // ==================== 9. ChatGPT Desktop（可选插件） ====================
        new ToolManifest(
            Id: ChatGptId,
            Name: "ChatGPT",
            Subtitle: "OpenAI ChatGPT Desktop",
            Description: "自动扫描 ChatGPT Windows 桌面端（MSIX / 独立版），提供透明代理与 OpenAI 出口监控。",
            Category: "桌面对话",
            AccentColor: "#10A37F",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "ChatGPT",
            ApiDomainSuffixes: new[] { "chatgpt.com", "openai.com", "oaistatic.com" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "chatgpt-desktop",
                    ToolId: ChatGptId,
                    DisplayName: "ChatGPT Desktop",
                    ShortName: "ChatGPT",
                    KindLabel: "桌面端",
                    Subtitle: "OpenAI 官方桌面应用",
                    IsCli: false,
                    BrandColor: "#10A37F",
                    BrandSoftBg: "#2210A37F",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 OpenAI.ChatGPT-Desktop",
                    FileFilter: "ChatGPT (ChatGPT.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\ChatGPT\ChatGPT.exe" },
                    WindowsAppsSpecs: new[] { "OpenAI.ChatGPT-Desktop|ChatGPT.exe" },
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "ChatGPT" },
                    FallbackHandlePatterns: new[] { @"\\[Cc]hat[Gg][Pp][Tt]\\", @"OpenAI\.ChatGPT-Desktop" }),
            },
            ExitProbe: new ToolExitProbeBlueprint(
                PlatformKey: "chatgpt",
                PlatformName: "ChatGPT (OpenAI)",
                ProbeHost: "chatgpt.com",
                ProbePath: "/cdn-cgi/trace",
                AccentColor: "#10A37F",
                ClashDomainKeywords: new[] { "chatgpt.com", "openai.com" },
                UseCloudflareTraceFallback: false),
            TelemetryRules: new[]
            {
                new ToolTelemetryRule("ab.chatgpt.com", "Statsig 特性开关与客户端环境指纹上报"),
            },
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("ChatGPT Desktop", new[] { "ChatGPT" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        // ==================== 10. Devin / OpenCode / Aider（可选插件） ====================
        new ToolManifest(
            Id: DevinId,
            Name: "Devin",
            Subtitle: "Devin Desktop & language_server",
            Description: "支持 Devin 桌面端自动发现、state.vscdb 无损多账号快照切号与机器指纹隔离、专属静态代理联动、透明代理与连接监控。",
            Category: "AI 编程助手",
            AccentColor: "#38BDF8",
            IconGeometryData: IconApp,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch
                          | ToolCapabilities.TransparentProxy
                          | ToolCapabilities.ConnectionMonitor
                          | ToolCapabilities.AccountManagement,
            FamilyName: "Devin",
            ApiDomainSuffixes: new[] { "devin.ai", "cognition.ai" },
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "devin-desktop",
                    ToolId: DevinId,
                    DisplayName: "Devin Desktop",
                    ShortName: "Devin",
                    KindLabel: "桌面端",
                    Subtitle: "Devin 客户端主程序",
                    IsCli: false,
                    BrandColor: "#38BDF8",
                    BrandSoftBg: "#2238BDF8",
                    IconGeometryData: IconApp,
                    PathPlaceholder: "留空自动扫描 Devin.exe",
                    FileFilter: "Devin (Devin.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: new[] { @"%LOCALAPPDATA%\Programs\Devin\Devin.exe", @"%LOCALAPPDATA%\Devin\Devin.exe" },
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: Array.Empty<string>(),
                    RunningProcessNames: new[] { "Devin" },
                    FallbackHandlePatterns: new[] { @"\\[Dd]evin\\" }),
            },
            ExitProbe: null,
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Devin", new[] { "Devin" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
                new ToolProcessMatcher("language_server (Devin)", Array.Empty<string>(), new[] { "language_server" }, new[] { "\\Devin\\" }, Array.Empty<string>()),
            }),

        new ToolManifest(
            Id: OpenCodeId,
            Name: "OpenCode",
            Subtitle: "OpenCode 终端 AI 编程工具",
            Description: "自动扫描 PATH 中的 OpenCode CLI，支持快速终端启动、透明进程代理与连接监控。",
            Category: "AI 编程助手",
            AccentColor: "#F59E0B",
            IconGeometryData: IconTerminal,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "OpenCode",
            ApiDomainSuffixes: Array.Empty<string>(),
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "opencode-cli",
                    ToolId: OpenCodeId,
                    DisplayName: "OpenCode CLI",
                    ShortName: "OpenCode",
                    KindLabel: "CLI",
                    Subtitle: "OpenCode 终端工具",
                    IsCli: true,
                    BrandColor: "#F59E0B",
                    BrandSoftBg: "#22F59E0B",
                    IconGeometryData: IconTerminal,
                    PathPlaceholder: "留空自动扫描 opencode.exe",
                    FileFilter: "OpenCode (opencode.exe;*.cmd)|*.exe;*.cmd|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "opencode.exe", "opencode.cmd" },
                    RunningProcessNames: new[] { "opencode" },
                    FallbackHandlePatterns: new[] { @"(^|\\)[Oo]pen[Cc]ode(\.[Ee][Xx][Ee])?$" }),
            },
            ExitProbe: null,
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("OpenCode", new[] { "opencode" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),

        new ToolManifest(
            Id: AiderId,
            Name: "Aider",
            Subtitle: "Aider CLI 结对编程工具",
            Description: "自动发现本机 Aider CLI，提供快速终端启动、透明代理与连接监控。",
            Category: "AI 编程助手",
            AccentColor: "#FB7185",
            IconGeometryData: IconTerminal,
            DefaultInstalled: false,
            IsCustom: false,
            Capabilities: ToolCapabilities.QuickLaunch | ToolCapabilities.TransparentProxy | ToolCapabilities.ConnectionMonitor,
            FamilyName: "Aider",
            ApiDomainSuffixes: Array.Empty<string>(),
            Targets: new[]
            {
                new ToolTargetBlueprint(
                    TargetKey: "aider-cli",
                    ToolId: AiderId,
                    DisplayName: "Aider CLI",
                    ShortName: "Aider",
                    KindLabel: "CLI",
                    Subtitle: "Aider 命令行工具",
                    IsCli: true,
                    BrandColor: "#FB7185",
                    BrandSoftBg: "#22FB7185",
                    IconGeometryData: IconTerminal,
                    PathPlaceholder: "留空自动扫描 aider.exe",
                    FileFilter: "Aider (aider.exe;*.exe)|*.exe|所有文件 (*.*)|*.*",
                    DefaultProxyEnabled: true,
                    DesktopExePaths: Array.Empty<string>(),
                    WindowsAppsSpecs: Array.Empty<string>(),
                    CliCommandNames: new[] { "aider.exe" },
                    RunningProcessNames: new[] { "aider" },
                    FallbackHandlePatterns: new[] { @"(^|\\)[Aa]ider(\.[Ee][Xx][Ee])?$" }),
            },
            ExitProbe: null,
            TelemetryRules: Array.Empty<ToolTelemetryRule>(),
            ProcessMatchers: new[]
            {
                new ToolProcessMatcher("Aider", new[] { "aider" }, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
            }),
    };
}
