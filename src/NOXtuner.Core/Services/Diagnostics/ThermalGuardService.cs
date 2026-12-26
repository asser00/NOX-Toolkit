using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Diagnostics;

public enum ThermalGuardAction
{
    None,
    AlertOnly,
    ThrottleCpu,
    RestoreCpu
}

/// <summary>
/// Watches sustained CPU/GPU temperatures, triggers an alert or safe CPU cap
/// after sustained overheating, and restores the CPU cap once temperatures cool down.
/// </summary>
public sealed class ThermalGuardService
{
    private const double OverheatResetHysteresisC = 3.0;
    private const double CooldownHysteresisC = 10.0;
    private const double CooldownDurationSeconds = 10.0;

    private DateTime? _overheatedSinceUtc;
    private DateTime? _cooledSinceUtc;
    private DateTime _lastTriggerUtc = DateTime.MinValue;
    private volatile bool _isThrottled;

    public bool IsThrottled => _isThrottled;

    public ThermalGuardAction Evaluate(
        double cpuTempC,
        double gpuTempC,
        ThermalGuardConfig config,
        DateTime nowUtc)
    {
        if (!config.Enabled)
        {
            _overheatedSinceUtc = null;
            _cooledSinceUtc = null;
            if (_isThrottled)
            {
                _isThrottled = false;
                return ThermalGuardAction.RestoreCpu;
            }
            return ThermalGuardAction.None;
        }

        // Guard against backward system clock jumps (NTP sync / manual clock adjust)
        if (_lastTriggerUtc != DateTime.MinValue && nowUtc < _lastTriggerUtc)
        {
            _lastTriggerUtc = DateTime.MinValue;
        }
        if (_overheatedSinceUtc.HasValue && nowUtc < _overheatedSinceUtc.Value)
        {
            _overheatedSinceUtc = nowUtc;
        }
        if (_cooledSinceUtc.HasValue && nowUtc < _cooledSinceUtc.Value)
        {
            _cooledSinceUtc = nowUtc;
        }

        // Switching to Alert-Only while throttled MUST restore CPU immediately even during a sensor dropout
        if (_isThrottled && !config.AutoThrottleCpu)
        {
            _isThrottled = false;
            _cooledSinceUtc = null;
            _overheatedSinceUtc = null;
            return ThermalGuardAction.RestoreCpu;
        }

        double validCpu = double.IsFinite(cpuTempC) && cpuTempC > 0 ? cpuTempC : 0.0;
        double validGpu = double.IsFinite(gpuTempC) && gpuTempC > 0 ? gpuTempC : 0.0;
        double maxTemp = Math.Max(validCpu, validGpu);
        if (maxTemp <= 0)
        {
            _overheatedSinceUtc = null;
            _cooledSinceUtc = null;
            return ThermalGuardAction.None;
        }

        if (_isThrottled)
        {
            if (maxTemp <= config.ThresholdCelsius - CooldownHysteresisC)
            {
                _cooledSinceUtc ??= nowUtc;
                if ((nowUtc - _cooledSinceUtc.Value).TotalSeconds >= CooldownDurationSeconds)
                {
                    _isThrottled = false;
                    _cooledSinceUtc = null;
                    _overheatedSinceUtc = null;
                    return ThermalGuardAction.RestoreCpu;
                }
            }
            else
            {
                _cooledSinceUtc = null;
            }

            return ThermalGuardAction.None;
        }

        if (maxTemp < config.ThresholdCelsius)
        {
            if (maxTemp <= config.ThresholdCelsius - OverheatResetHysteresisC)
            {
                _overheatedSinceUtc = null;
            }
            return ThermalGuardAction.None;
        }

        _cooledSinceUtc = null;
        _overheatedSinceUtc ??= nowUtc;
        double elapsedSec = (nowUtc - _overheatedSinceUtc.Value).TotalSeconds;
        double sinceLastTrigger = (nowUtc - _lastTriggerUtc).TotalSeconds;

        if (elapsedSec >= Math.Max(3, config.DurationSeconds) && sinceLastTrigger >= 45.0)
        {
            _lastTriggerUtc = nowUtc;
            _overheatedSinceUtc = null;
            if (config.AutoThrottleCpu)
            {
                _isThrottled = true;
                return ThermalGuardAction.ThrottleCpu;
            }
            return ThermalGuardAction.AlertOnly;
        }

        return ThermalGuardAction.None;
    }

    public void Reset()
    {
        _overheatedSinceUtc = null;
        _cooledSinceUtc = null;
        _lastTriggerUtc = DateTime.MinValue;
        _isThrottled = false;
    }
}
