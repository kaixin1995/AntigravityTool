using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Core.Common.Config;
using Core.Common.Logging;
using Microsoft.Win32;

namespace Core.Common.Discovery;

public enum ClientDetectionStatus
{
    NotFound,
    AutoDetected,
    ManualValid,
    ManualMissing,
}

public record ClientTargetDiscovery(
    ClientDetectionStatus Status,
    string? PrimaryPath,
    IReadOnlyList<string> DetectedPaths,
    string SourceHint,
    bool IsNpmWrapperOnly = false)
{
    public bool IsFound => Status is ClientDetectionStatus.AutoDetected or ClientDetectionStatus.ManualValid;

    public static ClientTargetDiscovery Empty(string hint = "未检测到安装")
        => new(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), hint);
}

public record ClientDiscoveryResult(
    ClientTargetDiscovery Desktop,
    ClientTargetDiscovery Cli,
    ClientTargetDiscovery? ClaudeDesktop = null,
    ClientTargetDiscovery? ClaudeCli = null,
    ClientTargetDiscovery? CodexDesktop = null,
    ClientTargetDiscovery? CodexCli = null)
{
    public ClientTargetDiscovery EffectiveClaudeDesktop => ClaudeDesktop ?? ClientTargetDiscovery.Empty("未检测到 Claude Desktop");
    public ClientTargetDiscovery EffectiveClaudeCli => ClaudeCli ?? ClientTargetDiscovery.Empty("未检测到 Claude Code CLI");
    public ClientTargetDiscovery EffectiveCodexDesktop => CodexDesktop ?? ClientTargetDiscovery.Empty("未检测到 Codex Desktop");
    public ClientTargetDiscovery EffectiveCodexCli => CodexCli ?? ClientTargetDiscovery.Empty("未检测到 Codex CLI");
}

/// <summary>单个 AI 客户端的实时运行进程遥测。</summary>
public record AiProcessTelemetry(int ProcessCount, int PrimaryPid, int HelperCount = 0)
{
    public bool IsRunning => ProcessCount > 0;
    public int TotalCount => ProcessCount + HelperCount;
}

/// <summary>6 大 AI 客户端的实时进程监控快照。</summary>
public record AiProcessMonitorSnapshot(
    AiProcessTelemetry AntigravityDesktop,
    AiProcessTelemetry AntigravityIde,
    AiProcessTelemetry AntigravityCli,
    AiProcessTelemetry ClaudeDesktop,
    AiProcessTelemetry ClaudeCli,
    AiProcessTelemetry CodexDesktop,
    AiProcessTelemetry CodexCli);

/// <summary>三端独立安装探测结果（仅当真实可执行文件存在时视为已安装，绝不把残留空数据目录误判为已安装）。</summary>
public record InstalledClientsDiscovery(
    ClientTargetDiscovery Classic,
    ClientTargetDiscovery Ide,
    ClientTargetDiscovery Cli);

/// <summary>
/// 本机客户端自动扫描服务：同时发现 Antigravity Desktop（含 Desktop / IDE / 经典版）与 Google Antigravity CLI（agy）。
/// 优先级：手动指定路径 > 运行中进程 > 常见安装目录 > Windows 注册表卸载项 > PATH 环境变量。
/// </summary>
public static partial class ClientDiscoveryService
{
    private static readonly string[] ClassicFolderNames =
    {
        "Antigravity",
        "Antigravity Desktop",
    };

    private static readonly string[] ClassicExeNames =
    {
        "Antigravity.exe",
        "Antigravity Desktop.exe",
        "antigravity.exe",
    };

    private static readonly string[] IdeFolderNames =
    {
        "Antigravity IDE",
        "antigravity-ide",
        "antigravity_ide",
        "AntigravityIDE",
    };

    private static readonly string[] IdeExeNames =
    {
        "Antigravity IDE.exe",
        "antigravity-ide.exe",
        "antigravity_ide.exe",
        "AntigravityIDE.exe",
    };

    private static readonly string[] IdeMarkers =
    {
        "antigravity ide", "antigravity-ide", "antigravity_ide", "antigravityide", "antigravity.ide",
    };

    private static readonly string[] DesktopFolderNames =
    {
        "Antigravity",
        "Antigravity Desktop",
        "Antigravity IDE",
        "antigravity-ide",
        "antigravity_ide",
        "AntigravityIDE",
    };

    private static readonly string[] DesktopExeNames =
    {
        "Antigravity.exe",
        "Antigravity Desktop.exe",
        "Antigravity IDE.exe",
        "antigravity-ide.exe",
        "antigravity_ide.exe",
        "antigravity.exe",
    };

    private static readonly string[] CliExeNames =
    {
        "agy.exe",
        "antigravity-cli.exe",
        "agy.cmd",
    };

    private static readonly string[] ManagerNameMarkers =
    {
        "antigravitymanager", "antigravity-manager", "antigravity_manager", "antigravity manager",
        "antigravitytools", "antigravity-tools", "antigravity_tools", "antigravity tools",
        "antigravitytool",
    };

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);
    private static readonly object CacheGate = new();
    private static string? _discoverCacheKey;
    private static DateTimeOffset _discoverCacheAt;
    private static ClientDiscoveryResult? _discoverCacheValue;
    private static string? _installedCacheKey;
    private static DateTimeOffset _installedCacheAt;
    private static InstalledClientsDiscovery? _installedCacheValue;

    /// <summary>清空客户端探测短时缓存（手动重新扫描或修改客户端路径时调用）。</summary>
    public static void InvalidateCache()
    {
        lock (CacheGate)
        {
            _discoverCacheKey = null;
            _discoverCacheValue = null;
            _installedCacheKey = null;
            _installedCacheValue = null;
        }
    }

    public static ClientDiscoveryResult Discover(AppConfig config, bool forceRefresh = false)
    {
        var targets = config.Proxy?.Targets ?? new ProxyTargetsConfig();
        var manualDesktop = FirstNonEmpty(
            targets.DesktopPath,
            config.Paths.IdeExecutable,
            config.Paths.ClassicExecutable);
        var manualCli = FirstNonEmpty(
            targets.CliPath,
            config.Paths.CliExecutable);
        var manualClaudeDesktop = FirstNonEmpty(targets.ClaudeDesktopPath);
        var manualClaudeCli = FirstNonEmpty(targets.ClaudeCliPath);
        var manualCodexDesktop = FirstNonEmpty(targets.CodexDesktopPath);
        var manualCodexCli = FirstNonEmpty(targets.CodexCliPath);

        var key = $"{manualDesktop}|{manualCli}|{config.Paths.IdeExecutable}|{config.Paths.ClassicExecutable}|{manualClaudeDesktop}|{manualClaudeCli}|{manualCodexDesktop}|{manualCodexCli}";

        if (!forceRefresh)
        {
            lock (CacheGate)
            {
                if (_discoverCacheValue is not null
                    && string.Equals(_discoverCacheKey, key, StringComparison.OrdinalIgnoreCase)
                    && DateTimeOffset.UtcNow - _discoverCacheAt < CacheTtl
                    && IsCachedDiscoveryStillValid(_discoverCacheValue))
                {
                    return _discoverCacheValue;
                }
            }
        }

        var desktop = DiscoverDesktop(manualDesktop, config.Paths);
        var cli = DiscoverCli(manualCli);
        var claudeDesktop = DiscoverClaudeDesktop(manualClaudeDesktop);
        var claudeCli = DiscoverClaudeCli(manualClaudeCli);
        var codexDesktop = DiscoverCodexDesktop(manualCodexDesktop);
        var codexCli = DiscoverCodexCli(manualCodexCli);
        var result = new ClientDiscoveryResult(desktop, cli, claudeDesktop, claudeCli, codexDesktop, codexCli);

        lock (CacheGate)
        {
            _discoverCacheKey = key;
            _discoverCacheAt = DateTimeOffset.UtcNow;
            _discoverCacheValue = result;
        }
        return result;
    }

    /// <summary>
    /// 分别探测 Antigravity Desktop（经典桌面版）、Antigravity IDE 与 Google Antigravity CLI 的实际安装情况。
    /// 仅当可执行文件真实存在（File.Exists）时判定为已安装，供一键全端切号与快速启动栏使用。
    /// </summary>
    public static InstalledClientsDiscovery DiscoverInstalledClients(AppConfig config, bool forceRefresh = false)
    {
        var proxyDesktop = config.Proxy?.Targets?.DesktopPath;
        var manualClassic = FirstNonEmpty(
            config.Paths.ClassicExecutable,
            !string.IsNullOrWhiteSpace(proxyDesktop) && !IsIdePath(proxyDesktop) ? proxyDesktop : null);
        var manualIde = FirstNonEmpty(
            config.Paths.IdeExecutable,
            !string.IsNullOrWhiteSpace(proxyDesktop) && IsIdePath(proxyDesktop) ? proxyDesktop : null);
        var manualCli = FirstNonEmpty(
            config.Proxy?.Targets?.CliPath,
            config.Paths.CliExecutable);
        var key = $"{manualClassic}|{manualIde}|{manualCli}";

        if (!forceRefresh)
        {
            lock (CacheGate)
            {
                if (_installedCacheValue is not null
                    && string.Equals(_installedCacheKey, key, StringComparison.OrdinalIgnoreCase)
                    && DateTimeOffset.UtcNow - _installedCacheAt < CacheTtl
                    && IsCachedInstalledStillValid(_installedCacheValue))
                {
                    return _installedCacheValue;
                }
            }
        }

        var classic = DiscoverDesktopVariant(manualClassic, wantIde: false);
        var ide = DiscoverDesktopVariant(manualIde, wantIde: true);
        var cli = DiscoverCliExecutableOnly(manualCli);
        var result = new InstalledClientsDiscovery(classic, ide, cli);

        lock (CacheGate)
        {
            _installedCacheKey = key;
            _installedCacheAt = DateTimeOffset.UtcNow;
            _installedCacheValue = result;
        }
        return result;
    }

    private static bool IsCachedDiscoveryStillValid(ClientDiscoveryResult cached)
        => IsTargetStillValid(cached.Desktop)
           && IsTargetStillValid(cached.Cli)
           && (cached.ClaudeDesktop is null || IsTargetStillValid(cached.ClaudeDesktop))
           && (cached.ClaudeCli is null || IsTargetStillValid(cached.ClaudeCli))
           && (cached.CodexDesktop is null || IsTargetStillValid(cached.CodexDesktop))
           && (cached.CodexCli is null || IsTargetStillValid(cached.CodexCli));

    private static bool IsCachedInstalledStillValid(InstalledClientsDiscovery cached)
        => IsTargetStillValid(cached.Classic) && IsTargetStillValid(cached.Ide) && IsTargetStillValid(cached.Cli);

    private static bool IsTargetStillValid(ClientTargetDiscovery t)
    {
        if (t.Status == ClientDetectionStatus.ManualMissing)
            return string.IsNullOrWhiteSpace(t.PrimaryPath) || (!File.Exists(t.PrimaryPath) && !Directory.Exists(t.PrimaryPath));
        if (t.IsFound && !string.IsNullOrWhiteSpace(t.PrimaryPath))
            return File.Exists(t.PrimaryPath) || Directory.Exists(t.PrimaryPath);
        return true;
    }

    public static bool IsIdePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var lower = path.ToLowerInvariant();
        return IdeMarkers.Any(m => lower.Contains(m));
    }

    /// <summary>路径是否指向 Antigravity 桌面版（2.0 Electron 客户端）的主程序；IDE 与 agy CLI 都不算。</summary>
    public static bool IsClassicExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsIdePath(path)) return false;
        string fileName = Path.GetFileName(path.Trim());
        return ClassicExeNames.Contains(fileName, StringComparer.OrdinalIgnoreCase);
    }

    private static ClientTargetDiscovery DiscoverDesktopVariant(string? manualPath, bool wantIde)
    {
        var exeNames = wantIde ? IdeExeNames : ClassicExeNames;
        var folderNames = wantIde ? IdeFolderNames : ClassicFolderNames;

        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, exeNames)
                .Where(File.Exists)
                .ToList();
            if (resolved.Count > 0)
            {
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    resolved[0],
                    resolved,
                    "手动指定路径");
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在");
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (IsManagerPath(p)) return;
            if (Path.GetFileName(p).StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)) return;
            if (IsIdePath(p) != wantIde) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        ScanRunningProcesses(isDesktop: true, TryAdd);

        foreach (var root in GetDesktopSearchRoots())
        {
            foreach (var folder in folderNames)
            {
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                foreach (var exe in exeNames)
                    TryAdd(Path.Combine(dir, exe));
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            var scoopApps = Path.Combine(home, "scoop", "apps");
            if (Directory.Exists(scoopApps))
            {
                try
                {
                    foreach (var appDir in Directory.EnumerateDirectories(scoopApps, "*antigravity*"))
                    {
                        var cur = Path.Combine(appDir, "current");
                        foreach (var exe in exeNames) TryAdd(Path.Combine(cur, exe));
                    }
                }
                catch { /* ignore */ }
            }
        }

        if (OperatingSystem.IsWindows())
            ScanUninstallRegistry(TryAdd);

        ScanPathEnv(exeNames, TryAdd);

        return found.Count > 0
            ? new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, "已自动扫描发现")
            : new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装");
    }

    private static ClientTargetDiscovery DiscoverCliExecutableOnly(string? manualPath)
    {
        var cli = DiscoverCli(manualPath);
        if (!cli.IsFound) return cli;
        var files = cli.DetectedPaths.Where(File.Exists).ToList();
        return files.Count > 0
            ? cli with { PrimaryPath = files[0], DetectedPaths = files }
            : new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "未安装");
    }

    public static ClientTargetDiscovery DiscoverDesktop(string? manualPath, ClientPathsConfig? clientPaths = null)
    {
        // 1. 手动路径优先（允许填 .exe 文件路径或安装目录，支持分号分隔多个路径）
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, DesktopExeNames);
            if (resolved.Count > 0)
            {
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    resolved[0],
                    resolved,
                    resolved.Count > 1 ? $"手动指定（{resolved.Count} 个路径）" : "手动指定路径");
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        // 2. 自动扫描全部 Desktop / IDE 安装位置
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (IsManagerPath(p)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        // 2a. 从已配置的客户端路径补充
        TryAdd(clientPaths?.IdeExecutable);
        TryAdd(clientPaths?.ClassicExecutable);

        // 2b. 从运行中进程识别（覆盖便携版/任意自定义盘符）
        ScanRunningProcesses(isDesktop: true, TryAdd);

        // 2c. 标准安装目录
        var roots = GetDesktopSearchRoots();
        foreach (var root in roots)
        {
            foreach (var folder in DesktopFolderNames)
            {
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                foreach (var exe in DesktopExeNames)
                    TryAdd(Path.Combine(dir, exe));
            }
        }

        // 2d. Scoop 安装
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            var scoopApps = Path.Combine(home, "scoop", "apps");
            if (Directory.Exists(scoopApps))
            {
                try
                {
                    foreach (var appDir in Directory.EnumerateDirectories(scoopApps, "*antigravity*"))
                    {
                        var cur = Path.Combine(appDir, "current");
                        foreach (var exe in DesktopExeNames) TryAdd(Path.Combine(cur, exe));
                    }
                }
                catch { /* ignore */ }
            }
        }

        // 2e. Windows 注册表卸载项
        if (OperatingSystem.IsWindows())
            ScanUninstallRegistry(TryAdd);

        // 2f. PATH 环境变量
        ScanPathEnv(DesktopExeNames, TryAdd);

        if (found.Count > 0)
        {
            var hint = found.Count == 1
                ? "已自动扫描发现"
                : $"已自动发现 {found.Count} 个安装位置";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, hint);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」手动指定（仍按进程名兜底）");
    }

    public static ClientTargetDiscovery DiscoverCli(string? manualPath)
    {
        // 1. 手动路径优先
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, CliExeNames);
            if (resolved.Count > 0)
            {
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    resolved[0],
                    resolved,
                    resolved.Count > 1 ? $"手动指定（{resolved.Count} 个路径）" : "手动指定路径");
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (IsManagerPath(p)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        // 2a. 运行中的 agy 进程
        ScanRunningProcesses(isDesktop: false, TryAdd);

        // 2b. 常见 CLI 目录（~/.local/bin, ~/.gemini/bin, ~/.gemini/antigravity-cli, %LOCALAPPDATA%, Program Files, scoop, npm）
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var cliDirs = new List<string>();
        if (!string.IsNullOrEmpty(home))
        {
            cliDirs.Add(Path.Combine(home, ".local", "bin"));
            cliDirs.Add(Path.Combine(home, ".gemini", "bin"));
            cliDirs.Add(Path.Combine(home, ".gemini", "antigravity-cli"));
            cliDirs.Add(Path.Combine(home, ".antigravity", "bin"));
            cliDirs.Add(Path.Combine(home, "scoop", "shims"));
            cliDirs.Add(Path.Combine(home, ".cargo", "bin"));
        }
        if (!string.IsNullOrEmpty(localAppData))
        {
            cliDirs.Add(Path.Combine(localAppData, "Programs", "antigravity-cli"));
            cliDirs.Add(Path.Combine(localAppData, "Programs", "Antigravity CLI"));
            cliDirs.Add(Path.Combine(localAppData, "Programs", "Google", "Antigravity"));
            cliDirs.Add(Path.Combine(localAppData, "Google", "Antigravity"));
            cliDirs.Add(Path.Combine(localAppData, "antigravity-cli"));
            cliDirs.Add(Path.Combine(localAppData, "Antigravity", "bin"));
        }
        if (!string.IsNullOrEmpty(pf))
        {
            cliDirs.Add(Path.Combine(pf, "Google", "Antigravity"));
            cliDirs.Add(Path.Combine(pf, "Google", "Antigravity CLI"));
            cliDirs.Add(Path.Combine(pf, "Antigravity CLI"));
        }
        if (!string.IsNullOrEmpty(appData))
        {
            cliDirs.Add(Path.Combine(appData, "npm"));
        }

        foreach (var dir in cliDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var exe in CliExeNames)
                TryAdd(Path.Combine(dir, exe));
        }

        // 2c. PATH 环境变量
        ScanPathEnv(CliExeNames, TryAdd);

        if (found.Count > 0)
        {
            var hint = found.Count == 1
                ? "已自动扫描发现"
                : $"已自动发现 {found.Count} 个 CLI 位置";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, hint);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」手动指定（仍按 agy 兜底）");
    }

    // ==================== Claude Desktop / Claude Code CLI / Codex Desktop / Codex CLI 扫描 ====================

    private static readonly string[] ClaudeDesktopExeNames = { "claude.exe", "Claude.exe" };
    private static readonly string[] ClaudeCliExeNames = { "claude.exe", "claude-code.exe" };
    private static readonly string[] CodexDesktopExeNames = { "Codex.exe", "codex.exe" };
    private static readonly string[] CodexCliExeNames = { "codex.exe", "codex-x86_64-pc-windows-msvc.exe", "codex-aarch64-pc-windows-msvc.exe" };

    public static bool IsClaudeDesktopPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var norm = path.Replace('/', '\\');
        if (norm.Contains("claude-code", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\.claude\local\", StringComparison.OrdinalIgnoreCase))
            return false;

        return norm.Contains(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\WindowsApps\Claude", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\WindowsApps\Anthropic.Claude", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\ClaudeDesktop\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\claude-desktop\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\AppData\Roaming\Claude\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\AppData\Local\Claude\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\Programs\Claude\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\Program Files\Claude\", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCodexDesktopPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var norm = path.Replace('/', '\\');
        if (norm.Contains(@"@openai\codex", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\.cargo\bin\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\.codex\bin\", StringComparison.OrdinalIgnoreCase))
            return false;

        return norm.Contains(@"\WindowsApps\OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\Codex Desktop\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\OpenAI Codex\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\Programs\Codex\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsScriptOrNodeWrapperPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim().Trim('"');
        var ext = Path.GetExtension(trimmed);
        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase))
            return true;

        var file = Path.GetFileName(trimmed);
        return file.Equals("node.exe", StringComparison.OrdinalIgnoreCase)
            || file.Equals("node", StringComparison.OrdinalIgnoreCase);
    }

    public static ClientTargetDiscovery DiscoverClaudeDesktop(string? manualPath)
    {
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, ClaudeDesktopExeNames);
            if (resolved.Count > 0)
            {
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    resolved[0],
                    resolved,
                    resolved.Count > 1 ? $"手动指定（{resolved.Count} 个路径）" : "手动指定路径");
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (Path.GetFileName(p).StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        void TryAddFileOrDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (File.Exists(p)) { TryAddFile(p); return; }
            if (!Directory.Exists(p)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        // 1. 运行中的 Claude Desktop 进程
        ScanRunningProcessesByPredicate(
            (name, exe) => name.Equals("claude", StringComparison.OrdinalIgnoreCase) && IsClaudeDesktopPath(exe),
            TryAddFile);

        // 2. Squirrel / 标准安装目录（%LOCALAPPDATA%\AnthropicClaude 等）
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            var anthropicDir = Path.Combine(local, "AnthropicClaude");
            if (Directory.Exists(anthropicDir))
            {
                TryAddFile(Path.Combine(anthropicDir, "claude.exe"));
                try
                {
                    foreach (var appVerDir in Directory.EnumerateDirectories(anthropicDir, "app-*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        TryAddFile(Path.Combine(appVerDir, "claude.exe"));
                }
                catch { /* ignore */ }
            }
        }

        foreach (var root in GetDesktopSearchRoots())
        {
            foreach (var folder in new[] { "AnthropicClaude", "Claude", "Claude Desktop", "claude-desktop" })
            {
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                foreach (var exe in ClaudeDesktopExeNames)
                    TryAddFile(Path.Combine(dir, exe));
            }
        }

        // 3. Windows MSIX / AppX 商店包
        if (OperatingSystem.IsWindows())
        {
            ScanAppxPackages(
                pkgName => pkgName.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase)
                           || pkgName.StartsWith("Anthropic.Claude", StringComparison.OrdinalIgnoreCase),
                new[] { @"app\Claude.exe", @"app\claude.exe", "Claude.exe", "claude.exe" },
                TryAddFileOrDir);

            ScanUninstallRegistryByKeyword(
                display => display.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                           && !display.Contains("Code", StringComparison.OrdinalIgnoreCase)
                           && !display.Contains("Antigravity", StringComparison.OrdinalIgnoreCase),
                ClaudeDesktopExeNames,
                TryAddFile);
        }

        if (found.Count > 0)
        {
            var hint = found.Count == 1 ? "已自动扫描发现" : $"已自动发现 {found.Count} 个安装位置";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, hint);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」指定 Claude.exe（仍按安装目录兜底）");
    }

    public static ClientTargetDiscovery DiscoverClaudeCli(string? manualPath)
    {
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, new[] { "claude.exe", "claude-code.exe", "claude.cmd" });
            if (resolved.Count > 0)
            {
                bool npmOnly = resolved.All(IsScriptOrNodeWrapperPath);
                var hint = npmOnly
                    ? "手动指定为 npm/脚本版（为防误拦全局 node.exe，建议换用原生 claude.exe）"
                    : (resolved.Count > 1 ? $"手动指定（{resolved.Count} 个路径）" : "手动指定路径");
                return new ClientTargetDiscovery(ClientDetectionStatus.ManualValid, resolved[0], resolved, hint, npmOnly);
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        var nativeFound = new List<string>();
        var nativeSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddNative(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (IsClaudeDesktopPath(p)) return;
            if (IsScriptOrNodeWrapperPath(p)) return;
            var canonical = CanonicalizePath(p);
            if (nativeSeen.Add(canonical)) nativeFound.Add(canonical);
        }

        // 1. 运行中的 Claude Code CLI 原生进程
        ScanRunningProcessesByPredicate(
            (name, exe) => (name.Equals("claude", StringComparison.OrdinalIgnoreCase)
                            || name.Equals("claude-code", StringComparison.OrdinalIgnoreCase))
                           && !IsClaudeDesktopPath(exe),
            TryAddNative);

        // 2. 原生安装目录
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var dirs = new List<string>();
        if (!string.IsNullOrEmpty(home))
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, ".claude", "local"));
            dirs.Add(Path.Combine(home, ".claude", "bin"));
            dirs.Add(Path.Combine(home, "scoop", "shims"));
            dirs.Add(Path.Combine(home, "scoop", "apps", "claude-code", "current"));
        }
        if (!string.IsNullOrEmpty(local))
        {
            dirs.Add(Path.Combine(local, "Programs", "claude-code"));
            dirs.Add(Path.Combine(local, "claude-code"));
        }

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var exe in ClaudeCliExeNames)
                TryAddNative(Path.Combine(dir, exe));
        }

        // 2.5 Windows 官方原生安装器版本目录（~/.local/share/claude/versions/<版本号>.exe）与 Claude Desktop 内置 claude-code
        if (!string.IsNullOrEmpty(home))
        {
            var shareVersionsDir = Path.Combine(home, ".local", "share", "claude", "versions");
            if (Directory.Exists(shareVersionsDir))
            {
                try
                {
                    foreach (var file in new DirectoryInfo(shareVersionsDir).EnumerateFiles("*.exe")
                                 .OrderByDescending(f => f.LastWriteTimeUtc))
                    {
                        TryAddNative(file.FullName);
                    }
                }
                catch { /* ignore */ }
            }
        }
        if (!string.IsNullOrEmpty(appData))
        {
            var roamingClaudeCodeDir = Path.Combine(appData, "Claude", "claude-code");
            if (Directory.Exists(roamingClaudeCodeDir))
            {
                try
                {
                    foreach (var verDir in Directory.EnumerateDirectories(roamingClaudeCodeDir)
                                 .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var exe in ClaudeCliExeNames)
                            TryAddNative(Path.Combine(verDir, exe));
                    }
                }
                catch { /* ignore */ }
            }
        }

        // 3. PATH 中的原生 exe
        ScanPathEnv(ClaudeCliExeNames, TryAddNative);

        if (nativeFound.Count > 0)
        {
            var hint = nativeFound.Count == 1 ? "已自动发现原生二进制" : $"已自动发现 {nativeFound.Count} 处原生二进制";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, nativeFound[0], nativeFound, hint);
        }

        // 4. 兜底检测是否仅安装了 npm 版 claude.cmd（仅用于状态提示，绝不拦截全局 node.exe）
        var cmdFound = new List<string>();
        var cmdSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAddCmd(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            var canonical = CanonicalizePath(p);
            if (cmdSeen.Add(canonical)) cmdFound.Add(canonical);
        }
        if (!string.IsNullOrEmpty(appData))
            TryAddCmd(Path.Combine(appData, "npm", "claude.cmd"));
        ScanPathEnv(new[] { "claude.cmd" }, TryAddCmd);

        if (cmdFound.Count > 0)
        {
            return new ClientTargetDiscovery(
                ClientDetectionStatus.AutoDetected,
                cmdFound[0],
                cmdFound,
                "检测到 npm 脚本版（为防误拦全局 node.exe，建议安装官方原生 claude.exe）",
                IsNpmWrapperOnly: true);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」指定原生 claude.exe");
    }

    public static ClientTargetDiscovery DiscoverCodexDesktop(string? manualPath)
    {
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, CodexDesktopExeNames);
            if (resolved.Count > 0)
            {
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    resolved[0],
                    resolved,
                    resolved.Count > 1 ? $"手动指定（{resolved.Count} 个路径）" : "手动指定路径");
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (Path.GetFileName(p).StartsWith("uninstall", StringComparison.OrdinalIgnoreCase)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        void TryAddFileOrDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (File.Exists(p)) { TryAddFile(p); return; }
            if (!Directory.Exists(p)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        // 1. 运行中的 Codex Desktop 进程
        ScanRunningProcessesByPredicate(
            (name, exe) => name.Contains("codex", StringComparison.OrdinalIgnoreCase) && IsCodexDesktopPath(exe),
            TryAddFile);

        // 2. 标准桌面安装目录
        foreach (var root in GetDesktopSearchRoots())
        {
            foreach (var folder in new[] { "Codex", "Codex Desktop", "OpenAI Codex", Path.Combine("OpenAI", "Codex") })
            {
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                foreach (var exe in CodexDesktopExeNames)
                    TryAddFile(Path.Combine(dir, exe));
            }
        }

        // 3. Microsoft Store MSIX 包（严格匹配 OpenAI.Codex，排除 OpenAI.CodexPrimaryRuntime 依赖包）
        if (OperatingSystem.IsWindows())
        {
            ScanAppxPackages(
                pkgName => pkgName.Equals("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
                           || pkgName.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase),
                new[] { @"app\ChatGPT.exe", @"app\Codex.exe", "Codex.exe", @"app\codex.exe", "codex.exe" },
                TryAddFileOrDir);

            ScanUninstallRegistryByKeyword(
                display => display.Contains("Codex", StringComparison.OrdinalIgnoreCase)
                           && !display.Contains("CLI", StringComparison.OrdinalIgnoreCase),
                CodexDesktopExeNames,
                TryAddFile);
        }

        if (found.Count > 0)
        {
            var hint = found.Count == 1 ? "已自动扫描发现" : $"已自动发现 {found.Count} 个安装位置";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, hint);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」指定 Codex.exe（仍按 WindowsApps 通配兜底）");
    }

    public static ClientTargetDiscovery DiscoverCodexCli(string? manualPath)
    {
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var resolved = ResolveManualPaths(manualPath, new[] { "codex.exe", "codex-x86_64-pc-windows-msvc.exe", "codex.cmd" });
            if (resolved.Count > 0)
            {
                // 若用户指定了 npm 的 codex.cmd，自动尝试解析其同级 @openai/codex 原生 exe
                var expanded = new List<string>();
                var seenExp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in resolved)
                {
                    if (IsScriptOrNodeWrapperPath(item))
                    {
                        var nativeBin = TryResolveCodexNativeFromNpmDir(Path.GetDirectoryName(item));
                        if (!string.IsNullOrEmpty(nativeBin) && seenExp.Add(nativeBin))
                        {
                            expanded.Add(nativeBin);
                            continue;
                        }
                    }
                    if (seenExp.Add(item)) expanded.Add(item);
                }

                bool npmOnly = expanded.All(IsScriptOrNodeWrapperPath);
                var hint = npmOnly
                    ? "手动指定为脚本入口（未找到原生 codex.exe 二进制）"
                    : (expanded.Count > 1 ? $"手动指定（{expanded.Count} 个路径）" : "手动指定路径");
                return new ClientTargetDiscovery(ClientDetectionStatus.ManualValid, expanded[0], expanded, hint, npmOnly);
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                manualPath.Trim(),
                Array.Empty<string>(),
                "手动指定路径不存在，请检查或重新浏览");
        }

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddNative(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var p = path.Trim().Trim('"');
            if (!File.Exists(p)) return;
            if (IsCodexDesktopPath(p)) return;
            if (IsScriptOrNodeWrapperPath(p)) return;
            var canonical = CanonicalizePath(p);
            if (seen.Add(canonical)) found.Add(canonical);
        }

        // 1. 运行中的 Codex CLI 原生进程
        ScanRunningProcessesByPredicate(
            (name, exe) => (name.Equals("codex", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("codex-", StringComparison.OrdinalIgnoreCase))
                           && !IsCodexDesktopPath(exe),
            TryAddNative);

        // 2. npm @openai/codex 内置 Rust 原生二进制 + 常见用户 CLI 目录
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        if (!string.IsNullOrEmpty(appData))
            TryAddNative(TryResolveCodexNativeFromNpmDir(Path.Combine(appData, "npm")));

        var dirs = new List<string>();
        if (!string.IsNullOrEmpty(home))
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, ".cargo", "bin"));
            dirs.Add(Path.Combine(home, ".codex", "bin"));
            dirs.Add(Path.Combine(home, "scoop", "shims"));
            dirs.Add(Path.Combine(home, "scoop", "apps", "codex", "current"));
        }
        if (!string.IsNullOrEmpty(local))
        {
            dirs.Add(Path.Combine(local, "Programs", "codex-cli"));
            dirs.Add(Path.Combine(local, "codex"));
        }

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var exe in CodexCliExeNames)
                TryAddNative(Path.Combine(dir, exe));
        }

        // 3. PATH 扫描（含从 codex.cmd 所在 npm 目录深挖原生二进制）
        ScanPathEnv(CodexCliExeNames, TryAddNative);
        ScanPathEnv(new[] { "codex.cmd" }, cmdPath =>
        {
            if (string.IsNullOrWhiteSpace(cmdPath) || !File.Exists(cmdPath)) return;
            TryAddNative(TryResolveCodexNativeFromNpmDir(Path.GetDirectoryName(cmdPath)));
        });

        if (found.Count > 0)
        {
            var hint = found.Count == 1 ? "已自动发现原生二进制" : $"已自动发现 {found.Count} 处原生二进制";
            return new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, found[0], found, hint);
        }

        return new ClientTargetDiscovery(
            ClientDetectionStatus.NotFound,
            null,
            Array.Empty<string>(),
            "未自动扫到，可点「浏览」指定 codex.exe（仍按原生名兜底）");
    }

    internal static string? TryResolveCodexNativeFromNpmDir(string? npmDir)
    {
        if (string.IsNullOrWhiteSpace(npmDir) || !Directory.Exists(npmDir)) return null;
        try
        {
            var pkgRoot = Path.Combine(npmDir, "node_modules", "@openai", "codex");
            if (!Directory.Exists(pkgRoot)) return null;

            var directCandidates = new[]
            {
                Path.Combine(pkgRoot, "vendor", "x86_64-pc-windows-msvc", "codex", "codex.exe"),
                Path.Combine(pkgRoot, "vendor", "aarch64-pc-windows-msvc", "codex", "codex.exe"),
                Path.Combine(pkgRoot, "bin", "codex.exe"),
            };
            foreach (var c in directCandidates)
            {
                if (File.Exists(c)) return CanonicalizePath(c);
            }

            var vendorDir = Path.Combine(pkgRoot, "vendor");
            if (Directory.Exists(vendorDir))
            {
                foreach (var exe in Directory.EnumerateFiles(vendorDir, "codex*.exe", SearchOption.AllDirectories))
                    return CanonicalizePath(exe);
            }

            var scopeDir = Path.Combine(npmDir, "node_modules", "@openai");
            if (Directory.Exists(scopeDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(scopeDir, "codex-win32-*"))
                {
                    foreach (var exe in Directory.EnumerateFiles(dir, "codex*.exe", SearchOption.AllDirectories))
                        return CanonicalizePath(exe);
                }
            }
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>一次遍历系统进程，实时探测 6 大 AI 客户端（含 Antigravity IDE）的运行进程数与主 PID。</summary>
    public static AiProcessMonitorSnapshot ProbeAllRunningAiProcesses()
    {
        int agDesktop = 0, agDesktopPid = 0, lsCount = 0;
        int agIde = 0, agIdePid = 0;
        int agCli = 0, agCliPid = 0;
        int claudeDesktop = 0, claudeDesktopPid = 0;
        int claudeCli = 0, claudeCliPid = 0;
        int codexDesktop = 0, codexDesktopPid = 0;
        int codexCli = 0, codexCliPid = 0;

        int selfPid = Environment.ProcessId;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; }
                    catch { continue; }

                    if (string.Equals(name, "AntigravityManager", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (name.StartsWith("language_server", StringComparison.OrdinalIgnoreCase))
                    {
                        lsCount++;
                        continue;
                    }

                    if (string.Equals(name, "agy", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "antigravity-cli", StringComparison.OrdinalIgnoreCase))
                    {
                        agCli++;
                        if (agCliPid == 0) agCliPid = p.Id;
                        continue;
                    }

                    if (name.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        if (!string.IsNullOrEmpty(exe) && IsManagerPath(exe)) continue;

                        if (name.Contains("IDE", StringComparison.OrdinalIgnoreCase) || IsIdePath(exe))
                        {
                            agIde++;
                            if (agIdePid == 0) agIdePid = p.Id;
                        }
                        else
                        {
                            agDesktop++;
                            if (agDesktopPid == 0) agDesktopPid = p.Id;
                        }
                        continue;
                    }

                    if (string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "claude-code", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        bool isDesktop = IsClaudeDesktopPath(exe)
                            || (string.IsNullOrEmpty(exe) && p.MainWindowHandle != IntPtr.Zero);
                        if (isDesktop)
                        {
                            claudeDesktop++;
                            if (claudeDesktopPid == 0) claudeDesktopPid = p.Id;
                        }
                        else
                        {
                            claudeCli++;
                            if (claudeCliPid == 0) claudeCliPid = p.Id;
                        }
                        continue;
                    }

                    if (string.Equals(name, "codex", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("codex-", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        bool isDesktop = IsCodexDesktopPath(exe)
                            || (string.IsNullOrEmpty(exe) && p.MainWindowHandle != IntPtr.Zero);
                        if (isDesktop)
                        {
                            codexDesktop++;
                            if (codexDesktopPid == 0) codexDesktopPid = p.Id;
                        }
                        else
                        {
                            codexCli++;
                            if (codexCliPid == 0) codexCliPid = p.Id;
                        }
                        continue;
                    }

                    // OpenAI.Codex MSIX 桌面端主进程实际文件名为 app\ChatGPT.exe
                    if (string.Equals(name, "ChatGPT", StringComparison.OrdinalIgnoreCase))
                    {
                        string? exe = null;
                        try { exe = p.MainModule?.FileName; } catch { }
                        if (IsCodexDesktopPath(exe))
                        {
                            codexDesktop++;
                            if (codexDesktopPid == 0) codexDesktopPid = p.Id;
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }

        return new AiProcessMonitorSnapshot(
            AntigravityDesktop: new AiProcessTelemetry(agDesktop, agDesktopPid, lsCount),
            AntigravityIde: new AiProcessTelemetry(agIde, agIdePid),
            AntigravityCli: new AiProcessTelemetry(agCli, agCliPid),
            ClaudeDesktop: new AiProcessTelemetry(claudeDesktop, claudeDesktopPid),
            ClaudeCli: new AiProcessTelemetry(claudeCli, claudeCliPid),
            CodexDesktop: new AiProcessTelemetry(codexDesktop, codexDesktopPid),
            CodexCli: new AiProcessTelemetry(codexCli, codexCliPid));
    }

    private static void ScanRunningProcessesByPredicate(Func<string, string?, bool> predicate, Action<string?> onFound)
    {
        int selfPid = Environment.ProcessId;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (!name.Contains("claude", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("codex", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string? exe = null;
                    try { exe = p.MainModule?.FileName; } catch { continue; }
                    if (predicate(name, exe))
                        onFound(exe);
                }
            }
        }
        catch { /* ignore */ }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ScanAppxPackages(
        Func<string, bool> packageNameMatcher,
        string[] candidateRelativeExes,
        Action<string?> onFound)
    {
        var packageDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryInspectRegistry(RegistryKey hive, string subPath)
        {
            try
            {
                using var root = hive.OpenSubKey(subPath);
                if (root is null) return;
                foreach (var pkgName in root.GetSubKeyNames())
                {
                    if (!packageNameMatcher(pkgName)) continue;
                    try
                    {
                        using var pkgKey = root.OpenSubKey(pkgName);
                        var folder = pkgKey?.GetValue("PackageRootFolder") as string;
                        if (!string.IsNullOrWhiteSpace(folder))
                            packageDirs.Add(folder.Trim('"'));
                    }
                    catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }
        }

        TryInspectRegistry(Registry.CurrentUser, @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        TryInspectRegistry(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications");

        foreach (var rootFolder in packageDirs)
        {
            bool foundExe = false;
            // 优先从 AppxManifest.xml 读取真实的 <Application Executable="..."/>（例如 OpenAI.Codex 主程序为 app\ChatGPT.exe）
            var manifestExe = TryResolveAppxManifestPrimaryExecutable(rootFolder);
            if (!string.IsNullOrEmpty(manifestExe) && File.Exists(manifestExe))
            {
                onFound(manifestExe);
                foundExe = true;
            }

            foreach (var rel in candidateRelativeExes)
            {
                var full = Path.Combine(rootFolder, rel);
                if (File.Exists(full))
                {
                    onFound(full);
                    foundExe = true;
                }
            }
            if (!foundExe && Directory.Exists(rootFolder))
                onFound(rootFolder);
        }
    }

    /// <summary>从 MSIX 包根目录的 AppxManifest.xml 解析主应用 Executable 绝对路径（优先 Id="App"）。</summary>
    public static string? TryResolveAppxManifestPrimaryExecutable(string? packageRootFolder)
    {
        if (string.IsNullOrWhiteSpace(packageRootFolder)) return null;
        try
        {
            var manifestPath = Path.Combine(packageRootFolder, "AppxManifest.xml");
            if (!File.Exists(manifestPath)) return null;
            var doc = System.Xml.Linq.XDocument.Load(manifestPath);
            var apps = doc.Descendants().Where(e => e.Name.LocalName == "Application").ToList();
            var primary = apps.FirstOrDefault(a => string.Equals((string?)a.Attribute("Id"), "App", StringComparison.OrdinalIgnoreCase))
                          ?? apps.FirstOrDefault(a => !string.IsNullOrWhiteSpace((string?)a.Attribute("Executable")));
            var rel = (string?)primary?.Attribute("Executable");
            if (string.IsNullOrWhiteSpace(rel)) return null;
            var full = Path.Combine(packageRootFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? full : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 解析位于 WindowsApps 下的 MSIX 应用的 AppUserModelId（格式：PackageFamilyName!ApplicationId），
    /// 供通过 explorer.exe shell:AppsFolder\{AUMID} 稳定拉起 Store / MSIX 桌面应用（如 OpenAI.Codex）。
    /// </summary>
    public static string? TryResolveMsixAppUserModelId(string? exeOrDirPath)
    {
        if (string.IsNullOrWhiteSpace(exeOrDirPath)) return null;
        var trimmed = exeOrDirPath.Trim().Trim('"');
        if (!trimmed.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            // 向上回溯找到包含 AppxManifest.xml 的包根目录
            var cur = Directory.Exists(trimmed) ? trimmed : Path.GetDirectoryName(trimmed);
            string? pkgRoot = null;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
            {
                if (File.Exists(Path.Combine(cur, "AppxManifest.xml")))
                {
                    pkgRoot = cur;
                    break;
                }
                cur = Path.GetDirectoryName(cur);
            }
            if (string.IsNullOrEmpty(pkgRoot)) return null;

            // 包目录名通常为 <PackageName>_<Version>_<Arch>_<ResourceId>_<PublisherId>，PackageFamilyName = <PackageName>_<PublisherId>
            var folderName = Path.GetFileName(pkgRoot.TrimEnd('\\', '/'));
            int firstUnderscore = folderName.IndexOf('_');
            int lastUnderscore = folderName.LastIndexOf('_');
            if (firstUnderscore <= 0 || lastUnderscore <= firstUnderscore || lastUnderscore >= folderName.Length - 1)
                return null;
            string packageFamilyName = $"{folderName[..firstUnderscore]}_{folderName[(lastUnderscore + 1)..]}";

            var doc = System.Xml.Linq.XDocument.Load(Path.Combine(pkgRoot, "AppxManifest.xml"));
            var apps = doc.Descendants().Where(e => e.Name.LocalName == "Application").ToList();
            var primary = apps.FirstOrDefault(a => string.Equals((string?)a.Attribute("Id"), "App", StringComparison.OrdinalIgnoreCase))
                          ?? apps.FirstOrDefault(a => !string.IsNullOrWhiteSpace((string?)a.Attribute("Id")));
            var appId = (string?)primary?.Attribute("Id");
            if (string.IsNullOrWhiteSpace(appId)) return null;

            return $"{packageFamilyName}!{appId}";
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ScanUninstallRegistryByKeyword(
        Func<string, bool> displayNameMatcher,
        string[] candidateExeNames,
        Action<string?> onFound)
    {
        var hives = new[] { Registry.CurrentUser, Registry.LocalMachine };
        var subKeys = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };

        foreach (var hive in hives)
        {
            foreach (var sub in subKeys)
            {
                try
                {
                    using var root = hive.OpenSubKey(sub);
                    if (root is null) continue;
                    foreach (var name in root.GetSubKeyNames())
                    {
                        try
                        {
                            using var item = root.OpenSubKey(name);
                            var display = item?.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(display) || !displayNameMatcher(display))
                                continue;

                            var icon = item?.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrWhiteSpace(icon))
                            {
                                var exePath = icon.Split(',')[0].Trim().Trim('"');
                                if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                    onFound(exePath);
                            }

                            var loc = item?.GetValue("InstallLocation") as string;
                            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc.Trim('"')))
                            {
                                var dir = loc.Trim('"');
                                foreach (var exe in candidateExeNames)
                                    onFound(Path.Combine(dir, exe));
                            }
                        }
                        catch { /* ignore */ }
                    }
                }
                catch { /* ignore */ }
            }
        }
    }

    /// <summary>解析手动路径（支持单个或多个以分号分隔的 .exe 或目录路径）。</summary>
    internal static List<string> ResolveManualPaths(string raw, string[] candidateExeNames)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var segment in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = segment.Trim('"');
            if (string.IsNullOrWhiteSpace(cleaned)) continue;

            if (File.Exists(cleaned))
            {
                var c = CanonicalizePath(cleaned);
                if (seen.Add(c)) results.Add(c);
            }
            else if (Directory.Exists(cleaned))
            {
                bool foundExe = false;
                foreach (var exe in candidateExeNames)
                {
                    var candidate = Path.Combine(cleaned, exe);
                    if (File.Exists(candidate))
                    {
                        var c = CanonicalizePath(candidate);
                        if (seen.Add(c)) results.Add(c);
                        foundExe = true;
                    }
                }
                if (!foundExe)
                {
                    // 目录存在但不含预设 exe 名（例如便携目录），保留目录本身供目录级代理
                    var c = CanonicalizePath(cleaned);
                    if (seen.Add(c)) results.Add(c);
                }
            }
        }
        return results;
    }

    /// <summary>获取与 Windows 磁盘一致的长路径与大小写（对齐 Redirector.bin 的 GetLongPathNameW）。</summary>
    public static string CanonicalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows()) return full;
        try
        {
            var sb = new StringBuilder(1024);
            uint len = GetLongPathNameW(full, sb, (uint)sb.Capacity);
            if (len > 0 && len < sb.Capacity)
                return sb.ToString();
        }
        catch { /* ignore */ }
        return full;
    }

    internal static bool IsManagerPath(string path)
    {
        var lower = path.ToLowerInvariant();
        if (ManagerNameMarkers.Any(m => lower.Contains(m))) return true;
        var stem = Path.GetFileNameWithoutExtension(lower);
        return (stem.Contains("antigravity") || stem.Contains("agy"))
            && (stem.Contains("manager") || stem.Contains("tool"));
    }

    private static List<string> GetDesktopSearchRoots()
    {
        var roots = new List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            roots.Add(Path.Combine(local, "Programs"));
            roots.Add(local);
        }
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrEmpty(pf)) roots.Add(pf);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86)) roots.Add(pf86);
        var w64 = Environment.GetEnvironmentVariable("ProgramW6432");
        if (!string.IsNullOrEmpty(w64) && !roots.Contains(w64, StringComparer.OrdinalIgnoreCase))
            roots.Add(w64);
        return roots;
    }

    private static void ScanRunningProcesses(bool isDesktop, Action<string?> onFound)
    {
        int selfPid = Environment.ProcessId;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id == selfPid) continue;
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    bool match = isDesktop
                        ? name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
                        : string.Equals(name, "agy", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(name, "antigravity-cli", StringComparison.OrdinalIgnoreCase);
                    if (!match) continue;
                    try { onFound(p.MainModule?.FileName); } catch { /* 权限不足忽略 */ }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug($"扫描运行进程跳过：{ex.Message}");
        }
    }

    private static void ScanPathEnv(string[] exeNames, Action<string?> onFound)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            foreach (var exe in exeNames)
                onFound(Path.Combine(dir, exe));
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ScanUninstallRegistry(Action<string?> onFound)
    {
        var hives = new[] { Registry.CurrentUser, Registry.LocalMachine };
        var subKeys = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };

        foreach (var hive in hives)
        {
            foreach (var sub in subKeys)
            {
                try
                {
                    using var root = hive.OpenSubKey(sub);
                    if (root is null) continue;
                    foreach (var name in root.GetSubKeyNames())
                    {
                        try
                        {
                            using var item = root.OpenSubKey(name);
                            var display = item?.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(display)
                                || !display.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)
                                || display.Contains("Manager", StringComparison.OrdinalIgnoreCase)
                                || display.Contains("Tools", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var icon = item?.GetValue("DisplayIcon") as string;
                            if (!string.IsNullOrWhiteSpace(icon))
                            {
                                var exePath = icon.Split(',')[0].Trim().Trim('"');
                                if (exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                    onFound(exePath);
                            }

                            var loc = item?.GetValue("InstallLocation") as string;
                            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc.Trim('"')))
                            {
                                var dir = loc.Trim('"');
                                foreach (var exe in DesktopExeNames)
                                    onFound(Path.Combine(dir, exe));
                            }
                        }
                        catch { /* ignore single key */ }
                    }
                }
                catch { /* ignore hive */ }
            }
        }
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);
}
