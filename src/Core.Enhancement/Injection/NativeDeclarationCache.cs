using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Injection;

/// <summary>一次读取 /main.js 的结果（本地回环 http/https 直连或页面内 fetch）。</summary>
public sealed record BundleResponse(int Status, string Source, string? Etag, string? LastModified);

/// <summary>
/// 原生界面"声明名"发现与缓存（移植上游 native-cache.mjs）：
/// 用正则从界面主包 /main.js 里找出所有 var/const/let 声明的标识符，按 (平台:客户端版本) 缓存到磁盘，
/// 供 native-bindings.js 在这些名字里按函数源码特征定位 React/Redux 等内部对象。
/// </summary>
public sealed class NativeDeclarationCache
{
    public delegate Task<BundleResponse> FetchDelegate(string origin, IReadOnlyDictionary<string, string> headers, CancellationToken ct);

    private sealed record CacheRecord(int Format, string Version, string SourceHash, List<string> Names, string? NamesHash, string? Etag, string? LastModified);

    private static readonly string[] LoopbackHosts = { "127.0.0.1", "localhost", "[::1]" };
    private static readonly Regex IdentifierPattern = new("^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.Compiled);
    private static readonly Regex DeclaredNamePattern = new(
        @"(?:\b(?:var|const|let)\s+|[,;])([A-Za-z_$][\w$]*)\s*=|\bfunction\s*\*?\s+([A-Za-z_$][\w$]*)\s*\(",
        RegexOptions.Compiled | RegexOptions.ECMAScript);
    // 磁盘格式与上游一致（小写键名），两边的缓存文件可以互相识别
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _directory;
    private readonly FetchDelegate _request;
    private readonly Func<string, List<string>> _parse;
    private readonly string _cacheScope;
    private readonly bool _preferFallback;
    private readonly object _gate = new();
    private readonly List<(string Key, CacheRecord Record)> _memory = new();
    private readonly Dictionary<string, Task<IReadOnlyList<string>>> _pending = new(StringComparer.Ordinal);

    public NativeDeclarationCache(
        string directory,
        FetchDelegate? request = null,
        string? cacheScope = null,
        bool preferFallback = false,
        Func<string, List<string>>? parse = null)
    {
        _directory = directory;
        _request = request ?? ReadLocalBundleAsync;
        _cacheScope = cacheScope ?? "win32";
        _preferFallback = preferFallback;
        _parse = parse ?? DeclaredNativeNames;
    }

    /// <summary>与上游 declaredNativeNames 相同：按出现顺序去重。</summary>
    public static List<string> DeclaredNativeNames(string source)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in DeclaredNamePattern.Matches(source))
        {
            string name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (name.Length > 0 && seen.Add(name)) names.Add(name);
        }
        return names;
    }

    /// <summary>直接从本机回环 http/https 端口读取 /main.js（支持自签证书，仅允许回环地址）。</summary>
    public static async Task<BundleResponse> ReadLocalBundleAsync(string origin, IReadOnlyDictionary<string, string> headers, CancellationToken ct = default)
    {
        var url = new Uri(new Uri(origin, UriKind.Absolute), "/main.js");
        if (url.Scheme is not ("https" or "http") || !LoopbackHosts.Contains(url.Host))
            throw new InvalidOperationException("只支持本机界面");

        using var handler = new HttpClientHandler
        {
            // 回环地址必须直连：用户开了系统代理时，默认的 HttpClient 可能把本机请求也送进代理。
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            string? etag = response.Headers.TryGetValues("ETag", out var etags) ? etags.FirstOrDefault() : null;
            string? lastModified = response.Headers.TryGetValues("Last-Modified", out var modified) ? modified.FirstOrDefault() : null;
            if (response.StatusCode == HttpStatusCode.NotModified)
                return new BundleResponse(304, "", etag, lastModified);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidOperationException("无法读取原生界面组件");

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > 64L * 1024 * 1024) throw new InvalidOperationException("原生界面组件过大");
            }
            string source = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (source.Length > 32 * 1024 * 1024) throw new InvalidOperationException("原生界面组件过大");
            return new BundleResponse(200, source, etag, lastModified);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("读取原生界面组件超时");
        }
    }

    /// <summary>
    /// 发现指定客户端版本界面主包里的声明名。优先用缓存（配合 ETag / Last-Modified 协商），
    /// 读取失败时回退到页面内 fetch；同一请求进行中时复用同一个任务。
    /// </summary>
    public Task<IReadOnlyList<string>> DiscoverAsync(string origin, string version = "unknown", bool force = false, FetchDelegate? fallbackFetch = null, CancellationToken ct = default)
    {
        string key = Hash($"{_cacheScope}:{version}");
        string flightKey = origin + ":" + key + ":" + force;
        Task<IReadOnlyList<string>> work;
        lock (_gate)
        {
            if (_pending.TryGetValue(flightKey, out var inFlight)) return inFlight;
            work = DiscoverCoreAsync(origin, key, version, force, fallbackFetch, ct);
            _pending[flightKey] = work;
        }
        return WaitAndReleaseAsync(work, flightKey);
    }

    private async Task<IReadOnlyList<string>> WaitAndReleaseAsync(Task<IReadOnlyList<string>> work, string flightKey)
    {
        try
        {
            return await work.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _pending.Remove(flightKey);
        }
    }

    private async Task<IReadOnlyList<string>> DiscoverCoreAsync(string origin, string key, string version, bool force, FetchDelegate? fallbackFetch, CancellationToken ct)
    {
        var cached = force ? null : Load(key, version);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (cached?.Etag is { Length: > 0 } etag) headers["If-None-Match"] = etag;
        else if (cached?.LastModified is { Length: > 0 } modified) headers["If-Modified-Since"] = modified;

        var response = await FetchAsync(origin, headers, fallbackFetch, ct).ConfigureAwait(false);
        if (response.Status == 304 && cached is not null)
        {
            Remember(key, cached);
            return new List<string>(cached.Names);
        }
        if (response.Status == 304)
            response = await FetchAsync(origin, new Dictionary<string, string>(), fallbackFetch, ct).ConfigureAwait(false);
        if (response.Status != 200)
            throw new InvalidOperationException("原生界面组件读取失败");

        string sourceHash = Hash(response.Source);
        var names = cached is not null && cached.SourceHash == sourceHash ? cached.Names : _parse(response.Source);
        if (names.Count == 0) throw new InvalidOperationException("未找到原生界面组件");

        var record = new CacheRecord(2, version, sourceHash, names, Hash(JsonSerializer.Serialize(names, Json)), response.Etag, response.LastModified);
        Remember(key, record);
        TryPersist(key, record);
        return new List<string>(names);
    }

    private async Task<BundleResponse> FetchAsync(string origin, Dictionary<string, string> headers, FetchDelegate? fallbackFetch, CancellationToken ct)
    {
        if (_preferFallback && fallbackFetch is not null)
        {
            try
            {
                return await fallbackFetch(origin, headers, ct).ConfigureAwait(false);
            }
            catch
            {
                return await _request(origin, headers, ct).ConfigureAwait(false);
            }
        }
        try
        {
            return await _request(origin, headers, ct).ConfigureAwait(false);
        }
        catch when (fallbackFetch is not null)
        {
            return await fallbackFetch(origin, headers, ct).ConfigureAwait(false);
        }
    }

    private void Remember(string key, CacheRecord record)
    {
        lock (_gate)
        {
            _memory.RemoveAll(entry => entry.Key == key);
            _memory.Add((key, record));
            if (_memory.Count > 8) _memory.RemoveAt(0);
        }
    }

    private CacheRecord? Load(string key, string version)
    {
        lock (_gate)
        {
            foreach (var entry in _memory)
            {
                if (entry.Key == key && IsValid(entry.Record, version)) return entry.Record;
            }
        }

        try
        {
            string path = Path.Combine(_directory, key + ".json");
            if (!File.Exists(path)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var record = ReadRecord(document.RootElement);
            return record is not null && IsValid(record, version) ? record : null;
        }
        catch
        {
            return null;
        }
    }

    private static CacheRecord? ReadRecord(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var names = new List<string>();
        if (root.TryGetProperty("names", out var namesElement) && namesElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in namesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) return null;
                names.Add(item.GetString()!);
            }
        }
        else
        {
            return null;
        }

        return new CacheRecord(
            root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Number ? format.GetInt32() : 0,
            root.TryGetProperty("version", out var ver) && ver.ValueKind == JsonValueKind.String ? ver.GetString()! : "",
            root.TryGetProperty("sourceHash", out var hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString()! : "",
            names,
            root.TryGetProperty("namesHash", out var namesHash) && namesHash.ValueKind == JsonValueKind.String ? namesHash.GetString() : null,
            root.TryGetProperty("etag", out var etag) && etag.ValueKind == JsonValueKind.String ? etag.GetString() : null,
            root.TryGetProperty("lastModified", out var modified) && modified.ValueKind == JsonValueKind.String ? modified.GetString() : null);
    }

    private static bool IsValid(CacheRecord? record, string version)
    {
        return record is not null
            && record.Format == 2
            && record.Version == version
            && Regex.IsMatch(record.SourceHash, "^[a-f0-9]{64}$")
            && record.Names.Count > 0
            && record.Names.Count < 100000
            && record.Names.All(name => IdentifierPattern.IsMatch(name))
            && record.NamesHash == Hash(JsonSerializer.Serialize(record.Names, Json));
    }

    private void TryPersist(string key, CacheRecord record)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            string temp = Path.Combine(_directory, key + "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(record, Json));
            File.Move(temp, Path.Combine(_directory, key + ".json"), overwrite: true);
        }
        catch
        {
            // 缓存落盘失败不影响使用
        }
    }

    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
