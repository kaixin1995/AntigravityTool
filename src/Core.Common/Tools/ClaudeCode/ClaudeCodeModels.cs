namespace Core.Common.Tools.ClaudeCode;

/// <summary>Claude Code 账号 / API Provider 配置预设（支持多模型槽位、上下文窗口与运行参数）。</summary>
public sealed class ClaudeProviderProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "自定义 API";

    /// <summary>true = 官方 Claude Pro/Max OAuth 订阅模式（清除自定义 BASE_URL 与 AUTH_TOKEN）。</summary>
    public bool IsOfficialSubscription { get; set; }

    public string? BaseUrl { get; set; }
    public string? AuthToken { get; set; }

    // ---- 分别模型槽位映射 ----
    /// <summary>默认主模型（ANTHROPIC_MODEL）。</summary>
    public string? PrimaryModel { get; set; }
    /// <summary>Opus 槽位模型（ANTHROPIC_DEFAULT_OPUS_MODEL）。</summary>
    public string? OpusModel { get; set; }
    /// <summary>Sonnet 槽位模型（ANTHROPIC_DEFAULT_SONNET_MODEL）。</summary>
    public string? SonnetModel { get; set; }
    /// <summary>Haiku / 快速模型（ANTHROPIC_DEFAULT_HAIKU_MODEL + 兼容 ANTHROPIC_SMALL_FAST_MODEL）。</summary>
    public string? FastModel { get; set; }
    /// <summary>子智能体默认模型（CLAUDE_CODE_SUBAGENT_MODEL）。</summary>
    public string? SubagentModel { get; set; }

    // ---- 上下文与运行参数 ----
    /// <summary>上下文窗口模式：default（按模型默认）| 1m（自动为默认主模型附加 [1m] 扩展上下文）| 200k（标准）。</summary>
    public string ContextWindowMode { get; set; } = "default";
    /// <summary>自动压缩上下文阈值百分比（CLAUDE_AUTOCOMPACT_PCT_OVERRIDE，1~100，空则使用默认）。</summary>
    public int? AutoCompactPercent { get; set; }
    /// <summary>单轮最大输出 Token（CLAUDE_CODE_MAX_OUTPUT_TOKENS，如 32000 / 64000）。</summary>
    public int? MaxOutputTokens { get; set; }
    /// <summary>思考预算 Token（MAX_THINKING_TOKENS，0 表示关闭扩展思考）。</summary>
    public int? MaxThinkingTokens { get; set; }
    /// <summary>API 请求超时毫秒数（API_TIMEOUT_MS）。</summary>
    public int? ApiTimeoutMs { get; set; }
    /// <summary>禁用非必要后台遥测请求（CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1）。</summary>
    public bool DisableNonessentialTraffic { get; set; }
    /// <summary>禁用 Prompt Caching（DISABLE_PROMPT_CACHING=1，兼容部分不支持缓存头的中转站）。</summary>
    public bool DisablePromptCaching { get; set; }

    public string? Note { get; set; }

    public static ClaudeProviderProfile CreateOfficial() => new()
    {
        Id = "official",
        Name = "Anthropic 官方订阅 (Pro / Max)",
        IsOfficialSubscription = true,
        Note = "使用 Claude Code 原生 OAuth 登录与 5H / 周配额池，支持原生余量监控",
    };

    /// <summary>按上下文模式返回最终写入 ANTHROPIC_MODEL 的字符串。</summary>
    public string? ResolveEffectivePrimaryModel()
    {
        if (string.IsNullOrWhiteSpace(PrimaryModel)) return null;
        var m = PrimaryModel.Trim();
        if (string.Equals(ContextWindowMode, "1m", StringComparison.OrdinalIgnoreCase))
        {
            if (!m.Contains("[1m]", StringComparison.OrdinalIgnoreCase))
                return m + "[1m]";
            return m;
        }
        if (string.Equals(ContextWindowMode, "200k", StringComparison.OrdinalIgnoreCase))
        {
            return m.Replace("[1m]", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("[1M]", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();
        }
        return m;
    }
}

/// <summary>API 中转站模型拉取结果。</summary>
public sealed record ClaudeProviderModelsResult(
    bool Success,
    IReadOnlyList<string> Models,
    int LatencyMs,
    string Message);

/// <summary>API 中转站连通性测试结果。</summary>
public sealed record ClaudeProviderTestResult(
    bool Success,
    int LatencyMs,
    int? ModelsCount,
    int? MessagesStatusCode,
    string Summary);

/// <summary>Claude 官方 OAuth PKCE 登录会话。</summary>
public sealed record ClaudeOAuthSession(
    string AuthorizeUrl,
    string CodeVerifier,
    string State,
    string RedirectUri,
    DateTimeOffset CreatedAt);

/// <summary>Claude 官方 OAuth 令牌交换结果。</summary>
public sealed record ClaudeOAuthExchangeResult(
    bool Success,
    string Message,
    string? Email = null,
    string? OrganizationName = null,
    string? SubscriptionType = null,
    ClaudeOfficialAccountSnapshot? SavedSnapshot = null);

/// <summary>保存在 data/tools/claude-code/claude-enhancement.json 中的专属增强配置。</summary>
public sealed class ClaudeCodeEnhancementSettings
{
    /// <summary>是否启用 Claude Code 终端底部 statusLine 增强（余量 + tok/s + 上下文%）。</summary>
    public bool StatusLineEnabled { get; set; } = false;

    /// <summary>在终端状态栏显示 5H & 7 天周配额余量进度条与重置倒计时。</summary>
    public bool ShowQuotaBars { get; set; } = true;

    /// <summary>在终端状态栏与桌面端显示实时/单轮生成速度（tok/s）。</summary>
    public bool ShowTokensPerSec { get; set; } = true;

    /// <summary>在终端状态栏显示上下文窗口占用百分比。</summary>
    public bool ShowContextUsage { get; set; } = true;

    /// <summary>在终端状态栏显示本会话估算费用（第三方 API 模式下自动替代订阅余量）。</summary>
    public bool ShowSessionCost { get; set; } = true;

    /// <summary>状态栏配色风格：vivid（彩色进度条）| compact（紧凑高对比）| minimal（极简纯文本）。</summary>
    public string Theme { get; set; } = "vivid";

    /// <summary>当前激活的 Provider 配置 ID。</summary>
    public string ActiveProviderId { get; set; } = "official";

    /// <summary>已保存的官方与第三方 API 配置预设列表。</summary>
    public List<ClaudeProviderProfile> Providers { get; set; } = new()
    {
        ClaudeProviderProfile.CreateOfficial(),
    };

    /// <summary>已保存的 Claude 官方 OAuth 账号凭据快照（支持多官方账号一键切号）。</summary>
    public List<ClaudeOfficialAccountSnapshot> OfficialAccounts { get; set; } = new();

    /// <summary>当前激活的官方账号快照 ID（可选）。</summary>
    public string? ActiveOfficialAccountId { get; set; }

    public void EnsureDefaults()
    {
        Providers ??= new List<ClaudeProviderProfile>();
        OfficialAccounts ??= new List<ClaudeOfficialAccountSnapshot>();
        if (!Providers.Any(p => p.IsOfficialSubscription))
            Providers.Insert(0, ClaudeProviderProfile.CreateOfficial());
        if (string.IsNullOrWhiteSpace(ActiveProviderId)
            || !Providers.Any(p => string.Equals(p.Id, ActiveProviderId, StringComparison.OrdinalIgnoreCase)))
        {
            ActiveProviderId = Providers[0].Id;
        }
    }
}

/// <summary>保存的单个 Claude Code 官方 OAuth 账号凭据快照（用于多官方订阅账号一键切换）。</summary>
public sealed class ClaudeOfficialAccountSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "Claude 官方账号";
    public string Email { get; set; } = "";
    public string OrganizationName { get; set; } = "";
    public string SubscriptionType { get; set; } = "Official";
    public DateTimeOffset SavedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>备份自 ~/.claude/.credentials.json 的原文。</summary>
    public string? CredentialsFileJson { get; set; }

    /// <summary>备份自 ~/.claude.json 的 oauthAccount 节点原文。</summary>
    public string? OAuthAccountNodeJson { get; set; }
}

/// <summary>当前本机 Claude Code 实际登录与配置状态探测结果。</summary>
public sealed record ClaudeCurrentAccountInfo(
    bool IsThirdPartyApiMode,
    string ModeDisplay,
    string PrimaryIdentity,
    string DetailSummary,
    string StatusKind,
    bool HasOfficialCredentials,
    string? OfficialEmail,
    string? OfficialOrg,
    string? SubscriptionType,
    string? ActiveBaseUrl,
    string? ActiveModel);

/// <summary>由 Claude Code statusLine 助手原子回传的实时遥测与配额快照。</summary>
public sealed class ClaudeLiveTelemetrySnapshot
{
    public DateTimeOffset ObservedAt { get; set; }
    public string? SessionId { get; set; }
    public string? ModelId { get; set; }
    public string? ModelDisplayName { get; set; }

    public double? ContextUsedPercentage { get; set; }
    public long? ContextWindowSize { get; set; }
    public long? TotalInputTokens { get; set; }
    public long? TotalOutputTokens { get; set; }

    public double? FiveHourUsedPercentage { get; set; }
    public long? FiveHourResetsAtUnix { get; set; }
    public double? SevenDayUsedPercentage { get; set; }
    public long? SevenDayResetsAtUnix { get; set; }

    public double? TokensPerSecond { get; set; }
    public double? PeakTokensPerSecond { get; set; }
    public double? SessionCostUsd { get; set; }
    public string? TranscriptPath { get; set; }

    public double? FiveHourRemainingPercentage => FiveHourUsedPercentage.HasValue
        ? Math.Clamp(100.0 - FiveHourUsedPercentage.Value, 0.0, 100.0)
        : null;

    public double? SevenDayRemainingPercentage => SevenDayUsedPercentage.HasValue
        ? Math.Clamp(100.0 - SevenDayUsedPercentage.Value, 0.0, 100.0)
        : null;
}

/// <summary>从 ~/.claude/projects/**/*.jsonl 解析出的单个 Claude Code 会话统计。</summary>
public sealed record ClaudeSessionUsageRecord(
    string SessionId,
    string ProjectName,
    string Title,
    string PrimaryModel,
    int AssistantTurns,
    long InputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    double? AverageTokensPerSec,
    double? EstimatedCostUsd,
    DateTimeOffset LastActiveAt);
