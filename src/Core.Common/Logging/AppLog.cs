using System.Globalization;
using System.Text.RegularExpressions;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Core.Common.Logging;

/// <summary>日志级别（UI 展示用）。</summary>
public enum AppLogLevel { Debug, Info, Warning, Error }

public record AppLogEntry(DateTimeOffset Timestamp, AppLogLevel Level, string Message, string? Account = null);

/// <summary>
/// 全局日志门面：文件滚动 + 内存环形缓冲（供 UI「日志」页消费）+ 可配置保留天数清理。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly Queue<AppLogEntry> Buffer = new();
    private const int BufferCapacity = 3000;
    private static readonly Regex LogDatePattern = new(@"^app-(\d{8})\.log$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EmailPattern = new(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.Compiled);

    private static Logger? _logger;
    private static string? _logDirectory;
    private static int _retentionDays = 30;

    public static event Action<AppLogEntry>? EntryAdded;

    public static int RetentionDays
    {
        get { lock (Gate) return _retentionDays; }
    }

    public static IReadOnlyList<AppLogEntry> Snapshot
    {
        get { lock (Gate) return Buffer.ToList(); }
    }

    public static void Initialize(string logDirectory, int retentionDays = 30)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        lock (Gate)
        {
            if (_logger is not null) return;
            _logDirectory = logDirectory;
            _retentionDays = clamped;
            Directory.CreateDirectory(logDirectory);
            _logger = CreateFileLogger(logDirectory, clamped);
        }
        PruneExpiredLogFiles(logDirectory, clamped);
        Info($"日志初始化完成：{logDirectory}（保留 {clamped} 天）");
    }

    /// <summary>更新日志保留天数并立即清理超过保留期的历史日志文件。</summary>
    public static int ApplyRetention(string? logDirectory, int retentionDays)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        string? dir;
        Logger? oldLogger = null;
        lock (Gate)
        {
            dir = string.IsNullOrWhiteSpace(logDirectory) ? _logDirectory : logDirectory;
            bool needRecreate = _logger is not null && _retentionDays != clamped && !string.IsNullOrWhiteSpace(dir);
            _retentionDays = clamped;
            if (needRecreate && dir is not null)
            {
                oldLogger = _logger;
                Directory.CreateDirectory(dir);
                _logger = CreateFileLogger(dir, clamped);
            }
        }
        try { oldLogger?.Dispose(); } catch { /* ignore */ }
        return string.IsNullOrWhiteSpace(dir) ? 0 : PruneExpiredLogFiles(dir, clamped);
    }

    /// <summary>删除指定目录中早于 retentionDays 天的 app-yyyyMMdd.log 文件。</summary>
    public static int PruneExpiredLogFiles(string logDirectory, int retentionDays, DateTimeOffset? now = null)
    {
        int clamped = Math.Clamp(retentionDays <= 0 ? 30 : retentionDays, 1, 365);
        if (!Directory.Exists(logDirectory)) return 0;

        var cutoffLocalDate = (now ?? DateTimeOffset.Now).ToLocalTime().Date.AddDays(-clamped);
        var cutoffUtc = (now ?? DateTimeOffset.UtcNow).UtcDateTime.AddDays(-clamped);
        int deleted = 0;
        try
        {
            foreach (var file in Directory.GetFiles(logDirectory, "app-*.log"))
            {
                try
                {
                    string name = Path.GetFileName(file);
                    bool expired;
                    var match = LogDatePattern.Match(name);
                    if (match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                    {
                        expired = fileDate.Date < cutoffLocalDate;
                    }
                    else
                    {
                        expired = File.GetLastWriteTimeUtc(file) < cutoffUtc;
                    }
                    if (!expired) continue;
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // 文件可能正被占用，跳过即可
                }
            }
        }
        catch
        {
            // 目录读取失败忽略
        }
        return deleted;
    }

    public static void Shutdown()
    {
        Logger? logger;
        lock (Gate)
        {
            logger = _logger;
            _logger = null;
        }
        try { logger?.Dispose(); } catch { /* ignore */ }
    }

    public static void Debug(string message, string? account = null) => Write(AppLogLevel.Debug, message, null, account);
    public static void Info(string message, string? account = null) => Write(AppLogLevel.Info, message, null, account);
    public static void Warn(string message, string? account = null) => Write(AppLogLevel.Warning, message, null, account);
    public static void Error(string message, Exception? ex = null, string? account = null) => Write(AppLogLevel.Error, message, ex, account);

    private static Logger CreateFileLogger(string logDirectory, int retentionDays) =>
        new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(
                Path.Combine(logDirectory, "app-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: retentionDays,
                outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

    private static string? DetectAccount(string? explicitAccount, string message)
    {
        if (!string.IsNullOrWhiteSpace(explicitAccount))
            return explicitAccount.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(message)) return null;
        var match = EmailPattern.Match(message);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static void Write(AppLogLevel level, string message, Exception? ex, string? account)
    {
        string? detectedAccount = DetectAccount(account, message);
        var entry = new AppLogEntry(DateTimeOffset.Now, level, message, detectedAccount);
        Logger? logger;
        lock (Gate)
        {
            Buffer.Enqueue(entry);
            while (Buffer.Count > BufferCapacity) Buffer.Dequeue();
            logger = _logger;
        }
        try { EntryAdded?.Invoke(entry); } catch { /* 避免日志订阅方异常阻断业务 */ }
        try { logger?.Write(ToSerilog(level), ex, "{Message}", message); } catch { /* ignore */ }
    }

    private static LogEventLevel ToSerilog(AppLogLevel level) => level switch
    {
        AppLogLevel.Debug => LogEventLevel.Debug,
        AppLogLevel.Info => LogEventLevel.Information,
        AppLogLevel.Warning => LogEventLevel.Warning,
        _ => LogEventLevel.Error,
    };
}
