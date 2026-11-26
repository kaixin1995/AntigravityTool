using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 任务进度与阶段识别（移植上游 progress.mjs）：读取 task.md 的任务清单，
/// 并根据最后一轮的步骤、生成记录和页面传来的实时执行状态判断当前处于哪个阶段。
/// </summary>
internal static class ProgressReader
{
    private static readonly Regex ChecklistLine = new(@"^(\s*)[-*+]\s+\[([ xX/\-])\]\s+(.+)", RegexOptions.Compiled);
    private static readonly Regex Checked = new(@"x", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex InProgress = new(@"[/\-]", RegexOptions.Compiled);
    private static readonly Regex TaskBoundary = new(@"task_boundary$", RegexOptions.Compiled);
    private static readonly Regex BoldOrCode = new(@"\*\*|`", RegexOptions.Compiled);
    private static readonly Regex EofReason = new(@"unexpected\s+eof|\beof\b|connection\s+reset|broken\s+pipe", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TimeoutReason = new(@"context\s+deadline\s+exceeded|timeout|timed\s*out", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RateLimitReason = new(@"\b429\b|resource_exhausted|rate\s*limit|too\s+many\s+requests|quota", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UnavailableReason = new(@"\b503\b|\b502\b|\b504\b|unavailable|overloaded|capacity|high\s+demand", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RegionReason = new(@"\b403\b|region|location|country|not\s+available\s+in\s+your|unsupported", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ConnectionReason = new(@"econnrefused|proxy|tls|handshake|dns|no\s+such\s+host|network", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>把 JSON 文本行解析成的一步会话记录；缺字段的访问结果与 JS 读 undefined 一致。</summary>
    internal readonly struct TranscriptStep
    {
        public TranscriptStep(JsonElement json)
        {
            Json = json;
        }

        public JsonElement Json { get; }

        private bool IsObject => Json.ValueKind == JsonValueKind.Object;

        public string Type => String("type") ?? "";

        /// <summary>步骤序号；缺失时为 NaN（查表永远查不到，与 JS 传 undefined 一样）。</summary>
        public double StepIndex => Js.Finite(Property("step_index")) ?? double.NaN;

        public string? Content => String("content");

        public string? CreatedAt => String("created_at");

        public JsonElement? ToolCalls => Property("tool_calls") is { ValueKind: JsonValueKind.Array } calls ? calls : null;

        public JsonElement? Property(string name) => IsObject && Json.TryGetProperty(name, out var value) ? value : null;

        public string? String(string name) => Property(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }

    /// <summary>用页面传来的实时执行状态修正最后一轮的状态；对不上时原样返回。</summary>
    public static JsonObject? ResolveTurnExecution(JsonObject? turn, JsonElement? execution, string conversationId, List<TranscriptStep>? steps)
    {
        if (!MatchesTurnExecution(turn, execution, conversationId, steps)) return turn;

        // ERROR_MESSAGE 可能只是被重试的一次请求；只有原生的生命周期状态才能说明整次调用是否真的停了
        bool hasActiveChildren = (Prop(execution, "activeSubagents") is { ValueKind: JsonValueKind.Array } agents && agents.GetArrayLength() > 0)
            || Prop(execution, "notFullyIdle") is { ValueKind: JsonValueKind.True };
        double? executionStatus = Num(Prop(execution, "status"));
        string? status = null;
        if (executionStatus is 2 or 4)
        {
            status = "running";
        }
        else if (executionStatus == 3)
        {
            status = "canceling";
        }
        else if (executionStatus == 1)
        {
            double? reason = Num(Prop(execution, "terminationReason"));
            string? turnStatus = Js.Text(turn!["status"]);
            if (reason == 2) status = "stopped";
            else if (reason is 1 or 3 or 6 or 11) status = "error";
            else if (hasActiveChildren) status = "running";
            else if (reason is 4 or 8 or 10) status = "complete";
            else status = turnStatus is "running" or "canceling" ? "stopped" : turnStatus;
        }
        if (status is null) return turn;

        var resolved = (JsonObject)turn!.DeepClone();
        resolved["status"] = status;
        if (status is "running" or "canceling") resolved["completedAtMs"] = null;
        return resolved;
    }

    private static bool MatchesTurnExecution(JsonObject? turn, JsonElement? execution, string conversationId, List<TranscriptStep>? steps)
    {
        if (turn is null || execution is not { ValueKind: JsonValueKind.Object } || conversationId.Length == 0) return false;
        string? executionConversation = Prop(execution, "conversationId") is { ValueKind: JsonValueKind.String } id ? id.GetString() : null;
        double? turnStart = Num(Prop(execution, "turnStartStepIndex"));
        double turnStartIndex = Js.Finite(turn["stepIndexStart"]) ?? double.NaN;
        if (executionConversation != conversationId || turnStart is not { } start || !IsInteger(start) || start < turnStartIndex) return false;
        if (start == turnStartIndex) return true;

        double? userTurnStart = Num(Prop(execution, "userTurnStartStepIndex"));
        if (userTurnStart is { } userStart && IsInteger(userStart)) return userStart == turnStartIndex;
        if (Prop(execution, "isSystemTurn") is { ValueKind: JsonValueKind.True }) return true;
        if (steps is not null)
        {
            int index = steps.FindIndex(step => step.StepIndex == start);
            if (index >= 0 && steps[index].Type != "USER_INPUT") return true;
        }
        return false;
    }

    /// <summary>解析 task.md 里的 Markdown 清单，只保留叶子任务，避免父任务与子任务重复计数。</summary>
    public static JsonArray ParseChecklist(string markdown)
    {
        var matches = new List<(int Depth, string Status, string Title)>();
        string[] lines = markdown.Split('\n');
        foreach (string line in lines)
        {
            Match match = ChecklistLine.Match(line);
            if (!match.Success) continue;
            string status = Checked.IsMatch(match.Groups[2].Value) ? "complete" : InProgress.IsMatch(match.Groups[2].Value) ? "running" : "pending";
            matches.Add((match.Groups[1].Value.Length, status, Js.Trim(BoldOrCode.Replace(match.Groups[3].Value, ""))));
        }

        var tasks = new JsonArray();
        for (int index = 0; index < matches.Count; index++)
        {
            if (index + 1 < matches.Count && matches[index + 1].Depth > matches[index].Depth) continue;
            tasks.Add(new JsonObject { ["title"] = matches[index].Title, ["status"] = matches[index].Status });
        }
        return tasks;
    }

    /// <summary>把重试原因归成几类，给出中英文说明。</summary>
    public static JsonObject? ClassifyRetryReason(string? raw)
    {
        string text = Js.Trim(Regex.Replace(raw ?? "", @"\s+", " "));
        if (text.Length == 0) return null;
        if (EofReason.IsMatch(text)) return Summary("eof", "网络连接中断 (EOF)", "Connection dropped (EOF)");
        if (TimeoutReason.IsMatch(text)) return Summary("timeout", "请求超时", "Request timeout");
        if (RateLimitReason.IsMatch(text)) return Summary("rate-limit", "限流或配额不足 (429)", "Rate limited or quota (429)");
        if (UnavailableReason.IsMatch(text)) return Summary("unavailable", "上游服务繁忙 (503)", "Upstream busy (503)");
        if (RegionReason.IsMatch(text)) return Summary("region", "地区或权限受限", "Region or access restricted");
        if (ConnectionReason.IsMatch(text)) return Summary("connection", "代理或网络连接异常", "Proxy or network error");
        string compact = Js.Slice(text, 0, 60);
        return Summary("other", compact, compact);
    }

    private static JsonObject Summary(string code, string zh, string en) => new() { ["code"] = code, ["zh"] = zh, ["en"] = en };

    private sealed class Activity(JsonObject node)
    {
        public JsonObject Node { get; } = node;
        public string Status => Js.Text(Node["status"]) ?? "";
        public string Label => Js.Text(Node["label"]) ?? "";
        public double? StartedAtMs => Js.Finite(Node["startedAtMs"]);
    }

    public static JsonObject Read(
        string appDataDir,
        string conversationId,
        JsonArray turns,
        List<TranscriptStep> steps,
        double nowMs,
        DatabaseValue? database,
        JsonElement? execution)
    {
        JsonObject? latest = turns.Count > 0 ? turns[^1] as JsonObject : null;
        double latestStart = Js.Finite(latest?["stepIndexStart"]) ?? double.NaN;
        string latestStatus = Js.Text(latest?["status"]) ?? "";
        double latestStartedAt = Js.Finite(latest?["startedAtMs"]) ?? double.NaN;
        double? latestCompletedAt = Js.Finite(latest?["completedAtMs"]);

        var tasks = new JsonArray();
        double? updatedAtMs = null;
        string source = "";
        try
        {
            string path = Path.Combine(appDataDir, "brain", conversationId, "task.md");
            var info = new FileInfo(path);
            // .NET 对不存在的文件取修改时间不报错而返回 1601 年，这里必须显式判断
            if (!info.Exists) throw new FileNotFoundException("任务清单不存在", path);
            updatedAtMs = (info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            tasks = ParseChecklist(File.ReadAllText(path));
            source = "task.md";
        }
        catch (FileNotFoundException)
        {
            // 还没有写过任务清单
        }
        catch (DirectoryNotFoundException)
        {
            // 还没有写过任务清单
        }
        catch (IOException)
        {
            // 清单文件暂时读不了
        }

        JsonNode? boundary = null;
        if (latest is not null)
        {
            foreach (var step in steps)
            {
                if (!(step.StepIndex >= latestStart) || step.ToolCalls is not { } calls) continue;
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                        && TaskBoundary.IsMatch(name.GetString() ?? "") && call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                        boundary = JsonSerializer.SerializeToNode(args, Js.Json);
                }
            }
        }

        var recentActivity = new List<Activity>();
        int recentCallCount = 0;
        if (latest?["toolCalls"] is JsonArray recentCalls)
        {
            recentCallCount = recentCalls.Count;
            foreach (var call in recentCalls.Skip(Math.Max(0, recentCalls.Count - 4)))
            {
                double startedAtMs = Js.DateParse(Js.Text(call?["startedAtIso"])) ?? double.NaN;
                double completedAtMs = Js.DateParse(Js.Text(call?["completedAtIso"])) ?? double.NaN;
                recentActivity.Add(new Activity(new JsonObject
                {
                    ["id"] = call?["id"]?.DeepClone(),
                    ["label"] = call?["itemLabel"]?.DeepClone(),
                    ["detail"] = call?["detailTitle"]?.DeepClone(),
                    ["groupKey"] = call?["groupKey"]?.DeepClone(),
                    ["startedAtMs"] = Js.Num(double.IsFinite(startedAtMs) ? startedAtMs : null),
                    ["status"] = double.IsFinite(completedAtMs) ? "complete"
                        : latestStatus == "running" && double.IsFinite(startedAtMs) ? "running"
                        : "recorded",
                    ["durationMs"] = call is null || call["durationMs"] is null ? null : call["durationMs"]?.DeepClone(),
                }));
            }
        }
        Activity? active = recentActivity.FirstOrDefault(activity => activity.Status == "running");

        double? end = latestStatus is "running" or "canceling" ? nowMs : latestCompletedAt;
        double? elapsedMs = double.IsFinite(latestStartedAt) && end is { } finished ? Math.Max(0, finished - latestStartedAt) : null;

        string phase = "", phaseDetail = "", retryError = "";
        double? phaseElapsedMs = null;
        double retryCount = 0;
        JsonObject? retrySummary = null;
        double activeSubagentCount = 0;

        if (latestStatus == "running")
        {
            var turnSteps = steps.Where(step => step.StepIndex >= latestStart).ToList();
            TranscriptStep? lastStep = turnSteps.Count > 0 ? turnSteps[^1] : null;
            int turnErrorSteps = turnSteps.Count(step => step.Type == "ERROR_MESSAGE");
            List<Generation> turnGenerations = (database?.Generations ?? Enumerable.Empty<Generation>())
                .Where(generation => generation.StepIndices.Any(index => index >= latestStart)).ToList();
            Generation? lastGeneration = turnGenerations.Count > 0 ? turnGenerations[^1] : null;
            double lastGenerationMaxStep = lastGeneration is { StepIndices.Length: > 0 } ? lastGeneration.StepIndices.Max() : -1;
            bool hasFinishedPlannerAfterGeneration = lastStep is { } plannerStep && plannerStep.Type == "PLANNER_RESPONSE"
                && plannerStep.StepIndex > lastGenerationMaxStep && Js.Truthy(StringNode(plannerStep.Content));
            bool generationHasRetry = lastGeneration is not null && !hasFinishedPlannerAfterGeneration
                && (lastGeneration.Retries > 0 || lastGeneration.RetryErrors.Count > 0 || lastGeneration.Error.Length > 0);
            JsonElement? matchedExecution = MatchesTurnExecution(latest, execution, conversationId, steps) ? execution : null;
            JsonElement? live = Prop(matchedExecution, "live") is { ValueKind: JsonValueKind.Object } liveState ? liveState : null;
        JsonElement? activeSubagents = Prop(matchedExecution, "activeSubagents") is { ValueKind: JsonValueKind.Array } agents ? agents : null;
        int subagentCount = activeSubagents?.GetArrayLength() ?? 0;

        StepTimes? lastTiming = lastStep is { } last && database is not null && double.IsFinite(last.StepIndex)
            ? database.Times.GetValueOrDefault(last.StepIndex)
            : null;
        double lastToolEnd = double.NegativeInfinity;
        if (latest?["toolCalls"] is JsonArray toolCalls)
        {
            foreach (var call in toolCalls)
            {
                double parsed = Js.DateParse(Js.Text(call?["completedAtIso"])) ?? double.NaN;
                if (double.IsFinite(parsed)) lastToolEnd = parsed;
            }
        }
        double? lastStepMs = lastTiming?.CompletedMs ?? lastTiming?.FinishedMs ?? lastTiming?.CreatedMs
            ?? (lastStep is { } dated && dated.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null);
        double waitSinceMs = double.NegativeInfinity;
        foreach (double candidate in new[] { latestStartedAt, double.IsFinite(lastToolEnd) ? lastToolEnd : double.NaN, lastStepMs ?? double.NaN })
        {
            if (double.IsFinite(candidate) && candidate > waitSinceMs) waitSinceMs = candidate;
        }

        double? ElapsedSince(double? since) => since is { } value && double.IsFinite(value) ? Math.Max(0, nowMs - value) : null;
        bool executionStatusIs(double status) => Num(Prop(matchedExecution, "status")) == status;

        if (executionStatusIs(1) && subagentCount > 0)
        {
            phase = "subagent";
            activeSubagentCount = subagentCount;
            phaseDetail = subagentCount == 1 ? Js.Trim(Node(Prop(activeSubagents!.Value[0], "title")) is { } title ? Stringify(title) : "") : subagentCount.ToString();
            phaseElapsedMs = ElapsedSince(waitSinceMs);
        }
        else if (executionStatusIs(1) && Prop(matchedExecution, "notFullyIdle") is { ValueKind: JsonValueKind.True })
        {
            phase = "background";
            phaseElapsedMs = ElapsedSince(waitSinceMs);
        }
        else if (Js.Truthy(Node(Prop(live, "waiting"))))
        {
            phase = "waiting";
            phaseDetail = FirstTruthy([Node(Prop(live, "toolName")), active?.Node["label"]]) is { } tool ? Stringify(tool) : "";
            phaseElapsedMs = ElapsedSince(waitSinceMs);
        }
        else if (live is not null && LastCase(live) is not ("plannerResponse" or "userInput" or "errorMessage")
            && Num(Prop(live, "lastStatus")) == 2 && Js.Truthy(Node(Prop(live, "toolName"))))
        {
            phase = "tool";
            phaseDetail = FirstTruthy([active?.Node["label"], Node(Prop(live, "toolName"))]) is { } tool ? Stringify(tool) : "";
            phaseElapsedMs = active?.StartedAtMs is { } activityStart ? Math.Max(0, nowMs - activityStart) : ElapsedSince(waitSinceMs);
        }
        else if (active is not null && live is null)
        {
            phase = "tool";
            phaseDetail = active.Label;
            phaseElapsedMs = ElapsedSince(active.StartedAtMs);
        }
        else if (LastCase(live) == "plannerResponse" && Js.Truthy(Node(Prop(live, "hasResponse"))) && Num(Prop(live, "toolCallCount")) == 0)
        {
            phase = "streaming";
            phaseElapsedMs = ElapsedSince(waitSinceMs);
        }
        else if (LastCase(live) == "errorMessage"
            || Js.Truthy(Node(Prop(live, "genError")))
            || (live is null && (lastStep?.Type == "ERROR_MESSAGE" || generationHasRetry))
            || (live is not null && !Js.Truthy(Node(Prop(live, "hasThinking"))) && !Js.Truthy(Node(Prop(live, "hasResponse")))
                && (lastStep?.Type == "ERROR_MESSAGE" || generationHasRetry)))
        {
            phase = "retrying";
            var generationErrors = lastGeneration?.RetryErrors.Where(error => error.Length > 0).ToList() ?? new List<string>();
            retryCount = Math.Max(turnErrorSteps, Math.Max(lastGeneration?.Retries ?? 0, Math.Max(generationErrors.Count, 1)));
            string? lastStepError = lastStep?.Type == "ERROR_MESSAGE" ? lastStep.GetValueOrDefault().Content : null;
            retryError = FirstTruthy(
            [
                Node(Prop(live, "errorText")), Node(Prop(live, "genError")), StringNode(lastStepError),
                StringNode(generationErrors.Count > 0 ? generationErrors[^1] : null), StringNode(lastGeneration?.Error),
                StringNode(LastErrorContent(turnSteps)),
            ]) is { } reason ? Stringify(reason) : "";
            retrySummary = ClassifyRetryReason(retryError);
            StepTimes? errorTiming = lastStep is { } errored && database is not null && double.IsFinite(errored.StepIndex) ? database.Times.GetValueOrDefault(errored.StepIndex) : null;
            double? sinceMs = errorTiming?.CreatedMs
                ?? (lastStep is { } erroredDate && erroredDate.CreatedAt is { } errorCreatedAt ? Js.DateParse(errorCreatedAt) : null)
                ?? latestStartedAt;
            phaseElapsedMs = ElapsedSince(sinceMs);
        }
        else if (LastCase(live) == "plannerResponse" && Js.Truthy(Node(Prop(live, "hasThinking"))) && !Js.Truthy(Node(Prop(live, "hasResponse"))))
        {
            phase = "thinking";
            phaseDetail = "thinking";
            phaseElapsedMs = ElapsedSince(waitSinceMs);
        }
        else if (active is not null)
        {
            phase = "tool";
            phaseDetail = active.Label;
            phaseElapsedMs = ElapsedSince(active.StartedAtMs);
        }
        else
        {
            bool hasVisibleSignal = (lastTiming?.ViewableMs is { } viewable && double.IsFinite(viewable))
                || (lastStep is { } shown && Js.Truthy(StringNode(shown.Content)));
            bool neverFinished = !(lastTiming?.FinishedMs is { } finishMs && double.IsFinite(finishMs));
            bool hasToolCalls = lastStep?.ToolCalls is { ValueKind: JsonValueKind.Array } plannerToolCalls && plannerToolCalls.GetArrayLength() > 0;
            bool isStreaming = live is null && lastStep?.Type == "PLANNER_RESPONSE" && !hasToolCalls && hasVisibleSignal && neverFinished;
            if (isStreaming)
            {
                phase = "streaming";
                phaseElapsedMs = ElapsedSince(lastTiming?.ViewableMs ?? lastTiming?.CreatedMs ?? latestStartedAt);
            }
            else
            {
                phase = "thinking";
                phaseDetail = live is not null ? "waiting-model" : "";
                phaseElapsedMs = ElapsedSince(waitSinceMs);
            }
        }
        }

        int completedCount = tasks.Count(task => Js.Text(task?["status"]) == "complete");
        return new JsonObject
        {
            ["tasks"] = tasks,
            ["completed"] = completedCount,
            ["total"] = tasks.Count,
            ["percent"] = tasks.Count > 0 ? Js.Num(Js.Round(completedCount / (double)tasks.Count * 100)) : null,
            ["title"] = Js.Text(boundary?["TaskName"]) ?? "",
            ["current"] = Js.Text(boundary?["TaskStatus"]) ?? active?.Label ?? "",
            ["status"] = latestStatus.Length > 0 ? latestStatus : "idle",
            ["source"] = source,
            ["updatedAtMs"] = Js.Num(updatedAtMs),
            ["startedAtMs"] = double.IsFinite(latestStartedAt) ? Js.Num(latestStartedAt) : null,
            ["toolCount"] = recentCallCount,
            ["recentActivity"] = new JsonArray(recentActivity.Select(activity =>
            {
                var entry = (JsonObject)activity.Node.DeepClone();
                entry.Remove("startedAtMs");
                return (JsonNode)entry;
            }).ToArray()),
            ["elapsedMs"] = Js.Num(elapsedMs),
            ["phase"] = phase,
            ["phaseDetail"] = phaseDetail,
            ["phaseElapsedMs"] = Js.Num(phaseElapsedMs),
            ["retryCount"] = Js.Num(retryCount),
            ["retryError"] = retryError,
            ["retrySummary"] = retrySummary,
            ["activeSubagentCount"] = Js.Num(activeSubagentCount),
            ["stale"] = double.IsFinite(latestStartedAt) && updatedAtMs is { } updated && updated < latestStartedAt,
        };
    }

    private static string? LastCase(JsonElement? live) => Prop(live, "lastCase") is { ValueKind: JsonValueKind.String } lastCase ? lastCase.GetString() : null;

    private static string? LastErrorContent(List<TranscriptStep> turnSteps)
    {
        for (int index = turnSteps.Count - 1; index >= 0; index--)
        {
            if (turnSteps[index].Type == "ERROR_MESSAGE") return turnSteps[index].Content;
        }
        return null;
    }

    private static JsonNode? StringNode(string? value) => value;

    /// <summary>JSON 值 → 节点；缺失时为 null。</summary>
    private static JsonNode? Node(JsonElement? element) => element is { } value ? JsonSerializer.SerializeToNode(value, Js.Json) : null;

    private static JsonNode? FirstTruthy(JsonNode?[] values)
    {
        foreach (var value in values)
        {
            if (Js.Truthy(value)) return value;
        }
        return null;
    }

    /// <summary>按 JS 的 String() 规则把标量转成文本。</summary>
    private static string Stringify(JsonNode? node) => Js.String(node);

    private static JsonElement? Prop(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var property) ? property : null;

    private static double? Num(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Number } && element.Value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private static bool IsInteger(double value) => double.IsFinite(value) && Math.Truncate(value) == value;
}
