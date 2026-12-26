using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

/// <summary>
/// Tracks Day/Night transitions and emits the target DisplayProfile name whenever
/// the local clock crosses the configured Day or Night boundary.
/// </summary>
public sealed class DisplayScheduleService
{
    private bool? _lastIsNight;
    private string? _lastAppliedProfileName;
    private string? _lastTargetDisplayId;

    public static bool IsNightTime(int currentHour, int nightStartHour, int dayStartHour)
    {
        int h = ((currentHour % 24) + 24) % 24;
        int night = Math.Clamp(nightStartHour, 0, 23);
        int day = Math.Clamp(dayStartHour, 0, 23);
        if (night == day) return false;
        return night > day
            ? (h >= night || h < day)
            : (h >= night && h < day);
    }

    public void Reset()
    {
        _lastIsNight = null;
        _lastAppliedProfileName = null;
        _lastTargetDisplayId = null;
    }

    public string? EvaluateProfileToApply(DateTime localNow, DisplayScheduleConfig cfg)
    {
        if (cfg == null || !cfg.Enabled)
        {
            Reset();
            return null;
        }

        bool isNight = IsNightTime(localNow.Hour, cfg.NightStartHour, cfg.DayStartHour);
        string target = isNight ? cfg.NightProfileName : cfg.DayProfileName;
        if (string.IsNullOrWhiteSpace(target))
        {
            _lastIsNight = isNight;
            _lastAppliedProfileName = null;
            return null;
        }

        string displayId = string.IsNullOrWhiteSpace(cfg.TargetDisplayId) ? "ALL" : cfg.TargetDisplayId;

        if (_lastIsNight.HasValue &&
            _lastIsNight.Value == isNight &&
            string.Equals(_lastAppliedProfileName, target, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_lastTargetDisplayId, displayId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        _lastIsNight = isNight;
        _lastAppliedProfileName = target;
        _lastTargetDisplayId = displayId;
        return target;
    }
}
