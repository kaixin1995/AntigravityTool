using System.Text.Json;
using Core.Common.Config;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Common.Tools;

/// <summary>
/// 插件隔离配置与安装/卸载状态管理器：
/// - 负责维护 data/tools/&lt;tool-id&gt;/settings.json 目录级独立配置；
/// - 负责旧版 AppConfig 无损迁移到插件体系（全新安装默认仅含 Antigravity）；
/// - 同步维护 config.QuickLaunch 与 config.Proxy.Targets 的双向兼容视图。
/// </summary>
public sealed class ToolPluginSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _dataDirectory;
    private readonly object _gate = new();

    public ToolPluginSettingsStore(string dataDirectory)
    {
        _dataDirectory = dataDirectory;
    }

    public string ToolsRootDirectory => Path.Combine(_dataDirectory, "tools");

    public string GetToolDirectory(string toolId) => Path.Combine(ToolsRootDirectory, SanitizeId(toolId));

    public string GetToolSettingsPath(string toolId) => Path.Combine(GetToolDirectory(toolId), "settings.json");

    /// <summary>确保 AppConfig.Plugins 已初始化，并无损迁移旧版配置。</summary>
    public void EnsureInitializedAndMigrate(AppConfig config)
    {
        config.Plugins ??= new ToolPluginsConfig();
        config.Proxy ??= new ProxySectionConfig();
        config.Proxy.Targets ??= new ProxyTargetsConfig();

        if (!config.Plugins.Initialized)
        {
            var ids = new List<string>(ToolPluginRegistry.DefaultInstalledIds);

            // 若老用户此前明确开启了 Claude Code 代理、配置了路径或保留了增强配置，平滑保留 claude-code 插件
            bool hadClaudeLegacy = config.Proxy.Targets.ProxyClaudeDesktop
                || config.Proxy.Targets.ProxyClaudeCli
                || !string.IsNullOrWhiteSpace(config.Proxy.Targets.ClaudeDesktopPath)
                || !string.IsNullOrWhiteSpace(config.Proxy.Targets.ClaudeCliPath)
                || File.Exists(Path.Combine(GetToolDirectory(ToolPluginRegistry.ClaudeCodeId), "claude-enhancement.json"));
            if (hadClaudeLegacy && !ids.Contains(ToolPluginRegistry.ClaudeCodeId, StringComparer.OrdinalIgnoreCase))
                ids.Add(ToolPluginRegistry.ClaudeCodeId);

            // 若老用户此前明确开启了 Codex 代理开关或配置了 Codex 路径，平滑保留 codex 插件
            if (config.Proxy.Targets.ProxyCodexDesktop
                || config.Proxy.Targets.ProxyCodexCli
                || !string.IsNullOrWhiteSpace(config.Proxy.Targets.CodexDesktopPath)
                || !string.IsNullOrWhiteSpace(config.Proxy.Targets.CodexCliPath))
            {
                if (!ids.Contains(ToolPluginRegistry.CodexId, StringComparer.OrdinalIgnoreCase))
                    ids.Add(ToolPluginRegistry.CodexId);
            }

            // 迁移用户过去在 QuickLaunch 中自定义添加的扩展品牌
            if (config.QuickLaunch?.Brands is { Count: > 0 } legacyBrands)
            {
                foreach (var b in legacyBrands)
                {
                    if (b.IsBuiltin) continue;
                    var matchedBuiltin = ToolPluginRegistry.FindBuiltin(b.Id);
                    if (matchedBuiltin is not null)
                    {
                        if (!ids.Contains(matchedBuiltin.Id, StringComparer.OrdinalIgnoreCase))
                            ids.Add(matchedBuiltin.Id);
                    }
                }
            }

            config.Plugins.InstalledToolIds = ids;
            config.Plugins.Initialized = true;

            // 初始化每个已安装插件的隔离配置文件（继承旧版代理开关与路径）
            foreach (var id in ids)
                MigrateLegacyTargetsToLocal(config, id);
        }

        // 同步已安装插件到 QuickLaunch（清理未安装内置品牌卡片，避免首次启动多出 Codex）
        SyncQuickLaunchWithInstalledPlugins(config);
    }

    public ToolPluginLocalSettings LoadToolSettings(string toolId, AppConfig? fallbackConfig = null)
    {
        lock (_gate)
        {
            var path = GetToolSettingsPath(toolId);
            ToolPluginLocalSettings? loaded = null;
            if (File.Exists(path))
            {
                try
                {
                    var text = File.ReadAllText(path);
                    loaded = JsonSerializer.Deserialize<ToolPluginLocalSettings>(text, JsonOptions);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[tools] 读取插件 {toolId} 配置失败，使用默认值：{ex.Message}");
                }
            }

            loaded ??= BuildDefaultToolSettings(toolId, fallbackConfig);
            loaded.ToolId = toolId;
            loaded.Targets ??= new Dictionary<string, ToolTargetUserConfig>(StringComparer.OrdinalIgnoreCase);

            // 确保该插件声明的所有 TargetKey 都有默认项
            var manifest = ToolPluginRegistry.GetAllAvailableManifests(fallbackConfig)
                .FirstOrDefault(m => string.Equals(m.Id, toolId, StringComparison.OrdinalIgnoreCase));
            if (manifest is not null)
            {
                foreach (var target in manifest.Targets)
                {
                    if (!loaded.Targets.ContainsKey(target.TargetKey))
                    {
                        var (legacyEnabled, legacyPath) = ReadLegacyTargetSetting(fallbackConfig, target.TargetKey);
                        loaded.Targets[target.TargetKey] = new ToolTargetUserConfig
                        {
                            ProxyEnabled = legacyEnabled ?? target.DefaultProxyEnabled,
                            ManualPath = legacyPath,
                        };
                    }
                }
            }

            return loaded;
        }
    }

    public void SaveToolSettings(ToolPluginLocalSettings settings, AppConfig? syncToConfig = null)
    {
        if (string.IsNullOrWhiteSpace(settings.ToolId)) return;
        lock (_gate)
        {
            settings.UpdatedAt = DateTimeOffset.UtcNow;
            var dir = GetToolDirectory(settings.ToolId);
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            AtomicFile.WriteText(GetToolSettingsPath(settings.ToolId), json);
        }

        if (syncToConfig is not null)
            SyncLocalSettingsToLegacyConfig(settings, syncToConfig);
    }

    public bool InstallTool(AppConfig config, string toolId)
    {
        config.Plugins ??= new ToolPluginsConfig { Initialized = true };
        var manifest = ToolPluginRegistry.GetAllAvailableManifests(config)
            .FirstOrDefault(m => string.Equals(m.Id, toolId, StringComparison.OrdinalIgnoreCase));
        if (manifest is null) return false;

        if (!config.Plugins.InstalledToolIds.Any(id => string.Equals(id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
            config.Plugins.InstalledToolIds.Add(manifest.Id);

        // 若是全新安装（尚无本地隔离配置文件），采用插件声明的 DefaultProxyEnabled（不被旧字段默认 false 覆盖）
        var local = File.Exists(GetToolSettingsPath(manifest.Id))
            ? LoadToolSettings(manifest.Id, config)
            : BuildFreshInstallToolSettings(manifest);
        SaveToolSettings(local, config);
        SyncQuickLaunchWithInstalledPlugins(config);
        return true;
    }

    private static ToolPluginLocalSettings BuildFreshInstallToolSettings(ToolManifest manifest)
    {
        var local = new ToolPluginLocalSettings { ToolId = manifest.Id };
        foreach (var target in manifest.Targets)
        {
            local.Targets[target.TargetKey] = new ToolTargetUserConfig
            {
                ProxyEnabled = target.DefaultProxyEnabled,
                ManualPath = manifest.IsCustom ? target.DesktopExePaths.FirstOrDefault() : null,
            };
        }
        return local;
    }

    public bool UninstallTool(AppConfig config, string toolId, bool deleteLocalData)
    {
        if (config.Plugins is null) return false;
        int removed = config.Plugins.InstalledToolIds.RemoveAll(id => string.Equals(id, toolId, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return false;

        // 卸载时同步关闭对应旧字段的代理开关，防止残留生效
        DisableLegacyTargetFlags(config, toolId);

        // 如果是自定义工具且选择彻底清除数据，连同 CustomTools 定义一起移除
        if (deleteLocalData)
        {
            config.Plugins.CustomTools.RemoveAll(c => string.Equals(c.Id, toolId, StringComparison.OrdinalIgnoreCase));
            DeleteToolDirectorySafe(toolId);
        }

        SyncQuickLaunchWithInstalledPlugins(config);
        return true;
    }

    public CustomToolPluginConfig AddCustomTool(AppConfig config, CustomToolPluginConfig custom)
    {
        config.Plugins ??= new ToolPluginsConfig { Initialized = true };
        if (string.IsNullOrWhiteSpace(custom.Id))
            custom.Id = "custom-" + Guid.NewGuid().ToString("N")[..8];

        config.Plugins.CustomTools.RemoveAll(c => string.Equals(c.Id, custom.Id, StringComparison.OrdinalIgnoreCase));
        config.Plugins.CustomTools.Add(custom);
        InstallTool(config, custom.Id);
        return custom;
    }

    public void DeleteToolDirectorySafe(string toolId)
    {
        lock (_gate)
        {
            try
            {
                var dir = GetToolDirectory(toolId);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[tools] 清理插件目录 {toolId} 失败：{ex.Message}");
            }
        }
    }

    public bool HasLocalData(string toolId) => Directory.Exists(GetToolDirectory(toolId));

    /// <summary>同步左侧栏快速启动品牌卡片，使其严格与当前已安装插件一致。</summary>
    public void SyncQuickLaunchWithInstalledPlugins(AppConfig config)
    {
        config.QuickLaunch ??= new QuickLaunchConfig();
        config.QuickLaunch.Brands ??= new List<QuickLaunchBrandConfig>();

        var installed = ToolPluginRegistry.GetInstalledManifests(config);
        var installedIds = new HashSet<string>(installed.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        // 移除已卸载的内置/托管插件卡片（兼容旧 id "claude" -> "claude-code"）
        var managedIds = new HashSet<string>(
            ToolPluginRegistry.GetAllBuiltins().Select(b => b.Id)
                .Concat(new[] { "claude" }),
            StringComparer.OrdinalIgnoreCase);

        config.QuickLaunch.Brands.RemoveAll(b =>
        {
            var mappedId = MapLegacyQuickLaunchBrandId(b.Id);
            if (!managedIds.Contains(b.Id) && !managedIds.Contains(mappedId))
            {
                // 用户自定义插件若已卸载也同步移除
                bool isKnownCustom = config.Plugins?.CustomTools.Any(c => string.Equals(c.Id, b.Id, StringComparison.OrdinalIgnoreCase)) == true;
                return isKnownCustom && !installedIds.Contains(b.Id);
            }
            return !installedIds.Contains(mappedId);
        });

        // 归一化旧版 "claude" 卡片 ID 为 "claude-code"
        foreach (var b in config.QuickLaunch.Brands)
        {
            if (string.Equals(b.Id, "claude", StringComparison.OrdinalIgnoreCase))
                b.Id = ToolPluginRegistry.ClaudeCodeId;
        }

        // 为新安装但快速启动中缺失的插件补充默认卡片
        foreach (var manifest in installed)
        {
            if (config.QuickLaunch.Brands.Any(b => string.Equals(b.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)))
                continue;

            var local = LoadToolSettings(manifest.Id, config);
            if (!local.ShowInQuickLaunch) continue;

            config.QuickLaunch.Brands.Add(BuildQuickLaunchBrand(manifest, local));
        }
    }

    public static QuickLaunchBrandConfig BuildQuickLaunchBrand(ToolManifest manifest, ToolPluginLocalSettings? local = null)
    {
        if (string.Equals(manifest.Id, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase))
        {
            return new QuickLaunchBrandConfig
            {
                Id = ToolPluginRegistry.AntigravityId,
                Name = "Antigravity",
                AccentColor = manifest.AccentColor,
                Visible = true,
                IsBuiltin = true,
                Items = new List<QuickLaunchItemConfig>
                {
                    new() { Id = "ag-desktop", Label = "桌面版", BuiltinTargetKey = "classic", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                    new() { Id = "ag-ide", Label = "IDE", BuiltinTargetKey = "ide", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                    new() { Id = "ag-cli", Label = "CLI", BuiltinTargetKey = "cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
                },
            };
        }

        var items = new List<QuickLaunchItemConfig>();
        foreach (var t in manifest.Targets)
        {
            ToolTargetUserConfig? userCfg = null;
            local?.Targets.TryGetValue(t.TargetKey, out userCfg);
            items.Add(new QuickLaunchItemConfig
            {
                Id = t.TargetKey,
                Label = t.IsCli ? "CLI" : "桌面版",
                BuiltinTargetKey = t.BuiltinQuickLaunchKey,
                ExecutablePath = string.IsNullOrWhiteSpace(userCfg?.ManualPath)
                    ? (manifest.IsCustom ? t.DesktopExePaths.FirstOrDefault() : null)
                    : userCfg.ManualPath,
                IsCli = t.IsCli,
                EnableProxyGuard = true,
                AutoAddProxyRule = false,
            });
        }

        return new QuickLaunchBrandConfig
        {
            Id = manifest.Id,
            Name = manifest.Name,
            AccentColor = manifest.AccentColor,
            Visible = true,
            IsBuiltin = !manifest.IsCustom,
            Items = items,
        };
    }

    private void MigrateLegacyTargetsToLocal(AppConfig config, string toolId)
    {
        var local = BuildDefaultToolSettings(toolId, config);
        SaveToolSettings(local, syncToConfig: null);
    }

    private static ToolPluginLocalSettings BuildDefaultToolSettings(string toolId, AppConfig? config)
    {
        var local = new ToolPluginLocalSettings { ToolId = toolId };
        var manifest = ToolPluginRegistry.GetAllAvailableManifests(config)
            .FirstOrDefault(m => string.Equals(m.Id, toolId, StringComparison.OrdinalIgnoreCase));
        if (manifest is null) return local;

        foreach (var target in manifest.Targets)
        {
            var (legacyEnabled, legacyPath) = ReadLegacyTargetSetting(config, target.TargetKey);
            local.Targets[target.TargetKey] = new ToolTargetUserConfig
            {
                ProxyEnabled = legacyEnabled ?? target.DefaultProxyEnabled,
                ManualPath = legacyPath ?? (manifest.IsCustom ? target.DesktopExePaths.FirstOrDefault() : null),
            };
        }
        return local;
    }

    private static (bool? Enabled, string? Path) ReadLegacyTargetSetting(AppConfig? config, string targetKey)
    {
        var t = config?.Proxy?.Targets;
        if (t is null) return (null, null);

        return targetKey.ToLowerInvariant() switch
        {
            "antigravity-desktop" => (t.ProxyDesktop, t.DesktopPath),
            "antigravity-cli" => (t.ProxyCli, t.CliPath),
            "claude-desktop" => (t.ProxyClaudeDesktop, t.ClaudeDesktopPath),
            "claude-cli" => (t.ProxyClaudeCli, t.ClaudeCliPath),
            "codex-desktop" => (t.ProxyCodexDesktop, t.CodexDesktopPath),
            "codex-cli" => (t.ProxyCodexCli, t.CodexCliPath),
            _ => (null, null),
        };
    }

    private static void SyncLocalSettingsToLegacyConfig(ToolPluginLocalSettings settings, AppConfig config)
    {
        config.Proxy ??= new ProxySectionConfig();
        config.Proxy.Targets ??= new ProxyTargetsConfig();
        var t = config.Proxy.Targets;

        foreach (var (key, cfg) in settings.Targets)
        {
            switch (key.ToLowerInvariant())
            {
                case "antigravity-desktop":
                    t.ProxyDesktop = cfg.ProxyEnabled;
                    t.DesktopPath = cfg.ManualPath;
                    break;
                case "antigravity-cli":
                    t.ProxyCli = cfg.ProxyEnabled;
                    t.CliPath = cfg.ManualPath;
                    break;
                case "claude-desktop":
                    t.ProxyClaudeDesktop = cfg.ProxyEnabled;
                    t.ClaudeDesktopPath = cfg.ManualPath;
                    break;
                case "claude-cli":
                    t.ProxyClaudeCli = cfg.ProxyEnabled;
                    t.ClaudeCliPath = cfg.ManualPath;
                    break;
                case "codex-desktop":
                    t.ProxyCodexDesktop = cfg.ProxyEnabled;
                    t.CodexDesktopPath = cfg.ManualPath;
                    break;
                case "codex-cli":
                    t.ProxyCodexCli = cfg.ProxyEnabled;
                    t.CodexCliPath = cfg.ManualPath;
                    break;
            }
        }
    }

    private static void DisableLegacyTargetFlags(AppConfig config, string toolId)
    {
        var t = config.Proxy?.Targets;
        if (t is null) return;
        switch (toolId.ToLowerInvariant())
        {
            case ToolPluginRegistry.AntigravityId:
                t.ProxyDesktop = false;
                t.ProxyCli = false;
                break;
            case ToolPluginRegistry.ClaudeCodeId:
                t.ProxyClaudeDesktop = false;
                t.ProxyClaudeCli = false;
                break;
            case ToolPluginRegistry.CodexId:
                t.ProxyCodexDesktop = false;
                t.ProxyCodexCli = false;
                break;
        }
    }

    private static string MapLegacyQuickLaunchBrandId(string? id)
    {
        if (string.Equals(id, "claude", StringComparison.OrdinalIgnoreCase))
            return ToolPluginRegistry.ClaudeCodeId;
        return id ?? "";
    }

    private static string SanitizeId(string id)
    {
        var chars = id.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_')
            .ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }
}
