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

    private const int AfInet = 2;
    private const int TcpTableOwnerPidAll = 5;
    private const uint MibTcpStateDeleteTcb = 12;

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceStopped = 0x00000001;

    private static readonly HashSet<string> HardProtectedFirewallProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "lsaiso", "winlogon", "svchost", "NOXToolkit", "NOXtuner.App"
    };

    private static readonly HashSet<string> HardProtectedServicesForStopOrBlock = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "WdNisSvc", "SecurityHealthService", "mpssvc", "BFE",
        "Audiosrv", "AudioEndpointBuilder", "MMCSS",
        "Dhcp", "Dnscache", "NlaSvc", "WlanSvc", "Netman", "nsi", "LanmanWorkstation",
        "RpcSs", "DcomLaunch", "EventLog", "PlugPlay", "Power", "LSM", "SamSs", "BrokerInfrastructure",
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "vgc", "vgk"
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _blocksFilePath;
    private readonly object _lock = new();
    private readonly Dictionary<int, long> _suspendedPids = []; // Pid -> CreationFileTime
    private readonly HashSet<string> _blockedTargets = new(StringComparer.OrdinalIgnoreCase); // exePath, "svc:<name>", or "ip:<addr>"

    public NetworkAppActionsService(string configDirectory)
    {
        _blocksFilePath = Path.Combine(configDirectory, "firewall_blocks.json");
        LoadFirewallBlocks();
    }

    public static string ExtractPrimaryServiceShortName(string? hostedServiceName)
    {
        if (string.IsNullOrWhiteSpace(hostedServiceName)) return string.Empty;
        string raw = hostedServiceName.Trim();
        // Format from ProcessOriginResolver: "Delivery Optimization (DoSvc)" or "DHCP Client (Dhcp) (+3 services)" or "DoSvc"
        int commaIdx = raw.IndexOf(',');
        if (commaIdx > 0) raw = raw[..commaIdx].Trim();
        int plusIdx = raw.IndexOf(" (+", StringComparison.Ordinal);
        if (plusIdx > 0) raw = raw[..plusIdx].Trim();

        int openParen = raw.LastIndexOf('(');
        int closeParen = raw.LastIndexOf(')');
        if (openParen >= 0 && closeParen > openParen)
        {
            string inside = raw[(openParen + 1)..closeParen].Trim();
            if (!string.IsNullOrWhiteSpace(inside) && inside.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return inside;
            }
        }

        return raw.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.') ? raw : string.Empty;
    }

    public static bool IsServiceProtectedFromStopOrBlock(string? shortServiceName)
    {
        if (string.IsNullOrWhiteSpace(shortServiceName)) return true;
        return HardProtectedServicesForStopOrBlock.Contains(shortServiceName.Trim());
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
        lock (_lock) return _blockedTargets.Contains(exePath.Trim());
    }

    public bool IsServiceFirewallBlocked(string? hostedServiceName)
    {
        string svc = ExtractPrimaryServiceShortName(hostedServiceName);
        if (string.IsNullOrEmpty(svc)) return false;
        lock (_lock) return _blockedTargets.Contains($"svc:{svc}");
    }

    public bool IsRowFirewallBlocked(string? exePath, string? hostedServiceName) =>
        IsServiceFirewallBlocked(hostedServiceName) || IsFirewallBlocked(exePath);

    public bool IsIpFirewallBlocked(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return false;
        lock (_lock) return _blockedTargets.Contains($"ip:{ipAddress.Trim()}");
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

    public (bool Success, string Message) ToggleFirewallBlock(string? exePath, string appName) =>
        ToggleFirewallBlockForRow(exePath, hostedServiceName: null, appName, activePids: null);

    /// <summary>
    /// Forcibly terminates all active IPv4 TCP connections belonging to the specified PID(s)
    /// via Win32 iphlpapi.dll SetTcpEntry(MIB_TCP_STATE_DELETE_TCB), immediately dropping live
    /// downloads/streams even for services or processes that cannot be killed.
    /// </summary>
    public static (bool Success, int KilledCount, string Message) ForceDisconnectNetworkConnections(
        IEnumerable<int>? pids,
        string appName)
    {
        var pidSet = new HashSet<int>((pids ?? []).Where(p => p > 4 && p != Environment.ProcessId));
        if (pidSet.Count == 0)
        {
            return (false, 0, $"No active PIDs running for {appName}.");
        }

        int killed = 0;
        int matched = 0;
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        if (size <= 0)
        {
            return (false, 0, $"No active TCPv4 connections found for {appName}.");
        }

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll, 0) != 0)
            {
                return (false, 0, $"Failed to read TCP table for {appName}.");
            }

            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (!pidSet.Contains((int)row.OwningPid)) continue;
                if (row.State is not (3 or 4 or 5 or 6 or 7 or 8)) continue; // Active non-LISTEN connections only

                matched++;
                var killRow = new MibTcpRow
                {
                    State = MibTcpStateDeleteTcb,
                    LocalAddr = row.LocalAddr,
                    LocalPort = row.LocalPort,
                    RemoteAddr = row.RemoteAddr,
                    RemotePort = row.RemotePort
                };
                if (SetTcpEntry(ref killRow) == 0)
                {
                    killed++;
                }
            }
        }
        catch (Exception ex)
        {
            return (false, killed, $"Force-disconnect error: {ex.Message}");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        if (killed > 0)
        {
            return (true, killed, $"Forcibly closed {killed} live TCP connection(s) for {appName}.");
        }
        if (matched > 0)
        {
            return (false, 0, $"Found {matched} socket(s) for {appName} but SetTcpEntry failed (Administrator required).");
        }
        return (true, 0, $"No active IPv4 TCP connections were open for {appName} (UDP/IPv6 connections require 'Block Net').");
    }

    public static int ForceDisconnectRemoteIp(string remoteIpAddress)
    {
        if (!System.Net.IPAddress.TryParse(remoteIpAddress, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return 0;
        }

        byte[] addrBytes = parsed.GetAddressBytes();
        uint targetAddr = BitConverter.ToUInt32(addrBytes, 0);
        int killed = 0;

        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        if (size <= 0) return 0;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll, 0) != 0) return 0;
            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (row.RemoteAddr != targetAddr) continue;
                if (row.State is not (3 or 4 or 5 or 6 or 7 or 8)) continue;

                var killRow = new MibTcpRow
                {
                    State = MibTcpStateDeleteTcb,
                    LocalAddr = row.LocalAddr,
                    LocalPort = row.LocalPort,
                    RemoteAddr = row.RemoteAddr,
                    RemotePort = row.RemotePort
                };
                if (SetTcpEntry(ref killRow) == 0) killed++;
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }

        return killed;
    }

    /// <summary>
    /// Blocks or unblocks internet access for ANY app (even active apps or System32 tools) OR
    /// for a specific svchost-hosted Windows Service (e.g. Delivery Optimization / DoSvc) using
    /// Windows Firewall service-scoped rules, AND immediately severs all existing live TCP sockets
    /// when blocking so downloads stop instantaneously.
    /// </summary>
    public (bool Success, string Message) ToggleFirewallBlockForRow(
        string? exePath,
        string? hostedServiceName,
        string appName,
        IEnumerable<int>? activePids = null)
    {
        string shortSvc = ExtractPrimaryServiceShortName(hostedServiceName);
        if (!string.IsNullOrEmpty(shortSvc))
        {
            return ToggleFirewallBlockService(shortSvc, appName, activePids);
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, $"No executable path available for {appName} — use 'Cut Net' or 'Block IP' on an active remote connection instead.");
        }

        string trimmed = exePath.Trim();
        if (trimmed.Contains('"') || trimmed.Contains('\r') || trimmed.Contains('\n'))
        {
            return (false, "Invalid executable path.");
        }

        string normName = GameBoosterService.NormalizeProcessName(Path.GetFileNameWithoutExtension(trimmed));
        if (HardProtectedFirewallProcesses.Contains(normName))
        {
            return (false, $"Blocked: cannot firewall-block core Windows host '{normName}'. If it's a service, select the specific service row or use 'Block IP'.");
        }

        bool currentlyBlocked = IsFirewallBlocked(trimmed);
        return currentlyBlocked
            ? UnblockFirewallApp(trimmed, appName)
            : BlockFirewallApp(trimmed, appName, activePids);
    }

    public (bool Success, string Message) ToggleFirewallBlockService(
        string shortServiceName,
        string displayName,
        IEnumerable<int>? activePids = null)
    {
        string svc = ExtractPrimaryServiceShortName(shortServiceName);
        if (string.IsNullOrEmpty(svc))
        {
            return (false, $"Could not identify Windows Service short name for '{displayName}'.");
        }

        if (IsServiceProtectedFromStopOrBlock(svc))
        {
            return (false, $"Protected: blocking core OS/network service '{svc}' could break Windows networking or Firewall.");
        }

        string key = $"svc:{svc}";
        var (outRule, inRule) = BuildFirewallRuleNames(key);
        bool currentlyBlocked;
        lock (_lock) currentlyBlocked = _blockedTargets.Contains(key);

        if (currentlyBlocked)
        {
            bool okOut = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
            bool okIn = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);
            lock (_lock)
            {
                _blockedTargets.Remove(key);
                SaveFirewallBlocksLocked();
            }
            return (okOut || okIn)
                ? (true, $"Restored internet access for Windows Service '{svc}' ({displayName}).")
                : (true, $"Cleared firewall block state for Windows Service '{svc}'.");
        }

        bool addOut = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={outRule}", "dir=out", "action=block", $"service={svc}", "enable=yes"]);
        bool addIn = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={inRule}", "dir=in", "action=block", $"service={svc}", "enable=yes"]);
        if (addOut && addIn)
        {
            lock (_lock)
            {
                _blockedTargets.Add(key);
                SaveFirewallBlocksLocked();
            }
            int killed = activePids != null ? ForceDisconnectNetworkConnections(activePids, displayName).KilledCount : 0;
            string cutNote = killed > 0 ? $" + forcibly cut {killed} live TCP connection(s)" : "";
            return (true, $"Blocked internet for Windows Service '{svc}' ({displayName}){cutNote}.");
        }

        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);
        return (false, $"Failed to add Windows Firewall block for service '{svc}' (Administrator & Windows Firewall required).");
    }

    public (bool Success, string Message) ToggleFirewallBlockIp(string? ipAddress)
    {
        if (string.IsNullOrWhiteSpace(ipAddress))
        {
            return (false, "Select an active remote connection first.");
        }

        string trimmed = ipAddress.Trim();
        if (!System.Net.IPAddress.TryParse(trimmed, out var parsed) ||
            System.Net.IPAddress.IsLoopback(parsed) ||
            parsed.Equals(System.Net.IPAddress.Any) ||
            parsed.Equals(System.Net.IPAddress.IPv6Any))
        {
            return (false, $"Cannot block loopback or wildcard address '{trimmed}'.");
        }

        string normalizedIp = parsed.ToString();
        string key = $"ip:{normalizedIp}";
        var (outRule, inRule) = BuildFirewallRuleNames(key);

        bool currentlyBlocked;
        lock (_lock) currentlyBlocked = _blockedTargets.Contains(key);

        if (currentlyBlocked)
        {
            _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
            _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);
            lock (_lock)
            {
                _blockedTargets.Remove(key);
                SaveFirewallBlocksLocked();
            }
            return (true, $"Unblocked remote IP {normalizedIp} in Windows Firewall.");
        }

        bool okOut = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={outRule}", "dir=out", "action=block", $"remoteip={normalizedIp}", "enable=yes"]);
        bool okIn = RunNetsh(["advfirewall", "firewall", "add", "rule", $"name={inRule}", "dir=in", "action=block", $"remoteip={normalizedIp}", "enable=yes"]);
        if (okOut && okIn)
        {
            lock (_lock)
            {
                _blockedTargets.Add(key);
                SaveFirewallBlocksLocked();
            }
            int killed = ForceDisconnectRemoteIp(normalizedIp);
            string cutNote = killed > 0 ? $" + cut {killed} live connection(s)" : "";
            return (true, $"Blocked remote IP {normalizedIp}{cutNote}.");
        }

        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={outRule}"]);
        _ = RunNetsh(["advfirewall", "firewall", "delete", "rule", $"name={inRule}"]);
        return (false, $"Failed to block remote IP {normalizedIp} (Administrator & Windows Firewall required).");
    }

    /// <summary>
    /// Safely stops a non-critical Windows Service (like Delivery Optimization / DoSvc, BITS, wuauserv, WSearch)
    /// via Win32 SCM when the user clicks Stop Service / End Task on a svchost service row.
    /// </summary>
    public static (bool Success, string Message) StopWindowsServiceSafe(string? hostedServiceName)
    {
        string svc = ExtractPrimaryServiceShortName(hostedServiceName);
        if (string.IsNullOrEmpty(svc))
        {
            return (false, "Could not resolve Windows Service name to stop.");
        }

        if (IsServiceProtectedFromStopOrBlock(svc))
        {
            return (false, $"Protected: refusing to stop core Windows/security/network service '{svc}'.");
        }

        IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return (false, $"Could not open Windows Service Control Manager (requires Admin).");
        }
        try
        {
            IntPtr hSvc = OpenService(scm, svc, ServiceQueryStatus | ServiceStop);
            if (hSvc == IntPtr.Zero)
            {
                return (false, $"Could not open Windows Service '{svc}' (Win32 error {Marshal.GetLastWin32Error()}).");
            }
            try
            {
                if (QueryServiceStatus(hSvc, out var status) && status.dwCurrentState == ServiceStopped)
                {
                    return (true, $"Windows Service '{svc}' is already stopped.");
                }

                if (!ControlService(hSvc, ServiceControlStop, out status))
                {
                    int err = Marshal.GetLastWin32Error();
                    return (false, $"Windows refused stopping service '{svc}' (error {err}) — use 'Block Net' to cut its internet instead.");
                }

                long deadline = Environment.TickCount64 + 2500;
                while (status.dwCurrentState != ServiceStopped && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(75);
                    if (!QueryServiceStatus(hSvc, out status)) break;
                }

                return status.dwCurrentState == ServiceStopped
                    ? (true, $"Stopped Windows Service '{svc}' cleanly.")
                    : (true, $"Sent STOP request to Windows Service '{svc}' (stopping in background).");
            }
            finally
            {
                CloseServiceHandle(hSvc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public (bool Success, string Message) BlockFirewallApp(string exePath, string appName, IEnumerable<int>? activePids = null)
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
                _blockedTargets.Add(exePath);
                SaveFirewallBlocksLocked();
            }
            int killed = activePids != null ? ForceDisconnectNetworkConnections(activePids, appName).KilledCount : 0;
            string cutNote = killed > 0 ? $" + forcibly cut {killed} live TCP connection(s)" : "";
            return (true, $"Blocked internet access for {appName}{cutNote} (reversible).");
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
            _blockedTargets.Remove(exePath);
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
                        _blockedTargets.Add(p.Trim());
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
            string json = JsonSerializer.Serialize(_blockedTargets.ToList(), JsonOptions);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRow
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetTcpEntry(ref MibTcpRow pTcpRow);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(IntPtr processHandle);
}
