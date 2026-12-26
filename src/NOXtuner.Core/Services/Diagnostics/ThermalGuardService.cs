using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Diagnostics;

public enum ThermalGuardAction
{
    None,
    AlertOnly,
    ThrottleCpu
}

/// <summary>
/// Watches sustained CPU/GPU temperatures and triggers an alert or safe CPU cap
/// only after temperature stays at/above threshold for DurationSeconds (with cooldown).
/// </summary>
public sealed class ThermalGuardService
{
    private DateTime? _overheatedSinceUtc;
    private DateTime _lastTriggerUtc = DateTime.MinValue;

    public ThermalGuardAction Evaluate(
        double cpuTempC,
        double gpuTempC,
        ThermalGuardConfig config,
        DateTime nowUtc)
    {
        if (!config.Enabled)
        {
            _overheatedSinceUtc = null;
            return ThermalGuardAction.None;
        }

        double maxTemp = Math.Max(cpuTempC, gpuTempC);
        if (maxTemp < config.ThresholdCelsius)
        {
            _overheatedSinceUtc = null;
            return ThermalGuardAction.None;
        }

        _overheatedSinceUtc ??= nowUtc;
        double elapsedSec = (nowUtc - _overheatedSinceUtc.Value).TotalSeconds;
        double sinceLastTrigger = (nowUtc - _lastTriggerUtc).TotalSeconds;

        if (elapsedSec >= Math.Max(3, config.DurationSeconds) && sinceLastTrigger >= 45.0)
        {
            _lastTriggerUtc = nowUtc;
            _overheatedSinceUtc = null;
            return config.AutoThrottleCpu ? ThermalGuardAction.ThrottleCpu : ThermalGuardAction.AlertOnly;
        }

        return ThermalGuardAction.None;
    }

    public void Reset()
    {
        _overheatedSinceUtc = null;
        _lastTriggerUtc = DateTime.MinValue;
    }
}
