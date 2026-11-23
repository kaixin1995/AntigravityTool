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
    private int _polling;
    private int _disposed;

    public event Action<TrafficSample>? Sampled;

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
        lock (_gate)
        {
            _lastUp = 0;
            _lastDown = 0;
            _lastTime = _clock.Elapsed.TotalSeconds;
            _hasBaseline = false;
        }
        try { _timer.Start(); } catch (ObjectDisposedException) { }
    }

    public void Stop()
    {
        try { _timer.Stop(); } catch (ObjectDisposedException) { }
        ulong totalUp, totalDown;
        lock (_gate)
        {
            totalUp = _lastUp;
            totalDown = _lastDown;
            _hasBaseline = false;
        }
        if (Volatile.Read(ref _disposed) == 0)
        {
            try { Sampled?.Invoke(new TrafficSample(0, 0, totalUp, totalDown)); } catch { }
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
                    ulong deltaUp = up >= _lastUp ? up - _lastUp : up;
                    ulong deltaDown = down >= _lastDown ? down - _lastDown : down;
                    sample = new TrafficSample(deltaUp / dt, deltaDown / dt, up, down);
                    _lastUp = up;
                    _lastDown = down;
                    _lastTime = now;
                }
            }
            if (Volatile.Read(ref _disposed) == 0)
                Sampled?.Invoke(sample);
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
        try { _timer.Stop(); } catch { }
        try { _timer.Dispose(); } catch { }
    }
}
