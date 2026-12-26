using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record ModeApplyResult(bool Success, string Summary);

/// <summary>
/// Orchestrates one-click PC mode presets: Power Plan + CPU % + Turbo Boost + Brightness + RAM Trim.
/// </summary>
public static class ComputerModeService
{
    private static readonly Guid BalancedPlanGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerfPlanGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid PowerSaverPlanGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");

    public static ModeApplyResult ApplyMode(ComputerModePreset mode, int excludeForegroundPid = 0)
    {
        ArgumentNullException.ThrowIfNull(mode);

        var notes = new List<string>(5);

        bool planOk = true;
        // 1. Power plan (match invariant Windows GUIDs first so non-English OS locales work, then fallback to keyword)
        var plans = PowerPlanService.ListPowerPlans();
        if (!string.IsNullOrWhiteSpace(mode.PreferredPowerPlanKeyword) && plans.Count > 0)
        {
            Guid? preferredGuid = mode.PreferredPowerPlanKeyword.ToLowerInvariant() switch
            {
                "high" => HighPerfPlanGuid,
                "balanced" => BalancedPlanGuid,
                "power" => PowerSaverPlanGuid,
                _ => null
            };

            var matched = (preferredGuid.HasValue ? plans.FirstOrDefault(p => p.Guid == preferredGuid.Value) : null)
                ?? plans.FirstOrDefault(p => p.Name.Contains(mode.PreferredPowerPlanKeyword, StringComparison.OrdinalIgnoreCase))
                ?? (mode.PreferredPowerPlanKeyword.Equals("Power", StringComparison.OrdinalIgnoreCase)
                    ? plans.FirstOrDefault(p => p.Guid == BalancedPlanGuid || p.Name.Contains("Balanced", StringComparison.OrdinalIgnoreCase))
                    : null);

            if (matched != null)
            {
                planOk = PowerPlanService.SetActivePlan(matched.Guid);
                notes.Add(planOk ? $"Plan: {matched.Name}" : $"Plan: {matched.Name} (failed)");
            }
        }

        // 2. CPU Max % (30–100%) + Boost Mode
        // When cpuPct < 100, SetMaxProcessorPercent intentionally disables Turbo Boost so Speed Shift cannot bypass the cap.
        int cpuPct = CpuPerformanceService.ClampMaxPercent(mode.CpuMaxPercent);
        bool cpuOk = CpuPerformanceService.SetMaxProcessorPercent(cpuPct);
        bool boostOk = cpuPct < 100 || CpuPerformanceService.SetBoostMode(mode.BoostMode);
        string boostLabel = cpuPct < 100 ? "Boost Off for Cap" : mode.BoostMode.ToString();
        notes.Add(cpuOk && boostOk
            ? $"CPU: {cpuPct}% ({boostLabel})"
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

        return new ModeApplyResult(planOk && cpuOk && boostOk, $"{mode.Name} applied — {string.Join(" | ", notes)}");
    }
}
