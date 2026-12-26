using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NOXtuner.Core.Services.SystemControl;

public enum CpuBoostMode : uint
{
    Disabled = 0,
    Enabled = 1,
    Aggressive = 2,
    EfficientEnabled = 3,
    EfficientAggressive = 4
}

public sealed record CpuPerformanceState(
    int MaxPercentAc,
    int MaxPercentDc,
    int MinPercentAc,
    CpuBoostMode BoostModeAc,
    int BaseClockMhz,
    int MaxFreqLimitMhz,
    bool IsReadable);

/// <summary>
/// Universal Windows CPU performance cap & Turbo Boost controller using native powrprof.dll.
/// Enforces BOTH PROCTHROTTLEMAX (percentage) AND PROCFREQMAX (hard MHz ceiling) plus
/// disables Turbo Boost when capped below 100% so Intel Speed Shift / AMD CPPC cannot bypass the cap.
/// </summary>
public static class CpuPerformanceService
{
    public const int SafeMinMaxPercent = 30;
    public const int SafeMaxPercent = 100;
    public const int SafeMinFreqMhz = 800;

    private static readonly Guid SubgroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SettingMaxProcessorState = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid SettingMaxProcessorState1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    private static readonly Guid SettingMaxProcessorState2 = new("bc5038f7-23e0-4960-96da-33abaf5935ee");
    private static readonly Guid SettingMinProcessorState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid SettingPerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid SettingPerfBoostPolicy = new("45bcc044-d885-43e2-8605-ee0ec6e96b59");
    private static readonly Guid SettingPerfAutonomousMode = new("8baa4a8a-14c6-4451-8e8b-14bdbd197537");
    private static readonly Guid SettingAllowThrottleStates = new("3b04d4fd-1cc7-4f23-ab1c-d1337819c4bb");
    private static readonly Guid SettingMaxFrequencyMhz = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static readonly Guid SettingMaxFrequencyMhz1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
    private static readonly Guid SettingMaxFrequencyMhz2 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e102");
    private static readonly Guid SettingEnergyPerfPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    private static readonly Guid SettingEnergyPerfPreference1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    private static readonly Guid SettingEnergyPerfPreference2 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6865");
    private static readonly Guid SettingCoreParkingMaxCores = new("ea062031-0e34-4ff1-9b6d-eb1059334028");
    private static readonly Guid SettingCoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private static readonly HashSet<string> KnownMsrTunerProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ThrottleStop", "XtuUi", "XtuService", "AMD Ryzen Master", "QuickCPU", "ParkControl"
    };

    private static CpuBoostMode? _preCapBoostAc;
    private static CpuBoostMode? _preCapBoostDc;

    public static IReadOnlyList<string> DetectConflictingCpuTuners()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (KnownMsrTunerProcesses.Contains(proc.ProcessName))
                    {
                        found.Add(proc.ProcessName);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return found.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static int ClampMaxPercent(int percent) => Math.Clamp(percent, SafeMinMaxPercent, SafeMaxPercent);

    public static int ReadBaseClockMhz()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz >= 800 && mhz <= 7000)
            {
                return mhz;
            }
        }
        catch { }
        return 2800;
    }

    /// <summary>
    /// Computes the hard MHz ceiling for a given percentage of base clock (0 = uncapped at 100%).
    /// </summary>
    public static int CalculateMaxFreqMhz(int baseMhz, int percent)
    {
        int clamped = ClampMaxPercent(percent);
        if (clamped >= 100) return 0; // 0 = no hard MHz limit in Windows powercfg
        int computed = (int)Math.Round(Math.Max(800, baseMhz) * (clamped / 100.0));
        return Math.Max(SafeMinFreqMhz, computed);
    }

    public static string FormatBoostMode(CpuBoostMode mode) => mode switch
    {
        CpuBoostMode.Disabled => "Disabled (Coolest)",
        CpuBoostMode.Enabled => "Enabled",
        CpuBoostMode.Aggressive => "Aggressive (Max Boost)",
        CpuBoostMode.EfficientEnabled => "Efficient Enabled",
        CpuBoostMode.EfficientAggressive => "Efficient Aggressive",
        _ => mode.ToString()
    };

    public static CpuPerformanceState ReadCurrentState()
    {
        int baseMhz = ReadBaseClockMhz();
        try
        {
            var schemeOpt = PowerPlanService.GetActivePlanGuid();
            if (!schemeOpt.HasValue)
            {
                return new CpuPerformanceState(100, 100, 5, CpuBoostMode.Aggressive, baseMhz, 0, false);
            }

            Guid scheme = schemeOpt.Value;
            Guid sub = SubgroupProcessor;
            Guid maxGuid = SettingMaxProcessorState;
            Guid minGuid = SettingMinProcessorState;
            Guid boostGuid = SettingPerfBoostMode;
            Guid freqGuid = SettingMaxFrequencyMhz;

            uint maxAc = 100, maxDc = 100, minAc = 5, boostAc = (uint)CpuBoostMode.Aggressive, maxFreqAc = 0;
            uint r1 = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref maxGuid, out uint tmpMaxAc);
            if (r1 == 0) maxAc = tmpMaxAc;
            if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref maxGuid, out uint tmpMaxDc) == 0) maxDc = tmpMaxDc;
            if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref minGuid, out uint tmpMinAc) == 0) minAc = tmpMinAc;
            if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, out uint tmpBoostAc) == 0) boostAc = tmpBoostAc;
            if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freqGuid, out uint tmpFreqAc) == 0) maxFreqAc = tmpFreqAc;

            var boost = Enum.IsDefined(typeof(CpuBoostMode), boostAc)
                ? (CpuBoostMode)boostAc
                : CpuBoostMode.Aggressive;

            return new CpuPerformanceState(
                ClampMaxPercent((int)maxAc),
                ClampMaxPercent((int)maxDc),
                Math.Clamp((int)minAc, 5, 100),
                boost,
                baseMhz,
                (int)maxFreqAc,
                r1 == 0);
        }
        catch
        {
            return new CpuPerformanceState(100, 100, 5, CpuBoostMode.Aggressive, baseMhz, 0, false);
        }
    }

    public static bool SetMaxProcessorPercent(int percent, bool applyToAc = true, bool applyToDc = true)
    {
        try
        {
            var schemeOpt = PowerPlanService.GetActivePlanGuid();
            if (!schemeOpt.HasValue) return false;

            int clamped = ClampMaxPercent(percent);
            int baseMhz = ReadBaseClockMhz();
            uint pctVal = (uint)clamped;
            uint freqCapMhz = (uint)CalculateMaxFreqMhz(baseMhz, clamped);

            Guid scheme = schemeOpt.Value;
            Guid sub = SubgroupProcessor;
            Guid maxGuid = SettingMaxProcessorState;
            Guid max1Guid = SettingMaxProcessorState1;
            Guid max2Guid = SettingMaxProcessorState2;
            Guid minGuid = SettingMinProcessorState;
            Guid freqGuid = SettingMaxFrequencyMhz;
            Guid freq1Guid = SettingMaxFrequencyMhz1;
            Guid freq2Guid = SettingMaxFrequencyMhz2;
            Guid eppGuid = SettingEnergyPerfPreference;
            Guid epp1Guid = SettingEnergyPerfPreference1;
            Guid epp2Guid = SettingEnergyPerfPreference2;
            Guid cpMaxGuid = SettingCoreParkingMaxCores;
            Guid cpMinGuid = SettingCoreParkingMinCores;
            Guid boostGuid = SettingPerfBoostMode;
            Guid boostPolGuid = SettingPerfBoostPolicy;
            Guid autoGuid = SettingPerfAutonomousMode;
            Guid throttleGuid = SettingAllowThrottleStates;

            // Intel Speed Shift (HWP) EPP: 0 = max performance, 100 = max power saving
            // When capped < 100%: disable HWP Autonomous Mode (switch to OS P-state control), set Boost Policy = 0,
            // and enable Allow Throttle States so custom/Atlas power plans cannot bypass PROCTHROTTLEMAX / PROCFREQMAX.
            uint eppAc = (uint)Math.Clamp(100 - clamped, 0, 100);
            uint cpMinAc = clamped >= 100 ? 100u : (uint)Math.Min(clamped, 10);
            uint eppDc = clamped >= 100 ? 50u : (uint)Math.Clamp(100 - clamped, 0, 100);
            uint cpMinDc = clamped >= 100 ? 5u : (uint)Math.Min(clamped, 10);
            uint boostPolAc = clamped >= 100 ? 100u : 0u;
            uint boostPolDc = clamped >= 100 ? 40u : 0u;
            uint autonomousVal = clamped >= 100 ? 1u : 0u;
            uint throttleStatesVal = clamped >= 100 ? 2u : 1u; // 1 = Enabled (allow throttling), 2 = Automatic

            bool ok = true;
            if (applyToAc)
            {
                if (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref minGuid, out uint minAc) == 0 && minAc > pctVal)
                {
                    _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref minGuid, pctVal);
                }
                ok &= PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref maxGuid, pctVal) == 0;
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref max1Guid, pctVal);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref max2Guid, pctVal);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freqGuid, freqCapMhz);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freq1Guid, freqCapMhz);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freq2Guid, freqCapMhz);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref eppGuid, eppAc);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref epp1Guid, eppAc);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref epp2Guid, eppAc);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostPolGuid, boostPolAc);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref autoGuid, autonomousVal);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref throttleGuid, throttleStatesVal);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref cpMaxGuid, pctVal);
                _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref cpMinGuid, cpMinAc);
                if (clamped < 100)
                {
                    if (!_preCapBoostAc.HasValue &&
                        PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, out uint curBoostAc) == 0 &&
                        curBoostAc != (uint)CpuBoostMode.Disabled &&
                        Enum.IsDefined(typeof(CpuBoostMode), curBoostAc))
                    {
                        _preCapBoostAc = (CpuBoostMode)curBoostAc;
                    }
                    _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, (uint)CpuBoostMode.Disabled);
                }
                else if (_preCapBoostAc.HasValue ||
                         (PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, out uint curBoostAc) == 0 && curBoostAc == (uint)CpuBoostMode.Disabled))
                {
                    var restore = _preCapBoostAc ?? CpuBoostMode.Aggressive;
                    _preCapBoostAc = null;
                    _ = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, (uint)restore);
                }
            }
            if (applyToDc)
            {
                if (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref minGuid, out uint minDc) == 0 && minDc > pctVal)
                {
                    _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref minGuid, pctVal);
                }
                ok &= PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref maxGuid, pctVal) == 0;
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref max1Guid, pctVal);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref max2Guid, pctVal);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freqGuid, freqCapMhz);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freq1Guid, freqCapMhz);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref freq2Guid, freqCapMhz);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref eppGuid, eppDc);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref epp1Guid, eppDc);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref epp2Guid, eppDc);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostPolGuid, boostPolDc);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref autoGuid, autonomousVal);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref throttleGuid, throttleStatesVal);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref cpMaxGuid, pctVal);
                _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref cpMinGuid, cpMinDc);
                if (clamped < 100)
                {
                    if (!_preCapBoostDc.HasValue &&
                        PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, out uint curBoostDc) == 0 &&
                        curBoostDc != (uint)CpuBoostMode.Disabled &&
                        Enum.IsDefined(typeof(CpuBoostMode), curBoostDc))
                    {
                        _preCapBoostDc = (CpuBoostMode)curBoostDc;
                    }
                    _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, (uint)CpuBoostMode.Disabled);
                }
                else if (_preCapBoostDc.HasValue ||
                         (PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, out uint curBoostDc) == 0 && curBoostDc == (uint)CpuBoostMode.Disabled))
                {
                    var restore = _preCapBoostDc ?? CpuBoostMode.EfficientEnabled;
                    _preCapBoostDc = null;
                    _ = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, (uint)restore);
                }
            }

            // Re-activate scheme so Windows enforces PROCTHROTTLEMAX + PROCFREQMAX immediately
            return PowerPlanService.SetActivePlan(scheme) && ok;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetBoostMode(CpuBoostMode mode, bool applyToAc = true, bool applyToDc = true)
    {
        try
        {
            var schemeOpt = PowerPlanService.GetActivePlanGuid();
            if (!schemeOpt.HasValue) return false;

            uint val = (uint)mode;
            Guid scheme = schemeOpt.Value;
            Guid sub = SubgroupProcessor;
            Guid boostGuid = SettingPerfBoostMode;

            bool ok = true;
            if (applyToAc)
            {
                _preCapBoostAc = null;
                ok &= PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, val) == 0;
            }
            if (applyToDc)
            {
                _preCapBoostDc = null;
                ok &= PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref boostGuid, val) == 0;
            }

            return PowerPlanService.SetActivePlan(scheme) && ok;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint dcValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint dcValueIndex);
}
