using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Injection;

/// <summary>
/// 内嵌注入脚本：上游 agy-powertools 的 lib/ 脚本原样内嵌（见同目录 README.md）。
/// 这里只按上游 native-host.mjs 的 nativeSource() / swarmI18nSource() 规则拼接，并把换行统一成 LF；
/// 不改动任何脚本内容，升级时整文件覆盖即可。
/// </summary>
public static class InjectionBundle
{
    /// <summary>
    /// 内嵌脚本版本。必须与 native-client.js / native-ui.js 开头写死的 version 字面量相同，
    /// 否则页面永远不会报告 healthy，宿主会不停重注入。更新脚本后由测试提醒同步此值。
    /// </summary>
    public const string Version = "2.16.3";

    /// <summary>上游脚本通过解构参数拿到内部绑定时使用的别名，顺序不能变。</summary>
    private static readonly string[] Aliases =
    {
        "B", "HC", "IC", "JC", "KC", "GC", "Uy", "XP", "UP", "TP", "VP", "dq", "k0", "Sy", "kT", "lT",
        "mT", "nT", "um", "HU", "I", "tc", "Wb", "IJ", "LN", "VD", "Wz", "YF", "MUa", "Gy", "Shd",
    };

    /// <summary>原样内嵌的脚本（按注入顺序）。</summary>
    public static readonly string[] ScriptFiles =
    {
        "native-ssh-paste.mjs", "native-client.js", "native-i18n.js", "calendar-vendor.js", "native-panels.js", "native-ui.js",
    };

    /// <summary>只在脚本头部内联、或需要把 "export function" 换成 "function" 的模块。</summary>
    private static readonly string[] InlinedModuleFiles = { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs" };

    private static readonly string[] ExportStrippedFiles = { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs", "native-ssh-paste.mjs" };

    private const string ResourcePrefix = "Core.Enhancement.Injection.";

    /// <summary>与 JSON.stringify 的转义规则对齐（非 ASCII 原样输出，引号/反斜杠/控制字符转义）。</summary>
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sources = new(LoadAll);

    public static IReadOnlyList<string> FileNames { get; } =
        ScriptFiles.Concat(InlinedModuleFiles).Append("native-bindings.js").ToArray();

    /// <summary>取某个内嵌脚本（已统一为 LF；四个内联模块已去掉 export）。</summary>
    public static string GetSource(string fileName) => Sources.Value[fileName];

    /// <summary>
    /// 注入到主窗口的脚本。参数含义与上游 nativeSource(origin, declaredNames) 一致，
    /// 只是把"读设置、读项目信息"换成由调用方传入已序列化的 JSON。
    /// </summary>
    public static string NativeSource(string origin, IReadOnlyList<string>? declaredNames, string settingsJson, string projectJson)
    {
        var sources = Sources.Value;
        string namesJson = JsonSerializer.Serialize(declaredNames ?? Array.Empty<string>(), Json);

        var sb = new StringBuilder(1_100_000);
        sb.Append("if(location.origin===").Append(Quote(origin))
          .Append(" && window===window.top && (globalThis.__agyPowertools?.version!==").Append(Quote(Version))
          .Append("||globalThis.__agyPowertools?.status?.healthy===false) && !globalThis.__agyNativeBootPending){\n")
          .Append("globalThis.__agyInitialSettings=").Append(settingsJson).Append(";\n")
          .Append(" globalThis.__agyProject=").Append(projectJson).Append(";\n")
          .Append("(()=>{").Append(sources["dashboard.mjs"]).Append('\n')
          .Append(sources["cache.mjs"]).Append('\n')
          .Append(sources["account-helpers.mjs"]).Append('\n')
          .Append(sources["zh-tw.mjs"])
          .Append("\nglobalThis.__agyToZhTw=toZhTw;\n")
          .Append("globalThis.__agyDashboard={modelIdentity,timestampToMs,resolveWeeklyQuotaWindow,dateRange,summarizeRequests,subscriptionIdentity,cacheObservation,distributionModels,annotateCacheAnomalies};\n")
          .Append("globalThis.__agyAccounts={quotaGroupMeta,accountBucketStatus,summarizeAccountQuota,formatRelativeTime,formatResetCountdown,formatCompactCountdown,accountInitials,selectAutoSwitchCandidate};})();\n")
          .Append(sources["native-bindings.js"])
          .Append("\nglobalThis.__agyNativeBootPending=true;\n")
          .Append("(function boot(){if(!document.head||!document.body||!globalThis.ReactDOM?.createRoot||!globalThis.createFileRoute){setTimeout(boot,100);return;}try{globalThis.__agyPowertools?.dispose();const resolved=globalThis.__agyResolveNativeBindings(")
          .Append(namesJson)
          .Append(");globalThis.__agyNativeBindings=resolved.bindings;globalThis.__agyNativeBindingNames=resolved.names;delete globalThis.__agyCompatibilityError;(function({")
          .Append(string.Join(",", Aliases))
          .Append("}){\n");
        foreach (var name in ScriptFiles)
        {
            sb.Append(sources[name]).Append('\n');
        }
        sb.Append("})(resolved.bindings);}catch(error){globalThis.__agyCompatibilityError=error.message;console.error(error);}finally{delete globalThis.__agyNativeBootPending;}})();\n")
          .Append('}');
        return sb.ToString();
    }

    /// <summary>注入到 Swarm 看板 iframe 的脚本（只做繁体化），对应上游 swarmI18nSource(settings)。</summary>
    public static string SwarmI18nSource(bool enabled, string language)
    {
        var sources = Sources.Value;
        string initialJson = "{\"enabled\":" + (enabled ? "true" : "false") + ",\"language\":" + Quote(language) + "}";
        string applyJson = Quote(enabled ? language : "en");
        return "if(/^plugin:\\/\\/swarm--swarm_board-/i.test(location.href)){\n"
            + "globalThis.__agyInitialSettings=" + initialJson + ";\n"
            + "(()=>{" + sources["zh-tw.mjs"] + "\nglobalThis.__agyToZhTw=toZhTw;})();\n"
            + sources["native-i18n.js"]
            + "\nglobalThis.__agyLocalization?.apply(" + applyJson + ",false);\n}";
    }

    /// <summary>内嵌脚本里写死的 version 字面量（用于测试提醒同步 <see cref="Version"/>）。</summary>
    internal static string? ReadVersionLiteral(string fileName)
    {
        var match = Regex.Match(GetSource(fileName), @"^[ \t]*const version ?= ?'([0-9]+(?:\.[0-9]+)+)'", RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static string Quote(string value) => JsonSerializer.Serialize(value, Json);

    private static IReadOnlyDictionary<string, string> LoadAll()
    {
        var assembly = typeof(InjectionBundle).Assembly;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in FileNames)
        {
            using var stream = assembly.GetManifestResourceStream(ResourcePrefix + name)
                ?? throw new InvalidOperationException($"缺少内嵌脚本 {name}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string source = reader.ReadToEnd().Replace("\r\n", "\n");
            if (ExportStrippedFiles.Contains(name)) source = source.Replace("export function", "function");
            result[name] = source;
        }
        return result;
    }
}
