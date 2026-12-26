using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record ActiveRamCapInfo(
    int Pid,
    string Name,
    int CapMb,
    bool IsHardJobCap,
    long CreationFileTime);

public sealed record RamCapOperationResult(
    bool Success,
    string Summary);

/// <summary>
/// Safe Per-Process RAM Cap manager:
/// - Soft RAM Cap (Recommended): Uses SetProcessWorkingSetSizeEx(QUOTA_LIMITS_HARDWS_MAX_ENABLE)
///   to cap physical resident working set without crashing the app on bursts (excess spills safely to swap).
/// - Optional Hard Job Cap: Uses Windows Job Object JOB_OBJECT_LIMIT_PROCESS_MEMORY to hard-cap
///   commit charge so runaway memory leaks cannot consume the entire PC.
/// - Protects all critical OS, driver, audio, anti-cheat, and NOX Toolkit processes, verifies
///   exact process CreationFileTime against PID reuse, and auto-releases all caps on Dispose().
/// </summary>
public sealed class ProcessRamCapService : IDisposable
{
    public const int SafeMinCapMb = 128;
    public const int SafeMaxCapMb = 65536;

    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    private const uint QuotaLimitsHardWsMinDisable = 0x00000002;
    private const uint QuotaLimitsHardWsMaxEnable = 0x00000008;
    private const uint QuotaLimitsHardWsMaxDisable = 0x00000010;

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitProcessMemory = 0x00000100;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "lsaiso", "winlogon", "dwm", "audiodg", "svchost", "explorer",
        "fontdrvhost", "sihost", "ctfmon", "Memory Compression", "SecurityHealthService",
        "MsMpEng", "NisSrv", "NOXToolkit", "NOXtuner.App", "WUDFHost", "dasHost",
        "taskhostw", "spoolsv", "conhost", "dllhost", "RuntimeBroker", "SearchIndexer",
        "WmiPrvSE", "NVDisplay.Container", "nvcontainer", "RadeonSoftware", "AMDRSServ",
        "atiesrxx", "atieclxx", "igfxCUIService", "igfxEM", "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService", "BEDaisy", "vgc", "vgtray", "PnkBstrA", "PnkBstrB",
        "FaceItService", "FACEITClient", "steamservice", "GameBar", "GameBarPresenceWriter",
        "rtss", "RTSSHooksLoader64", "msiexec", "TrustedInstaller", "TiWorker",
        "ShellExperienceHost", "StartMenuExperienceHost"
    };

    private sealed class CappedEntry
    {
        public required int Pid { get; init; }
        public required string Name { get; init; }
        public required int CapMb { get; set; }
        public required bool IsHardJobCap { get; set; }
        public required long CreationFileTime { get; init; }
        public IntPtr JobHandle { get; set; } = IntPtr.Zero;
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, CappedEntry> _caps = [];
    private bool _disposed;

    public static int ClampCapMb(int capMb) => Math.Clamp(capMb, SafeMinCapMb, SafeMaxCapMb);

    public static bool IsProtectedProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return true;
        string clean = processName.Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        return string.IsNullOrEmpty(clean) || ProtectedProcessNames.Contains(clean);
    }

    public int ActiveCapCount
    {
        get
        {
            lock (_lock)
            {
                PruneExitedUnlocked();
                return _caps.Count;
            }
        }
    }

    public IReadOnlyList<ActiveRamCapInfo> GetActiveCaps()
    {
        lock (_lock)
        {
            PruneExitedUnlocked();
            return _caps.Values
                .Select(c => new ActiveRamCapInfo(c.Pid, c.Name, c.CapMb, c.IsHardJobCap, c.CreationFileTime))
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public ActiveRamCapInfo? GetCapForPid(int pid)
    {
        lock (_lock)
        {
            if (!_caps.TryGetValue(pid, out var entry)) return null;
            if (!TryGetProcessStartFileTime(pid, out long curFt) || curFt != entry.CreationFileTime)
            {
                CloseJobHandle(entry);
                _caps.Remove(pid);
                return null;
            }
            return new ActiveRamCapInfo(entry.Pid, entry.Name, entry.CapMb, entry.IsHardJobCap, entry.CreationFileTime);
        }
    }

    public RamCapOperationResult ApplyCap(int pid, string? expectedName, int capMb, bool hardJobCap = false)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (pid <= 4 || pid == Environment.ProcessId)
            {
                return new RamCapOperationResult(false, "Cannot cap System or NOX Toolkit processes.");
            }

            int clampedMb = ClampCapMb(capMb);
            string actualName;
            int sessionId;
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    return new RamCapOperationResult(false, $"PID {pid} has already exited.");
                }
                actualName = proc.ProcessName;
                sessionId = proc.SessionId;
            }
            catch
            {
                return new RamCapOperationResult(false, $"PID {pid} is no longer running or accessible.");
            }

            if (sessionId == 0 || IsProtectedProcess(actualName))
            {
                return new RamCapOperationResult(false, $"Blocked: '{actualName}' is a protected Windows/system/anti-cheat process.");
            }

            if (!string.IsNullOrWhiteSpace(expectedName))
            {
                string cleanExpected = expectedName.Trim();
                if (cleanExpected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) cleanExpected = cleanExpected[..^4];
                if (!actualName.Equals(cleanExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return new RamCapOperationResult(false, $"PID {pid} identity changed — click Refresh first.");
                }
            }

            if (!TryGetProcessStartFileTime(pid, out long creationFt) || creationFt == 0)
            {
                return new RamCapOperationResult(false, $"Could not verify process identity for '{actualName}' (PID {pid}).");
            }

            // Clean up any stale entry if PID was reused
            if (_caps.TryGetValue(pid, out var existing) && existing.CreationFileTime != creationFt)
            {
                CloseJobHandle(existing);
                _caps.Remove(pid);
                existing = null;
            }

            ulong maxBytes = (ulong)clampedMb * 1024UL * 1024UL;
            ulong minBytes = Math.Min(4UL * 1024UL * 1024UL, maxBytes / 4UL);

            IntPtr hProc = OpenProcess(ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation, false, pid);
            if (hProc == IntPtr.Zero)
            {
                return new RamCapOperationResult(false, $"Access denied opening '{actualName}' (PID {pid}).");
            }

            try
            {
                if (!GetProcessTimes(hProc, out long verifyFt, out _, out _, out _) || verifyFt != creationFt)
                {
                    return new RamCapOperationResult(false, $"Process PID {pid} exited before cap could be applied.");
                }

                // Step 1: Soft Working-Set Cap (keeps resident physical RAM <= capMb)
                bool softOk = SetProcessWorkingSetSizeEx(
                    hProc,
                    unchecked((IntPtr)(long)minBytes),
                    unchecked((IntPtr)(long)maxBytes),
                    QuotaLimitsHardWsMaxEnable | QuotaLimitsHardWsMinDisable);

                if (!softOk && !hardJobCap)
                {
                    return new RamCapOperationResult(
                        false,
                        $"Could not set soft RAM cap on '{actualName}' (Win32 error {Marshal.GetLastWin32Error()}; requires Admin).");
                }

                // Step 2: Optional Hard Job Object Commit Cap
                IntPtr jobHandle = existing?.JobHandle ?? IntPtr.Zero;
                bool hardApplied = false;
                if (hardJobCap)
                {
                    if (EnsureHardJobCap(ref jobHandle, hProc, maxBytes, alreadyAssigned: existing?.JobHandle != IntPtr.Zero))
                    {
                        hardApplied = true;
                    }
                    else if (!softOk)
                    {
                        return new RamCapOperationResult(false, $"Could not apply Hard Job RAM cap to '{actualName}' (process may already be in a restricted job).");
                    }
                }
                else if (jobHandle != IntPtr.Zero)
                {
                    DisableAndCloseJob(ref jobHandle);
                }

                _caps[pid] = new CappedEntry
                {
                    Pid = pid,
                    Name = actualName,
                    CapMb = clampedMb,
                    IsHardJobCap = hardApplied,
                    CreationFileTime = creationFt,
                    JobHandle = jobHandle
                };

                string modeLabel = hardApplied
                    ? "Soft + Hard Job Cap"
                    : (hardJobCap ? "Soft RAM Cap (Job busy)" : "Soft RAM Cap");
                return new RamCapOperationResult(true, $"Capped '{actualName}' (PID {pid}) to {clampedMb} MB [{modeLabel}].");
            }
            finally
            {
                _ = CloseHandle(hProc);
            }
        }
    }

    public RamCapOperationResult ReleaseCap(int pid)
    {
        lock (_lock)
        {
            if (!_caps.TryGetValue(pid, out var entry))
            {
                return new RamCapOperationResult(false, $"PID {pid} does not have an active RAM cap.");
            }

            ReleaseEntryUnlocked(entry);
            _caps.Remove(pid);
            return new RamCapOperationResult(true, $"Released RAM cap on '{entry.Name}' (PID {pid}).");
        }
    }

    public RamCapOperationResult ReleaseAllCaps()
    {
        lock (_lock)
        {
            return ReleaseAllCapsUnlocked();
        }
    }

    private RamCapOperationResult ReleaseAllCapsUnlocked()
    {
        if (_caps.Count == 0)
        {
            return new RamCapOperationResult(true, "No active per-process RAM caps.");
        }

        int count = _caps.Count;
        foreach (var entry in _caps.Values)
        {
            ReleaseEntryUnlocked(entry);
        }
        _caps.Clear();
        return new RamCapOperationResult(true, $"Released RAM cap(s) on {count} process(es).");
    }

    private static void ReleaseEntryUnlocked(CappedEntry entry)
    {
        if (entry.JobHandle != IntPtr.Zero)
        {
            IntPtr jh = entry.JobHandle;
            DisableAndCloseJob(ref jh);
            entry.JobHandle = IntPtr.Zero;
        }

        if (!TryGetProcessStartFileTime(entry.Pid, out long curFt) || curFt != entry.CreationFileTime)
        {
            return;
        }

        IntPtr hProc = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, entry.Pid);
        if (hProc == IntPtr.Zero) return;
        try
        {
            if (GetProcessTimes(hProc, out long verifyFt, out _, out _, out _) && verifyFt == entry.CreationFileTime)
            {
                _ = SetProcessWorkingSetSizeEx(
                    hProc,
                    new IntPtr(-1),
                    new IntPtr(-1),
                    QuotaLimitsHardWsMaxDisable | QuotaLimitsHardWsMinDisable);
            }
        }
        catch { }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    private void PruneExitedUnlocked()
    {
        if (_caps.Count == 0) return;
        List<int>? dead = null;
        foreach (var kv in _caps)
        {
            if (!TryGetProcessStartFileTime(kv.Key, out long curFt) || curFt != kv.Value.CreationFileTime)
            {
                CloseJobHandle(kv.Value);
                (dead ??= []).Add(kv.Key);
            }
        }
        if (dead != null)
        {
            foreach (int pid in dead) _caps.Remove(pid);
        }
    }

    private static bool EnsureHardJobCap(ref IntPtr jobHandle, IntPtr hProc, ulong limitBytes, bool alreadyAssigned)
    {
        bool created = false;
        try
        {
            if (jobHandle == IntPtr.Zero)
            {
                jobHandle = CreateJobObjectW(IntPtr.Zero, null);
                if (jobHandle == IntPtr.Zero) return false;
                created = true;
            }

            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitProcessMemory
                },
                ProcessMemoryLimit = new UIntPtr(limitBytes)
            };

            bool ok = SetInformationJobObject(
                jobHandle,
                JobObjectExtendedLimitInformationClass,
                ref info,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>());

            if (!ok)
            {
                if (created) DisableAndCloseJob(ref jobHandle);
                return false;
            }

            if (!alreadyAssigned)
            {
                if (!AssignProcessToJobObject(jobHandle, hProc))
                {
                    if (created) DisableAndCloseJob(ref jobHandle);
                    return false;
                }
            }

            return true;
        }
        catch
        {
            if (created) DisableAndCloseJob(ref jobHandle);
            return false;
        }
    }

    private static void CloseJobHandle(CappedEntry entry)
    {
        if (entry.JobHandle == IntPtr.Zero) return;
        IntPtr jh = entry.JobHandle;
        DisableAndCloseJob(ref jh);
        entry.JobHandle = IntPtr.Zero;
    }

    private static void DisableAndCloseJob(ref IntPtr jobHandle)
    {
        if (jobHandle == IntPtr.Zero) return;
        try
        {
            var clear = new JobObjectExtendedLimitInformation();
            _ = SetInformationJobObject(
                jobHandle,
                JobObjectExtendedLimitInformationClass,
                ref clear,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>());
        }
        catch { }
        try { _ = CloseHandle(jobHandle); } catch { }
        jobHandle = IntPtr.Zero;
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

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _ = ReleaseAllCapsUnlocked();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        ref JobObjectExtendedLimitInformation lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);
}
