using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using AntigravityManager.App.Services;
using Core.Accounts.GoogleApi;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Accounts.Tools;
using Core.Common.Config;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;
using Core.Common.Tools.Codex;
using Core.Common.Utils;
using Core.Enhancement;
using Core.Enhancement.Injection;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Core.Proxy.Controller;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Core.Proxy.Monitor;
using Core.Proxy.Stats;

namespace AntigravityManager.App;

/// <summary>手动组合根：全局单例服务容器。</summary>
public static class AppServices
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigStore ConfigStore { get; private set; } = null!;
    public static ToolPluginSettingsStore ToolPlugins { get; private set; } = null!;
    public static ClaudeCodePluginService ClaudeCodePlugin { get; private set; } = null!;
    public static CodexPluginService CodexPlugin { get; private set; } = null!;
    private static readonly ConcurrentDictionary<string, VscDbToolAccountService> VscDbAccountServices = new(StringComparer.OrdinalIgnoreCase);
    public static AccountStore AccountStore { get; private set; } = null!;
    public static QuotaRefresher QuotaRefresher { get; private set; } = null!;
    public static SwitchService SwitchService { get; private set; } = null!;
    public static AioInterop Aio { get; private set; } = null!;
    public static NetFilterDriverService DriverService { get; private set; } = null!;
    public static ProxyConnectionTracker ConnectionTracker { get; private set; } = new();
    public static ProxyController Proxy { get; private set; } = null!;
    public static TrafficStatsService TrafficStats { get; private set; } = null!;
    public static TrafficHistoryStore TrafficHistory { get; private set; } = null!;

    // ---- Antigravity 增强（注入脚本 + 本地会话统计）----
    /// <summary>增强数据目录：settings.json、pricing.json、quota-samples.json、account-timeline.json 等。</summary>
    public static string EnhancementDataDirectory => Path.Combine(AppPaths.DataDirectory, "enhancement");
    /// <summary>外部热覆盖脚本目录：存在白名单脚本时免重新编译优先加载，清空即回退内置脚本。</summary>
    public static string EnhancementScriptOverrideDirectory => Path.Combine(EnhancementDataDirectory, "scripts-override");
    public static JsonFileEnhancementSettingsStore EnhancementSettings { get; private set; } = null!;
    public static EnhancementRpcDispatcher EnhancementRpc { get; private set; } = null!;
    /// <summary>注入宿主；增强关闭时为 null。</summary>
    public static EnhancementHost? EnhancementHost { get; private set; }
    public static EnhancementStatus EnhancementStatus { get; private set; } =
        new(EnhancementConnectionState.Disabled, "增强未启动", 0, "", "", InjectionBundle.Version);
    /// <summary>连接状态变化（在工作线程触发，界面需自行切回界面线程）。</summary>
    public static event Action<EnhancementStatus>? EnhancementStatusChanged;
    /// <summary>已连接的客户端调试端口随后丢失（常见于客户端自动更新自重启后丢失启动参数）。</summary>
    public static event Action<string>? EnhancementDebugPortLost;
    /// <summary>增强设置变化（无论来自本软件界面还是 Antigravity 内的设置页；可能在工作线程触发）。</summary>
    public static event Action<EnhancementSettings>? EnhancementSettingsChanged;

    private static readonly SemaphoreSlim EnhancementRestartGate = new(1, 1);
    private static readonly object EnhancementSettingsSnapshotGate = new();
    private static EnhancementSettings? _lastEnhancementSettings;
    private static int _suppressHostSyncFromChangedEvent;

    /// <summary>仅供测试：把注入宿主指向固定的调试端口文件路径，免得测试碰到本机真实运行的 Antigravity。</summary>
    internal static string? EnhancementPortFileOverride { get; set; }

    public static bool NativeBinariesPresent { get; private set; }
    public static event Action? ConfigSaved;
    public static event Action? PluginsChanged;

    public static void Initialize()
    {
        AppPaths.EnsureAll();
        AppLog.Initialize(AppPaths.LogsDirectory);
        AioInterop.EnsureNativeSearchPath();

        ConfigStore = new ConfigStore(AppPaths.DataDirectory);
        Config = ConfigStore.Load();
        bool pluginsWasInitialized = Config.Plugins?.Initialized == true;
        ToolPlugins = new ToolPluginSettingsStore(AppPaths.DataDirectory);
        ToolPlugins.EnsureInitializedAndMigrate(Config);
        ClaudeCodePlugin = new ClaudeCodePluginService(ToolPlugins.GetToolDirectory(ToolPluginRegistry.ClaudeCodeId));
        CodexPlugin = new CodexPluginService(ToolPlugins.GetToolDirectory(ToolPluginRegistry.CodexId));
        VscDbAccountServices.Clear();
        Config.QuickLaunch ??= new QuickLaunchConfig();
        Config.QuickLaunch.EnsureInitialized();
        if (!pluginsWasInitialized)
        {
            try { ConfigStore.Save(Config); }
            catch (Exception ex) { AppLog.Warn($"[tools] 保存初始插件配置失败：{ex.Message}"); }
        }
        int retentionDays = Config.General.EffectiveDataRetentionDays;
        AppLog.ApplyRetention(AppPaths.LogsDirectory, retentionDays);

        // UA 覆写（同源校验失败自动回退基线）
        HubFingerprint.SetOverride(Config.UserAgent?.Override);

        AccountStore = new AccountStore(AppPaths.DataDirectory);
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);

        NativeBinariesPresent =
            File.Exists(AppPaths.RedirectorDllPath)
            && File.Exists(AppPaths.NfDriverSysPath)
            && File.Exists(AppPaths.NfApiDllPath);
        Aio = new AioInterop();
        DriverService = new NetFilterDriverService(AppPaths.NfDriverSysPath, Aio);
        ConnectionTracker = new ProxyConnectionTracker();
        SyncInstalledToolsToMonitors();
        Proxy = new ProxyController(
            Aio,
            DriverService,
            connectionTracker: ConnectionTracker,
            preferredRelayPort: Config.Proxy.EffectiveLocalRelayPort);
        TrafficStats = new TrafficStatsService(Aio);
        TrafficHistory = new TrafficHistoryStore(AppPaths.DataDirectory);
        TrafficStats.DeltaSampled += (up, down) =>
            TrafficHistory.RecordDelta(CurrentActiveAccountEmail(), up, down, Config?.General?.EffectiveDataRetentionDays ?? 30);

        InitializeEnhancement();
        ApplyDataRetentionPolicy(logSummary: false);

        // 切号会关闭并重新拉起客户端：拉起时沿用快速启动的参数规则，增强开启的话调试端口不会丢
        Core.Accounts.Switching.ProcessKiller.LaunchArgumentsProvider = ClientLauncherService.DebugPortArgumentsFor;
    }

    public static IReadOnlyList<ToolManifest> GetInstalledTools()
        => ToolPluginRegistry.GetInstalledManifests(Config);

    /// <summary>按工具 ID 获取（或按需创建）VS Code / Electron 系账号快照服务（Cursor / Devin / Windsurf）。</summary>
    public static VscDbToolAccountService? GetVscDbAccountService(string toolId)
    {
        if (ToolPlugins is null || !VscDbToolAccountService.IsSupportedTool(toolId))
            return null;
        return VscDbAccountServices.GetOrAdd(toolId.Trim().ToLowerInvariant(), id =>
            VscDbToolAccountService.CreateForTool(id, ToolPlugins.GetToolDirectory(id))!);
    }

    public static Dictionary<string, ToolPluginLocalSettings> LoadInstalledToolSettingsMap()
    {
        var map = new Dictionary<string, ToolPluginLocalSettings>(StringComparer.OrdinalIgnoreCase);
        if (ToolPlugins is null) return map;
        foreach (var tool in GetInstalledTools())
            map[tool.Id] = ToolPlugins.LoadToolSettings(tool.Id, Config);
        return map;
    }

    public static bool InstallToolPlugin(string toolId)
    {
        if (ToolPlugins is null || Config is null) return false;
        if (!ToolPlugins.InstallTool(Config, toolId)) return false;
        SaveConfig();
        SyncInstalledToolsToMonitors();
        if (string.Equals(toolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase))
            _ = RestartEnhancementAsync();
        NotifyPluginsChanged();
        return true;
    }

    public static bool UninstallToolPlugin(string toolId, bool deleteLocalData)
    {
        if (ToolPlugins is null || Config is null) return false;

        // 卸载前执行各插件环境无痕还原钩子（仅在确实写入过托管状态栏或保存过配置时才触碰外部目录）
        if (string.Equals(toolId, ToolPluginRegistry.ClaudeCodeId, StringComparison.OrdinalIgnoreCase)
            && ClaudeCodePlugin is not null
            && (File.Exists(ClaudeCodePlugin.StatusLineBackupPath)
                || File.Exists(ClaudeCodePlugin.ProxyEnvBackupPath)
                || File.Exists(ClaudeCodePlugin.EnhancementConfigPath)))
        {
            try { ClaudeCodePlugin.RestoreStatusLineForUninstall(); }
            catch (Exception ex) { AppLog.Warn($"[claude-code] 卸载还原 statusLine/代理环境变量失败：{ex.Message}"); }
        }
        if (string.Equals(toolId, ToolPluginRegistry.CodexId, StringComparison.OrdinalIgnoreCase)
            && CodexPlugin is not null
            && File.Exists(CodexPlugin.ProxyEnvBackupPath))
        {
            try { CodexPlugin.RestoreProxyEnvForUninstall(); }
            catch (Exception ex) { AppLog.Warn($"[codex] 卸载还原 ~/.codex/.env 代理环境变量失败：{ex.Message}"); }
        }
        if (string.Equals(toolId, ToolPluginRegistry.AntigravityId, StringComparison.OrdinalIgnoreCase))
            _ = SetEnhancementSettingsAsync([("enabled", JsonValue.Create(false))]);

        if (!ToolPlugins.UninstallTool(Config, toolId, deleteLocalData)) return false;
        if (deleteLocalData)
            VscDbAccountServices.TryRemove(toolId, out _);
        SaveConfig();
        SyncInstalledToolsToMonitors();
        NotifyPluginsChanged();
        return true;
    }

    public static CustomToolPluginConfig AddCustomToolPlugin(CustomToolPluginConfig custom)
    {
        var added = ToolPlugins.AddCustomTool(Config, custom);
        SaveConfig();
        SyncInstalledToolsToMonitors();
        NotifyPluginsChanged();
        return added;
    }

    private static void SyncInstalledToolsToMonitors()
    {
        var installed = GetInstalledTools();
        var localMap = LoadInstalledToolSettingsMap();
        ConnectionTracker?.UpdateInstalledTools(installed, localMap);
        ConnectionTracker?.UpdateCustomBrands(Config?.QuickLaunch);
        AiTelemetryClassifier.UpdatePluginRules(installed);
    }

    private static void NotifyPluginsChanged()
    {
        Core.Common.Discovery.ClientDiscoveryService.InvalidateCache();
        try { PluginsChanged?.Invoke(); }
        catch (Exception ex) { AppLog.Warn($"[tools] 通知插件变更失败：{ex.Message}"); }
    }

    private static void InitializeEnhancement()
    {
        try
        {
            EnhancementSettings = new JsonFileEnhancementSettingsStore(EnhancementDataDirectory);
            lock (EnhancementSettingsSnapshotGate)
                _lastEnhancementSettings = EnhancementSettings.Get();
            EnhancementSettings.Changed += () =>
            {
                EnhancementSettings current = EnhancementSettings.Get();
                EnhancementSettings? previousToSync = null;
                if (Volatile.Read(ref _suppressHostSyncFromChangedEvent) == 0)
                {
                    lock (EnhancementSettingsSnapshotGate)
                    {
                        if (_lastEnhancementSettings is null || !_lastEnhancementSettings.SameAs(current))
                        {
                            previousToSync = _lastEnhancementSettings;
                            _lastEnhancementSettings = current;
                        }
                    }
                }
                if (previousToSync is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await AfterEnhancementSettingsChangedAsync(previousToSync, current).ConfigureAwait(false); }
                        catch (Exception ex) { AppLog.Warn($"[enhancement] 响应设置变更失败：{ex.Message}"); }
                    });
                }
                try { EnhancementSettingsChanged?.Invoke(current); }
                catch (Exception ex) { AppLog.Warn($"[enhancement] 通知设置变化失败：{ex.Message}"); }
            };
            EnhancementRpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions
            {
                Settings = EnhancementSettings,
                DataDirectory = EnhancementDataDirectory,
                ScriptOverrideDirectory = EnhancementScriptOverrideDirectory,
                KnownAccountCount = () =>
                {
                    try { return AccountStore?.ListAll().Count ?? 0; }
                    catch { return 0; }
                },
                RetentionDays = () => Config?.General?.EffectiveDataRetentionDays ?? 30,
                // 出站请求（价目页、上游发布、热更新脚本）沿用本软件的自身代理模式
                SendHttp = (request, ct) => GoogleApiClientFactory.GetClient(GetSelfProxyOptions())
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct),
            });
            _ = RestartEnhancementAsync();
        }
        catch (Exception ex)
        {
            // 增强是附加功能：初始化失败只记录日志，不影响账号与进程代理
            AppLog.Error($"[enhancement] 增强功能初始化失败：{ex.Message}", ex);
        }
    }

    /// <summary>本软件切号成功后，同步写入增强模块的账号时间线，保证多账号满额估算与看板按账号统计准确归属。</summary>
    public static void RecordSwitchedAccountForEnhancement(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || EnhancementRpc is null) return;
        try
        {
            int knownCount = AccountStore?.ListAll().Count ?? 0;
            EnhancementRpc.Quota.RecordAccount(email, null, knownCount);
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[enhancement] 同步切号时间线失败：{ex.Message}");
        }
    }

    /// <summary>按当前开关重建注入宿主：开启时启动轮询，关闭时让页面里的脚本实例自行清理并停止。</summary>
    public static async Task RestartEnhancementAsync()
    {
        await EnhancementRestartGate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnhancementHost? previous = EnhancementHost;
            EnhancementHost = null;
            if (previous is not null)
            {
                try
                {
                    await previous.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[enhancement] 停止旧的注入宿主超时或失败：{ex.Message}");
                }
            }

            string effectiveVersion = InjectionBundle.GetOverrideInfo(EnhancementScriptOverrideDirectory).EffectiveVersion;
            if (!EnhancementSettings.Get().Enabled)
            {
                SetEnhancementStatus(new EnhancementStatus(EnhancementConnectionState.Disabled, "增强已关闭", 0, "", "", effectiveVersion));
                return;
            }

            var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = EnhancementSettings,
                Rpc = EnhancementRpc,
                PortFile = EnhancementPortFileOverride ?? Core.Enhancement.EnhancementPaths.DevToolsPortFile(),
                ScriptOverrideDirectory = EnhancementScriptOverrideDirectory,
            });
            host.StatusChanged += SetEnhancementStatus;
            host.DebugPortLostAfterConnect += reason =>
            {
                AppLog.Warn($"[enhancement] 检测到已连接的 Antigravity 调试端口丢失（{reason}），常见于客户端自动更新自重启后未携带调试端口参数");
                try { EnhancementDebugPortLost?.Invoke(reason); }
                catch (Exception ex) { AppLog.Debug($"[enhancement] 通知调试端口丢失失败：{ex.Message}"); }
            };
            EnhancementHost = host;
            host.Start();
            AppLog.Info($"[enhancement] 注入宿主已启动，脚本版本 {effectiveVersion}");
        }
        finally
        {
            EnhancementRestartGate.Release();
        }
    }

    private static void SetEnhancementStatus(EnhancementStatus status)
    {
        EnhancementStatus = status;
        try { EnhancementStatusChanged?.Invoke(status); }
        catch (Exception ex) { AppLog.Warn($"[enhancement] 通知状态变化失败：{ex.Message}"); }
    }

    /// <summary>修改一项增强设置并立即生效；值不合法时返回 false（设置保持不变）。</summary>
    public static async Task<bool> SetEnhancementSettingAsync(string key, JsonNode value) =>
        await SetEnhancementSettingsAsync([(key, value)]).ConfigureAwait(false);

    /// <summary>一次性写入多项设置；任何一项不合法则整体不保存，返回 false。</summary>
    public static async Task<bool> SetEnhancementSettingsAsync(IEnumerable<(string Key, JsonNode Value)> patch)
    {
        if (EnhancementSettings is null || EnhancementRpc is null) return false;
        EnhancementSettings previous = EnhancementSettings.Get();
        var changes = new JsonObject();
        foreach (var (key, value) in patch) changes[key] = value.DeepClone();
        EnhancementSettings? next;
        Interlocked.Increment(ref _suppressHostSyncFromChangedEvent);
        try
        {
            next = EnhancementSettings.SetPatch(JsonSerializer.SerializeToElement(changes), out string? error);
            if (next is null)
            {
                AppLog.Warn($"[enhancement] 设置未保存：{error}");
                return false;
            }
            lock (EnhancementSettingsSnapshotGate)
                _lastEnhancementSettings = next;
        }
        finally
        {
            Interlocked.Decrement(ref _suppressHostSyncFromChangedEvent);
        }
        await AfterEnhancementSettingsChangedAsync(previous, next).ConfigureAwait(false);
        return true;
    }

    private static async Task AfterEnhancementSettingsChangedAsync(EnhancementSettings previous, EnhancementSettings current)
    {
        if (previous.Enabled != current.Enabled)
        {
            await RestartEnhancementAsync().ConfigureAwait(false);
            return;
        }
        if (!current.Enabled || EnhancementHost is not { } host) return;

        // 这几项由页面里的适配器在启动时读取，之后不会随状态刷新重新应用；语言切换也要走页面自己的启动流程
        bool needsReinjection = previous.Language != current.Language
            || previous.ContextLimit != current.ContextLimit
            || previous.EfficientIO != current.EfficientIO
            || previous.StageUpdates != current.StageUpdates
            || previous.SidebarProjectLimit != current.SidebarProjectLimit;
        if (needsReinjection) await host.ReinjectAllAsync().ConfigureAwait(false);
    }

    /// <summary>解析当前活动 Antigravity 账号邮箱（用于分账号流量明细与日志归属）。</summary>
    public static string? CurrentActiveAccountEmail()
    {
        try
        {
            var id = Config?.Switch?.CurrentClassicAccountId
                ?? Config?.Switch?.CurrentIdeAccountId
                ?? Config?.Switch?.CurrentAgyAccountId;
            if (!string.IsNullOrWhiteSpace(id))
            {
                var matched = AccountStore?.ListAll().FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(matched?.Email)) return matched.Email;
            }
            var accounts = EnhancementRpc?.Quota.Accounts();
            if (accounts is { Count: > 0 }) return accounts[0];
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>统一按配置保留天数（默认 30 天）清理过期的运行日志、代理流量明细与额度/时间线历史。</summary>
    public static (int LogsDeleted, int TrafficDeleted, int QuotaDeleted) ApplyDataRetentionPolicy(bool logSummary = false)
    {
        int days = Config?.General?.EffectiveDataRetentionDays ?? 30;
        int logs = 0, traffic = 0, quota = 0;
        try { logs = AppLog.ApplyRetention(AppPaths.LogsDirectory, days); } catch { }
        try { traffic = TrafficHistory?.Prune(days) ?? 0; } catch { }
        try { quota = EnhancementRpc?.PruneRetentionData(days) ?? 0; } catch { }
        if (logSummary || logs > 0 || traffic > 0 || quota > 0)
            AppLog.Info($"[retention] 已执行数据保留清理（周期 {days} 天）：清理日志 {logs} 个、流量记录 {traffic} 条、额度/时间线 {quota} 条");
        return (logs, traffic, quota);
    }

    /// <summary>配置热更新（代理设置变化后重建配额刷新器并通知订阅者）。</summary>
    public static void OnConfigSaved()
    {
        Config.QuickLaunch ??= new QuickLaunchConfig();
        Config.QuickLaunch.EnsureInitialized();
        SyncInstalledToolsToMonitors();
        HubFingerprint.SetOverride(Config.UserAgent?.Override);
        ApplyDataRetentionPolicy(logSummary: false);
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);
        try { ConfigSaved?.Invoke(); } catch { /* ignore */ }
    }

    public static void SaveConfig()
    {
        ConfigStore.Save(Config);
        OnConfigSaved();
    }

    /// <summary>获取当前本程序自身（OAuth 登录与配额刷新）的出站代理选项。</summary>
    public static OutboundProxyOptions GetSelfProxyOptions() =>
        OutboundProxyOptions.FromConfig(Config?.Proxy);

    /// <summary>
    /// 获取 Claude 官方 OAuth 认证与换令牌专用的受控出站代理选项：
    /// 1) 优先使用该账号绑定的专属静态出口；
    /// 2) 其次复用当前运行中的本地混合监控桥（与 claude.exe 100% 同隧道同出口 IP）；
    /// 3) 再次复用已配置的进程代理上游（避免默认 SelfProxyMode=System 且未开系统代理时意外回退国内宽带直连）；
    /// 4) 最后才回退全局 SelfProxyMode。
    /// </summary>
    public static OutboundProxyOptions GetClaudeOfficialOutboundProxyOptions(string? dedicatedProxyOverride = null)
    {
        string? rawDedicated = dedicatedProxyOverride;
        if (string.IsNullOrWhiteSpace(rawDedicated) && ClaudeCodePlugin is not null)
        {
            try
            {
                var cfg = ClaudeCodePlugin.LoadSettings();
                var activeAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                    string.Equals(a.Id, cfg.ActiveOfficialAccountId, StringComparison.OrdinalIgnoreCase));
                rawDedicated = activeAcc?.DedicatedProxyAddress;
            }
            catch { /* ignore */ }
        }

        if (!string.IsNullOrWhiteSpace(rawDedicated)
            && ClaudeDedicatedProxyParser.TryParse(rawDedicated, out var parsedDedicated, out _)
            && parsedDedicated is not null)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                parsedDedicated.Host,
                parsedDedicated.Port,
                parsedDedicated.Username,
                parsedDedicated.Password,
                parsedDedicated.Scheme);
        }

        if (Proxy?.State == ProxyState.Started && Proxy.ActiveRelayPort is int relayPort and > 0)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                "127.0.0.1",
                relayPort,
                null,
                null,
                "http");
        }

        var proxyCfg = Config?.Proxy;
        if (proxyCfg is not null
            && !string.Equals(proxyCfg.EffectiveSelfProxyMode, SelfProxyModes.Direct, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(proxyCfg.Upstream?.Host)
            && proxyCfg.Upstream.Port is > 0 and <= 65535)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                proxyCfg.Upstream.Host.Trim(),
                proxyCfg.Upstream.Port,
                proxyCfg.Upstream.Username,
                proxyCfg.Upstream.Password,
                string.IsNullOrWhiteSpace(proxyCfg.Upstream.Type) ? "socks5" : proxyCfg.Upstream.Type.Trim().ToLowerInvariant());
        }

        return GetSelfProxyOptions();
    }

    /// <summary>
    /// 解析官方订阅模式下应锁定写入 ~/.claude/settings.json 的代理地址：
    /// - 进程代理启用中或已配置启用时，锁定本机固定混合监控桥端口（免账密、兼容 npm 版与外部终端、天然 Fail-Closed 防裸奔）；
    /// - 进程代理未启用但账号绑定了专属静态代理时，直接写入该账号专属代理 URL。
    /// </summary>
    public static string? ResolveClaudeManagedProxyEnvUrl(string? dedicatedProxyAddress = null)
    {
        if (Proxy?.State == ProxyState.Started && Proxy.ActiveRelayPort is int runningPort and > 0)
            return $"http://127.0.0.1:{runningPort}";

        if (Config?.Proxy?.Enabled == true)
            return $"http://127.0.0.1:{Config.Proxy.EffectiveLocalRelayPort}";

        if (!string.IsNullOrWhiteSpace(dedicatedProxyAddress)
            && ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out var parsed, out _)
            && parsed is not null)
        {
            return parsed.NormalizedEnvUrl;
        }

        // 若本机配置了有效上游端口且检测到 npm 版 claude.cmd，同样锁定到固定本地监控桥端口防裸奔
        if (Config?.Proxy?.Upstream is { Port: > 0 and <= 65535 } up && !string.IsNullOrWhiteSpace(up.Host))
        {
            try
            {
                var disc = Core.Common.Discovery.ClientDiscoveryService.DiscoverClaudeCli(Config.Proxy.Targets?.ClaudeCliPath);
                if (disc.IsNpmWrapperOnly)
                    return $"http://127.0.0.1:{Config.Proxy.EffectiveLocalRelayPort}";
            }
            catch { /* ignore */ }
        }

        return null;
    }

    /// <summary>
    /// 通用官方认证与刷新令牌专用受控出站代理选项：
    /// 1) 优先使用该账号绑定的专属静态出口；
    /// 2) 其次复用运行中的本地混合监控桥；
    /// 3) 再次复用已配置的进程代理上游；
    /// 4) 最后回退全局 SelfProxyMode。
    /// </summary>
    public static OutboundProxyOptions GetManagedOutboundProxyOptions(string? dedicatedProxyAddress = null)
    {
        if (!string.IsNullOrWhiteSpace(dedicatedProxyAddress)
            && ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out var parsedDedicated, out _)
            && parsedDedicated is not null)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                parsedDedicated.Host,
                parsedDedicated.Port,
                parsedDedicated.Username,
                parsedDedicated.Password,
                parsedDedicated.Scheme);
        }

        if (Proxy?.State == ProxyState.Started && Proxy.ActiveRelayPort is int relayPort and > 0)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                "127.0.0.1",
                relayPort,
                null,
                null,
                "http");
        }

        var proxyCfg = Config?.Proxy;
        if (proxyCfg is not null
            && !string.Equals(proxyCfg.EffectiveSelfProxyMode, SelfProxyModes.Direct, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(proxyCfg.Upstream?.Host)
            && proxyCfg.Upstream.Port is > 0 and <= 65535)
        {
            return new OutboundProxyOptions(
                OutboundProxyMode.Upstream,
                proxyCfg.Upstream.Host.Trim(),
                proxyCfg.Upstream.Port,
                proxyCfg.Upstream.Username,
                proxyCfg.Upstream.Password,
                string.IsNullOrWhiteSpace(proxyCfg.Upstream.Type) ? "socks5" : proxyCfg.Upstream.Type.Trim().ToLowerInvariant());
        }

        return GetSelfProxyOptions();
    }

    /// <summary>通用解析应锁定写入工具 .env / settings.json 的受控代理地址（优先本地监控桥端口，其次账号专属静态代理）。</summary>
    public static string? ResolveManagedProxyEnvUrl(string? dedicatedProxyAddress = null)
    {
        if (Proxy?.State == ProxyState.Started && Proxy.ActiveRelayPort is int runningPort and > 0)
            return $"http://127.0.0.1:{runningPort}";

        if (Config?.Proxy?.Enabled == true)
            return $"http://127.0.0.1:{Config.Proxy.EffectiveLocalRelayPort}";

        if (!string.IsNullOrWhiteSpace(dedicatedProxyAddress)
            && ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out var parsed, out _)
            && parsed is not null)
        {
            return parsed.NormalizedEnvUrl;
        }

        return null;
    }

    /// <summary>
    /// 通用切号联动热切进程代理上游（一账号一静态出口，供 Claude Code / Codex / Cursor / Devin 共享）：
    /// 若进程代理运行中，调用 ProxyController.SwitchUpstream 零内核空窗原地切换本地中转桥目标并断开旧长连接。
    /// </summary>
    public static (bool Switched, string Summary) ApplyAccountDedicatedUpstreamIfNeeded(
        string? dedicatedProxyAddress,
        string logTag = "accounts")
    {
        if (Proxy is null || Proxy.State != ProxyState.Started)
            return (false, "进程代理未运行");

        try
        {
            if (!string.IsNullOrWhiteSpace(dedicatedProxyAddress)
                && ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out var dp, out _)
                && dp is not null)
            {
                var target = new UpstreamSettings(dp.Host, dp.Port, dp.Username, dp.Password, dp.Scheme);
                Proxy.SwitchUpstream(target);
                return (true, $"专属出口 {dp.DisplaySummary}");
            }

            var globalCfg = Config?.Proxy?.Upstream;
            if (globalCfg is not null && !string.IsNullOrWhiteSpace(globalCfg.Host) && globalCfg.Port is > 0 and <= 65535)
            {
                var globalUp = new UpstreamSettings(
                    globalCfg.Host.Trim(), globalCfg.Port,
                    globalCfg.Username ?? "", globalCfg.Password ?? "",
                    string.IsNullOrWhiteSpace(globalCfg.Type) ? "socks5" : globalCfg.Type);
                Proxy.SwitchUpstream(globalUp);
                return (true, $"全局出口 {globalUp.NormalizedScheme.ToUpperInvariant()} {globalUp.Host}:{globalUp.Port}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[{logTag}] 切号联动热切上游出口失败：{ex.Message}");
            return (false, $"切换出口失败：{ex.Message}");
        }

        return (false, "保持当前出口");
    }

    /// <summary>
    /// 切号联动热切进程代理上游（一账号一静态出口）：
    /// 若进程代理运行中，调用 ProxyController.SwitchUpstream 零内核空窗原地切换本地中转桥目标并断开旧长连接。
    /// </summary>
    public static (bool Switched, string Summary) ApplyClaudeAccountUpstreamIfNeeded(string? dedicatedProxyAddress)
        => ApplyAccountDedicatedUpstreamIfNeeded(dedicatedProxyAddress, "claude-code");

    /// <summary>切换本程序自身出站代理模式（system | upstream | direct）并立即持久化与热生效。</summary>
    public static void SetSelfProxyMode(string mode)
    {
        Config.Proxy.SetSelfProxyMode(mode);
        SaveConfig();
    }

    /// <summary>构建遵循 SelfProxyMode 配置的 OAuth 客户端。</summary>
    public static OAuthService BuildOAuthService() => new(GetSelfProxyOptions());

    /// <summary>退出前统一释放代理、统计定时器与 HTTP 连接池（带超时保护，绝不卡死退出）。</summary>
    public static void ShutdownAll(int proxyStopTimeoutMs = 3000)
    {
        // 退出前让页面里的脚本实例自行清理，否则页面的调用会一直等到超时
        EnhancementHost? enhancement = EnhancementHost;
        EnhancementHost = null;
        if (enhancement is not null)
        {
            try
            {
                var disposeTask = Task.Run(() => enhancement.DisposeAsync().AsTask());
                if (!disposeTask.Wait(4000))
                    AppLog.Warn("停止增强宿主超过 4000ms，继续退出流程");
            }
            catch (Exception ex) { AppLog.Warn($"退出停止增强宿主异常：{ex.Message}"); }
        }

        try { TrafficStats?.Dispose(); } catch { }
        try { TrafficHistory?.Flush(Config?.General?.EffectiveDataRetentionDays ?? 30); } catch { }

        if (Proxy is not null && Proxy.State != ProxyState.Stopped)
        {
            try
            {
                var stopTask = Task.Run(() =>
                {
                    try { Proxy.Stop(); }
                    catch (Exception ex) { AppLog.Warn($"退出停止代理异常：{ex.Message}"); }
                });
                if (!stopTask.Wait(proxyStopTimeoutMs))
                    AppLog.Warn($"停止进程代理超过 {proxyStopTimeoutMs}ms，继续退出流程");
            }
            catch { /* ignore */ }
        }

        try { GoogleApiClientFactory.Shutdown(); } catch { }
    }

    private static QuotaRefresher BuildRefresher() => new(GetSelfProxyOptions());
}
