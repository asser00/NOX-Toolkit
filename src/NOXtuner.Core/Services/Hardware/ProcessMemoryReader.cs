using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.Hardware;

/// <summary>
/// Ultra-lightweight Win32 memory reader (sub-0.1 ms, zero Process object allocations).
/// Uses GlobalMemoryStatusEx for system RAM and K32GetProcessMemoryInfo for per-process working set.
/// </summary>
public static class ProcessMemoryReader
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
    private const double BytesPerMb = 1024.0 * 1024.0;

    public static (double UsedGb, double TotalGb) ReadSystemRam()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
            {
                return (0, 0);
            }

            double totalGb = status.TotalPhys / BytesPerGb;
            double availGb = status.AvailPhys / BytesPerGb;
            double usedGb = Math.Max(0.0, totalGb - availGb);
            return (usedGb, totalGb);
        }
        catch
        {
            return (0, 0);
        }
    }

    public static double ReadProcessWorkingSetMb(int processId)
    {
        if (processId <= 0)
        {
            return 0;
        }

        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, (uint)processId);
            if (handle == IntPtr.Zero)
            {
                return 0;
            }

            return TryReadProcessWorkingSetMb(handle, out double mb) ? mb : 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                _ = CloseHandle(handle);
            }
        }
    }

    internal static bool TryReadProcessWorkingSetMb(IntPtr handle, out double workingSetMb)
    {
        workingSetMb = 0;
        if (handle == IntPtr.Zero) return false;
        var counters = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
        if (!K32GetProcessMemoryInfo(handle, out counters, counters.Cb))
        {
            return false;
        }

        workingSetMb = counters.WorkingSetSize.ToUInt64() / BytesPerMb;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr hProcess, out ProcessMemoryCounters counters, uint cb);
}
