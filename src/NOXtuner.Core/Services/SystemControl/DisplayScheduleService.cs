using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

/// <summary>
/// Tracks Day/Night transitions and emits the target DisplayProfile name whenever
/// the local clock crosses the configured Day or Night boundary.
/// </summary>
public sealed class DisplayScheduleService
{
    private bool? _lastIsNight;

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

    public void Reset() => _lastIsNight = null;

    public string? EvaluateProfileToApply(DateTime localNow, DisplayScheduleConfig cfg)
    {
        if (cfg == null || !cfg.Enabled)
        {
            _lastIsNight = null;
            return null;
        }

        bool isNight = IsNightTime(localNow.Hour, cfg.NightStartHour, cfg.DayStartHour);
        if (_lastIsNight.HasValue && _lastIsNight.Value == isNight)
        {
            return null;
        }

        _lastIsNight = isNight;
        string target = isNight ? cfg.NightProfileName : cfg.DayProfileName;
        return string.IsNullOrWhiteSpace(target) ? null : target;
    }
}
