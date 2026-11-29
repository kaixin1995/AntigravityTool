using System.Diagnostics;
using Core.Common.Config;
using Core.Common.Tools;

namespace Core.Common.Discovery;

public static partial class ClientDiscoveryService
{
    /// <summary>
    /// 按当前已安装插件列表统一发现所有目标客户端路径（复用现有 Antigravity/Claude/Codex 深度扫描，并对其他所有插件执行通用扫描）。
    /// </summary>
    public static Dictionary<string, ClientTargetDiscovery> DiscoverInstalledPluginTargets(
        AppConfig config,
        ToolPluginSettingsStore? pluginStore,
        bool forceRefresh = false)
    {
        var results = new Dictionary<string, ClientTargetDiscovery>(StringComparer.OrdinalIgnoreCase);
        var installed = ToolPluginRegistry.GetInstalledManifests(config);

        // 先复用既有深度扫描（保证 Antigravity / Claude / Codex 保持原有高精度）
        var legacy = Discover(config, forceRefresh);
        var runningPaths = SnapshotRunningProcessPathsSimple();
        var pathDirs = BuildCliSearchDirs();

        foreach (var manifest in installed)
        {
            var local = pluginStore?.LoadToolSettings(manifest.Id, config);
            foreach (var target in manifest.Targets)
            {
                string? manualPath = null;
                if (local?.Targets.TryGetValue(target.TargetKey, out var uCfg) == true)
                    manualPath = uCfg.ManualPath;

                ClientTargetDiscovery discovered = target.TargetKey.ToLowerInvariant() switch
                {
                    "antigravity-desktop" => legacy.Desktop,
                    "antigravity-cli" => legacy.Cli,
                    "claude-desktop" => legacy.EffectiveClaudeDesktop,
                    "claude-cli" => legacy.EffectiveClaudeCli,
                    "codex-desktop" => legacy.EffectiveCodexDesktop,
                    "codex-cli" => legacy.EffectiveCodexCli,
                    _ => DiscoverGenericTarget(target, manualPath, runningPaths, pathDirs),
                };

                results[target.TargetKey] = discovered;
            }
        }

        return results;
    }

    public static ClientTargetDiscovery DiscoverGenericTarget(
        ToolTargetBlueprint target,
        string? manualPath,
        IReadOnlyDictionary<string, string>? runningProcPaths = null,
        IReadOnlyList<string>? pathDirs = null)
    {
        if (!string.IsNullOrWhiteSpace(manualPath))
        {
            var trimmed = manualPath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                bool isScript = IsScriptOrNodeWrapperPath(trimmed);
                return new ClientTargetDiscovery(
                    ClientDetectionStatus.ManualValid,
                    trimmed,
                    new[] { trimmed },
                    isScript ? "手动指定（脚本封装入口）" : "已手动指定路径",
                    IsNpmWrapperOnly: isScript);
            }
            if (Directory.Exists(trimmed))
            {
                var foundInDir = FindExecutableInDirectory(trimmed, target);
                if (!string.IsNullOrEmpty(foundInDir))
                {
                    return new ClientTargetDiscovery(
                        ClientDetectionStatus.ManualValid,
                        foundInDir,
                        new[] { foundInDir },
                        "已手动指定目录");
                }
            }
            return new ClientTargetDiscovery(
                ClientDetectionStatus.ManualMissing,
                trimmed,
                Array.Empty<string>(),
                $"手动指定路径不存在：{trimmed}");
        }

        var detected = new List<string>();
        string? hint = null;

        // 1. 常规本地安装路径模板
        foreach (var tpl in target.DesktopExePaths)
        {
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(tpl);
                if (!string.IsNullOrWhiteSpace(expanded) && File.Exists(expanded))
                {
                    if (!detected.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                        detected.Add(expanded);
                    hint ??= "本地安装目录";
                }
            }
            catch { }
        }

        // 2. 运行中进程路径
        if (detected.Count == 0 && target.RunningProcessNames.Length > 0)
        {
            var map = runningProcPaths ?? SnapshotRunningProcessPathsSimple();
            foreach (var procName in target.RunningProcessNames)
            {
                if (map.TryGetValue(procName, out var exe) && File.Exists(exe))
                {
                    detected.Add(exe);
                    hint ??= "运行中进程";
                    break;
                }
            }
        }

        // 3. Microsoft Store (WindowsApps MSIX)
        if (detected.Count == 0 && target.WindowsAppsSpecs.Length > 0)
        {
            var msix = FindGenericWindowsApps(target.WindowsAppsSpecs);
            if (!string.IsNullOrEmpty(msix))
            {
                detected.Add(msix);
                hint ??= "Microsoft Store (MSIX)";
            }
        }

        // 4. PATH 命令行工具
        if (target.CliCommandNames.Length > 0)
        {
            var dirs = pathDirs ?? BuildCliSearchDirs();
            foreach (var dir in dirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                foreach (var cmd in target.CliCommandNames)
                {
                    var full = Path.Combine(dir, cmd);
                    if (File.Exists(full) && !detected.Contains(full, StringComparer.OrdinalIgnoreCase))
                    {
                        detected.Add(full);
                        hint ??= "PATH 命令行工具";
                    }
                }
            }
        }

        if (detected.Count == 0)
            return ClientTargetDiscovery.Empty($"未检测到 {target.DisplayName}");

        // 优先原生 .exe 而非 .cmd
        var primary = detected.FirstOrDefault(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ?? detected[0];
        bool onlyScript = detected.All(IsScriptOrNodeWrapperPath);
        return new ClientTargetDiscovery(
            ClientDetectionStatus.AutoDetected,
            primary,
            detected,
            hint ?? "已自动扫描发现",
            IsNpmWrapperOnly: onlyScript);
    }

    /// <summary>探测所有已安装插件目标的实时运行进程数量与主 PID。</summary>
    public static Dictionary<string, AiProcessTelemetry> ProbeRunningPluginTargets(IReadOnlyList<ToolManifest> installedTools)
    {
        var map = new Dictionary<string, AiProcessTelemetry>(StringComparer.OrdinalIgnoreCase);
        var legacySnap = ProbeAllRunningAiProcesses();

        var agDesk = new AiProcessTelemetry(
            legacySnap.AntigravityDesktop.ProcessCount + legacySnap.AntigravityIde.ProcessCount,
            legacySnap.AntigravityDesktop.PrimaryPid != 0 ? legacySnap.AntigravityDesktop.PrimaryPid : legacySnap.AntigravityIde.PrimaryPid,
            legacySnap.AntigravityDesktop.HelperCount);

        map["antigravity-desktop"] = agDesk;
        map["antigravity-cli"] = legacySnap.AntigravityCli;
        map["claude-desktop"] = legacySnap.ClaudeDesktop;
        map["claude-cli"] = legacySnap.ClaudeCli;
        map["codex-desktop"] = legacySnap.CodexDesktop;
        map["codex-cli"] = legacySnap.CodexCli;

        var extraTargets = installedTools
            .SelectMany(m => m.Targets)
            .Where(t => !map.ContainsKey(t.TargetKey))
            .ToList();

        if (extraTargets.Count == 0) return map;

        var procGroups = new Dictionary<string, (int Count, int PrimaryPid)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (procGroups.TryGetValue(name, out var cur))
                        procGroups[name] = (cur.Count + 1, cur.PrimaryPid == 0 ? p.Id : cur.PrimaryPid);
                    else
                        procGroups[name] = (1, p.Id);
                }
            }
        }
        catch { }

        foreach (var target in extraTargets)
        {
            int count = 0;
            int pid = 0;
            foreach (var procName in target.RunningProcessNames)
            {
                if (procGroups.TryGetValue(procName, out var g))
                {
                    count += g.Count;
                    if (pid == 0) pid = g.PrimaryPid;
                }
            }
            map[target.TargetKey] = new AiProcessTelemetry(count, pid);
        }

        return map;
    }

    private static string? FindExecutableInDirectory(string dir, ToolTargetBlueprint target)
    {
        var candidateNames = target.RunningProcessNames
            .Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n : n + ".exe")
            .Concat(target.CliCommandNames)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var name in candidateNames)
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full)) return full;
        }
        try
        {
            return Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch { return null; }
    }

    private static List<string> BuildCliSearchDirs()
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, ".cargo", "bin"));
            dirs.Add(Path.Combine(home, "AppData", "Roaming", "npm"));
        }
        return dirs;
    }

    private static Dictionary<string, string> SnapshotRunningProcessPathsSimple()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        var name = p.ProcessName;
                        if (map.ContainsKey(name)) continue;
                        var exe = p.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(exe))
                            map[name] = exe;
                    }
                    catch { }
                }
            }
        }
        catch { }
        return map;
    }

    private static string? FindGenericWindowsApps(string[] specs)
    {
        try
        {
            var localWinApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps");
            foreach (var spec in specs)
            {
                var parts = spec.Split('|');
                if (parts.Length != 2) continue;
                var alias = Path.Combine(localWinApps, parts[1]);
                if (File.Exists(alias)) return alias;
            }

            var winAppsRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "WindowsApps");
            if (!Directory.Exists(winAppsRoot)) return null;

            foreach (var spec in specs)
            {
                var parts = spec.Split('|');
                if (parts.Length != 2) continue;
                foreach (var dir in Directory.EnumerateDirectories(winAppsRoot, parts[0] + "*"))
                {
                    var direct = Path.Combine(dir, parts[1]);
                    if (File.Exists(direct)) return direct;
                    var appSub = Path.Combine(dir, "app", parts[1]);
                    if (File.Exists(appSub)) return appSub;
                }
            }
        }
        catch { }
        return null;
    }
}
