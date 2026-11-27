using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>把会话库里的生成记录整理成"每次模型请求一行"的事件（移植上游 analytics.mjs 的 requestEvents）。</summary>
internal static class RequestEvents
{
    public static List<JsonObject> Build(DatabaseValue? database, string conversationId)
    {
        var generations = (database?.Generations ?? Enumerable.Empty<Generation>())
            .Where(g => g.ModelName.Length > 0 || g.Error.Length > 0 || g.OutputTokens != 0)
            .ToList();
        long? knownExecutionEnum = generations.FirstOrDefault(g => g.ExecutionModelEnum is not null)?.ExecutionModelEnum;

        var events = new List<JsonObject>(generations.Count);
        foreach (var generation in generations)
        {
            var created = new List<double>();
            foreach (double index in generation.StepIndices)
            {
                if (database is not null && database.Times.TryGetValue(index, out var timing) && timing.CreatedMs is { } createdMs && double.IsFinite(createdMs))
                    created.Add(createdMs);
            }
            double? timestampMs = created.Count > 0 ? created.Min() : null;
            string role = generation.Role.Length > 0 ? generation.Role
                : knownExecutionEnum is not null && generation.ModelEnum is not null ? (generation.ModelEnum == knownExecutionEnum ? "execution" : "planner")
                : "";
            double? durationMs = generation.TtftMs is { } ttft && generation.StreamingMs is { } streaming ? ttft + streaming : null;
            // 真正流式返回的请求不计入首字延迟，避免慢速预填充/排队拉低解码速度；
            // 一次性缓冲、最后才集中吐出的服务仍按整次请求的时长计算
            bool isStreamed = generation.StreamingMs is { } stream && stream >= 500 && generation.OutputTokens >= 20;
            double? tpsDurationMs = isStreamed ? generation.StreamingMs : durationMs;
            double? tps = tpsDurationMs is { } tpsDuration && tpsDuration > 0 ? Js.ToFixed1(generation.OutputTokens * 1000 / tpsDuration) : null;
            double? wholeTps = durationMs is { } whole && whole > 0 ? Js.ToFixed1(generation.OutputTokens * 1000 / whole) : null;

            events.Add(new JsonObject
            {
                ["id"] = generation.RequestId.Length > 0 ? generation.RequestId
                    : $"{generation.ExecutionId}:{Js.NumberText(generation.Index)}:{(timestampMs is { } at ? Js.NumberText(at) : "null")}:{generation.ModelName}",
                ["conversationId"] = conversationId,
                ["timestampMs"] = Js.Num(timestampMs),
                ["model"] = generation.ModelName,
                ["role"] = role,
                ["inputTokens"] = Js.Num(generation.InputTokens),
                ["cacheReadTokens"] = Js.Num(generation.CacheReadTokens),
                ["outputTokens"] = Js.Num(generation.OutputTokens),
                ["cacheHitPercent"] = Js.Num(generation.InputTokens + generation.CacheReadTokens > 0
                    ? Js.ToFixed1(generation.CacheReadTokens / (generation.InputTokens + generation.CacheReadTokens) * 100)
                    : null),
                ["thinkingTokens"] = Js.Num(generation.ThinkingTokens),
                ["responseTokens"] = Js.Num(generation.ResponseTokens),
                ["ttftMs"] = Js.Num(generation.TtftMs),
                ["streamingMs"] = Js.Num(generation.StreamingMs),
                ["durationMs"] = Js.Num(durationMs),
                ["tpsDurationMs"] = Js.Num(tpsDurationMs),
                ["tps"] = Js.Num(tps),
                ["wholeTps"] = Js.Num(wholeTps),
                ["tpsMode"] = tps is null ? null : isStreamed ? "stream" : "whole",
                ["error"] = generation.Error,
                ["status"] = generation.Error.Length > 0 ? "error" : generation.OutputTokens > 0 ? "success" : "recorded",
                ["retries"] = Js.Num(generation.Retries),
                ["retryErrors"] = new JsonArray(generation.RetryErrors.Select(error => (JsonNode)JsonValue.Create(error)).ToArray()),
            });
        }
        return events;
    }
}

/// <summary>用量看板（移植上游 analytics.mjs 的 usageDashboard）：汇总所有会话的请求事件，30 秒内复用结果。</summary>
internal sealed class UsageDashboard(ConversationDatabaseReader database, Func<double> now)
{
    private static readonly Regex DatabaseFileName = new(@"^[\w-]+\.db$", RegexOptions.Compiled | RegexOptions.ECMAScript);
    private readonly object _gate = new();
    private (string Directory, double At, JsonObject Value)? _cache;
    private string _fileCacheDirectory = "";
    private readonly Dictionary<string, (string Stamp, List<JsonObject> Events)> _fileEventsCache = new(StringComparer.Ordinal);

    /// <summary>返回 {requests, totalRequests, errors, totalErrors, days, updatedAtMs}。</summary>
    public JsonObject Build(string appDataDir, bool force = false)
    {
        double nowMs = now();
        lock (_gate)
        {
            if (!force && _cache is { } cached && cached.Directory == appDataDir && nowMs - cached.At < 30000) return (JsonObject)cached.Value.DeepClone();
            if (_fileCacheDirectory != appDataDir)
            {
                _fileEventsCache.Clear();
                _fileCacheDirectory = appDataDir;
            }

            string conversationDirectory = Path.Combine(appDataDir, "conversations");
            var files = new List<string>();
            try
            {
                files = Directory.GetFiles(conversationDirectory)
                    .Select(path => Path.GetFileName(path) ?? "")
                    .Where(name => name.Length > 0 && DatabaseFileName.IsMatch(name))
                    .ToList();
            }
            catch
            {
                // 目录还不存在
            }
            var activeFiles = files.ToHashSet(StringComparer.Ordinal);
            foreach (var stale in _fileEventsCache.Keys.Where(file => !activeFiles.Contains(file)).ToList()) _fileEventsCache.Remove(stale);

            var unique = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (string file in files)
            {
                string id = file[..^3];
                string databasePath = Path.Combine(conversationDirectory, file);
                string stamp = Stamp(databasePath) + "|" + Stamp(databasePath + "-wal");
                if (!_fileEventsCache.TryGetValue(file, out var fileCache) || fileCache.Stamp != stamp)
                {
                    fileCache = (stamp, RequestEvents.Build(database.Read(appDataDir, id), id));
                    _fileEventsCache[file] = fileCache;
                }
                foreach (var requestEvent in fileCache.Events)
                {
                    string key = Js.Text(requestEvent["id"]) ?? "";
                    if (!unique.ContainsKey(key)) unique[key] = requestEvent;
                }
            }

            // Array.prototype.sort 是稳定排序；时间相同的事件保持原顺序。
            // 必须用缓存的副本：直接把缓存对象挂进结果数组，它们就有了父节点，下次重建（30 秒后或强制刷新）再挂就会抛"节点已有父节点"
            var requests = new JsonArray(unique.Values.OrderByDescending(request => Js.Finite(request["timestampMs"]) ?? 0).Select(request => (JsonNode)request.DeepClone()).ToArray());
            var days = new JsonArray();
            var dayCounters = new Dictionary<string, (JsonObject Day, double Requests, double Tokens)>(StringComparer.Ordinal);
            foreach (var request in requests)
            {
                if (Js.Finite(request?["timestampMs"]) is not { } timestamp || timestamp == 0) continue;
                var date = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(timestamp)).ToLocalTime();
                string key = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (!dayCounters.TryGetValue(key, out var counter))
                {
                    counter = (new JsonObject { ["date"] = key, ["requests"] = 0, ["tokens"] = 0 }, 0, 0);
                    dayCounters[key] = counter;
                    days.Add(counter.Day);
                }
                counter.Requests += 1;
                counter.Tokens += Js.Number(request!["inputTokens"]) + Js.Number(request["cacheReadTokens"]) + Js.Number(request["outputTokens"]);
                dayCounters[key] = counter;
            }
            foreach (var counter in dayCounters.Values)
            {
                counter.Day["requests"] = Js.Num(counter.Requests);
                counter.Day["tokens"] = Js.Num(counter.Tokens);
            }

            var errors = new JsonArray();
            foreach (var request in requests)
            {
                var requestEvent = (JsonObject)request!;
                string error = Js.Text(requestEvent["error"]) ?? "";
                if (Js.Truthy(requestEvent["error"])) errors.Add(requestEvent.DeepClone());
                if (requestEvent["retryErrors"] is not JsonArray retryErrors) continue;
                int index = 0;
                foreach (var retryError in retryErrors)
                {
                    string message = Js.Truthy(retryError) ? Js.Trim(Js.String(retryError)) : "";
                    if (message.Length == 0 || retryError!.GetValue<string>() == error) continue;
                    var retryEvent = (JsonObject)requestEvent.DeepClone();
                    retryEvent["id"] = $"{Js.Text(requestEvent["id"])}:retry:{index}";
                    retryEvent["status"] = "error";
                    retryEvent["error"] = retryError!.DeepClone();
                    errors.Add(retryEvent);
                    index++;
                }
            }

            var value = new JsonObject
            {
                ["requests"] = requests,
                ["totalRequests"] = requests.Count,
                ["errors"] = errors,
                ["totalErrors"] = errors.Count,
                ["days"] = days,
                ["updatedAtMs"] = Js.Num(nowMs),
            };
            _cache = (appDataDir, nowMs, (JsonObject)value.DeepClone());
            return value;
        }
    }

    private static string Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return "";
            long milliseconds = (long)(info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            return milliseconds + ":" + info.Length;
        }
        catch
        {
            return "";
        }
    }
}
