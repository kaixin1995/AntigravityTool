using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Enhancement.Injection;
using Core.Enhancement.Settings;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>RPC 分发器需要的运行环境。</summary>
public sealed class EnhancementRpcOptions
{
    public required IEnhancementSettingsStore Settings { get; init; }

    /// <summary>增强数据目录：pricing.json、quota-samples.json、account-timeline.json、update-check.json。</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Antigravity 的本地会话数据目录，默认 ~\.gemini\antigravity。</summary>
    public string AntigravityDataDirectory { get; init; } = Core.Enhancement.EnhancementPaths.AntigravityDataDirectory();

    /// <summary>本软件里已保存的账号数（决定账号使用时间线第一条记录从何时算起）。</summary>
    public Func<int> KnownAccountCount { get; init; } = () => 0;

    /// <summary>本地日志、额度样本与用量明细的保留天数（默认 30 天，支持 1 ~ 365 自定义）。</summary>
    public Func<int> RetentionDays { get; init; } = () => 30;

    /// <summary>可选的外部热覆盖脚本目录（为空时不启用外部覆盖）。</summary>
    public string? ScriptOverrideDirectory { get; init; }

    /// <summary>出站 HTTP（按本软件的自身代理模式发出）；不提供时使用系统默认。</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? SendHttp { get; init; }

    public Func<double>? Now { get; init; }
}

/// <summary>按时间范围与账号汇总的本地用量与参考费用（供「参考费用」页顶部的看板汇总卡展示）。</summary>
public sealed record UsageSummaryResult(
    int TotalRequests,
    int PricedRequests,
    int ErrorCount,
    double TotalTokens,
    double OutputTokens,
    double? CacheHitPercent,
    double TotalCostUsd,
    IReadOnlyList<string> AccountEmails);

/// <summary>按模型聚合的健康率与用量分布行（承接原 Powertools 看板里的模型健康与用量分布）。</summary>
public sealed record ModelBreakdownRow(
    string Model,
    int Requests,
    int SuccessCount,
    int ErrorCount,
    double SuccessRatePercent,
    double TotalTokens,
    double OutputTokens,
    double TokenSharePercent,
    double CostUsd);

/// <summary>单次模型请求事件明细行（承接原 Powertools「请求事件」页）。</summary>
public sealed record RequestEventRow(
    string Model,
    double InputTokens,
    double CacheReadTokens,
    double OutputTokens,
    double? CacheHitPercent,
    double? Tps,
    double? TtftMs,
    double? CostUsd,
    string Status,
    string Error,
    DateTimeOffset? Timestamp,
    string AccountEmail = "");

/// <summary>错误 / 重试事件明细行（承接原 Powertools「错误事件」页）。</summary>
public sealed record ErrorEventRow(
    string Model,
    string Error,
    DateTimeOffset? Timestamp,
    string AccountEmail = "");

/// <summary>完整的本地用量看板数据包（概览 + 模型分布 + 请求事件 + 错误事件）。</summary>
public sealed record DashboardAnalyticsResult(
    UsageSummaryResult Summary,
    int SuccessCount,
    double InputTokens,
    double CacheReadTokens,
    double? AverageCostPerRequestUsd,
    IReadOnlyList<ModelBreakdownRow> Models,
    IReadOnlyList<RequestEventRow> Requests,
    IReadOnlyList<ErrorEventRow> Errors);

/// <summary>一个会话的用量与参考费用（"参考费用"页的一行）。</summary>
public sealed record SessionUsageRow(
    string ConversationId,
    string Title,
    string Model,
    int RequestCount,
    double TotalTokens,
    double OutputTokens,
    double? CacheHitPercent,
    double? Tps,
    double? AverageTtftMs,
    int TurnCount,
    double? CostUsd,
    DateTimeOffset? UpdatedAt,
    string AccountEmail = "");

/// <summary>
/// 应答注入脚本发来的调用（移植上游 native-host.mjs 里的 RPC 分发，不含 SSH 远程、WSL、多账号与带代理重启）。
/// 任何异常都会被宿主转成 {error} 回给页面，这里只管按方法名分发。
/// </summary>
public sealed class EnhancementRpcDispatcher : IEnhancementRpcHandler
{
    private static readonly System.Text.RegularExpressions.Regex ValidConversationId = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly EnhancementRpcOptions _options;
    private readonly SessionParser _sessions;
    private readonly ConversationDatabaseReader _database;
    private readonly UsageDashboard _dashboard;
    private readonly PricingStore _pricing;
    private readonly QuotaTracker _quota;
    private readonly UpdateChecker _updates;
    private readonly UpstreamScriptSyncer _syncer;
    private readonly LocalFiles _files = new();

    /// <summary>用户在 Antigravity 的设置页里改了增强设置（已经写入存储）。</summary>
    public event Action<EnhancementSettings>? SettingsChangedFromPage;

    public EnhancementRpcDispatcher(EnhancementRpcOptions options)
    {
        _options = options;
        double Now() => options.Now?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var send = options.SendHttp ?? DefaultSend;
        _database = new ConversationDatabaseReader();
        _sessions = new SessionParser(_database, Now);
        _dashboard = new UsageDashboard(_database, Now);
        _pricing = new PricingStore(options.DataDirectory, send);
        _quota = new QuotaTracker(options.DataDirectory, Now, () => Math.Clamp(options.RetentionDays?.Invoke() ?? 30, 1, 365));
        _updates = new UpdateChecker(options.DataDirectory, send, Now);
        _syncer = new UpstreamScriptSyncer(send);
    }

    /// <summary>按保留天数立即清理超过保留期的额度样本与账号时间线。</summary>
    public int PruneRetentionData(int retentionDays) => _quota.Prune(retentionDays);

    /// <summary>额度容量估算（供本软件界面读取）。</summary>
    public QuotaTracker Quota => _quota;

    /// <summary>最近一次会话状态（供本软件界面显示"当前会话"）。</summary>
    public JsonObject? LastState { get; private set; }

    /// <summary>最近若干个会话的用量与参考费用（供本软件的"参考费用"页显示，支持按账号与保留天数过滤）；解析较慢，放在线程池上执行。</summary>
    public Task<List<SessionUsageRow>> GetRecentSessionUsageAsync(int limit = 12, string? accountEmail = null, CancellationToken ct = default) => Task.Run(() =>
    {
        JsonArray? rates = _pricing.Get()["rates"] as JsonArray;
        string pricingMode = _options.Settings.Get().PricingMode;
        string normalizedAccount = (accountEmail ?? "").Trim().ToLowerInvariant();
        int retentionDays = Math.Clamp(_options.RetentionDays?.Invoke() ?? 30, 1, 365);
        double retentionCutoffMs = Now - retentionDays * 86_400_000.0;
        int maxRows = Math.Clamp(limit, 1, 50);

        var rows = new List<SessionUsageRow>();
        foreach (var entry in _sessions.ListRecentConversations(_options.AntigravityDataDirectory))
        {
            if (rows.Count >= maxRows) break;
            ct.ThrowIfCancellationRequested();
            string? id = Js.Text(entry?["conversationId"]);
            if (id is null) continue;
            double? updatedAtMs = Js.Finite(entry?["updatedAtMs"]);
            if (updatedAtMs is { } ts && ts > 0 && ts < retentionCutoffMs) continue;
            string email = updatedAtMs is { } tsForEmail && tsForEmail > 0 ? _quota.EmailAt(tsForEmail) : "";
            if (normalizedAccount.Length > 0 && !string.Equals(email, normalizedAccount, StringComparison.OrdinalIgnoreCase)) continue;

            JsonObject parsed = _sessions.Parse(id, includeSessions: false, strict: true, execution: null, _options.AntigravityDataDirectory);
            JsonObject? telemetry = parsed["telemetry"] as JsonObject;
            rows.Add(new SessionUsageRow(
                ConversationId: id,
                Title: Js.Text(entry?["title"]) ?? "",
                Model: Js.Text(parsed["modelName"]) ?? "",
                RequestCount: (int)(Js.Finite(telemetry?["requestCount"]) ?? 0),
                TotalTokens: Js.Finite(telemetry?["totalTokens"]) ?? 0,
                OutputTokens: Js.Finite(telemetry?["outputTokens"]) ?? 0,
                CacheHitPercent: Js.Finite(telemetry?["cacheHitPercent"]),
                Tps: Js.Finite(telemetry?["tps"]),
                AverageTtftMs: Js.Finite(telemetry?["avgTtftMs"]),
                TurnCount: (int)(Js.Finite(telemetry?["turnCount"]) ?? 0),
                CostUsd: Pricing.EstimateRequestsCost(parsed["requests"]?.AsArray().OfType<JsonObject>(), rates, pricingMode),
                UpdatedAt: updatedAtMs is { } updated ? DateTimeOffset.FromUnixTimeMilliseconds((long)updated) : null,
                AccountEmail: email));
        }
        return rows;
    }, ct);

    /// <summary>按当前口径取一份单价表副本（供"参考费用"页显示）。</summary>
    public JsonObject GetPricing()
    {
        JsonObject pricing = _pricing.Get();
        pricing["mode"] = _options.Settings.Get().PricingMode;
        return pricing;
    }

    /// <summary>
    /// 一条单价在指定日期实际生效的价格（供"参考费用"页显示）：standard 始终用正式价，promo 在优惠截止前用优惠价。
    /// 费用估算用的也是这条规则，页面上看到的价格与算出来的参考费用因此始终一致。date 形如 2026-12-01。
    /// </summary>
    public static JsonObject? EffectiveRate(JsonObject? rate, string pricingMode, string? date = null) =>
        Pricing.ActiveRate(rate, pricingMode == "standard" ? "standard" : "promo", date);

    /// <summary>当前生效的脚本版本（有外部热覆盖时取覆盖脚本的版本，否则为内置版本）。</summary>
    public string EffectiveScriptVersion => InjectionBundle.GetOverrideInfo(_options.ScriptOverrideDirectory).EffectiveVersion;

    /// <summary>查询外部热覆盖脚本目录的状态。</summary>
    public ScriptOverrideInfo GetScriptOverrideInfo() => InjectionBundle.GetOverrideInfo(_options.ScriptOverrideDirectory);

    /// <summary>从上游 GitHub Release 一键拉取最新脚本写入热覆盖目录（免重新编译生效）。</summary>
    public Task<ScriptSyncResult> SyncUpstreamScriptsAsync(string? tag = null, CancellationToken ct = default) =>
        _syncer.SyncAsync(_options.ScriptOverrideDirectory ?? Path.Combine(_options.DataDirectory, "scripts-override"), tag, ct);

    /// <summary>清空外部热覆盖脚本，回退到软件内置脚本。</summary>
    public int ClearScriptOverrides() =>
        UpstreamScriptSyncer.ClearOverrides(_options.ScriptOverrideDirectory ?? Path.Combine(_options.DataDirectory, "scripts-override"));

    /// <summary>按时间范围与账号邮箱汇总本机全部会话的用量与参考费用（供「参考费用」页看板展示）。</summary>
    public async Task<UsageSummaryResult> GetUsageSummaryAsync(string range = "all", string? accountEmail = null, bool force = false, CancellationToken ct = default) =>
        (await GetDashboardAnalyticsAsync(range, accountEmail, force, ct).ConfigureAwait(false)).Summary;

    /// <summary>
    /// 读取完整的本地用量看板数据包（概览汇总 + 模型健康/用量分布 + 最近请求事件 + 最近错误事件），
    /// 供主程序「参考费用 / 用量看板」直接展示，替代原先注入在 Antigravity 内的重型 Powertools 弹层。
    /// </summary>
    public Task<DashboardAnalyticsResult> GetDashboardAnalyticsAsync(string range = "all", string? accountEmail = null, bool force = false, CancellationToken ct = default) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        JsonObject data = _dashboard.Build(_options.AntigravityDataDirectory, force);
        JsonArray? rates = _pricing.Get()["rates"] as JsonArray;
        string pricingMode = _options.Settings.Get().PricingMode;
        string normalizedAccount = (accountEmail ?? "").Trim().ToLowerInvariant();

        double nowMs = Now;
        int retentionDays = Math.Clamp(_options.RetentionDays?.Invoke() ?? 30, 1, 365);
        double retentionCutoffMs = nowMs - retentionDays * 86_400_000.0;
        double rangeCutoffMs = range switch
        {
            "today" => new DateTimeOffset(DateTimeOffset.FromUnixTimeMilliseconds((long)nowMs).ToLocalTime().Date).ToUnixTimeMilliseconds(),
            "7d" => nowMs - 7.0 * 24 * 60 * 60 * 1000,
            "30d" => nowMs - 30.0 * 24 * 60 * 60 * 1000,
            _ => retentionCutoffMs,
        };
        double cutoffMs = Math.Max(rangeCutoffMs, retentionCutoffMs);

        int totalRequests = 0;
        int pricedRequests = 0;
        int errorCount = 0;
        double totalTokens = 0;
        double outputTokens = 0;
        double inputTokens = 0;
        double cacheReadTokens = 0;
        double totalCostUsd = 0;

        var byModel = new Dictionary<string, (int Req, int Err, double Tok, double OutTok, double Cost)>(StringComparer.OrdinalIgnoreCase);
        var requestRows = new List<RequestEventRow>();
        var errorRows = new List<ErrorEventRow>();

        foreach (var req in data["requests"]!.AsArray().OfType<JsonObject>())
        {
            double ts = Js.Finite(req["timestampMs"]) ?? 0;
            if (cutoffMs > 0 && ts < cutoffMs) continue;
            string reqEmail = ts > 0 ? _quota.EmailAt(ts) : "";
            if (normalizedAccount.Length > 0 && !string.Equals(reqEmail, normalizedAccount, StringComparison.OrdinalIgnoreCase)) continue;

            totalRequests++;
            double inp = Js.Number(req["inputTokens"]);
            double cr = Js.Number(req["cacheReadTokens"]);
            double outp = Js.Number(req["outputTokens"]);
            double reqTok = inp + cr + outp;
            inputTokens += inp;
            cacheReadTokens += cr;
            outputTokens += outp;
            totalTokens += reqTok;

            string err = Js.Text(req["error"]) ?? "";
            bool isErr = err.Length > 0;
            if (isErr) errorCount++;

            double? cost = Pricing.EstimateCost(req, rates, pricingMode);
            if (cost is { } usd)
            {
                pricedRequests++;
                totalCostUsd += usd;
            }

            string modelName = Js.Text(req["model"]) ?? "unknown";
            if (string.IsNullOrWhiteSpace(modelName)) modelName = "unknown";
            byModel.TryGetValue(modelName, out var agg);
            byModel[modelName] = (agg.Req + 1, agg.Err + (isErr ? 1 : 0), agg.Tok + reqTok, agg.OutTok + outp, agg.Cost + (cost ?? 0));

            DateTimeOffset? at = ts > 0 && double.IsFinite(ts) && ts < 253402300799999
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(ts))
                : null;

            if (requestRows.Count < 50)
            {
                requestRows.Add(new RequestEventRow(
                    Model: modelName,
                    InputTokens: inp,
                    CacheReadTokens: cr,
                    OutputTokens: outp,
                    CacheHitPercent: Js.Finite(req["cacheHitPercent"]),
                    Tps: Js.Finite(req["tps"]),
                    TtftMs: Js.Finite(req["ttftMs"]),
                    CostUsd: cost,
                    Status: Js.Text(req["status"]) ?? (isErr ? "error" : "success"),
                    Error: err,
                    Timestamp: at,
                    AccountEmail: reqEmail));
            }
        }

        foreach (var errObj in data["errors"]!.AsArray().OfType<JsonObject>())
        {
            if (errorRows.Count >= 50) break;
            double ts = Js.Finite(errObj["timestampMs"]) ?? 0;
            if (cutoffMs > 0 && ts < cutoffMs) continue;
            string errEmail = ts > 0 ? _quota.EmailAt(ts) : "";
            if (normalizedAccount.Length > 0 && !string.Equals(errEmail, normalizedAccount, StringComparison.OrdinalIgnoreCase)) continue;
            string message = Js.Text(errObj["error"]) ?? "";
            if (string.IsNullOrWhiteSpace(message)) continue;
            DateTimeOffset? at = ts > 0 && double.IsFinite(ts) && ts < 253402300799999
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(ts))
                : null;
            errorRows.Add(new ErrorEventRow(
                Model: Js.Text(errObj["model"]) ?? "unknown",
                Error: message,
                Timestamp: at,
                AccountEmail: errEmail));
        }

        var models = byModel
            .OrderByDescending(kv => kv.Value.Tok)
            .ThenByDescending(kv => kv.Value.Req)
            .Take(8)
            .Select(kv =>
            {
                int ok = Math.Max(0, kv.Value.Req - kv.Value.Err);
                double rate = kv.Value.Req > 0 ? ok * 100.0 / kv.Value.Req : 100.0;
                double share = totalTokens > 0 ? kv.Value.Tok * 100.0 / totalTokens : 0;
                return new ModelBreakdownRow(kv.Key, kv.Value.Req, ok, kv.Value.Err, rate, kv.Value.Tok, kv.Value.OutTok, share, kv.Value.Cost);
            })
            .ToList();

        double? cacheHit = inputTokens + cacheReadTokens > 0
            ? cacheReadTokens / (inputTokens + cacheReadTokens) * 100.0
            : null;
        int successCount = Math.Max(0, totalRequests - errorCount);
        double? avgCost = pricedRequests > 0 ? totalCostUsd / pricedRequests : null;

        var summary = new UsageSummaryResult(
            TotalRequests: totalRequests,
            PricedRequests: pricedRequests,
            ErrorCount: errorCount,
            TotalTokens: totalTokens,
            OutputTokens: outputTokens,
            CacheHitPercent: cacheHit,
            TotalCostUsd: totalCostUsd,
            AccountEmails: _quota.Accounts());

        return new DashboardAnalyticsResult(summary, successCount, inputTokens, cacheReadTokens, avgCost, models, requestRows, errorRows);
    }, ct);

    /// <summary>
    /// 按指定账号的配额桶（5 小时限额 / 7 天限额）结合本机会话请求库，生成「上个窗口用量 · 当前窗口已用 · 当前窗口预测」卡片数据。
    /// 纯只读聚合，不改动账号时间线或历史样本。
    /// </summary>
    public Task<IReadOnlyList<QuotaWindowCardData>> GetAccountQuotaWindowsAsync(
        string? accountEmail,
        IReadOnlyList<QuotaWindowBucketInput> buckets,
        bool isCurrentActiveAccount = false,
        bool force = false,
        CancellationToken ct = default) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (buckets is null || buckets.Count == 0)
            return (IReadOnlyList<QuotaWindowCardData>)Array.Empty<QuotaWindowCardData>();

        JsonObject data = _dashboard.Build(_options.AntigravityDataDirectory, force);
        JsonArray? rates = _pricing.Get()["rates"] as JsonArray;
        string pricingMode = _options.Settings.Get().PricingMode;
        int knownCount = _options.KnownAccountCount();

        return QuotaWindowAnalytics.BuildCards(
            accountEmail,
            isCurrentActiveAccount,
            knownCount,
            buckets,
            data["requests"] as JsonArray,
            rates,
            pricingMode,
            _quota,
            Now);
    }, ct);

    /// <summary>手动检查上游是否发布了新版本（供本软件的增强页使用）；网络失败时抛异常。</summary>
    public Task<JsonObject> CheckUpstreamAsync(CancellationToken ct = default) => _updates.CheckAsync(EffectiveScriptVersion, ct);

    /// <summary>从官方价目页更新单价表（供本软件的"参考费用"页使用）；页面取不到或格式变了时抛异常。</summary>
    public Task<JsonObject> RefreshPricingAsync(CancellationToken ct = default) => _pricing.RefreshAsync(ct);

    private static readonly HttpClient DefaultClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static Task<HttpResponseMessage> DefaultSend(HttpRequestMessage request, CancellationToken ct) =>
        DefaultClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

    public async Task<JsonObject?> HandleAsync(JsonElement request, CancellationToken ct)
    {
        string method = Text(request, "method");
        switch (method)
        {
            case "state": return await StateAsync(request, ct).ConfigureAwait(false);
            case "subagents.stats": return await SubagentStatsAsync(request, ct).ConfigureAwait(false);
            case "settings.get": return SettingsJson(_options.Settings.Get());
            case "settings.set": return ApplySettingsPatch(request);
            case "dashboard": return Dashboard(request);
            case "sessions.search": return Search(request);
            case "update.check": return _updates.RecordResult(await _updates.CheckAsync(EffectiveScriptVersion, ct).ConfigureAwait(false), EffectiveScriptVersion, Text(request, "clientVersion"));
            case "update.autoCheck": return await _updates.AutoCheckAsync(EffectiveScriptVersion, Text(request, "clientVersion"), Flag(request, "force"), _options.Settings.Get().AutoCheckUpdates, ct).ConfigureAwait(false);
            case "update.dismiss": return _updates.Dismiss(Text(request, "version"), EffectiveScriptVersion);
            case "update.install": throw new InvalidOperationException("增强脚本内嵌在本软件里，请更新 Antigravity Account Manager，无法在 Antigravity 内自动安装");
            case "update.status": return new JsonObject { ["status"] = "idle" };
            case "pricing.refresh": return await _pricing.RefreshAsync(ct).ConfigureAwait(false);
            case "quota.observe": return ObserveQuota(request);
            case "proxy.status": return ProxyStatus(_options.Settings.Get());
            case "proxy.test": return await ProxyTestAsync(request, ct).ConfigureAwait(false);
            case "proxy.relaunch": throw new InvalidOperationException("Antigravity 的进程代理请在 Antigravity Account Manager 的「进程代理」页管理");
            case "file.open": return await RequireFileMenu(() => LocalFiles.OpenAsync(Text(request, "uri"), "open", ct)).ConfigureAwait(false);
            case "file.reveal": return await RequireFileMenu(() => LocalFiles.OpenAsync(Text(request, "uri"), "reveal", ct)).ConfigureAwait(false);
            case "file.copy": return await RequireFileMenu(() => LocalFiles.CopyAsync(Text(request, "uri"), ct)).ConfigureAwait(false);
            case "file.path": return await RequireFileMenu(async () => new JsonObject
            {
                ["ok"] = true,
                ["path"] = await LocalFiles.ResolveVerifiedLocalFilePathAsync(Text(request, "uri"), ct).ConfigureAwait(false),
            }).ConfigureAwait(false);
            case "file.attach": return await RequireFileMenu(() => LocalFiles.ReadForAttachAsync(Text(request, "uri"), ct)).ConfigureAwait(false);
            case "file.openWithList": return RequireFileMenuSync();
            case "file.openWith": return await RequireFileMenu(() => _files.OpenWithAsync(Text(request, "uri"), Text(request, "appId"), Number(request, "line"), Number(request, "column"), ct)).ConfigureAwait(false);
            default:
                // 脚本自带一套"备份/恢复凭据再重启客户端"的切号；本软件有自己的切号，脚本这套一律不接
                if (method.StartsWith("accounts.", StringComparison.Ordinal))
                    throw new InvalidOperationException("插件自带的切号已停用，请使用 Antigravity Account Manager 切换账号");
                return null;
        }
    }

    private async Task<JsonObject> RequireFileMenu(Func<Task<JsonObject>> action)
    {
        if (!_options.Settings.Get().FileContextMenu) throw new InvalidOperationException("文件右键菜单已关闭");
        return await action().ConfigureAwait(false);
    }

    private JsonObject RequireFileMenuSync()
    {
        if (!_options.Settings.Get().FileContextMenu) throw new InvalidOperationException("文件右键菜单已关闭");
        var apps = new JsonArray(_files.DiscoverOpenWithApps().Select(app => (JsonNode)new JsonObject
        {
            ["id"] = app.Id,
            ["label"] = app.Label,
            ["kind"] = app.Kind,
            ["icon"] = app.Icon,
        }).ToArray());
        return new JsonObject { ["ok"] = true, ["apps"] = apps };
    }

    private async Task<JsonObject> StateAsync(JsonElement request, CancellationToken ct)
    {
        EnhancementSettings currentSettings = _options.Settings.Get();
        string pricingMode = currentSettings.PricingMode.Length > 0 ? currentSettings.PricingMode : "standard";
        JsonObject parsed = _sessions.Parse(Text(request, "conversationId"), includeSessions: false, strict: true, execution: Property(request, "execution"), _options.AntigravityDataDirectory);
        parsed["costUsd"] = Js.Num(Pricing.EstimateRequestsCost(parsed["requests"]!.AsArray().OfType<JsonObject>(), _pricing.Get()["rates"] as JsonArray, pricingMode));
        parsed["settings"] = SettingsJson(currentSettings);
        LastState = parsed;
        await Task.CompletedTask;
        return parsed;
    }

    private async Task<JsonObject> SubagentStatsAsync(JsonElement request, CancellationToken ct)
    {
        var requested = Property(request, "conversationIds") is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString() ?? "").Where(id => ValidConversationId.IsMatch(id))
            : Enumerable.Empty<string>();
        List<string> ids = requested.Distinct(StringComparer.Ordinal).Take(64).ToList();
        JsonArray? rates = _pricing.Get()["rates"] as JsonArray;
        EnhancementSettings settings = _options.Settings.Get();
        string pricingMode = settings.PricingMode.Length > 0 ? settings.PricingMode : "standard";
        var items = new JsonObject();
        foreach (string id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                JsonObject parsed = _sessions.Parse(id, includeSessions: false, strict: true, execution: null, _options.AntigravityDataDirectory);
                JsonObject? summary = Subagents.SummarizeSession(parsed, rates, pricingMode);
                JsonObject? telemetry = summary?["telemetry"] as JsonObject;
                if (summary is null) continue;
                bool hasActivity = (telemetry is not null && ((Js.Finite(telemetry["stepCount"]) ?? 0) > 0 || (Js.Finite(telemetry["requestCount"]) ?? 0) > 0))
                    || (Js.Finite(summary["contextWindow"]?["usedTokens"]) ?? 0) > 0;
                if (hasActivity) items[id] = summary;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                // 读不了的或尚未初始化的子智能体，跳过
            }
        }
        await Task.CompletedTask;
        return new JsonObject { ["items"] = items };
    }

    private JsonObject Dashboard(JsonElement request)
    {
        string activeEmail = Text(request, "accountKey").Trim().ToLowerInvariant();
        if (activeEmail.Length > 0) _quota.RecordAccount(activeEmail, null, _options.KnownAccountCount());
        bool force = Flag(request, "force");
        JsonObject data = _dashboard.Build(_options.AntigravityDataDirectory, force);
        JsonObject prices = _pricing.Get();
        EnhancementSettings settings = _options.Settings.Get();
        string pricingMode = settings.PricingMode.Length > 0 ? settings.PricingMode : "standard";
        JsonArray? rates = prices["rates"] as JsonArray;

        JsonObject Annotate(JsonObject item)
        {
            var annotated = (JsonObject)item.DeepClone();
            annotated["accountEmail"] = _quota.EmailAt(Js.Finite(item["timestampMs"]));
            return annotated;
        }

        var reply = (JsonObject)data.DeepClone();
        var annotatedRequests = new JsonArray();
        foreach (var requestEvent in data["requests"]!.AsArray().OfType<JsonObject>())
        {
            JsonObject annotated = Annotate(requestEvent);
            annotated["costUsd"] = Js.Num(Pricing.EstimateCost(requestEvent, rates, pricingMode));
            annotatedRequests.Add(annotated);
        }
        reply["requests"] = annotatedRequests;
        var annotatedErrors = new JsonArray();
        foreach (var errorEvent in data["errors"]!.AsArray().OfType<JsonObject>()) annotatedErrors.Add(Annotate(errorEvent));
        reply["errors"] = annotatedErrors;
        reply["isRemoteSsh"] = false;
        var pricing = (JsonObject)prices.DeepClone();
        pricing["mode"] = pricingMode;
        reply["pricing"] = pricing;
        reply["quotaSamples"] = _quota.Samples(activeEmail);
        reply["accountEmails"] = new JsonArray(_quota.Accounts().Select(email => (JsonNode)JsonValue.Create(email)).ToArray());
        reply["activeAccountEmail"] = activeEmail;
        return reply;
    }

    private JsonObject ObserveQuota(JsonElement request)
    {
        JsonArray? groups = Property(request, "groups") is { ValueKind: JsonValueKind.Array } groupsElement
            ? JsonSerializer.SerializeToNode(groupsElement, Js.Json) as JsonArray
            : null;
        if (groups is null || groups.Count > 10) throw new InvalidOperationException("额度数据无效");
        JsonObject dashboard = _dashboard.Build(_options.AntigravityDataDirectory, Flag(request, "force"));
        EnhancementSettings settings = _options.Settings.Get();
        string pricingMode = settings.PricingMode.Length > 0 ? settings.PricingMode : "standard";
        JsonObject reply = _quota.Observe(
            groups,
            dashboard["requests"] as JsonArray,
            _pricing.Get()["rates"] as JsonArray,
            Now,
            Text(request, "accountKey"),
            _options.KnownAccountCount(),
            pricingMode);
        QuotaObserved?.Invoke(Text(request, "accountKey").Trim().ToLowerInvariant());
        return reply;
    }

    /// <summary>页面报告了一次额度快照，本机的满额估算已更新（参数是账号邮箱，可能为空串）。</summary>
    public event Action<string>? QuotaObserved;

    private JsonObject Search(JsonElement request)
    {
        if (!_options.Settings.Get().SessionSearch) throw new InvalidOperationException("会话全文搜索功能已关闭");
        return TranscriptSearch.Search(Text(request, "query"), new TranscriptSearchOptions
        {
            AppDataDir = _options.AntigravityDataDirectory,
            Scope = Text(request, "scope"),
            ConversationIds = Property(request, "conversationIds") is { ValueKind: JsonValueKind.Array } ids
                ? ids.EnumerateArray().Select(node => node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "").ToList()
                : null,
            ExcludeIds = Property(request, "excludeIds") is { ValueKind: JsonValueKind.Array } excluded
                ? excluded.EnumerateArray().Select(node => node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "").ToList()
                : null,
            MaxResults = Number(request, "maxResults") is { } max && double.IsFinite(max) && Math.Truncate(max) == max ? (int)max : null,
        });
    }

    private async Task<JsonObject> ProxyTestAsync(JsonElement request, CancellationToken ct)
    {
        string targetUrl = request.TryGetProperty("proxyUrl", out var proxyUrl) && proxyUrl.ValueKind == JsonValueKind.String
            ? proxyUrl.GetString() ?? ""
            : _options.Settings.Get().ProxyUrl;
        string? normalized = ProxyUrls.NormalizeProxyUrl(targetUrl);
        ProxyProbeResult probed = await ProxyProbe.ProbeConnectivityAsync(targetUrl, ct: ct).ConfigureAwait(false);
        return probed.ToReply(normalized is null ? "" : ProxyUrls.MaskProxyUrl(normalized));
    }

    /// <summary>
    /// 页面里"代理设置"区块的状态。进程代理由本软件的驱动接管，不靠这里的开关，
    /// 所以始终关闭"重启以生效"的入口（canRelaunch=false，页面不会弹横幅）；打开页面里的开关只会显示"未生效"。
    /// </summary>
    private static JsonObject ProxyStatus(EnhancementSettings settings)
    {
        string? url = ProxyUrls.NormalizeProxyUrl(settings.ProxyUrl);
        string configuredUrl = url is null ? "" : url;
        bool enabled = settings.ProxyEnabled && configuredUrl.Length > 0;
        return new JsonObject
        {
            ["configured"] = enabled,
            ["configuredUrl"] = configuredUrl,
            ["configuredDisplayUrl"] = ProxyUrls.MaskProxyUrl(configuredUrl),
            ["configuredBypass"] = ProxyUrls.NormalizeProxyBypass(settings.ProxyBypass) ?? ProxyUrls.DefaultBypass,
            ["configuredForceHttp1"] = settings.ProxyForceHttp1,
            ["active"] = false,
            ["activeUrl"] = "",
            ["activeDisplayUrl"] = "",
            ["activeForceHttp1"] = false,
            ["managedByPowertools"] = false,
            ["mismatch"] = enabled,
            ["reason"] = enabled ? "not-applied" : "disabled",
            ["canRelaunch"] = false,
            ["relaunching"] = false,
        };
    }

    private JsonObject ApplySettingsPatch(JsonElement request)
    {
        JsonElement patch = Property(request, "settings").GetValueOrDefault();
        // 页面设置里有一个"多账号切换"开关。本软件的切号是唯一入口，不允许从页面打开脚本自带的那套
        if (patch.ValueKind == JsonValueKind.Object
            && patch.TryGetProperty("multiAccount", out var multiAccount)
            && multiAccount.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException("插件自带的切号已停用，请使用 Antigravity Account Manager 切换账号");
        }

        EnhancementSettings? next = _options.Settings.SetPatch(patch, out string? error);
        if (next is null) throw new InvalidOperationException(error ?? "设置选项无效");
        SettingsChangedFromPage?.Invoke(next);
        return SettingsJson(next);
    }

    /// <summary>回给页面的设置。脚本自带切号的两个开关固定为关闭，即使存储文件里写着打开。</summary>
    private static JsonObject SettingsJson(EnhancementSettings settings)
    {
        var json = (JsonObject)JsonNode.Parse(settings.ToJson())!.AsObject().DeepClone();
        json["multiAccount"] = false;
        json["autoSwitchAccount"] = false;
        return json;
    }

    private double Now => _options.Now?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string Text(JsonElement request, string name) =>
        request.ValueKind == JsonValueKind.Object && request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static JsonElement? Property(JsonElement request, string name) =>
        request.ValueKind == JsonValueKind.Object && request.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static bool Flag(JsonElement request, string name) =>
        request.ValueKind == JsonValueKind.Object && request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static double? Number(JsonElement request, string name) => Js.Finite(Property(request, name));
}
