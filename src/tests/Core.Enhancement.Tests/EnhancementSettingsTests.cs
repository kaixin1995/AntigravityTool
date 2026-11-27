using System.Text.Json;
using Core.Enhancement.Settings;

namespace Core.Enhancement.Tests;

public class EnhancementSettingsTests
{
    // 上游 lib/settings.mjs DEFAULT_SETTINGS 的键与顺序
    private static readonly string[] UpstreamKeys =
    {
        "enabled", "sshCommandPaste", "compact", "userBubbleTint", "userBubblePreset", "userBubbleColor", "userBubbleStrength",
        "contextRing", "speedStats", "timing", "toolDetails", "responseBranch", "messageEdit", "fileContextMenu", "sessionSearch",
        "progress", "overviewQuota", "titlebarQuickPanel", "composerQuotaHalo", "composerQuotaHaloWindow", "composerWorkingBeam",
        "composerWorkingBeamPalette", "subagentTelemetry", "keepTurnOutline", "keepOverviewOpen", "taskbarBadge", "macAutoRelaunch",
        "autoCheckUpdates", "autoInstallUpdates", "multiAccount", "accountSwitcher", "accountViewMode", "accountQuotaWindow",
        "autoSwitchAccount", "proxyEnabled", "proxyUrl", "proxyBypass", "proxyForceHttp1", "stageUpdates", "efficientIO",
        "language", "overviewRange", "pricingMode", "contextLimit", "sidebarProjectLimit",
    };

    private static JsonElement Value(EnhancementSettings settings, string key) =>
        JsonDocument.Parse(settings.ToJson()).RootElement.GetProperty(key);

    [Fact]
    public void Keys_match_upstream_names_and_order()
    {
        Assert.Equal(45, UpstreamKeys.Length);
        Assert.Equal(UpstreamKeys, EnhancementSettings.Keys);
    }

    [Fact]
    public void Defaults_enable_only_slim_core_features()
    {
        var settings = new EnhancementSettings();
        using var document = JsonDocument.Parse(settings.ToJson());
        var root = document.RootElement;
        Assert.Equal(45, root.EnumerateObject().Count());
        // 核心保留项默认开启
        Assert.True(Value(settings, "enabled").GetBoolean());
        Assert.True(Value(settings, "contextRing").GetBoolean());
        Assert.True(Value(settings, "speedStats").GetBoolean());
        Assert.True(Value(settings, "overviewQuota").GetBoolean());
        Assert.True(Value(settings, "composerWorkingBeam").GetBoolean());
        Assert.Equal("zh-CN", Value(settings, "language").GetString());
        Assert.Equal("gemini", Value(settings, "composerWorkingBeamPalette").GetString());

        // 已做减法的冗余功能默认全部关闭
        Assert.False(Value(settings, "composerQuotaHalo").GetBoolean());
        Assert.False(Value(settings, "autoCheckUpdates").GetBoolean());
        Assert.False(Value(settings, "multiAccount").GetBoolean());
        Assert.False(Value(settings, "titlebarQuickPanel").GetBoolean());
        Assert.False(Value(settings, "fileContextMenu").GetBoolean());
        Assert.False(Value(settings, "sessionSearch").GetBoolean());
        Assert.False(Value(settings, "subagentTelemetry").GetBoolean());
        Assert.False(Value(settings, "messageEdit").GetBoolean());
        Assert.False(Value(settings, "macAutoRelaunch").GetBoolean());
        Assert.False(Value(settings, "stageUpdates").GetBoolean());
        Assert.False(Value(settings, "efficientIO").GetBoolean());
        Assert.False(Value(settings, "compact").GetBoolean());
        Assert.False(Value(settings, "timing").GetBoolean());

        Assert.Equal("weeklyQuota", Value(settings, "overviewRange").GetString());
        Assert.Equal("standard", Value(settings, "pricingMode").GetString());
        Assert.Equal("accent", Value(settings, "userBubblePreset").GetString());
        Assert.Equal("#2F75C3", Value(settings, "userBubbleColor").GetString());
        Assert.Equal(20, Value(settings, "userBubbleStrength").GetInt32());
        Assert.Equal(ProxyUrls.DefaultBypass, Value(settings, "proxyBypass").GetString());
        Assert.Equal("", Value(settings, "proxyUrl").GetString());
        Assert.Equal("auto", Value(settings, "composerQuotaHaloWindow").GetString());
        Assert.Equal("list", Value(settings, "accountViewMode").GetString());
        Assert.Equal("5h", Value(settings, "accountQuotaWindow").GetString());
    }

    [Fact]
    public void ToJson_round_trips_every_key()
    {
        var original = new EnhancementSettings();
        var restored = EnhancementSettings.FromJson(TestSupport.Json(original.ToJson()));
        Assert.NotNull(restored);
        Assert.Equal(original.ToJson(), restored!.ToJson());
    }

    [Fact]
    public void Patch_merges_and_coerces_like_upstream_store()
    {
        var store = new InMemoryEnhancementSettingsStore();
        int changes = 0;
        store.Changed += () => changes++;

        Assert.True(Set(store, """{"compact":false,"timing":false}"""));
        Assert.Equal(JsonValueKind.False, Value(store.Get(), "compact").ValueKind);
        Assert.Equal(JsonValueKind.False, Value(store.Get(), "userBubbleTint").ValueKind);

        Assert.True(Set(store, """{"userBubbleTint":true,"userBubblePreset":"sage","userBubbleColor":"#3d7a64","userBubbleStrength":100}"""));
        Assert.Equal("#3D7A64", Value(store.Get(), "userBubbleColor").GetString());
        Assert.Equal(100, Value(store.Get(), "userBubbleStrength").GetInt32());

        Assert.True(Set(store, """{"overviewQuota":true,"composerQuotaHaloWindow":"weekly","composerWorkingBeamPalette":"aurora"}"""));
        Assert.Equal("weekly", Value(store.Get(), "composerQuotaHaloWindow").GetString());
        Assert.Equal("aurora", Value(store.Get(), "composerWorkingBeamPalette").GetString());

        Assert.True(Set(store, """{"composerQuotaHaloWindow":"5h","composerWorkingBeamPalette":"quota"}"""));
        Assert.Equal("5h", Value(store.Get(), "composerQuotaHaloWindow").GetString());
        Assert.Equal("quota", Value(store.Get(), "composerWorkingBeamPalette").GetString());

        Assert.True(Set(store, """{"multiAccount":true,"accountSwitcher":false,"accountViewMode":"card","accountQuotaWindow":"weekly","autoSwitchAccount":true}"""));
        Assert.True(Value(store.Get(), "multiAccount").GetBoolean());
        Assert.Equal("card", Value(store.Get(), "accountViewMode").GetString());

        Assert.True(Set(store, """{"proxyEnabled":true,"proxyUrl":"http://127.0.0.1:7897/","proxyBypass":"192.168.0.0/16","proxyForceHttp1":true}"""));
        Assert.Equal("http://127.0.0.1:7897", Value(store.Get(), "proxyUrl").GetString());
        Assert.Equal("localhost,127.0.0.1,::1,192.168.0.0/16", Value(store.Get(), "proxyBypass").GetString());

        Assert.True(Set(store, """{"sidebarProjectLimit":3}"""));
        Assert.Equal(3, Value(store.Get(), "sidebarProjectLimit").GetInt32());
        Assert.True(Set(store, """{"sidebarProjectLimit":-1}"""));
        Assert.Equal(-1, Value(store.Get(), "sidebarProjectLimit").GetInt32());

        Assert.True(Set(store, """{"language":"en","contextLimit":1000000}"""));
        Assert.Equal(1000000, Value(store.Get(), "contextLimit").GetInt32());
        Assert.Equal("en", Value(store.Get(), "language").GetString());

        Assert.True(Set(store, """{"overviewRange":"24h","pricingMode":"promo","enabled":false}"""));
        Assert.Equal("24h", Value(store.Get(), "overviewRange").GetString());
        Assert.Equal("promo", Value(store.Get(), "pricingMode").GetString());
        Assert.Equal(JsonValueKind.False, Value(store.Get(), "enabled").ValueKind);
        Assert.Equal(10, changes);
    }

    [Fact]
    public void Patch_rejects_unknown_or_invalid_values_without_changing_current()
    {
        var store = new InMemoryEnhancementSettingsStore();
        Assert.True(Set(store, """{"compact":false}"""));
        string before = store.Get().ToJson();
        int changes = 0;
        store.Changed += () => changes++;

        string[] invalid =
        {
            "[]", "\"text\"", "null",
            """{"compact":"false"}""", """{"userBubbleTint":"yes"}""", """{"userBubblePreset":"neon"}""",
            """{"userBubbleColor":"red"}""", """{"userBubbleColor":"#123;color:red"}""",
            """{"userBubbleStrength":5}""", """{"userBubbleStrength":105}""", """{"userBubbleStrength":20.5}""",
            """{"sessionSearch":"yes"}""", """{"composerQuotaHaloWindow":"1d"}""", """{"unknown":true}""", """{"toString":false}""",
            """{"language":"invalid"}""", """{"overviewRange":"custom"}""", """{"pricingMode":"batch"}""", """{"pricingMode":true}""",
            """{"accountViewMode":"grid"}""", """{"accountQuotaWindow":"1h"}""",
            """{"proxyUrl":"ftp://127.0.0.1:21"}""", """{"proxyUrl":"http://127.0.0.1:7897;calc"}""",
            """{"proxyBypass":"localhost\"bad"}""", """{"contextLimit":999999}""", """{"enabled":1}""",
        };

        foreach (string patch in invalid)
        {
            var result = store.SetPatch(TestSupport.Json(patch), out var error);
            Assert.Null(result);
            Assert.Contains("设置", error);
        }

        Assert.Equal(before, store.Get().ToJson());
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Upstream_defaults_object_is_accepted_as_a_patch()
    {
        // 页面里"恢复默认设置"会把脚本内置的上游默认值整份发过来，必须全部判为合法。
        var store = new InMemoryEnhancementSettingsStore();
        Assert.True(Set(store, """{"composerQuotaHalo":false,"composerWorkingBeam":false,"autoCheckUpdates":true,"proxyBypass":"localhost,127.0.0.1,::1"}"""));
        Assert.Equal(JsonValueKind.False, Value(store.Get(), "composerQuotaHalo").ValueKind);
        Assert.Equal(JsonValueKind.True, Value(store.Get(), "autoCheckUpdates").ValueKind);
    }

    [Fact]
    public void FromJson_falls_back_per_key_and_accepts_integer_written_as_float()
    {
        var restored = EnhancementSettings.FromJson(TestSupport.Json(
            """{"compact":false,"language":"klingon","contextLimit":256000.0,"userBubbleStrength":50.0,"sidebarProjectLimit":5.0}"""));
        Assert.NotNull(restored);
        Assert.Equal(JsonValueKind.False, Value(restored!, "compact").ValueKind);
        Assert.Equal("zh-CN", Value(restored!, "language").GetString());
        Assert.Equal(256000, Value(restored!, "contextLimit").GetInt32());
        Assert.Equal(50, Value(restored!, "userBubbleStrength").GetInt32());
        Assert.Equal(5, Value(restored!, "sidebarProjectLimit").GetInt32());
        Assert.Contains("\"contextLimit\":256000,\"sidebarProjectLimit\":5", restored!.ToJson());
        Assert.Contains("\"userBubbleStrength\":50,", restored.ToJson());

        Assert.Equal(new EnhancementSettings().ToJson(), EnhancementSettings.FromJson(default).ToJson());
        Assert.Equal(new EnhancementSettings().ToJson(), EnhancementSettings.FromJson(TestSupport.Json("[]")).ToJson());
        Assert.Equal(new EnhancementSettings().ToJson(), EnhancementSettings.FromJson(TestSupport.Json("null")).ToJson());
    }

    [Theory]
    [InlineData("contextLimit", "0", true)]
    [InlineData("contextLimit", "256000", true)]
    [InlineData("contextLimit", "500000", true)]
    [InlineData("contextLimit", "1000000", true)]
    [InlineData("contextLimit", "100", false)]
    [InlineData("sidebarProjectLimit", "10", true)]
    [InlineData("sidebarProjectLimit", "6", false)]
    [InlineData("proxyUrl", "\"socks5h://127.0.0.1:1080\"", true)]
    [InlineData("proxyUrl", "\"\"", true)]
    [InlineData("proxyBypass", "\"\"", true)]
    [InlineData("proxyBypass", "\"localhost\\\"$(whoami)\"", false)]
    [InlineData("keepTurnOutline", "false", true)]
    [InlineData("keepTurnOutline", "0", false)]
    public void IsValid_follows_upstream_rules(string key, string value, bool expected)
    {
        Assert.Equal(expected, EnhancementSettings.IsValid(key, TestSupport.Json(value)));
    }

    private static bool Set(InMemoryEnhancementSettingsStore store, string json) =>
        store.SetPatch(TestSupport.Json(json), out _) is not null;
}
