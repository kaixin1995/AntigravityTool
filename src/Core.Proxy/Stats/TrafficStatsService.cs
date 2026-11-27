using System.Diagnostics;
using Core.Proxy.Interop;

namespace Core.Proxy.Stats;

public record TrafficSample(double UpBps, double DownBps, ulong TotalUp, ulong TotalDown);

/// <summary>轮询 aio_getUP/getDL 做差分得到实时速率（防重启计数器归零下溢 + 防重入）。</summary>
public sealed class TrafficStatsService : IDisposable
{
    private readonly IAioInterop _aio;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Timers.Timer _timer;
    private readonly object _gate = new();
    private ulong _lastUp, _lastDown;
    private double _lastTime;
    private bool _hasBaseline;
    private bool _running;
    private bool _paused;
    private int _polling;
    private int _disposed;

    public bool IsPaused
    {
        get { lock (_gate) return _paused; }
    }

    public event Action<TrafficSample>? Sampled;
    /// <summary>每次采样周期内新增的上下行字节数（仅增量，用于按账号持久化统计）。</summary>
    public event Action<ulong, ulong>? DeltaSampled;

    public TrafficStatsService(IAioInterop aio, double intervalSeconds = 1.0)
    {
        _aio = aio;
        _lastTime = _clock.Elapsed.TotalSeconds;
        _timer = new System.Timers.Timer(TimeSpan.FromSeconds(intervalSeconds));
        _timer.Elapsed += (_, _) => Poll();
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        bool shouldStartTimer;
        lock (_gate)
        {
            _running = true;
            _lastUp = 0;
            _lastDown = 0;
            _lastTime = _clock.Elapsed.TotalSeconds;
            _hasBaseline = false;
            shouldStartTimer = !_paused;
        }
        if (shouldStartTimer)
        {
            try { _timer.Start(); } catch (ObjectDisposedException) { }
        }
    }

    public void Stop()
    {
        try { _timer.Stop(); } catch (ObjectDisposedException) { }
        ulong totalUp, totalDown;
        lock (_gate)
        {
            _running = false;
            totalUp = _lastUp;
            totalDown = _lastDown;
            _hasBaseline = false;
        }
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { Sampled?.Invoke(new TrafficSample(0, 0, totalUp, totalDown)); } catch { }
        }
    }

    /// <summary>
    /// 暂停或恢复周期采样（主窗口最小化/隐藏到托盘或切换到非监控页时暂停，零后台每秒唤醒；
    /// 恢复时重置时间基线避免产生虚假峰值并立即刷新累计字节）。
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        bool needResume = false;
        lock (_gate)
        {
            if (_paused == paused) return;
            _paused = paused;
            if (paused)
            {
                _hasBaseline = false;
            }
            else if (_running)
            {
                _hasBaseline = false;
                needResume = true;
            }
        }

        if (paused)
        {
            try { _timer.Stop(); } catch (ObjectDisposedException) { }
        }
        else if (needResume)
        {
            try { _timer.Start(); } catch (ObjectDisposedException) { }
            _ = Task.Run(SampleOnce);
        }
    }

    /// <summary>执行单次采样（同时供单测直接调用验证无符号差值安全）。</summary>
    public TrafficSample? SampleOnce()
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        if (Interlocked.Exchange(ref _polling, 1) != 0) return null;
        try
        {
            ulong up = _aio.GetUploadedBytes();
            ulong down = _aio.GetDownloadedBytes();
            double now = _clock.Elapsed.TotalSeconds;

            TrafficSample sample;
            ulong deltaUp = 0, deltaDown = 0;
            lock (_gate)
            {
                double dt = now - _lastTime;
                if (!_hasBaseline || dt <= 0)
                {
                    _lastUp = up;
                    _lastDown = down;
                    _lastTime = now;
                    _hasBaseline = true;
                    sample = new TrafficSample(0, 0, up, down);
                }
                else
                {
                    // 代理重启会清零原生计数器（up < _lastUp），防止 ulong 无符号下溢
                    deltaUp = up >= _lastUp ? up - _lastUp : up;
                    deltaDown = down >= _lastDown ? down - _lastDown : down;
                    sample = new TrafficSample(deltaUp / dt, deltaDown / dt, up, down);
                    _lastUp = up;
                    _lastDown = down;
                    _lastTime = now;
                }
            }
            if (Volatile.Read(ref _disposed) == 0)
            {
                Sampled?.Invoke(sample);
                if (deltaUp > 0 || deltaDown > 0)
                {
                    try { DeltaSampled?.Invoke(deltaUp, deltaDown); } catch { }
                }
            }
            return sample;
        }
        catch
        {
            // DLL 已卸载等情况，静默
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _polling, 0);
        }
    }

    private void Poll() => SampleOnce();

    public static string FormatBytes(double bytes)
    {
        string[] units = { "B/s", "KiB/s", "MiB/s", "GiB/s" };
        double v = Math.Max(0, bytes);
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]}";
    }

    public static string FormatBytesStatic(ulong bytes)
    {
        string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Sampled = null;
        DeltaSampled = null;
        try { _timer.Stop(); } catch { }
        try { _timer.Dispose(); } catch { }
    }
}
