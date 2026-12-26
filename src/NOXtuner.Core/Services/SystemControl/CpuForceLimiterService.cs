using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record CpuTargetProcess(
    int Pid,
    string Name,
    double WorkingSetMb,
    int LogicalCoreMaskCount,
    string Priority);

public sealed record CpuForceResult(
    bool JobCapActive,
    int EnforcedPercent,
    int ActiveCores,
    int ProcessesCapped,
    int AffinityUpdated,
    string Summary);

/// <summary>
/// Forced kernel-level CPU limiter using Windows Job Object Hard CPU Rate Control
/// combined with Process Core Affinity masking and optional BelowNormal priority.
/// Works even when firmware/Speed Shift ignores Windows power plan percentages.
/// Always restores full CPU affinity and priority when released or disposed.
/// </summary>
public sealed class CpuForceLimiterService : IDisposable
{
    public const int SafeMinCapPercent = 15;
    public const int SafeMaxCapPercent = 100;

    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JobObjectCpuRateControlEnable = 0x1;
    private const uint JobObjectCpuRateControlHardCap = 0x4;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "lsaiso", "winlogon", "dwm", "audiodg", "svchost", "explorer",
        "fontdrvhost", "sihost", "ctfmon", "Memory Compression", "SecurityHealthService",
        "MsMpEng", "NisSrv", "NOXToolkit", "NOXtuner.App",
        "WUDFHost", "dasHost", "taskhostw", "spoolsv", "conhost",
        "dllhost", "RuntimeBroker", "SearchIndexer", "WmiPrvSE", "NVDisplay.Container",
        "nvcontainer", "RadeonSoftware", "AMDRSServ", "atiesrxx", "atieclxx",
        "igfxCUIService", "igfxEM", "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService", "BEDaisy", "vgc", "vgtray", "PnkBstrA", "PnkBstrB",
        "FaceItService", "FACEITClient", "steamservice", "GameBar", "GameBarPresenceWriter",
        "rtss", "RTSSHooksLoader64", "msiexec", "TrustedInstaller", "TiWorker",
        "ShellExperienceHost", "StartMenuExperienceHost"
    };

    private sealed record ModifiedProcessState(
        long CreationFileTime,
        bool ModifiedAffinity,
        nint? OriginalAffinity,
        ProcessPriorityClass? OriginalPriority);

    private IntPtr _jobHandle = IntPtr.Zero;
    private int? _activeScopePid;
    private readonly Dictionary<int, long> _jobAssignedPids = [];
    private readonly Dictionary<int, ModifiedProcessState> _modifiedProcesses = [];
    private readonly object _lock = new();
    private bool _disposed;

    public bool IsActive
    {
        get
        {
            lock (_lock) return _jobHandle != IntPtr.Zero || _modifiedProcesses.Count > 0;
        }
    }

    public static long BuildAffinityMask(int activeLogicalCores, int totalLogicalCores)
    {
        int total = Math.Clamp(totalLogicalCores, 1, 64);
        int cores = Math.Clamp(activeLogicalCores, 1, total);
        ulong mask = cores >= 64 ? ulong.MaxValue : ((1UL << cores) - 1UL);
        return unchecked((long)mask);
    }

    public static IReadOnlyList<CpuTargetProcess> GetCandidateProcesses(int maxCount = 15)
    {
        int selfPid = Environment.ProcessId;
        var list = new List<CpuTargetProcess>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == selfPid || proc.SessionId == 0) continue;
                string name = proc.ProcessName;
                if (ProtectedProcessNames.Contains(name)) continue;

                double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                int maskCount = Environment.ProcessorCount;
                string priority = "Normal";
                try
                {
                    ulong mask = unchecked((ulong)proc.ProcessorAffinity.ToInt64());
                    maskCount = Math.Max(1, BitOperations.PopCount(mask));
                }
                catch { }
                try { priority = proc.PriorityClass.ToString(); } catch { }

                list.Add(new CpuTargetProcess(proc.Id, name, mb, maskCount, priority));
            }
            catch
            {
                // Access denied or exited process
            }
            finally
            {
                proc.Dispose();
            }
        }

        return list
            .OrderByDescending(p => p.WorkingSetMb)
            .Take(Math.Clamp(maxCount, 1, 50))
            .ToList();
    }

    public CpuForceResult ApplyForceLimit(int cpuCapPercent, int activeLogicalCores, int? specificPid = null, bool lowerPriority = false)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            int totalCores = Math.Clamp(Environment.ProcessorCount, 1, 64);
            int clampedPct = Math.Clamp(cpuCapPercent, SafeMinCapPercent, SafeMaxCapPercent);
            int clampedCores = Math.Clamp(activeLogicalCores, 1, totalCores);
            long affinityMask = BuildAffinityMask(clampedCores, totalCores);

            // When switching between different specific-PID targets (or single-PID vs all-apps), release the previous session first
            if ((_jobHandle != IntPtr.Zero || _modifiedProcesses.Count > 0) && _activeScopePid != specificPid)
            {
                _ = ReleaseAllLimitsInternal();
            }
            _activeScopePid = specificPid;

            bool jobOk = EnsureJobObjectWithHardCap(clampedPct);
            int cappedCount = 0;
            int affinityCount = 0;
            int selfPid = Environment.ProcessId;

            var targets = new List<Process>();
            if (specificPid.HasValue && specificPid.Value > 4 && specificPid.Value != selfPid)
            {
                try
                {
                    var p = Process.GetProcessById(specificPid.Value);
                    if (p.SessionId != 0 && !ProtectedProcessNames.Contains(p.ProcessName)) targets.Add(p);
                    else p.Dispose();
                }
                catch { }
            }
            else
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id <= 4 || p.Id == selfPid || p.SessionId == 0 || ProtectedProcessNames.Contains(p.ProcessName))
                        {
                            p.Dispose();
                            continue;
                        }
                        targets.Add(p);
                    }
                    catch { p.Dispose(); }
                }
            }

            foreach (var proc in targets)
            {
                try
                {
                    int pid = proc.Id;
                    if (!TryGetProcessStartFileTime(pid, out long creationFt) || creationFt == 0)
                    {
                        continue; // Fail closed: never modify a process whose creation identity cannot be verified
                    }

                    // Drop stale state if Windows reused this PID
                    if (_modifiedProcesses.TryGetValue(pid, out var existingState) && existingState.CreationFileTime != creationFt)
                    {
                        _modifiedProcesses.Remove(pid);
                        _jobAssignedPids.Remove(pid);
                        existingState = null;
                    }

                    bool anyModified = false;

                    if (jobOk)
                    {
                        IntPtr hProc = OpenProcess(ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation, false, pid);
                        if (hProc != IntPtr.Zero)
                        {
                            try
                            {
                                if (GetProcessTimes(hProc, out long verifyFt, out _, out _, out _) && verifyFt == creationFt)
                                {
                                    if (AssignProcessToJobObject(_jobHandle, hProc))
                                    {
                                        cappedCount++;
                                        _jobAssignedPids[pid] = creationFt;
                                        anyModified = true;
                                    }
                                    else if (Marshal.GetLastWin32Error() == 5 &&
                                             _jobAssignedPids.TryGetValue(pid, out long assignedFt) &&
                                             assignedFt == creationFt)
                                    {
                                        cappedCount++;
                                    }
                                }
                            }
                            finally
                            {
                                _ = CloseHandle(hProc);
                            }
                        }
                    }

                    bool modifiedAffinity = existingState?.ModifiedAffinity ?? false;
                    nint? origAffinity = existingState?.OriginalAffinity;
                    if (!modifiedAffinity)
                    {
                        try { origAffinity = proc.ProcessorAffinity; } catch { }
                    }

                    try
                    {
                        proc.ProcessorAffinity = unchecked((IntPtr)affinityMask);
                        affinityCount++;
                        modifiedAffinity = true;
                        anyModified = true;
                    }
                    catch { }

                    ProcessPriorityClass? origPriority = existingState?.OriginalPriority;
                    if (lowerPriority && clampedPct <= 60)
                    {
                        try
                        {
                            origPriority ??= proc.PriorityClass;
                            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                            anyModified = true;
                        }
                        catch { }
                    }
                    else if (origPriority.HasValue)
                    {
                        // Restore previously lowered priority when re-applying without lowering
                        try { proc.PriorityClass = origPriority.Value; } catch { }
                        origPriority = null;
                    }

                    if (anyModified || modifiedAffinity || origPriority.HasValue)
                    {
                        _modifiedProcesses[pid] = new ModifiedProcessState(
                            creationFt,
                            modifiedAffinity,
                            origAffinity,
                            origPriority);
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            string targetDesc = specificPid.HasValue ? $"PID {specificPid.Value}" : "heavy user apps";
            string summary = jobOk
                ? $"FORCED {clampedPct}% hard CPU cap + {clampedCores}/{totalCores} core(s) on {targetDesc} (Job capped: {cappedCount}, Affinity: {affinityCount})."
                : $"Applied {clampedCores}/{totalCores} core affinity on {affinityCount} process(es) (Job Object unavailable — run as Admin).";

            return new CpuForceResult(jobOk, clampedPct, clampedCores, cappedCount, affinityCount, summary);
        }
    }

    public string ReleaseAllLimits()
    {
        lock (_lock)
        {
            return ReleaseAllLimitsInternal();
        }
    }

    private static bool TryGetProcessStartFileTime(int pid, out long creationFileTime)
    {
        creationFileTime = 0;
        IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            return GetProcessTimes(h, out creationFileTime, out _, out _, out _);
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = CloseHandle(h);
        }
    }

    private string ReleaseAllLimitsInternal()
    {
        bool hadJob = false;
        if (_jobHandle != IntPtr.Zero)
        {
            // Disable CPU rate control on the Job Object before closing its handle so running processes are uncapped immediately
            var disabledInfo = new JobObjectCpuRateControlInfo { ControlFlags = 0, CpuRate = 0 };
            _ = SetInformationJobObject(
                _jobHandle,
                JobObjectCpuRateControlInformation,
                ref disabledInfo,
                (uint)Marshal.SizeOf<JobObjectCpuRateControlInfo>());

            _ = CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
            hadJob = true;
        }

        int totalCores = Math.Clamp(Environment.ProcessorCount, 1, 64);
        long fullMask = BuildAffinityMask(totalCores, totalCores);
        int restored = 0;

        foreach (var kv in _modifiedProcesses)
        {
            int pid = kv.Key;
            var state = kv.Value;
            try
            {
                // Fail-closed PID-reuse guard: require exact matching CreationFileTime
                if (state.CreationFileTime == 0 || !TryGetProcessStartFileTime(pid, out long currentFt) || currentFt != state.CreationFileTime)
                {
                    continue;
                }

                using var proc = Process.GetProcessById(pid);
                if (proc.SessionId == 0 || ProtectedProcessNames.Contains(proc.ProcessName)) continue;

                if (state.ModifiedAffinity)
                {
                    try { proc.ProcessorAffinity = state.OriginalAffinity ?? unchecked((IntPtr)fullMask); } catch { }
                }
                if (state.OriginalPriority.HasValue)
                {
                    try { proc.PriorityClass = state.OriginalPriority.Value; } catch { }
                }
                restored++;
            }
            catch
            {
                // Process already exited
            }
        }

        _jobAssignedPids.Clear();
        _modifiedProcesses.Clear();
        _activeScopePid = null;

        return hadJob || restored > 0
            ? $"Released forced CPU limits and restored full {totalCores}-core affinity on {restored} running process(es)."
            : "No forced CPU limits were active.";
    }

    private bool EnsureJobObjectWithHardCap(int cpuCapPercent)
    {
        bool createdNew = false;
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (_jobHandle == IntPtr.Zero) return false;
                createdNew = true;
            }

            var info = new JobObjectCpuRateControlInfo
            {
                ControlFlags = JobObjectCpuRateControlEnable | JobObjectCpuRateControlHardCap,
                CpuRate = (uint)(Math.Clamp(cpuCapPercent, SafeMinCapPercent, SafeMaxCapPercent) * 100)
            };

            bool ok = SetInformationJobObject(
                _jobHandle,
                JobObjectCpuRateControlInformation,
                ref info,
                (uint)Marshal.SizeOf<JobObjectCpuRateControlInfo>());
            if (!ok && createdNew)
            {
                _ = CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
            return ok;
        }
        catch
        {
            if (createdNew && _jobHandle != IntPtr.Zero)
            {
                _ = CloseHandle(_jobHandle);
                _jobHandle = IntPtr.Zero;
            }
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _ = ReleaseAllLimitsInternal();
        }
    }

    // Exact 8-byte layout: DWORD ControlFlags (4) + union { DWORD CpuRate; ... } (4)
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectCpuRateControlInfo
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        ref JobObjectCpuRateControlInfo lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);
}
