using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.PcCare;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record FrozenProcessRecord(int Pid, long CreationFileTime, string Name);

public sealed record ClosedAppRecoveryRecord(string ProcessName, string ExecutablePath, double FreedMb);

public sealed class GameFocusRecoveryManifest
{
    public DateTime CapturedUtc { get; set; } = DateTime.UtcNow;
    public List<string> PausedServices { get; set; } = [];
    public List<FrozenProcessRecord> FrozenProcesses { get; set; } = [];
    public List<ClosedAppRecoveryRecord> ClosedApps { get; set; } = [];
}

public sealed record GameFocusEngageResult(
    int PausedServiceCount,
    int FrozenAppCount,
    IReadOnlyList<string> PausedServices,
    int ClosedAppCount = 0,
    double ClosedAppsFreedMb = 0);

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
    private readonly List<ClosedAppRecoveryRecord> _closedApps = [];
    private bool _active;

    public bool IsActive { get { lock (_lock) return _active; } }
    public int PausedServiceCount { get { lock (_lock) return _pausedServices.Count; } }
    public int FrozenProcessCount { get { lock (_lock) return _frozenProcesses.Count; } }
    public int ClosedAppCount { get { lock (_lock) return _closedApps.Count; } }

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
                return new GameFocusEngageResult(
                    _pausedServices.Count,
                    _frozenProcesses.Count,
                    [.. _pausedServices],
                    _closedApps.Count,
                    _closedApps.Sum(c => c.FreedMb));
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

            string normGame = GameBoosterService.NormalizeProcessName(activeGameName);

            // Gracefully close & remember selected heavy apps (and optional SwapGuard heavy swap apps) to free 100% of their Commit Charge / pagefile.sys
            double closedFreedMb = 0;
            bool closeSelected = config.CloseAndRelaunchSelectedApps && config.AppsToCloseAndRelaunchWhileGaming is { Count: > 0 };
            if (closeSelected || config.AutoCloseHeavySwapApps)
            {
                var closeTargets = new HashSet<string>(
                    closeSelected
                        ? config.AppsToCloseAndRelaunchWhileGaming.Select(GameBoosterService.NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s))
                        : [],
                    StringComparer.OrdinalIgnoreCase);
                closeTargets.Remove(normGame);

                var excludedApps = new HashSet<string>(
                    (config.ExcludedBackgroundApps ?? []).Select(GameBoosterService.NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var g in config.CustomGameProcesses ?? [])
                {
                    string ng = GameBoosterService.NormalizeProcessName(g);
                    if (!string.IsNullOrEmpty(ng)) excludedApps.Add(ng);
                }
                excludedApps.Add(normGame);

                if (closeTargets.Count > 0 || config.AutoCloseHeavySwapApps)
                {
                    closedFreedMb = CloseSelectedAppsGracefullyUnlocked(closeTargets, excludedApps, config.AutoCloseHeavySwapApps, activeGamePid);
                }
            }

            if (config.FreezeSelectedApps && config.AppsToFreezeWhileGaming is { Count: > 0 })
            {
                var targets = new HashSet<string>(
                    config.AppsToFreezeWhileGaming.Select(GameBoosterService.NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                    StringComparer.OrdinalIgnoreCase);
                targets.Remove(normGame); // Never freeze the active game itself!
                foreach (var c in _closedApps) targets.Remove(c.ProcessName);

                if (targets.Count > 0)
                {
                    FreezeMatchingProcessesUnlocked(targets, activeGamePid);
                }
            }

            _active = _pausedServices.Count > 0 || _frozenProcesses.Count > 0 || _closedApps.Count > 0;
            if (_active)
            {
                WriteRecoveryManifestLocked();
            }

            return new GameFocusEngageResult(
                _pausedServices.Count,
                _frozenProcesses.Count,
                [.. _pausedServices],
                _closedApps.Count,
                closedFreedMb);
        }
    }

    public (int RestoredServices, int ThawedProcesses) RestoreAll()
    {
        List<string> servicesToStart;
        List<FrozenProcessRecord> procsToThaw;
        List<ClosedAppRecoveryRecord> appsToRelaunch;

        lock (_lock)
        {
            servicesToStart = [.. _pausedServices];
            procsToThaw = [.. _frozenProcesses];
            appsToRelaunch = [.. _closedApps];
            _pausedServices.Clear();
            _frozenProcesses.Clear();
            _closedApps.Clear();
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

        RelaunchClosedApps(appsToRelaunch);
        DeleteRecoveryManifest();
        return (started, thawed);
    }

    /// <summary>
    /// Crash/power-loss safety net: if active_game_focus.json survived from a prior abnormal exit,
    /// automatically restart any allowlisted Windows services we stopped, thaw frozen PIDs,
    /// and relaunch any closed heavy apps.
    /// </summary>
    public (int RestoredServices, int ThawedProcesses) RecoverFromPreviousCrash(
        bool actuallyRestartServices = true,
        bool actuallyRelaunchApps = true)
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

        if (actuallyRelaunchApps && manifest.ClosedApps is { Count: > 0 })
        {
            RelaunchClosedApps(manifest.ClosedApps);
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

    private double CloseSelectedAppsGracefullyUnlocked(
        HashSet<string> explicitTargets,
        HashSet<string> excludedNames,
        bool autoCloseHeavySwapApps,
        int activeGamePid)
    {
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return 0; }

        const double bytesPerMb = 1024.0 * 1024.0;
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var allGrouped = new Dictionary<string, List<(int Pid, string? ExePath, double PrivateMb, double WorkingSetMb, bool HasWindow)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in procs)
        {
            try
            {
                int pid = p.Id;
                if (pid <= 4 || pid == Environment.ProcessId || pid == activeGamePid || p.SessionId == 0) continue;
                string norm = GameBoosterService.NormalizeProcessName(p.ProcessName);
                if (string.IsNullOrEmpty(norm) || GameBoosterService.IsProtectedBackgroundProcess(norm)) continue;
                if (!explicitTargets.Contains(norm) && (!autoCloseHeavySwapApps || excludedNames.Contains(norm))) continue;

                string? exePath = null;
                try { exePath = p.MainModule?.FileName; } catch { }
                double privMb = 0;
                double wsMb = 0;
                try { privMb = Math.Max(0, p.PrivateMemorySize64 / bytesPerMb); } catch { }
                try { wsMb = Math.Max(0, p.WorkingSet64 / bytesPerMb); } catch { }
                bool hasWin = false;
                try { hasWin = p.MainWindowHandle != IntPtr.Zero; } catch { }

                if (!allGrouped.TryGetValue(norm, out var list))
                {
                    list = [];
                    allGrouped[norm] = list;
                }
                list.Add((pid, exePath, privMb, wsMb, hasWin));
            }
            catch { }
            finally { p.Dispose(); }
        }

        // Filter to explicit targets + qualifying SwapGuard heavy user apps (>= 250 MB private or >= 100 MB in swap, windowed, non-Windows binary)
        var byName = new Dictionary<string, List<(int Pid, string? ExePath, double PrivateMb, bool HasWindow)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in allGrouped)
        {
            bool isExplicit = explicitTargets.Contains(kv.Key);
            if (!isExplicit)
            {
                double totalPriv = kv.Value.Sum(x => x.PrivateMb);
                double totalWs = kv.Value.Sum(x => x.WorkingSetMb);
                double estSwap = Math.Max(0, totalPriv - totalWs);
                bool hasWindow = kv.Value.Any(x => x.HasWindow);
                string? exe = kv.Value.Select(x => x.ExePath).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                bool isWindowsBin = !string.IsNullOrWhiteSpace(exe) && !string.IsNullOrWhiteSpace(windowsDir) &&
                                    exe.StartsWith(windowsDir, StringComparison.OrdinalIgnoreCase);

                if (exe == null || isWindowsBin || !hasWindow || (totalPriv < 250.0 && estSwap < 100.0))
                {
                    continue;
                }
            }

            byName[kv.Key] = kv.Value.Select(x => (x.Pid, x.ExePath, x.PrivateMb, x.HasWindow)).ToList();
            foreach (var item in kv.Value)
            {
                if (!item.HasWindow) continue;
                try
                {
                    using var p = Process.GetProcessById(item.Pid);
                    _ = p.CloseMainWindow();
                }
                catch { }
            }
        }

        if (byName.Count == 0) return 0;

        // Wait up to 2.5 s for graceful WM_CLOSE exit (lets browsers/IDEs save tabs cleanly!)
        var allPids = byName.Values.SelectMany(l => l.Select(x => x.Pid)).ToList();
        long deadline = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < deadline)
        {
            bool anyAlive = false;
            foreach (int pid in allPids)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (!p.HasExited) { anyAlive = true; break; }
                }
                catch { }
            }
            if (!anyAlive) break;
            Thread.Sleep(150);
        }

        double totalFreedMb = 0;
        foreach (var kv in byName)
        {
            string norm = kv.Key;
            string? exePath = kv.Value.Select(x => x.ExePath).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            double groupFreedMb = 0;

            foreach (var item in kv.Value)
            {
                bool exited = false;
                try
                {
                    using var p = Process.GetProcessById(item.Pid);
                    if (p.HasExited)
                    {
                        exited = true;
                    }
                    else
                    {
                        // Safe fallback for background helper/tray child processes (never system/critical)
                        var endRes = RamCareService.EndProcessSafe(item.Pid, norm);
                        exited = endRes.Success;
                    }
                }
                catch
                {
                    exited = true;
                }

                if (exited) groupFreedMb += item.PrivateMb;
            }

            if (groupFreedMb > 0) totalFreedMb += groupFreedMb;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                _closedApps.Add(new ClosedAppRecoveryRecord(norm, exePath, groupFreedMb));
            }
        }

        return totalFreedMb;
    }

    private static void RelaunchClosedApps(IReadOnlyList<ClosedAppRecoveryRecord> records)
    {
        if (records == null || records.Count == 0) return;

        var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try { runningNames.Add(GameBoosterService.NormalizeProcessName(p.ProcessName)); }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            if (rec == null || string.IsNullOrWhiteSpace(rec.ExecutablePath) || !File.Exists(rec.ExecutablePath)) continue;
            if (runningNames.Contains(GameBoosterService.NormalizeProcessName(rec.ProcessName))) continue;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = rec.ExecutablePath,
                    UseShellExecute = true
                });
                runningNames.Add(GameBoosterService.NormalizeProcessName(rec.ProcessName));
                if (i < records.Count - 1) Thread.Sleep(350);
            }
            catch { }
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
                FrozenProcesses = [.. _frozenProcesses],
                ClosedApps = [.. _closedApps]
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
