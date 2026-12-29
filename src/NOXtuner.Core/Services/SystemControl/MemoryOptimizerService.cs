using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using NOXtuner.Core.Services.Hardware;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record MemoryTrimResult(
    int TrimmedProcesses,
    int ScannedProcesses,
    double FreedMb,
    double ProcessDeltaMb);

public sealed record StandbyPurgeResult(bool Success, double FreedMb, string Message);

/// <summary>
/// Accurate, lightweight Windows memory optimizer.
/// Measures per-process working set BEFORE and AFTER EmptyWorkingSet so counts reflect
/// processes that ACTUALLY released memory (never inflating with skipped/zero-delta processes).
/// Also supports aggressive self-trimming and Windows Standby List flushing.
/// </summary>
public static class MemoryOptimizerService
{
    private const ulong MinMeaningfulDropBytes = 256UL * 1024UL; // 0.25 MB
    private const double BytesPerMb = 1024.0 * 1024.0;

    private static readonly HashSet<string> SkipProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "lsaiso", "svchost", "dwm", "winlogon", "fontdrvhost", "MsMpEng",
        "SecurityHealthService", "NisSrv", "audiodg", "spoolsv", "explorer", "sihost", "ctfmon",
        "Memory Compression", "WUDFHost", "dasHost", "NVDisplay.Container", "nvcontainer",
        "TrustedInstaller", "TiWorker", "msiexec", "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService", "BEDaisy", "vgc", "vgtray", "FACEITClient", "FaceItService",
        "PnkBstrA", "PnkBstrB", "rtss", "RTSSHooksLoader64", "NOXToolkit", "NOXtuner.App"
    };

    public static void TrimSelfWorkingSet(bool aggressiveGc = true)
    {
        try
        {
            if (aggressiveGc)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }

            using var current = Process.GetCurrentProcess();
            IntPtr h = current.Handle;
            _ = EmptyWorkingSet(h);
            _ = SetProcessWorkingSetSizeEx(h, new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch { }
    }

    public static MemoryTrimResult TrimBackgroundProcesses(
        int excludeForegroundPid = 0,
        ISet<string>? excludedProcessNames = null,
        bool aggressiveMultiPass = true)
    {
        EnablePrivilege("SeDebugPrivilege");
        EnablePrivilege("SeIncreaseQuotaPrivilege");

        double beforeSystemGb = ProcessMemoryReader.ReadSystemRam().UsedGb;
        int selfPid = Environment.ProcessId;
        int scanned = 0;
        int trimmed = 0;
        ulong totalDeltaBytes = 0;
        var heavySecondPassPids = new List<int>();

        HashSet<string>? normalizedExcluded = null;
        if (excludedProcessNames != null && excludedProcessNames.Count > 0)
        {
            normalizedExcluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in excludedProcessNames)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string clean = raw.Trim();
                if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
                if (!string.IsNullOrEmpty(clean)) normalizedExcluded.Add(clean);
            }
        }

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                int pid = proc.Id;
                if (pid <= 4 || pid == selfPid || pid == excludeForegroundPid || proc.SessionId == 0)
                {
                    continue;
                }

                string name = proc.ProcessName;
                if (SkipProcessNames.Contains(name))
                {
                    continue;
                }

                if (normalizedExcluded != null && normalizedExcluded.Contains(name))
                {
                    continue;
                }

                IntPtr handle = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, (uint)pid);
                if (handle == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    scanned++;
                    ulong beforeWs = ReadWorkingSetBytes(handle);
                    if (beforeWs < MinMeaningfulDropBytes)
                    {
                        continue;
                    }

                    bool emptied = EmptyWorkingSet(handle);
                    if (!emptied)
                    {
                        emptied = SetProcessWorkingSetSizeEx(handle, new IntPtr(-1), new IntPtr(-1), 0);
                    }
                    else
                    {
                        _ = SetProcessWorkingSetSizeEx(handle, new IntPtr(-1), new IntPtr(-1), 0);
                    }

                    if (!emptied)
                    {
                        continue;
                    }

                    ulong afterWs = ReadWorkingSetBytes(handle);
                    if (beforeWs > afterWs)
                    {
                        ulong drop = beforeWs - afterWs;
                        if (drop >= MinMeaningfulDropBytes)
                        {
                            trimmed++;
                            totalDeltaBytes += drop;
                        }
                    }

                    // Queue heavy apps that still hold >= 16 MB for an aggressive 2nd trim pass
                    if (aggressiveMultiPass && afterWs >= 16UL * 1024UL * 1024UL)
                    {
                        heavySecondPassPids.Add(pid);
                    }
                }
                finally
                {
                    _ = CloseHandle(handle);
                }
            }
            catch
            {
                // Ignore protected or exited processes
            }
            finally
            {
                proc.Dispose();
            }
        }

        // Aggressive 2nd pass on still-heavy background processes after a short settle
        if (aggressiveMultiPass && heavySecondPassPids.Count > 0)
        {
            Thread.Sleep(25);
            foreach (int pid in heavySecondPassPids)
            {
                IntPtr handle = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, (uint)pid);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    ulong beforeWs = ReadWorkingSetBytes(handle);
                    if (beforeWs < 8UL * 1024UL * 1024UL) continue;
                    _ = EmptyWorkingSet(handle);
                    _ = SetProcessWorkingSetSizeEx(handle, new IntPtr(-1), new IntPtr(-1), 0);
                    ulong afterWs = ReadWorkingSetBytes(handle);
                    if (beforeWs > afterWs)
                    {
                        totalDeltaBytes += beforeWs - afterWs;
                    }
                }
                catch { }
                finally
                {
                    _ = CloseHandle(handle);
                }
            }
        }

        double afterSystemGb = ProcessMemoryReader.ReadSystemRam().UsedGb;
        double systemDeltaMb = Math.Max(0.0, (beforeSystemGb - afterSystemGb) * 1024.0);
        double processDeltaMb = totalDeltaBytes / BytesPerMb;

        return new MemoryTrimResult(trimmed, scanned, systemDeltaMb, processDeltaMb);
    }

    public static StandbyPurgeResult PurgeStandbyMemoryList()
    {
        try
        {
            // Enable SeProfileSingleProcessPrivilege BEFORE reading standby bytes (NtQuerySystemInformation requires it!)
            EnablePrivilege("SeProfileSingleProcessPrivilege");
            ulong beforeStandbyBytes = ReadStandbyListBytes();

            int command = MemoryPurgeStandbyList;
            int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
            if (status != 0)
            {
                return new StandbyPurgeResult(
                    false,
                    0,
                    $"Standby purge unavailable (NTSTATUS 0x{status:X8}; requires Admin).");
            }

            ulong afterStandbyBytes = ReadStandbyListBytes();
            double freedMb = beforeStandbyBytes > afterStandbyBytes
                ? (beforeStandbyBytes - afterStandbyBytes) / BytesPerMb
                : 0.0;
            return new StandbyPurgeResult(true, freedMb, $"Standby list flushed — freed ~{freedMb:F0} MB.");
        }
        catch (Exception ex)
        {
            return new StandbyPurgeResult(false, 0, $"Standby purge error: {ex.Message}");
        }
    }

    private static ulong ReadStandbyListBytes()
    {
        try
        {
            // SYSTEM_MEMORY_LIST_INFORMATION has 22 pointer-sized fields; indices 5..12 are PageCountByPriority[0..7]
            var info = new UIntPtr[22];
            uint size = (uint)(info.Length * IntPtr.Size);
            if (NtQuerySystemInformation(SystemMemoryListInformation, info, size, out _) != 0)
            {
                return 0;
            }

            ulong standbyPages = 0;
            for (int i = 5; i <= 12; i++)
            {
                standbyPages += info[i].ToUInt64();
            }

            return standbyPages * (ulong)Environment.SystemPageSize;
        }
        catch
        {
            return 0;
        }
    }

    private static ulong ReadWorkingSetBytes(IntPtr processHandle)
    {
        var counters = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        return K32GetProcessMemoryInfo(processHandle, out counters, counters.Cb)
            ? counters.WorkingSetSize.ToUInt64()
            : 0UL;
    }

    private static void EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out IntPtr token))
        {
            return;
        }

        try
        {
            if (!LookupPrivilegeValue(null, privilegeName, out Luid luid))
            {
                return;
            }

            var tp = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            _ = AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int SystemMemoryListInformation = 80;
    private const int MemoryPurgeStandbyList = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr hProcess, out ProcessMemoryCounters counters, uint cb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, [Out] UIntPtr[] systemInformation, uint systemInformationLength, out uint returnLength);
}
