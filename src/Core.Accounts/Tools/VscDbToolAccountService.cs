using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Io;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Tools.ClaudeCode;
using Microsoft.Data.Sqlite;

namespace Core.Accounts.Tools;

/// <summary>
/// 通用 VS Code / Electron 系 AI 工具（Cursor / Devin / Windsurf）本地账号快照与机器指纹服务：
/// 1. 仅从 state.vscdb ItemTable 精准提取与替换认证相关键值子集，100% 保留用户的聊天历史、工作区与扩展设置；
/// 2. 所有 SQLite 连接显式设置 Pooling = false，读写完毕立即释放文件锁，确保客户端随后可无缝重启；
/// 3. 为每个账号分配独立 DeviceProfile 机器指纹（同步写入 storage.json 与 state.vscdb telemetry.serviceMachineId）；
/// 4. 针对 Cursor 额外支持直接粘贴/导入标准 JSON 令牌，针对 Devin / Windsurf 自动解析套餐、邮箱与余量信息。
/// </summary>
public sealed class VscDbToolAccountService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Regex EmailRegex = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);

    private readonly VscDbToolAccountSpec _spec;
    private readonly string _toolDataDir;
    private readonly string? _globalStorageDirOverride;
    private readonly object _gate = new();

    public VscDbToolAccountService(
        VscDbToolAccountSpec spec,
        string toolDataDirectory,
        string? globalStorageDirectoryOverride = null)
    {
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _toolDataDir = toolDataDirectory;
        _globalStorageDirOverride = globalStorageDirectoryOverride;
    }

    public VscDbToolAccountSpec Spec => _spec;
    public string ToolId => _spec.ToolId;
    public string ToolDataDirectory => _toolDataDir;
    public string AccountsConfigPath => Path.Combine(_toolDataDir, "vscdb-accounts.json");

    public static IReadOnlyList<string> SupportedToolIds { get; } =
    [
        ToolPluginRegistry.CursorId,
        ToolPluginRegistry.DevinId,
        ToolPluginRegistry.WindsurfId,
    ];

    public static bool IsSupportedTool(string? toolId)
        => !string.IsNullOrWhiteSpace(toolId)
           && SupportedToolIds.Any(id => string.Equals(id, toolId.Trim(), StringComparison.OrdinalIgnoreCase));

    public static VscDbToolAccountSpec? GetSpecForTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        return toolId.Trim().ToLowerInvariant() switch
        {
            ToolPluginRegistry.CursorId => new VscDbToolAccountSpec(
                ToolId: ToolPluginRegistry.CursorId,
                DisplayName: "Cursor",
                AppDataFolderNames: ["Cursor"],
                AuthKeyExactMatches:
                [
                    "cursorAuth/accessToken",
                    "cursorAuth/refreshToken",
                    "cursorAuth/cachedEmail",
                    "cursorAuth/cachedSignUpType",
                    "cursorAuth/stripeMembershipType",
                    "cursorAuth/stripeSubscriptionStatus",
                ],
                AuthKeyPrefixes: ["cursorAuth/", "cursor/auth"],
                AuthKeySubstrings: ["\"cursor.auth\"", "cursorAuth"],
                SupportsJsonTokenImport: true),

            ToolPluginRegistry.DevinId => new VscDbToolAccountSpec(
                ToolId: ToolPluginRegistry.DevinId,
                DisplayName: "Devin",
                AppDataFolderNames: ["Devin"],
                AuthKeyExactMatches:
                [
                    "windsurfAuthStatus",
                    "codeium.windsurf-auth",
                    "codeium.windsurf-windsurf_auth",
                ],
                AuthKeyPrefixes:
                [
                    "windsurf_auth",
                    "windsurf.reactSettings.cachedPlanInfoData",
                ],
                AuthKeySubstrings:
                [
                    "\"extensionId\":\"codeium.windsurf-auth\"",
                    "windsurf_auth.sessions",
                    "\"extensionId\":\"devin",
                ],
                SupportsJsonTokenImport: false),

            ToolPluginRegistry.WindsurfId => new VscDbToolAccountSpec(
                ToolId: ToolPluginRegistry.WindsurfId,
                DisplayName: "Windsurf",
                AppDataFolderNames: ["Windsurf"],
                AuthKeyExactMatches:
                [
                    "windsurfAuthStatus",
                    "codeium.windsurf-auth",
                    "codeium.windsurf-windsurf_auth",
                ],
                AuthKeyPrefixes:
                [
                    "windsurf_auth",
                    "windsurf.reactSettings.cachedPlanInfoData",
                ],
                AuthKeySubstrings:
                [
                    "\"extensionId\":\"codeium.windsurf-auth\"",
                    "windsurf_auth.sessions",
                ],
                SupportsJsonTokenImport: false),

            _ => null,
        };
    }

    public static VscDbToolAccountService? CreateForTool(
        string toolId,
        string toolDataDirectory,
        string? globalStorageDirectoryOverride = null)
    {
        var spec = GetSpecForTool(toolId);
        return spec is null ? null : new VscDbToolAccountService(spec, toolDataDirectory, globalStorageDirectoryOverride);
    }

    public static string FormatShortFingerprint(string? machineId)
    {
        if (string.IsNullOrWhiteSpace(machineId)) return "未生成";
        var s = machineId.Trim();
        return s.Length >= 12 ? $"{s[..8]}…{s[^4..]}" : s;
    }

    public bool IsAuthKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        foreach (var exact in _spec.AuthKeyExactMatches)
        {
            if (string.Equals(key, exact, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var prefix in _spec.AuthKeyPrefixes)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var sub in _spec.AuthKeySubstrings)
        {
            if (key.Contains(sub, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (key.StartsWith("secret://", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(_spec.ToolId, ToolPluginRegistry.CursorId, StringComparison.OrdinalIgnoreCase)
                && key.Contains("cursor", StringComparison.OrdinalIgnoreCase))
                return true;
            if ((string.Equals(_spec.ToolId, ToolPluginRegistry.DevinId, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(_spec.ToolId, ToolPluginRegistry.WindsurfId, StringComparison.OrdinalIgnoreCase))
                && (key.Contains("windsurf-auth", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("codeium", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("devin", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public string? ResolveGlobalStorageDirectory(string? executablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(_globalStorageDirOverride))
            return _globalStorageDirOverride;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var parent = Path.GetDirectoryName(executablePath.Trim().Trim('"'));
            if (!string.IsNullOrEmpty(parent))
                candidates.Add(Path.Combine(parent, "data", "user-data", "User", "globalStorage"));
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var folder in _spec.AppDataFolderNames)
            candidates.Add(Path.Combine(appData, folder, "User", "globalStorage"));

        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "state.vscdb")))
                return dir;
        }
        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir))
                return dir;
        }

        return candidates.FirstOrDefault();
    }

    public VscDbToolAccountSettings LoadSettings()
    {
        lock (_gate)
        {
            VscDbToolAccountSettings? cfg = null;
            if (File.Exists(AccountsConfigPath))
            {
                try
                {
                    cfg = JsonSerializer.Deserialize<VscDbToolAccountSettings>(
                        File.ReadAllText(AccountsConfigPath), JsonOptions);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[{_spec.ToolId}] 读取账号配置失败，使用默认值：{ex.Message}");
                }
            }
            cfg ??= new VscDbToolAccountSettings { ToolId = _spec.ToolId };
            cfg.EnsureDefaults(_spec.ToolId);
            return cfg;
        }
    }

    public void SaveSettings(VscDbToolAccountSettings settings)
    {
        settings.EnsureDefaults(_spec.ToolId);
        lock (_gate)
        {
            SaveSettingsLocked(settings);
        }
    }

    /// <summary>只读探测当前本机 state.vscdb 与 storage.json 的登录态及机器指纹（绝不抛异常，无连接池句柄残留）。</summary>
    public VscDbCurrentAccountInfo InspectCurrentAccountState(string? executablePath = null)
    {
        lock (_gate)
        {
            try
            {
                var gsDir = ResolveGlobalStorageDirectory(executablePath);
                var dbPath = string.IsNullOrWhiteSpace(gsDir) ? null : Path.Combine(gsDir, "state.vscdb");
                var storagePath = string.IsNullOrWhiteSpace(gsDir) ? null : Path.Combine(gsDir, "storage.json");

                string? activeMachineId = ReadMachineIdSafe(storagePath);

                if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                {
                    return new VscDbCurrentAccountInfo(
                        IsDatabaseFound: false,
                        HasActiveSession: false,
                        ModeDisplay: "未发现数据目录",
                        PrimaryIdentity: $"未检测到 {_spec.DisplayName} 的 state.vscdb 数据库",
                        DetailSummary: $"请先启动并登录一次 {_spec.DisplayName}，随后点击「刷新」并捕获当前登录态。",
                        StatusKind: "muted",
                        Email: null,
                        PlanTier: null,
                        QuotaSummary: null,
                        ActiveMachineId: activeMachineId,
                        GlobalStorageDirectory: gsDir);
                }

                var authItems = ReadAuthItemsFromDb(dbPath);
                var parsed = ParseIdentityFromAuthItems(authItems);

                if (!parsed.HasSession)
                {
                    return new VscDbCurrentAccountInfo(
                        IsDatabaseFound: true,
                        HasActiveSession: false,
                        ModeDisplay: "未登录",
                        PrimaryIdentity: $"{_spec.DisplayName} 本地尚未登录账号",
                        DetailSummary: $"已定位数据库（{dbPath}），但未读取到有效登录会话。请先在客户端登录，再点击「保存当前登录态」。",
                        StatusKind: "warning",
                        Email: null,
                        PlanTier: null,
                        QuotaSummary: null,
                        ActiveMachineId: activeMachineId,
                        GlobalStorageDirectory: gsDir);
                }

                string tier = string.IsNullOrWhiteSpace(parsed.PlanTier) ? "已登录" : parsed.PlanTier!;
                string identity = !string.IsNullOrWhiteSpace(parsed.Email)
                    ? parsed.Email!
                    : (!string.IsNullOrWhiteSpace(parsed.DisplayLabel) ? parsed.DisplayLabel! : $"已登录 {_spec.DisplayName} 账号");
                string fpPart = !string.IsNullOrWhiteSpace(activeMachineId)
                    ? $" · 指纹：{FormatShortFingerprint(activeMachineId)}"
                    : " · 指纹：待隔离";
                string detail = $"已捕获认证键 {authItems.Count} 项"
                    + (string.IsNullOrWhiteSpace(parsed.QuotaSummary) ? "" : $" · {parsed.QuotaSummary}")
                    + fpPart;

                return new VscDbCurrentAccountInfo(
                    IsDatabaseFound: true,
                    HasActiveSession: true,
                    ModeDisplay: tier,
                    PrimaryIdentity: identity,
                    DetailSummary: detail,
                    StatusKind: "success",
                    Email: parsed.Email,
                    PlanTier: parsed.PlanTier,
                    QuotaSummary: parsed.QuotaSummary,
                    ActiveMachineId: activeMachineId,
                    GlobalStorageDirectory: gsDir);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[{_spec.ToolId}] 探测本地账号状态失败：{ex.Message}");
                return new VscDbCurrentAccountInfo(
                    IsDatabaseFound: false,
                    HasActiveSession: false,
                    ModeDisplay: "读取异常",
                    PrimaryIdentity: $"读取 {_spec.DisplayName} 本地会话失败",
                    DetailSummary: ex.Message,
                    StatusKind: "warning",
                    Email: null,
                    PlanTier: null,
                    QuotaSummary: null,
                    ActiveMachineId: null,
                    GlobalStorageDirectory: null);
            }
        }
    }

    /// <summary>捕获本机当前 state.vscdb 的认证键子集与设备指纹，保存为可一键切换的账号快照。</summary>
    public (bool Success, string Message, VscDbAccountSnapshot? Snapshot) CaptureCurrentAccount(
        string? customLabel = null,
        string? dedicatedProxyAddress = null,
        string? executablePath = null)
    {
        if (!ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out _, out var proxyErr))
            return (false, $"专属静态代理格式有误：{proxyErr}", null);

        lock (_gate)
        {
            var gsDir = ResolveGlobalStorageDirectory(executablePath);
            var dbPath = string.IsNullOrWhiteSpace(gsDir) ? null : Path.Combine(gsDir, "state.vscdb");
            var storagePath = string.IsNullOrWhiteSpace(gsDir) ? null : Path.Combine(gsDir, "storage.json");

            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return (false, $"未检测到 {_spec.DisplayName} 的 state.vscdb，请先启动并登录客户端", null);

            Dictionary<string, string> authItems;
            try
            {
                authItems = ReadAuthItemsFromDb(dbPath);
            }
            catch (Exception ex)
            {
                return (false, $"读取 {_spec.DisplayName} 数据库失败：{ex.Message}", null);
            }

            var parsed = ParseIdentityFromAuthItems(authItems);
            if (!parsed.HasSession || authItems.Count == 0)
                return (false, $"未检测到本机 {_spec.DisplayName} 有效登录态，请先在客户端完成登录后再保存", null);

            var cfg = LoadSettings();
            var email = parsed.Email ?? "";
            var fallbackName = !string.IsNullOrWhiteSpace(email)
                ? email
                : (!string.IsNullOrWhiteSpace(parsed.DisplayLabel) ? parsed.DisplayLabel! : $"{_spec.DisplayName} 账号 {cfg.Accounts.Count + 1}");
            var label = !string.IsNullOrWhiteSpace(customLabel) ? customLabel.Trim() : fallbackName;

            var existing = !string.IsNullOrWhiteSpace(email)
                ? cfg.Accounts.FirstOrDefault(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))
                : cfg.Accounts.FirstOrDefault(a => string.Equals(a.Label, label, StringComparison.OrdinalIgnoreCase));

            var otherUsedMachines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var acc in cfg.Accounts)
            {
                if (existing is not null && ReferenceEquals(acc, existing)) continue;
                if (!string.IsNullOrWhiteSpace(acc.DeviceProfile?.MachineId))
                    otherUsedMachines.Add(acc.DeviceProfile!.MachineId);
            }

            DeviceProfile? currentLocalProfile = ReadDeviceProfileSafe(storagePath);

            DeviceProfile ResolveUniqueDeviceProfile(DeviceProfile? preferred)
            {
                if (preferred is not null && !string.IsNullOrWhiteSpace(preferred.MachineId)
                    && !otherUsedMachines.Contains(preferred.MachineId))
                    return preferred;
                if (currentLocalProfile is not null && !string.IsNullOrWhiteSpace(currentLocalProfile.MachineId)
                    && !otherUsedMachines.Contains(currentLocalProfile.MachineId))
                    return currentLocalProfile;

                DeviceProfile fresh;
                do
                {
                    fresh = DeviceFingerprintService.Generate();
                } while (otherUsedMachines.Contains(fresh.MachineId));
                return fresh;
            }

            VscDbAccountSnapshot snap;
            if (existing is not null)
            {
                existing.Label = label;
                if (!string.IsNullOrWhiteSpace(email)) existing.Email = email;
                if (!string.IsNullOrWhiteSpace(parsed.PlanTier)) existing.PlanTier = parsed.PlanTier!;
                if (!string.IsNullOrWhiteSpace(parsed.QuotaSummary)) existing.QuotaSummary = parsed.QuotaSummary!;
                existing.AuthItems = authItems;
                existing.DeviceProfile = ResolveUniqueDeviceProfile(existing.DeviceProfile);
                if (dedicatedProxyAddress is not null)
                    existing.DedicatedProxyAddress = string.IsNullOrWhiteSpace(dedicatedProxyAddress) ? null : dedicatedProxyAddress.Trim();
                existing.SavedAt = DateTimeOffset.UtcNow;
                snap = existing;
            }
            else
            {
                snap = new VscDbAccountSnapshot
                {
                    Id = $"{_spec.ToolId}-" + Guid.NewGuid().ToString("N")[..8],
                    Label = label,
                    Email = email,
                    PlanTier = string.IsNullOrWhiteSpace(parsed.PlanTier) ? "ACCOUNT" : parsed.PlanTier!,
                    QuotaSummary = parsed.QuotaSummary ?? "",
                    AuthItems = authItems,
                    DeviceProfile = ResolveUniqueDeviceProfile(null),
                    DedicatedProxyAddress = string.IsNullOrWhiteSpace(dedicatedProxyAddress) ? null : dedicatedProxyAddress.Trim(),
                    SavedAt = DateTimeOffset.UtcNow,
                };
                cfg.Accounts.Add(snap);
            }

            cfg.ActiveAccountId = snap.Id;
            SaveSettingsLocked(cfg);
            return (true,
                $"已保存 {_spec.DisplayName} 账号快照「{snap.Label}」（提取 {authItems.Count} 项认证键 · 独立指纹 {FormatShortFingerprint(snap.DeviceProfile?.MachineId)}）",
                snap);
        }
    }

    /// <summary>
    /// 导入 JSON 账号数据：
    /// 1. 支持导入本软件导出的标准备份快照 JSON（含 authItems）；
    /// 2. 针对 Cursor 额外支持社区常见的扁平 Token JSON（{ email, accessToken, refreshToken, membershipType } 单对象或数组）。
    /// </summary>
    public (bool Success, int ImportedCount, int UpdatedCount, string Message) ImportFromJsonText(
        string? rawJson,
        string? defaultDedicatedProxy = null)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return (false, 0, 0, "请先粘贴或选择 JSON 内容");
        if (!ClaudeDedicatedProxyParser.TryParse(defaultDedicatedProxy, out _, out var proxyErr))
            return (false, 0, 0, $"专属静态代理格式有误：{proxyErr}");

        var parsedDrafts = ParseImportJsonDrafts(rawJson);
        if (parsedDrafts.Count == 0)
        {
            var hint = _spec.SupportsJsonTokenImport
                ? "未解析到有效的 Cursor 账号（需要包含 accessToken/refreshToken 或 authItems 备份结构）"
                : $"未解析到有效的 {_spec.DisplayName} 快照备份（需要包含 authItems 键值对）";
            return (false, 0, 0, hint);
        }

        lock (_gate)
        {
            var cfg = LoadSettings();
            int imported = 0, updated = 0;
            string? cleanProxy = string.IsNullOrWhiteSpace(defaultDedicatedProxy) ? null : defaultDedicatedProxy.Trim();

            var usedMachines = new HashSet<string>(
                cfg.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.DeviceProfile?.MachineId)).Select(a => a.DeviceProfile!.MachineId),
                StringComparer.OrdinalIgnoreCase);

            foreach (var draft in parsedDrafts)
            {
                var existing = !string.IsNullOrWhiteSpace(draft.Email)
                    ? cfg.Accounts.FirstOrDefault(a => string.Equals(a.Email, draft.Email, StringComparison.OrdinalIgnoreCase))
                    : null;

                if (existing is not null)
                {
                    if (!string.IsNullOrWhiteSpace(draft.Label)) existing.Label = draft.Label;
                    if (!string.IsNullOrWhiteSpace(draft.PlanTier)) existing.PlanTier = draft.PlanTier;
                    if (!string.IsNullOrWhiteSpace(draft.QuotaSummary)) existing.QuotaSummary = draft.QuotaSummary;
                    existing.AuthItems = draft.AuthItems;
                    if (string.IsNullOrWhiteSpace(existing.DedicatedProxyAddress))
                        existing.DedicatedProxyAddress = draft.DedicatedProxyAddress ?? cleanProxy;
                    existing.SavedAt = DateTimeOffset.UtcNow;
                    updated++;
                }
                else
                {
                    var fp = draft.DeviceProfile;
                    if (fp is null || string.IsNullOrWhiteSpace(fp.MachineId) || !usedMachines.Add(fp.MachineId))
                    {
                        do
                        {
                            fp = DeviceFingerprintService.Generate();
                        } while (!usedMachines.Add(fp.MachineId));
                    }

                    cfg.Accounts.Add(new VscDbAccountSnapshot
                    {
                        Id = $"{_spec.ToolId}-" + Guid.NewGuid().ToString("N")[..8],
                        Label = string.IsNullOrWhiteSpace(draft.Label)
                            ? (!string.IsNullOrWhiteSpace(draft.Email) ? draft.Email : $"{_spec.DisplayName} 账号 {cfg.Accounts.Count + 1}")
                            : draft.Label,
                        Email = draft.Email,
                        PlanTier = string.IsNullOrWhiteSpace(draft.PlanTier) ? "ACCOUNT" : draft.PlanTier,
                        QuotaSummary = draft.QuotaSummary,
                        AuthItems = draft.AuthItems,
                        DeviceProfile = fp,
                        DedicatedProxyAddress = draft.DedicatedProxyAddress ?? cleanProxy,
                        SavedAt = DateTimeOffset.UtcNow,
                    });
                    imported++;
                }
            }

            SaveSettingsLocked(cfg);
            return (true, imported, updated,
                updated == 0
                    ? $"成功导入 {imported} 个 {_spec.DisplayName} 账号快照"
                    : $"导入完成：新增 {imported} 个，更新 {updated} 个 {_spec.DisplayName} 账号快照");
        }
    }

    /// <summary>
    /// 一键切换账号（事务级仅替换认证键，100% 保留本地聊天记录与编辑器配置，并切换独立机器指纹）：
    /// 调用前请先通过进程协调器安全关闭运行中的目标桌面客户端以释放 SQLite 文件锁。
    /// </summary>
    public (bool Success, string Message) SwitchAccount(string snapshotId, string? executablePath = null)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.Accounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, $"未找到该 {_spec.DisplayName} 账号快照");
            if (snap.AuthItems is null || snap.AuthItems.Count == 0)
                return (false, "该快照不包含任何认证凭据键，无法切换");

            var gsDir = ResolveGlobalStorageDirectory(executablePath);
            if (string.IsNullOrWhiteSpace(gsDir))
                return (false, $"无法定位 {_spec.DisplayName} 的 globalStorage 数据目录");

            var dbPath = Path.Combine(gsDir, "state.vscdb");
            var storagePath = Path.Combine(gsDir, "storage.json");
            if (!File.Exists(dbPath))
                return (false, $"未找到 {_spec.DisplayName} 的 state.vscdb（{dbPath}），请先安装并打开一次客户端");

            try
            {
                snap.DeviceProfile ??= DeviceFingerprintService.Generate();

                // 1. 事务级精准替换 ItemTable 认证键子集（Pooling = false 确保零句柄残留）
                var connStr = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                }.ToString();

                using (var conn = new SqliteConnection(connStr))
                {
                    conn.Open();
                    using (var pragma = new SqliteCommand("PRAGMA busy_timeout = 3000", conn))
                        pragma.ExecuteNonQuery();

                    using var tx = conn.BeginTransaction();

                    // 先查出当前数据库里所有命中认证规则的旧键，精准删除（绝不动聊天历史与工作区键）
                    var keysToRemove = new List<string>();
                    using (var selectCmd = new SqliteCommand("SELECT key FROM ItemTable", conn, tx))
                    using (var reader = selectCmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var k = reader.IsDBNull(0) ? null : reader.GetString(0);
                            if (k is not null && IsAuthKey(k))
                                keysToRemove.Add(k);
                        }
                    }

                    foreach (var k in keysToRemove)
                    {
                        using var delCmd = new SqliteCommand("DELETE FROM ItemTable WHERE key = @k", conn, tx);
                        delCmd.Parameters.AddWithValue("@k", k);
                        delCmd.ExecuteNonQuery();
                    }

                    // 写入目标账号快照的认证键值
                    foreach (var (k, v) in snap.AuthItems)
                    {
                        using var insCmd = new SqliteCommand("INSERT OR REPLACE INTO ItemTable (key, value) VALUES (@k, @v)", conn, tx);
                        insCmd.Parameters.AddWithValue("@k", k);
                        insCmd.Parameters.AddWithValue("@v", v);
                        insCmd.ExecuteNonQuery();
                    }

                    // 同步写入 serviceMachineId 匹配新机器指纹
                    using (var fpCmd = new SqliteCommand("INSERT OR REPLACE INTO ItemTable (key, value) VALUES ('telemetry.serviceMachineId', @v)", conn, tx))
                    {
                        fpCmd.Parameters.AddWithValue("@v", snap.DeviceProfile.DevDeviceId);
                        fpCmd.ExecuteNonQuery();
                    }

                    tx.Commit();
                }

                // 2. 同步写入 storage.json 机器指纹（复用既有 DeviceFingerprintService 原子写入逻辑）
                Directory.CreateDirectory(gsDir);
                DeviceFingerprintService.WriteTo(storagePath, snap.DeviceProfile);

                cfg.ActiveAccountId = snap.Id;
                SaveSettingsLocked(cfg);

                return (true, $"已切换 {_spec.DisplayName} 至「{snap.Label}」（写入 {snap.AuthItems.Count} 项认证键 · 指纹 {FormatShortFingerprint(snap.DeviceProfile.MachineId)}）");
            }
            catch (Exception ex)
            {
                AppLog.Error($"[{_spec.ToolId}] 切换账号失败：{ex.Message}", ex);
                return (false, $"切换 {_spec.DisplayName} 账号失败：{ex.Message}");
            }
        }
    }

    public (bool Success, string Message, string? NewMachineId) RegenerateAccountFingerprint(string snapshotId, string? executablePath = null)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.Accounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该账号快照", null);

            var used = new HashSet<string>(
                cfg.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.DeviceProfile?.MachineId)).Select(a => a.DeviceProfile!.MachineId),
                StringComparer.OrdinalIgnoreCase);

            DeviceProfile fresh;
            do
            {
                fresh = DeviceFingerprintService.Generate();
            } while (!used.Add(fresh.MachineId));

            snap.DeviceProfile = fresh;
            SaveSettingsLocked(cfg);

            bool isActive = string.Equals(cfg.ActiveAccountId, snap.Id, StringComparison.OrdinalIgnoreCase);
            if (isActive)
            {
                var gsDir = ResolveGlobalStorageDirectory(executablePath);
                if (!string.IsNullOrWhiteSpace(gsDir))
                {
                    var storagePath = Path.Combine(gsDir, "storage.json");
                    if (File.Exists(storagePath))
                        DeviceFingerprintService.WriteTo(storagePath, fresh);
                }
            }

            return (true,
                $"已为「{snap.Label}」生成新独立机器指纹 {FormatShortFingerprint(fresh.MachineId)}",
                fresh.MachineId);
        }
    }

    public (bool Success, string Message) UpdateAccountDedicatedProxy(string snapshotId, string? rawProxyAddress)
    {
        if (!ClaudeDedicatedProxyParser.TryParse(rawProxyAddress, out var parsed, out var err))
            return (false, err ?? "专属代理格式无效");

        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.Accounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该账号快照");

            snap.DedicatedProxyAddress = string.IsNullOrWhiteSpace(rawProxyAddress) ? null : rawProxyAddress.Trim();
            SaveSettingsLocked(cfg);
            return (true, parsed is null
                ? $"已取消「{snap.Label}」专属静态出口（切号时将跟随全局代理出口）"
                : $"已为「{snap.Label}」绑定专属静态出口：{parsed.DisplaySummary}");
        }
    }

    public bool DeleteAccount(string snapshotId)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            int removed = cfg.Accounts.RemoveAll(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            if (string.Equals(cfg.ActiveAccountId, snapshotId, StringComparison.OrdinalIgnoreCase))
                cfg.ActiveAccountId = null;
            SaveSettingsLocked(cfg);
            return true;
        }
    }

    public string ExportBackupJson()
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            return JsonSerializer.Serialize(cfg, JsonOptions);
        }
    }

    private Dictionary<string, string> ReadAuthItemsFromDb(string dbPath)
    {
        var items = new Dictionary<string, string>(StringComparer.Ordinal);
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();
        using var pragma = new SqliteCommand("PRAGMA busy_timeout = 2000", conn);
        pragma.ExecuteNonQuery();

        using var cmd = new SqliteCommand("SELECT key, value FROM ItemTable", conn);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            var key = reader.GetString(0);
            if (!IsAuthKey(key)) continue;
            var val = reader.IsDBNull(1) ? "" : reader.GetValue(1)?.ToString() ?? "";
            items[key] = val;
        }

        return items;
    }

    private (bool HasSession, string? Email, string? DisplayLabel, string? PlanTier, string? QuotaSummary) ParseIdentityFromAuthItems(
        IReadOnlyDictionary<string, string> items)
    {
        if (items.Count == 0)
            return (false, null, null, null, null);

        if (string.Equals(_spec.ToolId, ToolPluginRegistry.CursorId, StringComparison.OrdinalIgnoreCase))
        {
            items.TryGetValue("cursorAuth/cachedEmail", out var email);
            items.TryGetValue("cursorAuth/stripeMembershipType", out var membership);
            items.TryGetValue("cursorAuth/accessToken", out var at);
            items.TryGetValue("cursorAuth/refreshToken", out var rt);

            bool hasSession = !string.IsNullOrWhiteSpace(at)
                || !string.IsNullOrWhiteSpace(rt)
                || !string.IsNullOrWhiteSpace(email);
            string? plan = string.IsNullOrWhiteSpace(membership) ? null : membership.Trim().ToUpperInvariant();
            return (hasSession, string.IsNullOrWhiteSpace(email) ? null : email.Trim(), email?.Trim(), plan, null);
        }

        // Devin / Windsurf (Codeium 认证体系)
        string? detectedEmail = null;
        string? detectedLabel = null;
        string? detectedPlan = null;
        string? quotaSummary = null;
        bool hasCreds = false;

        if (items.TryGetValue("windsurfAuthStatus", out var statusRaw) && !string.IsNullOrWhiteSpace(statusRaw))
        {
            try
            {
                var statusObj = JsonNode.Parse(statusRaw) as JsonObject;
                var apiKey = ReadJsonStr(statusObj, "apiKey");
                var protoB64 = ReadJsonStr(statusObj, "userStatusProtoBinaryBase64");
                if (!string.IsNullOrWhiteSpace(apiKey) || !string.IsNullOrWhiteSpace(protoB64))
                    hasCreds = true;

                if (!string.IsNullOrWhiteSpace(protoB64))
                {
                    try
                    {
                        var bytes = Convert.FromBase64String(protoB64);
                        detectedEmail = TryExtractEmailFromProtobuf(bytes);
                        if (string.IsNullOrWhiteSpace(detectedEmail))
                        {
                            var ascii = Encoding.UTF8.GetString(bytes);
                            var m = EmailRegex.Match(ascii);
                            if (m.Success) detectedEmail = m.Value;
                        }
                    }
                    catch { /* ignore */ }
                }
            }
            catch { /* ignore */ }
        }

        foreach (var (k, v) in items)
        {
            if (k.StartsWith("secret://", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                hasCreds = true;

            if (k.StartsWith("windsurf_auth-", StringComparison.OrdinalIgnoreCase)
                && !k.EndsWith("-usages", StringComparison.OrdinalIgnoreCase))
            {
                var userSuffix = k["windsurf_auth-".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(userSuffix))
                    detectedLabel ??= userSuffix;
            }

            if (k.StartsWith("windsurf.reactSettings.cachedPlanInfoData", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(v))
            {
                try
                {
                    var planObj = JsonNode.Parse(v) as JsonObject;
                    var planName = ReadJsonStr(planObj, "planName") ?? ReadJsonStr(planObj, "teamsTier");
                    var identityText = ReadJsonStr(planObj, "accountIdentityText");
                    if (!string.IsNullOrWhiteSpace(planName))
                        detectedPlan ??= planName.ToUpperInvariant();
                    if (!string.IsNullOrWhiteSpace(identityText))
                    {
                        if (identityText.Contains('@')) detectedEmail ??= identityText;
                        else detectedLabel ??= identityText;
                    }

                    var qParts = new List<string>();
                    if (TryReadJsonNumber(planObj, "remainingMessages", out var remMsg)
                        && TryReadJsonNumber(planObj, "totalMessages", out var totMsg) && totMsg > 0)
                    {
                        qParts.Add($"消息余量 {remMsg:0}/{totMsg:0}");
                    }
                    if (TryReadJsonNumber(planObj, "remainingFlexCredits", out var flex) && flex >= 0)
                    {
                        qParts.Add($"Flex {flex:0.##}");
                    }
                    if (qParts.Count > 0)
                        quotaSummary ??= string.Join(" · ", qParts);
                }
                catch { /* ignore */ }
            }
        }

        return (hasCreds || !string.IsNullOrWhiteSpace(detectedEmail), detectedEmail, detectedLabel, detectedPlan, quotaSummary);
    }

    private List<VscDbAccountSnapshot> ParseImportJsonDrafts(string rawJson)
    {
        var list = new List<VscDbAccountSnapshot>();
        try
        {
            var trimmed = rawJson.Trim().TrimStart('\uFEFF');
            using var doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            CollectImportElements(doc.RootElement, list);
        }
        catch { /* ignore */ }
        return list;
    }

    private void CollectImportElements(JsonElement el, List<VscDbAccountSnapshot> list)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                CollectImportElements(item, list);
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;

        if (TryGetProp(el, "accounts", out var accountsArr) && accountsArr.ValueKind == JsonValueKind.Array)
        {
            CollectImportElements(accountsArr, list);
            return;
        }

        // 1. 本软件快照备份格式（含 authItems 字典）
        if (TryGetProp(el, "authItems", out var authItemsEl) && authItemsEl.ValueKind == JsonValueKind.Object)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in authItemsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    dict[prop.Name] = prop.Value.GetString() ?? "";
            }
            if (dict.Count > 0)
            {
                var parsed = ParseIdentityFromAuthItems(dict);
                var email = GetElStr(el, "email") ?? parsed.Email ?? "";
                var label = GetElStr(el, "label") ?? parsed.DisplayLabel ?? email;
                var plan = GetElStr(el, "planTier", "plan") ?? parsed.PlanTier ?? "ACCOUNT";
                var quota = GetElStr(el, "quotaSummary") ?? parsed.QuotaSummary ?? "";
                var proxy = GetElStr(el, "dedicatedProxyAddress");

                DeviceProfile? fp = null;
                if (TryGetProp(el, "deviceProfile", out var fpEl) && fpEl.ValueKind == JsonValueKind.Object)
                {
                    var m = GetElStr(fpEl, "machineId");
                    var mac = GetElStr(fpEl, "macMachineId");
                    var dev = GetElStr(fpEl, "devDeviceId");
                    var sqm = GetElStr(fpEl, "sqmId");
                    if (!string.IsNullOrWhiteSpace(m) && !string.IsNullOrWhiteSpace(dev))
                        fp = new DeviceProfile(m, mac ?? "", dev, sqm ?? "");
                }

                list.Add(new VscDbAccountSnapshot
                {
                    Label = label,
                    Email = email,
                    PlanTier = plan.ToUpperInvariant(),
                    QuotaSummary = quota,
                    AuthItems = dict,
                    DeviceProfile = fp,
                    DedicatedProxyAddress = proxy,
                });
            }
            return;
        }

        // 2. Cursor 扁平 JSON 令牌导入（{ email, accessToken, refreshToken, membershipType }）
        if (_spec.SupportsJsonTokenImport
            && string.Equals(_spec.ToolId, ToolPluginRegistry.CursorId, StringComparison.OrdinalIgnoreCase))
        {
            var at = GetElStr(el, "accessToken", "access_token", "token", "cursorAuth/accessToken");
            var rt = GetElStr(el, "refreshToken", "refresh_token", "cursorAuth/refreshToken");
            var email = GetElStr(el, "email", "cachedEmail", "cursorAuth/cachedEmail");
            var membership = GetElStr(el, "membershipType", "stripeMembershipType", "plan", "tier", "cursorAuth/stripeMembershipType");
            var signUpType = GetElStr(el, "signUpType", "cachedSignUpType", "cursorAuth/cachedSignUpType") ?? "Auth_0";
            var label = GetElStr(el, "label", "remark", "note");
            var proxy = GetElStr(el, "dedicatedProxyAddress", "proxy");

            if (!string.IsNullOrWhiteSpace(at) || !string.IsNullOrWhiteSpace(rt))
            {
                var dict = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cursorAuth/cachedSignUpType"] = signUpType,
                };
                if (!string.IsNullOrWhiteSpace(at)) dict["cursorAuth/accessToken"] = at;
                if (!string.IsNullOrWhiteSpace(rt)) dict["cursorAuth/refreshToken"] = rt;
                if (!string.IsNullOrWhiteSpace(email)) dict["cursorAuth/cachedEmail"] = email;
                if (!string.IsNullOrWhiteSpace(membership)) dict["cursorAuth/stripeMembershipType"] = membership;

                list.Add(new VscDbAccountSnapshot
                {
                    Label = label ?? email ?? "Cursor 导入账号",
                    Email = email ?? "",
                    PlanTier = string.IsNullOrWhiteSpace(membership) ? "CURSOR" : membership.ToUpperInvariant(),
                    AuthItems = dict,
                    DedicatedProxyAddress = proxy,
                });
            }
        }
    }

    private void SaveSettingsLocked(VscDbToolAccountSettings cfg)
    {
        cfg.EnsureDefaults(_spec.ToolId);
        Directory.CreateDirectory(_toolDataDir);
        AtomicFile.WriteText(AccountsConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
    }

    private static DeviceProfile? ReadDeviceProfileSafe(string? storageJsonPath)
    {
        if (string.IsNullOrWhiteSpace(storageJsonPath) || !File.Exists(storageJsonPath)) return null;
        try
        {
            var exact = DeviceFingerprintService.ReadFrom(storageJsonPath);
            if (exact is not null) return exact;

            var node = JsonNode.Parse(File.ReadAllText(storageJsonPath)) as JsonObject;
            if (node is null) return null;
            var telemetry = node["telemetry"] as JsonObject;
            string? Get(string key) => ReadJsonStr(telemetry, key) ?? ReadJsonStr(node, $"telemetry.{key}");

            var machineId = Get("machineId");
            var devId = Get("devDeviceId");
            if (string.IsNullOrWhiteSpace(machineId) && string.IsNullOrWhiteSpace(devId)) return null;

            var generated = DeviceFingerprintService.Generate();
            return new DeviceProfile(
                MachineId: machineId ?? generated.MachineId,
                MacMachineId: Get("macMachineId") ?? generated.MacMachineId,
                DevDeviceId: devId ?? generated.DevDeviceId,
                SqmId: Get("sqmId") ?? generated.SqmId);
        }
        catch { return null; }
    }

    private static string? ReadMachineIdSafe(string? storageJsonPath)
        => ReadDeviceProfileSafe(storageJsonPath)?.MachineId;

    private static string? ReadJsonStr(JsonObject? obj, string key)
        => obj?[key] is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static bool TryReadJsonNumber(JsonObject? obj, string key, out double val)
    {
        val = 0;
        if (obj?[key] is not JsonValue v) return false;
        if (v.TryGetValue(out double d)) { val = d; return true; }
        if (v.TryGetValue(out long l)) { val = l; return true; }
        return false;
    }

    private static string? TryExtractEmailFromProtobuf(byte[] data, int depth = 0)
    {
        if (data.Length == 0 || depth > 4) return null;
        int pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out ulong tag)) break;
            int wireType = (int)(tag & 0x7);
            if (tag >> 3 == 0) break;

            switch (wireType)
            {
                case 0: // varint
                    if (!TryReadVarint(data, ref pos, out _)) return null;
                    break;
                case 1: // 64-bit
                    if (pos + 8 > data.Length) return null;
                    pos += 8;
                    break;
                case 2: // length-delimited (string / embedded message)
                    if (!TryReadVarint(data, ref pos, out ulong lenU) || lenU > (ulong)(data.Length - pos)) return null;
                    int len = (int)lenU;
                    if (len > 0)
                    {
                        var slice = data.AsSpan(pos, len);
                        var text = Encoding.UTF8.GetString(slice);
                        if (text.Length is >= 5 and <= 254 && !text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                        {
                            var m = EmailRegex.Match(text);
                            if (m.Success && m.Length == text.Length)
                                return text;
                        }
                        var nested = TryExtractEmailFromProtobuf(slice.ToArray(), depth + 1);
                        if (!string.IsNullOrWhiteSpace(nested))
                            return nested;
                    }
                    pos += len;
                    break;
                case 5: // 32-bit
                    if (pos + 4 > data.Length) return null;
                    pos += 4;
                    break;
                default:
                    return null;
            }
        }
        return null;
    }

    private static bool TryReadVarint(byte[] data, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < data.Length && shift < 64)
        {
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetElStr(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetProp(obj, n, out var val) && val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return null;
    }
}
