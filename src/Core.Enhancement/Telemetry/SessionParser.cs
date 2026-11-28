using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 解析 Antigravity 的本地会话数据（移植上游 session-parser.mjs）：
/// 把 transcript.jsonl 的步骤、会话库里的生成记录和 task.md 汇成一次"会话状态"——
/// 上下文窗口、速度与用量统计、每一轮对话、每次请求、错误和任务进度。
/// 全程只读，不改动客户端的任何文件。
/// </summary>
internal sealed class SessionParser(ConversationDatabaseReader database, Func<double> now)
{
    private static readonly Regex ValidId = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex InterruptedStream = new(@"^Error: The stream was interrupted", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ModelSelection = new(@"changed setting `Model Selection` from .*? to ([^\n]+?)\.", RegexOptions.Compiled);
    private static readonly Regex UserRequest = new(@"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>", RegexOptions.Compiled);
    private static readonly Regex CommandNames = new("run_command|command_status", RegexOptions.Compiled);
    private static readonly Regex ReadNames = new("read_file|view_file|list_dir", RegexOptions.Compiled);
    private static readonly Regex EditNames = new("write_file|edit_file|replace_file", RegexOptions.Compiled);
    private static readonly Regex SearchNames = new("search|find_by_name", RegexOptions.Compiled);
    private static readonly Regex ResultTimestampLines = new(@"^(Created At|Completed At):[^\r\n]*[\r\n]+", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly string[] HookEventFiles = { "telemetry.jsonl", "powertools-telemetry.jsonl" };

    private readonly object _gate = new();
    private readonly Dictionary<string, (double MtimeMs, string Title)> _titleCache = new(StringComparer.Ordinal);

    /// <summary>最近更新过的 12 个会话及标题（移植 listRecentConversations）。</summary>
    public JsonArray ListRecentConversations(string appDataDir)
    {
        lock (_gate)
        {
            string brain = Path.Combine(appDataDir, "brain");
            var recent = new JsonArray();
            if (!Directory.Exists(brain)) return recent;

            var sessions = new List<(string ConversationId, double UpdatedAtMs)>();
            foreach (var directory in Directory.GetDirectories(brain))
            {
                string name = Path.GetFileName(directory);
                if (!ValidId.IsMatch(name)) continue;
                try
                {
                    sessions.Add((name, LastWriteMs(TranscriptPath(name, appDataDir))));
                }
                catch (FileNotFoundException)
                {
                    // 没有对话记录文件的目录不算会话
                }
                catch (DirectoryNotFoundException)
                {
                    // 没有对话记录文件的目录不算会话
                }
            }

            foreach (var session in sessions.OrderByDescending(session => session.UpdatedAtMs).Take(12))
            {
                string cacheKey = appDataDir + "\0" + session.ConversationId;
                if (!_titleCache.TryGetValue(cacheKey, out var cached) || cached.MtimeMs != session.UpdatedAtMs)
                {
                    string title = "会话";
                    var first = ReadLines(TranscriptPath(session.ConversationId, appDataDir)).FirstOrDefault(step => step.Type == "USER_INPUT");
                    if (first.Json.ValueKind == JsonValueKind.Object) title = Js.Slice(CleanPrompt(first.Property("content")).Split('\n')[0], 0, 60);
                    cached = (session.UpdatedAtMs, title);
                    _titleCache[cacheKey] = cached;
                    if (_titleCache.Count > 24) _titleCache.Remove(_titleCache.Keys.First());
                }
                recent.Add(new JsonObject
                {
                    ["conversationId"] = session.ConversationId,
                    ["updatedAtMs"] = Js.Num(session.UpdatedAtMs),
                    ["title"] = cached.Title,
                    ["updatedAtIso"] = Js.Iso(session.UpdatedAtMs),
                });
            }
            return recent;
        }
    }

    /// <summary>确定要解析哪个会话：指定的 id、环境变量里的 id，或最近的一个（移植 resolveConversationId）。</summary>
    public string ResolveConversationId(string? requestedId, string appDataDir)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(requestedId))
                return IsStringId(requestedId) && File.Exists(TranscriptPath(requestedId, appDataDir)) ? requestedId : "";
            string? environmentId = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID");
            if (IsStringId(environmentId) && File.Exists(TranscriptPath(environmentId!, appDataDir))) return environmentId!;
            return Js.Text(ListRecentConversations(appDataDir)[0]?["conversationId"]) ?? "";
        }
    }

    private static bool IsStringId(string? id) => id is not null && ValidId.IsMatch(id);

    /// <summary>解析一个会话的完整状态（移植 parseSessionData）。</summary>
    public JsonObject Parse(string? requestedId, bool includeSessions, bool strict, JsonElement? execution, string appDataDir)
    {
        lock (_gate)
        {
            double nowMs = now();
            string conversationId = strict && string.IsNullOrEmpty(requestedId) ? "" : ResolveConversationId(requestedId, appDataDir);
            JsonArray sessions = includeSessions ? ListRecentConversations(appDataDir) : new JsonArray();
            bool hasConversation = conversationId.Length > 0;
            List<ProgressReader.TranscriptStep> steps = hasConversation ? ReadLines(TranscriptPath(conversationId, appDataDir)) : new List<ProgressReader.TranscriptStep>();
            DatabaseValue? databaseValue = hasConversation ? database.Read(appDataDir, conversationId) : null;
            int hookEventsCount = hasConversation
                ? HookEventFiles.Sum(name => ReadLines(Path.Combine(appDataDir, "brain", conversationId, ".system_generated", "logs", name)).Count)
                : 0;

            var turns = new JsonArray();
            TurnState? turn = null;
            string modelName = "";
            double latestInput = 0, latestCache = 0, latestOutput = 0;
            double totalInput = 0, totalCache = 0, totalOutput = 0, orphanToolCount = 0;
            double modelTimeMs = 0, timedOutputTokens = 0, generationTimeMs = 0;
            var ttfts = new List<double>();
            var toolIntervals = new List<(double Start, double End)>();

            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                StepTimes? timing = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
                double? createdMs = timing?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null);
                double? completedMs = timing?.CompletedMs ?? timing?.FinishedMs;
                string content = step.Content ?? "";

                if (step.Type == "USER_INPUT")
                {
                    if (InterruptedStream.IsMatch(content)) continue;
                    Match selected = ModelSelection.Match(content);
                    if (selected.Success) modelName = Js.Trim(selected.Groups[1].Value);
                    string prompt = CleanPrompt(step.Property("content"));
                    turn = new TurnState
                    {
                        Node = new JsonObject
                        {
                            ["turnNumber"] = turns.Count + 1,
                            ["stepIndexStart"] = IndexNode(step),
                            ["stepIndexEnd"] = IndexNode(step),
                            ["prompt"] = prompt,
                            ["promptTitle"] = Js.Slice(prompt.Split('\n')[0], 0, 90),
                            ["startedAtMs"] = Js.Num(createdMs),
                            ["startedAtIso"] = Js.Iso(createdMs),
                            ["completedAtMs"] = null,
                            ["completedAtIso"] = null,
                            ["durationMs"] = null,
                            ["workedDurationMs"] = null,
                            ["inputTokens"] = 0,
                            ["cacheReadTokens"] = 0,
                            ["outputTokens"] = 0,
                            ["contextTokens"] = 0,
                            ["stepCount"] = 0,
                            ["toolCalls"] = new JsonArray(),
                            ["toolGroups"] = new JsonArray(),
                            ["assistantPreview"] = "",
                            ["status"] = "running",
                        },
                    };
                    turns.Add(turn.Node);
                    continue;
                }

                if (turn is not null)
                {
                    turn.StepCount++;
                    turn.Node["stepCount"] = turn.StepCount;
                    turn.Node["stepIndexEnd"] = IndexNode(step);
                    if (step.Type is "PLANNER_RESPONSE" or "GENERIC" or "ERROR_MESSAGE"
                        && completedMs is { } finished && finished > (turn.CompletedAtMs ?? 0))
                    {
                        turn.CompletedAtMs = finished;
                        turn.Node["completedAtMs"] = Js.Num(finished);
                    }
                }

                if (step.Type == "PLANNER_RESPONSE")
                {
                    if (turn is not null) turn.Node["status"] = "running";
                    double input = PositiveNumber(step.Property("input_tokens"));
                    double cached = PositiveNumber(step.Property("cache_read_tokens"));
                    double output = PositiveNumber(step.Property("output_tokens"));
                    totalInput += input;
                    totalCache += cached;
                    totalOutput += output;
                    if (turn is not null)
                    {
                        turn.InputTokens += input;
                        turn.CacheReadTokens += cached;
                        turn.OutputTokens += output;
                        turn.Node["inputTokens"] = Js.Num(turn.InputTokens);
                        turn.Node["cacheReadTokens"] = Js.Num(turn.CacheReadTokens);
                        turn.Node["outputTokens"] = Js.Num(turn.OutputTokens);
                    }
                    if (input + cached + output != 0)
                    {
                        latestInput = input;
                        latestCache = cached;
                        latestOutput = output;
                        if (turn is not null)
                        {
                            turn.ContextTokens = input + cached;
                            turn.Node["contextTokens"] = Js.Num(turn.ContextTokens);
                        }
                    }
                    if (turn is not null && content.Length > 0) turn.Node["assistantPreview"] = Js.Slice(content, 0, 240);

                    double? duration = Elapsed(createdMs, timing?.FinishedMs ?? timing?.CompletedMs);
                    double? timeToFirstToken = Elapsed(createdMs, timing?.ViewableMs);
                    if (duration is { } elapsed && output > 0)
                    {
                        modelTimeMs += elapsed;
                        if (Elapsed(timing?.ViewableMs, timing?.FinishedMs) is { } streamMs && streamMs > 0)
                        {
                            timedOutputTokens += output;
                            generationTimeMs += streamMs;
                        }
                        if (timeToFirstToken is { } firstToken) ttfts.Add(firstToken);
                    }

                    var calls = step.ToolCalls is { } callsElement ? callsElement.EnumerateArray().ToList() : new List<JsonElement>();
                    for (int c = 0; c < calls.Count; c++)
                    {
                        var result = i + 1 + c < steps.Count ? steps[i + 1 + c] : (ProgressReader.TranscriptStep?)null;
                        string resultContent = result is { } generic && generic.Type == "GENERIC" ? generic.Content ?? "" : "";
                        StepTimes? resultTiming = databaseValue is not null && result is { } timedStep ? databaseValue.Times.GetValueOrDefault(timedStep.StepIndex) : null;
                        double? start = resultTiming?.StartedMs ?? MatchTime(resultContent, "Created At");
                        double? end = resultTiming?.CompletedMs ?? MatchTime(resultContent, "Completed At");
                        double? durationMs = Elapsed(start, end);
                        if (durationMs is not null) toolIntervals.Add((start!.Value, end!.Value));
                        if (turn is not null)
                        {
                            if (end is { } ended && ended > (turn.CompletedAtMs ?? 0))
                            {
                                turn.CompletedAtMs = ended;
                                turn.Node["completedAtMs"] = Js.Num(ended);
                            }
                            var toolCall = new JsonObject
                            {
                                ["id"] = $"step-{IndexText(step)}-tool-{c}",
                                ["stepIndex"] = IndexNode(step),
                            };
                            JsonObject kind = Classify(calls[c]);
                            foreach (var property in kind) toolCall[property.Key] = property.Value?.DeepClone();
                            toolCall["startedAtIso"] = Js.Iso(start);
                            toolCall["completedAtIso"] = Js.Iso(end);
                            toolCall["durationMs"] = Js.Num(durationMs);
                            toolCall["outputPreview"] = Js.Slice(ResultTimestampLines.Replace(resultContent, ""), 0, 1600);
                            turn.Node["toolCalls"]!.AsArray().Add(toolCall);
                        }
                        else
                        {
                            orphanToolCount++;
                        }
                    }
                    if (turn is not null && calls.Count == 0 && content.Length > 0) turn.Node["status"] = "complete";
                }
                if (turn is not null && step.Type == "ERROR_MESSAGE") turn.Node["status"] = "error";
            }

            if (turns.Count > 0)
            {
                // 页面没有可用的实时执行状态时会原样返回同一轮，此时不能把已经在数组里的节点再赋回去
                JsonObject? lastTurn = turns[^1] as JsonObject;
                JsonObject? resolvedTurn = ProgressReader.ResolveTurnExecution(lastTurn, execution, conversationId, steps);
                if (!ReferenceEquals(resolvedTurn, lastTurn)) turns[^1] = resolvedTurn;
            }
            for (int i = 0; i < turns.Count; i++)
            {
                var current = (JsonObject)turns[i]!;
                if (i < turns.Count - 1 && Js.Text(current["status"]) == "running") current["status"] = "stopped";
                double? completedAt = Js.Finite(current["completedAtMs"]);
                current["completedAtIso"] = Js.Iso(completedAt);
                double? durationMs = Elapsed(Js.Finite(current["startedAtMs"]), completedAt);
                current["durationMs"] = Js.Num(durationMs);
                current["workedDurationMs"] = Js.Num(durationMs);

                var groups = new Dictionary<string, (string GroupKey, string GroupLabel, JsonArray Items)>(StringComparer.Ordinal);
                foreach (var call in current["toolCalls"]!.AsArray())
                {
                    string groupKey = Js.String(call?["groupKey"]);
                    if (!groups.TryGetValue(groupKey, out var group))
                    {
                        group = (groupKey, Js.String(call?["groupLabel"]), new JsonArray());
                        groups[groupKey] = group;
                    }
                    group.Items.Add(call?.DeepClone());
                }
                current["toolGroups"] = new JsonArray(groups.Values.Select(group => (JsonNode)new JsonObject
                {
                    ["groupKey"] = group.GroupKey,
                    ["groupLabel"] = group.GroupLabel,
                    ["items"] = group.Items,
                }).ToArray());
            }

            // 工具耗时按时间区间合并，重叠的部分只算一次
            double toolTimeMs = 0;
            (double Start, double End)? interval = null;
            foreach (var next in toolIntervals.OrderBy(interval => interval.Start))
            {
                if (interval is null || next.Start > interval.Value.End)
                {
                    if (interval is { } closed) toolTimeMs += closed.End - closed.Start;
                    interval = next;
                }
                else
                {
                    interval = (interval.Value.Start, Math.Max(interval.Value.End, next.End));
                }
            }
            if (interval is { } lastInterval) toolTimeMs += lastInterval.End - lastInterval.Start;

            Generation? latestGeneration = databaseValue?.Generations.LastOrDefault(generation => generation.Context is not null || (generation.ProviderInputTokens ?? 0) > 0);
            if (!string.IsNullOrEmpty(latestGeneration?.ModelName)) modelName = latestGeneration.ModelName;

            // 模型方的计时随每次生成记录一起保存，比从对话记录推算的更准
            var timed = databaseValue?.Generations
                .Where(generation => generation.OutputTokens > 0 && (generation.StreamingMs ?? 0) > 0 && generation.TtftMs is not null)
                .ToList() ?? new List<Generation>();
            if (timed.Count > 0)
            {
                modelTimeMs = timed.Sum(generation => generation.TtftMs!.Value + generation.StreamingMs!.Value);
                generationTimeMs = timed.Sum(generation => generation.StreamingMs!.Value);
                timedOutputTokens = timed.Sum(generation => generation.OutputTokens);
                ttfts = timed.Select(generation => generation.TtftMs!.Value).ToList();
            }

            JsonObject context = ContextMath.Snapshot(latestGeneration, latestInput + latestCache, databaseValue?.LatestCheckpoint);
            JsonObject multiModel = ContextMath.ModelContexts(databaseValue?.Generations ?? new List<Generation>(), databaseValue?.CheckpointSteps ?? new List<double>(), context);
            List<JsonObject> requests = RequestEvents.Build(databaseValue, conversationId);
            if (totalInput + totalCache + totalOutput == 0 && requests.Count > 0)
            {
                foreach (var request in requests)
                {
                    totalInput += PositiveNumber(request["inputTokens"]);
                    totalCache += PositiveNumber(request["cacheReadTokens"]);
                    totalOutput += PositiveNumber(request["outputTokens"]);
                }
            }
            double totalInputAndCache = totalInput + totalCache;

            var errors = new JsonArray();
            foreach (var step in steps.Where(step => step.Type == "ERROR_MESSAGE"))
            {
                StepTimes? errorTiming = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
                errors.Add(new JsonObject
                {
                    ["id"] = "step-" + IndexText(step),
                    ["timestampMs"] = Js.Num(errorTiming?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null)),
                    ["message"] = step.Content ?? "",
                    ["stepIndex"] = IndexNode(step),
                });
            }

            var speeds = requests.Select(request => Js.Finite(request["tps"])).Where(speed => speed is not null).Select(speed => speed!.Value).ToList();
            var completeRequests = requests.Where(request => Js.Finite(request["tps"]) is not null && (Js.Finite(request["outputTokens"]) ?? 0) > 0).ToList();
            double requestDuration = completeRequests.Sum(request => (Js.Finite(request["tpsDurationMs"]) ?? 0) > 0
                ? Js.Finite(request["tpsDurationMs"])!.Value
                : Js.Finite(request["durationMs"]) ?? 0);

            var contextWindow = (JsonObject)context.DeepClone();
            foreach (var property in multiModel) contextWindow[property.Key] = property.Value?.DeepClone();
            contextWindow["inputTokens"] = Js.Num(latestGeneration?.InputTokens ?? latestInput);
            contextWindow["cacheReadTokens"] = Js.Num(latestGeneration?.CacheReadTokens ?? latestCache);
            contextWindow["outputTokens"] = Js.Num(latestGeneration?.OutputTokens ?? latestOutput);

            var telemetry = new JsonObject
            {
                ["turnCount"] = turns.Count,
                ["stepCount"] = steps.Count,
                ["modelTimeMs"] = Js.Num(modelTimeMs != 0 ? modelTimeMs : null),
                ["toolTimeMs"] = Js.Num(toolIntervals.Count > 0 ? toolTimeMs : null),
                ["avgTtftMs"] = Js.Num(ttfts.Count > 0 ? Js.Round(ttfts.Sum() / ttfts.Count) : null),
                ["tps"] = Js.Num(requestDuration > 0 ? Js.ToFixed1(completeRequests.Sum(request => Js.Number(request["outputTokens"])) * 1000 / requestDuration) : null),
                ["peakTps"] = Js.Num(speeds.Count > 0 ? speeds.Max() : null),
                ["latestTps"] = Js.Num(speeds.Count > 0 ? speeds[^1] : null),
                ["requestCount"] = requests.Count,
                ["errorCount"] = errors.Count + requests.Count(request => Js.Truthy(request["error"])),
                ["thinkingTokens"] = Js.Num(requests.Sum(request => Js.Number(request["thinkingTokens"]))),
                ["toolCount"] = Js.Num(turns.Sum(entry => entry!["toolCalls"]!.AsArray().Count) + orphanToolCount),
                ["timedOutputTokens"] = Js.Num(timedOutputTokens),
                ["generationTimeMs"] = Js.Num(generationTimeMs != 0 ? generationTimeMs : null),
                ["totalTokens"] = Js.Num(totalInputAndCache + totalOutput),
                ["inputTokens"] = Js.Num(totalInput),
                ["cacheReadTokens"] = Js.Num(totalCache),
                ["outputTokens"] = Js.Num(totalOutput),
                ["cacheHitPercent"] = Js.Num(totalInputAndCache > 0 ? Js.ToFixed1(totalCache / totalInputAndCache * 100) : null),
            };

            return new JsonObject
            {
                ["conversationId"] = conversationId,
                ["sessions"] = sessions,
                ["modelName"] = modelName.Length > 0 ? modelName : "未知模型",
                ["hookEventsCount"] = hookEventsCount,
                ["contextWindow"] = contextWindow,
                ["telemetry"] = telemetry,
                ["turns"] = turns,
                ["requests"] = new JsonArray(requests.Select(request => (JsonNode)request).ToArray()),
                ["errors"] = errors,
                ["progress"] = ProgressReader.Read(appDataDir, conversationId, turns, steps, nowMs, databaseValue, execution),
            };
        }
    }

    private sealed class TurnState
    {
        public required JsonObject Node { get; init; }
        public double? CompletedAtMs { get; set; }
        public double InputTokens { get; set; }
        public double CacheReadTokens { get; set; }
        public double OutputTokens { get; set; }
        public double ContextTokens { get; set; }
        public int StepCount { get; set; }
    }

    private static string TranscriptPath(string conversationId, string appDataDir) =>
        Path.Combine(appDataDir, "brain", conversationId, ".system_generated", "logs", "transcript.jsonl");

    /// <summary>文件的修改时间（毫秒）；文件不存在时抛异常（.NET 对不存在的文件不会报错而是返回 1601 年，这里显式检查）。</summary>
    private static double LastWriteMs(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("对话记录文件不存在", path);
        return (info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
    }

    /// <summary>逐行读取 JSON Lines；空行和解析不了的行跳过。</summary>
    private static List<ProgressReader.TranscriptStep> ReadLines(string path)
    {
        var steps = new List<ProgressReader.TranscriptStep>();
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch
        {
            return steps;
        }
        foreach (string line in text.Split('\n'))
        {
            var trimmed = line.AsSpan().Trim();
            if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}') continue;
            try
            {
                steps.Add(new ProgressReader.TranscriptStep(JsonDocument.Parse(line).RootElement.Clone()));
            }
            catch (JsonException)
            {
                // 残缺的行，跳过
            }
        }
        return steps;
    }

    /// <summary>取用户这一轮真正输入的文字（去掉 &lt;USER_REQUEST&gt; 包装）；没有文字时记为"会话"。</summary>
    private static string CleanPrompt(JsonElement? content)
    {
        string raw = content is { ValueKind: JsonValueKind.String } ? content.Value.GetString()! : "";
        Match request = UserRequest.Match(raw);
        return (request.Success ? Js.Trim(request.Groups[1].Value) : "") is { Length: > 0 } trimmed ? trimmed
            : Js.Trim(raw) is { Length: > 0 } plain ? plain
            : "会话";
    }

    /// <summary>JS 的 number(value)：正的有限数原样返回，其余算 0。</summary>
    private static double PositiveNumber(JsonElement? value) => PositiveNumber(value is { } element ? JsonSerializer.SerializeToNode(element, Js.Json) : null);

    private static double PositiveNumber(JsonNode? value)
    {
        double number = Js.Number(value);
        return double.IsFinite(number) && number > 0 ? number : 0;
    }

    private static double? Elapsed(double? start, double? end) =>
        start is { } from && end is { } to && double.IsFinite(from) && double.IsFinite(to) && to >= from ? to - from : null;

    private static double? MatchTime(string content, string label)
    {
        Match match = Regex.Match(content, label + @":\s*([^\r\n]+)");
        return match.Success ? Js.DateParse(match.Groups[1].Value) : null;
    }

    private static JsonNode? IndexNode(ProgressReader.TranscriptStep step)
    {
        var index = step.Property("step_index");
        return index is { } element ? JsonSerializer.SerializeToNode(element, Js.Json) : null;
    }

    private static string IndexText(ProgressReader.TranscriptStep step) =>
        step.Property("step_index") is { ValueKind: JsonValueKind.Number } index && index.TryGetDouble(out double number) ? Js.NumberText(number) : "undefined";

    /// <summary>给一次工具调用归类（命令 / 文件读取 / 文件修改 / 搜索），返回工具调用记录里与分类相关的字段。</summary>
    private static JsonObject Classify(JsonElement call)
    {
        JsonNode? nameNode = call.ValueKind == JsonValueKind.Object && call.TryGetProperty("name", out var name) ? JsonSerializer.SerializeToNode(name, Js.Json) : null;
        string toolName = Js.Truthy(nameNode) ? Js.String(nameNode) : "tool";

        // 形如 "\"C:\\\\path\"" 的值其实是编码过的 JSON，解开再用
        var args = new JsonObject();
        if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("args", out var rawArgs) && rawArgs.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in rawArgs.EnumerateObject())
            {
                JsonNode? value = JsonSerializer.SerializeToNode(property.Value, Js.Json);
                if (value is JsonValue text && text.TryGetValue(out string? encoded)
                    && encoded.Length >= 2 && encoded[0] == '"' && encoded[^1] == '"'
                    && !encoded.AsSpan().ContainsAny('\r', '\n'))
                {
                    try
                    {
                        value = JsonNode.Parse(encoded) ?? value;
                    }
                    catch (JsonException)
                    {
                        // 不是合法 JSON，保持原值
                    }
                    catch (InvalidOperationException)
                    {
                        // 不是合法 JSON，保持原值
                    }
                }
                args[property.Name] = value;
            }
        }

        JsonNode? FirstTruthyArg(params string[] names)
        {
            foreach (string name in names)
            {
                if (args.TryGetPropertyValue(name, out var value) && Js.Truthy(value)) return value;
            }
            return null;
        }

        JsonNode? pathValue = FirstTruthyArg("Path", "AbsolutePath", "DirectoryPath", "TargetFile");
        string path = pathValue is null ? "" : Js.String(pathValue);
        string file = PosixBasename(path.Replace('\\', '/'));
        string groupKey = "other", groupLabel = "工具调用";
        JsonNode? itemLabel = toolName;
        if (CommandNames.IsMatch(toolName))
        {
            groupKey = "commands";
            groupLabel = "命令";
            itemLabel = FirstTruthyArg("toolSummary", "CommandLine") ?? toolName;
        }
        else if (ReadNames.IsMatch(toolName) || EditNames.IsMatch(toolName))
        {
            groupKey = ReadNames.IsMatch(toolName) ? "reads" : "edits";
            groupLabel = ReadNames.IsMatch(toolName) ? "文件读取" : "文件修改";
            itemLabel = file.Length > 0 ? file : toolName;
        }
        else if (SearchNames.IsMatch(toolName))
        {
            groupKey = "searches";
            groupLabel = "搜索";
            itemLabel = FirstTruthyArg("query", "Query", "Pattern") ?? toolName;
        }

        JsonNode? detailTitle = FirstTruthyArg("CommandLine")
            ?? (path.Length > 0 ? path : args.ToJsonString(Js.Json));
        return new JsonObject
        {
            ["groupKey"] = groupKey,
            ["groupLabel"] = groupLabel,
            ["itemLabel"] = Js.String(itemLabel),
            ["detailTitle"] = detailTitle?.DeepClone(),
            ["toolName"] = toolName,
        };
    }

    /// <summary>Node 的 path.posix.basename：最后一个路径段。</summary>
    private static string PosixBasename(string path)
    {
        if (path.Length == 0) return "";
        string trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return "/";
        int separator = trimmed.LastIndexOf('/');
        return separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
    }
}
