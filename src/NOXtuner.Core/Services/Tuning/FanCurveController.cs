using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

public sealed class FanCurveController : IDisposable
{
    private readonly IGpuTuningProvider _provider;
    private readonly Func<double> _readGpuTempC;
    private readonly bool _enableBackgroundTimer;
    private readonly object _lock = new();
    private GpuTuningConfig _config = new();
    private Timer? _timer;
    private int _lastAppliedFanPercent = -1;
    private double _lastAppliedTempC = double.NaN;
    private int _consecutiveInvalidTempReads;
    private bool _manualActive;
    private bool _disposed;

    public bool IsActive
    {
        get { lock (_lock) return _manualActive; }
    }

    public bool IsEnabled
    {
        get { lock (_lock) return _config.FanCurveEnabled && !_disposed && (!_enableBackgroundTimer || _timer != null); }
    }

    public int LastAppliedFanPercent
    {
        get { lock (_lock) return _lastAppliedFanPercent; }
    }
    public string LastStatus { get; private set; } = "Auto (Driver Controlled)";

    public FanCurveController(IGpuTuningProvider provider, Func<double> readGpuTempC, bool enableBackgroundTimer = true)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _readGpuTempC = readGpuTempC ?? throw new ArgumentNullException(nameof(readGpuTempC));
        _enableBackgroundTimer = enableBackgroundTimer;
    }

    /// <summary>
    /// Pure piecewise-linear evaluation with clamping.
    /// </summary>
    public static int EvaluateCurvePercent(double tempCelsius, IReadOnlyList<FanCurvePoint>? points)
    {
        if (points == null || points.Count == 0 || !double.IsFinite(tempCelsius))
        {
            return 50;
        }

        var sorted = points
            .Where(p => p != null && double.IsFinite(p.TempCelsius))
            .GroupBy(p => p.TempCelsius)
            .Select(g => new FanCurvePoint(g.Key, g.Max(p => Math.Clamp(p.FanPercent, 0, 100))))
            .OrderBy(p => p.TempCelsius)
            .ToList();

        if (sorted.Count == 0)
        {
            return 50;
        }

        if (tempCelsius <= sorted[0].TempCelsius)
        {
            return Math.Clamp(sorted[0].FanPercent, 0, 100);
        }

        if (tempCelsius >= sorted[^1].TempCelsius)
        {
            return Math.Clamp(sorted[^1].FanPercent, 0, 100);
        }

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            var a = sorted[i];
            var b = sorted[i + 1];
            if (tempCelsius >= a.TempCelsius && tempCelsius <= b.TempCelsius)
            {
                double span = b.TempCelsius - a.TempCelsius;
                if (span <= 0.001)
                {
                    return Math.Clamp(b.FanPercent, 0, 100);
                }

                double t = (tempCelsius - a.TempCelsius) / span;
                double interpolated = a.FanPercent + (b.FanPercent - a.FanPercent) * t;
                return Math.Clamp((int)Math.Round(interpolated), 0, 100);
            }
        }

        return Math.Clamp(sorted[^1].FanPercent, 0, 100);
    }

    public const double EmergencyTempCelsius = 88.0;
    public const int SafeManualFloorPercent = 30;

    /// <summary>
    /// Evaluates target fan speed applying downward hysteresis, safe 30% floor,
    /// and a hard 100% thermal emergency override at >= 88°C.
    /// </summary>
    public static int EvaluateTargetFanPercent(
        double tempCelsius,
        int currentFanPercent,
        double lastTempCelsius,
        GpuTuningConfig config)
    {
        // Hard thermal emergency override — safety first
        if (tempCelsius >= EmergencyTempCelsius)
        {
            return 100;
        }

        int rawTarget = Math.Max(SafeManualFloorPercent, EvaluateCurvePercent(tempCelsius, config.FanCurvePoints));
        if (currentFanPercent < 0 || double.IsNaN(lastTempCelsius))
        {
            return rawTarget;
        }

        // Always ramp UP immediately for thermal safety
        if (rawTarget >= currentFanPercent)
        {
            return rawTarget;
        }

        // Only ramp DOWN if temp has dropped by at least hysteresis below the last applied temp
        int hysteresis = Math.Max(0, config.FanHysteresisCelsius);
        if (lastTempCelsius - tempCelsius >= hysteresis)
        {
            return rawTarget;
        }

        return currentFanPercent;
    }

    public void UpdateConfig(GpuTuningConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_lock)
        {
            if (_disposed) return;
            _config = config.Clone();
            _lastAppliedFanPercent = -1;
            _lastAppliedTempC = double.NaN;
            _consecutiveInvalidTempReads = 0;
            if (_config.FanCurveEnabled && _provider.Capabilities.SupportsFanControl)
            {
                StartInternal();
            }
            else
            {
                StopAndRestoreAutoInternal();
            }
        }
    }

    public void StepOnce()
    {
        lock (_lock)
        {
            if (_disposed || !_config.FanCurveEnabled || !_provider.Capabilities.SupportsFanControl)
            {
                return;
            }

            try
            {
                double temp = _readGpuTempC();
                if (!double.IsFinite(temp) || temp <= 0)
                {
                    if (_manualActive && ++_consecutiveInvalidTempReads >= 3)
                    {
                        var autoRes = _provider.SetFanAuto();
                        _manualActive = false;
                        _lastAppliedFanPercent = -1;
                        _lastAppliedTempC = double.NaN;
                        LastStatus = autoRes.Success
                            ? "Auto (Fail-safe: GPU temp sensor lost)"
                            : $"Sensor lost — auto restore error: {autoRes.Message}";
                    }
                    return;
                }

                _consecutiveInvalidTempReads = 0;
                int target = EvaluateTargetFanPercent(temp, _lastAppliedFanPercent, _lastAppliedTempC, _config);
                if (target == _lastAppliedFanPercent)
                {
                    return;
                }

                var result = _provider.SetFanSpeed(target);
                if (result.Success)
                {
                    _manualActive = true;
                    _lastAppliedFanPercent = target;
                    _lastAppliedTempC = temp;
                    LastStatus = $"Curve Active: {target}% @ {temp:F0}°C";
                }
                else
                {
                    LastStatus = result.Message;
                }
            }
            catch (Exception ex)
            {
                LastStatus = $"Fan curve error: {ex.Message}";
            }
        }
    }

    public void RestoreAuto()
    {
        lock (_lock)
        {
            StopAndRestoreAutoInternal();
        }
    }

    private void StartInternal()
    {
        if (!_enableBackgroundTimer) return;
        if (_timer == null)
        {
            _timer = new Timer(_ => StepOnce(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
        }
        else
        {
            StepOnce();
        }
    }

    private void StopAndRestoreAutoInternal(bool restoreAuto = true)
    {
        _config.FanCurveEnabled = false;
        _timer?.Dispose();
        _timer = null;

        if (_manualActive)
        {
            if (restoreAuto)
            {
                var res = _provider.SetFanAuto();
                LastStatus = res.Success ? "Auto (Driver Controlled)" : res.Message;
            }
            else
            {
                LastStatus = "Stopped (Manual Speed Preserved)";
            }
            _manualActive = false;
        }
        else
        {
            LastStatus = "Auto (Driver Controlled)";
        }

        _lastAppliedFanPercent = -1;
        _lastAppliedTempC = double.NaN;
    }

    public void Dispose() => Dispose(restoreAuto: true);

    public void Dispose(bool restoreAuto)
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopAndRestoreAutoInternal(restoreAuto);
        }
    }
}
