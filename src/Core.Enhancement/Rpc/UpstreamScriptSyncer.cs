using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Core.Enhancement.Injection;
using Core.Enhancement.Telemetry;

namespace Core.Enhancement.Rpc;

/// <summary>一次上游脚本热更新的结果。</summary>
public sealed record ScriptSyncResult(string Version, string Tag, int FileCount, string ReleaseUrl);

/// <summary>
/// 从上游仓库拉取当前受支持的 8 个精简界面脚本写入本地热覆盖目录（scripts-override）。
/// 用于需要免重新编译快速验证脚本时：下载到临时目录并逐文件校验通过后才原子替换，
/// 失败不会破坏原有脚本，且随时可一键清除回到内置脚本。
/// </summary>
public sealed class UpstreamScriptSyncer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
{
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private static readonly string[] LegacyDeprecatedFiles = { "native-ssh-paste.mjs", "calendar-vendor.js", "native-panels.js" };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly System.Text.Json.JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>拉取上游最新 Release（或指定 tag）的全部核心脚本到 overrideDirectory。</summary>
    public async Task<ScriptSyncResult> SyncAsync(string overrideDirectory, string? tag = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(overrideDirectory))
            throw new InvalidOperationException("未配置热覆盖脚本目录");

        string resolvedTag;
        string releaseUrl;
        if (string.IsNullOrWhiteSpace(tag))
        {
            (resolvedTag, releaseUrl) = await FetchLatestTagAsync(ct).ConfigureAwait(false);
        }
        else
        {
            resolvedTag = tag.Trim();
            releaseUrl = $"https://github.com/{UpdateChecker.RepositoryOwner}/{UpdateChecker.RepositoryName}/releases/tag/{Uri.EscapeDataString(resolvedTag)}";
        }

        var downloaded = new Dictionary<string, string>(StringComparer.Ordinal);
        string encodedTag = Uri.EscapeDataString(resolvedTag);
        foreach (string file in InjectionBundle.FileNames)
        {
            ct.ThrowIfCancellationRequested();
            string url = $"https://raw.githubusercontent.com/{UpdateChecker.RepositoryOwner}/{UpdateChecker.RepositoryName}/{encodedTag}/lib/{Uri.EscapeDataString(file)}";
            string raw = await DownloadTextAsync(url, file, ct).ConfigureAwait(false);
            string normalized = raw.Replace("\r\n", "\n");
            if (string.IsNullOrWhiteSpace(normalized))
                throw new InvalidOperationException($"下载的脚本 {file} 内容为空");
            downloaded[file] = normalized;
        }

        // 完整性校验：确保绑定入口函数与版本号字面量合法且一致，防止拉到残缺或页面改版文件
        if (!downloaded["native-bindings.js"].Contains("__agyResolveNativeBindings", StringComparison.Ordinal))
            throw new InvalidOperationException("上游 native-bindings.js 缺少 __agyResolveNativeBindings，可能已更换脚本架构，请按维护说明手动核对");

        string? clientVer = InjectionBundle.ReadVersionLiteralFromSource(downloaded["native-client.js"]);
        string? uiVer = InjectionBundle.ReadVersionLiteralFromSource(downloaded["native-ui.js"]);
        if (string.IsNullOrWhiteSpace(clientVer) || string.IsNullOrWhiteSpace(uiVer))
            throw new InvalidOperationException("无法从上游脚本中读取版本号，已中止热更新");
        if (!string.Equals(clientVer, uiVer, StringComparison.Ordinal))
            throw new InvalidOperationException($"上游脚本版本号不一致（native-client.js={clientVer}，native-ui.js={uiVer}），已中止热更新");

        Directory.CreateDirectory(overrideDirectory);
        string staging = Path.Combine(overrideDirectory, ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var (file, content) in downloaded)
                File.WriteAllText(Path.Combine(staging, file), content, Utf8NoBom);

            foreach (var file in downloaded.Keys)
            {
                string src = Path.Combine(staging, file);
                string dst = Path.Combine(overrideDirectory, file);
                File.Move(src, dst, overwrite: true);
            }

            var meta = new JsonObject
            {
                ["version"] = clientVer,
                ["tag"] = resolvedTag,
                ["releaseUrl"] = releaseUrl,
                ["syncedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                ["fileCount"] = downloaded.Count,
            };
            File.WriteAllText(Path.Combine(overrideDirectory, "override-meta.json"), meta.ToJsonString(Indented), Utf8NoBom);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { /* ignore */ }
        }

        return new ScriptSyncResult(clientVer, resolvedTag, downloaded.Count, releaseUrl);
    }

    /// <summary>清空热覆盖目录中的所有脚本文件与元数据，立即回退到软件内置脚本。</summary>
    public static int ClearOverrides(string? overrideDirectory)
    {
        if (string.IsNullOrWhiteSpace(overrideDirectory) || !Directory.Exists(overrideDirectory))
            return 0;

        int removed = 0;
        foreach (string file in InjectionBundle.FileNames.Concat(LegacyDeprecatedFiles).Append("override-meta.json"))
        {
            string path = Path.Combine(overrideDirectory, file);
            if (!File.Exists(path)) continue;
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    private async Task<(string Tag, string ReleaseUrl)> FetchLatestTagAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{UpdateChecker.RepositoryOwner}/{UpdateChecker.RepositoryName}/releases/latest");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("User-Agent", "antigravity-account-manager/" + InjectionBundle.Version);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await send(request, timeout.Token).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 403 or 429) throw new InvalidOperationException("GitHub 接口限流，请稍后再试或检查代理出口");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"查询上游最新 Release 失败（HTTP {status}）");
        string content = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        JsonObject? release = Js.ParseObjectOrNull(content);
        string? tagName = Js.Text(release?["tag_name"]);
        if (release is null || string.IsNullOrWhiteSpace(tagName) || Js.Truthy(release["draft"]) || Js.Truthy(release["prerelease"]))
            throw new InvalidOperationException("上游暂无可用的正式 Release 版本");
        if (!Regex.IsMatch(tagName, @"^[A-Za-z0-9._-]+$"))
            throw new InvalidOperationException($"上游 Release 标签格式异常：{tagName}");
        string releaseUrl = $"https://github.com/{UpdateChecker.RepositoryOwner}/{UpdateChecker.RepositoryName}/releases/tag/{Uri.EscapeDataString(tagName)}";
        return (tagName, releaseUrl);
    }

    private async Task<string> DownloadTextAsync(string url, string fileName, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "antigravity-account-manager/" + InjectionBundle.Version);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await send(request, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"下载上游脚本 {fileName} 失败（HTTP {(int)response.StatusCode}）");
        byte[] bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        if (bytes.Length is <= 0 or > MaxFileBytes)
            throw new InvalidOperationException($"上游脚本 {fileName} 大小异常（{bytes.Length} 字节）");
        return Encoding.UTF8.GetString(bytes);
    }
}
