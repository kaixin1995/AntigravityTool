using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>会话全文搜索的参数（移植上游 searchTranscripts 的 options）。</summary>
internal sealed class TranscriptSearchOptions
{
    public string Scope { get; init; } = "all";
    public string AppDataDir { get; init; } = "";
    public IReadOnlyList<string>? ConversationIds { get; init; }
    public IReadOnlyList<string>? ExcludeIds { get; init; }
    public int? MaxConversations { get; init; }
    public int? MaxResults { get; init; }
    public int? MaxPerConversation { get; init; }
    public int? MaxFileBytes { get; init; }
    public int? TailBytes { get; init; }
}

/// <summary>在本地所有会话记录里搜索文字与代码片段（移植上游 transcript-search.mjs），只读。</summary>
internal static class TranscriptSearch
{
    private const long DefaultMaxFileBytes = 8 * 1024 * 1024;
    private const long DefaultTailBytes = 4 * 1024 * 1024;

    private static readonly Regex ValidId = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex Fence = new(@"```[^\n]*\n([\s\S]*?)```", RegexOptions.Compiled);
    private static readonly Regex UserRequest = new(@"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>", RegexOptions.Compiled);
    private static readonly Regex Interrupted = new(@"^Error: The stream was interrupted", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RunCommand = new("run_command", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRuns = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex NonAscii = new(@"[^\x00-\x7f]", RegexOptions.Compiled);
    private const string CommandOutputMarker = "Command output:";

    private sealed record Candidate(string Kind, string Text, string CopyText);

    private sealed record Entry(string Id, string FilePath, double MtimeMs, long Size);

    public static bool IsValidConversationId(string? id) => id is not null && ValidId.IsMatch(id);

    public static JsonObject Search(string? query, TranscriptSearchOptions options)
    {
        string rawQuery = Js.Trim(query ?? "");
        string scope = options.Scope is "text" or "code" ? options.Scope : "all";
        JsonObject Empty() => new() { ["query"] = rawQuery, ["scope"] = scope, ["results"] = new JsonArray(), ["scannedConversations"] = 0, ["truncated"] = false };
        if (rawQuery.Length == 0 || (!NonAscii.IsMatch(rawQuery) && rawQuery.Length < 2)) return Empty();

        string appDataDir = options.AppDataDir;
        string brainDirectory = Path.Combine(appDataDir, "brain");
        if (!Directory.Exists(brainDirectory)) return Empty();

        int maxConversations = options.MaxConversations is { } conversations && conversations > 0 ? conversations : 250;
        int maxResults = options.MaxResults is { } resultsLimit && resultsLimit > 0 ? Math.Min(100, resultsLimit) : 40;
        int maxPerConversation = options.MaxPerConversation is { } perConversation && perConversation > 0 ? perConversation : 3;
        long maxFileBytes = options.MaxFileBytes is { } fileBytes && fileBytes > 0 ? fileBytes : DefaultMaxFileBytes;
        long tailBytes = options.TailBytes is { } tail && tail > 0 ? tail : DefaultTailBytes;
        var excluded = new HashSet<string>((options.ExcludeIds ?? Array.Empty<string>()).Where(IsValidConversationId), StringComparer.Ordinal);

        string TranscriptPath(string id) => Path.Combine(brainDirectory, id, ".system_generated", "logs", "transcript.jsonl");
        var entries = new List<Entry>();
        bool truncated = false;
        if (options.ConversationIds is not null)
        {
            foreach (string id in options.ConversationIds.Where(IsValidConversationId).Distinct(StringComparer.Ordinal).Take(500))
            {
                if (excluded.Contains(id)) continue;
                string filePath = TranscriptPath(id);
                var info = new FileInfo(filePath);
                if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0 || info.Length == 0) continue;
                entries.Add(new Entry(id, filePath, MtimeMs(info), info.Length));
            }
            entries = entries.OrderByDescending(entry => entry.MtimeMs).ToList();
            if (entries.Count > maxConversations)
            {
                entries = entries.Take(maxConversations).ToList();
                truncated = true;
            }
        }
        else
        {
            var all = new List<Entry>();
            foreach (var directory in Directory.GetDirectories(brainDirectory))
            {
                string name = Path.GetFileName(directory);
                if (!IsValidConversationId(name) || excluded.Contains(name)) continue;
                string filePath = TranscriptPath(name);
                var info = new FileInfo(filePath);
                if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0 || info.Length == 0) continue;
                all.Add(new Entry(name, filePath, MtimeMs(info), info.Length));
            }
            all = all.OrderByDescending(entry => entry.MtimeMs).ToList();
            if (all.Count > maxConversations)
            {
                entries = all.Take(maxConversations).ToList();
                truncated = true;
            }
            else
            {
                entries = all;
            }
        }

        string needleLower = rawQuery.ToLowerInvariant();
        var results = new JsonArray();
        int scannedConversations = 0;
        foreach (var entry in entries)
        {
            if (results.Count >= maxResults)
            {
                truncated = true;
                break;
            }
            scannedConversations++;
            string content;
            try
            {
                content = ReadTranscriptTail(entry.FilePath, entry.Size, maxFileBytes, tailBytes);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            if (content.Length == 0 || !content.ToLowerInvariant().Contains(needleLower, StringComparison.Ordinal)) continue;

            string[] lines = content.Split('\n');
            int turnNumber = 0;
            double stepIndexStart = 0;
            string fallbackTitle = "";
            var conversationMatches = new List<JsonObject>();
            for (int index = 0; index < lines.Length; index++)
            {
                string line = lines[index];
                var trimmed = line.AsSpan().Trim();
                if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}') continue;
                bool userInputHint = line.Contains("\"USER_INPUT\"", StringComparison.Ordinal);
                bool matchHint = line.ToLowerInvariant().Contains(needleLower, StringComparison.Ordinal);
                if (!userInputHint && !matchHint) continue;

                JsonElement step;
                try
                {
                    step = JsonDocument.Parse(line).RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }
                if (step.ValueKind == JsonValueKind.Object && StringProperty(step, "type") == "USER_INPUT")
                {
                    string prompt = ExtractUserPrompt(StringProperty(step, "content"));
                    if (prompt.Length > 0 && !Interrupted.IsMatch(prompt))
                    {
                        turnNumber++;
                        stepIndexStart = NumberProperty(step, "step_index") is { } stepIndex && IsInteger(stepIndex) ? stepIndex : 0;
                        if (fallbackTitle.Length == 0) fallbackTitle = Js.Slice(prompt.Split('\n')[0], 0, 80);
                    }
                }
                if (!matchHint) continue;

                List<Candidate> candidates = ExtractCandidates(step, needleLower, scope);
                if (candidates.Count == 0) continue;
                SnippetResult? built = BuildSnippet(candidates[0].Text, needleLower, 200);
                if (built is null) continue;
                string? createdAt = StringProperty(step, "created_at");
                double? createdAtMs = !string.IsNullOrEmpty(createdAt) ? Js.DateParse(createdAt) : null;
                double stepIndexValue = NumberProperty(step, "step_index") is { } value && IsInteger(value) ? value : stepIndexStart;
                conversationMatches.Add(new JsonObject
                {
                    ["conversationId"] = entry.Id,
                    ["fallbackTitle"] = fallbackTitle.Length > 0 ? fallbackTitle : "会话",
                    ["turnNumber"] = turnNumber != 0 ? turnNumber : 1,
                    ["stepIndexStart"] = Js.Num(stepIndexStart),
                    ["stepIndex"] = Js.Num(stepIndexValue),
                    ["kind"] = candidates[0].Kind,
                    ["snippet"] = built.Value.Snippet,
                    ["matchIndex"] = built.Value.MatchIndex,
                    ["matchLength"] = built.Value.MatchLength,
                    ["copyText"] = candidates[0].CopyText,
                    ["timestampMs"] = Js.Num(createdAtMs is { } created && double.IsFinite(created) ? created : Js.Round(entry.MtimeMs)),
                });
            }

            if (conversationMatches.Count > 0)
            {
                foreach (var item in conversationMatches.Skip(Math.Max(0, conversationMatches.Count - maxPerConversation)).Reverse())
                {
                    if (results.Count >= maxResults)
                    {
                        truncated = true;
                        break;
                    }
                    results.Add(item);
                }
            }
        }

        return new JsonObject
        {
            ["query"] = rawQuery,
            ["scope"] = scope,
            ["results"] = results,
            ["scannedConversations"] = scannedConversations,
            ["truncated"] = truncated,
        };
    }

    private static double MtimeMs(FileInfo info) => (info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

    private static bool IsInteger(double value) => double.IsFinite(value) && Math.Truncate(value) == value;

    private static string StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static double? NumberProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) ? number : null;

    private static string ExtractUserPrompt(string? content)
    {
        string text = content ?? "";
        Match request = UserRequest.Match(text);
        return Js.Trim(request.Success ? request.Groups[1].Value : text);
    }

    /// <summary>文件不大时整份读取；太大时只读末尾一段，并丢掉被截断的第一行。</summary>
    private static string ReadTranscriptTail(string filePath, long size, long maxFileBytes, long tailBytes)
    {
        if (size <= maxFileBytes) return File.ReadAllText(filePath);
        long length = Math.Min(size, tailBytes);
        long offset = Math.Max(0, size - length);
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[length];
        int filled = 0;
        while (filled < buffer.Length)
        {
            int read = stream.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0) break;
            filled += read;
        }
        string chunk = Encoding.UTF8.GetString(buffer, 0, filled);
        if (offset == 0) return chunk;
        int newline = chunk.IndexOf('\n');
        return newline >= 0 ? chunk[(newline + 1)..] : chunk;
    }

    private readonly record struct SnippetResult(string Snippet, int MatchIndex, int MatchLength);

    /// <summary>从命中位置附近截一小段可读文本。</summary>
    private static SnippetResult? BuildSnippet(string? source, string needleLower, int maxChars = 200)
    {
        string clean = Js.Trim(WhitespaceRuns.Replace((source ?? "").Replace("\r\n", "\n"), " "));
        if (clean.Length == 0) return null;
        int index = clean.ToLowerInvariant().IndexOf(needleLower, StringComparison.Ordinal);
        if (index < 0) return null;
        int half = Math.Max(24, (maxChars - needleLower.Length) / 2);
        int start = Math.Max(0, index - half);
        int end = Math.Min(clean.Length, start + maxChars);
        if (end - start < maxChars && start > 0) start = Math.Max(0, end - maxChars);
        string prefix = start > 0 ? "…" : "";
        string suffix = end < clean.Length ? "…" : "";
        return new SnippetResult(prefix + clean.Substring(start, end - start) + suffix, prefix.Length + (index - start), needleLower.Length);
    }

    private static string ParseToolArgString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return "";
        string text = value.GetString()!;
        if (!text.StartsWith('"') || text.Length < 2 || text[^1] != '"' || text.AsSpan().ContainsAny('\r', '\n')) return text;
        try
        {
            return Js.String(JsonSerializer.SerializeToNode(JsonDocument.Parse(text).RootElement.Clone(), Js.Json));
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static bool Includes(string text, string needleLower) => text.ToLowerInvariant().Contains(needleLower, StringComparison.Ordinal);

    private static List<Candidate> ExtractCandidates(JsonElement step, string needleLower, string scope)
    {
        var output = new List<Candidate>();
        if (step.ValueKind != JsonValueKind.Object) return output;
        bool wantText = scope is "all" or "text";
        bool wantCode = scope is "all" or "code";
        string type = StringProperty(step, "type");

        if (type == "USER_INPUT")
        {
            string prompt = ExtractUserPrompt(StringProperty(step, "content"));
            if (prompt.Length == 0 || Interrupted.IsMatch(prompt)) return output;
            if (wantCode)
            {
                foreach (Match match in Fence.Matches(prompt))
                {
                    string block = Js.Trim(match.Groups[1].Value);
                    if (block.Length > 0 && Includes(block, needleLower)) output.Add(new Candidate("code", block, Js.Slice(block, 0, 600)));
                }
            }
            if (wantText && Includes(prompt, needleLower)) output.Add(new Candidate("prompt", prompt, ""));
            return output;
        }

        if (type == "PLANNER_RESPONSE")
        {
            if (wantCode && step.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in toolCalls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object) continue;
                    string name = StringProperty(call, "name");
                    if (!RunCommand.IsMatch(name)) continue;
                    string command = Js.Trim(call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object && args.TryGetProperty("CommandLine", out var commandLine)
                        ? ParseToolArgString(commandLine)
                        : "");
                    if (command.Length > 0 && Includes(command, needleLower)) output.Add(new Candidate("command", command, Js.Slice(command, 0, 600)));
                }
            }
            string content = StringProperty(step, "content");
            if (content.Length > 0)
            {
                if (wantCode)
                {
                    foreach (Match match in Fence.Matches(content))
                    {
                        string block = Js.Trim(match.Groups[1].Value);
                        if (block.Length > 0 && Includes(block, needleLower)) output.Add(new Candidate("code", block, Js.Slice(block, 0, 600)));
                    }
                }
                if (wantText && Includes(content, needleLower)) output.Add(new Candidate("response", content, ""));
            }
            return output;
        }

        if (type == "GENERIC" && wantCode)
        {
            string raw = StringProperty(step, "content");
            if (raw.Length == 0 || !Includes(raw, needleLower)) return output;
            int marker = raw.IndexOf(CommandOutputMarker, StringComparison.Ordinal);
            string body = Js.Trim(marker >= 0 ? raw[(marker + CommandOutputMarker.Length)..] : raw);
            if (body.Length > 0 && Includes(body, needleLower)) output.Add(new Candidate("output", body, Js.Slice(body, 0, 600)));
        }
        return output;
    }
}
