using System.Globalization;
using System.Text.Json;
using Core.Common.Io;

namespace Core.Proxy.Stats;

/// <summary>单日单账号的代理流量明细记录。</summary>
public sealed class DailyAccountTrafficRecord
{
    public string Date { get; set; } = "";
    public string AccountEmail { get; set; } = "";
    public ulong UpBytes { get; set; }
    public ulong DownBytes { get; set; }
}

/// <summary>保留期内按账号汇总的代理流量视图。</summary>
public sealed record AccountTrafficSummary(
    string AccountEmail,
    ulong TotalUpBytes,
    ulong TotalDownBytes,
    int ActiveDays,
    string LastDate)
{
    public ulong TotalBytes => TotalUpBytes + TotalDownBytes;
}

/// <summary>
/// 按账号区分的进程代理流量明细持久化存储（traffic-history.json）。
/// 自动按保留天数（默认 30 天，可自定义）滚动清理过期明细，避免磁盘无限膨胀。
/// </summary>
public sealed class TrafficHistoryStore
{
    public const string UnassignedAccount = "(未识别账号)";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly List<DailyAccountTrafficRecord> _records = new();
    private DateTimeOffset _lastFlushUtc = DateTimeOffset.MinValue;
    private bool _dirty;

    public TrafficHistoryStore(string dataDirectory)
    {
        _filePath = Path.Combine(dataDirectory, "traffic-history.json");
        Load();
    }

    public string FilePath => _filePath;

    /// <summary>累加一次采样周期的上下行流量增量，按当天日期与当前账号归档。</summary>
    public void RecordDelta(string? accountEmail, ulong deltaUp, ulong deltaDown, int retentionDays = 30, DateTimeOffset? now = null)
    {
        if (deltaUp == 0 && deltaDown == 0) return;
        var current = now ?? DateTimeOffset.Now;
        string day = current.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string account = NormalizeAccount(accountEmail);
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);

        bool shouldFlush;
        lock (_gate)
        {
            var existing = _records.FirstOrDefault(r =>
                string.Equals(r.Date, day, StringComparison.Ordinal)
                && string.Equals(r.AccountEmail, account, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new DailyAccountTrafficRecord { Date = day, AccountEmail = account };
                _records.Add(existing);
            }
            existing.UpBytes += deltaUp;
            existing.DownBytes += deltaDown;
            _dirty = true;
            PruneLocked(clamped, current);
            shouldFlush = (DateTimeOffset.UtcNow - _lastFlushUtc) >= TimeSpan.FromSeconds(15);
            if (shouldFlush) SaveLocked();
        }
    }

    /// <summary>将内存中尚未落盘的流量明细立即写入磁盘。</summary>
    public void Flush(int retentionDays = 30, DateTimeOffset? now = null)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        lock (_gate)
        {
            int removed = PruneLocked(clamped, now ?? DateTimeOffset.Now);
            if (_dirty || removed > 0) SaveLocked();
        }
    }

    /// <summary>按保留天数清理过期流量明细，返回被删除的记录条数。</summary>
    public int Prune(int retentionDays = 30, DateTimeOffset? now = null)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        lock (_gate)
        {
            int removed = PruneLocked(clamped, now ?? DateTimeOffset.Now);
            if (removed > 0 || _dirty) SaveLocked();
            return removed;
        }
    }

    /// <summary>读取保留期内按账号聚合的流量明细（总流量从高到低排序）。</summary>
    public IReadOnlyList<AccountTrafficSummary> GetAccountSummaries(int retentionDays = 30, DateTimeOffset? now = null)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        var cutoff = (now ?? DateTimeOffset.Now).ToLocalTime().Date.AddDays(-(clamped - 1));
        lock (_gate)
        {
            return _records
                .Where(r => TryParseDate(r.Date, out var d) && d >= cutoff && (r.UpBytes > 0 || r.DownBytes > 0))
                .GroupBy(r => NormalizeAccount(r.AccountEmail), StringComparer.OrdinalIgnoreCase)
                .Select(g => new AccountTrafficSummary(
                    AccountEmail: g.Key,
                    TotalUpBytes: g.Aggregate(0UL, (acc, x) => acc + x.UpBytes),
                    TotalDownBytes: g.Aggregate(0UL, (acc, x) => acc + x.DownBytes),
                    ActiveDays: g.Select(x => x.Date).Distinct(StringComparer.Ordinal).Count(),
                    LastDate: g.Max(x => x.Date) ?? ""))
                .OrderByDescending(x => x.TotalBytes)
                .ToList();
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            _records.Clear();
            if (!File.Exists(_filePath)) return;
            try
            {
                var loaded = JsonSerializer.Deserialize<List<DailyAccountTrafficRecord>>(File.ReadAllText(_filePath), JsonOptions);
                if (loaded is null) return;
                foreach (var item in loaded)
                {
                    if (item is null || !TryParseDate(item.Date, out _)) continue;
                    _records.Add(new DailyAccountTrafficRecord
                    {
                        Date = item.Date.Trim(),
                        AccountEmail = NormalizeAccount(item.AccountEmail),
                        UpBytes = item.UpBytes,
                        DownBytes = item.DownBytes,
                    });
                }
            }
            catch
            {
                // 文件损坏时安静回退为空列表，不阻断代理启动
            }
        }
    }

    private int PruneLocked(int retentionDays, DateTimeOffset now)
    {
        var cutoff = now.ToLocalTime().Date.AddDays(-(retentionDays - 1));
        int before = _records.Count;
        _records.RemoveAll(r => !TryParseDate(r.Date, out var d) || d < cutoff);
        return before - _records.Count;
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_records.OrderByDescending(r => r.Date).ThenBy(r => r.AccountEmail).ToList(), JsonOptions);
            AtomicFile.WriteText(_filePath, json);
            _dirty = false;
            _lastFlushUtc = DateTimeOffset.UtcNow;
        }
        catch
        {
            // 写盘失败保持 dirty，下次再重试
        }
    }

    private static bool TryParseDate(string? date, out DateTime parsed) =>
        DateTime.TryParseExact(date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed);

    private static string NormalizeAccount(string? accountEmail)
    {
        if (string.IsNullOrWhiteSpace(accountEmail)) return UnassignedAccount;
        return accountEmail.Trim().ToLowerInvariant();
    }
}
