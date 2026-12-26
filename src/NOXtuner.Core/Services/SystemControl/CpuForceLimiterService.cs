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

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "winlogon", "dwm", "audiodg", "svchost", "explorer",
        "fontdrvhost", "sihost", "ctfmon", "Memory Compression", "SecurityHealthService",
        "MsMpEng", "NisSrv", "NOXToolkit", "NOXtuner.App"
    };

    private IntPtr _jobHandle = IntPtr.Zero;
    private readonly HashSet<int> _modifiedPids = [];
    private readonly Dictionary<int, ProcessPriorityClass> _originalPriorities = [];
    private readonly object _lock = new();
    private bool _disposed;

    public bool IsActive
    {
        get
        {
            lock (_lock) return _jobHandle != IntPtr.Zero || _modifiedPids.Count > 0;
        }
    }

    public static long BuildAffinityMask(int activeLogicalCores, int totalLogicalCores)
    {
        int total = Math.Clamp(totalLogicalCores, 1, 63);
        int cores = Math.Clamp(activeLogicalCores, 1, total);
        return (1L << cores) - 1L;
    }

    public static IReadOnlyList<CpuTargetProcess> GetCandidateProcesses(int maxCount = 15)
    {
        int selfPid = Environment.ProcessId;
        var list = new List<CpuTargetProcess>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == selfPid) continue;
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

            int totalCores = Math.Clamp(Environment.ProcessorCount, 1, 63);
            int clampedPct = Math.Clamp(cpuCapPercent, SafeMinCapPercent, SafeMaxCapPercent);
            int clampedCores = Math.Clamp(activeLogicalCores, 1, totalCores);
            long affinityMask = BuildAffinityMask(clampedCores, totalCores);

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
                    if (!ProtectedProcessNames.Contains(p.ProcessName)) targets.Add(p);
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
                        if (p.Id <= 4 || p.Id == selfPid || ProtectedProcessNames.Contains(p.ProcessName))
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
                    if (jobOk)
                    {
                        IntPtr hProc = OpenProcess(ProcessSetQuota | ProcessTerminate, false, pid);
                        if (hProc != IntPtr.Zero)
                        {
                            try
                            {
                                if (AssignProcessToJobObject(_jobHandle, hProc))
                                {
                                    cappedCount++;
                                    _modifiedPids.Add(pid);
                                }
                                else if (Marshal.GetLastWin32Error() == 5 && _modifiedPids.Contains(pid))
                                {
                                    // Already assigned to our job object
                                    cappedCount++;
                                }
                            }
                            finally
                            {
                                _ = CloseHandle(hProc);
                            }
                        }
                    }

                    try
                    {
                        proc.ProcessorAffinity = (IntPtr)affinityMask;
                        affinityCount++;
                        _modifiedPids.Add(pid);
                    }
                    catch { }

                    if (lowerPriority && clampedPct <= 60)
                    {
                        try
                        {
                            if (!_originalPriorities.ContainsKey(pid))
                            {
                                _originalPriorities[pid] = proc.PriorityClass;
                            }
                            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                        }
                        catch { }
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

    private string ReleaseAllLimitsInternal()
    {
        bool hadJob = false;
        if (_jobHandle != IntPtr.Zero)
        {
            _ = CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
            hadJob = true;
        }

        int totalCores = Math.Clamp(Environment.ProcessorCount, 1, 63);
        long fullMask = BuildAffinityMask(totalCores, totalCores);
        int restored = 0;

        foreach (int pid in _modifiedPids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                try { proc.ProcessorAffinity = (IntPtr)fullMask; } catch { }
                if (_originalPriorities.TryGetValue(pid, out var origPrio))
                {
                    try { proc.PriorityClass = origPrio; } catch { }
                }
                restored++;
            }
            catch
            {
                // Process already exited
            }
        }

        _modifiedPids.Clear();
        _originalPriorities.Clear();

        return hadJob || restored > 0
            ? $"Released forced CPU limits and restored full {totalCores}-core affinity on {restored} running process(es)."
            : "No forced CPU limits were active.";
    }

    private bool EnsureJobObjectWithHardCap(int cpuCapPercent)
    {
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (_jobHandle == IntPtr.Zero) return false;
            }

            var info = new JobObjectCpuRateControlInfo
            {
                ControlFlags = JobObjectCpuRateControlEnable | JobObjectCpuRateControlHardCap,
                CpuRate = (uint)(Math.Clamp(cpuCapPercent, SafeMinCapPercent, SafeMaxCapPercent) * 100)
            };

            return SetInformationJobObject(
                _jobHandle,
                JobObjectCpuRateControlInformation,
                ref info,
                (uint)Marshal.SizeOf<JobObjectCpuRateControlInfo>());
        }
        catch
        {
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
}
