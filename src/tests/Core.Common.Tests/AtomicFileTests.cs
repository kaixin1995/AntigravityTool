using Core.Common.Config;
using Core.Common.Io;
using Xunit;

namespace Core.Common.Tests;

public class AtomicFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "agm-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void WriteText_CreatesFile()
    {
        var path = Path.Combine(_dir, "a.json");
        AtomicFile.WriteText(path, "hello");
        Assert.Equal("hello", File.ReadAllText(path));
    }

    [Fact]
    public void WriteText_Replace_LeavesBackup()
    {
        var path = Path.Combine(_dir, "a.json");
        AtomicFile.WriteText(path, "v1");
        AtomicFile.WriteText(path, "v2");
        Assert.Equal("v2", File.ReadAllText(path));
        Assert.Equal("v1", File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public void ConfigStore_RoundTrip()
    {
        var store = new ConfigStore(_dir);
        var config = store.Load();
        Assert.NotNull(config);
        // 内置规则组应已注入
        Assert.Contains(config.Proxy.RuleSets, r => r.Id == Core.Common.Config.BuiltinRules.AntigravityId);

        config.Language = "en";
        store.Save(config);

        var reloaded = new ConfigStore(_dir).Load();
        Assert.Equal("en", reloaded.Language);
    }

    [Fact]
    public void ConfigStore_CorruptedMain_FallsBackToBackup()
    {
        var store = new ConfigStore(_dir);
        var config = store.Load();
        config.Language = "ja";
        store.Save(config); // 第一次写：无 .bak
        config.Language = "ko";
        store.Save(config); // 第二次写：main=ko, bak=ja

        // 破坏主文件
        File.WriteAllText(Path.Combine(_dir, "config.json"), "{{{broken");

        var reloaded = store.Load();
        Assert.Equal("ja", reloaded.Language);
    }

    [Fact]
    public void ConfigStore_LegacyManageThroughProxy_MigratesToSelfProxyMode()
    {
        Directory.CreateDirectory(_dir);
        // 旧版配置：manageThroughProxy=true 且无 selfProxyMode
        File.WriteAllText(Path.Combine(_dir, "config.json"), """
        {
          "proxy": {
            "manageThroughProxy": true,
            "upstream": { "host": "127.0.0.1", "port": 7890 }
          }
        }
        """);

        var store = new ConfigStore(_dir);
        var loaded = store.Load();
        Assert.Equal(SelfProxyModes.Upstream, loaded.Proxy.SelfProxyMode);
        Assert.True(loaded.Proxy.ManageThroughProxy);

        // 切换为 direct 后落盘，再重载应保留 direct 且同步 ManageThroughProxy=false
        loaded.Proxy.SetSelfProxyMode(SelfProxyModes.Direct);
        store.Save(loaded);
        var reloaded = new ConfigStore(_dir).Load();
        Assert.Equal(SelfProxyModes.Direct, reloaded.Proxy.EffectiveSelfProxyMode);
        Assert.False(reloaded.Proxy.ManageThroughProxy);

        // 旧版配置：manageThroughProxy=false 且无 selfProxyMode → 默认 system（自动跟随系统代理/直连）
        File.WriteAllText(Path.Combine(_dir, "config.json"), """
        {
          "proxy": { "manageThroughProxy": false }
        }
        """);
        var defaultMode = new ConfigStore(_dir).Load();
        Assert.Equal(SelfProxyModes.System, defaultMode.Proxy.EffectiveSelfProxyMode);
        // 旧版配置未指定 localRelayPort 时，自动落到默认稳定端口 27890
        Assert.Equal(ProxySectionConfig.DefaultLocalRelayPort, defaultMode.Proxy.EffectiveLocalRelayPort);

        defaultMode.Proxy.LocalRelayPort = 28901;
        store.Save(defaultMode);
        var customPort = new ConfigStore(_dir).Load();
        Assert.Equal(28901, customPort.Proxy.EffectiveLocalRelayPort);

        // 非法或 0 端口回退至默认稳定端口
        customPort.Proxy.LocalRelayPort = 0;
        Assert.Equal(ProxySectionConfig.DefaultLocalRelayPort, customPort.Proxy.EffectiveLocalRelayPort);
    }
}
