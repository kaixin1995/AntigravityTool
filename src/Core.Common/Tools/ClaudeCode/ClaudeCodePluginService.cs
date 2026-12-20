using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Common.Tools.ClaudeCode;

/// <summary>
/// Claude Code 插件核心服务：
/// 1. 隔离保存插件专属增强配置与 Provider 预设（data/tools/claude-code/claude-enhancement.json）；
/// 2. 原子托管 ~/.claude/settings.json 的 statusLine 钩子（启用前自动备份原配置，禁用或卸载插件时无痕恢复）；
/// 3. 自动释放零外部依赖的 statusLine 助手脚本（优先毫秒级 Node.js，无 Node 时无缝回落 Windows 原生 PowerShell），
///    在终端底部实时绘制「5H/周余量进度条 + 倒计时 + tok/s + 上下文%」，并同步原子回传 live-telemetry.json 给桌面端；
/// 4. 一键切换官方订阅模式 / 第三方 API Provider 预设（精准更新 ~/.claude/settings.json 的 env 区块）；
/// 5. 解析 ~/.claude/projects/**/*.jsonl 本地会话历史，计算 Token 汇总、估算参考费用与实时速率。
/// </summary>
public sealed class ClaudeCodePluginService
{
    public const string ManagedMarker = "agm-claude-statusline";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _toolDataDir;
    private readonly string _claudeUserDir;
    private readonly object _gate = new();

    public ClaudeCodePluginService(string toolDataDirectory, string? claudeUserDirectoryOverride = null)
    {
        _toolDataDir = toolDataDirectory;
        _claudeUserDir = !string.IsNullOrWhiteSpace(claudeUserDirectoryOverride)
            ? claudeUserDirectoryOverride
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    public string ToolDataDirectory => _toolDataDir;
    public string ClaudeUserDirectory => _claudeUserDir;
    public string ClaudeSettingsPath => Path.Combine(_claudeUserDir, "settings.json");
    public string ClaudeCredentialsPath => Path.Combine(_claudeUserDir, ".credentials.json");
    public string ClaudeGlobalConfigPath => Path.Combine(
        Directory.GetParent(_claudeUserDir)?.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".claude.json");
    public string ClaudeProjectsDirectory => Path.Combine(_claudeUserDir, "projects");
    public string ClaudeStatsigDirectory => Path.Combine(_claudeUserDir, "statsig");
    public string AccountProfilesDirectory => Path.Combine(_toolDataDir, "account-profiles");
    public string EnhancementConfigPath => Path.Combine(_toolDataDir, "claude-enhancement.json");
    public string StatusLineOptionsPath => Path.Combine(_toolDataDir, "statusline-options.json");
    public string StatusLineBackupPath => Path.Combine(_toolDataDir, "statusline-backup.json");
    public string ProxyEnvBackupPath => Path.Combine(_toolDataDir, "proxy-env-backup.json");
    public string LiveTelemetryPath => Path.Combine(_toolDataDir, "live-telemetry.json");
    public string SpeedStatePath => Path.Combine(_toolDataDir, "speed-state.json");
    public string NodeScriptPath => Path.Combine(_toolDataDir, $"{ManagedMarker}.mjs");
    public string PowerShellScriptPath => Path.Combine(_toolDataDir, $"{ManagedMarker}.ps1");

    private static readonly string[] ManagedProxyEnvKeys =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
    ];

    public static string GenerateClaudeDeviceUserId()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string GenerateClaudeAnonymousId()
        => $"claudecode.v1.{Guid.NewGuid():D}";

    public static bool IsValidClaudeDeviceUserId(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static string FormatShortFingerprint(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return "未生成";
        var s = userId.Trim();
        return s.Length >= 12 ? $"{s[..6]}…{s[^4..]}" : s;
    }

    public event Action<ClaudeCodeEnhancementSettings>? SettingsChanged;

    public ClaudeCodeEnhancementSettings LoadSettings()
    {
        lock (_gate)
        {
            ClaudeCodeEnhancementSettings? cfg = null;
            if (File.Exists(EnhancementConfigPath))
            {
                try
                {
                    cfg = JsonSerializer.Deserialize<ClaudeCodeEnhancementSettings>(
                        File.ReadAllText(EnhancementConfigPath), JsonOptions);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[claude-code] 读取增强配置失败，使用默认值：{ex.Message}");
                }
            }
            cfg ??= new ClaudeCodeEnhancementSettings();
            cfg.EnsureDefaults();
            return cfg;
        }
    }

    public void SaveSettings(ClaudeCodeEnhancementSettings settings, bool syncStatusLine = true)
    {
        settings.EnsureDefaults();
        lock (_gate)
        {
            Directory.CreateDirectory(_toolDataDir);
            AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(settings, JsonOptions));
            WriteStatusLineOptionsLocked(settings);
            if (syncStatusLine)
                ApplyStatusLineStateLocked(settings);
        }

        try { SettingsChanged?.Invoke(settings); } catch { /* ignore */ }
    }

    /// <summary>插件卸载或禁用增强时的无痕环境清理：还原 ~/.claude/settings.json 中的原始 statusLine 与托管代理环境变量。</summary>
    public void RestoreStatusLineForUninstall()
    {
        lock (_gate)
        {
            RestoreOriginalStatusLineLocked(restoreManagedProxyEnv: true);
        }
    }

    /// <summary>
    /// 按当前 LockOfficialProxyEnv 开关与受控代理地址，同步或无痕还原 ~/.claude/settings.json 的代理环境变量。
    /// 仅在当前为官方订阅模式且 settings.json 可正常解析时操作。
    /// </summary>
    public void SyncOfficialProxyEnv(string? officialManagedProxyUrl)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var current = InspectCurrentAccountState();
            if (current.IsThirdPartyApiMode)
            {
                if (File.Exists(ProxyEnvBackupPath))
                    RestoreManagedProxyEnvInSettingsFileLocked();
                return;
            }

            if (!cfg.LockOfficialProxyEnv || string.IsNullOrWhiteSpace(officialManagedProxyUrl))
            {
                if (File.Exists(ProxyEnvBackupPath))
                    RestoreManagedProxyEnvInSettingsFileLocked();
                return;
            }

            if (!File.Exists(ClaudeSettingsPath))
            {
                Directory.CreateDirectory(_claudeUserDir);
            }
            var (root, parseError) = TryReadJsonObject(ClaudeSettingsPath);
            if (parseError is not null)
                return;

            var env = root["env"] as JsonObject ?? new JsonObject();
            ApplyManagedProxyEnvLocked(env, officialManagedProxyUrl.Trim());
            root["env"] = env;
            AtomicFile.WriteText(ClaudeSettingsPath, root.ToJsonString(JsonOptions));
        }
    }

    /// <summary>检查当前 ~/.claude/settings.json 是否已挂载本软件的状态栏增强。</summary>
    public (bool IsInstalledInClaude, string CommandSummary) InspectClaudeStatusLineState()
    {
        lock (_gate)
        {
            if (!File.Exists(ClaudeSettingsPath))
                return (false, "尚未发现 ~/.claude/settings.json（启用后将自动创建）");
            try
            {
                var (root, parseError) = TryReadJsonObject(ClaudeSettingsPath);
                if (parseError is not null)
                    return (false, $"无法解析 ~/.claude/settings.json（可能已加密或损坏）：{parseError}");

                if (root["statusLine"] is JsonObject sl)
                {
                    var cmd = SafeString(sl["command"]) ?? "";
                    if (cmd.Contains(ManagedMarker, StringComparison.OrdinalIgnoreCase))
                        return (true, $"已挂载原生 statusLine（{(cmd.Contains(".mjs", StringComparison.OrdinalIgnoreCase) ? "Node 极速引擎" : "PowerShell 原生引擎")}）");
                    if (!string.IsNullOrWhiteSpace(cmd))
                        return (false, $"当前使用用户自定义 statusLine：{cmd}");
                }
                return (false, "当前未配置 statusLine");
            }
            catch (Exception ex)
            {
                return (false, $"读取 ~/.claude/settings.json 失败：{ex.Message}");
            }
        }
    }

    /// <summary>一键切换 Claude Code 的账号/API Provider（原子更新 ~/.claude/settings.json 的全套模型槽位与上下文参数）。</summary>
    public (bool Success, string Message) ApplyProviderProfile(
        ClaudeProviderProfile profile,
        string? officialManagedProxyUrl = null,
        bool preserveExistingTelemetryDisable = false)
    {
        if (profile is null) return (false, "配置档无效");
        lock (_gate)
        {
            try
            {
                var settings = LoadSettings();
                Directory.CreateDirectory(_claudeUserDir);
                var root = PrepareWritableJsonObject(ClaudeSettingsPath);
                var env = root["env"] as JsonObject ?? new JsonObject();

                static void SetOrRemove(JsonObject target, string key, string? val)
                {
                    if (!string.IsNullOrWhiteSpace(val))
                        target[key] = val.Trim();
                    else
                        target.Remove(key);
                }

                bool existingDisableNonessential = SafeString(env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]) == "1";

                if (profile.IsOfficialSubscription)
                {
                    env.Remove("ANTHROPIC_BASE_URL");
                    env.Remove("ANTHROPIC_AUTH_TOKEN");
                    env.Remove("ANTHROPIC_API_KEY");
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(profile.BaseUrl) && string.IsNullOrWhiteSpace(profile.AuthToken))
                        return (false, "自定义 API 配置档至少需要填写 Base URL 或 Auth Token");

                    SetOrRemove(env, "ANTHROPIC_BASE_URL", string.IsNullOrWhiteSpace(profile.BaseUrl)
                        ? null
                        : ClaudeCodeNetworkService.NormalizeBaseUrl(profile.BaseUrl));
                    SetOrRemove(env, "ANTHROPIC_AUTH_TOKEN", profile.AuthToken);
                    env.Remove("ANTHROPIC_API_KEY");
                }

                // 分别模型槽位写入
                var effectivePrimary = profile.ResolveEffectivePrimaryModel();
                SetOrRemove(env, "ANTHROPIC_MODEL", effectivePrimary);
                SetOrRemove(env, "ANTHROPIC_DEFAULT_OPUS_MODEL", profile.OpusModel);
                SetOrRemove(env, "ANTHROPIC_DEFAULT_SONNET_MODEL", profile.SonnetModel);
                SetOrRemove(env, "ANTHROPIC_DEFAULT_HAIKU_MODEL", profile.FastModel);
                SetOrRemove(env, "ANTHROPIC_SMALL_FAST_MODEL", profile.FastModel);
                SetOrRemove(env, "CLAUDE_CODE_SUBAGENT_MODEL", profile.SubagentModel);

                // 上下文压缩、最大输出、思考预算与运行开关
                SetOrRemove(env, "CLAUDE_AUTOCOMPACT_PCT_OVERRIDE",
                    profile.AutoCompactPercent is >= 1 and <= 100 ? profile.AutoCompactPercent.Value.ToString() : null);
                SetOrRemove(env, "CLAUDE_CODE_MAX_OUTPUT_TOKENS",
                    profile.MaxOutputTokens is > 0 ? profile.MaxOutputTokens.Value.ToString() : null);
                SetOrRemove(env, "MAX_THINKING_TOKENS",
                    profile.MaxThinkingTokens is >= 0 ? profile.MaxThinkingTokens.Value.ToString() : null);
                SetOrRemove(env, "API_TIMEOUT_MS",
                    profile.ApiTimeoutMs is > 0 ? profile.ApiTimeoutMs.Value.ToString() : null);

                bool effectiveDisableTraffic = profile.DisableNonessentialTraffic
                    || (preserveExistingTelemetryDisable && profile.IsOfficialSubscription && existingDisableNonessential);
                if (effectiveDisableTraffic)
                {
                    SetOrRemove(env, "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1");
                    SetOrRemove(env, "DISABLE_TELEMETRY", "1");
                    SetOrRemove(env, "DISABLE_ERROR_REPORTING", "1");
                }
                else
                {
                    env.Remove("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC");
                    env.Remove("DISABLE_TELEMETRY");
                    env.Remove("DISABLE_ERROR_REPORTING");
                }
                SetOrRemove(env, "DISABLE_PROMPT_CACHING", profile.DisablePromptCaching ? "1" : null);

                // 官方订阅模式下的应用层代理出口锁定（堵死 npm 版外部终端与重启空窗直连裸奔）；切第三方中转站或关闭开关时无痕还原
                if (profile.IsOfficialSubscription && settings.LockOfficialProxyEnv && !string.IsNullOrWhiteSpace(officialManagedProxyUrl))
                {
                    ApplyManagedProxyEnvLocked(env, officialManagedProxyUrl.Trim());
                }
                else if (!profile.IsOfficialSubscription || !settings.LockOfficialProxyEnv)
                {
                    RestoreManagedProxyEnvLocked(env);
                }

                if (env.Count > 0)
                    root["env"] = env;
                else
                    root.Remove("env");

                // 同步顶层 model 字段（部分版本 Claude Code 也读 settings.json 根节点的 model）
                if (!string.IsNullOrWhiteSpace(effectivePrimary))
                    root["model"] = effectivePrimary;
                else
                    root.Remove("model");

                AtomicFile.WriteText(ClaudeSettingsPath, root.ToJsonString(JsonOptions));

                int idx = settings.Providers.FindIndex(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) settings.Providers[idx] = profile;
                else settings.Providers.Add(profile);
                settings.ActiveProviderId = profile.Id;
                Directory.CreateDirectory(_toolDataDir);
                AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(settings, JsonOptions));

                return (true, $"已切换到「{profile.Name}」（已原子写入 ~/.claude/settings.json）");
            }
            catch (Exception ex)
            {
                AppLog.Error($"[claude-code] 切换 Provider 失败：{ex.Message}", ex);
                return (false, $"切换失败：{ex.Message}");
            }
        }
    }

    /// <summary>从当前 ~/.claude/settings.json 读取正在生效的第三方 API / 模型 / 上下文配置，便于一键导入保存为预设。</summary>
    public ClaudeProviderProfile? ReadActiveEnvAsProfile(string? customName = null)
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(ClaudeSettingsPath)) return null;
                var (root, parseError) = TryReadJsonObject(ClaudeSettingsPath);
                if (parseError is not null) return null;

                var env = root["env"] as JsonObject;
                string? baseUrl = SafeString(env?["ANTHROPIC_BASE_URL"]);
                string? authToken = SafeString(env?["ANTHROPIC_AUTH_TOKEN"])
                                    ?? SafeString(env?["ANTHROPIC_API_KEY"]);
                if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(authToken))
                    return null;

                string? primary = SafeString(env?["ANTHROPIC_MODEL"]) ?? SafeString(root["model"]);
                string contextMode = "default";
                if (!string.IsNullOrWhiteSpace(primary) && primary.Contains("[1m]", StringComparison.OrdinalIgnoreCase))
                {
                    contextMode = "1m";
                    primary = primary.Replace("[1m]", "", StringComparison.OrdinalIgnoreCase)
                                     .Replace("[1M]", "", StringComparison.OrdinalIgnoreCase)
                                     .Trim();
                }

                static int? ParseInt(JsonObject? obj, string key)
                {
                    var s = SafeString(obj?[key]);
                    return int.TryParse(s, out var n) ? n : null;
                }

                string defaultName = "当前导入配置";
                if (!string.IsNullOrWhiteSpace(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
                    defaultName = uri.Host;

                return new ClaudeProviderProfile
                {
                    Id = "prov-" + Guid.NewGuid().ToString("N")[..8],
                    Name = string.IsNullOrWhiteSpace(customName) ? defaultName : customName.Trim(),
                    IsOfficialSubscription = false,
                    BaseUrl = baseUrl,
                    AuthToken = authToken,
                    PrimaryModel = primary,
                    OpusModel = SafeString(env?["ANTHROPIC_DEFAULT_OPUS_MODEL"]),
                    SonnetModel = SafeString(env?["ANTHROPIC_DEFAULT_SONNET_MODEL"]),
                    FastModel = SafeString(env?["ANTHROPIC_DEFAULT_HAIKU_MODEL"])
                                ?? SafeString(env?["ANTHROPIC_SMALL_FAST_MODEL"]),
                    SubagentModel = SafeString(env?["CLAUDE_CODE_SUBAGENT_MODEL"]),
                    ContextWindowMode = contextMode,
                    AutoCompactPercent = ParseInt(env, "CLAUDE_AUTOCOMPACT_PCT_OVERRIDE"),
                    MaxOutputTokens = ParseInt(env, "CLAUDE_CODE_MAX_OUTPUT_TOKENS"),
                    MaxThinkingTokens = ParseInt(env, "MAX_THINKING_TOKENS"),
                    ApiTimeoutMs = ParseInt(env, "API_TIMEOUT_MS"),
                    DisableNonessentialTraffic = SafeString(env?["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"]) == "1",
                    DisablePromptCaching = SafeString(env?["DISABLE_PROMPT_CACHING"]) == "1",
                };
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[claude-code] 读取当前 ~/.claude/settings.json 配置失败：{ex.Message}");
                return null;
            }
        }
    }

    /// <summary>将 OAuth PKCE 换取到的官方凭据直接写入 ~/.claude/.credentials.json，分配独立设备指纹并保存为官方账号快照。</summary>
    public ClaudeOfficialAccountSnapshot ImportOfficialOAuthCredentials(
        string credentialsFileJson,
        JsonObject? oauthAccountNode,
        string? email,
        string? orgName,
        string? subscriptionType,
        string? dedicatedProxyAddress = null,
        string? officialManagedProxyUrl = null)
    {
        lock (_gate)
        {
            var preCfg = LoadSettings();
            var previousActiveId = preCfg.ActiveOfficialAccountId;

            Directory.CreateDirectory(_claudeUserDir);
            AtomicFile.WriteText(ClaudeCredentialsPath, credentialsFileJson);

            var globalRoot = PrepareWritableJsonObject(ClaudeGlobalConfigPath);
            if (oauthAccountNode is not null)
                globalRoot["oauthAccount"] = oauthAccountNode.DeepClone();
            else
                globalRoot.Remove("oauthAccount");
            AtomicFile.WriteText(ClaudeGlobalConfigPath, globalRoot.ToJsonString(JsonOptions));

            string? cleanDedicatedProxy = null;
            if (!string.IsNullOrWhiteSpace(dedicatedProxyAddress)
                && ClaudeDedicatedProxyParser.TryParse(dedicatedProxyAddress, out var parsedDedicated, out _)
                && parsedDedicated is not null)
            {
                cleanDedicatedProxy = dedicatedProxyAddress.Trim();
            }

            var (_, _, snap) = CaptureCurrentOfficialAccount(
                string.IsNullOrWhiteSpace(email) ? null : email,
                cleanDedicatedProxy);

            var saved = snap ?? new ClaudeOfficialAccountSnapshot
            {
                Label = email ?? "Claude 官方账号",
                Email = email ?? "",
                OrganizationName = orgName ?? "",
                SubscriptionType = (subscriptionType ?? "PRO").ToUpperInvariant(),
                CredentialsFileJson = credentialsFileJson,
                OAuthAccountNodeJson = oauthAccountNode?.ToJsonString(),
                DeviceUserId = GenerateClaudeDeviceUserId(),
                AnonymousId = GenerateClaudeAnonymousId(),
                DedicatedProxyAddress = cleanDedicatedProxy,
            };

            // 同步将该账号独立的 64 位设备指纹 userID / anonymousId 落盘至 ~/.claude.json，并轮换隔离 statsig 缓存
            globalRoot = PrepareWritableJsonObject(ClaudeGlobalConfigPath);
            globalRoot["userID"] = saved.DeviceUserId!;
            globalRoot["anonymousId"] = saved.AnonymousId!;
            globalRoot["hasCompletedOnboarding"] = true;
            AtomicFile.WriteText(ClaudeGlobalConfigPath, globalRoot.ToJsonString(JsonOptions));

            if (!string.Equals(previousActiveId, saved.Id, StringComparison.OrdinalIgnoreCase))
                RotateStatsigDirectoryLocked(previousActiveId, saved.Id);

            // 切回官方订阅模式（清空自定义 BaseUrl / Token，并按需锁定代理出口）
            var cfg = LoadSettings();
            var official = cfg.Providers.FirstOrDefault(p => p.IsOfficialSubscription) ?? ClaudeProviderProfile.CreateOfficial();
            string? effectiveProxyUrl = !string.IsNullOrWhiteSpace(officialManagedProxyUrl)
                ? officialManagedProxyUrl
                : (ClaudeDedicatedProxyParser.TryParse(saved.DedicatedProxyAddress, out var dp, out _) && dp is not null ? dp.NormalizedEnvUrl : null);
            ApplyProviderProfile(official, effectiveProxyUrl, preserveExistingTelemetryDisable: true);

            return saved;
        }
    }

    /// <summary>结合本机 ~/.claude/settings.json 真实生效状态判断某配置档是否处于激活中（避免未导入中转站时误标官方订阅为当前生效）。</summary>
    public bool IsProfileActuallyActive(ClaudeProviderProfile profile, ClaudeCurrentAccountInfo current)
    {
        if (profile.IsOfficialSubscription)
            return !current.IsThirdPartyApiMode;

        if (!current.IsThirdPartyApiMode) return false;
        var normCurrent = ClaudeCodeNetworkService.NormalizeBaseUrl(current.ActiveBaseUrl);
        var normProf = ClaudeCodeNetworkService.NormalizeBaseUrl(profile.BaseUrl);
        return !string.IsNullOrEmpty(normProf)
               && string.Equals(normCurrent, normProf, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>探测本机 Claude Code 当前真实的账号登录态与 API 端点模式。</summary>
    public ClaudeCurrentAccountInfo InspectCurrentAccountState()
    {
        lock (_gate)
        {
            try
            {
                var (settingsRoot, settingsError) = TryReadJsonObject(ClaudeSettingsPath);
                var env = settingsRoot["env"] as JsonObject;
                string? baseUrl = SafeString(env?["ANTHROPIC_BASE_URL"]);
                string? authToken = SafeString(env?["ANTHROPIC_AUTH_TOKEN"])
                                    ?? SafeString(env?["ANTHROPIC_API_KEY"]);
                string? model = SafeString(env?["ANTHROPIC_MODEL"]);
                bool isThirdParty = !string.IsNullOrWhiteSpace(baseUrl) || !string.IsNullOrWhiteSpace(authToken);

                // 读取官方 OAuth 登录信息（~/.claude.json 与 ~/.claude/.credentials.json）
                string? email = null;
                string? org = null;
                string? subType = null;
                string? activeDeviceUserId = null;
                bool hasCredFile = false;

                if (File.Exists(ClaudeGlobalConfigPath))
                {
                    var (globalRoot, _) = TryReadJsonObject(ClaudeGlobalConfigPath);
                    activeDeviceUserId = SafeString(globalRoot["userID"]);
                    if (globalRoot["oauthAccount"] is JsonObject oa)
                    {
                        email = SafeString(oa["emailAddress"]);
                        org = SafeString(oa["organizationName"]);
                    }
                }

                if (File.Exists(ClaudeCredentialsPath))
                {
                    var (credRoot, _) = TryReadJsonObject(ClaudeCredentialsPath);
                    if (credRoot["claudeAiOauth"] is JsonObject oauth)
                    {
                        var accessToken = SafeString(oauth["accessToken"]);
                        var refreshToken = SafeString(oauth["refreshToken"]);
                        hasCredFile = !string.IsNullOrWhiteSpace(accessToken) || !string.IsNullOrWhiteSpace(refreshToken);
                        subType = SafeString(oauth["subscriptionType"]);
                    }
                }

                bool hasOfficial = hasCredFile || !string.IsNullOrWhiteSpace(email);

                if (isThirdParty)
                {
                    string maskedToken = MaskSecret(authToken);
                    string endpoint = string.IsNullOrWhiteSpace(baseUrl) ? "Anthropic 官方端点（API Key）" : baseUrl;
                    var detail = $"端点：{endpoint} · Token：{maskedToken}"
                                 + (string.IsNullOrWhiteSpace(model) ? "" : $" · 模型：{model}");
                    return new ClaudeCurrentAccountInfo(
                        IsThirdPartyApiMode: true,
                        ModeDisplay: "API / 中转站模式",
                        PrimaryIdentity: string.IsNullOrWhiteSpace(baseUrl) ? "自定义 API Key" : baseUrl,
                        DetailSummary: detail,
                        StatusKind: "info",
                        HasOfficialCredentials: hasOfficial,
                        OfficialEmail: email,
                        OfficialOrg: org,
                        SubscriptionType: subType,
                        ActiveBaseUrl: baseUrl,
                        ActiveModel: model,
                        ActiveDeviceUserId: activeDeviceUserId);
                }

                if (hasOfficial)
                {
                    string tier = string.IsNullOrWhiteSpace(subType) ? "官方订阅" : subType.ToUpperInvariant();
                    string identity = !string.IsNullOrWhiteSpace(email) ? email : "已登录 Anthropic 官方账号";
                    string fpSummary = IsValidClaudeDeviceUserId(activeDeviceUserId)
                        ? $" · 指纹：{FormatShortFingerprint(activeDeviceUserId)}"
                        : " · 指纹：待隔离";
                    string detail = $"套餐：{tier}"
                                    + (string.IsNullOrWhiteSpace(org) ? "" : $" · 组织：{org}")
                                    + (hasCredFile ? " · 本机 OAuth 凭据已就绪" : " · 已识别账号记录")
                                    + fpSummary;
                    return new ClaudeCurrentAccountInfo(
                        IsThirdPartyApiMode: false,
                        ModeDisplay: $"官方订阅 ({tier})",
                        PrimaryIdentity: identity,
                        DetailSummary: detail,
                        StatusKind: "success",
                        HasOfficialCredentials: true,
                        OfficialEmail: email,
                        OfficialOrg: org,
                        SubscriptionType: subType,
                        ActiveBaseUrl: null,
                        ActiveModel: model,
                        ActiveDeviceUserId: activeDeviceUserId);
                }

                if (settingsError is not null)
                {
                    return new ClaudeCurrentAccountInfo(
                        IsThirdPartyApiMode: false,
                        ModeDisplay: "本地配置异常",
                        PrimaryIdentity: "无法解析本机 ~/.claude/settings.json",
                        DetailSummary: $"读取本地配置时遇到格式异常（文件可能受透明加密保护或已损坏）：{settingsError}",
                        StatusKind: "warning",
                        HasOfficialCredentials: false,
                        OfficialEmail: null,
                        OfficialOrg: null,
                        SubscriptionType: null,
                        ActiveBaseUrl: null,
                        ActiveModel: null);
                }

                return new ClaudeCurrentAccountInfo(
                    IsThirdPartyApiMode: false,
                    ModeDisplay: "未登录 / 未配置",
                    PrimaryIdentity: "尚未检测到 Claude Code 账号或 API Key",
                    DetailSummary: "请点击右侧「官方登录（CLI）」完成 OAuth 授权，或在下方添加并启用自定义 API / 中转站配置档。",
                    StatusKind: "warning",
                    HasOfficialCredentials: false,
                    OfficialEmail: null,
                    OfficialOrg: null,
                    SubscriptionType: null,
                    ActiveBaseUrl: null,
                    ActiveModel: model);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[claude-code] 探测本机账号状态失败：{ex.Message}");
                return new ClaudeCurrentAccountInfo(
                    IsThirdPartyApiMode: false,
                    ModeDisplay: "读取异常",
                    PrimaryIdentity: "读取本机 Claude Code 配置失败",
                    DetailSummary: ex.Message,
                    StatusKind: "warning",
                    HasOfficialCredentials: false,
                    OfficialEmail: null,
                    OfficialOrg: null,
                    SubscriptionType: null,
                    ActiveBaseUrl: null,
                    ActiveModel: null);
            }
        }
    }

    /// <summary>捕获当前本机 Claude Code 官方 OAuth 登录态并分配/保留独立设备指纹，保存为可一键切换的账号快照。</summary>
    public (bool Success, string Message, ClaudeOfficialAccountSnapshot? Snapshot) CaptureCurrentOfficialAccount(
        string? customLabel = null,
        string? dedicatedProxyAddress = null)
    {
        lock (_gate)
        {
            var current = InspectCurrentAccountState();
            string? credJson = null;
            if (File.Exists(ClaudeCredentialsPath))
            {
                try
                {
                    var (_, credError) = TryReadJsonObject(ClaudeCredentialsPath);
                    if (credError is null)
                        credJson = File.ReadAllText(ClaudeCredentialsPath);
                }
                catch { }
            }

            string? oauthNodeJson = null;
            string? currentDeviceUserId = null;
            string? currentAnonymousId = null;
            if (File.Exists(ClaudeGlobalConfigPath))
            {
                var (globalRoot, globalError) = TryReadJsonObject(ClaudeGlobalConfigPath);
                if (globalError is null)
                {
                    oauthNodeJson = globalRoot["oauthAccount"]?.ToJsonString();
                    currentDeviceUserId = SafeString(globalRoot["userID"]);
                    currentAnonymousId = SafeString(globalRoot["anonymousId"]);
                }
            }

            if (string.IsNullOrWhiteSpace(credJson) && string.IsNullOrWhiteSpace(oauthNodeJson))
                return (false, "未检测到本机 Claude Code 官方登录凭据（~/.claude/.credentials.json 或 ~/.claude.json），请先登录官方账号", null);

            var cfg = LoadSettings();
            var email = current.OfficialEmail ?? "";
            var label = !string.IsNullOrWhiteSpace(customLabel)
                ? customLabel.Trim()
                : (!string.IsNullOrWhiteSpace(email) ? email : $"官方账号 {cfg.OfficialAccounts.Count + 1}");

            var existing = !string.IsNullOrWhiteSpace(email)
                ? cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase))
                : null;

            // 收集其他账号已占用的设备指纹，确保绝不跨号共用同一个 64 位 userID
            var otherUsedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var acc in cfg.OfficialAccounts)
            {
                if (existing is not null && ReferenceEquals(acc, existing)) continue;
                if (IsValidClaudeDeviceUserId(acc.DeviceUserId))
                    otherUsedIds.Add(acc.DeviceUserId!);
            }

            string ResolveUniqueUserId(string? preferred)
            {
                if (IsValidClaudeDeviceUserId(preferred) && !otherUsedIds.Contains(preferred!))
                    return preferred!.ToLowerInvariant();
                if (IsValidClaudeDeviceUserId(currentDeviceUserId) && !otherUsedIds.Contains(currentDeviceUserId!))
                    return currentDeviceUserId!.ToLowerInvariant();
                string fresh;
                do
                {
                    fresh = GenerateClaudeDeviceUserId();
                } while (otherUsedIds.Contains(fresh));
                return fresh;
            }

            string ResolveAnonymousId(string? preferred)
            {
                if (!string.IsNullOrWhiteSpace(preferred)) return preferred.Trim();
                if (!string.IsNullOrWhiteSpace(currentAnonymousId) && otherUsedIds.Count == 0)
                    return currentAnonymousId.Trim();
                return GenerateClaudeAnonymousId();
            }

            ClaudeOfficialAccountSnapshot snap;
            if (existing is not null)
            {
                existing.Label = label;
                existing.OrganizationName = current.OfficialOrg ?? existing.OrganizationName;
                existing.SubscriptionType = string.IsNullOrWhiteSpace(current.SubscriptionType) ? existing.SubscriptionType : current.SubscriptionType.ToUpperInvariant();
                existing.CredentialsFileJson = credJson;
                existing.OAuthAccountNodeJson = oauthNodeJson;
                existing.DeviceUserId = ResolveUniqueUserId(existing.DeviceUserId);
                existing.AnonymousId = ResolveAnonymousId(existing.AnonymousId);
                if (dedicatedProxyAddress is not null)
                    existing.DedicatedProxyAddress = string.IsNullOrWhiteSpace(dedicatedProxyAddress) ? null : dedicatedProxyAddress.Trim();
                existing.SavedAt = DateTimeOffset.UtcNow;
                snap = existing;
            }
            else
            {
                snap = new ClaudeOfficialAccountSnapshot
                {
                    Id = "cc-acc-" + Guid.NewGuid().ToString("N")[..8],
                    Label = label,
                    Email = email,
                    OrganizationName = current.OfficialOrg ?? "",
                    SubscriptionType = string.IsNullOrWhiteSpace(current.SubscriptionType) ? "PRO/MAX" : current.SubscriptionType.ToUpperInvariant(),
                    CredentialsFileJson = credJson,
                    OAuthAccountNodeJson = oauthNodeJson,
                    DeviceUserId = ResolveUniqueUserId(null),
                    AnonymousId = ResolveAnonymousId(null),
                    DedicatedProxyAddress = string.IsNullOrWhiteSpace(dedicatedProxyAddress) ? null : dedicatedProxyAddress.Trim(),
                    SavedAt = DateTimeOffset.UtcNow,
                };
                cfg.OfficialAccounts.Add(snap);
            }

            cfg.ActiveOfficialAccountId = snap.Id;
            Directory.CreateDirectory(_toolDataDir);
            AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
            return (true, $"已保存 Claude 官方账号快照「{snap.Label}」（独立指纹 {FormatShortFingerprint(snap.DeviceUserId)}）", snap);
        }
    }

    /// <summary>一键切换到已保存的 Claude 官方账号快照：同时隔离设备指纹 userID、anonymousId、statsig 遥测缓存与托管代理出口。</summary>
    public (bool Success, string Message) SwitchOfficialAccount(string snapshotId, string? activeRelayOrFallbackProxyUrl = null)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该官方账号快照");

            try
            {
                var previousActiveId = cfg.ActiveOfficialAccountId;
                Directory.CreateDirectory(_claudeUserDir);

                // 1. 按账号归档并切换 ~/.claude/statsig 遥测缓存，彻底切断跨号 stableID 关联
                RotateStatsigDirectoryLocked(previousActiveId, snap.Id);

                // 2. 写入 OAuth 凭据文件
                if (!string.IsNullOrWhiteSpace(snap.CredentialsFileJson))
                    AtomicFile.WriteText(ClaudeCredentialsPath, snap.CredentialsFileJson);

                // 3. 更新 ~/.claude.json：oauthAccount + 该账号专属 64 位 userID + anonymousId
                var globalRoot = PrepareWritableJsonObject(ClaudeGlobalConfigPath);
                if (!string.IsNullOrWhiteSpace(snap.OAuthAccountNodeJson))
                {
                    var parsedNode = JsonNode.Parse(snap.OAuthAccountNodeJson);
                    if (parsedNode is not null)
                        globalRoot["oauthAccount"] = parsedNode;
                }
                else
                {
                    globalRoot.Remove("oauthAccount");
                }

                if (!IsValidClaudeDeviceUserId(snap.DeviceUserId))
                    snap.DeviceUserId = GenerateClaudeDeviceUserId();
                if (string.IsNullOrWhiteSpace(snap.AnonymousId))
                    snap.AnonymousId = GenerateClaudeAnonymousId();

                globalRoot["userID"] = snap.DeviceUserId!;
                globalRoot["anonymousId"] = snap.AnonymousId!;
                globalRoot["hasCompletedOnboarding"] = true;
                AtomicFile.WriteText(ClaudeGlobalConfigPath, globalRoot.ToJsonString(JsonOptions));

                // 4. 清除第三方 API Key/BaseUrl，切回官方订阅模式并按需锁定代理环境变量（同时保护既有防遥测设置）
                string? effectiveProxyUrl = !string.IsNullOrWhiteSpace(activeRelayOrFallbackProxyUrl)
                    ? activeRelayOrFallbackProxyUrl.Trim()
                    : (ClaudeDedicatedProxyParser.TryParse(snap.DedicatedProxyAddress, out var dp, out _) && dp is not null
                        ? dp.NormalizedEnvUrl
                        : null);

                var official = cfg.Providers.FirstOrDefault(p => p.IsOfficialSubscription) ?? ClaudeProviderProfile.CreateOfficial();
                ApplyProviderProfile(official, effectiveProxyUrl, preserveExistingTelemetryDisable: true);

                cfg = LoadSettings();
                var savedSnap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snap.Id, StringComparison.OrdinalIgnoreCase));
                if (savedSnap is not null)
                {
                    savedSnap.DeviceUserId = snap.DeviceUserId;
                    savedSnap.AnonymousId = snap.AnonymousId;
                }
                cfg.ActiveOfficialAccountId = snap.Id;
                AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));

                return (true, $"已切换为「{snap.Label}」（独立指纹 {FormatShortFingerprint(snap.DeviceUserId)}；建议新开 CLI 会话，勿用 --continue 续接旧账号会话）");
            }
            catch (Exception ex)
            {
                return (false, $"切换官方账号失败：{ex.Message}");
            }
        }
    }

    /// <summary>为指定官方账号重新生成全新的 64 位设备指纹 userID 与 anonymousId（若当前正激活则立即落盘并清空 statsig 缓存）。</summary>
    public (bool Success, string Message, string? NewUserId) RegenerateAccountFingerprint(string snapshotId)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该官方账号快照", null);

            var existingIds = new HashSet<string>(
                cfg.OfficialAccounts.Select(a => a.DeviceUserId).Where(IsValidClaudeDeviceUserId)!,
                StringComparer.OrdinalIgnoreCase);

            string newUserId;
            do
            {
                newUserId = GenerateClaudeDeviceUserId();
            } while (existingIds.Contains(newUserId));

            snap.DeviceUserId = newUserId;
            snap.AnonymousId = GenerateClaudeAnonymousId();
            Directory.CreateDirectory(_toolDataDir);
            AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));

            // 清理该账号归档的旧 statsig 目录
            TryDeleteDirectorySafe(GetAccountStatsigArchiveDir(snap.Id));

            // 若该账号正是当前激活账号，立刻同步写入 ~/.claude.json 并清理活动 statsig 缓存
            var current = InspectCurrentAccountState();
            bool isCurrentActive = string.Equals(cfg.ActiveOfficialAccountId, snap.Id, StringComparison.OrdinalIgnoreCase)
                || (!current.IsThirdPartyApiMode && !string.IsNullOrWhiteSpace(snap.Email)
                    && string.Equals(snap.Email, current.OfficialEmail, StringComparison.OrdinalIgnoreCase));
            if (isCurrentActive)
            {
                var globalRoot = PrepareWritableJsonObject(ClaudeGlobalConfigPath);
                globalRoot["userID"] = snap.DeviceUserId;
                globalRoot["anonymousId"] = snap.AnonymousId;
                AtomicFile.WriteText(ClaudeGlobalConfigPath, globalRoot.ToJsonString(JsonOptions));
                TryDeleteDirectorySafe(ClaudeStatsigDirectory);
            }

            return (true, $"已为「{snap.Label}」重置独立设备指纹：{FormatShortFingerprint(newUserId)}", newUserId);
        }
    }

    /// <summary>更新指定官方账号绑定的专属静态代理出口（传空字符串则解除绑定、恢复跟随全局代理）。</summary>
    public (bool Success, string Message) UpdateAccountDedicatedProxy(string snapshotId, string? rawProxyAddress)
    {
        if (!ClaudeDedicatedProxyParser.TryParse(rawProxyAddress, out var parsed, out var error))
            return (false, error ?? "代理地址格式无效");

        lock (_gate)
        {
            var cfg = LoadSettings();
            var snap = cfg.OfficialAccounts.FirstOrDefault(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (snap is null) return (false, "未找到该官方账号快照");

            snap.DedicatedProxyAddress = parsed is null ? null : rawProxyAddress!.Trim();
            Directory.CreateDirectory(_toolDataDir);
            AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));

            return parsed is null
                ? (true, $"已解除「{snap.Label}」的专属静态代理，将跟随全局代理出口")
                : (true, $"已为「{snap.Label}」绑定专属静态出口：{parsed.DisplaySummary}");
        }
    }

    public (bool Success, string Message) DeleteOfficialAccount(string snapshotId)
    {
        lock (_gate)
        {
            var cfg = LoadSettings();
            int removed = cfg.OfficialAccounts.RemoveAll(a => string.Equals(a.Id, snapshotId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return (false, "未找到该账号快照");
            if (string.Equals(cfg.ActiveOfficialAccountId, snapshotId, StringComparison.OrdinalIgnoreCase))
                cfg.ActiveOfficialAccountId = null;
            AtomicFile.WriteText(EnhancementConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
            return (true, "已删除该 Claude 官方账号快照");
        }
    }

    private static string MaskSecret(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return "未设置";
        var s = secret.Trim();
        if (s.Length <= 8) return "****";
        return $"{s[..4]}…{s[^4..]}";
    }

    /// <summary>读取 statusLine 助手原子回传的最新实时配额与速率快照。</summary>
    public ClaudeLiveTelemetrySnapshot? ReadLiveTelemetry()
    {
        try
        {
            if (!File.Exists(LiveTelemetryPath)) return null;
            var text = File.ReadAllText(LiveTelemetryPath);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<ClaudeLiveTelemetrySnapshot>(text, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 供 C# 直接处理单次 statusLine JSON 载荷（也供单元测试精确验证余量、tok/s 与状态栏渲染格式）。
    /// </summary>
    public string RenderStatusLineText(string stdinJson, ClaudeCodeEnhancementSettings options, double? computedTokPerSec = null)
    {
        if (string.IsNullOrWhiteSpace(stdinJson)) return "";
        using var doc = JsonDocument.Parse(stdinJson);
        var root = doc.RootElement;

        string model = "Claude";
        if (root.TryGetProperty("model", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
        {
            model = TryGetString(mObj, "display_name") ?? TryGetString(mObj, "id") ?? "Claude";
        }

        double? ctxPct = null;
        if (root.TryGetProperty("context_window", out var ctxObj) && ctxObj.ValueKind == JsonValueKind.Object)
            ctxPct = TryGetDouble(ctxObj, "used_percentage");

        double? fiveHUsed = null;
        long? fiveHReset = null;
        double? sevenDUsed = null;
        long? sevenDReset = null;
        if (root.TryGetProperty("rate_limits", out var rlObj) && rlObj.ValueKind == JsonValueKind.Object)
        {
            if (rlObj.TryGetProperty("five_hour", out var fh) && fh.ValueKind == JsonValueKind.Object)
            {
                fiveHUsed = TryGetDouble(fh, "used_percentage");
                fiveHReset = TryGetInt64(fh, "resets_at");
            }
            if (rlObj.TryGetProperty("seven_day", out var sd) && sd.ValueKind == JsonValueKind.Object)
            {
                sevenDUsed = TryGetDouble(sd, "used_percentage");
                sevenDReset = TryGetInt64(sd, "resets_at");
            }
        }

        double? costUsd = null;
        if (root.TryGetProperty("cost", out var costObj) && costObj.ValueKind == JsonValueKind.Object)
            costUsd = TryGetDouble(costObj, "total_cost_usd");

        var parts = new List<string> { $"[{model}]" };
        if (options.ShowContextUsage && ctxPct.HasValue)
            parts.Add($"Ctx {ctxPct.Value:0.#}%");

        if (options.ShowTokensPerSec && computedTokPerSec is > 0.1)
            parts.Add($"{computedTokPerSec.Value:0.0} tok/s");

        bool hasQuota = false;
        if (options.ShowQuotaBars && fiveHUsed.HasValue)
        {
            hasQuota = true;
            double rem = Math.Clamp(100.0 - fiveHUsed.Value, 0.0, 100.0);
            var cd = FormatResetCountdown(fiveHReset);
            parts.Add(string.IsNullOrEmpty(cd) ? $"5H余量 {rem:0}%" : $"5H余量 {rem:0}%({cd})");
        }
        if (options.ShowQuotaBars && sevenDUsed.HasValue)
        {
            hasQuota = true;
            double rem = Math.Clamp(100.0 - sevenDUsed.Value, 0.0, 100.0);
            var cd = FormatResetCountdown(sevenDReset);
            parts.Add(string.IsNullOrEmpty(cd) ? $"周余量 {rem:0}%" : $"周余量 {rem:0}%({cd})");
        }

        if (options.ShowSessionCost && costUsd.HasValue && (!hasQuota || costUsd.Value > 0))
            parts.Add($"${costUsd.Value:0.000}");

        return string.Join(" | ", parts);
    }

    /// <summary>扫描 ~/.claude/projects/**/*.jsonl 解析本地 Claude Code 会话用量与参考费用。</summary>
    public IReadOnlyList<ClaudeSessionUsageRecord> ReadRecentSessions(int retentionDays = 30, int limit = 60)
    {
        var results = new List<ClaudeSessionUsageRecord>();
        if (!Directory.Exists(ClaudeProjectsDirectory)) return results;

        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(retentionDays, 1, 365));
        IEnumerable<FileInfo> files;
        try
        {
            files = new DirectoryInfo(ClaudeProjectsDirectory)
                .EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .Where(f => f.LastWriteTimeUtc >= cutoff.UtcDateTime)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(Math.Clamp(limit * 2, 20, 200))
                .ToList();
        }
        catch
        {
            return results;
        }

        foreach (var file in files)
        {
            var parsed = ParseSessionJsonlFile(file);
            if (parsed is not null)
                results.Add(parsed);
            if (results.Count >= limit) break;
        }

        return results.OrderByDescending(r => r.LastActiveAt).ToList();
    }

    public static ClaudeSessionUsageRecord? ParseSessionJsonlFile(FileInfo file)
    {
        try
        {
            string sessionId = Path.GetFileNameWithoutExtension(file.Name);
            string projectName = file.Directory?.Name ?? "default";
            string? title = null;
            string primaryModel = "claude";
            int turns = 0;
            long totalIn = 0, totalCacheRead = 0, totalCacheWrite = 0, totalOut = 0;
            double totalCost = 0;
            DateTimeOffset? lastTs = null;
            DateTimeOffset? prevUserOrAssistantTs = null;
            double speedSum = 0;
            int speedCount = 0;

            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var type = TryGetString(root, "type");
                    DateTimeOffset? ts = ParseTimestamp(TryGetString(root, "timestamp"));
                    if (ts.HasValue && (lastTs is null || ts.Value > lastTs.Value))
                        lastTs = ts.Value;

                    if (string.Equals(type, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        if (title is null && root.TryGetProperty("message", out var userMsg))
                            title = ExtractUserTitle(userMsg);
                        if (ts.HasValue) prevUserOrAssistantTs = ts.Value;
                        continue;
                    }

                    if (!string.Equals(type, "assistant", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
                        continue;

                    var model = TryGetString(msg, "model");
                    if (!string.IsNullOrWhiteSpace(model)) primaryModel = model;

                    if (!msg.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                        continue;

                    long inTok = TryGetInt64(usage, "input_tokens") ?? 0;
                    long outTok = TryGetInt64(usage, "output_tokens") ?? 0;
                    long crTok = TryGetInt64(usage, "cache_read_input_tokens") ?? 0;
                    long cwTok = TryGetInt64(usage, "cache_creation_input_tokens") ?? 0;
                    if (inTok == 0 && outTok == 0 && crTok == 0 && cwTok == 0) continue;

                    turns++;
                    totalIn += inTok;
                    totalOut += outTok;
                    totalCacheRead += crTok;
                    totalCacheWrite += cwTok;
                    totalCost += EstimateAnthropicCostUsd(primaryModel, inTok, crTok, cwTok, outTok);

                    if (ts.HasValue && prevUserOrAssistantTs.HasValue && outTok > 0)
                    {
                        double sec = (ts.Value - prevUserOrAssistantTs.Value).TotalSeconds;
                        if (sec is >= 0.3 and <= 180)
                        {
                            double tps = outTok / sec;
                            if (tps is >= 1 and <= 500)
                            {
                                speedSum += tps;
                                speedCount++;
                            }
                        }
                    }
                    if (ts.HasValue) prevUserOrAssistantTs = ts.Value;
                }
                catch { /* skip malformed line */ }
            }

            if (turns == 0) return null;

            return new ClaudeSessionUsageRecord(
                SessionId: sessionId,
                ProjectName: projectName,
                Title: string.IsNullOrWhiteSpace(title) ? $"会话 {sessionId[..Math.Min(8, sessionId.Length)]}" : title,
                PrimaryModel: primaryModel,
                AssistantTurns: turns,
                InputTokens: totalIn,
                CacheReadTokens: totalCacheRead,
                CacheWriteTokens: totalCacheWrite,
                OutputTokens: totalOut,
                AverageTokensPerSec: speedCount > 0 ? Math.Round(speedSum / speedCount, 1) : null,
                EstimatedCostUsd: Math.Round(totalCost, 4),
                LastActiveAt: lastTs ?? new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
        }
        catch
        {
            return null;
        }
    }

    public static double EstimateAnthropicCostUsd(string model, long input, long cacheRead, long cacheWrite, long output)
    {
        var m = (model ?? "").ToLowerInvariant();
        // 每百万 Token 参考单价（USD）
        double inRate, outRate, crRate, cwRate;
        if (m.Contains("opus"))
        {
            inRate = 15.0; outRate = 75.0; crRate = 1.5; cwRate = 18.75;
        }
        else if (m.Contains("haiku"))
        {
            inRate = 0.8; outRate = 4.0; crRate = 0.08; cwRate = 1.0;
        }
        else
        {
            // Sonnet 系列默认口径
            inRate = 3.0; outRate = 15.0; crRate = 0.3; cwRate = 3.75;
        }
        return (input * inRate + output * outRate + cacheRead * crRate + cacheWrite * cwRate) / 1_000_000.0;
    }

    private void WriteStatusLineOptionsLocked(ClaudeCodeEnhancementSettings settings)
    {
        var payload = new
        {
            showQuotaBars = settings.ShowQuotaBars,
            showTokensPerSec = settings.ShowTokensPerSec,
            showContextUsage = settings.ShowContextUsage,
            showSessionCost = settings.ShowSessionCost,
            theme = settings.Theme,
            telemetryPath = LiveTelemetryPath,
            speedStatePath = SpeedStatePath,
        };
        AtomicFile.WriteText(StatusLineOptionsPath, JsonSerializer.Serialize(payload, JsonOptions));
    }

    private void ApplyStatusLineStateLocked(ClaudeCodeEnhancementSettings settings)
    {
        try
        {
            if (!settings.StatusLineEnabled)
            {
                RestoreOriginalStatusLineLocked();
                return;
            }

            EnsureHelperScriptsWrittenLocked();
            Directory.CreateDirectory(_claudeUserDir);
            var root = PrepareWritableJsonObject(ClaudeSettingsPath);

            // 首次启用前，备份用户原有的非托管 statusLine
            if (!File.Exists(StatusLineBackupPath))
            {
                var existing = root["statusLine"];
                bool isAlreadyManaged = existing is JsonObject slObj
                    && (SafeString(slObj["command"]) ?? "").Contains(ManagedMarker, StringComparison.OrdinalIgnoreCase);

                if (!isAlreadyManaged)
                {
                    var backupObj = new JsonObject
                    {
                        ["hadOriginal"] = existing is not null,
                        ["original"] = existing?.DeepClone(),
                    };
                    AtomicFile.WriteText(StatusLineBackupPath, backupObj.ToJsonString(JsonOptions));
                }
            }

            string command = BuildBestStatusLineCommand();
            root["statusLine"] = new JsonObject
            {
                ["type"] = "command",
                ["command"] = command,
                ["padding"] = 1,
            };
            AtomicFile.WriteText(ClaudeSettingsPath, root.ToJsonString(JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 写入 ~/.claude/settings.json statusLine 失败：{ex.Message}");
        }
    }

    private void RestoreOriginalStatusLineLocked(bool restoreManagedProxyEnv = false)
    {
        if (!File.Exists(ClaudeSettingsPath)) return;
        try
        {
            var (root, parseError) = TryReadJsonObject(ClaudeSettingsPath);
            if (parseError is not null)
            {
                AppLog.Warn($"[claude-code] 跳过还原 statusLine：~/.claude/settings.json 无法解析为 JSON（{parseError}），已保留原文件");
                return;
            }

            bool modified = false;
            var existingCmd = SafeString((root["statusLine"] as JsonObject)?["command"]) ?? "";
            if (existingCmd.Contains(ManagedMarker, StringComparison.OrdinalIgnoreCase))
            {
                bool restored = false;
                if (File.Exists(StatusLineBackupPath))
                {
                    try
                    {
                        var backup = JsonNode.Parse(File.ReadAllText(StatusLineBackupPath)) as JsonObject;
                        if (backup is not null && backup["hadOriginal"]?.GetValue<bool>() == true && backup["original"] is not null)
                        {
                            root["statusLine"] = backup["original"]!.DeepClone();
                            restored = true;
                        }
                    }
                    catch { /* ignore corrupted backup */ }
                }

                if (!restored)
                    root.Remove("statusLine");

                try { if (File.Exists(StatusLineBackupPath)) File.Delete(StatusLineBackupPath); } catch { }
                modified = true;
            }

            if (restoreManagedProxyEnv && File.Exists(ProxyEnvBackupPath))
            {
                var env = root["env"] as JsonObject ?? new JsonObject();
                RestoreManagedProxyEnvLocked(env);
                if (env.Count > 0) root["env"] = env;
                else root.Remove("env");
                modified = true;
            }

            if (modified)
                AtomicFile.WriteText(ClaudeSettingsPath, root.ToJsonString(JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 还原 ~/.claude/settings.json 托管配置失败：{ex.Message}");
        }
    }

    private void ApplyManagedProxyEnvLocked(JsonObject env, string proxyUrl)
    {
        try
        {
            if (!File.Exists(ProxyEnvBackupPath))
            {
                Directory.CreateDirectory(_toolDataDir);
                var originalValues = new JsonObject();
                foreach (var k in ManagedProxyEnvKeys)
                {
                    if (env.ContainsKey(k))
                        originalValues[k] = env[k]?.DeepClone();
                }
                var backup = new JsonObject
                {
                    ["originalValues"] = originalValues,
                };
                AtomicFile.WriteText(ProxyEnvBackupPath, backup.ToJsonString(JsonOptions));
            }

            env["HTTPS_PROXY"] = proxyUrl;
            env["HTTP_PROXY"] = proxyUrl;
            env["NO_PROXY"] = "localhost,127.0.0.1,::1";
            if (proxyUrl.StartsWith("socks5", StringComparison.OrdinalIgnoreCase))
                env["ALL_PROXY"] = proxyUrl;
            else
                env.Remove("ALL_PROXY");

            // 清理可能与大写冲突的小写残留键，防止代理库优先级混乱
            env.Remove("http_proxy");
            env.Remove("https_proxy");
            env.Remove("all_proxy");
            env.Remove("no_proxy");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 写入托管代理环境变量失败：{ex.Message}");
        }
    }

    private void RestoreManagedProxyEnvLocked(JsonObject env)
    {
        if (!File.Exists(ProxyEnvBackupPath)) return;
        try
        {
            var backup = JsonNode.Parse(File.ReadAllText(ProxyEnvBackupPath)) as JsonObject;
            var originals = backup?["originalValues"] as JsonObject;
            foreach (var k in ManagedProxyEnvKeys)
                env.Remove(k);

            if (originals is not null)
            {
                foreach (var kv in originals)
                {
                    if (kv.Value is not null)
                        env[kv.Key] = kv.Value.DeepClone();
                }
            }
            try { File.Delete(ProxyEnvBackupPath); } catch { }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 还原托管代理环境变量失败：{ex.Message}");
        }
    }

    private void RestoreManagedProxyEnvInSettingsFileLocked()
    {
        if (!File.Exists(ClaudeSettingsPath) || !File.Exists(ProxyEnvBackupPath)) return;
        var (root, parseError) = TryReadJsonObject(ClaudeSettingsPath);
        if (parseError is not null) return;
        var env = root["env"] as JsonObject ?? new JsonObject();
        RestoreManagedProxyEnvLocked(env);
        if (env.Count > 0) root["env"] = env;
        else root.Remove("env");
        AtomicFile.WriteText(ClaudeSettingsPath, root.ToJsonString(JsonOptions));
    }

    private string GetAccountStatsigArchiveDir(string accountId)
    {
        var safe = new string(accountId.Trim().Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        if (string.IsNullOrEmpty(safe)) safe = "default";
        return Path.Combine(AccountProfilesDirectory, safe, "statsig");
    }

    private void RotateStatsigDirectoryLocked(string? previousAccountId, string targetAccountId)
    {
        if (string.Equals(previousAccountId, targetAccountId, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            // 1. 将当前活动 statsig 目录备份到旧账号隔离目录
            if (!string.IsNullOrWhiteSpace(previousAccountId) && Directory.Exists(ClaudeStatsigDirectory))
            {
                var prevArchive = GetAccountStatsigArchiveDir(previousAccountId);
                TryDeleteDirectorySafe(prevArchive);
                CopyDirectoryRecursive(ClaudeStatsigDirectory, prevArchive);
            }

            // 2. 清空活动 ~/.claude/statsig
            TryDeleteDirectorySafe(ClaudeStatsigDirectory);

            // 3. 若目标账号存在历史隔离 statsig 目录，恢复回来；否则保持干净空目录
            var targetArchive = GetAccountStatsigArchiveDir(targetAccountId);
            if (Directory.Exists(targetArchive))
                CopyDirectoryRecursive(targetArchive, ClaudeStatsigDirectory);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 轮换 statsig 遥测缓存目录失败：{ex.Message}");
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir)) return;
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var destSub = Path.Combine(destDir, Path.GetFileName(sub));
            CopyDirectoryRecursive(sub, destSub);
        }
    }

    private static void TryDeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { /* ignore locked file */ }
    }

    private string BuildBestStatusLineCommand()
    {
        var nodeExe = FindOnPath("node.exe");
        if (!string.IsNullOrEmpty(nodeExe))
            return $"node \"{NodeScriptPath}\"";
        return $"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{PowerShellScriptPath}\"";
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var full = Path.Combine(dir, exeName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    private void EnsureHelperScriptsWrittenLocked()
    {
        Directory.CreateDirectory(_toolDataDir);
        AtomicFile.WriteText(NodeScriptPath, NodeStatusLineScript);
        AtomicFile.WriteText(PowerShellScriptPath, PowerShellStatusLineScript);
    }

    private static (JsonObject Root, string? Error) TryReadJsonObject(string path)
    {
        if (!File.Exists(path)) return (new JsonObject(), null);
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return (new JsonObject(), null);
            var node = JsonNode.Parse(text);
            if (node is JsonObject obj) return (obj, null);
            AppLog.Warn($"[claude-code] 本地 JSON 文件根节点不是对象 ({path})");
            return (new JsonObject(), "根节点不是 JSON 对象");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[claude-code] 解析本地 JSON 文件失败 ({path})：{ex.Message}");
            return (new JsonObject(), ex.Message);
        }
    }

    private static JsonObject ReadJsonObjectOrEmpty(string path) => TryReadJsonObject(path).Root;

    private static JsonObject PrepareWritableJsonObject(string path)
    {
        var (root, error) = TryReadJsonObject(path);
        if (error is not null && File.Exists(path))
        {
            try
            {
                var backupPath = path + ".corrupt.bak";
                File.Copy(path, backupPath, overwrite: true);
                AppLog.Warn($"[claude-code] 原配置文件无法解析为 JSON，已自动备份至 {backupPath} 以防数据丢失：{error}");
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[claude-code] 备份损坏配置文件失败 ({path})：{ex.Message}");
            }
        }
        return root;
    }

    private static string? SafeString(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            return v.ToString();
        }
        return null;
    }

    private static string? TryGetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? TryGetDouble(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        return null;
    }

    private static long? TryGetInt64(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (long)d;
        return null;
    }

    private static DateTimeOffset? ParseTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            return dto;
        return null;
    }

    private static string? ExtractUserTitle(JsonElement msg)
    {
        if (msg.ValueKind == JsonValueKind.String)
            return TrimTitle(msg.GetString());
        if (msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String)
                return TrimTitle(content.GetString());
            if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && TryGetString(item, "type") == "text")
                    {
                        var t = TrimTitle(TryGetString(item, "text"));
                        if (!string.IsNullOrWhiteSpace(t)) return t;
                    }
                }
            }
        }
        return null;
    }

    private static string? TrimTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (clean.StartsWith("<command", StringComparison.OrdinalIgnoreCase)) return null;
        return clean.Length > 60 ? clean[..60] + "…" : clean;
    }

    public static string FormatResetCountdown(long? resetUnixSec)
    {
        if (!resetUnixSec.HasValue || resetUnixSec.Value <= 0) return "";
        var diff = DateTimeOffset.FromUnixTimeSeconds(resetUnixSec.Value) - DateTimeOffset.UtcNow;
        if (diff <= TimeSpan.Zero) return "即将重置";
        if (diff.TotalDays >= 1) return $"{(int)diff.TotalDays}d{diff.Hours}h";
        if (diff.TotalHours >= 1) return $"{(int)diff.TotalHours}h{diff.Minutes}m";
        return $"{Math.Max(1, diff.Minutes)}m";
    }

    // ==================== 内置极速 statusLine 脚本（Node.js 优先 + PowerShell 原生兜底） ====================

    private const string NodeStatusLineScript = """
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dir = path.dirname(fileURLToPath(import.meta.url));
const optPath = path.join(__dir, 'statusline-options.json');
let opts = { showQuotaBars: true, showTokensPerSec: true, showContextUsage: true, showSessionCost: true, theme: 'vivid' };
try { opts = { ...opts, ...JSON.parse(fs.readFileSync(optPath, 'utf8')) }; } catch {}

let raw = '';
try { raw = fs.readFileSync(0, 'utf8'); } catch {}
if (!raw.trim()) process.exit(0);

let data = {};
try { data = JSON.parse(raw); } catch { process.exit(0); }

const nowMs = Date.now();
const sessionId = data.session_id || data.sessionId || 'default';
const modelName = data.model?.display_name || data.model?.id || 'Claude';
const ctx = data.context_window || {};
const totalOut = Number(ctx.total_output_tokens || 0);
const totalIn = Number(ctx.total_input_tokens || 0);
const ctxPct = typeof ctx.used_percentage === 'number' ? ctx.used_percentage : null;

const rl = data.rate_limits || {};
const fhUsed = typeof rl.five_hour?.used_percentage === 'number' ? rl.five_hour.used_percentage : null;
const fhReset = rl.five_hour?.resets_at ? Number(rl.five_hour.resets_at) : null;
const sdUsed = typeof rl.seven_day?.used_percentage === 'number' ? rl.seven_day.used_percentage : null;
const sdReset = rl.seven_day?.resets_at ? Number(rl.seven_day.resets_at) : null;
const costUsd = typeof data.cost?.total_cost_usd === 'number' ? data.cost.total_cost_usd : null;

const statePath = opts.speedStatePath || path.join(__dir, 'speed-state.json');
let prev = null;
try { prev = JSON.parse(fs.readFileSync(statePath, 'utf8')); } catch {}

let tokPerSec = prev && prev.sessionId === sessionId ? Number(prev.lastTps || 0) : 0;
let peakTps = prev && prev.sessionId === sessionId ? Number(prev.peakTps || 0) : 0;
if (prev && prev.sessionId === sessionId && totalOut > Number(prev.totalOut || 0)) {
  const dt = (nowMs - Number(prev.tsMs || 0)) / 1000;
  if (dt >= 0.15 && dt <= 120) {
    const cur = (totalOut - Number(prev.totalOut || 0)) / dt;
    if (cur >= 0.5 && cur <= 600) {
      tokPerSec = Math.round(cur * 10) / 10;
      if (tokPerSec > peakTps) peakTps = tokPerSec;
    }
  }
}
try {
  const tmp = statePath + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify({ sessionId, totalOut, tsMs: nowMs, lastTps: tokPerSec, peakTps }));
  fs.renameSync(tmp, statePath);
} catch {}

const telPath = opts.telemetryPath || path.join(__dir, 'live-telemetry.json');
try {
  const snap = {
    observedAt: new Date(nowMs).toISOString(),
    sessionId,
    modelId: data.model?.id || null,
    modelDisplayName: modelName,
    contextUsedPercentage: ctxPct,
    contextWindowSize: ctx.context_window_size || null,
    totalInputTokens: totalIn,
    totalOutputTokens: totalOut,
    fiveHourUsedPercentage: fhUsed,
    fiveHourResetsAtUnix: fhReset,
    sevenDayUsedPercentage: sdUsed,
    sevenDayResetsAtUnix: sdReset,
    tokensPerSecond: tokPerSec > 0 ? tokPerSec : null,
    peakTokensPerSecond: peakTps > 0 ? peakTps : null,
    sessionCostUsd: costUsd,
    transcriptPath: data.transcript_path || null
  };
  const tmp = telPath + '.tmp';
  fs.writeFileSync(tmp, JSON.stringify(snap));
  fs.renameSync(tmp, telPath);
} catch {}

const useAnsi = opts.theme !== 'minimal';
const c = (code, s) => useAnsi ? `\x1b[${code}m${s}\x1b[0m` : s;
const fmtCountdown = (unix) => {
  if (!unix) return '';
  const diff = Math.floor(unix - nowMs / 1000);
  if (diff <= 0) return '即将重置';
  const d = Math.floor(diff / 86400);
  const h = Math.floor((diff % 86400) / 3600);
  const m = Math.max(1, Math.floor((diff % 3600) / 60));
  if (d >= 1) return `${d}d${h}h`;
  if (h >= 1) return `${h}h${m}m`;
  return `${m}m`;
};
const bar = (rem) => {
  const filled = Math.round(Math.max(0, Math.min(100, rem)) / 20);
  return '█'.repeat(filled) + '░'.repeat(5 - filled);
};
const qColor = (rem) => rem >= 50 ? '32' : rem >= 20 ? '33' : '31';

const parts = [c('38;5;209;1', `✦ ${modelName}`)];
if (opts.showContextUsage && ctxPct !== null) {
  parts.push(c('36', `Ctx ${Math.round(ctxPct)}%`));
}
if (opts.showTokensPerSec && tokPerSec > 0) {
  parts.push(c('35;1', `⚡ ${tokPerSec.toFixed(1)} tok/s`));
}
let hasQuota = false;
if (opts.showQuotaBars && fhUsed !== null) {
  hasQuota = true;
  const rem = Math.max(0, Math.min(100, 100 - fhUsed));
  const cd = fmtCountdown(fhReset);
  const seg = opts.theme === 'vivid'
    ? `5H ${bar(rem)} ${Math.round(rem)}%${cd ? `(${cd})` : ''}`
    : `5H ${Math.round(rem)}%${cd ? `(${cd})` : ''}`;
  parts.push(c(qColor(rem), seg));
}
if (opts.showQuotaBars && sdUsed !== null) {
  hasQuota = true;
  const rem = Math.max(0, Math.min(100, 100 - sdUsed));
  const cd = fmtCountdown(sdReset);
  parts.push(c(qColor(rem), `周 ${Math.round(rem)}%${cd ? `(${cd})` : ''}`));
}
if (opts.showSessionCost && costUsd !== null && (!hasQuota || costUsd > 0)) {
  parts.push(c('33', `$${costUsd.toFixed(3)}`));
}
process.stdout.write(parts.join(c('90', ' · ')));
""";

    private const string PowerShellStatusLineScript = """
$ErrorActionPreference = 'SilentlyContinue'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$optPath = Join-Path $dir 'statusline-options.json'
$opts = @{ showQuotaBars = $true; showTokensPerSec = $true; showContextUsage = $true; showSessionCost = $true; theme = 'vivid' }
if (Test-Path $optPath) {
    $loaded = Get-Content -Raw -Encoding UTF8 $optPath | ConvertFrom-Json
    if ($loaded) {
        if ($null -ne $loaded.showQuotaBars) { $opts.showQuotaBars = [bool]$loaded.showQuotaBars }
        if ($null -ne $loaded.showTokensPerSec) { $opts.showTokensPerSec = [bool]$loaded.showTokensPerSec }
        if ($null -ne $loaded.showContextUsage) { $opts.showContextUsage = [bool]$loaded.showContextUsage }
        if ($null -ne $loaded.showSessionCost) { $opts.showSessionCost = [bool]$loaded.showSessionCost }
        if ($loaded.theme) { $opts.theme = [string]$loaded.theme }
    }
}
$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }
$data = $raw | ConvertFrom-Json
if (-not $data) { exit 0 }

$nowMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$sessionId = if ($data.session_id) { [string]$data.session_id } else { 'default' }
$modelName = if ($data.model.display_name) { [string]$data.model.display_name } elseif ($data.model.id) { [string]$data.model.id } else { 'Claude' }
$totalOut = if ($data.context_window.total_output_tokens) { [long]$data.context_window.total_output_tokens } else { 0 }
$totalIn = if ($data.context_window.total_input_tokens) { [long]$data.context_window.total_input_tokens } else { 0 }
$ctxPct = $data.context_window.used_percentage
$fhUsed = $data.rate_limits.five_hour.used_percentage
$fhReset = $data.rate_limits.five_hour.resets_at
$sdUsed = $data.rate_limits.seven_day.used_percentage
$sdReset = $data.rate_limits.seven_day.resets_at
$costUsd = $data.cost.total_cost_usd

$statePath = Join-Path $dir 'speed-state.json'
$tokPerSec = 0.0
$peakTps = 0.0
if (Test-Path $statePath) {
    $prev = Get-Content -Raw -Encoding UTF8 $statePath | ConvertFrom-Json
    if ($prev -and $prev.sessionId -eq $sessionId) {
        $tokPerSec = [double]$prev.lastTps
        $peakTps = [double]$prev.peakTps
        if ($totalOut -gt [long]$prev.totalOut) {
            $dt = ($nowMs - [long]$prev.tsMs) / 1000.0
            if ($dt -ge 0.15 -and $dt -le 120) {
                $cur = ($totalOut - [long]$prev.totalOut) / $dt
                if ($cur -ge 0.5 -and $cur -le 600) {
                    $tokPerSec = [Math]::Round($cur, 1)
                    if ($tokPerSec -gt $peakTps) { $peakTps = $tokPerSec }
                }
            }
        }
    }
}
@{ sessionId = $sessionId; totalOut = $totalOut; tsMs = $nowMs; lastTps = $tokPerSec; peakTps = $peakTps } | ConvertTo-Json -Compress | Set-Content -Encoding UTF8 $statePath

$telPath = Join-Path $dir 'live-telemetry.json'
@{
    observedAt = [DateTimeOffset]::UtcNow.ToString('o')
    sessionId = $sessionId
    modelId = $data.model.id
    modelDisplayName = $modelName
    contextUsedPercentage = $ctxPct
    contextWindowSize = $data.context_window.context_window_size
    totalInputTokens = $totalIn
    totalOutputTokens = $totalOut
    fiveHourUsedPercentage = $fhUsed
    fiveHourResetsAtUnix = $fhReset
    sevenDayUsedPercentage = $sdUsed
    sevenDayResetsAtUnix = $sdReset
    tokensPerSecond = if ($tokPerSec -gt 0) { $tokPerSec } else { $null }
    peakTokensPerSecond = if ($peakTps -gt 0) { $peakTps } else { $null }
    sessionCostUsd = $costUsd
    transcriptPath = $data.transcript_path
} | ConvertTo-Json -Compress | Set-Content -Encoding UTF8 $telPath

$parts = [System.Collections.Generic.List[string]]::new()
$parts.Add("✦ $modelName")
if ($opts.showContextUsage -and $null -ne $ctxPct) { $parts.Add("Ctx $([Math]::Round([double]$ctxPct))%") }
if ($opts.showTokensPerSec -and $tokPerSec -gt 0) { $parts.Add("⚡ $($tokPerSec.ToString('0.0')) tok/s") }
$hasQuota = $false
if ($opts.showQuotaBars -and $null -ne $fhUsed) {
    $hasQuota = $true
    $rem = [Math]::Max(0, [Math]::Min(100, [Math]::Round(100.0 - [double]$fhUsed)))
    $parts.Add("5H余量 $rem%")
}
if ($opts.showQuotaBars -and $null -ne $sdUsed) {
    $hasQuota = $true
    $rem = [Math]::Max(0, [Math]::Min(100, [Math]::Round(100.0 - [double]$sdUsed)))
    $parts.Add("周余量 $rem%")
}
if ($opts.showSessionCost -and $null -ne $costUsd -and (-not $hasQuota -or [double]$costUsd -gt 0)) {
    $parts.Add("`$$(([double]$costUsd).ToString('0.000'))")
}
[Console]::Write(($parts -join ' · '))
""";
}
