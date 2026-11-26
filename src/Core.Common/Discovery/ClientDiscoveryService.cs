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
    string SourceHint)
{
    public bool IsFound => Status is ClientDetectionStatus.AutoDetected or ClientDetectionStatus.ManualValid;
}

public record ClientDiscoveryResult(
    ClientTargetDiscovery Desktop,
    ClientTargetDiscovery Cli);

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
        var manualDesktop = FirstNonEmpty(
            config.Proxy.Targets.DesktopPath,
            config.Paths.IdeExecutable,
            config.Paths.ClassicExecutable);
        var manualCli = FirstNonEmpty(
            config.Proxy.Targets.CliPath,
            config.Paths.CliExecutable);
        var key = $"{manualDesktop}|{manualCli}|{config.Paths.IdeExecutable}|{config.Paths.ClassicExecutable}";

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
        var result = new ClientDiscoveryResult(desktop, cli);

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
        => IsTargetStillValid(cached.Desktop) && IsTargetStillValid(cached.Cli);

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
