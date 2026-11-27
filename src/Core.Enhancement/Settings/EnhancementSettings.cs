using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Settings;

/// <summary>
/// 增强功能设置。45 个键与注入脚本（上游 lib/settings.mjs 的 DEFAULT_SETTINGS）同名同类型、同顺序；
/// 页面会用 settings.get / settings.set 的回复整体替换自己的选项，所以发出去的必须是完整对象。
/// 与上游默认值不同的只有三处：composerQuotaHalo、composerWorkingBeam 默认开，autoCheckUpdates 默认关。
/// </summary>
public sealed class EnhancementSettings
{
    public static readonly string[] OverviewRangeOptions = { "weeklyQuota", "today", "24h", "yesterday", "week", "month", "30d", "all" };
    public static readonly string[] PricingModes = { "standard", "promo" };
    public static readonly string[] UserBubblePresets = { "accent", "slate", "ocean", "sage", "sand", "plum", "custom" };
    public static readonly string[] WorkingBeamPalettes = { "gemini", "aurora", "colorful", "neon", "accent", "quota" };

    private static readonly Regex HexColor = new("^#[0-9a-fA-F]{6}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>全部键名（JSON 命名，顺序即序列化顺序）。</summary>
    public static IReadOnlyList<string> Keys { get; } = ReadKeys();

    private static string[] ReadKeys()
    {
        Json.MakeReadOnly();
        return Json.GetTypeInfo(typeof(EnhancementSettings)).Properties.Select(property => property.Name).ToArray();
    }

    public bool Enabled { get; set; } = true;
    public bool SshCommandPaste { get; set; } = true;
    public bool Compact { get; set; } = true;
    public bool UserBubbleTint { get; set; }
    public string UserBubblePreset { get; set; } = "accent";
    public string UserBubbleColor { get; set; } = "#2F75C3";
    public int UserBubbleStrength { get; set; } = 20;
    public bool ContextRing { get; set; } = true;
    public bool SpeedStats { get; set; } = true;
    public bool Timing { get; set; } = true;
    public bool ToolDetails { get; set; } = true;
    public bool ResponseBranch { get; set; } = true;
    public bool MessageEdit { get; set; } = true;
    public bool FileContextMenu { get; set; } = true;
    public bool SessionSearch { get; set; } = true;
    public bool Progress { get; set; } = true;
    public bool OverviewQuota { get; set; } = true;
    public bool TitlebarQuickPanel { get; set; }
    public bool ComposerQuotaHalo { get; set; } = true;
    public string ComposerQuotaHaloWindow { get; set; } = "auto";
    public bool ComposerWorkingBeam { get; set; } = true;
    public string ComposerWorkingBeamPalette { get; set; } = "gemini";
    public bool SubagentTelemetry { get; set; } = true;
    public bool KeepTurnOutline { get; set; } = true;
    public bool KeepOverviewOpen { get; set; } = true;
    public bool TaskbarBadge { get; set; } = true;
    public bool MacAutoRelaunch { get; set; } = true;
    public bool AutoCheckUpdates { get; set; }
    public bool AutoInstallUpdates { get; set; }
    public bool MultiAccount { get; set; }
    public bool AccountSwitcher { get; set; } = true;
    public string AccountViewMode { get; set; } = "list";
    public string AccountQuotaWindow { get; set; } = "5h";
    public bool AutoSwitchAccount { get; set; }
    public bool ProxyEnabled { get; set; }
    public string ProxyUrl { get; set; } = "";
    public string ProxyBypass { get; set; } = ProxyUrls.DefaultBypass;
    public bool ProxyForceHttp1 { get; set; }
    public bool StageUpdates { get; set; } = true;
    public bool EfficientIO { get; set; }
    public string Language { get; set; } = "zh-CN";
    public string OverviewRange { get; set; } = "weeklyQuota";
    public string PricingMode { get; set; } = "standard";
    public int ContextLimit { get; set; }
    public int SidebarProjectLimit { get; set; }

    public EnhancementSettings Clone() => new()
    {
        Enabled = Enabled, SshCommandPaste = SshCommandPaste, Compact = Compact,
        UserBubbleTint = UserBubbleTint, UserBubblePreset = UserBubblePreset, UserBubbleColor = UserBubbleColor,
        UserBubbleStrength = UserBubbleStrength, ContextRing = ContextRing, SpeedStats = SpeedStats, Timing = Timing,
        ToolDetails = ToolDetails, ResponseBranch = ResponseBranch, MessageEdit = MessageEdit,
        FileContextMenu = FileContextMenu, SessionSearch = SessionSearch, Progress = Progress,
        OverviewQuota = OverviewQuota, TitlebarQuickPanel = TitlebarQuickPanel,
        ComposerQuotaHalo = ComposerQuotaHalo, ComposerQuotaHaloWindow = ComposerQuotaHaloWindow,
        ComposerWorkingBeam = ComposerWorkingBeam, ComposerWorkingBeamPalette = ComposerWorkingBeamPalette,
        SubagentTelemetry = SubagentTelemetry, KeepTurnOutline = KeepTurnOutline, KeepOverviewOpen = KeepOverviewOpen,
        TaskbarBadge = TaskbarBadge, MacAutoRelaunch = MacAutoRelaunch, AutoCheckUpdates = AutoCheckUpdates,
        AutoInstallUpdates = AutoInstallUpdates, MultiAccount = MultiAccount, AccountSwitcher = AccountSwitcher,
        AccountViewMode = AccountViewMode, AccountQuotaWindow = AccountQuotaWindow, AutoSwitchAccount = AutoSwitchAccount,
        ProxyEnabled = ProxyEnabled, ProxyUrl = ProxyUrl, ProxyBypass = ProxyBypass, ProxyForceHttp1 = ProxyForceHttp1,
        StageUpdates = StageUpdates, EfficientIO = EfficientIO, Language = Language, OverviewRange = OverviewRange,
        PricingMode = PricingMode, ContextLimit = ContextLimit, SidebarProjectLimit = SidebarProjectLimit,
    };

    /// <summary>序列化为发给页面的紧凑 JSON（键顺序固定，空值不省略）。</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>逐值比较两份设置是否相同。</summary>
    public bool SameAs(EnhancementSettings? other) => other is not null && ToJson() == other.ToJson();

    /// <summary>
    /// 应用页面 settings.set 发来的补丁（移植上游 createSettingsStore().set）：
    /// 任何未知键或非法值都整体拒绝；成功时返回归一化后的完整设置。
    /// </summary>
    public EnhancementSettings? TryApplyPatch(JsonElement patch, out string? error)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            error = "设置格式无效";
            return null;
        }

        var merged = (JsonObject)JsonSerializer.SerializeToNode(this, Json)!;
        foreach (var property in patch.EnumerateObject())
        {
            if (!Keys.Contains(property.Name, StringComparer.Ordinal) || !IsValid(property.Name, property.Value))
            {
                error = "设置选项无效";
                return null;
            }
            merged[property.Name] = Coerce(property.Name, JsonSerializer.SerializeToNode(property.Value, Json));
        }

        error = null;
        return Normalize(merged) ?? new EnhancementSettings();
    }

    /// <summary>从任意 JSON 对象恢复设置：非法或缺失的键回退到默认值（移植上游 normalizeSettings）。</summary>
    public static EnhancementSettings FromJson(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)) return new EnhancementSettings();
        if (value.ValueKind != JsonValueKind.Object) return new EnhancementSettings();
        return Normalize(JsonSerializer.SerializeToNode(value, Json) as JsonObject) ?? new EnhancementSettings();
    }

    private static EnhancementSettings? Normalize(JsonObject? raw)
    {
        var defaults = (JsonObject)JsonSerializer.SerializeToNode(new EnhancementSettings(), Json)!;
        var result = new JsonObject();
        foreach (var key in Keys)
        {
            JsonNode? node = raw is not null && raw.TryGetPropertyValue(key, out var found) ? found : null;
            JsonElement value = node is null ? default : JsonSerializer.SerializeToElement(node, Json);
            result[key] = value.ValueKind != JsonValueKind.Undefined && IsValid(key, value)
                ? Coerce(key, node)
                : defaults[key]?.DeepClone();
        }
        return JsonSerializer.Deserialize<EnhancementSettings>(result, Json);
    }

    private static JsonNode? Coerce(string key, JsonNode? value) => key switch
    {
        "proxyUrl" => JsonValue.Create(ProxyUrls.NormalizeProxyUrl(value?.GetValue<string>()) ?? ""),
        "proxyBypass" => JsonValue.Create(ProxyUrls.NormalizeProxyBypass(value?.GetValue<string>()) ?? ProxyUrls.DefaultBypass),
        "userBubbleColor" => JsonValue.Create((value?.GetValue<string>() ?? "").Trim().ToUpperInvariant()),
        _ => NormalizeNumber(value),
    };

    /// <summary>与 JSON.stringify 一致：整数值的数字不带小数点输出（20.0 写成 20）。</summary>
    private static JsonNode? NormalizeNumber(JsonNode? value)
    {
        if (value is not JsonValue jsonValue || !jsonValue.TryGetValue<double>(out double number) || !double.IsFinite(number)) return value?.DeepClone();
        return Math.Truncate(number) == number && Math.Abs(number) < 9_007_199_254_740_992
            ? JsonValue.Create((long)number)
            : JsonValue.Create(number);
    }

    /// <summary>单个键的取值校验，规则与上游 settings.mjs 的 validSetting 完全一致。</summary>
    public static bool IsValid(string key, JsonElement value)
    {
        switch (key)
        {
            case "language":
                return IsOneOf(value, "zh-CN", "zh-TW", "en");
            case "overviewRange":
                return IsOneOf(value, OverviewRangeOptions);
            case "pricingMode":
                return IsOneOf(value, PricingModes);
            case "userBubblePreset":
                return IsOneOf(value, UserBubblePresets);
            case "userBubbleColor":
                return value.ValueKind == JsonValueKind.String && HexColor.IsMatch(value.GetString()!.Trim());
            case "userBubbleStrength":
                return TryGetInteger(value, out var strength) && strength is >= 10 and <= 100;
            case "accountViewMode":
                return IsOneOf(value, "list", "card");
            case "accountQuotaWindow":
                return IsOneOf(value, "5h", "weekly");
            case "composerQuotaHaloWindow":
                return IsOneOf(value, "auto", "weekly", "5h");
            case "composerWorkingBeamPalette":
                return IsOneOf(value, WorkingBeamPalettes);
            case "contextLimit":
                return IsOneOf(value, 0, 256000, 500000, 1000000);
            case "sidebarProjectLimit":
                return IsOneOf(value, 0, 1, 2, 3, 4, 5, 10, -1);
            case "proxyUrl":
                return value.ValueKind == JsonValueKind.String && ProxyUrls.IsValidProxyUrl(value.GetString());
            case "proxyBypass":
                return value.ValueKind == JsonValueKind.String && ProxyUrls.IsValidProxyBypass(value.GetString());
            default:
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False;
        }
    }

    private static bool IsOneOf(JsonElement value, params string[] options) =>
        value.ValueKind == JsonValueKind.String && options.Contains(value.GetString(), StringComparer.Ordinal);

    private static bool IsOneOf(JsonElement value, params double[] options) =>
        value.ValueKind == JsonValueKind.Number && options.Contains(value.GetDouble());

    private static bool TryGetInteger(JsonElement value, out double number)
    {
        number = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out number)) return false;
        return double.IsFinite(number) && Math.Truncate(number) == number;
    }
}
