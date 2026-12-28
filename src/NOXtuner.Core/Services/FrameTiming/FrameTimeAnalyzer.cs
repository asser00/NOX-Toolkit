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
    private double _lastArrivalTimestampMs = -1;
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

    public void RecordTimestampMs(double timestampMs, double? arrivalClockMs = null)
    {
        double arrivalMs = arrivalClockMs ?? timestampMs;
        if (!double.IsFinite(timestampMs) || !double.IsFinite(arrivalMs))
        {
            return;
        }

        lock (_lock)
        {
            if (_lastTimestampMs >= 0)
            {
                double delta = timestampMs - _lastTimestampMs;
                if (delta <= 0.8)
                {
                    // Ignore duplicate DXGI+DxgKrnl paired events for the same frame (still supports up to 1,250 FPS)
                    return;
                }
                if (delta < 2000.0)
                {
                    AddSampleInternal(delta, arrivalMs);
                }
                else
                {
                    // Stale gap (loading/alt-tab) — clear pre-pause samples so a single repaint never revives old FPS
                    ResetInternal();
                    _lastTimestampMs = timestampMs;
                    _lastArrivalTimestampMs = arrivalMs;
                    return;
                }
            }

            _lastTimestampMs = timestampMs;
            _lastArrivalTimestampMs = arrivalMs;
        }
    }

    public void RecordFrameTimeMs(double frameTimeMs, double timestampMs)
    {
        if (!double.IsFinite(frameTimeMs) || !double.IsFinite(timestampMs) || frameTimeMs is <= 0.05 or > 5000.0)
        {
            return;
        }

        lock (_lock)
        {
            AddSampleInternal(frameTimeMs, timestampMs);
            _lastTimestampMs = timestampMs;
            _lastArrivalTimestampMs = timestampMs;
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
            if (_count == 0 || (maxStalenessMs > 0 && _lastArrivalTimestampMs >= 0 && nowTimestampMs - _lastArrivalTimestampMs > maxStalenessMs))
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

            int onePctCount = Math.Clamp((int)Math.Ceiling(sortedDesc.Length * 0.01), 1, sortedDesc.Length);
            int pointOnePctCount = Math.Clamp((int)Math.Ceiling(sortedDesc.Length * 0.001), 1, sortedDesc.Length);

            double onePctAvgMs = sortedDesc.Take(onePctCount).Average();
            double pointOnePctAvgMs = sortedDesc.Take(pointOnePctCount).Average();

            double onePercentLowFps = onePctAvgMs > 0 ? 1000.0 / onePctAvgMs : 0;
            double pointOnePercentLowFps = pointOnePctAvgMs > 0 ? 1000.0 / pointOnePctAvgMs : 0;

            int clampedGraphSamples = Math.Max(0, graphSamples);
            int take = Math.Min(clampedGraphSamples, ordered.Length);
            var recent = new double[take];
            if (take > 0)
            {
                Array.Copy(ordered, ordered.Length - take, recent, 0, take);
            }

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
        _lastArrivalTimestampMs = -1;
    }
}
