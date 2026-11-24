using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Accounts.GoogleApi;
using Core.Accounts.OAuth;
using Core.Accounts.Models;
using Core.Common.Logging;

namespace Core.Accounts.Quota;

// ---------- 上游响应 DTO ----------

public class QuotaApiResponse
{
    [JsonPropertyName("models")] public Dictionary<string, OfficialModelInfo>? Models { get; set; }
    [JsonPropertyName("deprecatedModelIds")] public Dictionary<string, DeprecatedModelInfo>? DeprecatedModelIds { get; set; }
    [JsonPropertyName("agentModelSorts")] public List<AgentModelSort>? AgentModelSorts { get; set; }
    [JsonPropertyName("imageGenerationModelIds")] public List<string>? ImageGenerationModelIds { get; set; }
    [JsonPropertyName("tieredModelIds")] public Dictionary<string, List<string>>? TieredModelIds { get; set; }
}

public class OfficialModelInfo
{
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("maxOutputTokens")] public long? MaxOutputTokens { get; set; }
    [JsonPropertyName("maxTokens")] public long? MaxTokens { get; set; }
    [JsonPropertyName("supportsThinking")] public bool? SupportsThinking { get; set; }
    [JsonPropertyName("thinkingBudget")] public long? ThinkingBudget { get; set; }
    [JsonPropertyName("supportsImages")] public bool? SupportsImages { get; set; }
    [JsonPropertyName("recommended")] public bool? Recommended { get; set; }
    [JsonPropertyName("disabled")] public bool? Disabled { get; set; }
    [JsonPropertyName("quotaInfo")] public OfficialQuotaInfo? QuotaInfo { get; set; }

    [JsonIgnore] public bool IsDisabled => Disabled == true
        || Model.Contains("-disabled", StringComparison.OrdinalIgnoreCase)
        || Model.EndsWith("_disabled", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Model, "gemini-flash-worker-agy", StringComparison.OrdinalIgnoreCase);
}

public class OfficialQuotaInfo
{
    [JsonPropertyName("remainingFraction")] public double? RemainingFraction { get; set; }
    [JsonPropertyName("resetTime")] public string? ResetTime { get; set; }
}

public class DeprecatedModelInfo
{
    [JsonPropertyName("newModelId")] public string NewModelId { get; set; } = "";
}

public class AgentModelSort
{
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("groups")] public List<AgentModelSortGroup> Groups { get; set; } = new();
}

public class AgentModelSortGroup
{
    [JsonPropertyName("modelIds")] public List<string> ModelIds { get; set; } = new();
}

public class QuotaSummaryResponse
{
    [JsonPropertyName("groups")] public List<QuotaSummaryGroup>? Groups { get; set; }
}

public class QuotaSummaryGroup
{
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("buckets")] public List<QuotaSummaryBucket>? Buckets { get; set; }
}

public class QuotaSummaryBucket
{
    [JsonPropertyName("bucketId")] public string? BucketId { get; set; }
    [JsonPropertyName("window")] public string? Window { get; set; }
    [JsonPropertyName("remainingFraction")] public double? RemainingFraction { get; set; }
    [JsonPropertyName("resetTime")] public string? ResetTime { get; set; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
}

public class LoadProjectResponse
{
    [JsonPropertyName("cloudaicompanionProject")] public string? ProjectId { get; set; }
    [JsonPropertyName("currentTier")] public TierInfo? CurrentTier { get; set; }
    [JsonPropertyName("paidTier")] public TierInfo? PaidTier { get; set; }
    [JsonPropertyName("allowedTiers")] public List<TierInfo>? AllowedTiers { get; set; }
}

public class TierInfo
{
    [JsonPropertyName("isDefault")] public bool? IsDefault { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("quotaTier")] public string? QuotaTier { get; set; }
}

public record QuotaFetchOutcome(Account Account, string? ProjectId, bool NeedTokenRefresh, string? Error, bool UsedCachedQuota = false);

public record TokenEnsureResult(bool Success, bool ConfirmedInvalidGrant, string? Error);

/// <summary>
/// 配额刷新管线（照搬 AM modules/quota.rs fetch_quota_with_cache，裁剪封禁探针）：
/// loadCodeAssist（project+tier 权威）→ fetchAvailableModels（模型目录+模型级配额）
/// → retrieveUserQuotaSummary（weekly+5h 双桶）→ 合并（模型 0% 优先，否则取较严格值）→ 3P 隔离。
/// </summary>
public class QuotaRefresher
{
    private static readonly string[] LoadProjectEndpoints =
    {
        "https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist",
        "https://daily-cloudcode-pa.sandbox.googleapis.com/v1internal:loadCodeAssist",
        "https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist",
    };

    private static readonly string[] QuotaApiEndpoints =
    {
        "https://daily-cloudcode-pa.googleapis.com/v1internal:fetchAvailableModels",
        "https://daily-cloudcode-pa.sandbox.googleapis.com/v1internal:fetchAvailableModels",
    };

    private static readonly string[] QuotaSummaryEndpoints =
    {
        "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary",
        "https://daily-cloudcode-pa.sandbox.googleapis.com/v1internal:retrieveUserQuotaSummary",
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> SummaryForbiddenUntil = new(StringComparer.Ordinal);
    private static readonly TimeSpan Summary403Cooldown = TimeSpan.FromHours(6);

    private readonly OAuthService _oauth;
    private readonly OutboundProxyOptions _proxyOptions;
    private readonly HttpClient? _clientOverride;

    public QuotaRefresher(OutboundProxyOptions proxyOptions)
        : this(proxyOptions, clientOverride: null)
    {
    }

    internal QuotaRefresher(OutboundProxyOptions proxyOptions, HttpClient? clientOverride)
    {
        _proxyOptions = proxyOptions ?? OutboundProxyOptions.SystemDefault;
        _oauth = new OAuthService(_proxyOptions);
        _clientOverride = clientOverride;
    }

    public QuotaRefresher(string? proxyHost = null, int proxyPort = 0, string? proxyUser = null, string? proxyPass = null)
        : this(!string.IsNullOrWhiteSpace(proxyHost) && proxyPort > 0
            ? new OutboundProxyOptions(OutboundProxyMode.Upstream, proxyHost, proxyPort, proxyUser, proxyPass)
            : OutboundProxyOptions.SystemDefault)
    {
    }

    public OAuthService OAuth => _oauth;
    public OutboundProxyOptions ProxyOptions => _proxyOptions;

    private HttpClient Client => _clientOverride ?? GoogleApiClientFactory.GetClient(_proxyOptions);

    internal static void ClearSummary403Cache() => SummaryForbiddenUntil.Clear();

    private HttpRequestMessage NewRequest(HttpMethod method, string url, string? accessToken = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (accessToken is not null)
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        // antigravity/hub/2.33.0 包含双斜杠，必须用 TryAddWithoutValidation 绕过 .NET RFC ProductInfo 严格校验
        req.Headers.TryAddWithoutValidation("User-Agent", HubFingerprint.Current());
        return req;
    }

    // ---------- 对外主流程 ----------

    /// <summary>
    /// 确保 token 新鲜（到期前 900s 或 forceRefresh 时刷新）。
    /// 仅在 invalid_grant 两次确认后才禁用账号；网络/临时错误不误杀账号。
    /// </summary>
    public async Task<TokenEnsureResult> EnsureFreshTokenWithStatusAsync(
        Account account, Func<Account, Task> persist, bool forceRefresh = false)
    {
        var now = Account.NowSec();
        if (!forceRefresh && account.Token.ExpiryTimestamp > now + 900 && !string.IsNullOrEmpty(account.Token.AccessToken))
            return new TokenEnsureResult(true, false, null);

        var client = OAuthClients.Get(account.Token.OauthClientKey);
        var refresh = await _oauth.RefreshTokenWithStatusAsync(account.Token.RefreshToken, client);
        if (!refresh.Success || refresh.Token is null)
        {
            if (refresh.ConfirmedInvalidGrant)
            {
                account.Disabled = true;
                account.DisabledAt = now;
                account.DisabledReason = "invalid_grant: refresh_token 已失效，请重新授权";
                await persist(account);
                AppLog.Warn($"账号 {account.Email} 的 refresh_token 已失效（二次确认）");
                return new TokenEnsureResult(false, true, "refresh_token 已失效，请重新授权");
            }
            AppLog.Warn($"账号 {account.Email} token 刷新临时失败（不禁用账号）：{refresh.Error}");
            return new TokenEnsureResult(false, false, refresh.Error ?? "网络请求失败");
        }

        account.Token.AccessToken = refresh.Token.AccessToken;
        account.Token.ExpiresIn = refresh.Token.ExpiresIn;
        account.Token.ExpiryTimestamp = now + refresh.Token.ExpiresIn;
        if (!string.IsNullOrEmpty(refresh.Token.RefreshToken)) account.Token.RefreshToken = refresh.Token.RefreshToken;
        if (!string.IsNullOrEmpty(refresh.Token.IdToken)) account.Token.IdToken = refresh.Token.IdToken;
        if (account.IsOauthInvalid)
        {
            account.Disabled = false;
            account.DisabledReason = null;
            account.DisabledAt = null;
        }
        await persist(account);
        AppLog.Info($"账号 {account.Email} token 已刷新");
        return new TokenEnsureResult(true, false, null);
    }

    /// <summary>兼容旧签名：确保 token 新鲜。</summary>
    public async Task<bool> EnsureFreshTokenAsync(Account account, Func<Account, Task> persist)
        => (await EnsureFreshTokenWithStatusAsync(account, persist)).Success;

    /// <summary>完整刷新流程（自动确保 token 新鲜 + 遇 401 强制刷新重试一次 + 持久化）。</summary>
    public async Task<QuotaFetchOutcome> RefreshWithAutoRetryAsync(Account account, Func<Account, Task> persist)
    {
        var tokenState = await EnsureFreshTokenWithStatusAsync(account, persist);
        if (!tokenState.Success)
            return new QuotaFetchOutcome(account, account.Token.ProjectId, NeedTokenRefresh: false, tokenState.Error ?? "token 刷新失败");

        var outcome = await RefreshAsync(account);
        if (outcome.NeedTokenRefresh)
        {
            AppLog.Info($"账号 {account.Email} 配额接口返回 401，强制刷新 token 后重试");
            var retryToken = await EnsureFreshTokenWithStatusAsync(account, persist, forceRefresh: true);
            if (!retryToken.Success)
                return new QuotaFetchOutcome(account, account.Token.ProjectId, NeedTokenRefresh: false, retryToken.Error ?? "token 刷新失败");
            outcome = await RefreshAsync(account);
        }

        await persist(outcome.Account);
        return outcome;
    }

    /// <summary>补齐 userinfo 邮箱/名字（首次添加时）。</summary>
    public async Task<string?> FetchEmailAsync(string accessToken) => await _oauth.FetchEmailAsync(accessToken);

    /// <summary>
    /// 完整配额刷新。返回更新后的账号（内部已合并最新分组配额数据与 ProjectId）。
    /// </summary>
    public async Task<QuotaFetchOutcome> RefreshAsync(Account account)
    {
        string? projectId = account.Token.ProjectId;
        string? rawTier = null;

        // 1. loadCodeAssist（tier 唯一权威；每次都调用——防错误 tier 永不自愈）
        var (freshProject, freshTier) = await FetchProjectAsync(account);
        if (!string.IsNullOrWhiteSpace(freshProject))
        {
            projectId = freshProject;
            account.Token.ProjectId = freshProject;
        }
        rawTier = freshTier;

        // 2 & 3. fetchAvailableModels 与 retrieveUserQuotaSummary 无先后依赖，并行发起显著降低总 RTT
        var summaryCacheKey = $"{account.Id}|{rawTier ?? account.RawTier ?? ""}|{projectId ?? ""}";
        var modelsTask = FetchAvailableModelsRawAsync(account, projectId);
        var summaryTask = FetchQuotaSummaryAsync(account, projectId, summaryCacheKey);
        await Task.WhenAll(modelsTask, summaryTask);

        var (modelsResponse, modelsError) = modelsTask.Result;
        if (modelsError?.NeedTokenRefresh == true)
            return new QuotaFetchOutcome(account, projectId, NeedTokenRefresh: true, null);
        if (modelsError?.RateLimited == true)
        {
            account.RawTier = rawTier ?? account.RawTier;
            account.SubscriptionTier = SubscriptionTier.Resolve(account.RawTier ?? account.SubscriptionTier, account.Token.IsGcpTos);
            bool hasCached = account.QuotaGroups.Count > 0 || account.Models.Count > 0;
            return new QuotaFetchOutcome(account, projectId, NeedTokenRefresh: false,
                hasCached ? "配额接口限流（429），已保留上次缓存配额" : "配额接口限流（429），请稍后重试",
                UsedCachedQuota: hasCached);
        }

        // 在 ApplyModels 之前写入分组双桶，保证分组配额参与合并与 3P 隔离
        var (groups, summaryGot403) = summaryTask.Result;
        if (groups is not null)
            account.QuotaGroups = groups;

        // 4. 合并模型配额 + 分组双桶 + 3P 隔离
        if (modelsResponse is not null)
        {
            // 仅当账号本身健康（fetchAvailableModels 成功）而摘要端点仍 403 时，才记入 6 小时冷却；
            // 防止 PRO 账号因临时 validation_required 同时 403 被误冷却 6 小时
            if (summaryGot403 && modelsError is null)
            {
                SummaryForbiddenUntil[summaryCacheKey] = DateTimeOffset.UtcNow.Add(Summary403Cooldown);
                AppLog.Debug($"账号 {account.Email} 配额摘要端点返回 403，已缓存跳过 {Summary403Cooldown.TotalHours:0} 小时（不影响模型列表配额）");
            }
            // 请求成功即清除陈旧的 403 标记
            account.Forbidden = false;
            account.ForbiddenReason = null;
            ApplyModels(account, modelsResponse);
        }

        // 5. tier 归一化（个人号 standard-tier 归为 FREE，GCP 企业号归为 ENTERPRISE）
        account.RawTier = rawTier ?? account.RawTier;
        account.SubscriptionTier = SubscriptionTier.Resolve(account.RawTier ?? account.SubscriptionTier, account.Token.IsGcpTos);

        return new QuotaFetchOutcome(account, projectId, NeedTokenRefresh: false, modelsError?.Error);
    }

    // ---------- loadCodeAssist ----------

    private async Task<(string? ProjectId, string? RawTier)> FetchProjectAsync(Account account)
    {
        var meta = JsonSerializer.Serialize(new { metadata = new { ideType = "ANTIGRAVITY" } });
        foreach (var ep in LoadProjectEndpoints)
        {
            try
            {
                using var req = NewRequest(HttpMethod.Post, ep, account.Token.AccessToken);
                req.Content = new StringContent(meta, Encoding.UTF8, "application/json");
                using var res = await Client.SendAsync(req);
                if (!res.IsSuccessStatusCode)
                {
                    if ((int)res.StatusCode == 401) return (null, null);
                    continue;
                }
                var data = JsonUtil.TryDeserialize<LoadProjectResponse>(await res.Content.ReadAsStringAsync());
                if (data is null) continue;

                // tier 提取优先级：paid_tier > current_tier > allowed_tiers 中 free/default（照搬 AM）
                var rawTier =
                    data.PaidTier?.Id ?? data.PaidTier?.Name
                    ?? data.CurrentTier?.Id ?? data.CurrentTier?.Name
                    ?? data.AllowedTiers?
                        .FirstOrDefault(t => t.Id == "free-tier" || t.IsDefault == true)?
                        .Id ?? data.AllowedTiers?.FirstOrDefault()?.Name
                    ?? "free-tier";
                return (data.ProjectId, rawTier);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"loadCodeAssist {ep} 失败：{ex.Message}");
            }
        }
        return (null, null);
    }

    // ---------- fetchAvailableModels ----------

    private record ModelFetchError(bool NeedTokenRefresh, string? Error, bool RateLimited = false);

    private async Task<(QuotaApiResponse? Response, ModelFetchError? Error)> FetchAvailableModelsRawAsync(Account account, string? projectId)
    {
        var payload = string.IsNullOrWhiteSpace(projectId)
            ? "{}"
            : JsonSerializer.Serialize(new { project = projectId });

        bool saw429 = false;
        foreach (var ep in QuotaApiEndpoints)
        {
            try
            {
                using var req = NewRequest(HttpMethod.Post, ep, account.Token.AccessToken);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var res = await Client.SendAsync(req);
                var status = (int)res.StatusCode;
                var body = await res.Content.ReadAsStringAsync();

                if (status == 401)
                    return (null, new ModelFetchError(NeedTokenRefresh: true, null));

                if (status == 403)
                {
                    MarkForbidden(account, body);
                    return (null, new ModelFetchError(false, $"403: {Truncate(body)}"));
                }

                if (status == 429)
                {
                    saw429 = true;
                    AppLog.Warn($"配额 API {ep} 返回 429 限流，尝试下一端点");
                    continue;
                }

                if (status >= 400)
                {
                    AppLog.Warn($"配额 API {ep} 返回 {status}，尝试下一端点");
                    continue;
                }

                var response = JsonUtil.TryDeserialize<QuotaApiResponse>(body);
                if (response?.Models is null) continue;

                return (response, null);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"配额 API 请求失败 {ep}：{ex.Message}");
            }
        }
        return saw429
            ? (null, new ModelFetchError(false, "配额接口限流（429）", RateLimited: true))
            : (null, new ModelFetchError(false, "所有配额端点均失败"));
    }

    /// <summary>
    /// 从模型 quotaInfo 推导百分比（对齐 AM model_quota_percentage）：
    /// Proto3 JSON 省略值为 0 的字段：带 resetTime 但缺 remainingFraction 表示已耗尽 0%。
    /// </summary>
    internal static int? ResolveModelQuotaPercentage(OfficialQuotaInfo? quotaInfo)
    {
        if (quotaInfo is null) return null;
        if (quotaInfo.RemainingFraction.HasValue)
            return Math.Clamp((int)Math.Round(quotaInfo.RemainingFraction.Value * 100.0), 0, 100);
        if (!string.IsNullOrWhiteSpace(quotaInfo.ResetTime))
            return 0;
        return null;
    }

    internal static void ApplyModels(Account account, QuotaApiResponse response)
    {
        if (response.Models is null) return;

        var officialSupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sort in response.AgentModelSorts ?? new())
            foreach (var g in sort.Groups)
                foreach (var id in g.ModelIds)
                    officialSupported.Add(id.Trim());
        foreach (var id in response.ImageGenerationModelIds ?? new())
            officialSupported.Add(id.Trim());
        foreach (var ids in (response.TieredModelIds ?? new()).Values)
            foreach (var id in ids)
                officialSupported.Add(id.Trim());

        var groups = account.QuotaGroups;
        var models = new List<ModelQuota>();

        foreach (var (name, info) in response.Models)
        {
            var nameLower = name.Trim().ToLowerInvariant();
            if (info.IsDisabled) continue;
            if (officialSupported.Count > 0 && !officialSupported.Contains(nameLower)) continue;
            if (!IsModelCompliant(nameLower)) continue;

            int? modelPct = ResolveModelQuotaPercentage(info.QuotaInfo);
            var modelReset = info.QuotaInfo?.ResetTime;

            // 分组配额匹配（严格按模型家族匹配，绝不跨家族回退污染）
            int? groupPct = null;
            string? groupReset = null;
            var group = MatchGroupForModel(groups, nameLower);
            if (group is not null)
            {
                var bucket = ChooseStrictestBucket(group);
                if (bucket is not null)
                {
                    groupPct = bucket.Percentage;
                    if (!string.IsNullOrEmpty(bucket.ResetTime)) groupReset = bucket.ResetTime;
                }
            }

            // 合并策略：模型 0% 优先；两者皆有取较严格；两者皆缺省 100%
            int finalPct; string finalReset;
            switch (modelPct, groupPct)
            {
                case ( { } m, { } g) when m <= 0:
                    finalPct = 0; finalReset = modelReset ?? groupReset ?? ""; break;
                case ( { } m, { } g):
                    finalPct = Math.Min(m, g);
                    finalReset = finalPct == g ? (groupReset ?? modelReset ?? "") : (modelReset ?? groupReset ?? "");
                    break;
                case ( { } m, null):
                    finalPct = m; finalReset = modelReset ?? ""; break;
                case (null, { } g):
                    finalPct = g; finalReset = groupReset ?? ""; break;
                default:
                    finalPct = 100; finalReset = ""; break;
            }

            models.Add(new ModelQuota
            {
                Name = name,
                Percentage = finalPct,
                ResetTime = finalReset,
                DisplayName = info.DisplayName,
                SupportsImages = info.SupportsImages,
                SupportsThinking = info.SupportsThinking,
                ThinkingBudget = info.ThinkingBudget is > int.MaxValue ? int.MaxValue : (int?)info.ThinkingBudget,
                Recommended = info.Recommended,
                MaxTokens = info.MaxTokens is > int.MaxValue ? int.MaxValue : (int?)info.MaxTokens,
                MaxOutputTokens = info.MaxOutputTokens is > int.MaxValue ? int.MaxValue : (int?)info.MaxOutputTokens,
            });
        }

        // 若账号无任何 Claude/GPT 模型 → 剔除虚假 3P 分组（照搬 AM 3P ISOLATION）
        bool hasThirdParty = models.Any(m => m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                                           || m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase));
        if (!hasThirdParty)
        {
            account.QuotaGroups = account.QuotaGroups
                .Where(g => !g.DisplayName.Contains("claude", StringComparison.OrdinalIgnoreCase)
                         && !g.DisplayName.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                         && !g.DisplayName.Contains("3p", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        account.Models = models;
    }

    /// <summary>基准线（照搬 AM is_model_compliant_with_baseline 简化版）：过滤遗留内部条目。</summary>
    private static bool IsModelCompliant(string nameLower)
    {
        if (nameLower.Contains("chat_")) return false;
        if (nameLower.StartsWith("gemini-2")) return false;           // Gemini≤2.x 全下线
        if (nameLower.StartsWith("gemini-1")) return false;
        if (nameLower.Contains("3-flash-agent") || nameLower.Contains("3.5-flash-low")) return false;
        return true;
    }

    private static QuotaGroup? MatchGroupForModel(List<QuotaGroup> groups, string modelName)
    {
        bool isArgonOrNeon = modelName.Contains("argon", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("neon", StringComparison.OrdinalIgnoreCase);
        bool hasSeparateArgonGroup = groups.Any(IsSeparateArgonGroup);

        // 仅当服务端仍返回独立 Argon 分组时才走独立分组；Google 新政策合并后 Argon/Neon/Carbon/Hydrogen 均归属主 Gemini 分组
        if (isArgonOrNeon && hasSeparateArgonGroup)
            return groups.FirstOrDefault(IsSeparateArgonGroup);

        bool isClaudeOrGpt = modelName.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
            || modelName.StartsWith("gpt", StringComparison.OrdinalIgnoreCase);
        bool isGemini = modelName.StartsWith("gemini", StringComparison.OrdinalIgnoreCase);

        foreach (var g in groups)
        {
            if (IsSeparateArgonGroup(g)) continue;
            var gname = g.DisplayName ?? "";

            bool groupThirdParty = gname.Contains("claude", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("3p", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("3p", StringComparison.OrdinalIgnoreCase));

            if (isClaudeOrGpt && groupThirdParty) return g;
            if (isGemini && !groupThirdParty && (gname.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase))))
                return g;
        }
        return null;
    }

    private static bool IsSeparateArgonGroup(QuotaGroup g)
    {
        var gname = g.DisplayName ?? "";
        return gname.Contains("argon", StringComparison.OrdinalIgnoreCase)
            || gname.Contains("neon", StringComparison.OrdinalIgnoreCase)
            || g.Buckets.Any(b => b.BucketId.Contains("argon", StringComparison.OrdinalIgnoreCase)
                               || b.BucketId.Contains("neon", StringComparison.OrdinalIgnoreCase));
    }

    private static QuotaBucket? ChooseStrictestBucket(QuotaGroup group)
    {
        var bucket5h = group.Buckets.FirstOrDefault(b =>
            b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("hour", StringComparison.OrdinalIgnoreCase));
        var bucketWeekly = group.Buckets.FirstOrDefault(b =>
            b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
            || b.Window.Contains("7d", StringComparison.OrdinalIgnoreCase)
            || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));

        return (bucket5h, bucketWeekly) switch
        {
            (null, null) => group.Buckets.FirstOrDefault(),
            ( { } h, null) => h,
            (null, { } w) => w,
            ( { } h, { } w) => w.RemainingFraction <= 0.001 ? w
                : h.RemainingFraction <= w.RemainingFraction ? h : w,
        };
    }

    // ---------- retrieveUserQuotaSummary ----------

    private async Task<(List<QuotaGroup>? Groups, bool Got403)> FetchQuotaSummaryAsync(Account account, string? projectId, string summaryCacheKey)
    {
        if (SummaryForbiddenUntil.TryGetValue(summaryCacheKey, out var blockedUntil))
        {
            if (DateTimeOffset.UtcNow < blockedUntil)
                return (null, false);
            SummaryForbiddenUntil.TryRemove(summaryCacheKey, out _);
        }

        var payload = string.IsNullOrWhiteSpace(projectId)
            ? "{}"
            : JsonSerializer.Serialize(new { project = projectId });

        foreach (var ep in QuotaSummaryEndpoints)
        {
            try
            {
                using var req = NewRequest(HttpMethod.Post, ep, account.Token.AccessToken);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var res = await Client.SendAsync(req);
                if (!res.IsSuccessStatusCode)
                {
                    int status = (int)res.StatusCode;
                    // 401：token 过期直接中止，由上层走 401 刷新重试，不白打 sandbox
                    if (status == 401)
                        return (null, false);
                    // 403：不再盲打 sandbox 浪费 RTT，由上层在确认账号健康后再记入 6 小时冷却
                    if (status == 403)
                        return (null, true);
                    AppLog.Warn($"配额摘要 {ep} 返回 {status}，尝试下一端点");
                    continue;
                }
                var summary = JsonUtil.TryDeserialize<QuotaSummaryResponse>(await res.Content.ReadAsStringAsync());
                if (summary?.Groups is null) continue;

                var list = summary.Groups.Select(g => new QuotaGroup
                {
                    DisplayName = g.DisplayName ?? "",
                    Description = g.Description,
                    Buckets = (g.Buckets ?? new())
                        .Where(b => b.RemainingFraction.HasValue || !string.IsNullOrWhiteSpace(b.ResetTime))
                        .Select(b => new QuotaBucket
                        {
                            BucketId = b.BucketId ?? "",
                            Window = b.Window ?? "",
                            RemainingFraction = b.RemainingFraction ?? 0.0,
                            ResetTime = b.ResetTime ?? "",
                            ObservedAt = Account.NowSec(),
                        }).ToList(),
                }).ToList();
                return (list, false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"配额摘要请求失败 {ep}：{ex.Message}");
            }
        }
        return (null, false);
    }

    // ---------- 403 分类 ----------

    private static void MarkForbidden(Account account, string body)
    {
        var lower = body.ToLowerInvariant();
        bool isValidation = lower.Contains("validation_required")
            || lower.Contains("verify your account")
            || lower.Contains("validation_url");
        if (isValidation)
        {
            account.ValidationBlockedUntil = Account.NowSec() + 600; // 10 分钟
            account.ValidationReason = Truncate(body);
        }
        else
        {
            account.Forbidden = true;
            account.ForbiddenReason = $"Forbidden (403): {Truncate(body)}";
        }
    }

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
