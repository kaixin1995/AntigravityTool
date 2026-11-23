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
}
