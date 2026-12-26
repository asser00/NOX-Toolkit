using System.Diagnostics;
using System.Runtime.InteropServices;
using NOXtuner.Core.Services.Hardware;

namespace NOXtuner.Core.Services.PcCare;

public sealed record ProcessRamInfo(int Pid, string Name, double WorkingSetMb);

/// <summary>
/// RAM Care helper: lists top RAM-consuming processes, measures real before/after trim deltas,
/// reports NOX Toolkit's own footprint, and safely terminates user processes.
/// </summary>
public static class RamCareService
{
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessBreakOnTermination = 29;

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "svchost", "dwm", "winlogon", "fontdrvhost", "MsMpEng",
        "SecurityHealthService", "audiodg", "spoolsv", "explorer"
    };

    public static double GetSelfWorkingSetMb() =>
        ProcessMemoryReader.ReadProcessWorkingSetMb(Environment.ProcessId);

    public static IReadOnlyList<ProcessRamInfo> GetTopProcesses(int count = 15)
    {
        var list = new List<ProcessRamInfo>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4) continue;
                double mb = proc.WorkingSet64 / BytesPerMb;
                if (mb > 1.0)
                {
                    list.Add(new ProcessRamInfo(proc.Id, proc.ProcessName, mb));
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return list.OrderByDescending(p => p.WorkingSetMb).Take(Math.Max(1, count)).ToList();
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

        try
        {
            using var proc = Process.GetProcessById(pid);
            string name = proc.ProcessName;
            if (CriticalProcessNames.Contains(name))
            {
                return (false, $"Blocked: '{name}' is a critical Windows process.");
            }

            if (proc.SessionId == 0)
            {
                return (false, $"Blocked: '{name}' is a Session 0 system service.");
            }

            if (IsCriticalBreakOnTermination(pid))
            {
                return (false, $"Blocked: '{name}' is marked critical by Windows (BSOD protection).");
            }

            if (!string.IsNullOrEmpty(expectedName) && !name.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Process PID {pid} changed identity — refresh the list first.");
            }

            proc.Kill(entireProcessTree: false);
            return (true, $"Ended '{name}' (PID {pid}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not end process: {ex.Message}");
        }
    }

    private static bool IsCriticalBreakOnTermination(int pid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle == IntPtr.Zero) return false;
            int status = NtQueryInformationProcess(handle, ProcessBreakOnTermination, out int breakOnTermination, sizeof(int), out _);
            return status == 0 && breakOnTermination != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero) _ = CloseHandle(handle);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        out int processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
