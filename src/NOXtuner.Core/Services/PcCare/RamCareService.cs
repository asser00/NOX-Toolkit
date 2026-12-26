using System.Diagnostics;
using System.Runtime.InteropServices;
using NOXtuner.Core.Services.Hardware;

namespace NOXtuner.Core.Services.PcCare;

public sealed record ProcessRamInfo(
    int Pid,
    string Name,
    double WorkingSetMb,
    double PrivateMemoryMb = 0,
    double EstimatedPagedOutMb = 0);

/// <summary>
/// RAM Care helper: lists top RAM-consuming and swap-bloating processes, measures real before/after trim deltas,
/// reports NOX Toolkit's own footprint, and safely terminates user processes.
/// </summary>
public static class RamCareService
{
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessSessionInformation = 24;
    private const int ProcessBreakOnTermination = 29;

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "svchost", "dwm", "winlogon", "fontdrvhost", "MsMpEng",
        "SecurityHealthService", "audiodg", "spoolsv", "explorer"
    };

    public static double GetSelfWorkingSetMb() =>
        ProcessMemoryReader.ReadProcessWorkingSetMb(Environment.ProcessId);

    public static IReadOnlyList<ProcessRamInfo> GetTopProcesses(int count = 15, bool sortByPagedOut = false)
    {
        var list = new List<ProcessRamInfo>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4) continue;
                double wsMb = proc.WorkingSet64 / BytesPerMb;
                double privMb = Math.Max(0.0, proc.PrivateMemorySize64 / BytesPerMb);
                double pagedMb = Math.Max(0.0, privMb - wsMb);
                if (wsMb > 1.0 || pagedMb > 1.0)
                {
                    list.Add(new ProcessRamInfo(proc.Id, proc.ProcessName, wsMb, privMb, pagedMb));
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        IOrderedEnumerable<ProcessRamInfo> ordered = sortByPagedOut
            ? list.OrderByDescending(p => p.EstimatedPagedOutMb).ThenByDescending(p => p.WorkingSetMb)
            : list.OrderByDescending(p => p.WorkingSetMb);

        return ordered.Take(Math.Max(1, count)).ToList();
    }

    public static (bool Success, double FreedMb) TrimProcess(int pid)
    {
        if (pid <= 4) return (false, 0);
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle == IntPtr.Zero) return (false, 0);
            if (!ProcessMemoryReader.TryReadProcessWorkingSetMb(handle, out double beforeMb))
            {
                return (false, 0);
            }
            if (!EmptyWorkingSet(handle))
            {
                return (false, 0);
            }
            if (!ProcessMemoryReader.TryReadProcessWorkingSetMb(handle, out double afterMb))
            {
                return (true, 0);
            }
            double freedMb = Math.Max(0.0, beforeMb - afterMb);
            return (true, freedMb);
        }
        catch
        {
            return (false, 0);
        }
        finally
        {
            if (handle != IntPtr.Zero) _ = CloseHandle(handle);
        }
    }

    public static (bool Success, string Message) EndProcessSafe(int pid, string? expectedName = null)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return (false, "Cannot terminate this system or NOX Toolkit process.");
        }

        // Open a SINGLE handle for all identity/safety checks and termination to eliminate PID-reuse TOCTOU races
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessTerminate | ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle == IntPtr.Zero)
            {
                return (false, $"Could not open PID {pid} (protected or already exited).");
            }

            string? imagePath = QueryProcessImagePath(handle);
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return (false, $"Blocked: could not verify process identity for PID {pid}.");
            }

            string name = Path.GetFileNameWithoutExtension(imagePath);
            if (CriticalProcessNames.Contains(name))
            {
                return (false, $"Blocked: '{name}' is a critical Windows process.");
            }

            // Fail-closed Session 0 check on the exact open handle
            if (NtQueryInformationProcess(handle, ProcessSessionInformation, out uint sessionId, sizeof(uint), out _) != 0 || sessionId == 0)
            {
                return (false, $"Blocked: '{name}' is a Session 0 system service.");
            }

            // Fail-closed BSOD protection: abort if critical flag is set OR cannot be queried
            if (IsCriticalOrUnverifiable(handle))
            {
                return (false, $"Blocked: '{name}' is marked critical by Windows (BSOD protection).");
            }

            if (!string.IsNullOrEmpty(expectedName))
            {
                string cleanExpected = expectedName.Trim();
                if (cleanExpected.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    cleanExpected = cleanExpected[..^4];
                }
                if (!name.Equals(cleanExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"Process PID {pid} changed identity — refresh the list first.");
                }
            }

            return TerminateProcess(handle, 1)
                ? (true, $"Ended '{name}' (PID {pid}).")
                : (false, $"Could not end '{name}' (Win32 error {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not end process: {ex.Message}");
        }
        finally
        {
            if (handle != IntPtr.Zero) _ = CloseHandle(handle);
        }
    }

    private static bool IsCriticalOrUnverifiable(IntPtr handle)
    {
        try
        {
            // Prefer IsProcessCritical (Win8.1+), falling back to NtQueryInformationProcess(ProcessBreakOnTermination)
            if (IsProcessCritical(handle, out bool isCritical))
            {
                return isCritical;
            }
            int status = NtQueryInformationProcess(handle, ProcessBreakOnTermination, out uint breakOnTermination, sizeof(uint), out _);
            return status != 0 || breakOnTermination != 0;
        }
        catch
        {
            return true; // Fail closed — never risk BSOD
        }
    }

    private static string? QueryProcessImagePath(IntPtr handle)
    {
        var sb = new System.Text.StringBuilder(512);
        int cap = sb.Capacity;
        return QueryFullProcessImageName(handle, 0, sb, ref cap) ? sb.ToString() : null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        out uint processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessCritical(IntPtr hProcess, [MarshalAs(UnmanagedType.Bool)] out bool critical);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, System.Text.StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
