using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record ModeApplyResult(bool Success, string Summary);

/// <summary>
/// Orchestrates one-click PC mode presets: Power Plan + CPU % + Turbo Boost + Brightness + RAM Trim.
/// </summary>
public static class ComputerModeService
{
    public static ModeApplyResult ApplyMode(ComputerModePreset mode, int excludeForegroundPid = 0)
    {
        ArgumentNullException.ThrowIfNull(mode);

        var notes = new List<string>(5);

        // 1. Power plan (best keyword match; falls back cleanly to current plan if not found)
        var plans = PowerPlanService.ListPowerPlans();
        if (!string.IsNullOrWhiteSpace(mode.PreferredPowerPlanKeyword) && plans.Count > 0)
        {
            var matched = plans.FirstOrDefault(p =>
                p.Name.Contains(mode.PreferredPowerPlanKeyword, StringComparison.OrdinalIgnoreCase))
                ?? (mode.PreferredPowerPlanKeyword.Equals("Power", StringComparison.OrdinalIgnoreCase)
                    ? plans.FirstOrDefault(p => p.Name.Contains("Balanced", StringComparison.OrdinalIgnoreCase))
                    : null);

            if (matched != null && PowerPlanService.SetActivePlan(matched.Guid))
            {
                notes.Add($"Plan: {matched.Name}");
            }
        }

        // 2. CPU Max % (30–100%) + Boost Mode
        int cpuPct = CpuPerformanceService.ClampMaxPercent(mode.CpuMaxPercent);
        bool cpuOk = CpuPerformanceService.SetMaxProcessorPercent(cpuPct);
        bool boostOk = CpuPerformanceService.SetBoostMode(mode.BoostMode);
        notes.Add(cpuOk && boostOk
            ? $"CPU: {cpuPct}% ({mode.BoostMode})"
            : $"CPU: {cpuPct}% (partial)");

        // 3. Screen Brightness
        if (mode.ChangeBrightness)
        {
            int updated = ScreenBrightnessService.SetBrightnessAll(mode.BrightnessPercent);
            notes.Add(updated > 0 ? $"Brightness: {mode.BrightnessPercent}%" : "Brightness: N/A");
        }

        // 4. Optional RAM Trim
        if (mode.TrimRamOnApply)
        {
            var trim = MemoryOptimizerService.TrimBackgroundProcesses(excludeForegroundPid);
            notes.Add($"RAM trimmed: ~{trim.FreedMb:F0} MB");
        }

        return new ModeApplyResult(cpuOk, $"{mode.Name} applied — {string.Join(" | ", notes)}");
    }
}
