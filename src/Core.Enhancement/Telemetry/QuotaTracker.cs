using System.Text.Json.Nodes;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 额度容量估算（移植上游 quota.mjs）。
/// 每次拿到额度快照（剩余比例）时记一个检查点，再用本地会话库里这段时间内实际发生的请求算出"已经花掉了多少"，
/// 两者相除得到"整个额度周期大约值多少美元 / 多少 token"。这是本地观测得出的估算，不是服务端的精确容量。
/// 检查点存 quota-samples.json，"某个时间点用的是哪个账号"存 account-timeline.json。
/// </summary>
public sealed class QuotaTracker
{
    private const double FiveHoursMs = 5 * 60 * 60 * 1000;
    private const double SevenDaysMs = 7 * 24 * 60 * 60 * 1000;
    private const double OneDayMs = 24 * 60 * 60 * 1000;
    private const int DefaultRetentionDays = 30;
    private const int MaxTimelineEntries = 256;
    private const string DefaultPricingMode = "promo";
    private static readonly System.Text.Json.JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _directory;
    private readonly Func<double> _now;
    private readonly Func<int> _retentionDays;
    private readonly object _gate = new();
    private readonly Dictionary<string, (double AtMs, JsonArray Estimates)> _latest = new(StringComparer.Ordinal);
    private List<JsonObject> _history = new();
    private List<(string Email, double SinceMs)> _timeline = new();

    public QuotaTracker(string directory, Func<double> now, Func<int>? retentionDays = null)
    {
        _directory = directory;
        _now = now;
        _retentionDays = retentionDays ?? (() => DefaultRetentionDays);
        lock (_gate)
        {
            foreach (var entry in ReadArray(HistoryPath))
            {
                if (entry is JsonObject sample && Js.Text(sample["id"]) is not null && Js.Finite(sample["resetTimeMs"]) is not null)
                    _history.Add(sample);
            }

            var timeline = new List<(string Email, double SinceMs)>();
            foreach (var entry in ReadArray(TimelinePath))
            {
                string email = NormalizeEmail(entry?["email"]);
                double? sinceMs = entry is not null ? Js.Finite(entry["sinceMs"]) : null;
                if (email.Length > 0 && sinceMs is { } since && since >= 0) timeline.Add((email, since));
            }
            foreach (var entry in timeline.OrderBy(entry => entry.SinceMs))
            {
                if (_timeline.Count == 0 || _timeline[^1].Email != entry.Email) _timeline.Add(entry);
            }
            if (_timeline.Count > MaxTimelineEntries) _timeline = _timeline.TakeLast(MaxTimelineEntries).ToList();

            BackfillHistoricalTimeline();
        }
    }

    private double Now() => _now();

    private string HistoryPath => Path.Combine(_directory, "quota-samples.json");
    private string TimelinePath => Path.Combine(_directory, "account-timeline.json");

    /// <summary>把文件里的 JSON 数组读成互不相连的节点列表；文件不存在或格式不对时为空。</summary>
    private static List<JsonNode?> ReadArray(string path)
    {
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonArray array
                ? array.Select(node => node?.DeepClone()).ToList()
                : new List<JsonNode?>();
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return new List<JsonNode?>();
        }
    }

    private static string NormalizeEmail(JsonNode? value) =>
        value is JsonValue text && text.TryGetValue(out string? raw) && Js.Trim(raw).Length > 0 ? Js.Trim(raw).ToLowerInvariant() : "";

    private void SaveTimeline()
    {
        Directory.CreateDirectory(_directory);
        var entries = new JsonArray(_timeline.Select(entry => (JsonNode)new JsonObject { ["email"] = entry.Email, ["sinceMs"] = Js.Num(entry.SinceMs) }).ToArray());
        File.WriteAllText(TimelinePath, entries.ToJsonString(Indented));
    }

    private static List<(string Email, double SinceMs)> CollapseTimeline(IEnumerable<(string Email, double? SinceMs)> entries)
    {
        var collapsed = new List<(string Email, double SinceMs)>();
        foreach (var entry in entries)
        {
            if (entry.Email.Length == 0 || entry.SinceMs is not { } since || since < 0) continue;
            if (collapsed.Count == 0 || collapsed[^1].Email != entry.Email) collapsed.Add((entry.Email, since));
        }
        return collapsed.TakeLast(MaxTimelineEntries).ToList();
    }

    /// <summary>从已有的额度样本（以及同目录下的 accounts.json，如果有）反推更早的账号使用时间线。</summary>
    private void BackfillHistoricalTimeline()
    {
        if (_timeline.Count > 0 && _timeline[0].SinceMs == 0) return;
        var observations = new List<(string Email, double AtMs)>();
        foreach (var entry in _history)
        {
            string? id = Js.Text(entry["id"]);
            if (id is null || !id.Contains("::", StringComparison.Ordinal)) continue;
            string email = NormalizeEmail(id[..id.IndexOf("::", StringComparison.Ordinal)]);
            double? atMs = Js.Finite(entry["lastAt"]);
            if (email.Length > 0 && atMs is { } at && at > 0) observations.Add((email, at));
        }

        int savedAccountCount = 0;
        var accounts = Js.ParseObjectOrNull(File.Exists(Path.Combine(_directory, "accounts.json")) ? File.ReadAllText(Path.Combine(_directory, "accounts.json")) : null);
        if (accounts?["accounts"] is JsonArray savedAccounts)
        {
            var real = new List<JsonObject>();
            foreach (var account in savedAccounts.OfType<JsonObject>())
            {
                if (Js.Text(account["source"]) == "preview" || (Js.Text(account["id"]) ?? "").StartsWith("preview-", StringComparison.Ordinal) || NormalizeEmail(account["email"]).Length == 0) continue;
                real.Add(account);
            }
            savedAccountCount = real.Count;
            foreach (var account in real)
            {
                foreach (string name in new[] { "lastUsedAtMs", "syncedAtMs" })
                {
                    if (Js.Finite(account[name]) is { } at && at > 0) observations.Add((NormalizeEmail(account["email"]), at));
                }
            }
        }

        if (observations.Count == 0) return;
        var distinctEmails = observations.Select(observation => observation.Email).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in _timeline) distinctEmails.Add(entry.Email);
        if (distinctEmails.Count <= 1 && savedAccountCount <= 1) return;

        double cutoff = _timeline.Count > 0 ? _timeline[0].SinceMs : double.PositiveInfinity;
        var earlier = observations.Where(observation => observation.AtMs < cutoff).OrderBy(observation => observation.AtMs).ToList();
        if (earlier.Count == 0) return;

        var merged = CollapseTimeline(earlier.Select(observation => (observation.Email, (double?)observation.AtMs))
            .Concat(_timeline.Select(entry => (entry.Email, (double?)entry.SinceMs))));
        bool changed = merged.Count > 0 && (merged.Count != _timeline.Count
            || merged[0].SinceMs != (_timeline.Count > 0 ? _timeline[0].SinceMs : double.NaN)
            || merged[0].Email != (_timeline.Count > 0 ? _timeline[0].Email : ""));
        if (changed)
        {
            _timeline = merged;
            SaveTimeline();
        }
    }

    /// <summary>记下"从这个时间点起用的是哪个账号"，返回当前时间线的副本。</summary>
    public List<(string Email, double SinceMs)> RecordAccount(string? email, double? nowMs = null, int knownAccountCount = 0)
    {
        lock (_gate)
        {
            string normalized = NormalizeEmail(email);
            if (normalized.Length == 0) return new List<(string, double)>(_timeline);
            double timestamp = nowMs is { } value && double.IsFinite(value) ? value : Now();
            if (_timeline.Count == 0)
            {
                _timeline.Add((normalized, knownAccountCount > 1 ? timestamp : 0));
                SaveTimeline();
                return new List<(string, double)>(_timeline);
            }
            if (_timeline[^1].Email == normalized) return new List<(string, double)>(_timeline);
            double sinceMs = timestamp > _timeline[^1].SinceMs ? timestamp : _timeline[^1].SinceMs + 1;
            _timeline.Add((normalized, sinceMs));
            if (_timeline.Count > MaxTimelineEntries) _timeline = _timeline.TakeLast(MaxTimelineEntries).ToList();
            SaveTimeline();
            return new List<(string, double)>(_timeline);
        }
    }

    /// <summary>某个时间点用的是哪个账号；早于所有记录时为空串。</summary>
    public string EmailAt(double? timestampMs)
    {
        lock (_gate)
        {
            if (timestampMs is not { } timestamp || !double.IsFinite(timestamp) || _timeline.Count == 0) return "";
            for (int index = _timeline.Count - 1; index >= 0; index--)
            {
                if (timestamp >= _timeline[index].SinceMs) return _timeline[index].Email;
            }
            return "";
        }
    }

    /// <summary>账号使用时间线的副本：[{email, sinceMs}]，按时间先后排列。</summary>
    public JsonArray TimelineJson()
    {
        lock (_gate)
        {
            return new JsonArray(_timeline.Select(entry => (JsonNode)new JsonObject { ["email"] = entry.Email, ["sinceMs"] = Js.Num(entry.SinceMs) }).ToArray());
        }
    }

    /// <summary>时间线里出现过的账号，最近的在前。</summary>
    public List<string> Accounts()
    {
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var output = new List<string>();
            for (int index = _timeline.Count - 1; index >= 0; index--)
            {
                if (_timeline[index].Email.Length > 0 && seen.Add(_timeline[index].Email)) output.Add(_timeline[index].Email);
            }
            return output;
        }
    }

    /// <summary>按保留天数清理超过保留期的额度样本与历史账号时间线（保留最新一条早于截断线的基线记录，避免当前账号归属丢失）。</summary>
    public int Prune(int retentionDays, double? nowMs = null)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? DefaultRetentionDays : retentionDays, 1, 365);
        lock (_gate)
        {
            double now = nowMs ?? Now();
            double cutoff = now - clamped * OneDayMs;
            int removedHistory = _history.RemoveAll(sample =>
            {
                double at = Js.Finite(sample["lastAt"]) ?? Js.Finite(sample["resetTimeMs"]) ?? double.NaN;
                return double.IsFinite(at) && at < cutoff;
            });

            int removedTimeline = 0;
            if (_timeline.Count > 1)
            {
                int firstInWindow = _timeline.FindIndex(entry => entry.SinceMs >= cutoff);
                int keepFrom = firstInWindow < 0 ? _timeline.Count - 1 : Math.Max(0, firstInWindow - 1);
                if (keepFrom > 0)
                {
                    removedTimeline = keepFrom;
                    _timeline = _timeline.Skip(keepFrom).ToList();
                }
            }

            if (removedHistory > 0)
            {
                Directory.CreateDirectory(_directory);
                File.WriteAllText(HistoryPath, new JsonArray(_history.Select(sample => (JsonNode?)sample.DeepClone()).ToArray()).ToJsonString(Indented));
            }
            if (removedTimeline > 0) SaveTimeline();
            return removedHistory + removedTimeline;
        }
    }

    private double RetentionWindowMs() => Math.Clamp(_retentionDays(), 1, 365) * OneDayMs;

    /// <summary>某个账号最近一次估算的结果（供本软件界面显示）。</summary>
    public JsonArray? LatestEstimates(string? accountKey)
    {
        lock (_gate)
        {
            return _latest.TryGetValue(NormalizeEmail(accountKey is not null ? JsonValue.Create(accountKey) : null), out var latest) ? (JsonArray)latest.Estimates.DeepClone() : null;
        }
    }

    /// <summary>
    /// 记录一次额度快照并更新估算（移植 observe）。groups 是页面发来的额度分组，
    /// requests 是本地所有会话的请求事件，nowMs / accountKey 决定归属哪个账号与哪个计费周期。
    /// </summary>
    public JsonObject Observe(JsonArray? groups, JsonArray? requests, JsonArray? rates, double nowMs, string? accountKey, int knownAccountCount = 0, string? pricingMode = null)
    {
        lock (_gate)
        {
            if (groups is null || groups.Count > 10) throw new InvalidOperationException("额度数据无效");
            string scope = NormalizeEmail(accountKey is not null ? JsonValue.Create(accountKey) : null);
            if (scope.Length > 0) RecordAccount(scope, nowMs, knownAccountCount);
            int distinctEmails = _timeline.Select(entry => entry.Email).Distinct(StringComparer.Ordinal).Count();
            bool hasExplicitEmails = requests is not null && requests.Any(request => NormalizeEmail(request?["accountEmail"]).Length > 0);
            bool isolateByAccount = scope.Length > 0 && (distinctEmails > 1 || hasExplicitEmails || (_timeline.Count > 0 && _timeline[0].SinceMs > 0));
            string mode = pricingMode == "standard" ? "standard" : DefaultPricingMode;

            var result = new JsonArray();
            foreach (var groupNode in groups)
            {
                if (groupNode?["buckets"] is not JsonArray buckets) continue;
                foreach (var bucketNode in buckets)
                {
                    JsonObject? bucket = bucketNode as JsonObject;
                    double? fractionValue = bucket is not null ? FiniteNumber(bucket["remainingFraction"]) : null;
                    string? bucketId = bucket is not null ? Js.Text(bucket["bucketId"]) : null;
                    if (fractionValue is not { } fraction || fraction < 0 || fraction > 1 || bucketId is null) continue;

                    string historyId = scope.Length > 0 ? scope + "::" + bucketId : bucketId;
                    double? resetTimeMs = bucket!["resetTimeMs"] is JsonValue ? Js.Finite(bucket["resetTimeMs"]) : double.NaN;
                    bool isWeekly = Js.Text(bucket["window"]) == "weekly" || bucketId.Contains("weekly", StringComparison.OrdinalIgnoreCase);
                    double windowMs = isWeekly ? SevenDaysMs : FiveHoursMs;
                    double cycleStartMs = resetTimeMs is { } reset && double.IsFinite(reset) ? reset - windowMs : nowMs - windowMs;

                    if (resetTimeMs is { } resetFinite && double.IsFinite(resetFinite) && fraction < 1)
                    {
                        JsonObject? previous = _history
                            .Where(sample => Js.Text(sample["id"]) == historyId && Js.Truthy(sample["active"])
                                && Js.Finite(sample["resetTimeMs"]) != resetFinite
                                && (Js.Finite(sample["resetTimeMs"]) ?? double.NaN) > cycleStartMs
                                && (Js.Finite(sample["resetTimeMs"]) ?? double.NaN) < resetFinite)
                            .OrderByDescending(sample => Js.Finite(sample["resetTimeMs"]) ?? double.NaN)
                            .FirstOrDefault();
                        if (previous is not null)
                        {
                            double boundary = Js.Finite(previous["lastAt"]) is { } lastAt ? Math.Min(Js.Finite(previous["resetTimeMs"]) ?? double.NaN, lastAt) : Js.Finite(previous["resetTimeMs"]) ?? double.NaN;
                            if (boundary > cycleStartMs) cycleStartMs = boundary;
                        }
                    }

                    double delta = 1 - fraction;
                    double? estimateUsd = null, estimateTokens = null;
                    double observedCost = 0, observedTokens = 0, count = 0;
                    if (delta > 0)
                    {
                        bool isGemini = bucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase);
                        foreach (var request in requests ?? new JsonArray())
                        {
                            if (request is not JsonObject requestEvent) continue;
                            string modelLabel = Js.Truthy(requestEvent["model"]) ? Js.String(requestEvent["model"]) : "";
                            bool isGeminiRequest = !(modelLabel.Contains("claude", StringComparison.OrdinalIgnoreCase) || modelLabel.Contains("gpt", StringComparison.OrdinalIgnoreCase))
                                && (modelLabel.Contains("gemini", StringComparison.OrdinalIgnoreCase) || modelLabel.Contains("orchestrator", StringComparison.OrdinalIgnoreCase));
                            if (isGeminiRequest != isGemini) continue;
                            double? timestampMs = Js.Finite(requestEvent["timestampMs"]);
                            double? billedAt = timestampMs is { } timestamp && double.IsFinite(timestamp)
                                ? timestamp + (Js.Finite(requestEvent["durationMs"]) is { } duration && duration > 0 ? duration : 0)
                                : null;
                            if (billedAt is not { } billed || billed <= cycleStartMs || billed > nowMs) continue;
                            if (isolateByAccount)
                            {
                                string requestEmail = NormalizeEmail(requestEvent["accountEmail"]);
                                if (requestEmail.Length == 0) requestEmail = EmailAt(billed);
                                if (requestEmail != scope) continue;
                            }
                            if (Pricing.EstimateCost(requestEvent, rates, mode) is not { } cost) continue;
                            observedCost += cost;
                            observedTokens += (Js.Finite(requestEvent["inputTokens"]) ?? 0) + (Js.Finite(requestEvent["cacheReadTokens"]) ?? 0) + (Js.Finite(requestEvent["outputTokens"]) ?? 0);
                            count++;
                        }
                    }

                    var activeCheckpoints = new List<JsonObject>();
                    if (resetTimeMs is { } resetKnown && double.IsFinite(resetKnown) && fraction < 1)
                    {
                        int currentIndex = _history.FindIndex(sample => Js.Text(sample["id"]) == historyId && Js.Finite(sample["resetTimeMs"]) == resetKnown);
                        JsonObject? existing = currentIndex >= 0 ? _history[currentIndex] : null;
                        var nextCheckpoints = new List<JsonObject>();
                        if (existing?["checkpoints"] is JsonArray savedCheckpoints)
                        {
                            foreach (var checkpointNode in savedCheckpoints.OfType<JsonObject>())
                            {
                                if (Js.Finite(checkpointNode["atMs"]) is null || Js.Finite(checkpointNode["fraction"]) is null
                                    || Js.Finite(checkpointNode["observedCost"]) is null || Js.Finite(checkpointNode["observedTokens"]) is null
                                    || Js.Finite(checkpointNode["observedRequests"]) is null) continue;
                                if ((Js.Text(checkpointNode["pricingMode"]) ?? DefaultPricingMode) != mode) continue;
                                nextCheckpoints.Add((JsonObject)checkpointNode.DeepClone());
                            }
                        }
                        JsonObject currentCheckpoint = new()
                        {
                            ["atMs"] = Js.Num(nowMs), ["fraction"] = Js.Num(fraction), ["observedCost"] = Js.Num(observedCost),
                            ["observedTokens"] = Js.Num(observedTokens), ["observedRequests"] = Js.Num(count), ["pricingMode"] = mode,
                        };
                        if (nextCheckpoints.Count == 0)
                        {
                            nextCheckpoints.Add(currentCheckpoint);
                        }
                        else
                        {
                            JsonObject lastCheckpoint = nextCheckpoints[^1];
                            if (Math.Abs((Js.Finite(lastCheckpoint["fraction"]) ?? 0) - fraction) >= 0.005
                                || (fraction < (Js.Finite(lastCheckpoint["fraction"]) ?? 0) && count > (Js.Finite(lastCheckpoint["observedRequests"]) ?? 0)))
                                nextCheckpoints.Add(currentCheckpoint);
                        }
                        activeCheckpoints = nextCheckpoints.TakeLast(16).ToList();
                        var record = new JsonObject
                        {
                            ["id"] = historyId, ["resetTimeMs"] = Js.Num(resetKnown), ["active"] = true, ["lastAt"] = Js.Num(nowMs),
                            ["checkpoints"] = new JsonArray(activeCheckpoints.Select(checkpoint => (JsonNode)checkpoint.DeepClone()).ToArray()),
                        };
                        if (currentIndex >= 0) _history[currentIndex] = record;
                        else _history.Add(record);
                    }

                    double effectiveObservedRequests = count, effectiveObservedCost = observedCost;
                    if (delta > 0)
                    {
                        var points = activeCheckpoints.Select(checkpoint => (JsonObject)checkpoint.DeepClone()).ToList();
                        JsonObject? lastPoint = points.Count > 0 ? points[^1] : null;
                        if (lastPoint is null || (Js.Finite(lastPoint["atMs"]) ?? 0) < nowMs || Js.Finite(lastPoint["fraction"]) != fraction || Js.Finite(lastPoint["observedRequests"]) != count)
                        {
                            points.Add(new JsonObject
                            {
                                ["atMs"] = Js.Num(nowMs), ["fraction"] = Js.Num(fraction), ["observedCost"] = Js.Num(observedCost),
                                ["observedTokens"] = Js.Num(observedTokens), ["observedRequests"] = Js.Num(count),
                            });
                        }

                        // 额度在本地没有任何请求的情况下明显下降，说明有别的设备在用同一个账号：只按本地有请求的区间估算
                        bool hasRemoteGap = points.Count > 0 && (Js.Finite(points[0]["fraction"]) ?? 1) <= 0.95 && (Js.Finite(points[0]["observedRequests"]) ?? 1) == 0;
                        for (int index = 1; !hasRemoteGap && index < points.Count; index++)
                        {
                            double deltaFraction = (Js.Finite(points[index - 1]["fraction"]) ?? 0) - (Js.Finite(points[index]["fraction"]) ?? 0);
                            double deltaRequests = (Js.Finite(points[index]["observedRequests"]) ?? 0) - (Js.Finite(points[index - 1]["observedRequests"]) ?? 0);
                            double deltaTime = (Js.Finite(points[index]["atMs"]) ?? 0) - (Js.Finite(points[index - 1]["atMs"]) ?? 0);
                            if (deltaFraction >= 0.02 && deltaRequests == 0 && deltaTime >= 60_000) hasRemoteGap = true;
                        }

                        if (hasRemoteGap)
                        {
                            double segmentDelta = 0, segmentCost = 0, segmentTokens = 0, segmentRequests = 0;
                            for (int index = 1; index < points.Count; index++)
                            {
                                JsonObject previous = points[index - 1], current = points[index];
                                double deltaFraction = (Js.Finite(previous["fraction"]) ?? 0) - (Js.Finite(current["fraction"]) ?? 0);
                                double deltaCost = (Js.Finite(current["observedCost"]) ?? 0) - (Js.Finite(previous["observedCost"]) ?? 0);
                                double deltaTokens = (Js.Finite(current["observedTokens"]) ?? 0) - (Js.Finite(previous["observedTokens"]) ?? 0);
                                double deltaRequests = (Js.Finite(current["observedRequests"]) ?? 0) - (Js.Finite(previous["observedRequests"]) ?? 0);
                                if (deltaFraction > 0 && deltaRequests > 0 && deltaCost > 0)
                                {
                                    segmentDelta += deltaFraction;
                                    segmentCost += deltaCost;
                                    segmentTokens += Math.Max(0, deltaTokens);
                                    segmentRequests += deltaRequests;
                                }
                            }
                            effectiveObservedRequests = segmentRequests;
                            effectiveObservedCost = segmentCost;
                            if (segmentDelta >= 0.01 && segmentRequests >= 3 && segmentCost > 0)
                            {
                                estimateUsd = segmentCost / segmentDelta;
                                estimateTokens = segmentTokens / segmentDelta;
                            }
                        }
                        else if (delta >= 0.01 && count >= 3 && observedCost > 0)
                        {
                            estimateUsd = observedCost / delta;
                            estimateTokens = observedTokens / delta;
                        }
                    }

                    string confidence = estimateUsd is null ? "unknown" : delta >= 0.05 && effectiveObservedRequests >= 8 ? "medium" : "low";
                    result.Add(new JsonObject
                    {
                        ["bucketId"] = bucketId,
                        ["cycleStartMs"] = Js.Num(cycleStartMs),
                        ["resetTimeMs"] = Js.Num(resetTimeMs is { } resetValue && double.IsFinite(resetValue) ? resetValue : null),
                        ["estimateUsd"] = Js.Num(estimateUsd),
                        ["estimateTokens"] = Js.Num(estimateTokens),
                        ["remainingTokens"] = Js.Num(estimateTokens is { } tokens ? tokens * fraction : null),
                        ["remainingUsd"] = Js.Num(estimateUsd is { } usd ? usd * fraction : null),
                        ["confidence"] = confidence,
                        ["observedRequests"] = Js.Num(effectiveObservedRequests),
                        ["observedCostUsd"] = Js.Num(effectiveObservedCost),
                    });
                }
            }

            double retentionMs = Math.Max(SevenDaysMs, RetentionWindowMs());
            _history = _history.Where(sample => (Js.Finite(sample["resetTimeMs"]) ?? double.NaN) > nowMs - retentionMs).TakeLast(256).ToList();
            Directory.CreateDirectory(_directory);
            // 用副本组装：直接装进临时数组会让这些节点认它作父节点，下次写入时冲突
            File.WriteAllText(HistoryPath, new JsonArray(_history.Select(sample => (JsonNode?)sample.DeepClone()).ToArray()).ToJsonString(Indented));
            _latest[scope] = (nowMs, (JsonArray)result.DeepClone());
            return new JsonObject { ["estimates"] = result };
        }
    }

    /// <summary>某个账号下每个额度桶最近一条样本（移植 samples）。</summary>
    public JsonArray Samples(string? accountKey, double? nowMs = null)
    {
        lock (_gate)
        {
            double timestamp = nowMs ?? Now();
            string scope = NormalizeEmail(accountKey is not null ? JsonValue.Create(accountKey) : null);
            var active = _history.Where(sample => Js.Truthy(sample["active"]) && Js.Finite(sample["resetTimeMs"]) is { } reset && reset > timestamp - SevenDaysMs).ToList();
            bool hasScopedEntries = active.Any(sample => (Js.Text(sample["id"]) ?? "").Contains("::", StringComparison.Ordinal));
            var scoped = scope.Length > 0 ? active.Where(sample => (Js.Text(sample["id"]) ?? "").StartsWith(scope + "::", StringComparison.Ordinal)).ToList() : new List<JsonObject>();
            List<JsonObject> chosen = scoped.Count > 0 ? scoped
                : scope.Length == 0 || !hasScopedEntries ? active.Where(sample => !(Js.Text(sample["id"]) ?? "").Contains("::", StringComparison.Ordinal)).ToList()
                : new List<JsonObject>();

            var latestByBucket = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var entry in chosen)
            {
                string id = Js.Text(entry["id"]) ?? "";
                int separator = id.IndexOf("::", StringComparison.Ordinal);
                string bucketId = separator >= 0 ? id[(separator + 2)..] : id;
                if (bucketId.Length == 0) continue;
                double currentLastAt = Js.Finite(entry["lastAt"]) ?? 0;
                if (!latestByBucket.TryGetValue(bucketId, out var previous)
                    || currentLastAt > (Js.Finite(previous["lastAt"]) ?? 0)
                    || (currentLastAt == (Js.Finite(previous["lastAt"]) ?? 0) && (Js.Finite(entry["resetTimeMs"]) ?? 0) > (Js.Finite(previous["resetTimeMs"]) ?? 0)))
                {
                    latestByBucket[bucketId] = new JsonObject
                    {
                        ["bucketId"] = bucketId,
                        ["resetTimeMs"] = Js.Num(Js.Finite(entry["resetTimeMs"])),
                        ["lastAt"] = Js.Num(Js.Finite(entry["lastAt"])),
                    };
                }
            }
            return new JsonArray(latestByBucket.Values.Select(sample => (JsonNode)sample).ToArray());
        }
    }

    /// <summary>只读返回历史窗口样本的独立深拷贝，供配额窗口分析使用，不产生任何状态副作用。</summary>
    internal List<JsonObject> HistorySnapshot()
    {
        lock (_gate)
        {
            return _history.Select(sample => (JsonObject)sample.DeepClone()).ToList();
        }
    }

    private static double? FiniteNumber(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) ? number : node is JsonValue other && other.TryGetValue(out long integer) ? integer : null;
}
