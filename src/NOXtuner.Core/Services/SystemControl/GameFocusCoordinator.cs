using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.PcCare;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record FrozenProcessRecord(int Pid, long CreationFileTime, string Name);

public sealed class GameFocusRecoveryManifest
{
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public List<string> PausedServices { get; set; } = [];
    public List<FrozenProcessRecord> FrozenProcesses { get; set; } = [];
}

public sealed record GameFocusEngageResult(
    int PausedServiceCount,
    int FrozenAppCount,
    IReadOnlyList<string> PausedServices);

/// <summary>
/// Level-2 Zero-Overhead Gaming Focus coordinator:
/// - Safely stops ONLY verified-running allowlisted noisy Windows background services
///   (WSearch, BITS, DoSvc, optional SysMain) and NEVER touches Defender, Firewall, Audio, Network, or Anti-Cheat.
/// - Safely suspends (NtSuspendProcess) user-selected heavy apps while gaming and thaws them 100% on exit.
/// - Persists active_game_focus.json so even a crash or power loss mid-game auto-recovers on next startup.
/// </summary>
public sealed class GameFocusCoordinator : IDisposable
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceStopped = 0x00000001;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly HashSet<string> SafeSuspendableServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WSearch",  // Windows Search Indexer
        "BITS",     // Background Intelligent Transfer Service
        "DoSvc",    // Delivery Optimization (Windows Update P2P)
        "SysMain"   // Superfetch (optional toggle)
    };

    private static readonly HashSet<string> HardProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "WdNisSvc", "SecurityHealthService", "mpssvc", "BFE",
        "Audiosrv", "AudioEndpointBuilder", "MMCSS",
        "Dhcp", "Dnscache", "NlaSvc", "WlanSvc", "Netman", "nsi", "LanmanWorkstation",
        "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "vgc", "vgk",
        "NVDisplay.ContainerLocalSystem", "AMD External Events Utility",
        "RpcSs", "DcomLaunch", "EventLog", "Schedule", "PlugPlay", "Power"
    };

    private readonly string _recoveryFilePath;
    private readonly object _lock = new();
    private readonly List<string> _pausedServices = [];
    private readonly List<FrozenProcessRecord> _frozenProcesses = [];
    private bool _active;

    public bool IsActive { get { lock (_lock) return _active; } }
    public int PausedServiceCount { get { lock (_lock) return _pausedServices.Count; } }
    public int FrozenProcessCount { get { lock (_lock) return _frozenProcesses.Count; } }

    public GameFocusCoordinator(string? configDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NOXtuner")
            : configDirectory;
        _recoveryFilePath = Path.Combine(dir, "active_game_focus.json");
    }

    public static bool IsServiceAllowedToPause(string? serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        string trimmed = serviceName.Trim();
        return SafeSuspendableServices.Contains(trimmed) && !HardProtectedServices.Contains(trimmed);
    }

    public GameFocusEngageResult Engage(int activeGamePid, string activeGameName, GameBoostConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        lock (_lock)
        {
            if (_active)
            {
                return new GameFocusEngageResult(_pausedServices.Count, _frozenProcesses.Count, [.. _pausedServices]);
            }

            var wantedServices = new List<string>(4);
            if (config.PauseWindowsSearch) wantedServices.Add("WSearch");
            if (config.PauseUpdateTransfers)
            {
                wantedServices.Add("BITS");
                wantedServices.Add("DoSvc");
            }
            if (config.PauseSysMain) wantedServices.Add("SysMain");

            foreach (string svc in wantedServices)
            {
                if (!IsServiceAllowedToPause(svc)) continue;
                if (TryStopRunningService(svc))
                {
                    _pausedServices.Add(svc);
                }
            }

            if (config.FreezeSelectedApps && config.AppsToFreezeWhileGaming is { Count: > 0 })
            {
                var targets = new HashSet<string>(
                    config.AppsToFreezeWhileGaming.Select(GameBoosterService.NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                    StringComparer.OrdinalIgnoreCase);
                string normGame = GameBoosterService.NormalizeProcessName(activeGameName);
                targets.Remove(normGame); // Never freeze the active game itself!

                if (targets.Count > 0)
                {
                    FreezeMatchingProcessesUnlocked(targets, activeGamePid);
                }
            }

            _active = _pausedServices.Count > 0 || _frozenProcesses.Count > 0;
            if (_active)
            {
                WriteRecoveryManifestLocked();
            }

            return new GameFocusEngageResult(_pausedServices.Count, _frozenProcesses.Count, [.. _pausedServices]);
        }
    }

    public (int RestoredServices, int ThawedProcesses) RestoreAll()
    {
        List<string> servicesToStart;
        List<FrozenProcessRecord> procsToThaw;

        lock (_lock)
        {
            servicesToStart = [.. _pausedServices];
            procsToThaw = [.. _frozenProcesses];
            _pausedServices.Clear();
            _frozenProcesses.Clear();
            _active = false;
        }

        int thawed = 0;
        foreach (var rec in procsToThaw)
        {
            if (NetworkAppActionsService.TryResumeVerifiedPid(rec.Pid, rec.CreationFileTime))
            {
                thawed++;
            }
        }

        int started = 0;
        foreach (string svc in servicesToStart)
        {
            if (IsServiceAllowedToPause(svc) && TryStartService(svc))
            {
                started++;
            }
        }

        DeleteRecoveryManifest();
        return (started, thawed);
    }

    /// <summary>
    /// Crash/power-loss safety net: if active_game_focus.json survived from a prior abnormal exit,
    /// automatically restart any allowlisted Windows services we stopped and thaw any matching PIDs.
    /// </summary>
    public (int RestoredServices, int ThawedProcesses) RecoverFromPreviousCrash(bool actuallyRestartServices = true)
    {
        GameFocusRecoveryManifest? manifest = ReadRecoveryManifest();
        if (manifest == null) return (0, 0);

        int thawed = 0;
        foreach (var rec in manifest.FrozenProcesses ?? [])
        {
            if (rec != null && NetworkAppActionsService.TryResumeVerifiedPid(rec.Pid, rec.CreationFileTime))
            {
                thawed++;
            }
        }

        int restarted = 0;
        foreach (string svc in (manifest.PausedServices ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsServiceAllowedToPause(svc)) continue;
            if (!actuallyRestartServices || TryStartService(svc))
            {
                restarted++;
            }
        }

        DeleteRecoveryManifest();
        return (restarted, thawed);
    }

    internal void WriteRecoveryManifestForTest(GameFocusRecoveryManifest manifest)
    {
        string? dir = Path.GetDirectoryName(_recoveryFilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_recoveryFilePath, JsonSerializer.Serialize(manifest, JsonOptions), Encoding.UTF8);
    }

    internal bool RecoveryManifestExists => File.Exists(_recoveryFilePath);

    private void FreezeMatchingProcessesUnlocked(HashSet<string> targetNames, int activeGamePid)
    {
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return; }

        foreach (var p in procs)
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == Environment.ProcessId || pid == activeGamePid) continue;
                string norm = GameBoosterService.NormalizeProcessName(p.ProcessName);
                if (!targetNames.Contains(norm)) continue;

                if (!NetworkAppActionsService.TryOpenSafeSuspendHandle(pid, norm, out IntPtr handle, out long createFt))
                {
                    continue;
                }
                try
                {
                    if (NtSuspendProcess(handle) == 0)
                    {
                        _frozenProcesses.Add(new FrozenProcessRecord(pid, createFt, norm));
                    }
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    private void WriteRecoveryManifestLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_recoveryFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var manifest = new GameFocusRecoveryManifest
            {
                CapturedUtc = DateTime.UtcNow,
                PausedServices = [.. _pausedServices],
                FrozenProcesses = [.. _frozenProcesses]
            };
            string json = JsonSerializer.Serialize(manifest, JsonOptions);
            string tmp = $"{_recoveryFilePath}.{Environment.ProcessId}.tmp";
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, _recoveryFilePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    private GameFocusRecoveryManifest? ReadRecoveryManifest()
    {
        try
        {
            if (!File.Exists(_recoveryFilePath)) return null;
            string json = File.ReadAllText(_recoveryFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<GameFocusRecoveryManifest>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private void DeleteRecoveryManifest()
    {
        try
        {
            if (File.Exists(_recoveryFilePath)) File.Delete(_recoveryFilePath);
        }
        catch { }
    }

    private static bool TryStopRunningService(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenService(scm, serviceName, ServiceQueryStatus | ServiceStop);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (!QueryServiceStatus(svc, out var status) || status.dwCurrentState != ServiceRunning)
                {
                    return false; // Only stop services that were actually running!
                }

                if (!ControlService(svc, ServiceControlStop, out status))
                {
                    return false;
                }

                // Wait briefly (up to 2 s) for clean stop without hanging game launch
                var deadline = Environment.TickCount64 + 2000;
                while (status.dwCurrentState != ServiceStopped && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(50);
                    if (!QueryServiceStatus(svc, out status)) break;
                }
                return true;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static bool TryStartService(string serviceName)
    {
        IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenService(scm, serviceName, ServiceQueryStatus | ServiceStart);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (QueryServiceStatus(svc, out var status) && status.dwCurrentState == ServiceRunning)
                {
                    return true;
                }
                return StartService(svc, 0, IntPtr.Zero);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public void Dispose()
    {
        _ = RestoreAll();
    }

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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr processHandle);
}
