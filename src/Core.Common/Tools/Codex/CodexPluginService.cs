using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Common.Io;
using Core.Common.Logging;
using Core.Common.Tools.ClaudeCode;

namespace Core.Common.Tools.Codex;

/// <summary>
/// OpenAI Codex 官方账号插件核心服务：
/// 1. 仅管理官方 ChatGPT / OpenAI OAuth 凭据（~/.codex/auth.json）与独立设备指纹（~/.codex/installation_id）；
/// 2. 对 ~/.codex/config.toml 严格只读展示 model / model_provider 摘要，绝不篡改或覆盖用户配置；
/// 3. 支持 CLIProxyAPI (CPA) 等全格式 JSON 批量导入与双向导出；
/// 4. 切换账号时自动保留本机既有的 login_owner_id（避免跨机导入凭据被 Codex Desktop 校验拒绝）；
/// 5. 支持在 ~/.codex/.env 中无损锁定托管代理环境变量（完整保留 AITOOL_API_KEY 等非代理变量，卸载无痕还原）。
/// </summary>
public sealed class CodexPluginService
{
    public const string OfficialOAuthIssuer = "https://auth.openai.com";
    public const string OfficialOAuthClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly string[] ManagedProxyEnvKeys =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
    ];

    private readonly string _toolDataDir;
    private readonly string _codexUserDir;
    private readonly object _gate = new();

    public CodexPluginService(string toolDataDirectory, string? codexUserDirectoryOverride = null)
    {
        _toolDataDir = toolDataDirectory;
        _codexUserDir = !string.IsNullOrWhiteSpace(codexUserDirectoryOverride)
            ? codexUserDirectoryOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    public string ToolDataDirectory => _toolDataDir;
    public string CodexUserDirectory => _codexUserDir;
    public string CodexAuthPath => Path.Combine(_codexUserDir, "auth.json");
    public string CodexInstallationIdPath => Path.Combine(_codexUserDir, "installation_id");
    public string CodexConfigTomlPath => Path.Combine(_codexUserDir, "config.toml");
    public string CodexEnvPath => Path.Combine(_codexUserDir, ".env");
    public string AccountsConfigPath => Path.Combine(_toolDataDir, "codex-accounts.json");
    public string ProxyEnvBackupPath => Path.Combine(_toolDataDir, "proxy-env-backup.json");

    public static string GenerateInstallationId() => Guid.NewGuid().ToString("D").ToLowerInvariant();

    public static bool IsValidInstallationId(string? value)
        => !string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out _);

    public static string FormatShortFingerprint(string? installationId)
    {
        if (string.IsNullOrWhiteSpace(installationId)) return "未生成";
        var s = installationId.Trim();
        return s.Length >= 12 ? $"{s[..8]}…{s[^4..]}" : s;
    }

    public CodexAccountSettings LoadSettings()
    {
        lock (_gate)
        {
            CodexAccountSettings? cfg = null;
            if (File.Exists(AccountsConfigPath))
            {
                try
                {
                    cfg = JsonSerializer.Deserialize<CodexAccountSettings>(
                        File.ReadAllText(AccountsConfigPath), JsonOptions);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[codex] 读取账号配置失败，使用默认值：{ex.Message}");
                }
            }
            cfg ??= new CodexAccountSettings();
            cfg.EnsureDefaults();
            return cfg;
        }
    }

    public void SaveSettings(CodexAccountSettings settings)
    {
        settings.EnsureDefaults();
        lock (_gate)
        {
            Directory.CreateDirectory(_toolDataDir);
            AtomicFile.WriteText(AccountsConfigPath, JsonSerializer.Serialize(settings, JsonOptions));
        }
    }

    /// <summary>只读探测本机 ~/.codex 当前账号登录态、设备指纹及 config.toml 顶层只读路由信息（绝不抛异常）。</summary>
    public CodexCurrentAccountInfo InspectCurrentAccountState()
    {
        lock (_gate)
        {
            try
            {
                string? activeInstallationId = ReadInstallationIdSafe();
                string? configRouteSummary = ReadOnlyConfigRouteSummary();

                if (!File.Exists(CodexAuthPath))
                {
                    return new CodexCurrentAccountInfo(
                        ModeDisplay: "未登录",
                        PrimaryIdentity: "尚未检测到 ~/.codex/auth.json 官方凭据",
                        DetailSummary: "请点击右侧「CLI 登录」完成官方认证，或直接导入 CPA / auth.json 凭据文件。",
                        StatusKind: "warning",
                        HasOfficialCredentials: false,
                        IsApiKeyMode: false,
                        Email: null,
                        PlanType: null,
                        AccountId: null,
                        ActiveInstallationId: activeInstallationId,
                        ReadOnlyConfigRouteSummary: configRouteSummary);
                }

                var (root, parseError) = TryReadJsonObject(CodexAuthPath);
                if (parseError is not null)
                {
                    return new CodexCurrentAccountInfo(
                        ModeDisplay: "本地配置异常",
                        PrimaryIdentity: "无法解析本机 ~/.codex/auth.json",
                        DetailSummary: $"读取凭据文件遇到格式异常（文件可能受透明加密保护或已损坏）：{parseError}",
                        StatusKind: "warning",
                        HasOfficialCredentials: false,
                        IsApiKeyMode: false,
                        Email: null,
                        PlanType: null,
                        AccountId: null,
                        ActiveInstallationId: activeInstallationId,
                        ReadOnlyConfigRouteSummary: configRouteSummary);
                }

                string? authMode = SafeString(root["auth_mode"]);
                string? apiKey = SafeString(root["OPENAI_API_KEY"]);
                var tokens = root["tokens"] as JsonObject;
                string? idToken = SafeString(tokens?["id_token"]);
                string? accessToken = SafeString(tokens?["access_token"]);
                string? refreshToken = SafeString(tokens?["refresh_token"]);
                string? accountId = SafeString(tokens?["account_id"]);

                bool hasOAuthTokens = !string.IsNullOrWhiteSpace(accessToken)
                    || !string.IsNullOrWhiteSpace(refreshToken)
                    || !string.IsNullOrWhiteSpace(idToken);

                if (hasOAuthTokens)
                {
                    var claims = CodexJwtClaimsParser.Parse(idToken, accessToken);
                    var email = claims.Email;
                    var plan = string.IsNullOrWhiteSpace(claims.PlanType) ? "OFFICIAL" : claims.PlanType;
                    var effectiveAccountId = !string.IsNullOrWhiteSpace(accountId) ? accountId : claims.AccountId;
                    string identity = !string.IsNullOrWhiteSpace(email)
                        ? email
                        : (!string.IsNullOrWhiteSpace(effectiveAccountId) ? $"Account {effectiveAccountId}" : "已登录 OpenAI Codex 官方账号");

                    string fpText = IsValidInstallationId(activeInstallationId)
                        ? $" · 指纹：{FormatShortFingerprint(activeInstallationId)}"
                        : " · 指纹：待隔离";
                    string detail = $"套餐：{plan}"
                        + (string.IsNullOrWhiteSpace(claims.OrganizationName) ? "" : $" · 组织：{claims.OrganizationName}")
                        + (!string.IsNullOrWhiteSpace(refreshToken) ? " · Refresh Token 就绪" : " · 仅 Access Token")
                        + fpText;

                    return new CodexCurrentAccountInfo(
                        ModeDisplay: $"官方订阅 ({plan})",
                        PrimaryIdentity: identity,
                        DetailSummary: detail,
                        StatusKind: "success",
                        HasOfficialCredentials: true,
                        IsApiKeyMode: false,
                        Email: email,
                        PlanType: plan,
                        AccountId: effectiveAccountId,
                        ActiveInstallationId: activeInstallationId,
                        ReadOnlyConfigRouteSummary: configRouteSummary);
                }

                if (!string.IsNullOrWhiteSpace(apiKey) || string.Equals(authMode, "apikey", StringComparison.OrdinalIgnoreCase))
                {
                    return new CodexCurrentAccountInfo(
                        ModeDisplay: "API Key 模式",
                        PrimaryIdentity: "当前 ~/.codex/auth.json 使用 OPENAI_API_KEY",
                        DetailSummary: "本模块专注管理官方 ChatGPT OAuth 账号；切入下方官方账号后将切换为 chatgpt OAuth 认证模式。",
                        StatusKind: "info",
                        HasOfficialCredentials: false,
                        IsApiKeyMode: true,
                        Email: null,
                        PlanType: "APIKEY",
                        AccountId: null,
                        ActiveInstallationId: activeInstallationId,
                        ReadOnlyConfigRouteSummary: configRouteSummary);
                }

                return new CodexCurrentAccountInfo(
                    ModeDisplay: "未登录",
                    PrimaryIdentity: "~/.codex/auth.json 未包含有效 OAuth 凭据",
                    DetailSummary: "请使用「CLI 登录」或导入 CPA / auth.json 凭据。",
                    StatusKind: "warning",
                    HasOfficialCredentials: false,
                    IsApiKeyMode: false,
                    Email: null,
                    PlanType: null,
                    AccountId: null,
                    ActiveInstallationId: activeInstallationId,
                    ReadOnlyConfigRouteSummary: configRouteSummary);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[codex] 探测本机账号状态失败：{ex.Message}");
                return new CodexCurrentAccountInfo(
                    ModeDisplay: "读取异常",
                    PrimaryIdentity: "读取本机 ~/.codex 配置失败",
                    DetailSummary: ex.Message,
                    StatusKind: "warning",
                    HasOfficialCredentials: false,
                    IsApiKeyMode: false,
                    Email: null,
                    PlanType: null,
                    AccountId: null,
                    ActiveInstallationId: null,
                    ReadOnlyConfigRouteSummary: null);
            }
        }
    }

    /// <summary>捕获本机当前 ~/.codex/auth.json 官方登录态并分配独立 installation_id 设备指纹。</summary>
    public (bool Success, string Message, CodexOfficialAccountSnapshot? Snapshot) CaptureCurrentOfficialAccount(
        string? customLabel = null,
        string? dedicatedProxyAddress = null)
    {
        lock (_gate)
        {
            if (!File.Exists(CodexAuthPath))
                return (false, "未找到 ~/.codex/auth.json，请先通过 Codex CLI / Desktop 登录官方账号", null);

            var (root, parseError) = TryReadJsonObject(CodexAuthPath);
            if (parseError is not null)
                return (false, $"无法解析 ~/.codex/auth.json：{parseError}", null);

            var tokens = root["tokens"] as JsonObject;
            string? idToken = SafeString(tokens?["id_token"]);
            string? accessToken = SafeString(tokens?["access_token"]);
            string? refreshToken = SafeString(tokens?["refresh_token"]);
            string? accountId = SafeString(tokens?["account_id"]);
            string? lastRefresh = SafeString(root["last_refresh"]);

            if (string.IsNullOrWhiteSpace(idToken) && string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
                return (false, "当前 ~/.codex/auth.json 中未检测到官方 OAuth tokens，请先登录 ChatGPT 官方账号", null);

            var claims = CodexJwtClaimsParser.Parse(idToken, accessToken);
            var entry = new CodexImportEntry(
                IdToken: idToken,
                AccessToken: accessToken,
                RefreshToken: refreshToken,
                Email: claims.Email,
                UserName: claims.Name,
                PlanType: claims.PlanType,
                AccountId: !string.IsNullOrWhiteSpace(accountId) ? accountId : claims.AccountId,
                OrganizationName: claims.OrganizationName,
                SubscriptionActiveUntil: claims.SubscriptionActiveUntil,
                LastRefresh: lastRefresh,
                AccessTokenExpiresAt: claims.ExpiresAt,
                Label: string.IsNullOrWhiteSpace(customLabel) ? null : customLabel.Trim(),
                DeviceInstallationId: ReadInstallationIdSafe(),
                DedicatedProxyAddress: string.IsNullOrWhiteSpace(dedicatedProxyAddress) ? null : dedicatedProxyAddress.Trim());

            var cfg = LoadSettings();
            var saved = UpsertAccountLocked(cfg, entry, inheritMachineInstallationId: true, setAsActive: true);
            SaveSettingsLocked(cfg);
            return (true, $"已保存 Codex 官方账号「{saved.Label}」（独立指纹 {FormatShortFingerprint(saved.DeviceInstallationId)}）", saved);
        }
    }

    /// <summary>从 CPA / 官方 auth.json / 备份 JSON 文本批量导入 Codex 官方账号（支持单条、数组与多段 JSON）。</summary>
    public (bool Success, int ImportedCount, int UpdatedCount, string Message) ImportFromJsonText(
        string? rawJson,
        string? defaultDedicatedProxy = null)
    {
        if (!ClaudeDedicatedProxyParser.TryParse(defaultDedicatedProxy, out _, out var proxyErr))
            return (false, 0, 0, $"专属静态代理格式有误：{proxyErr}");

        var entries = CodexAccountImportParser.ParseEntries(rawJson);
        if (entries.Count == 0)
            return (false, 0, 0, "未从 JSON 中识别到有效的 Codex 官方凭据（需要包含 refresh_token / access_token / id_token，支持 CPA 与官方 auth.json 格式）");

        lock (_gate)
        {
            var cfg = LoadSettings();
            int imported = 0;
            int updated = 0;
            string? cleanDefaultProxy = string.IsNullOrWhiteSpace(defaultDedicatedProxy) ? null : defaultDedicatedProxy.Trim();

            foreach (var rawEntry in entries)
            {
                var entry = string.IsNullOrWhiteSpace(rawEntry.DedicatedProxyAddress) && !string.IsNullOrWhiteSpace(cleanDefaultProxy)
                    ? rawEntry with { DedicatedProxyAddress = cleanDefaultProxy }
                    : rawEntry;

                bool existed = FindExistingAccount(cfg, entry) is not null;
                UpsertAccountLocked(cfg, entry, inheritMachineInstallationId: false, setAsActive: false);
                if (existed) updated++;
                else imported++;
            }

            SaveSettingsLocked(cfg);
            string msg = updated == 0
                ? $"成功导入 {imported} 个 Codex 官方账号（已自动分配独立设备指纹）"
                : $"导入完成：新增 {imported} 个，更新 {updated} 个 Codex 官方账号";
            return (true, imported, updated, msg);
        }
    }

    /// <summary>将已刷新令牌后的账号写回持久化配置；若该账号恰好是当前激活账号，同步刷新本机 ~/.codex/auth.json。</summary>
    public void SaveRefreshedSnapshot(CodexOfficialAccountSnapshot updated)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var idx = cfg.OfficialAccounts.FindIndex(a => string.Equals(a.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                cfg.OfficialAccounts[idx] = updated;
            }
            else
            {
                cfg.OfficialAccounts.Add(updated);
            }
            SaveSettingsLocked(cfg);

            if (string.Equals(cfg.ActiveAccountId, updated.Id, StringComparison.OrdinalIgnoreCase) && File.Exists(CodexAuthPath))
            {
                try
                {
                    WriteCanonicalAuthJsonLocked(updated);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[codex] 刷新令牌后同步写入 ~/.codex/auth.json 失败：{ex.Message}");
                }
            }
        }
    }

    /// <summary>一键切换本机 Codex 官方账号：写入标准 auth.json（保留本机 login_owner_id）、切换独立 installation_id 与 .env 代理锁定。</summary>
    public (bool Success, string Message) SwitchOfficialAccount(string snapshotId, string? managedProxyEnvUrl = null)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该 Codex 官方账号");

            try
            {
                Directory.CreateDirectory(_codexUserDir);

                if (!IsValidInstallationId(snap.DeviceInstallationId))
                    snap.DeviceInstallationId = GenerateInstallationId();

                // 1. 原子写入规范官方 ~/.codex/auth.json（自动保留本机既有 login_owner_id，绝不覆盖 config.toml）
                WriteCanonicalAuthJsonLocked(snap);

                // 2. 原子写入独立 36 位 UUID 设备指纹到 ~/.codex/installation_id
                AtomicFile.WriteText(CodexInstallationIdPath, snap.DeviceInstallationId!);

                // 3. 按开关无损锁定或还原 ~/.codex/.env 代理环境变量（保留 AITOOL_API_KEY 等非代理变量）
                string? effectiveProxy = !string.IsNullOrWhiteSpace(managedProxyEnvUrl)
                    ? managedProxyEnvUrl.Trim()
                    : (ClaudeDedicatedProxyParser.TryParse(snap.DedicatedProxyAddress, out var dp, out _) && dp is not null
                        ? dp.NormalizedEnvUrl
                        : null);

                if (cfg.LockOfficialProxyEnv && !string.IsNullOrWhiteSpace(effectiveProxy))
                    ApplyManagedProxyEnvInDotEnvLocked(effectiveProxy);
                else if (!cfg.LockOfficialProxyEnv && File.Exists(ProxyEnvBackupPath))
                    RestoreManagedProxyEnvInDotEnvLocked();

                cfg.ActiveAccountId = snap.Id;
                SaveSettingsLocked(cfg);

                return (true, $"已切换为 Codex 官方账号「{snap.Label}」（独立指纹 {FormatShortFingerprint(snap.DeviceInstallationId)}）");
            }
            catch (Exception ex)
            {
                AppLog.Error($"[codex] 切换官方账号失败：{ex.Message}", ex);
                return (false, $"切换账号失败：{ex.Message}");
            }
        }
    }

    /// <summary>按 LockOfficialProxyEnv 开关同步或无痕还原 ~/.codex/.env 中的代理环境变量。</summary>
    public void SyncOfficialProxyEnv(string? managedProxyEnvUrl)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            if (!cfg.LockOfficialProxyEnv || string.IsNullOrWhiteSpace(managedProxyEnvUrl))
            {
                if (File.Exists(ProxyEnvBackupPath))
                    RestoreManagedProxyEnvInDotEnvLocked();
                return;
            }

            Directory.CreateDirectory(_codexUserDir);
            ApplyManagedProxyEnvInDotEnvLocked(managedProxyEnvUrl.Trim());
        }
    }

    /// <summary>插件卸载时的无痕清理：按备份还原 ~/.codex/.env 原始代理变量（绝不误删非代理配置）。</summary>
    public void RestoreProxyEnvForUninstall()
    {
        lock (_gate)
        {
            if (File.Exists(ProxyEnvBackupPath))
                RestoreManagedProxyEnvInDotEnvLocked();
        }
    }

    public (bool Success, string Message, string? NewInstallationId) RegenerateAccountFingerprint(string snapshotId)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该官方账号", null);

            var used = new HashSet<string>(
                cfg.OfficialAccounts.Where(a => IsValidInstallationId(a.DeviceInstallationId)).Select(a => a.DeviceInstallationId!),
                StringComparer.OrdinalIgnoreCase);

            string fresh;
            do
            {
                fresh = GenerateInstallationId();
            } while (!used.Add(fresh));

            snap.DeviceInstallationId = fresh;
            SaveSettingsLocked(cfg);

            bool isActive = string.Equals(cfg.ActiveAccountId, snap.Id, StringComparison.OrdinalIgnoreCase);
            if (isActive)
            {
                Directory.CreateDirectory(_codexUserDir);
                AtomicFile.WriteText(CodexInstallationIdPath, fresh);
            }

            return (true,
                isActive
                    ? $"已为「{snap.Label}」重置独立指纹 {FormatShortFingerprint(fresh)} 并写入 ~/.codex/installation_id"
                    : $"已为「{snap.Label}」生成新独立指纹 {FormatShortFingerprint(fresh)}（切到此账号时生效）",
                fresh);
        }
    }

    public (bool Success, string Message) UpdateAccountDedicatedProxy(string snapshotId, string? rawProxyAddress)
    {
        if (!ClaudeDedicatedProxyParser.TryParse(rawProxyAddress, out var parsed, out var err))
            return (false, err ?? "专属代理格式无效");

        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该官方账号");

            snap.DedicatedProxyAddress = string.IsNullOrWhiteSpace(rawProxyAddress) ? null : rawProxyAddress.Trim();
            SaveSettingsLocked(cfg);
            return (true, parsed is null
                ? $"已取消「{snap.Label}」专属静态出口（切号时将跟随全局代理出口）"
                : $"已为「{snap.Label}」绑定专属静态出口：{parsed.DisplaySummary}");
        }
    }

    public bool DeleteOfficialAccount(string snapshotId)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            int removed = cfg.OfficialAccounts.RemoveAll(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            if (string.Equals(cfg.ActiveAccountId, snapshotId, StringComparison.OrdinalIgnoreCase))
                cfg.ActiveAccountId = null;
            SaveSettingsLocked(cfg);
            return true;
        }
    }

    /// <summary>导出为 CLIProxyAPI (CPA) 兼容 JSON（指定单个 ID 导出单对象，否则导出全部账号的 JSON 数组）。</summary>
    public string ExportAsCpaJson(string? singleAccountId = null)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            if (!string.IsNullOrWhiteSpace(singleAccountId))
            {
                var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, singleAccountId, StringComparison.OrdinalIgnoreCase));
                return snap is null ? "{}" : BuildCpaJsonObject(snap).ToJsonString(JsonOptions);
            }

            var arr = new JsonArray();
            foreach (var acc in cfg.OfficialAccounts)
                arr.Add(BuildCpaJsonObject(acc));
            return arr.ToJsonString(JsonOptions);
        }
    }

    private static JsonObject BuildCpaJsonObject(CodexOfficialAccountSnapshot acc)
    {
        var obj = new JsonObject
        {
            ["type"] = "codex",
            ["email"] = acc.Email ?? "",
            ["account_id"] = acc.AccountId ?? "",
            ["plan_type"] = (acc.PlanType ?? "official").ToLowerInvariant(),
            ["id_token"] = acc.IdToken ?? "",
            ["access_token"] = acc.AccessToken ?? "",
            ["refresh_token"] = acc.RefreshToken ?? "",
            ["last_refresh"] = string.IsNullOrWhiteSpace(acc.LastRefresh)
                ? acc.SavedAt.ToUniversalTime().ToString("O")
                : acc.LastRefresh,
        };
        if (acc.AccessTokenExpiresAt.HasValue)
            obj["expired"] = acc.AccessTokenExpiresAt.Value.ToUniversalTime().ToString("O");
        return obj;
    }

    private void WriteCanonicalAuthJsonLocked(CodexOfficialAccountSnapshot snap)
    {
        string? existingLocalLoginOwnerId = null;
        if (File.Exists(CodexAuthPath))
        {
            var (existingRoot, parseErr) = TryReadJsonObject(CodexAuthPath);
            if (parseErr is not null)
            {
                // 发现损坏/加密原文件，写入前自动备份保护
                BackupCorruptFileSafe(CodexAuthPath);
            }
            else
            {
                existingLocalLoginOwnerId = SafeString(existingRoot["tokens"]?["login_owner_id"]);
            }
        }

        var tokensObj = new JsonObject
        {
            ["id_token"] = snap.IdToken ?? "",
            ["access_token"] = snap.AccessToken ?? "",
            ["refresh_token"] = snap.RefreshToken ?? "",
            ["oauth_provenance"] = new JsonObject
            {
                ["issuer"] = OfficialOAuthIssuer,
                ["client_id"] = OfficialOAuthClientId,
            },
        };

        if (!string.IsNullOrWhiteSpace(existingLocalLoginOwnerId))
            tokensObj["login_owner_id"] = existingLocalLoginOwnerId;

        if (!string.IsNullOrWhiteSpace(snap.AccountId))
            tokensObj["account_id"] = snap.AccountId;

        var authRoot = new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = tokensObj,
            ["last_refresh"] = string.IsNullOrWhiteSpace(snap.LastRefresh)
                ? DateTimeOffset.UtcNow.ToString("O")
                : snap.LastRefresh,
        };

        AtomicFile.WriteText(CodexAuthPath, authRoot.ToJsonString(JsonOptions));
    }

    private CodexOfficialAccountSnapshot UpsertAccountLocked(
        CodexAccountSettings cfg,
        CodexImportEntry entry,
        bool inheritMachineInstallationId,
        bool setAsActive)
    {
        var existing = FindExistingAccount(cfg, entry);
        var otherUsedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var acc in cfg.OfficialAccounts)
        {
            if (existing is not null && ReferenceEquals(acc, existing)) continue;
            if (IsValidInstallationId(acc.DeviceInstallationId))
                otherUsedIds.Add(acc.DeviceInstallationId!);
        }

        string ResolveUniqueInstallationId(string? preferred)
        {
            if (IsValidInstallationId(preferred) && !otherUsedIds.Contains(preferred!))
                return preferred!.Trim().ToLowerInvariant();
            string fresh;
            do
            {
                fresh = GenerateInstallationId();
            } while (otherUsedIds.Contains(fresh));
            return fresh;
        }

        string email = entry.Email ?? "";
        string defaultLabel = !string.IsNullOrWhiteSpace(entry.Label)
            ? entry.Label!
            : (!string.IsNullOrWhiteSpace(email)
                ? email
                : (!string.IsNullOrWhiteSpace(entry.AccountId)
                    ? $"Codex ({entry.AccountId[..Math.Min(8, entry.AccountId.Length)]})"
                    : $"Codex 官方账号 {cfg.OfficialAccounts.Count + 1}"));

        CodexOfficialAccountSnapshot snap;
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(entry.Label))
                existing.Label = entry.Label!;
            if (!string.IsNullOrWhiteSpace(email))
                existing.Email = email;
            if (!string.IsNullOrWhiteSpace(entry.UserName))
                existing.UserName = entry.UserName!;
            if (!string.IsNullOrWhiteSpace(entry.PlanType))
                existing.PlanType = entry.PlanType!.ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(entry.AccountId))
                existing.AccountId = entry.AccountId!;
            if (!string.IsNullOrWhiteSpace(entry.OrganizationName))
                existing.OrganizationName = entry.OrganizationName!;
            if (!string.IsNullOrWhiteSpace(entry.SubscriptionActiveUntil))
                existing.SubscriptionActiveUntil = entry.SubscriptionActiveUntil;
            if (!string.IsNullOrWhiteSpace(entry.IdToken))
                existing.IdToken = entry.IdToken;
            if (!string.IsNullOrWhiteSpace(entry.AccessToken))
                existing.AccessToken = entry.AccessToken;
            if (!string.IsNullOrWhiteSpace(entry.RefreshToken))
                existing.RefreshToken = entry.RefreshToken;
            if (!string.IsNullOrWhiteSpace(entry.LastRefresh))
                existing.LastRefresh = entry.LastRefresh;
            if (entry.AccessTokenExpiresAt.HasValue)
                existing.AccessTokenExpiresAt = entry.AccessTokenExpiresAt;

            // 保留原有独立指纹与专属代理（不因重复导入而冲掉）
            existing.DeviceInstallationId = ResolveUniqueInstallationId(existing.DeviceInstallationId);
            if (string.IsNullOrWhiteSpace(existing.DedicatedProxyAddress) && !string.IsNullOrWhiteSpace(entry.DedicatedProxyAddress))
                existing.DedicatedProxyAddress = entry.DedicatedProxyAddress;

            existing.SavedAt = DateTimeOffset.UtcNow;
            snap = existing;
        }
        else
        {
            string? preferredFp = inheritMachineInstallationId
                ? entry.DeviceInstallationId
                : (IsValidInstallationId(entry.DeviceInstallationId) ? entry.DeviceInstallationId : null);

            snap = new CodexOfficialAccountSnapshot
            {
                Id = "cdx-" + Guid.NewGuid().ToString("N")[..8],
                Label = defaultLabel,
                Email = email,
                UserName = entry.UserName ?? "",
                PlanType = string.IsNullOrWhiteSpace(entry.PlanType) ? "OFFICIAL" : entry.PlanType!.ToUpperInvariant(),
                AccountId = entry.AccountId ?? "",
                OrganizationName = entry.OrganizationName ?? "",
                SubscriptionActiveUntil = entry.SubscriptionActiveUntil,
                LastRefresh = entry.LastRefresh ?? DateTimeOffset.UtcNow.ToString("O"),
                AccessTokenExpiresAt = entry.AccessTokenExpiresAt,
                IdToken = entry.IdToken,
                AccessToken = entry.AccessToken,
                RefreshToken = entry.RefreshToken,
                DeviceInstallationId = ResolveUniqueInstallationId(preferredFp),
                DedicatedProxyAddress = entry.DedicatedProxyAddress,
                SavedAt = DateTimeOffset.UtcNow,
            };
            cfg.OfficialAccounts.Add(snap);
        }

        if (setAsActive)
            cfg.ActiveAccountId = snap.Id;

        return snap;
    }

    private static CodexOfficialAccountSnapshot? FindExistingAccount(CodexAccountSettings cfg, CodexImportEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Email))
        {
            var byEmail = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.Email, entry.Email, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null) return byEmail;
        }
        if (!string.IsNullOrWhiteSpace(entry.AccountId))
        {
            var byAcc = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.AccountId, entry.AccountId, StringComparison.OrdinalIgnoreCase));
            if (byAcc is not null) return byAcc;
        }
        if (!string.IsNullOrWhiteSpace(entry.RefreshToken))
        {
            var byRt = cfg.OfficialAccounts.FirstOrDefault(a =>
                string.Equals(a.RefreshToken, entry.RefreshToken, StringComparison.Ordinal));
            if (byRt is not null) return byRt;
        }
        return null;
    }

    private void SaveSettingsLocked(CodexAccountSettings cfg)
    {
        cfg.EnsureDefaults();
        Directory.CreateDirectory(_toolDataDir);
        AtomicFile.WriteText(AccountsConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
    }

    /// <summary>无损在 ~/.codex/.env 锁定代理变量：保留所有非代理行（如 AITOOL_API_KEY、注释等）。</summary>
    private void ApplyManagedProxyEnvInDotEnvLocked(string proxyUrl)
    {
        var lines = File.Exists(CodexEnvPath)
            ? File.ReadAllLines(CodexEnvPath, Encoding.UTF8).ToList()
            : new List<string>();

        var managedSet = new HashSet<string>(ManagedProxyEnvKeys, StringComparer.Ordinal);
        var currentProxyValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var k in ManagedProxyEnvKeys)
            currentProxyValues[k] = null;

        var keptLines = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            if (TryParseEnvLine(line, out var key, out var value) && managedSet.Contains(key))
            {
                currentProxyValues[key] = value;
                continue;
            }
            keptLines.Add(line);
        }

        // 首次接管时记录原始代理环境变量备份
        if (!File.Exists(ProxyEnvBackupPath))
        {
            Directory.CreateDirectory(_toolDataDir);
            var backup = new JsonObject
            {
                ["existed"] = File.Exists(CodexEnvPath),
                ["originalValues"] = JsonSerializer.SerializeToNode(currentProxyValues, JsonOptions),
            };
            AtomicFile.WriteText(ProxyEnvBackupPath, backup.ToJsonString(JsonOptions));
        }

        keptLines.Add($"HTTP_PROXY={proxyUrl}");
        keptLines.Add($"HTTPS_PROXY={proxyUrl}");
        keptLines.Add($"NO_PROXY=localhost,127.0.0.1,::1");

        AtomicFile.WriteText(CodexEnvPath, string.Join(Environment.NewLine, keptLines) + Environment.NewLine);
    }

    /// <summary>按备份无痕还原 ~/.codex/.env 的代理环境变量（绝不误删用户其他自定义环境变量）。</summary>
    private void RestoreManagedProxyEnvInDotEnvLocked()
    {
        try
        {
            if (!File.Exists(ProxyEnvBackupPath)) return;
            var (backupRoot, err) = TryReadJsonObject(ProxyEnvBackupPath);
            if (err is not null)
            {
                TryDeleteFileSafe(ProxyEnvBackupPath);
                return;
            }

            if (File.Exists(CodexEnvPath))
            {
                var lines = File.ReadAllLines(CodexEnvPath, Encoding.UTF8).ToList();
                var managedSet = new HashSet<string>(ManagedProxyEnvKeys, StringComparer.Ordinal);
                var keptLines = new List<string>(lines.Count);

                foreach (var line in lines)
                {
                    if (TryParseEnvLine(line, out var key, out _) && managedSet.Contains(key))
                        continue;
                    keptLines.Add(line);
                }

                if (backupRoot["originalValues"] is JsonObject orig)
                {
                    foreach (var kv in orig)
                    {
                        var val = SafeString(kv.Value);
                        if (val is not null)
                            keptLines.Add($"{kv.Key}={val}");
                    }
                }

                bool existedBefore = backupRoot["existed"] is JsonValue ev && ev.TryGetValue(out bool b) && b;
                if (!existedBefore && keptLines.All(string.IsNullOrWhiteSpace))
                    TryDeleteFileSafe(CodexEnvPath);
                else
                    AtomicFile.WriteText(CodexEnvPath, string.Join(Environment.NewLine, keptLines) + Environment.NewLine);
            }

            TryDeleteFileSafe(ProxyEnvBackupPath);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex] 还原 ~/.codex/.env 代理变量失败：{ex.Message}");
        }
    }

    private static bool TryParseEnvLine(string line, out string key, out string value)
    {
        key = "";
        value = "";
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) return false;
        int eq = trimmed.IndexOf('=');
        if (eq <= 0) return false;
        key = trimmed[..eq].Trim();
        value = trimmed[(eq + 1)..].Trim();
        return key.Length > 0;
    }

    private string? ReadInstallationIdSafe()
    {
        try
        {
            if (!File.Exists(CodexInstallationIdPath)) return null;
            var raw = File.ReadAllText(CodexInstallationIdPath, Encoding.UTF8).Trim();
            return IsValidInstallationId(raw) ? raw.ToLowerInvariant() : null;
        }
        catch { return null; }
    }

    /// <summary>严格只读解析 ~/.codex/config.toml 顶层的 model 与 model_provider（绝不修改文件）。</summary>
    private string? ReadOnlyConfigRouteSummary()
    {
        try
        {
            if (!File.Exists(CodexConfigTomlPath)) return null;
            string? model = null;
            string? provider = null;
            foreach (var rawLine in File.ReadLines(CodexConfigTomlPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
                if (line.StartsWith('[')) break; // 仅扫描顶层表

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line[..eq].Trim();
                var v = StripTomlScalar(line[(eq + 1)..]);
                if (string.Equals(k, "model", StringComparison.Ordinal)) model = v;
                else if (string.Equals(k, "model_provider", StringComparison.Ordinal)) provider = v;
            }

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(provider)) parts.Add($"provider: {provider}");
            if (!string.IsNullOrWhiteSpace(model)) parts.Add($"model: {model}");
            return parts.Count > 0 ? $"config.toml 只读路由（{string.Join(" · ", parts)}，切号不修改）" : null;
        }
        catch
        {
            return null;
        }
    }

    private static string StripTomlScalar(string raw)
    {
        var s = raw.Trim();
        // 去掉行尾注释（简单处理不在引号内的 #）
        bool inDouble = false, inSingle = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '#' && !inDouble && !inSingle)
            {
                s = s[..i].Trim();
                break;
            }
        }
        if ((s.StartsWith('"') && s.EndsWith('"') && s.Length >= 2)
            || (s.StartsWith('\'') && s.EndsWith('\'') && s.Length >= 2))
        {
            return s[1..^1].Trim();
        }
        return s;
    }

    private static (JsonObject Root, string? Error) TryReadJsonObject(string path)
    {
        if (!File.Exists(path)) return (new JsonObject(), null);
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return (new JsonObject(), null);
            if (LooksLikeBinaryOrEncrypted(bytes))
                return (new JsonObject(), $"检测到非文本/加密文件头（0x{bytes[0]:X2}）");

            var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Trim();
            if (string.IsNullOrEmpty(text)) return (new JsonObject(), null);
            var parsed = JsonNode.Parse(text) as JsonObject;
            if (parsed is null) return (new JsonObject(), "JSON 根节点不是对象");
            return (parsed, null);
        }
        catch (Exception ex)
        {
            return (new JsonObject(), ex.Message);
        }
    }

    private static bool LooksLikeBinaryOrEncrypted(byte[] bytes)
    {
        int checkLen = Math.Min(bytes.Length, 64);
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        for (int i = start; i < checkLen; i++)
        {
            byte b = bytes[i];
            if (b == 0x00 || (b < 0x20 && b is not (byte)'\t' and not (byte)'\r' and not (byte)'\n'))
                return true;
        }
        return false;
    }

    private static void BackupCorruptFileSafe(string path)
    {
        try
        {
            var bak = path + ".corrupt.bak";
            if (!File.Exists(bak))
                File.Copy(path, bak, overwrite: false);
        }
        catch { /* ignore */ }
    }

    private static void TryDeleteFileSafe(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore */ }
    }

    private static string? SafeString(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return null;
    }
}
