using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Diagnostics;

/// <summary>
/// Resolves what initiated any running process: parent process launch chain (PID-reuse safe),
/// hosted Windows Service names inside svchost.exe, publisher/product metadata, and on-demand
/// command line + live TCP/UDP remote endpoints.
/// </summary>
public sealed class ProcessOriginResolver
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessBasicInformationClass = 0;
    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ServiceWin32 = 0x00000030;
    private const uint ServiceActive = 0x00000001;
    private const int ScEnumProcessInfo = 0;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;

    private readonly object _cacheLock = new();
    private readonly Dictionary<(int Pid, long CreationFileTime), ProcessOriginInfo> _originCache = [];
    private readonly Dictionary<string, (string Company, string Product)> _versionCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, string> _serviceByPid = [];
    private DateTime _lastServiceRefreshUtc = DateTime.MinValue;
    private readonly ConcurrentDictionary<string, string> _dnsCache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsValidParentTimestamp(long parentCreationFileTime, long childCreationFileTime) =>
        parentCreationFileTime > 0 && childCreationFileTime > 0 && parentCreationFileTime <= childCreationFileTime;

    public ProcessOriginInfo Resolve(int pid)
    {
        if (pid <= 0)
        {
            return new ProcessOriginInfo(0, 0, "System Idle", string.Empty, "Microsoft", "Windows", string.Empty, "Windows Kernel", "System / Kernel", ["System"], string.Empty);
        }
        if (pid == 4)
        {
            return new ProcessOriginInfo(4, 0, "System", string.Empty, "Microsoft", "Windows Kernel", string.Empty, "Windows Kernel (NTOSKRNL)", "System / Kernel", ["System"], string.Empty);
        }

        if (!TryQueryProcessCore(pid, out long createFt, out string exePath, out string name, out int parentPid))
        {
            return new ProcessOriginInfo(pid, 0, $"PID {pid}", string.Empty, string.Empty, string.Empty, string.Empty, "Exited / Protected", "Unknown", [$"PID {pid}"], string.Empty);
        }

        lock (_cacheLock)
        {
            if (_originCache.TryGetValue((pid, createFt), out var cached))
            {
                return cached;
            }
        }

        string hostedService = ResolveHostedServiceName(pid, name);
        var (company, product) = ResolveVersionInfo(exePath);
        var chain = BuildLaunchChain(pid, name, createFt, parentPid, out string initiatedBy, out string category);

        if (!string.IsNullOrEmpty(hostedService))
        {
            initiatedBy = $"Windows Service: {hostedService}";
            category = "Windows Service";
        }

        var info = new ProcessOriginInfo(
            pid,
            createFt,
            name,
            exePath,
            company,
            product,
            hostedService,
            initiatedBy,
            category,
            chain,
            string.Empty);

        lock (_cacheLock)
        {
            if (_originCache.Count >= 512)
            {
                _originCache.Clear();
            }
            _originCache[(pid, createFt)] = info;
        }

        return info;
    }

    public ProcessOriginInfo InspectDetailed(int pid)
    {
        var baseInfo = Resolve(pid);
        if (pid <= 4) return baseInfo;
        string cmdLine = ReadCommandLineOnDemand(pid);
        return baseInfo with { CommandLine = cmdLine };
    }

    public IReadOnlyList<RemoteEndpointInfo> GetRemoteEndpointsForPids(IEnumerable<int> pids)
    {
        var pidSet = new HashSet<int>(pids.Where(p => p > 0));
        if (pidSet.Count == 0) return [];

        var list = new List<RemoteEndpointInfo>();
        ReadTcpV4Endpoints(pidSet, list);
        ReadTcpV6Endpoints(pidSet, list);
        ReadUdpV4Endpoints(pidSet, list);
        ReadUdpV6Endpoints(pidSet, list);

        return list
            .DistinctBy(e => (e.Protocol, e.LocalPort, e.RemoteAddress, e.RemotePort, e.State))
            .OrderByDescending(e => e.State == "ESTABLISHED")
            .ThenBy(e => e.Protocol)
            .ThenBy(e => e.RemoteAddress)
            .Take(64)
            .ToList();
    }

    public async Task<string> ResolveHostnameAsync(string ipAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ipAddress) || ipAddress == "*" || ipAddress == "0.0.0.0" || ipAddress == "::")
        {
            return string.Empty;
        }

        if (_dnsCache.TryGetValue(ipAddress, out var cached))
        {
            return cached;
        }

        try
        {
            if (!IPAddress.TryParse(ipAddress, out var parsed) || IPAddress.IsLoopback(parsed))
            {
                return string.Empty;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1500);
            var entry = await Dns.GetHostEntryAsync(parsed).WaitAsync(timeoutCts.Token);
            string host = entry.HostName ?? string.Empty;
            if (_dnsCache.Count < 256)
            {
                _dnsCache[ipAddress] = host;
            }
            return host;
        }
        catch
        {
            if (_dnsCache.Count < 256) _dnsCache[ipAddress] = string.Empty;
            return string.Empty;
        }
    }

    private IReadOnlyList<string> BuildLaunchChain(
        int startPid,
        string startName,
        long startCreationFt,
        int firstParentPid,
        out string initiatedBy,
        out string category)
    {
        var chain = new List<string> { $"{startName} (PID {startPid})" };
        var visited = new HashSet<int> { startPid };
        int currentParentPid = firstParentPid;
        long currentChildCreateFt = startCreationFt;
        string? immediateParentName = null;
        bool parentExited = false;

        for (int hop = 0; hop < 4 && currentParentPid > 0; hop++)
        {
            if (!visited.Add(currentParentPid)) break; // Cycle guard

            if (currentParentPid == 4)
            {
                chain.Add("System (PID 4)");
                immediateParentName ??= "System";
                break;
            }

            if (!TryQueryProcessCore(currentParentPid, out long parentCreateFt, out _, out string parentName, out int nextParentPid) ||
                !IsValidParentTimestamp(parentCreateFt, currentChildCreateFt))
            {
                chain.Add($"Parent exited (PID {currentParentPid})");
                if (hop == 0) parentExited = true;
                break;
            }

            chain.Add($"{parentName} (PID {currentParentPid})");
            immediateParentName ??= parentName;
            currentChildCreateFt = parentCreateFt;
            currentParentPid = nextParentPid;
        }

        chain.Reverse();

        if (parentExited)
        {
            initiatedBy = $"Parent exited (PID {firstParentPid})";
            category = "Detached / Background";
        }
        else if (string.IsNullOrEmpty(immediateParentName))
        {
            initiatedBy = "Windows System";
            category = "System / Kernel";
        }
        else if (immediateParentName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
        {
            initiatedBy = "User (explorer.exe)";
            category = "User Launched";
        }
        else if (immediateParentName.Equals("services", StringComparison.OrdinalIgnoreCase))
        {
            initiatedBy = "Windows Service Control Manager";
            category = "Windows Service";
        }
        else if (immediateParentName.Equals("svchost", StringComparison.OrdinalIgnoreCase))
        {
            string parentSvc = ResolveHostedServiceName(firstParentPid, "svchost");
            initiatedBy = !string.IsNullOrEmpty(parentSvc)
                ? $"Task / Service ({parentSvc})"
                : "Windows Host (svchost.exe)";
            category = "Scheduled / Background";
        }
        else
        {
            initiatedBy = $"Launched by {immediateParentName}.exe";
            category = $"Child of {immediateParentName}";
        }

        return chain;
    }

    private string ResolveHostedServiceName(int pid, string processName)
    {
        if (pid <= 4) return string.Empty;
        lock (_cacheLock)
        {
            if ((DateTime.UtcNow - _lastServiceRefreshUtc).TotalSeconds >= 10.0 ||
                (processName.Equals("svchost", StringComparison.OrdinalIgnoreCase) && !_serviceByPid.ContainsKey(pid)))
            {
                _serviceByPid = QueryActiveServicesByPid();
                _lastServiceRefreshUtc = DateTime.UtcNow;
            }

            return _serviceByPid.TryGetValue(pid, out var svc) ? svc : string.Empty;
        }
    }

    private (string Company, string Product) ResolveVersionInfo(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return (string.Empty, string.Empty);
        lock (_cacheLock)
        {
            if (_versionCache.TryGetValue(exePath, out var cached)) return cached;
        }

        string company = string.Empty;
        string product = string.Empty;
        try
        {
            if (File.Exists(exePath))
            {
                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                company = fvi.CompanyName?.Trim() ?? string.Empty;
                product = fvi.ProductName?.Trim() ?? string.Empty;
            }
        }
        catch { }

        lock (_cacheLock)
        {
            if (_versionCache.Count < 512)
            {
                _versionCache[exePath] = (company, product);
            }
        }
        return (company, product);
    }

    private static string ReadCommandLineOnDemand(int pid)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                try
                {
                    return obj["CommandLine"]?.ToString()?.Trim() ?? string.Empty;
                }
                finally { obj.Dispose(); }
            }
        }
        catch { }
        return string.Empty;
    }

    internal static bool TryQueryProcessCore(int pid, out long creationFileTime, out string exePath, out string processName, out int parentPid)
    {
        creationFileTime = 0;
        exePath = string.Empty;
        processName = string.Empty;
        parentPid = 0;

        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(handle, out long createFt, out _, out _, out _))
            {
                return false;
            }
            creationFileTime = createFt;

            var sb = new StringBuilder(512);
            int len = sb.Capacity;
            if (QueryFullProcessImageName(handle, 0, sb, ref len) && len > 0)
            {
                exePath = sb.ToString(0, len);
                processName = Path.GetFileNameWithoutExtension(exePath);
            }
            else
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    processName = proc.ProcessName;
                }
                catch
                {
                    processName = $"PID {pid}";
                }
            }

            var pbi = new ProcessBasicInformation();
            int status = NtQueryInformationProcess(handle, ProcessBasicInformationClass, ref pbi, Marshal.SizeOf<ProcessBasicInformation>(), out _);
            if (status == 0)
            {
                parentPid = (int)pbi.InheritedFromUniqueProcessId.ToInt64();
            }

            return true;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static Dictionary<int, string> QueryActiveServicesByPid()
    {
        var map = new Dictionary<int, List<string>>();
        IntPtr scm = OpenSCManager(null, null, ScManagerEnumerateService);
        if (scm == IntPtr.Zero) return [];
        try
        {
            uint bytesNeeded = 0;
            uint servicesReturned = 0;
            uint resumeHandle = 0;
            _ = EnumServicesStatusEx(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, IntPtr.Zero, 0,
                out bytesNeeded, out servicesReturned, ref resumeHandle, null);
            if (bytesNeeded == 0) return [];

            IntPtr buffer = Marshal.AllocHGlobal((int)bytesNeeded);
            try
            {
                resumeHandle = 0;
                if (!EnumServicesStatusEx(scm, ScEnumProcessInfo, ServiceWin32, ServiceActive, buffer, bytesNeeded,
                        out _, out servicesReturned, ref resumeHandle, null))
                {
                    return [];
                }

                int structSize = Marshal.SizeOf<EnumServiceStatusProcess>();
                for (int i = 0; i < servicesReturned; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(buffer, i * structSize);
                    var entry = Marshal.PtrToStructure<EnumServiceStatusProcess>(itemPtr);
                    int pid = (int)entry.ServiceStatusProcess.dwProcessId;
                    if (pid <= 4) continue;

                    string svcName = Marshal.PtrToStringUni(entry.lpServiceName) ?? string.Empty;
                    string dispName = Marshal.PtrToStringUni(entry.lpDisplayName) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(svcName)) continue;

                    string label = !string.IsNullOrWhiteSpace(dispName) && !dispName.Equals(svcName, StringComparison.OrdinalIgnoreCase)
                        ? $"{dispName} ({svcName})"
                        : svcName;

                    if (!map.TryGetValue(pid, out var list))
                    {
                        list = [];
                        map[pid] = list;
                    }
                    if (!list.Contains(label, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(label);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }
        finally
        {
            CloseServiceHandle(scm);
        }

        var result = new Dictionary<int, string>(map.Count);
        foreach (var kv in map)
        {
            result[kv.Key] = kv.Value.Count <= 2
                ? string.Join(", ", kv.Value)
                : $"{kv.Value[0]} (+{kv.Value.Count - 1} services)";
        }
        return result;
    }

    private static void ReadTcpV4Endpoints(HashSet<int> pids, List<RemoteEndpointInfo> target)
    {
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidAll, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidAll, 0) != 0) return;
            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (!pids.Contains((int)row.OwningPid)) continue;

                string remoteIp = new IPAddress(row.RemoteAddr).ToString();
                int remotePort = ConvertNetworkPort(row.RemotePort);
                int localPort = ConvertNetworkPort(row.LocalPort);
                target.Add(new RemoteEndpointInfo("TCP", localPort, remoteIp, remotePort, FormatTcpState(row.State)));
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadTcpV6Endpoints(HashSet<int> pids, List<RemoteEndpointInfo> target)
    {
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet6, TcpTableOwnerPidAll, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AfInet6, TcpTableOwnerPidAll, 0) != 0) return;
            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (!pids.Contains((int)row.OwningPid)) continue;

                string remoteIp = new IPAddress(row.RemoteAddr).ToString();
                int remotePort = ConvertNetworkPort(row.RemotePort);
                int localPort = ConvertNetworkPort(row.LocalPort);
                target.Add(new RemoteEndpointInfo("TCP6", localPort, remoteIp, remotePort, FormatTcpState(row.State)));
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadUdpV4Endpoints(HashSet<int> pids, List<RemoteEndpointInfo> target)
    {
        int size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, false, AfInet, UdpTableOwnerPid, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AfInet, UdpTableOwnerPid, 0) != 0) return;
            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibUdpRowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibUdpRowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (!pids.Contains((int)row.OwningPid)) continue;

                int localPort = ConvertNetworkPort(row.LocalPort);
                target.Add(new RemoteEndpointInfo("UDP", localPort, "*", 0, "OPEN"));
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static void ReadUdpV6Endpoints(HashSet<int> pids, List<RemoteEndpointInfo> target)
    {
        int size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, false, AfInet6, UdpTableOwnerPid, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AfInet6, UdpTableOwnerPid, 0) != 0) return;
            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, sizeof(int));
            int rowSize = Marshal.SizeOf<MibUdp6RowOwnerPid>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibUdp6RowOwnerPid>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (!pids.Contains((int)row.OwningPid)) continue;

                int localPort = ConvertNetworkPort(row.LocalPort);
                target.Add(new RemoteEndpointInfo("UDP6", localPort, "*", 0, "OPEN"));
            }
        }
        catch { }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private static int ConvertNetworkPort(uint rawPort) =>
        ((int)(rawPort & 0xFF) << 8) | (int)((rawPort >> 8) & 0xFF);

    private static string FormatTcpState(uint state) => state switch
    {
        1 => "CLOSED",
        2 => "LISTEN",
        3 => "SYN_SENT",
        4 => "SYN_RCVD",
        5 => "ESTABLISHED",
        6 => "FIN_WAIT1",
        7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT",
        9 => "CLOSING",
        10 => "LAST_ACK",
        11 => "TIME_WAIT",
        12 => "DELETE_TCB",
        _ => state.ToString()
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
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
    private struct EnumServiceStatusProcess
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public ServiceStatusProcess ServiceStatusProcess;
    }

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
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] RemoteAddr;
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpRowOwnerPid
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] LocalAddr;
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, ref ProcessBasicInformation processInformation, int processInformationLength, out int returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusEx(IntPtr hSCManager, int infoLevel, uint dwServiceType, uint dwServiceState, IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned, ref uint lpResumeHandle, string? pszGroupName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);
}
