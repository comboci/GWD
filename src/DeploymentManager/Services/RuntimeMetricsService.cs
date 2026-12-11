using System.Diagnostics;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

public sealed record RuntimeMetricSample(DateTimeOffset At, double CpuPercent, long WorkingSetBytes, long PrivateBytes, long ManagedBytes, int ThreadCount)
{
    public string ToDisplayText() => $"CPU {CpuPercent:0.0}%  |  RAM {FormatBytes(WorkingSetBytes)}  |  Private {FormatBytes(PrivateBytes)}  |  Managed {FormatBytes(ManagedBytes)}  |  Threads {ThreadCount}";

    public static string FormatBytes(long value)
    {
        var mb = value / 1024d / 1024d;
        return mb >= 1024 ? $"{mb / 1024d:0.00} GB" : $"{mb:0.0} MB";
    }
}

public sealed class RuntimeMetricsService : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly Queue<RuntimeMetricSample> _history = new();
    private RuntimeMetricSample? _latestSample;
    private bool _lastAttemptFailed;
    private readonly object _sync = new();
    private readonly object _sampleSync = new();
    private bool _disposed;
    private long _lastTimestamp = Stopwatch.GetTimestamp();
    private TimeSpan _lastCpu;
    private const int MaxSamples = 720; // 1 hour at a 5-second sampling interval.

    public RuntimeMetricsService()
    {
        _lastCpu = _process.TotalProcessorTime;
    }

    public RuntimeMetricSample Sample()
    {
        lock (_sampleSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return SampleUnderLock();
        }
    }

    private RuntimeMetricSample SampleUnderLock()
    {
        try
        {
            _process.Refresh();
            var now = DateTimeOffset.Now;
            var cpuNow = _process.TotalProcessorTime;
            var timestamp = Stopwatch.GetTimestamp();
            var elapsedMs = Math.Max(1, Stopwatch.GetElapsedTime(_lastTimestamp, timestamp).TotalMilliseconds);
            var cpuMs = Math.Max(0, (cpuNow - _lastCpu).TotalMilliseconds);
            var cpu = Math.Clamp(cpuMs / elapsedMs / Math.Max(1, Environment.ProcessorCount) * 100d, 0d, 100d);
            _lastTimestamp = timestamp;
            _lastCpu = cpuNow;
            var sample = new RuntimeMetricSample(now, cpu, _process.WorkingSet64, _process.PrivateMemorySize64, GC.GetTotalMemory(false), _process.Threads.Count);
            // Readers never wait for OS process/thread enumeration.
            lock (_sync)
            {
                _history.Enqueue(sample);
                _latestSample = sample;
                _lastAttemptFailed = false;
                while (_history.Count > MaxSamples) _history.Dequeue();
            }
            return sample;
        }
        catch (Exception ex)
        {
            lock (_sync) _lastAttemptFailed = true;
            InternalDiagnostics.Record(ex, "Runtime metrics sample");
            return new RuntimeMetricSample(DateTimeOffset.Now, 0, 0, 0, GC.GetTotalMemory(false), 0);
        }
    }

    // Read-only observer: displaying metrics must not record a second sample
    // or distort the CPU measurement interval used by the wizard timer.
    public RuntimeMetricSample? GetLatestSample()
    {
        lock (_sync) return _latestSample;
    }

    internal (RuntimeMetricSample? Sample, bool LastAttemptFailed) GetLatestObservation()
    {
        lock (_sync) return (_latestSample, _lastAttemptFailed);
    }

    internal (RuntimeMetricSample? Sample, bool LastAttemptFailed, RuntimeMetricSample[] History) GetRecentObservation(int maxSamples)
    {
        lock (_sync)
            return (_latestSample, _lastAttemptFailed,
                _history.Skip(Math.Max(0, _history.Count - Math.Max(0, maxSamples))).ToArray());
    }

    public RuntimeMetricSample[] GetHistory()
    {
        lock (_sync) return _history.ToArray();
    }

    public RuntimeMetricSample[] GetRecentHistory(int maxSamples)
    {
        lock (_sync) return _history.Skip(Math.Max(0, _history.Count - Math.Max(0, maxSamples))).ToArray();
    }

    internal void ClearHistory()
    {
        lock (_sampleSync)
        lock (_sync)
        {
            _history.Clear();
            _latestSample = null;
            _lastAttemptFailed = false;
        }
    }

    public string ToPlainText() => string.Join(Environment.NewLine, GetHistory().Select(x => $"{x.At:yyyy-MM-dd HH:mm:ss} | {x.ToDisplayText()}"));
    public string ToJson() => JsonSerializer.Serialize(GetHistory(), new JsonSerializerOptions { WriteIndented = true });

    public void Dispose()
    {
        lock (_sampleSync)
        {
            if (_disposed) return;
            _disposed = true;
            _process.Dispose();
        }
    }
}
