using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record ManagedServiceInfo(
    string ServiceName,
    string DisplayName,
    string Status,
    bool IsProtected,
    bool IsTelemetryCandidate);

public sealed record ScheduledTaskEntry(string TaskName, string NextRunTime, string Status);

/// <summary>
/// Stage 5 (v3.3.0) — Pro Windows Service & Scheduled Task Manager.
/// Uses direct Win32 SCM (advapi32.dll) with zero NuGet bloat and strictly protects
/// core OS, network, security, audio, and GPU services.
/// </summary>
public static class ServiceAndTaskManagerService
{
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const int SC_ENUM_PROCESS_INFO = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESSW
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumServicesStatusExW(
        IntPtr hSCManager,
        int InfoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName);

    private static readonly HashSet<string> ProtectedServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "DcomLaunch", "LSM", "SamSs", "Winmgmt", "EventLog", "PlugPlay", "Power",
        "Dhcp", "Dnscache", "NlaSvc", "nsi", "BFE", "mpssvc", "WinDefend", "Sense",
        "SecurityHealthService", "wscsvc", "Audiosrv", "AudioEndpointBuilder", "CryptSvc",
        "Schedule", "ProfSvc", "UserManager", "BrokerInfrastructure", "SystemEventsBroker",
        "CoreMessagingRegistrar", "StateRepository", "NVDisplay.ContainerLocalSystem"
    };

    private static readonly HashSet<string> TelemetryCandidates = new(StringComparer.OrdinalIgnoreCase)
    {
        "DiagTrack", "dmwappushservice", "WerSvc", "MapsBroker", "RetailDemo",
        "WSearch", "SysMain", "Fax", "Spooler", "DoSvc", "BITS", "XblAuthManager",
        "XblGameSave", "XboxGipSvc", "XboxNetApiSvc"
    };

    public static bool IsProtectedService(string serviceName) =>
        string.IsNullOrWhiteSpace(serviceName) || ProtectedServices.Contains(serviceName.Trim());

    public static IReadOnlyList<ManagedServiceInfo> ListServices(bool onlyRunningOrCandidates = false)
    {
        var list = new List<ManagedServiceInfo>();
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return list;

        IntPtr buf = IntPtr.Zero;
        try
        {
            uint resume = 0;
            EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL, IntPtr.Zero, 0, out uint needed, out _, ref resume, null);
            if (needed == 0) return list;

            buf = Marshal.AllocHGlobal((int)needed);
            resume = 0;
            if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL, buf, needed, out _, out uint count, ref resume, null))
                return list;

            int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESSW>();
            for (int i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESSW>(IntPtr.Add(buf, i * structSize));
                string name = Marshal.PtrToStringUni(entry.lpServiceName) ?? string.Empty;
                string display = Marshal.PtrToStringUni(entry.lpDisplayName) ?? name;
                if (string.IsNullOrWhiteSpace(name)) continue;

                string status = StateToString(entry.ServiceStatusProcess.dwCurrentState);
                bool isProt = ProtectedServices.Contains(name);
                bool isCand = TelemetryCandidates.Contains(name);

                if (onlyRunningOrCandidates && status != "Running" && !isCand)
                    continue;

                list.Add(new ManagedServiceInfo(name, display, status, isProt, isCand));
            }
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            CloseServiceHandle(scm);
        }

        return list
            .OrderByDescending(s => s.IsTelemetryCandidate)
            .ThenByDescending(s => s.Status == "Running")
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static (bool Ok, string Message) StopServiceSafe(string serviceName)
    {
        if (IsProtectedService(serviceName))
            return (false, $"Blocked: '{serviceName}' is a protected critical Windows service.");

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
            return (false, "Could not open Service Control Manager.");

        try
        {
            IntPtr svc = OpenServiceW(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
                return (false, $"Could not open service '{serviceName}' (requires Admin rights).");
            try
            {
                if (ControlService(svc, SERVICE_CONTROL_STOP, out _))
                    return (true, $"Stop signal sent to service {serviceName}.");
                int err = Marshal.GetLastWin32Error();
                if (err == 1062) // ERROR_SERVICE_NOT_ACTIVE
                    return (true, $"{serviceName} is already stopped.");
                return (false, $"Could not stop {serviceName} (Win32 error {err}).");
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public static async Task<IReadOnlyList<ScheduledTaskEntry>> ListScheduledTasksAsync(int maxEntries = 80, CancellationToken ct = default)
    {
        var results = new List<ScheduledTaskEntry>();
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                    "/Query /FO CSV /NH")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            p.Start();
            string stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);

            foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (results.Count >= maxEntries) break;
                string[] parts = line.Trim().Split("\",\"");
                if (parts.Length < 3) continue;
                string name = parts[0].Trim('"');
                string nextRun = parts[1].Trim('"');
                string status = parts[2].Trim('"');
                if (string.IsNullOrWhiteSpace(name)) continue;
                results.Add(new ScheduledTaskEntry(name, nextRun, status));
            }
        }
        catch { }
        return results;
    }

    private static string StateToString(uint state) => state switch
    {
        1 => "Stopped",
        2 => "StartPending",
        3 => "StopPending",
        4 => "Running",
        5 => "ContinuePending",
        6 => "PausePending",
        7 => "Paused",
        _ => "Unknown"
    };
}
