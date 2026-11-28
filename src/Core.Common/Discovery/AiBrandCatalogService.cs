using System.Diagnostics;
using Core.Common.Config;

namespace Core.Common.Discovery;

public sealed record DiscoveredBrandItem(string Label, string ExecutablePath, bool IsCli);

public sealed record DiscoveredBrandCandidate(
    string BrandId,
    string Name,
    string AccentColor,
    string SourceHint,
    IReadOnlyList<DiscoveredBrandItem> Items,
    bool AlreadyConfigured);

/// <summary>
/// 扩展 AI 客户端品牌自动发现目录：
/// 自动扫描本机已安装的主流 AI 桌面端 / IDE / CLI 工具（Devin、ChatGPT、Cursor、Windsurf、Trae、Kiro、Gemini CLI、OpenCode、Aider 等），
/// 供用户一键自动添加到左侧边栏「快速启动」品牌小卡片并联动代理分流。
/// </summary>
public static class AiBrandCatalogService
{
    private sealed record BrandBlueprint(
        string BrandId,
        string Name,
        string AccentColor,
        string[] DesktopExePaths,
        string[] WindowsAppsPrefixAndExe,
        string[] RunningProcessNames,
        string[] CliCommandNames);

    private static readonly BrandBlueprint[] Catalog =
    {
        new("devin", "Devin", "#38BDF8",
            new[] { @"%LOCALAPPDATA%\Programs\Devin\Devin.exe", @"%LOCALAPPDATA%\Devin\Devin.exe" },
            Array.Empty<string>(),
            new[] { "Devin" },
            Array.Empty<string>()),

        new("chatgpt", "ChatGPT", "#10A37F",
            new[] { @"%LOCALAPPDATA%\Programs\ChatGPT\ChatGPT.exe" },
            new[] { "OpenAI.ChatGPT-Desktop|ChatGPT.exe" },
            new[] { "ChatGPT" },
            Array.Empty<string>()),

        new("cursor", "Cursor", "#60A5FA",
            new[] { @"%LOCALAPPDATA%\Programs\cursor\Cursor.exe", @"%PROGRAMFILES%\cursor\Cursor.exe" },
            Array.Empty<string>(),
            new[] { "Cursor" },
            new[] { "cursor.cmd", "cursor.exe" }),

        new("windsurf", "Windsurf", "#2DD4BF",
            new[] { @"%LOCALAPPDATA%\Programs\Windsurf\Windsurf.exe", @"%PROGRAMFILES%\Windsurf\Windsurf.exe" },
            Array.Empty<string>(),
            new[] { "Windsurf" },
            new[] { "windsurf.cmd", "windsurf.exe" }),

        new("trae", "Trae", "#F472B6",
            new[] { @"%LOCALAPPDATA%\Programs\Trae\Trae.exe", @"%LOCALAPPDATA%\Programs\Trae CN\Trae CN.exe" },
            Array.Empty<string>(),
            new[] { "Trae", "Trae CN" },
            Array.Empty<string>()),

        new("kiro", "Kiro", "#A78BFA",
            new[] { @"%LOCALAPPDATA%\Programs\Kiro\Kiro.exe" },
            Array.Empty<string>(),
            new[] { "Kiro" },
            new[] { "kiro.cmd", "kiro.exe" }),

        new("gemini-cli", "Gemini CLI", "#4285F4",
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            new[] { "gemini.exe", "gemini.cmd" }),

        new("opencode", "OpenCode", "#F59E0B",
            Array.Empty<string>(),
            Array.Empty<string>(),
            new[] { "opencode" },
            new[] { "opencode.exe", "opencode.cmd" }),

        new("aider", "Aider", "#FB7185",
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            new[] { "aider.exe" }),
    };

    public static IReadOnlyList<DiscoveredBrandCandidate> ScanDiscoverableBrands(AppConfig? config)
    {
        var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config?.QuickLaunch?.Brands is { } brands)
        {
            foreach (var b in brands)
            {
                if (!string.IsNullOrWhiteSpace(b.Id)) existingIds.Add(b.Id.Trim());
                if (!string.IsNullOrWhiteSpace(b.Name)) existingNames.Add(b.Name.Trim());
            }
        }

        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            pathDirs.Add(Path.Combine(home, ".local", "bin"));
            pathDirs.Add(Path.Combine(home, ".cargo", "bin"));
            pathDirs.Add(Path.Combine(home, "AppData", "Roaming", "npm"));
        }

        var runningExeByProc = SnapshotRunningProcessPaths();
        var results = new List<DiscoveredBrandCandidate>();

        foreach (var bp in Catalog)
        {
            var items = new List<DiscoveredBrandItem>();
            string? hint = null;

            // 1. 桌面端常规路径 / 运行中进程 / WindowsApps MSIX
            string? desktopPath = FindFirstExistingExpandedPath(bp.DesktopExePaths);
            if (desktopPath is not null) hint = "本地安装目录";

            if (desktopPath is null)
            {
                foreach (var procName in bp.RunningProcessNames)
                {
                    if (runningExeByProc.TryGetValue(procName, out var runningPath) && File.Exists(runningPath))
                    {
                        desktopPath = runningPath;
                        hint = "运行中进程";
                        break;
                    }
                }
            }

            if (desktopPath is null && bp.WindowsAppsPrefixAndExe.Length > 0)
            {
                desktopPath = FindInWindowsApps(bp.WindowsAppsPrefixAndExe);
                if (desktopPath is not null) hint = "Microsoft Store (MSIX)";
            }

            if (desktopPath is not null)
                items.Add(new DiscoveredBrandItem("桌面版", desktopPath, IsCli: false));

            // 2. CLI 路径探测
            string? cliPath = FindFirstInPaths(pathDirs, bp.CliCommandNames);
            if (cliPath is not null)
            {
                items.Add(new DiscoveredBrandItem("CLI", cliPath, IsCli: true));
                hint ??= "PATH 命令行工具";
            }

            if (items.Count == 0) continue;

            bool exists = existingIds.Contains(bp.BrandId) || existingNames.Contains(bp.Name);
            results.Add(new DiscoveredBrandCandidate(
                bp.BrandId,
                bp.Name,
                bp.AccentColor,
                hint ?? "自动发现",
                items,
                exists));
        }

        return results;
    }

    /// <summary>将扫描候选转化为可持久化的 QuickLaunchBrandConfig。</summary>
    public static QuickLaunchBrandConfig ToBrandConfig(DiscoveredBrandCandidate candidate)
    {
        return new QuickLaunchBrandConfig
        {
            Id = candidate.BrandId,
            Name = candidate.Name,
            AccentColor = candidate.AccentColor,
            Visible = true,
            IsBuiltin = false,
            Items = candidate.Items.Select((it, idx) => new QuickLaunchItemConfig
            {
                Id = $"{candidate.BrandId}-{idx + 1}",
                Label = it.Label,
                ExecutablePath = it.ExecutablePath,
                IsCli = it.IsCli,
                EnableProxyGuard = true,
                AutoAddProxyRule = !it.ExecutablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase),
            }).ToList(),
        };
    }

    private static string? FindFirstExistingExpandedPath(string[] templates)
    {
        foreach (var tpl in templates)
        {
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(tpl);
                if (!string.IsNullOrWhiteSpace(expanded) && File.Exists(expanded))
                    return expanded;
            }
            catch { }
        }
        return null;
    }

    private static string? FindFirstInPaths(List<string> dirs, string[] fileNames)
    {
        if (fileNames.Length == 0) return null;
        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            foreach (var name in fileNames)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private static string? FindInWindowsApps(string[] specs)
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
                var prefix = parts[0];
                var exeName = parts[1];
                foreach (var dir in Directory.EnumerateDirectories(winAppsRoot, prefix + "*"))
                {
                    var direct = Path.Combine(dir, exeName);
                    if (File.Exists(direct)) return direct;
                    var appSub = Path.Combine(dir, "app", exeName);
                    if (File.Exists(appSub)) return appSub;
                }
            }
        }
        catch { /* 无权枚举 WindowsApps 时静默跳过 */ }
        return null;
    }

    private static Dictionary<string, string> SnapshotRunningProcessPaths()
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
}
