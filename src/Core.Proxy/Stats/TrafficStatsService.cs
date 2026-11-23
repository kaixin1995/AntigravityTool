using System.Diagnostics;
using Core.Proxy.Interop;

namespace Core.Proxy.Stats;

public record TrafficSample(double UpBps, double DownBps, ulong TotalUp, ulong TotalDown);

/// <summary>轮询 aio_getUP/getDL 做差分得到实时速率。</summary>
public sealed class TrafficStatsService : IDisposable
{
    private readonly IAioInterop _aio;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Timers.Timer _timer;
    private ulong _lastUp, _lastDown;
    private double _lastTime;

    public event Action<TrafficSample>? Sampled;

    public TrafficStatsService(IAioInterop aio, double intervalSeconds = 1.0)
    {
        _aio = aio;
        _lastTime = _clock.Elapsed.TotalSeconds;
        _timer = new System.Timers.Timer(TimeSpan.FromSeconds(intervalSeconds));
        _timer.Elapsed += (_, _) => Poll();
    }

    public void Start() => _timer.Start();
    public void Stop() => _timer.Stop();

    private void Poll()
    {
        try
        {
            ulong up = _aio.GetUploadedBytes();
            ulong down = _aio.GetDownloadedBytes();
            double now = _clock.Elapsed.TotalSeconds;
            double dt = now - _lastTime;
            if (dt <= 0) return;

            var sample = new TrafficSample(
                (up - _lastUp) / dt,
                (down - _lastDown) / dt,
                up, down);
            _lastUp = up; _lastDown = down; _lastTime = now;
            Sampled?.Invoke(sample);
        }
        catch
        {
            // DLL 已卸载等情况，静默
        }
    }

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
        _timer.Stop();
        _timer.Dispose();
    }
}
