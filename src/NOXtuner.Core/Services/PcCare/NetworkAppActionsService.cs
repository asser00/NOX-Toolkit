using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NOXtuner.Core.Services.SystemControl;

namespace NOXtuner.Core.Services.PcCare;

/// <summary>
/// Safe, reversible per-app actions for the Network tab:
/// Throttle (BelowNormal + EcoQoS), Suspend/Freeze &amp; Resume (BSOD-protected + PID-reuse safe),
/// and 1-Click reversible Windows Firewall Block/Unblock rules.
/// </summary>
public sealed class NetworkAppActionsService : IDisposable
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessSuspendResume = 0x0800;
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const int ProcessBreakOnTermination = 29;
    private const uint BelowNormalPriorityClass = 0x00004000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _blocksFilePath;
    private readonly object _lock = new();
    private readonly Dictionary<int, long> _suspendedPids = []; // Pid -> CreationFileTime
    private readonly HashSet<string> _blockedExePaths = new(StringComparer.OrdinalIgnoreCase);

    public NetworkAppActionsService(string configDirectory)
    {
        _blocksFilePath = Path.Combine(configDirectory, "firewall_blocks.json");
        LoadFirewallBlocks();
    }

    public bool IsAnyPidSuspended(IEnumerable<int> pids)
    {
        lock (_lock)
        {
            foreach (int pid in pids)
            {
                if (_suspendedPids.ContainsKey(pid)) return true;
            }
            return false;
        }
    }

    public bool IsFirewallBlocked(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        lock (_lock) return _blockedExePaths.Contains(exePath.Trim());
    }

    public (bool Success, string Message) ThrottleApp(IEnumerable<int> pids, string appName)
    {
        int count = 0;
        foreach (int pid in pids.Distinct())
        {
            if (!IsSafeUserTargetPid(pid, appName, out IntPtr handle, out _)) continue;
            try
            {
                _ = SetPriorityClass(handle, BelowNormalPriorityClass);
                var state = new ProcessPowerThrottlingState
                {
                    Version = 1,
                    ControlMask = ProcessPowerThrottlingExecutionSpeed,
                    StateMask = ProcessPowerThrottlingExecutionSpeed
                };
                _ = SetProcessInformation(handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
                count++;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return count > 0
            ? (true, $"Throttled {appName} ({count} process(es) -> BelowNormal + Eco Mode).")
            : (false, $"Cannot throttle {appName} (protected OS/system process or already exited).");
    }

    public (bool Success, string Message) SuspendApp(IEnumerable<int> pids, string appName)
    {
        int suspended = 0;
        foreach (int pid in pids.Distinct())
        {
            if (!TryOpenSafeSuspendHandle(pid, appName, out IntPtr handle, out long createFt)) continue;
            try
            {
                lock (_lock)
                {
                    if (_suspendedPids.TryGetValue(pid, out long existingFt) && existingFt == createFt)
                    {
                        continue; // Already suspended by NOX Toolkit
                    }
                }

                if (NtSuspendProcess(handle) == 0)
                {
                    lock (_lock) _suspendedPids[pid] = createFt;
                    suspended++;
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return suspended > 0
            ? (true, $"Frozen {appName} ({suspended} process(es) paused). Click Freeze/Resume again to unfreeze.")
            : (false, $"Refused to freeze {appName} (protected OS/critical/anti-cheat process or exited).");
    }

    public (bool Success, string Message) ResumeApp(IEnumerable<int> pids, string appName)
    {
        int resumed = 0;
        foreach (int pid in pids.Distinct())
        {
            long expectedFt;
            lock (_lock)
            {
                if (!_suspendedPids.TryGetValue(pid, out expectedFt)) continue;
            }

            if (TryResumeVerifiedPid(pid, expectedFt))
            {
                resumed++;
            }
            lock (_lock) _suspendedPids.Remove(pid);
        }

        return resumed > 0
            ? (true, $"Resumed {appName} ({resumed} process(es) unfrozen).")
            : (false, $"{appName} is not currently frozen by NOX Toolkit.");
    }

    public int ResumeAllSuspended()
    {
        List<KeyValuePair<int, long>> snapshot;
        lock (_lock)
        {
            snapshot = _suspendedPids.ToList();
            _suspendedPids.Clear();
        }

        int resumed = 0;
        foreach (var kv in snapshot)
        {
            if (TryResumeVerifiedPid(kv.Key, kv.Value))
            {
                resumed++;
            }
        }
        return resumed;
    }

    public (bool Success, string Message) ToggleFirewallBlock(string? exePath, string appName)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, $"No executable path available for {appName} (cannot create firewall rule).");
        }

        string trimmed = exePath.Trim();
        if (trimmed.Contains('"') || trimmed.Contains('\r') || trimmed.Contains('\n'))
        {
            return (false, "Invalid executable path.");
        }

        string normName = GameBoosterService.NormalizeProcessName(Path.GetFileNameWithoutExtension(trimmed));
        if (GameBoosterService.IsProtectedBackgroundProcess(normName) ||
            trimmed.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Blocked: refusing to firewall-block protected Windows/system binary '{appName}'.");
        }

        bool currentlyBlocked = IsFirewallBlocked(trimmed);
        return currentlyBlocked
            ? UnblockFirewallApp(trimmed, appName)
            : BlockFirewallApp(trimmed, appName);
    }

    public (bool Success, string Message) BlockFirewallApp(string exePath, string appName)
    {
        if (!File.Exists(exePath))
        {
            return (false, $"Executable not found on disk: {exePath}");
        }

        var (outRule, inRule) = BuildFirewallRuleNames(exePath);
        bool okOut = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={outRule}", "dir=out", "action=block", $"program={exePath}", "enable=yes"]);
        bool okIn = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={inRule}", "dir=in", "action=block", $"program={exePath}", "enable=yes"]);

        if (okOut && okIn)
        {
            lock (_lock)
            {
                _blockedExePaths.Add(exePath);
                SaveFirewallBlocksLocked();
            }
            return (true, $"Blocked internet access for {appName} (Windows Firewall rule active — reversible).");
        }

        // Roll back partial rule
        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);
        return (false, $"Failed to add Windows Firewall block for {appName} (Administrator & Firewall service required).");
    }

    public (bool Success, string Message) UnblockFirewallApp(string exePath, string appName)
    {
        var (outRule, inRule) = BuildFirewallRuleNames(exePath);
        bool okOut = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
        bool okIn = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);

        lock (_lock)
        {
            _blockedExePaths.Remove(exePath);
            SaveFirewallBlocksLocked();
        }

        return (okOut || okIn)
            ? (true, $"Restored internet access for {appName} (removed NOX Firewall rules).")
            : (true, $"Cleared firewall block state for {appName}.");
    }

    internal static (string OutRule, string InRule) BuildFirewallRuleNames(string exePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(exePath.Trim().ToLowerInvariant()));
        string tag = Convert.ToHexString(hash)[..12];
        return ($"NOXToolkit_Block_Out_{tag}", $"NOXToolkit_Block_In_{tag}");
    }

    private static bool RunNetsh(string[] args)
    {
        try
        {
            string netshExe = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            var psi = new ProcessStartInfo
            {
                FileName = File.Exists(netshExe) ? netshExe : "netsh.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            bool exited = proc.WaitForExit(10_000);
            if (!exited)
            {
                try { proc.Kill(true); } catch { }
                try { Task.WaitAll([outTask, errTask], 500); } catch { }
                return false;
            }
            try { Task.WaitAll([outTask, errTask], 500); } catch { }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryOpenSafeSuspendHandle(int pid, string appName, out IntPtr handle, out long creationFileTime)
    {
        handle = IntPtr.Zero;
        creationFileTime = 0;

        if (pid <= 4 || pid == Environment.ProcessId) return false;
        string norm = GameBoosterService.NormalizeProcessName(appName);
        if (GameBoosterService.IsProtectedBackgroundProcess(norm)) return false;

        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.SessionId == 0) return false; // Never suspend Session 0 Windows services/system daemons
        }
        catch
        {
            return false;
        }

        IntPtr h = OpenProcess(ProcessSuspendResume | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;

        try
        {
            if (!GetProcessTimes(h, out long createFt, out _, out _, out _))
            {
                CloseHandle(h);
                return false;
            }

            // Fail-closed BSOD guard: refuse to suspend critical processes
            if (IsCriticalProcessFailClosed(h))
            {
                CloseHandle(h);
                return false;
            }

            var sb = new StringBuilder(512);
            int len = sb.Capacity;
            if (QueryFullProcessImageName(h, 0, sb, ref len) && len > 0)
            {
                string actualName = GameBoosterService.NormalizeProcessName(Path.GetFileNameWithoutExtension(sb.ToString(0, len)));
                if (GameBoosterService.IsProtectedBackgroundProcess(actualName))
                {
                    CloseHandle(h);
                    return false;
                }
            }

            handle = h;
            creationFileTime = createFt;
            return true;
        }
        catch
        {
            CloseHandle(h);
            return false;
        }
    }

    private static bool IsSafeUserTargetPid(int pid, string appName, out IntPtr handle, out long creationFileTime)
    {
        handle = IntPtr.Zero;
        creationFileTime = 0;

        if (pid <= 4 || pid == Environment.ProcessId) return false;
        string norm = GameBoosterService.NormalizeProcessName(appName);
        if (GameBoosterService.IsProtectedBackgroundProcess(norm)) return false;

        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.SessionId == 0) return false;
        }
        catch
        {
            return false;
        }

        IntPtr h = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;

        if (!GetProcessTimes(h, out long createFt, out _, out _, out _) || IsCriticalProcessFailClosed(h))
        {
            CloseHandle(h);
            return false;
        }

        handle = h;
        creationFileTime = createFt;
        return true;
    }

    internal static bool TryResumeVerifiedPid(int pid, long expectedCreationFileTime)
    {
        if (pid <= 4) return false;
        IntPtr h = OpenProcess(ProcessSuspendResume | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (expectedCreationFileTime > 0 &&
                (!GetProcessTimes(h, out long currentFt, out _, out _, out _) || currentFt != expectedCreationFileTime))
            {
                return false; // PID was reused by a different process
            }
            return NtResumeProcess(h) == 0;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static bool IsCriticalProcessFailClosed(IntPtr handle)
    {
        try
        {
            if (IsProcessCritical(handle, out bool isCrit))
            {
                return isCrit;
            }
            int breakOnTerm = 0;
            if (NtQueryInformationProcessInt(handle, ProcessBreakOnTermination, ref breakOnTerm, sizeof(int), out _) == 0)
            {
                return breakOnTerm != 0;
            }
            return true; // Fail closed if critical status cannot be verified
        }
        catch
        {
            return true;
        }
    }

    private void LoadFirewallBlocks()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_blocksFilePath)) return;
                string json = File.ReadAllText(_blocksFilePath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<string>>(json, JsonOptions);
                if (list != null)
                {
                    foreach (var p in list.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        _blockedExePaths.Add(p.Trim());
                    }
                }
            }
            catch { }
        }
    }

    private void SaveFirewallBlocksLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_blocksFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_blockedExePaths.ToList(), JsonOptions);
            File.WriteAllText(_blocksFilePath, json, Encoding.UTF8);
        }
        catch { }
    }

    public void Dispose()
    {
        _ = ResumeAllSuspended();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState processInformation, int processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessCritical(IntPtr hProcess, out bool critical);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("ntdll.dll", EntryPoint = "NtQueryInformationProcess")]
    private static extern int NtQueryInformationProcessInt(IntPtr processHandle, int processInformationClass, ref int processInformation, int processInformationLength, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);
}
