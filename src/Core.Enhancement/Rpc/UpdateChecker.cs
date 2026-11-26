using System.Net.Http;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>
/// 检查上游 agy-powertools 是否发布了新版本（移植上游 updates.mjs 的版本比较与 update-check.json 存储）。
/// 与上游的区别：增强脚本内嵌在本软件里，不能在 Antigravity 内自动安装，所以结果里的 canInstall 始终为 false，
/// 只用来提醒维护者"上游有新版，可以按维护说明重新同步脚本"。
/// </summary>
internal sealed class UpdateChecker(string directory, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, Func<double>? now = null)
{
    public const string RepositoryOwner = "WhiteBr1ck";
    public const string RepositoryName = "agy-powertools";
    private const double DefaultTtlMs = 12 * 60 * 60 * 1000;
    private static readonly Regex VersionPattern = new(@"^v?(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.Compiled);
    private static readonly Regex NumericPart = new(@"^\d+$", RegexOptions.Compiled);
    private static readonly Regex PlainVersion = new(@"^\d+\.\d+\.\d+", RegexOptions.Compiled);
    private readonly object _gate = new();

    private string StatePath => Path.Combine(directory, "update-check.json");

    private double Now() => now?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>比较两个语义化版本号：a 大返回 1、小返回 -1、相同返回 0，无法解析返回 null。</summary>
    public static int? CompareVersions(string? a, string? b)
    {
        Match x = VersionPattern.Match(Js.Trim(a ?? ""));
        Match y = VersionPattern.Match(Js.Trim(b ?? ""));
        if (!x.Success || !y.Success) return null;
        for (int index = 1; index <= 3; index++)
        {
            BigInteger left = BigInteger.Parse(x.Groups[index].Value), right = BigInteger.Parse(y.Groups[index].Value);
            if (left != right) return left > right ? 1 : -1;
        }
        bool xPre = x.Groups[4].Success, yPre = y.Groups[4].Success;
        if (!xPre && !yPre) return 0;
        if (!xPre) return 1;
        if (!yPre) return -1;

        string[] leftParts = x.Groups[4].Value.Split('.'), rightParts = y.Groups[4].Value.Split('.');
        for (int index = 0; index < Math.Max(leftParts.Length, rightParts.Length); index++)
        {
            if (index >= leftParts.Length) return -1;
            if (index >= rightParts.Length) return 1;
            if (leftParts[index] == rightParts[index]) continue;
            bool leftNumeric = NumericPart.IsMatch(leftParts[index]), rightNumeric = NumericPart.IsMatch(rightParts[index]);
            if (leftNumeric && rightNumeric) return BigInteger.Parse(leftParts[index]) > BigInteger.Parse(rightParts[index]) ? 1 : -1;
            if (leftNumeric != rightNumeric) return leftNumeric ? -1 : 1;
            return string.CompareOrdinal(leftParts[index], rightParts[index]) > 0 ? 1 : -1;
        }
        return 0;
    }

    private sealed class State
    {
        public double CheckedAtMs;
        public string LastClientVersion = "";
        public string DismissedVersion = "";
        public JsonObject? Latest;
    }

    private State Load()
    {
        try
        {
            if (!File.Exists(StatePath)) return new State();
            JsonObject? parsed = Js.ParseObjectOrNull(File.ReadAllText(StatePath));
            if (parsed is null) return new State();
            return new State
            {
                CheckedAtMs = Js.Finite(parsed["checkedAtMs"]) ?? 0,
                LastClientVersion = Js.Text(parsed["lastClientVersion"]) ?? "",
                DismissedVersion = Js.Text(parsed["dismissedVersion"]) ?? "",
                Latest = parsed["latest"] as JsonObject,
            };
        }
        catch (IOException)
        {
            return new State();
        }
        catch (UnauthorizedAccessException)
        {
            return new State();
        }
    }

    private void Save(State state)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(StatePath, new JsonObject
            {
                ["checkedAtMs"] = Js.Num(state.CheckedAtMs),
                ["lastClientVersion"] = state.LastClientVersion,
                ["dismissedVersion"] = state.DismissedVersion,
                ["latest"] = state.Latest?.DeepClone(),
            }.ToJsonString(Indented));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 状态存不下不影响返回结果
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static JsonObject? CompactLatest(JsonObject? result)
    {
        string? status = Js.Text(result?["status"]);
        if (result is null || status is not ("available" or "current")) return null;
        string? notes = Js.Text(result["notes"]);
        return new JsonObject
        {
            ["status"] = status,
            ["version"] = Js.Text(result["version"]) ?? "",
            ["releaseUrl"] = Js.Text(result["releaseUrl"]) ?? "",
            ["notes"] = notes is null ? "" : Js.Slice(notes, 0, 12000),
            ["canInstall"] = Js.Truthy(result["canInstall"]),
        };
    }

    private JsonObject FormatReply(State state, string currentVersion, bool cached, bool clientUpgraded = false)
    {
        JsonObject? latest = state.Latest;
        if (latest is not null && Js.Truthy(latest["version"]) && currentVersion.Length > 0 && CompareVersions(currentVersion, Js.Text(latest["version"])) is { } comparison && comparison >= 0)
        {
            latest = (JsonObject)latest.DeepClone();
            latest["status"] = "current";
        }
        string? latestStatus = Js.Text(latest?["status"]);
        string status = latestStatus == "available" ? "available" : latestStatus == "current" ? "current" : "idle";
        string dismissedVersion = state.DismissedVersion.Length > 0 && currentVersion.Length > 0 && CompareVersions(currentVersion, state.DismissedVersion) is { } dismissed && dismissed >= 0
            ? ""
            : state.DismissedVersion;
        return new JsonObject
        {
            ["status"] = status,
            ["currentVersion"] = currentVersion,
            ["version"] = Js.Text(latest?["version"]) ?? "",
            ["releaseUrl"] = Js.Text(latest?["releaseUrl"]) ?? "",
            ["notes"] = Js.Text(latest?["notes"]) ?? "",
            ["canInstall"] = Js.Truthy(latest?["canInstall"]) && status == "available",
            ["dismissedVersion"] = dismissedVersion,
            ["checkedAtMs"] = Js.Num(state.CheckedAtMs),
            ["lastClientVersion"] = state.LastClientVersion,
            ["clientUpgraded"] = clientUpgraded,
            ["cached"] = cached,
        };
    }

    public JsonObject Snapshot(string currentVersion)
    {
        lock (_gate) return FormatReply(Load(), currentVersion, cached: true);
    }

    public JsonObject RecordResult(JsonObject? result, string currentVersion, string clientVersion = "")
    {
        lock (_gate)
        {
            State state = Load();
            JsonObject? nextLatest = CompactLatest(result);
            if (nextLatest is not null)
            {
                state.CheckedAtMs = Now();
                state.Latest = nextLatest;
            }
            if (clientVersion.Length > 0) state.LastClientVersion = Js.Slice(Js.Trim(clientVersion), 0, 40);
            if (state.DismissedVersion.Length > 0 && currentVersion.Length > 0 && CompareVersions(currentVersion, state.DismissedVersion) is { } dismissed && dismissed >= 0)
                state.DismissedVersion = "";
            Save(state);
            return FormatReply(state, currentVersion, cached: false);
        }
    }

    public JsonObject Dismiss(string? version, string currentVersion = "")
    {
        lock (_gate)
        {
            State state = Load();
            string clean = Regex.Replace(Js.Trim(version ?? ""), @"^v", "", RegexOptions.IgnoreCase);
            state.DismissedVersion = PlainVersion.IsMatch(clean) ? clean : "";
            Save(state);
            return FormatReply(state, currentVersion, cached: true);
        }
    }

    /// <summary>自动检查：按 12 小时的间隔节流；限流时略作退避，且不清掉之前已知的可用更新。</summary>
    public async Task<JsonObject> AutoCheckAsync(string currentVersion, string clientVersion = "", bool force = false, bool autoEnabled = true, CancellationToken ct = default)
    {
        string cleanClient = Js.Slice(Js.Trim(clientVersion), 0, 40);
        bool shouldFetch, clientUpgraded;
        lock (_gate)
        {
            State state = Load();
            clientUpgraded = cleanClient.Length > 0 && state.LastClientVersion.Length > 0 && cleanClient != state.LastClientVersion;
            if (state.Latest is not null && Js.Truthy(state.Latest["version"]) && currentVersion.Length > 0
                && CompareVersions(currentVersion, Js.Text(state.Latest["version"])) is { } known && known >= 0)
            {
                state.Latest["status"] = "current";
            }
            if (state.DismissedVersion.Length > 0 && currentVersion.Length > 0
                && CompareVersions(currentVersion, state.DismissedVersion) is { } dismissed && dismissed >= 0)
            {
                state.DismissedVersion = "";
            }

            double timestamp = Now();
            double elapsed = state.CheckedAtMs != 0 ? timestamp - state.CheckedAtMs : double.PositiveInfinity;
            shouldFetch = force || (autoEnabled && (state.CheckedAtMs == 0 || elapsed >= DefaultTtlMs || clientUpgraded));
            if (!shouldFetch)
            {
                if (cleanClient.Length > 0 && state.LastClientVersion != cleanClient)
                {
                    state.LastClientVersion = cleanClient;
                    Save(state);
                }
                return FormatReply(state, currentVersion, cached: true, clientUpgraded);
            }
        }

        // 真正联网的部分放在锁外
        JsonObject? result;
        bool failed = false;
        try
        {
            result = await CheckAsync(currentVersion, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || ct.IsCancellationRequested)
        {
            result = null;
            failed = true;
        }

        lock (_gate)
        {
            State state = Load();
            JsonObject? nextLatest = CompactLatest(result);
            if (nextLatest is not null)
            {
                state.CheckedAtMs = Now();
                state.Latest = nextLatest;
                if (cleanClient.Length > 0) state.LastClientVersion = cleanClient;
                Save(state);
                return FormatReply(state, currentVersion, cached: false, clientUpgraded);
            }

            // 限流：稍作退避，不清掉之前已知的可用更新
            if (Js.Text(result?["status"]) == "rate-limited")
            {
                state.CheckedAtMs = Now() - Math.Max(0, DefaultTtlMs - 3_600_000);
                if (cleanClient.Length > 0) state.LastClientVersion = cleanClient;
                Save(state);
            }
            else if (failed && cleanClient.Length > 0 && state.LastClientVersion != cleanClient)
            {
                state.LastClientVersion = cleanClient;
                Save(state);
            }

            JsonObject reply = FormatReply(state, currentVersion, cached: failed, clientUpgraded);
            reply["checkStatus"] = failed ? "error" : Js.Text(result?["status"]) ?? "error";
            return reply;
        }
    }

    /// <summary>查询上游仓库的最新发布；网络失败时抛异常。</summary>
    public async Task<JsonObject> CheckAsync(string currentVersion, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("User-Agent", "antigravity-account-manager/" + currentVersion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using HttpResponseMessage response = await send(request, timeout.Token).ConfigureAwait(false);

        int status = (int)response.StatusCode;
        if (status == 404) return new JsonObject { ["status"] = "no-release", ["currentVersion"] = currentVersion };
        if (status is 403 or 429) return new JsonObject { ["status"] = "rate-limited", ["currentVersion"] = currentVersion };
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("更新服务暂时不可用");
        string content = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        if (content.Length > 1024 * 1024) throw new InvalidOperationException("更新信息过大");

        JsonObject? release = Js.ParseObjectOrNull(content);
        string? tagName = Js.Text(release?["tag_name"]);
        int? comparison = CompareVersions(tagName, currentVersion);
        if (release is null || Js.Truthy(release["draft"]) || Js.Truthy(release["prerelease"]) || comparison is null)
            return new JsonObject { ["status"] = "unsupported-release", ["currentVersion"] = currentVersion };

        string encodedTag = Uri.EscapeDataString(tagName!);
        string? body = Js.Text(release["body"]);
        return new JsonObject
        {
            ["status"] = comparison > 0 ? "available" : "current",
            ["currentVersion"] = currentVersion,
            ["version"] = Regex.Replace(tagName!, @"^v", "", RegexOptions.Compiled),
            ["releaseUrl"] = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/tag/{encodedTag}",
            ["notes"] = body is null ? "" : Js.Slice(body, 0, 12000),
            ["canInstall"] = false,
        };
    }
}
