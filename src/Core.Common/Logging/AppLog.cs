using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Core.Common.Logging;

/// <summary>日志级别（UI 展示用）。</summary>
public enum AppLogLevel { Debug, Info, Warning, Error }

public record AppLogEntry(DateTimeOffset Timestamp, AppLogLevel Level, string Message);

/// <summary>
/// 全局日志门面：文件滚动 + 内存环形缓冲（供 UI「日志」页消费）。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly Queue<AppLogEntry> Buffer = new();
    private const int BufferCapacity = 3000;

    private static Logger? _logger;
    public static event Action<AppLogEntry>? EntryAdded;

    public static IReadOnlyList<AppLogEntry> Snapshot
    {
        get { lock (Gate) return Buffer.ToList(); }
    }

    public static void Initialize(string logDirectory)
    {
        lock (Gate)
        {
            if (_logger is not null) return;
            Directory.CreateDirectory(logDirectory);
            _logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File(
                    Path.Combine(logDirectory, "app-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }
        Info($"日志初始化完成：{logDirectory}");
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

    public static void Debug(string message) => Write(AppLogLevel.Debug, message, null);
    public static void Info(string message) => Write(AppLogLevel.Info, message, null);
    public static void Warn(string message) => Write(AppLogLevel.Warning, message, null);
    public static void Error(string message, Exception? ex = null) => Write(AppLogLevel.Error, message, ex);

    private static void Write(AppLogLevel level, string message, Exception? ex)
    {
        var entry = new AppLogEntry(DateTimeOffset.Now, level, message);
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
