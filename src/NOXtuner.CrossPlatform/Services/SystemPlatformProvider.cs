using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using NOXtuner.CrossPlatform.Models;

namespace NOXtuner.CrossPlatform.Services;

/// <summary>
/// Unified cross-platform system telemetry, network byte counter, and safe process controller
/// with native backends for Windows, Linux (/proc, /sys, nvidia-smi), and macOS (sysctl, vm_stat, netstat).
/// </summary>
public sealed class SystemPlatformProvider
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;
    private const double BytesPerMb = 1024.0 * 1024.0;

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows critical
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "winlogon", "dwm", "audiodg", "svchost", "explorer",
        "MsMpEng", "SecurityHealthService", "NOXToolkit", "NOXtuner.Desktop",
        // Linux critical
        "systemd", "init", "kthreadd", "dbus-daemon", "NetworkManager", "Xorg", "wayland", "pipewire",
        // macOS critical
        "kernel_task", "launchd", "WindowServer", "loginwindow", "Finder", "Dock", "coreaudiod"
    };

    private string? _cachedCpuName;
    private ulong _prevLinuxIdle;
    private ulong _prevLinuxTotal;
    private ulong _prevWinIdle;
    private ulong _prevWinKernel;
    private ulong _prevWinUser;
    private DateTime _lastGpuQueryUtc = DateTime.MinValue;
    private (string Name, double? TempC, double? UtilPct, double? VramUsedMb, double? VramTotalMb) _cachedGpu =
        ("Not Detected", null, null, null, null);

    public static string GetDefaultConfigDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NOXtuner");
        }
        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "NOXToolkit");
        }
        string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ??
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(xdg, "nox-toolkit");
    }

    public static string GetOsDisplayName()
    {
        if (OperatingSystem.IsWindows()) return $"Windows ({RuntimeInformation.OSArchitecture})";
        if (OperatingSystem.IsMacOS()) return $"macOS ({RuntimeInformation.OSArchitecture})";
        if (OperatingSystem.IsLinux()) return $"Linux ({RuntimeInformation.OSArchitecture})";
        return RuntimeInformation.OSDescription;
    }

    public CrossPlatformTelemetry SampleTelemetry()
    {
        string cpuName = _cachedCpuName ??= ReadCpuBrandName();
        double cpuPct = ReadCpuUsagePercent();
        double? cpuTemp = ReadCpuTemperatureCelsius();
        var (usedRamGb, totalRamGb, ramPct, usedSwapGb, totalSwapGb) = ReadMemoryAndSwap();

        if ((DateTime.UtcNow - _lastGpuQueryUtc).TotalSeconds >= 2.0)
        {
            _lastGpuQueryUtc = DateTime.UtcNow;
            _cachedGpu = QueryGpuInfo();
        }

        int activeConns = GetActiveTcpConnectionCount();

        return new CrossPlatformTelemetry(
            OsPlatformName: GetOsDisplayName(),
            CpuName: cpuName,
            LogicalCores: Environment.ProcessorCount,
            CpuUsagePercent: cpuPct,
            CpuTempCelsius: cpuTemp,
            UsedRamGb: usedRamGb,
            TotalRamGb: totalRamGb,
            RamUsagePercent: ramPct,
            UsedSwapGb: usedSwapGb,
            TotalSwapGb: totalSwapGb,
            GpuName: _cachedGpu.Name,
            GpuTempCelsius: _cachedGpu.TempC,
            GpuUsagePercent: _cachedGpu.UtilPct,
            GpuVramUsedMb: _cachedGpu.VramUsedMb,
            GpuVramTotalMb: _cachedGpu.VramTotalMb,
            ActiveTcpConnections: activeConns);
    }

    public bool TryReadTotalNetworkBytes(out long rxBytes, out long txBytes)
    {
        rxBytes = 0;
        txBytes = 0;

        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists("/proc/net/dev"))
                {
                    (rxBytes, txBytes) = ParseLinuxProcNetDev(File.ReadAllText("/proc/net/dev"));
                    return true;
                }
            }
            catch { }
        }
        else if (OperatingSystem.IsMacOS())
        {
            string netstatOut = RunQuickCommand("/usr/sbin/netstat", "-ib", 1200);
            if (!string.IsNullOrWhiteSpace(netstatOut))
            {
                (rxBytes, txBytes) = ParseMacNetstatIb(netstatOut);
                return rxBytes > 0 || txBytes > 0;
            }
        }

        // Universal .NET NetworkInterface fallback (Windows / macOS / Linux)
        try
        {
            long sumRx = 0;
            long sumTx = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = ni.GetIPStatistics();
                sumRx += Math.Max(0, stats.BytesReceived);
                sumTx += Math.Max(0, stats.BytesSent);
            }
            rxBytes = sumRx;
            txBytes = sumTx;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static int GetActiveTcpConnectionCount()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Count(c => c.State == TcpState.Established);
        }
        catch
        {
            return 0;
        }
    }

    public static IReadOnlyList<CrossPlatformProcessItem> GetTopProcesses(int count = 25, bool sortBySwap = false)
    {
        var list = new List<CrossPlatformProcessItem>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4) continue;
                double wsMb = Math.Max(0, p.WorkingSet64 / BytesPerMb);
                double privMb = Math.Max(0, p.PrivateMemorySize64 / BytesPerMb);
                double swapMb = Math.Max(0, privMb - wsMb);
                if (wsMb < 1.0 && swapMb < 1.0) continue;

                string path = string.Empty;
                try { path = p.MainModule?.FileName ?? string.Empty; } catch { }
                list.Add(new CrossPlatformProcessItem(p.Id, p.ProcessName, wsMb, privMb, swapMb, path));
            }
            catch { }
            finally { p.Dispose(); }
        }

        var ordered = sortBySwap
            ? list.OrderByDescending(x => x.EstimatedSwapMb).ThenByDescending(x => x.WorkingSetMb)
            : list.OrderByDescending(x => x.WorkingSetMb);

        return ordered.Take(Math.Clamp(count, 1, 100)).ToList();
    }

    public static bool IsProtectedProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return true;
        string clean = processName.Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        return string.IsNullOrEmpty(clean) || ProtectedProcessNames.Contains(clean);
    }

    public static (bool Success, string Message) SafeEndProcess(int pid, string? expectedName = null)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return (false, "Cannot terminate core system or NOX Toolkit process.");
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return (false, $"PID {pid} has already exited.");
            string name = proc.ProcessName;
            if (IsProtectedProcessName(name))
            {
                return (false, $"Protected: refusing to terminate system process '{name}'.");
            }
            if (!string.IsNullOrWhiteSpace(expectedName) &&
                !name.Equals(expectedName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"PID {pid} identity changed — refresh first.");
            }

            proc.Kill(entireProcessTree: false);
            return (true, $"Terminated '{name}' (PID {pid}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not terminate PID {pid}: {ex.Message}");
        }
    }

    // ==================== PURE CROSS-PLATFORM PARSERS (UNIT-TESTABLE) ====================

    public static (ulong TotalRamBytes, ulong AvailRamBytes, ulong TotalSwapBytes, ulong UsedSwapBytes) ParseLinuxMemInfo(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return (0, 0, 0, 0);
        ulong memTotalKb = 0, memAvailKb = 0, memFreeKb = 0, swapTotalKb = 0, swapFreeKb = 0;

        foreach (string line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(':', 2);
            if (parts.Length != 2) continue;
            string key = parts[0].Trim();
            string valToken = parts[1].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "0";
            if (!ulong.TryParse(valToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong kb)) continue;

            switch (key)
            {
                case "MemTotal": memTotalKb = kb; break;
                case "MemAvailable": memAvailKb = kb; break;
                case "MemFree": memFreeKb = kb; break;
                case "SwapTotal": swapTotalKb = kb; break;
                case "SwapFree": swapFreeKb = kb; break;
            }
        }

        ulong availKb = memAvailKb > 0 ? memAvailKb : memFreeKb;
        ulong swapUsedKb = swapTotalKb > swapFreeKb ? swapTotalKb - swapFreeKb : 0;
        return (memTotalKb * 1024UL, availKb * 1024UL, swapTotalKb * 1024UL, swapUsedKb * 1024UL);
    }

    public static (long RxBytes, long TxBytes) ParseLinuxProcNetDev(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return (0, 0);
        long rx = 0, tx = 0;

        foreach (string rawLine in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = rawLine.IndexOf(':');
            if (colon <= 0) continue;
            string iface = rawLine[..colon].Trim();
            if (iface.Equals("lo", StringComparison.OrdinalIgnoreCase)) continue;

            var cols = rawLine[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 10) continue;
            if (long.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long r)) rx += Math.Max(0, r);
            if (long.TryParse(cols[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out long t)) tx += Math.Max(0, t);
        }

        return (rx, tx);
    }

    public static (ulong IdleTicks, ulong TotalTicks) ParseLinuxProcStatCpu(string firstCpuLine)
    {
        if (string.IsNullOrWhiteSpace(firstCpuLine)) return (0, 0);
        var tokens = firstCpuLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 5 || !tokens[0].Equals("cpu", StringComparison.Ordinal)) return (0, 0);

        ulong total = 0;
        ulong idle = 0;
        for (int i = 1; i < tokens.Length; i++)
        {
            if (!ulong.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v)) continue;
            total += v;
            if (i is 4 or 5) idle += v; // idle + iowait
        }
        return (idle, total);
    }

    public static (ulong UsedRamBytes, ulong AvailRamBytes) ParseMacVmStat(string content, ulong totalPhysBytes)
    {
        if (string.IsNullOrWhiteSpace(content) || totalPhysBytes == 0) return (0, 0);

        ulong pageSize = 16384UL; // Apple Silicon default; overridden by header line if present
        ulong freePages = 0, inactivePages = 0, speculativePages = 0;

        foreach (string line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Contains("page size of", StringComparison.OrdinalIgnoreCase))
            {
                var digits = new string(line.Where(char.IsDigit).ToArray());
                if (ulong.TryParse(digits, out ulong ps) && ps >= 4096) pageSize = ps;
                continue;
            }

            var parts = line.Split(':', 2);
            if (parts.Length != 2) continue;
            string key = parts[0].Trim();
            string numStr = parts[1].Trim().TrimEnd('.');
            if (!ulong.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong pages)) continue;

            if (key.Equals("Pages free", StringComparison.OrdinalIgnoreCase)) freePages = pages;
            else if (key.Equals("Pages inactive", StringComparison.OrdinalIgnoreCase)) inactivePages = pages;
            else if (key.Equals("Pages speculative", StringComparison.OrdinalIgnoreCase)) speculativePages = pages;
        }

        ulong availBytes = Math.Min(totalPhysBytes, (freePages + inactivePages + speculativePages) * pageSize);
        ulong usedBytes = totalPhysBytes > availBytes ? totalPhysBytes - availBytes : 0;
        return (usedBytes, availBytes);
    }

    public static (long RxBytes, long TxBytes) ParseMacNetstatIb(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return (0, 0);
        long rx = 0, tx = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Name", StringComparison.OrdinalIgnoreCase)) continue;
            var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 10) continue;
            string iface = cols[0];
            if (iface.StartsWith("lo", StringComparison.OrdinalIgnoreCase)) continue;
            if (!cols[2].StartsWith("<Link#", StringComparison.OrdinalIgnoreCase)) continue; // Link-layer row only (prevents IPv4/IPv6 double-count!)
            if (!seen.Add(iface)) continue;

            // Link row layout: Name Mtu Network Address Ipkts Ierrs Ibytes Opkts Oerrs Obytes Coll
            if (long.TryParse(cols[^5], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ib) &&
                long.TryParse(cols[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ob))
            {
                rx += Math.Max(0, ib);
                tx += Math.Max(0, ob);
            }
        }

        return (rx, tx);
    }

    public static (string Name, double? TempC, double? UtilPct, double? VramUsedMb, double? VramTotalMb) ParseNvidiaSmiCsv(string csvLine)
    {
        if (string.IsNullOrWhiteSpace(csvLine)) return ("Not Detected", null, null, null, null);
        var cols = csvLine.Split(',', StringSplitOptions.TrimEntries);
        if (cols.Length < 5) return ("Not Detected", null, null, null, null);

        string name = string.IsNullOrWhiteSpace(cols[0]) ? "NVIDIA GPU" : cols[0];
        double? temp = double.TryParse(cols[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double t) ? t : null;
        double? util = double.TryParse(cols[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double u) ? u : null;
        double? used = double.TryParse(cols[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double m1) ? m1 : null;
        double? total = double.TryParse(cols[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double m2) ? m2 : null;
        return (name, temp, util, used, total);
    }

    // ==================== PRIVATE OS READERS ====================

    private string ReadCpuBrandName()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase))
                    {
                        var p = line.Split(':', 2);
                        if (p.Length == 2 && !string.IsNullOrWhiteSpace(p[1])) return p[1].Trim();
                    }
                }
            }
            catch { }
        }
        else if (OperatingSystem.IsMacOS())
        {
            string brand = RunQuickCommand("/usr/sbin/sysctl", "-n machdep.cpu.brand_string", 800);
            if (!string.IsNullOrWhiteSpace(brand)) return brand.Trim();
        }
        return $"{RuntimeInformation.ProcessArchitecture} CPU ({Environment.ProcessorCount} threads)";
    }

    private double ReadCpuUsagePercent()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                string? first = File.ReadLines("/proc/stat").FirstOrDefault();
                if (first != null)
                {
                    var (idle, total) = ParseLinuxProcStatCpu(first);
                    if (_prevLinuxTotal > 0 && total > _prevLinuxTotal)
                    {
                        double dIdle = idle - _prevLinuxIdle;
                        double dTotal = total - _prevLinuxTotal;
                        _prevLinuxIdle = idle;
                        _prevLinuxTotal = total;
                        return Math.Clamp((1.0 - dIdle / dTotal) * 100.0, 0.0, 100.0);
                    }
                    _prevLinuxIdle = idle;
                    _prevLinuxTotal = total;
                }
            }
            catch { }
        }
        else if (OperatingSystem.IsWindows())
        {
            if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
            {
                if (_prevWinKernel + _prevWinUser > 0)
                {
                    ulong dIdle = idle - _prevWinIdle;
                    ulong dTotal = (kernel - _prevWinKernel) + (user - _prevWinUser);
                    _prevWinIdle = idle;
                    _prevWinKernel = kernel;
                    _prevWinUser = user;
                    if (dTotal > 0)
                    {
                        return Math.Clamp((1.0 - (double)dIdle / dTotal) * 100.0, 0.0, 100.0);
                    }
                }
                _prevWinIdle = idle;
                _prevWinKernel = kernel;
                _prevWinUser = user;
            }
        }
        return 0.0;
    }

    private static double? ReadCpuTemperatureCelsius()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (string zone in Directory.GetDirectories("/sys/class/thermal", "thermal_zone*"))
                {
                    string tempFile = Path.Combine(zone, "temp");
                    if (!File.Exists(tempFile)) continue;
                    string raw = File.ReadAllText(tempFile).Trim();
                    if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double milliC) && milliC > 1000 && milliC < 125000)
                    {
                        return milliC / 1000.0;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static (double UsedRamGb, double TotalRamGb, double RamPct, double UsedSwapGb, double TotalSwapGb) ReadMemoryAndSwap()
    {
        if (OperatingSystem.IsWindows())
        {
            var st = new MemoryStatusEx { DwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref st) && st.UllTotalPhys > 0)
            {
                ulong used = st.UllTotalPhys > st.UllAvailPhys ? st.UllTotalPhys - st.UllAvailPhys : 0;
                ulong swapTotal = st.UllTotalPageFile > st.UllTotalPhys ? st.UllTotalPageFile - st.UllTotalPhys : 0;
                ulong commitUsed = st.UllTotalPageFile > st.UllAvailPageFile ? st.UllTotalPageFile - st.UllAvailPageFile : 0;
                ulong swapUsedEst = commitUsed > used ? commitUsed - used : 0;
                return (used / BytesPerGb, st.UllTotalPhys / BytesPerGb, (double)used / st.UllTotalPhys * 100.0, swapUsedEst / BytesPerGb, swapTotal / BytesPerGb);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                var (tot, avail, swTot, swUsed) = ParseLinuxMemInfo(File.ReadAllText("/proc/meminfo"));
                if (tot > 0)
                {
                    ulong used = tot > avail ? tot - avail : 0;
                    return (used / BytesPerGb, tot / BytesPerGb, (double)used / tot * 100.0, swUsed / BytesPerGb, swTot / BytesPerGb);
                }
            }
            catch { }
        }
        else if (OperatingSystem.IsMacOS())
        {
            string memStr = RunQuickCommand("/usr/sbin/sysctl", "-n hw.memsize", 800);
            if (ulong.TryParse(memStr.Trim(), out ulong tot) && tot > 0)
            {
                string vmOut = RunQuickCommand("/usr/bin/vm_stat", "", 800);
                var (used, _) = ParseMacVmStat(vmOut, tot);
                return (used / BytesPerGb, tot / BytesPerGb, (double)used / tot * 100.0, 0, 0);
            }
        }

        var gcInfo = GC.GetGCMemoryInfo();
        double fallbackTot = gcInfo.TotalAvailableMemoryBytes / BytesPerGb;
        return (0, fallbackTot, 0, 0, 0);
    }

    private static (string Name, double? TempC, double? UtilPct, double? VramUsedMb, double? VramTotalMb) QueryGpuInfo()
    {
        string smiOut = RunQuickCommand("nvidia-smi", "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits", 1200);
        if (!string.IsNullOrWhiteSpace(smiOut))
        {
            string firstLine = smiOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            return ParseNvidiaSmiCsv(firstLine);
        }

        if (OperatingSystem.IsMacOS())
        {
            return ("Apple / Integrated GPU", null, null, null, null);
        }
        return ("System GPU", null, null, null, null);
    }

    private static string RunQuickCommand(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return string.Empty;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(); } catch { }
                return string.Empty;
            }
            outTask.Wait(250);
            return outTask.Result?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong UllTotalPhys;
        public ulong UllAvailPhys;
        public ulong UllTotalPageFile;
        public ulong UllAvailPageFile;
        public ulong UllTotalVirtual;
        public ulong UllAvailVirtual;
        public ulong UllAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);
}
