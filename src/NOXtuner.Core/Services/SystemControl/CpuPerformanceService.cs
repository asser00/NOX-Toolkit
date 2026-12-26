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
    EfficientAggressive = 4,
    AggressiveAtGuaranteed = 5,
    EfficientAggressiveAtGuaranteed = 6
}

public sealed record CpuPerformanceState(
    int MaxPercentAc,
    int MaxPercentDc,
    int MinPercentAc,
    CpuBoostMode BoostModeAc,
    int BaseClockMhz,
    int MaxFreqLimitMhz,
    bool IsReadable,
    CpuBoostMode BoostModeDc = CpuBoostMode.EfficientEnabled,
    int MaxFreqLimitMhzDc = 0);

/// <summary>
/// Universal Windows CPU performance cap & Turbo Boost controller using native powrprof.dll.
/// Snapshots original per-plan processor power settings before capping and restores them cleanly at 100%.
/// </summary>
public static class CpuPerformanceService
{
    public const int SafeMinMaxPercent = 30;
    public const int SafeMaxPercent = 100;
    public const int SafeMinFreqMhz = 800;

    private static readonly Guid SubgroupProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SettingMaxProcessorState = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid SettingMaxProcessorState1 = new("bc5038f7-23e0-4960-96da-33abaf5935ed");
    private static readonly Guid SettingMinProcessorState = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid SettingMinProcessorState1 = new("893dee8e-2bef-41e0-89c6-b55d0929964d");
    private static readonly Guid SettingPerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid SettingPerfBoostPolicy = new("45bcc044-d885-43e2-8605-ee0ec6e96b59");
    private static readonly Guid SettingPerfAutonomousMode = new("8baa4a8a-14c6-4451-8e8b-14bdbd197537");
    private static readonly Guid SettingAllowThrottleStates = new("3b04d4fd-1cc7-4f23-ab1c-d1337819c4bb");
    private static readonly Guid SettingMaxFrequencyMhz = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static readonly Guid SettingMaxFrequencyMhz1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
    private static readonly Guid SettingEnergyPerfPreference = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    private static readonly Guid SettingEnergyPerfPreference1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");
    private static readonly Guid SettingCoreParkingMaxCores = new("ea062031-0e34-4ff1-9b6d-eb1059334028");
    private static readonly Guid SettingCoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private static readonly HashSet<string> KnownMsrTunerProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ThrottleStop", "XtuUi", "XtuService", "AMD Ryzen Master", "QuickCPU", "ParkControl"
    };

    private sealed record PreCapSettings(
        uint? MinState,
        uint? MinState1,
        uint? BoostMode,
        uint? BoostPolicy,
        uint? AutonomousMode,
        uint? AllowThrottle,
        uint? Epp,
        uint? Epp1,
        uint? CoreParkingMax,
        uint? CoreParkingMin);

    private static readonly object SyncLock = new();
    private static readonly Dictionary<Guid, PreCapSettings> PreCapAcByScheme = [];
    private static readonly Dictionary<Guid, PreCapSettings> PreCapDcByScheme = [];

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
        CpuBoostMode.AggressiveAtGuaranteed => "Aggressive At Guaranteed",
        CpuBoostMode.EfficientAggressiveAtGuaranteed => "Efficient Aggressive At Guaranteed",
        _ => mode.ToString()
    };

    public static CpuPerformanceState ReadCurrentState()
    {
        lock (SyncLock)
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
                uint? maxAc = ReadSetting(scheme, SettingMaxProcessorState, isAc: true);
                uint? maxDc = ReadSetting(scheme, SettingMaxProcessorState, isAc: false);
                uint? minAc = ReadSetting(scheme, SettingMinProcessorState, isAc: true);
                uint? boostAcRaw = ReadSetting(scheme, SettingPerfBoostMode, isAc: true);
                uint? boostDcRaw = ReadSetting(scheme, SettingPerfBoostMode, isAc: false);
                uint? freqAc = ReadSetting(scheme, SettingMaxFrequencyMhz, isAc: true);
                uint? freqDc = ReadSetting(scheme, SettingMaxFrequencyMhz, isAc: false);

                var boostAc = boostAcRaw.HasValue && Enum.IsDefined(typeof(CpuBoostMode), boostAcRaw.Value)
                    ? (CpuBoostMode)boostAcRaw.Value
                    : CpuBoostMode.Aggressive;
                var boostDc = boostDcRaw.HasValue && Enum.IsDefined(typeof(CpuBoostMode), boostDcRaw.Value)
                    ? (CpuBoostMode)boostDcRaw.Value
                    : CpuBoostMode.EfficientEnabled;

                return new CpuPerformanceState(
                    Math.Clamp((int)(maxAc ?? 100u), 0, 100),
                    Math.Clamp((int)(maxDc ?? 100u), 0, 100),
                    Math.Clamp((int)(minAc ?? 5u), 0, 100),
                    boostAc,
                    baseMhz,
                    (int)(freqAc ?? 0u),
                    maxAc.HasValue,
                    boostDc,
                    (int)(freqDc ?? 0u));
            }
            catch
            {
                return new CpuPerformanceState(100, 100, 5, CpuBoostMode.Aggressive, baseMhz, 0, false);
            }
        }
    }

    public static bool SetMaxProcessorPercent(int percent, bool applyToAc = true, bool applyToDc = true)
    {
        lock (SyncLock)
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

                bool ok = true;
                if (applyToAc)
                {
                    ok &= ApplyRailCap(scheme, isAc: true, clamped, pctVal, freqCapMhz, PreCapAcByScheme);
                }
                if (applyToDc)
                {
                    ok &= ApplyRailCap(scheme, isAc: false, clamped, pctVal, freqCapMhz, PreCapDcByScheme);
                }

                // Re-activate scheme so Windows enforces PROCTHROTTLEMAX + PROCFREQMAX immediately
                return PowerPlanService.SetActivePlan(scheme) && ok;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool SetBoostMode(CpuBoostMode mode, bool applyToAc = true, bool applyToDc = true)
    {
        lock (SyncLock)
        {
            try
            {
                var schemeOpt = PowerPlanService.GetActivePlanGuid();
                if (!schemeOpt.HasValue) return false;

                uint val = (uint)mode;
                Guid scheme = schemeOpt.Value;

                bool ok = true;
                if (applyToAc)
                {
                    if (PreCapAcByScheme.TryGetValue(scheme, out var snap))
                    {
                        PreCapAcByScheme[scheme] = snap with { BoostMode = val };
                    }
                    ok &= WriteSetting(scheme, SettingPerfBoostMode, isAc: true, val);
                }
                if (applyToDc)
                {
                    if (PreCapDcByScheme.TryGetValue(scheme, out var snap))
                    {
                        PreCapDcByScheme[scheme] = snap with { BoostMode = val };
                    }
                    ok &= WriteSetting(scheme, SettingPerfBoostMode, isAc: false, val);
                }

                return PowerPlanService.SetActivePlan(scheme) && ok;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool ApplyRailCap(
        Guid scheme,
        bool isAc,
        int clamped,
        uint pctVal,
        uint freqCapMhz,
        Dictionary<Guid, PreCapSettings> snapshotMap)
    {
        bool ok = true;
        if (clamped < 100)
        {
            // Snapshot original plan settings ONCE before applying a cap so uncapping restores exact defaults
            if (!snapshotMap.ContainsKey(scheme))
            {
                snapshotMap[scheme] = new PreCapSettings(
                    MinState: ReadSetting(scheme, SettingMinProcessorState, isAc),
                    MinState1: ReadSetting(scheme, SettingMinProcessorState1, isAc),
                    BoostMode: ReadSetting(scheme, SettingPerfBoostMode, isAc),
                    BoostPolicy: ReadSetting(scheme, SettingPerfBoostPolicy, isAc),
                    AutonomousMode: ReadSetting(scheme, SettingPerfAutonomousMode, isAc),
                    AllowThrottle: ReadSetting(scheme, SettingAllowThrottleStates, isAc),
                    Epp: ReadSetting(scheme, SettingEnergyPerfPreference, isAc),
                    Epp1: ReadSetting(scheme, SettingEnergyPerfPreference1, isAc),
                    CoreParkingMax: ReadSetting(scheme, SettingCoreParkingMaxCores, isAc),
                    CoreParkingMin: ReadSetting(scheme, SettingCoreParkingMinCores, isAc));
            }

            if (ReadSetting(scheme, SettingMinProcessorState, isAc) is uint minVal && minVal > pctVal)
            {
                _ = WriteSetting(scheme, SettingMinProcessorState, isAc, pctVal);
            }
            if (ReadSetting(scheme, SettingMinProcessorState1, isAc) is uint min1Val && min1Val > pctVal)
            {
                _ = WriteSetting(scheme, SettingMinProcessorState1, isAc, pctVal);
            }

            uint eppVal = (uint)Math.Clamp(100 - clamped, 0, 100);
            uint cpMinVal = (uint)Math.Min(clamped, 10);

            ok &= WriteSetting(scheme, SettingMaxProcessorState, isAc, pctVal);
            _ = WriteSetting(scheme, SettingMaxProcessorState1, isAc, pctVal);
            _ = WriteSetting(scheme, SettingMaxFrequencyMhz, isAc, freqCapMhz);
            _ = WriteSetting(scheme, SettingMaxFrequencyMhz1, isAc, freqCapMhz);
            _ = WriteSetting(scheme, SettingEnergyPerfPreference, isAc, eppVal);
            _ = WriteSetting(scheme, SettingEnergyPerfPreference1, isAc, eppVal);
            _ = WriteSetting(scheme, SettingPerfBoostPolicy, isAc, 0u);
            _ = WriteSetting(scheme, SettingPerfAutonomousMode, isAc, 0u);
            _ = WriteSetting(scheme, SettingAllowThrottleStates, isAc, 1u);
            _ = WriteSetting(scheme, SettingCoreParkingMaxCores, isAc, pctVal);
            _ = WriteSetting(scheme, SettingCoreParkingMinCores, isAc, cpMinVal);
            _ = WriteSetting(scheme, SettingPerfBoostMode, isAc, (uint)CpuBoostMode.Disabled);
        }
        else
        {
            ok &= WriteSetting(scheme, SettingMaxProcessorState, isAc, 100u);
            _ = WriteSetting(scheme, SettingMaxProcessorState1, isAc, 100u);
            _ = WriteSetting(scheme, SettingMaxFrequencyMhz, isAc, 0u);
            _ = WriteSetting(scheme, SettingMaxFrequencyMhz1, isAc, 0u);

            if (snapshotMap.Remove(scheme, out var snap))
            {
                if (snap.MinState.HasValue) _ = WriteSetting(scheme, SettingMinProcessorState, isAc, snap.MinState.Value);
                if (snap.MinState1.HasValue) _ = WriteSetting(scheme, SettingMinProcessorState1, isAc, snap.MinState1.Value);
                if (snap.BoostMode.HasValue) _ = WriteSetting(scheme, SettingPerfBoostMode, isAc, snap.BoostMode.Value);
                if (snap.BoostPolicy.HasValue) _ = WriteSetting(scheme, SettingPerfBoostPolicy, isAc, snap.BoostPolicy.Value);
                if (snap.AutonomousMode.HasValue) _ = WriteSetting(scheme, SettingPerfAutonomousMode, isAc, snap.AutonomousMode.Value);
                if (snap.AllowThrottle.HasValue) _ = WriteSetting(scheme, SettingAllowThrottleStates, isAc, snap.AllowThrottle.Value);
                if (snap.Epp.HasValue) _ = WriteSetting(scheme, SettingEnergyPerfPreference, isAc, snap.Epp.Value);
                if (snap.Epp1.HasValue) _ = WriteSetting(scheme, SettingEnergyPerfPreference1, isAc, snap.Epp1.Value);
                if (snap.CoreParkingMax.HasValue) _ = WriteSetting(scheme, SettingCoreParkingMaxCores, isAc, snap.CoreParkingMax.Value);
                if (snap.CoreParkingMin.HasValue) _ = WriteSetting(scheme, SettingCoreParkingMinCores, isAc, snap.CoreParkingMin.Value);
            }
            else
            {
                // No snapshot from this session — still clear any leftover cap overrides safely without clobbering intentional Disabled boost
                _ = WriteSetting(scheme, SettingCoreParkingMaxCores, isAc, 100u);
                _ = WriteSetting(scheme, SettingPerfBoostPolicy, isAc, isAc ? 100u : 40u);
                _ = WriteSetting(scheme, SettingPerfAutonomousMode, isAc, 1u);
                _ = WriteSetting(scheme, SettingAllowThrottleStates, isAc, 2u);
            }
        }

        return ok;
    }

    private static uint? ReadSetting(Guid scheme, Guid setting, bool isAc)
    {
        Guid sub = SubgroupProcessor;
        uint status = isAc
            ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out uint val)
            : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out val);
        return status == 0 ? val : null;
    }

    private static bool WriteSetting(Guid scheme, Guid setting, bool isAc, uint value)
    {
        Guid sub = SubgroupProcessor;
        uint status = isAc
            ? PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value)
            : PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value);
        return status == 0;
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
