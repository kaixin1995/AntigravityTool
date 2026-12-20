using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Injection;

/// <summary>外部热覆盖脚本目录的当前状态（空目录表示完全使用内置脚本）。</summary>
public sealed record ScriptOverrideInfo(
    bool IsActive,
    string EffectiveVersion,
    string EmbeddedVersion,
    IReadOnlyList<string> OverriddenFiles,
    string DirectoryPath);

/// <summary>一次解析后的生效脚本集合（内置脚本 + 可选外部热覆盖）。</summary>
public sealed record ResolvedScriptBundle(
    string EffectiveVersion,
    bool HasOverrides,
    IReadOnlyList<string> OverriddenFiles,
    IReadOnlyDictionary<string, string> Sources);

/// <summary>
/// 内嵌注入脚本：精简去脆弱化版（8 个核心脚本，见同目录 README.md）。
/// 拼接策略采用两级解耦启动：第一级零依赖独立启动界面汉化（native-i18n.js），
/// 第二级在 React 就绪后以纯原生 React 组件启动底栏圆环/速度/限额/360° 流光与侧边栏运行态着色，
/// 彻底摆脱客户端内部混淆符号硬绑定与 createFileRoute 死锁。
/// 同时支持可选的外部热覆盖目录（scripts-override），便于免重新编译快速调试。
/// </summary>
public static class InjectionBundle
{
    /// <summary>
    /// 内嵌脚本版本。必须与 native-client.js / native-ui.js 开头写死的 version 字面量相同，
    /// 否则页面永远不会报告 healthy，宿主会不停重注入。更新脚本后由测试提醒同步此值。
    /// </summary>
    public const string Version = "2.18.0";

    /// <summary>注入脚本通过解构参数接收的可选绑定别名（核心功能已零混淆符号硬依赖，仅保留 React 引用 B）。</summary>
    private static readonly string[] Aliases = { "B" };

    /// <summary>核心运行时脚本（native-i18n.js 独立前置启动，native-client.js 与 native-ui.js 在 React 就绪后启动）。</summary>
    public static readonly string[] ScriptFiles =
    {
        "native-i18n.js", "native-client.js", "native-ui.js",
    };

    /// <summary>只在脚本头部内联、需要把 "export function" 换成 "function" 的纯函数工具模块。</summary>
    private static readonly string[] InlinedModuleFiles = { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs" };

    private static readonly string[] ExportStrippedFiles = { "dashboard.mjs", "cache.mjs", "account-helpers.mjs", "zh-tw.mjs" };

    private const string ResourcePrefix = "Core.Enhancement.Injection.";

    /// <summary>与 JSON.stringify 的转义规则对齐（非 ASCII 原样输出，引号/反斜杠/控制字符转义）。</summary>
    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Sources = new(LoadAll);

    public static IReadOnlyList<string> FileNames { get; } =
        ScriptFiles.Concat(InlinedModuleFiles).Append("native-bindings.js").ToArray();

    /// <summary>取某个内嵌脚本（已统一为 LF；四个内联模块已去掉 export）。</summary>
    public static string GetSource(string fileName) => Sources.Value[fileName];

    /// <summary>查询外部热覆盖目录状态；未配置或目录内无受支持的脚本文件时返回内置版本信息。</summary>
    public static ScriptOverrideInfo GetOverrideInfo(string? overrideDirectory)
    {
        var resolved = ResolveBundle(overrideDirectory);
        return new ScriptOverrideInfo(
            IsActive: resolved.HasOverrides,
            EffectiveVersion: resolved.EffectiveVersion,
            EmbeddedVersion: Version,
            OverriddenFiles: resolved.OverriddenFiles,
            DirectoryPath: overrideDirectory ?? "");
    }

    /// <summary>解析当前生效的脚本集：优先读取外部热覆盖目录中存在的白名单脚本，其余回退到内嵌资源。</summary>
    public static ResolvedScriptBundle ResolveBundle(string? overrideDirectory)
    {
        var embedded = Sources.Value;
        if (string.IsNullOrWhiteSpace(overrideDirectory) || !Directory.Exists(overrideDirectory))
            return new ResolvedScriptBundle(Version, false, Array.Empty<string>(), embedded);

        Dictionary<string, string>? merged = null;
        List<string>? overridden = null;
        foreach (var name in FileNames)
        {
            string candidate = Path.Combine(overrideDirectory, name);
            if (!File.Exists(candidate)) continue;
            string raw;
            try
            {
                var info = new FileInfo(candidate);
                if (info.Length is <= 0 or > 4 * 1024 * 1024) continue;
                raw = File.ReadAllText(candidate, Encoding.UTF8);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            merged ??= new Dictionary<string, string>(embedded, StringComparer.Ordinal);
            overridden ??= new List<string>();
            merged[name] = NormalizeScript(name, raw);
            overridden.Add(name);
        }

        if (merged is null || overridden is null || overridden.Count == 0)
            return new ResolvedScriptBundle(Version, false, Array.Empty<string>(), embedded);

        string effectiveVersion = ReadVersionLiteralFromSource(merged["native-client.js"])
            ?? ReadVersionLiteralFromSource(merged["native-ui.js"])
            ?? Version;
        return new ResolvedScriptBundle(effectiveVersion, true, overridden, merged);
    }

    /// <summary>
    /// 注入到主窗口的脚本。参数含义与上游 nativeSource(origin, declaredNames) 一致，
    /// 只是把"读设置、读项目信息"换成由调用方传入已序列化的 JSON。
    /// </summary>
    public static string NativeSource(string origin, IReadOnlyList<string>? declaredNames, string settingsJson, string projectJson) =>
        NativeSource(origin, declaredNames, settingsJson, projectJson, overrideDirectory: null);

    /// <summary>带可选外部热覆盖目录的注入脚本拼接；overrideDirectory 为空或无覆盖文件时与内嵌版本逐字节一致。</summary>
    public static string NativeSource(string origin, IReadOnlyList<string>? declaredNames, string settingsJson, string projectJson, string? overrideDirectory)
    {
        var bundle = ResolveBundle(overrideDirectory);
        var sources = bundle.Sources;
        string namesJson = JsonSerializer.Serialize(declaredNames ?? Array.Empty<string>(), Json);

        var sb = new StringBuilder(260_000);
        sb.Append("if(location.origin===").Append(Quote(origin))
          .Append(" && window===window.top && (globalThis.__agyPowertools?.version!==").Append(Quote(bundle.EffectiveVersion))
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
          .Append("globalThis.__agyPowertools?.dispose?.();\n")
          .Append("let __agyBootCancelled=false,__agyI18nTimer=0,__agyBootTimer=0;\n")
          .Append("globalThis.__agyNativeBootPending=true;\n")
          .Append("globalThis.__agyPowertools={booting:true,dispose(){__agyBootCancelled=true;clearTimeout(__agyI18nTimer);clearTimeout(__agyBootTimer);delete globalThis.__agyNativeBootPending;globalThis.__agyLocalization?.dispose?.();delete globalThis.__agyPowertools;}};\n")
          .Append("(function bootI18n(){if(__agyBootCancelled)return;if(!document.body){if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',bootI18n,{once:true});else __agyI18nTimer=setTimeout(bootI18n,50);return;}try{\n")
          .Append(sources["native-i18n.js"])
          .Append("\n}catch(i18nErr){console.error('[agy-powertools] i18n boot error:',i18nErr);}})();\n")
          .Append(sources["native-bindings.js"])
          .Append("\n(function boot(){if(__agyBootCancelled)return;if(!document.head||!document.body||!globalThis.React?.createElement||!globalThis.ReactDOM?.createRoot){__agyBootTimer=setTimeout(boot,100);return;}try{const resolved=globalThis.__agyResolveNativeBindings(")
          .Append(namesJson)
          .Append(");globalThis.__agyNativeBindings=resolved.bindings;globalThis.__agyNativeBindingNames=resolved.names;delete globalThis.__agyCompatibilityError;(function({")
          .Append(string.Join(",", Aliases))
          .Append("}){\n")
          .Append(sources["native-client.js"]).Append('\n')
          .Append(sources["native-ui.js"]).Append('\n')
          .Append("})(resolved.bindings||{});}catch(err){globalThis.__agyCompatibilityError=err?.message||String(err);console.error('[agy-powertools] boot error:',err);}finally{delete globalThis.__agyNativeBootPending;}})();\n")
          .Append('}');
        return sb.ToString();
    }

    /// <summary>注入到 Swarm 看板 iframe 的脚本（只做繁体化），对应上游 swarmI18nSource(settings)。</summary>
    public static string SwarmI18nSource(bool enabled, string language) =>
        SwarmI18nSource(enabled, language, overrideDirectory: null);

    /// <summary>带可选外部热覆盖目录的 Swarm 看板注入脚本。</summary>
    public static string SwarmI18nSource(bool enabled, string language, string? overrideDirectory)
    {
        var sources = ResolveBundle(overrideDirectory).Sources;
        string initialJson = "{\"enabled\":" + (enabled ? "true" : "false") + ",\"language\":" + Quote(language) + "}";
        string applyJson = Quote(enabled ? language : "en");
        return "if(/^plugin:\\/\\/swarm--swarm_board-/i.test(location.href)){\n"
            + "globalThis.__agyInitialSettings=" + initialJson + ";\n"
            + "(()=>{" + sources["zh-tw.mjs"] + "\nglobalThis.__agyToZhTw=toZhTw;})();\n"
            + sources["native-i18n.js"]
            + "\nglobalThis.__agyLocalization?.apply(" + applyJson + ",false);\n}";
    }

    /// <summary>内嵌脚本里写死的 version 字面量（用于测试提醒同步 <see cref="Version"/>）。</summary>
    internal static string? ReadVersionLiteral(string fileName) =>
        ReadVersionLiteralFromSource(GetSource(fileName));

    internal static string? ReadVersionLiteralFromSource(string source)
    {
        var match = Regex.Match(source, @"^[ \t]*const version ?= ?'([0-9]+(?:\.[0-9]+)+)'", RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static string Quote(string value) => JsonSerializer.Serialize(value, Json);

    private static string NormalizeScript(string name, string raw)
    {
        string source = raw.Replace("\r\n", "\n");
        if (ExportStrippedFiles.Contains(name)) source = source.Replace("export function", "function");
        return source;
    }

    private static IReadOnlyDictionary<string, string> LoadAll()
    {
        var assembly = typeof(InjectionBundle).Assembly;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in FileNames)
        {
            using var stream = assembly.GetManifestResourceStream(ResourcePrefix + name)
                ?? throw new InvalidOperationException($"缺少内嵌脚本 {name}");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            result[name] = NormalizeScript(name, reader.ReadToEnd());
        }
        return result;
    }
}
