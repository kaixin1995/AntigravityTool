using Core.Common.Logging;
using Core.Proxy.Stats;
using Xunit;

namespace Core.Proxy.Tests;

public class TrafficHistoryRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agy-traffic-test-" + Guid.NewGuid().ToString("N"));

    public TrafficHistoryRetentionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void TrafficHistory_separates_accounts_and_prunes_beyond_retention_days()
    {
        var store = new TrafficHistoryStore(_root);
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8));

        // 40 天前的旧数据（超过默认 30 天保留期）
        store.RecordDelta("old@example.com", 500, 1000, retentionDays: 60, now: now.AddDays(-40));
        // 保留期内的两个不同账号
        store.RecordDelta("alice@example.com", 1024, 2048, retentionDays: 30, now: now.AddDays(-5));
        store.RecordDelta("alice@example.com", 256, 512, retentionDays: 30, now: now);
        store.RecordDelta("bob@example.com", 100, 200, retentionDays: 30, now: now);
        store.Flush(retentionDays: 30, now: now);

        // 重新从磁盘加载，验证持久化 + 30 天裁剪 + 分账号聚合
        var reloaded = new TrafficHistoryStore(_root);
        var summaries = reloaded.GetAccountSummaries(retentionDays: 30, now: now);
        Assert.Equal(2, summaries.Count);
        Assert.Equal("alice@example.com", summaries[0].AccountEmail);
        Assert.Equal(1280UL, summaries[0].TotalUpBytes);
        Assert.Equal(2560UL, summaries[0].TotalDownBytes);
        Assert.Equal(2, summaries[0].ActiveDays);
        Assert.Equal("bob@example.com", summaries[1].AccountEmail);
        Assert.Equal(300UL, summaries[1].TotalBytes);

        // 自定义保留 3 天：alice 5 天前的记录应被裁剪
        int removed = reloaded.Prune(retentionDays: 3, now: now);
        Assert.Equal(1, removed);
        var shortSummaries = reloaded.GetAccountSummaries(retentionDays: 3, now: now);
        Assert.Equal(256UL, shortSummaries.Single(x => x.AccountEmail == "alice@example.com").TotalUpBytes);
    }

    [Fact]
    public void AppLog_PruneExpiredLogFiles_removes_files_older_than_retention_days()
    {
        var logsDir = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logsDir);
        var now = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(8));

        string oldLog = Path.Combine(logsDir, "app-20261015.log");
        string edgeLog = Path.Combine(logsDir, "app-20261110.log");
        string todayLog = Path.Combine(logsDir, "app-20261127.log");
        File.WriteAllText(oldLog, "old");
        File.WriteAllText(edgeLog, "edge");
        File.WriteAllText(todayLog, "today");

        int deleted = AppLog.PruneExpiredLogFiles(logsDir, retentionDays: 30, now: now);
        Assert.Equal(1, deleted);
        Assert.False(File.Exists(oldLog));
        Assert.True(File.Exists(edgeLog));
        Assert.True(File.Exists(todayLog));
    }
}
