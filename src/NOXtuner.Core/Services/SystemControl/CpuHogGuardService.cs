using System.Diagnostics;
using System.Runtime.InteropServices;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record ThrottledHogInfo(
    int Pid,
    string Name,
    double PeakCpuPercent,
    string AppliedAction,
    DateTime AppliedUtc);

public sealed record CpuHogGuardSnapshot(
    bool IsEnabled,
    int ActiveThrottledCount,
    int ActiveRulesAppliedCount,
    string Summary,
    IReadOnlyList<ThrottledHogInfo> ActiveHogs)
{
    public static CpuHogGuardSnapshot Disabled { get; } = new(
        false, 0, 0, "Auto CPU-Hog Guard is OFF (0% overhead). Toggle ON or click 'Throttle Hogs Now' anytime.", []);
}

/// <summary>
/// Bill2-style Triggerable Auto CPU-Hog &amp; Per-App Affinity Rules Engine:
/// - Strictly opt-in / triggerable (0% CPU &amp; 0 allocations when disabled).
/// - Watches background user processes; if any non-protected app sustains CPU >= Threshold%
///   for >= DurationSeconds, throttles it to BelowNormal + optional Windows 11 Efficiency Mode (EcoQoS),
///   and automatically restores its original priority once it calms down.
/// - Enforces persistent per-app Priority, Eco Mode, and Core Affinity rules (e.g. cap browser to 4 cores).
/// - Uses PID + CreationFileTime verification, protects all OS/Session-0/driver/anti-cheat processes,
///   and cleanly restores 100% of modified processes on RestoreAll() or Dispose().
/// </summary>
public sealed class CpuHogGuardService : IDisposable
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformation = 0x0200;
    private const int ProcessPowerThrottlingInfoClass = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private sealed class CpuSampleState
    {
        public long CreationFileTime;
        public long LastCpuTicks; // Kernel + User 100ns ticks
        public DateTime LastSampleUtc;
        public DateTime? HighSinceUtc;
        public DateTime? CalmSinceUtc;
        public double LastCpuPercent;
    }

    private sealed record SavedProcessMod(
        int Pid,
        string Name,
        long CreationFileTime,
        ProcessPriorityClass? OriginalPriority,
        bool ModifiedEcoQos,
        nint? OriginalAffinity,
        double PeakCpuPercent,
        string ActionLabel,
        DateTime AppliedUtc,
        bool IsPersistentRule);

    private readonly object _lock = new();
    private readonly Dictionary<int, CpuSampleState> _samples = [];
    private readonly Dictionary<int, SavedProcessMod> _modified = [];
    private bool _disposed;

    public static double ComputeCpuPercent(long deltaCpu100NsTicks, double elapsedSeconds, int logicalCores)
    {
        if (deltaCpu100NsTicks <= 0 || elapsedSeconds <= 0.05 || !double.IsFinite(elapsedSeconds) || logicalCores <= 0)
        {
            return 0.0;
        }
        double cpuSeconds = deltaCpu100NsTicks / 10_000_000.0;
        return Math.Clamp(cpuSeconds / (elapsedSeconds * logicalCores) * 100.0, 0.0, 100.0);
    }

    public static ProcessPriorityClass ParsePriorityClass(string? priority) => (priority ?? "").Trim().ToLowerInvariant() switch
    {
        "idle" => ProcessPriorityClass.Idle,
        "belownormal" => ProcessPriorityClass.BelowNormal,
        "abovenormal" => ProcessPriorityClass.AboveNormal,
        "high" => ProcessPriorityClass.High,
        _ => ProcessPriorityClass.Normal
    };

    public static bool IsSafeRuleTarget(string? processName)
    {
        string norm = GameBoosterService.NormalizeProcessName(processName);
        return !string.IsNullOrEmpty(norm) && !GameBoosterService.IsProtectedBackgroundProcess(norm);
    }

    public CpuHogGuardSnapshot GetSnapshot(bool enabled)
    {
        lock (_lock)
        {
            return BuildSnapshotUnlocked(enabled);
        }
    }

    /// <summary>
    /// Periodic evaluation called every ~2s from background telemetry loop when enabled.
    /// </summary>
    public CpuHogGuardSnapshot EvaluateTick(
        int foregroundPid,
        int activeGamePid,
        CpuHogGuardConfig config,
        DateTime nowUtc,
        bool manualTriggerNow = false)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_lock)
        {
            if (_disposed) return CpuHogGuardSnapshot.Disabled;

            bool effectiveEnabled = config.Enabled || manualTriggerNow;
            if (!effectiveEnabled)
            {
                if (_modified.Count > 0)
                {
                    RestoreAllUnlocked();
                }
                _samples.Clear();
                return CpuHogGuardSnapshot.Disabled;
            }

            int thresholdPct = Math.Clamp(config.CpuThresholdPercent, 10, 80);
            int durationSec = manualTriggerNow ? 0 : Math.Clamp(config.DurationSeconds, 2, 30);
            double calmThresholdPct = thresholdPct * 0.5;
            int logicalCores = Math.Max(1, Environment.ProcessorCount);
            int selfPid = Environment.ProcessId;

            var excluded = new HashSet<string>(
                (config.ExcludedApps ?? []).Select(GameBoosterService.NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                StringComparer.OrdinalIgnoreCase);

            var rulesByName = new Dictionary<string, ProcessCpuRule>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in config.PerAppRules ?? [])
            {
                if (r == null) continue;
                string norm = GameBoosterService.NormalizeProcessName(r.ProcessName);
                if (!string.IsNullOrEmpty(norm) && IsSafeRuleTarget(norm))
                {
                    rulesByName[norm] = r;
                }
            }

            var alivePids = new HashSet<int>();
            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch { return BuildSnapshotUnlocked(config.Enabled); }

            foreach (var p in procs)
            {
                try
                {
                    int pid = p.Id;
                    if (pid <= 4 || pid == selfPid || p.SessionId == 0) continue;
                    alivePids.Add(pid);

                    string norm = GameBoosterService.NormalizeProcessName(p.ProcessName);
                    if (!IsSafeRuleTarget(norm)) continue;

                    if (!TryQueryProcessCpuTicks(pid, out long createFt, out long cpuTicks) || createFt == 0)
                    {
                        continue;
                    }

                    // 1. Apply persistent per-app rule if configured (skip active game PID!)
                    if (pid != activeGamePid && rulesByName.TryGetValue(norm, out var rule))
                    {
                        ApplyPersistentRuleUnlocked(p, pid, norm, createFt, rule, logicalCores, nowUtc);
                        continue;
                    }

                    // 2. Skip excluded apps, active game, and optionally the active foreground window
                    if (pid == activeGamePid || excluded.Contains(norm) || (config.SkipForegroundApp && pid == foregroundPid))
                    {
                        // If user just clicked back into a throttled hog window, immediately restore it!
                        if (_modified.TryGetValue(pid, out var fgMod) && !fgMod.IsPersistentRule && fgMod.CreationFileTime == createFt)
                        {
                            RestoreSingleUnlocked(fgMod);
                            _modified.Remove(pid);
                        }
                        continue;
                    }

                    if (!_samples.TryGetValue(pid, out var st) || st.CreationFileTime != createFt)
                    {
                        _samples[pid] = new CpuSampleState
                        {
                            CreationFileTime = createFt,
                            LastCpuTicks = cpuTicks,
                            LastSampleUtc = nowUtc
                        };
                        continue;
                    }

                    double dt = (nowUtc - st.LastSampleUtc).TotalSeconds;
                    if (dt < 0.5) continue;

                    double cpuPct = ComputeCpuPercent(cpuTicks - st.LastCpuTicks, dt, logicalCores);
                    st.LastCpuTicks = cpuTicks;
                    st.LastSampleUtc = nowUtc;
                    st.LastCpuPercent = cpuPct;

                    bool alreadyThrottled = _modified.TryGetValue(pid, out var existingMod) && existingMod.CreationFileTime == createFt;

                    if (cpuPct >= thresholdPct)
                    {
                        st.CalmSinceUtc = null;
                        st.HighSinceUtc ??= nowUtc;
                        if (!alreadyThrottled && (nowUtc - st.HighSinceUtc.Value).TotalSeconds >= durationSec)
                        {
                            ThrottleHogUnlocked(p, pid, norm, createFt, cpuPct, config.UseEcoMode, nowUtc);
                        }
                        else if (alreadyThrottled && existingMod != null && cpuPct > existingMod.PeakCpuPercent)
                        {
                            _modified[pid] = existingMod with { PeakCpuPercent = cpuPct };
                        }
                    }
                    else
                    {
                        st.HighSinceUtc = null;
                        if (alreadyThrottled && existingMod != null && !existingMod.IsPersistentRule && config.AutoRestoreWhenCalm && cpuPct <= calmThresholdPct)
                        {
                            st.CalmSinceUtc ??= nowUtc;
                            if ((nowUtc - st.CalmSinceUtc.Value).TotalSeconds >= 10.0)
                            {
                                RestoreSingleUnlocked(existingMod);
                                _modified.Remove(pid);
                                st.CalmSinceUtc = null;
                            }
                        }
                        else
                        {
                            st.CalmSinceUtc = null;
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            // Prune exited PIDs
            foreach (int deadPid in _samples.Keys.Where(k => !alivePids.Contains(k)).ToList())
            {
                _samples.Remove(deadPid);
            }
            foreach (int deadPid in _modified.Keys.Where(k => !alivePids.Contains(k)).ToList())
            {
                _modified.Remove(deadPid);
            }

            return BuildSnapshotUnlocked(config.Enabled);
        }
    }

    public int RestoreAll()
    {
        lock (_lock)
        {
            return RestoreAllUnlocked();
        }
    }

    private void ThrottleHogUnlocked(
        Process p,
        int pid,
        string name,
        long createFt,
        double cpuPct,
        bool useEcoMode,
        DateTime nowUtc)
    {
        ProcessPriorityClass? origPrio = null;
        bool changedPrio = false;
        try
        {
            origPrio = p.PriorityClass;
            if (origPrio != ProcessPriorityClass.Idle && origPrio != ProcessPriorityClass.BelowNormal)
            {
                p.PriorityClass = ProcessPriorityClass.BelowNormal;
                changedPrio = true;
            }
        }
        catch { }

        bool ecoSet = useEcoMode && SetProcessEcoQosVerified(pid, createFt, enableEcoMode: true);
        if (changedPrio || ecoSet)
        {
            string label = ecoSet ? "Auto-Hog: BelowNormal + Eco" : "Auto-Hog: BelowNormal";
            _modified[pid] = new SavedProcessMod(
                pid, name, createFt,
                changedPrio ? origPrio : null,
                ecoSet,
                OriginalAffinity: null,
                PeakCpuPercent: cpuPct,
                ActionLabel: label,
                AppliedUtc: nowUtc,
                IsPersistentRule: false);
        }
    }

    private void ApplyPersistentRuleUnlocked(
        Process p,
        int pid,
        string name,
        long createFt,
        ProcessCpuRule rule,
        int logicalCores,
        DateTime nowUtc)
    {
        if (_modified.TryGetValue(pid, out var existing) && existing.CreationFileTime == createFt && existing.IsPersistentRule)
        {
            return; // Rule already enforced on this exact process instance
        }

        ProcessPriorityClass targetPrio = ParsePriorityClass(rule.Priority);
        ProcessPriorityClass? origPrio = null;
        bool changedPrio = false;
        try
        {
            origPrio = p.PriorityClass;
            if (origPrio != targetPrio)
            {
                p.PriorityClass = targetPrio;
                changedPrio = true;
            }
        }
        catch { }

        nint? origAff = null;
        bool changedAff = false;
        if (rule.MaxCores > 0 && rule.MaxCores < logicalCores)
        {
            try
            {
                origAff = p.ProcessorAffinity;
                long mask = CpuForceLimiterService.BuildAffinityMask(rule.MaxCores, logicalCores);
                p.ProcessorAffinity = unchecked((IntPtr)mask);
                changedAff = true;
            }
            catch { }
        }

        bool ecoSet = rule.EnableEcoMode && SetProcessEcoQosVerified(pid, createFt, enableEcoMode: true);
        if (changedPrio || changedAff || ecoSet)
        {
            var parts = new List<string>(3) { targetPrio.ToString() };
            if (rule.MaxCores > 0 && rule.MaxCores < logicalCores) parts.Add($"{rule.MaxCores}c");
            if (ecoSet) parts.Add("Eco");
            _modified[pid] = new SavedProcessMod(
                pid, name, createFt,
                changedPrio ? origPrio : null,
                ecoSet,
                changedAff ? origAff : null,
                PeakCpuPercent: 0,
                ActionLabel: $"Rule: {string.Join("+", parts)}",
                AppliedUtc: nowUtc,
                IsPersistentRule: true);
        }
    }

    private int RestoreAllUnlocked()
    {
        int restored = 0;
        foreach (var mod in _modified.Values)
        {
            if (RestoreSingleUnlocked(mod)) restored++;
        }
        _modified.Clear();
        return restored;
    }

    private static bool RestoreSingleUnlocked(SavedProcessMod mod)
    {
        if (!TryQueryProcessCpuTicks(mod.Pid, out long currentFt, out _) || currentFt != mod.CreationFileTime)
        {
            return false; // Process exited or PID reused
        }

        bool any = false;
        if (mod.ModifiedEcoQos)
        {
            if (SetProcessEcoQosVerified(mod.Pid, mod.CreationFileTime, enableEcoMode: false)) any = true;
        }
        try
        {
            using var p = Process.GetProcessById(mod.Pid);
            if (!p.HasExited)
            {
                if (mod.OriginalPriority.HasValue)
                {
                    p.PriorityClass = mod.OriginalPriority.Value;
                    any = true;
                }
                if (mod.OriginalAffinity.HasValue)
                {
                    p.ProcessorAffinity = mod.OriginalAffinity.Value;
                    any = true;
                }
            }
        }
        catch { }
        return any;
    }

    private CpuHogGuardSnapshot BuildSnapshotUnlocked(bool enabled)
    {
        var hogs = _modified.Values
            .OrderByDescending(m => m.AppliedUtc)
            .Select(m => new ThrottledHogInfo(m.Pid, m.Name, m.PeakCpuPercent, m.ActionLabel, m.AppliedUtc))
            .ToList();

        int hogCount = _modified.Values.Count(m => !m.IsPersistentRule);
        int ruleCount = _modified.Values.Count(m => m.IsPersistentRule);
        string summary = !enabled && hogs.Count == 0
            ? "Auto CPU-Hog Guard is OFF (0% overhead). Toggle ON or click 'Throttle Hogs Now' anytime."
            : (hogs.Count > 0
                ? $"ACTIVE: {hogCount} CPU hog(s) throttled  •  {ruleCount} per-app rule(s) enforced."
                : "WATCHING: Monitoring background apps for sustained CPU spikes (0% idle impact).");

        return new CpuHogGuardSnapshot(enabled, hogCount, ruleCount, summary, hogs);
    }

    private static bool TryQueryProcessCpuTicks(int pid, out long creationFileTime, out long totalCpuTicks)
    {
        creationFileTime = 0;
        totalCpuTicks = 0;
        IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(h, out creationFileTime, out _, out long kernelFt, out long userFt))
            {
                return false;
            }
            totalCpuTicks = kernelFt + userFt;
            return true;
        }
        finally
        {
            _ = CloseHandle(h);
        }
    }

    private static bool SetProcessEcoQosVerified(int pid, long expectedCreationFt, bool enableEcoMode)
    {
        IntPtr h = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(h, out long curFt, out _, out _, out _) || curFt != expectedCreationFt)
            {
                return false;
            }
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = enableEcoMode ? ProcessPowerThrottlingExecutionSpeed : 0,
                StateMask = enableEcoMode ? ProcessPowerThrottlingExecutionSpeed : 0
            };
            return SetProcessInformation(h, ProcessPowerThrottlingInfoClass, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch { return false; }
        finally { _ = CloseHandle(h); }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _ = RestoreAllUnlocked();
            _samples.Clear();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState lpProcessInformation, int processInformationSize);
}
