using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.FrameTiming;

public sealed class FrameTimeAnalyzer
{
    private readonly object _lock = new();
    private readonly double[] _frameTimesMs;
    private readonly double[] _timestampsMs;
    private int _writeIndex;
    private int _count;
    private double _lastTimestampMs = -1;
    private int _trackedProcessId;
    private string _trackedProcessName = string.Empty;

    public int Capacity => _frameTimesMs.Length;

    public FrameTimeAnalyzer(int capacity = 240)
    {
        if (capacity < 10)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least 10.");
        }

        _frameTimesMs = new double[capacity];
        _timestampsMs = new double[capacity];
    }

    public void SetTargetProcess(int processId, string processName)
    {
        lock (_lock)
        {
            if (_trackedProcessId == processId)
            {
                return;
            }

            _trackedProcessId = processId;
            _trackedProcessName = processName ?? string.Empty;
            ResetInternal();
        }
    }

    public void RecordTimestampMs(double timestampMs)
    {
        lock (_lock)
        {
            if (_lastTimestampMs >= 0)
            {
                double delta = timestampMs - _lastTimestampMs;
                if (delta is > 0.2 and < 2000.0)
                {
                    AddSampleInternal(delta, timestampMs);
                }
                else if (delta >= 2000.0)
                {
                    // Stale gap (loading/alt-tab) — reset baseline without polluting 1% lows
                    _lastTimestampMs = timestampMs;
                    return;
                }
            }

            _lastTimestampMs = timestampMs;
        }
    }

    public void RecordFrameTimeMs(double frameTimeMs, double timestampMs)
    {
        if (frameTimeMs is <= 0.05 or > 5000.0)
        {
            return;
        }

        lock (_lock)
        {
            AddSampleInternal(frameTimeMs, timestampMs);
            _lastTimestampMs = timestampMs;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            ResetInternal();
        }
    }

    public FrameMetrics ComputeMetrics(double nowTimestampMs, bool etwActive, string statusMessage, int graphSamples = 60, double maxStalenessMs = 1500.0)
    {
        lock (_lock)
        {
            if (_count == 0 || (maxStalenessMs > 0 && _lastTimestampMs >= 0 && nowTimestampMs - _lastTimestampMs > maxStalenessMs))
            {
                return new FrameMetrics(0, 0, 0, 0, _trackedProcessName, _trackedProcessId, etwActive, statusMessage, Array.Empty<double>());
            }

            var ordered = new double[_count];
            int start = _count < _frameTimesMs.Length ? 0 : _writeIndex;
            double sum = 0;

            for (int i = 0; i < _count; i++)
            {
                double val = _frameTimesMs[(start + i) % _frameTimesMs.Length];
                ordered[i] = val;
                sum += val;
            }

            double avgFrameTimeMs = sum / _count;
            double fps = avgFrameTimeMs > 0 ? 1000.0 / avgFrameTimeMs : 0;

            // Sort descending (worst / slowest frame times first) for 1% and 0.1% lows
            var sortedDesc = (double[])ordered.Clone();
            Array.Sort(sortedDesc, static (a, b) => b.CompareTo(a));

            int onePercentIdx = Math.Clamp((int)Math.Floor(sortedDesc.Length * 0.01), 0, sortedDesc.Length - 1);
            int pointOnePercentIdx = Math.Clamp((int)Math.Floor(sortedDesc.Length * 0.001), 0, sortedDesc.Length - 1);

            double onePercentLowFps = sortedDesc[onePercentIdx] > 0 ? 1000.0 / sortedDesc[onePercentIdx] : 0;
            double pointOnePercentLowFps = sortedDesc[pointOnePercentIdx] > 0 ? 1000.0 / sortedDesc[pointOnePercentIdx] : 0;

            int take = Math.Min(graphSamples, ordered.Length);
            var recent = new double[take];
            Array.Copy(ordered, ordered.Length - take, recent, 0, take);

            return new FrameMetrics(
                fps,
                onePercentLowFps,
                pointOnePercentLowFps,
                avgFrameTimeMs,
                _trackedProcessName,
                _trackedProcessId,
                etwActive,
                statusMessage,
                recent);
        }
    }

    private void AddSampleInternal(double frameTimeMs, double timestampMs)
    {
        _frameTimesMs[_writeIndex] = frameTimeMs;
        _timestampsMs[_writeIndex] = timestampMs;
        _writeIndex = (_writeIndex + 1) % _frameTimesMs.Length;
        if (_count < _frameTimesMs.Length)
        {
            _count++;
        }
    }

    private void ResetInternal()
    {
        Array.Clear(_frameTimesMs);
        Array.Clear(_timestampsMs);
        _writeIndex = 0;
        _count = 0;
        _lastTimestampMs = -1;
    }
}
