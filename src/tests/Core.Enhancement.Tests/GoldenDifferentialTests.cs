using System.Text.Json.Nodes;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Tests;

/// <summary>
/// 与上游 JavaScript 实现的差分对照：设置 AGY_GOLDEN_DIR 指向 Golden/upstream-golden.mjs 生成的样本目录时才执行。
/// 对本机每一个真实会话，C# 移植版解析出的状态必须与上游逐字段一致。
/// </summary>
public class GoldenDifferentialTests
{
    private static string? GoldenDirectory => Environment.GetEnvironmentVariable("AGY_GOLDEN_DIR");

    private static string AppDataDirectory =>
        Environment.GetEnvironmentVariable("AGY_APP_DATA_DIR") ?? Core.Enhancement.EnhancementPaths.AntigravityDataDirectory();

    private static JsonNode Load(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(GoldenDirectory!, name)))!;

    [Fact]
    public void Session_state_matches_upstream_for_every_local_conversation()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        var parser = new SessionParser(new ConversationDatabaseReader(), Now);
        var index = Load("_index.json");
        int compared = 0;
        var failures = new List<string>();
        foreach (var idNode in index["ids"]!.AsArray())
        {
            string id = idNode!.GetValue<string>();
            string file = Path.Combine(GoldenDirectory!, id + ".state.json");
            if (!File.Exists(file)) continue;
            JsonNode expected = JsonNode.Parse(File.ReadAllText(file))!;
            JsonObject actual = parser.Parse(id, includeSessions: false, strict: true, execution: null, AppDataDirectory);
            compared++;
            List<string> differences = JsonCompare.Diff(expected, actual, "");
            if (differences.Count > 0)
                failures.Add($"{id}: {differences.Count} 处差异（共 {expected["requests"]!.AsArray().Count} 次请求）\n  " + string.Join("\n  ", differences.Take(12)));
        }

        Assert.True(compared > 0, "没有可比较的样本");
        Assert.True(failures.Count == 0, string.Join("\n\n", failures));
    }

    [Fact]
    public void Recent_sessions_match_upstream()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        var parser = new SessionParser(new ConversationDatabaseReader(), Now);
        List<string> differences = JsonCompare.Diff(Load("_sessions.json"), parser.ListRecentConversations(AppDataDirectory), "");
        Assert.True(differences.Count == 0, string.Join("\n  ", differences.Take(20)));
    }

    [Fact]
    public void Usage_dashboard_matches_upstream()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        var database = new ConversationDatabaseReader();
        var dashboard = new UsageDashboard(database, Now);
        JsonObject expected = (JsonObject)Load("_dashboard.json");
        expected.Remove("updatedAtMs");
        JsonObject actual = dashboard.Build(AppDataDirectory, force: true);
        actual.Remove("updatedAtMs");
        List<string> differences = JsonCompare.Diff(expected, actual, "");
        Assert.True(differences.Count == 0, string.Join("\n  ", differences.Take(20)));
    }

    [Fact]
    public void Subagent_summaries_match_upstream()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        var parser = new SessionParser(new ConversationDatabaseReader(), Now);
        var failures = new List<string>();
        int compared = 0;
        foreach (string file in Directory.GetFiles(GoldenDirectory!, "*.subagent.json").OrderBy(file => file, StringComparer.Ordinal))
        {
            string id = Path.GetFileName(file)[..^".subagent.json".Length];
            JsonObject parsed = parser.Parse(id, includeSessions: false, strict: true, execution: null, AppDataDirectory);
            JsonObject? actual = Subagents.SummarizeSession(parsed, Pricing.DefaultRates(), "standard");
            List<string> differences = JsonCompare.Diff(JsonNode.Parse(File.ReadAllText(file)), actual, "");
            compared++;
            if (differences.Count > 0) failures.Add($"{id}: " + string.Join("; ", differences.Take(8)));
        }

        Assert.True(compared > 0, "没有可比较的样本");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Quota_estimates_match_upstream()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        string quotaFile = Path.Combine(GoldenDirectory!, "_quota.json");
        if (!File.Exists(quotaFile)) return;
        JsonObject golden = (JsonObject)JsonNode.Parse(File.ReadAllText(quotaFile))!;
        double now = golden["now"]!.GetValue<double>();
        double snapshotAt = golden["snapshotAt"]!.GetValue<double>();
        double laterAt = golden["laterAt"]!.GetValue<double>();

        string directory = TestSupport.NewTempDirectory();
        try
        {
            var tracker = new QuotaTracker(directory, () => now);
            JsonArray requests = new UsageDashboard(new ConversationDatabaseReader(), Now).Build(AppDataDirectory, force: true)["requests"]!.AsArray();
            JsonArray rates = Pricing.DefaultRates();
            var failures = new List<string>();
            foreach (var runNode in golden["runs"]!.AsArray())
            {
                JsonObject run = (JsonObject)runNode!;
                string scope = run["scope"]!.GetValue<string>();
                string? accountKey = scope.Length > 0 ? scope : null;
                JsonObject firstReply = tracker.Observe(QuotaGroups(snapshotAt, 0), requests, rates, snapshotAt, accountKey, 0, "promo");
                JsonObject laterReply = tracker.Observe(QuotaGroups(snapshotAt, 0.2), requests, rates, laterAt, accountKey, 0, "promo");
                foreach (var (name, expected, actual) in new (string, JsonNode?, JsonNode?)[]
                {
                    ("first", run["first"], firstReply),
                    ("later", run["later"], laterReply),
                    ("samples", run["samples"], tracker.Samples(accountKey, laterAt)),
                    ("timeline", run["timeline"], tracker.TimelineJson()),
                })
                {
                    List<string> differences = JsonCompare.Diff(expected, actual, "");
                    if (differences.Count > 0) failures.Add($"scope={scope} {name}: " + string.Join("; ", differences.Take(8)));
                }
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            TestSupport.DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Search_results_match_upstream()
    {
        if (string.IsNullOrEmpty(GoldenDirectory)) return;
        string searchFile = Path.Combine(GoldenDirectory!, "_search.json");
        if (!File.Exists(searchFile)) return;
        JsonObject golden = (JsonObject)JsonNode.Parse(File.ReadAllText(searchFile))!;
        string query = golden["query"]!.GetValue<string>();
        var ids = golden["ids"]!.AsArray().Select(node => node!.GetValue<string>()).ToList();

        JsonObject Scoped(string needle, string scope) => TranscriptSearch.Search(needle, new TranscriptSearchOptions
        {
            AppDataDir = AppDataDirectory,
            ConversationIds = ids,
            Scope = scope,
        });

        var failures = new List<string>();
        foreach (var (name, expected, actual) in new (string, JsonNode?, JsonNode?)[]
        {
            ("scoped", golden["scoped"], Scoped(query, "all")),
            ("codeOnly", golden["codeOnly"], Scoped(query, "code")),
            ("missing", golden["missing"], Scoped("zz-no-such-needle-9911", "all")),
        })
        {
            List<string> differences = JsonCompare.Diff(expected, actual, "");
            if (differences.Count > 0) failures.Add($"{name}: " + string.Join("; ", differences.Take(8)));
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>与样本生成脚本相同的额度快照：Gemini 的 5 小时与周额度、Claude 的 5 小时额度。</summary>
    private static JsonArray QuotaGroups(double snapshotAt, double usedUp)
    {
        JsonObject Bucket(string id, string window, double fraction, double? resetTimeMs) => new()
        {
            ["bucketId"] = id,
            ["window"] = window,
            ["remainingFraction"] = Js.Num(Math.Max(0, fraction - usedUp)),
            ["resetTimeMs"] = Js.Num(resetTimeMs),
        };
        return
        [
            new JsonObject { ["displayName"] = "Gemini", ["buckets"] = new JsonArray(Bucket("gemini-5h", "5h", 0.82, snapshotAt + 1000 * 60 * 60 * 3)) },
            new JsonObject { ["displayName"] = "Gemini", ["buckets"] = new JsonArray(Bucket("gemini-weekly", "weekly", 0.64, snapshotAt + 1000 * 60 * 60 * 24 * 4)) },
            new JsonObject { ["displayName"] = "Claude", ["buckets"] = new JsonArray(Bucket("claude-5h", "5h", 1, null)) },
        ];
    }
}

/// <summary>按 JSON 语义比较两份数据：缺失的键等同于 null，数字允许浮点级的误差。</summary>
internal static class JsonCompare
{
    public static List<string> Diff(JsonNode? expected, JsonNode? actual, string path)
    {
        var differences = new List<string>();
        Walk(expected, actual, path, differences);
        return differences;
    }

    private static void Walk(JsonNode? expected, JsonNode? actual, string path, List<string> differences)
    {
        if (differences.Count >= 400) return;
        double? expectedNumber = Number(expected);
        double? actualNumber = Number(actual);
        if (expectedNumber is not null || actualNumber is not null)
        {
            if (expectedNumber is null || actualNumber is null || !NearlyEqual(expectedNumber.Value, actualNumber.Value))
                differences.Add($"{path}: 上游 {Show(expected)}，移植 {Show(actual)}");
            return;
        }

        if (expected is JsonObject expectedObject)
        {
            if (actual is not JsonObject actualObject)
            {
                differences.Add($"{path}: 上游是对象，移植 {Show(actual)}");
                return;
            }
            foreach (var key in expectedObject.Select(property => property.Key).Concat(actualObject.Select(property => property.Key)).Distinct())
            {
                Walk(expectedObject[key], actualObject[key], path + "." + key, differences);
            }
            return;
        }

        if (expected is JsonArray expectedArray)
        {
            if (actual is not JsonArray actualArray)
            {
                differences.Add($"{path}: 上游是数组，移植 {Show(actual)}");
                return;
            }
            if (expectedArray.Count != actualArray.Count)
                differences.Add($"{path}: 长度 上游 {expectedArray.Count}，移植 {actualArray.Count}");
            for (int index = 0; index < Math.Min(expectedArray.Count, actualArray.Count); index++)
                Walk(expectedArray[index], actualArray[index], $"{path}[{index}]", differences);
            return;
        }

        string? expectedValue = expected is null ? null : expected.ToJsonString();
        string? actualValue = actual is null ? null : actual.ToJsonString();
        if (expectedValue != actualValue) differences.Add($"{path}: 上游 {expectedValue ?? "缺失"}，移植 {actualValue ?? "缺失"}");
    }

    private static bool NearlyEqual(double expected, double actual) =>
        expected == actual || Math.Abs(expected - actual) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(expected), Math.Abs(actual)));

    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue(out double number)) return number;
        if (value.TryGetValue(out long integer)) return integer;
        if (value.TryGetValue(out int small)) return small;
        return null;
    }

    private static string Show(JsonNode? node) => node?.ToJsonString() is { Length: > 120 } text ? text[..120] + "…" : node?.ToJsonString() ?? "缺失";
}
