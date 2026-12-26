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
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int TokenElevationClass = 20;
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ServiceQueryConfigAccess = 0x0001;
    private const uint ServiceConfigDescription = 1;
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
    private Dictionary<int, string> _toolhelpNamesByPid = [];
    private DateTime _lastToolhelpRefreshUtc = DateTime.MinValue;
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
        var chain = BuildLaunchChain(pid, name, createFt, parentPid, out string initiatedBy, out string category, out string parentExePath);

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
            string.Empty,
            ParentExecutablePath: parentExePath);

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
        var (owner, elevated) = ReadProcessOwnerAndElevation(pid);
        string svcSummary = !string.IsNullOrWhiteSpace(baseInfo.HostedServiceName)
            ? QueryServiceStartupSummary(baseInfo.HostedServiceName)
            : string.Empty;
        return baseInfo with
        {
            CommandLine = cmdLine,
            OwnerAccount = owner,
            IsElevated = elevated,
            ServiceStartupSummary = svcSummary
        };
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
        out string category,
        out string parentExePath)
    {
        var chain = new List<string> { $"{startName} (PID {startPid})" };
        var visited = new HashSet<int> { startPid };
        int currentParentPid = firstParentPid;
        long currentChildCreateFt = startCreationFt;
        string? immediateParentName = null;
        parentExePath = string.Empty;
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

            if (!TryQueryProcessCore(currentParentPid, out long parentCreateFt, out string pPath, out string parentName, out int nextParentPid) ||
                !IsValidParentTimestamp(parentCreateFt, currentChildCreateFt))
            {
                string fallbackName = LookupToolhelpProcessName(currentParentPid);
                if (!string.IsNullOrEmpty(fallbackName))
                {
                    chain.Add($"{fallbackName} (PID {currentParentPid})");
                    immediateParentName ??= fallbackName;
                }
                else
                {
                    chain.Add($"Parent exited (PID {currentParentPid})");
                    if (hop == 0) parentExited = true;
                }
                break;
            }

            if (parentName.StartsWith("PID ", StringComparison.Ordinal))
            {
                string thName = LookupToolhelpProcessName(currentParentPid);
                if (!string.IsNullOrEmpty(thName)) parentName = thName;
            }

            chain.Add($"{parentName} (PID {currentParentPid})");
            if (immediateParentName == null)
            {
                immediateParentName = parentName;
                parentExePath = pPath;
            }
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
        else if (immediateParentName.StartsWith("PID ", StringComparison.OrdinalIgnoreCase))
        {
            initiatedBy = $"Protected parent ({immediateParentName})";
            category = "Protected / Elevated Parent";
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
            string cleanParent = immediateParentName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? immediateParentName
                : $"{immediateParentName}.exe";
            initiatedBy = $"Launched by {cleanParent}";
            category = $"Child of {immediateParentName}";
        }

        return chain;
    }

    private string LookupToolhelpProcessName(int pid)
    {
        if (pid <= 4) return string.Empty;
        lock (_cacheLock)
        {
            if ((DateTime.UtcNow - _lastToolhelpRefreshUtc).TotalSeconds >= 5.0 || !_toolhelpNamesByPid.ContainsKey(pid))
            {
                _toolhelpNamesByPid = QueryToolhelpProcessNames();
                _lastToolhelpRefreshUtc = DateTime.UtcNow;
            }
            return _toolhelpNamesByPid.TryGetValue(pid, out var name) ? name : string.Empty;
        }
    }

    private static Dictionary<int, string> QueryToolhelpProcessNames()
    {
        var map = new Dictionary<int, string>();
        IntPtr snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return map;
        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    if (entry.th32ProcessID > 4 && !string.IsNullOrWhiteSpace(entry.szExeFile))
                    {
                        map[(int)entry.th32ProcessID] = Path.GetFileNameWithoutExtension(entry.szExeFile);
                    }
                } while (Process32NextW(snap, ref entry));
            }
        }
        catch { }
        finally { CloseHandle(snap); }
        return map;
    }

    private static (string OwnerAccount, bool? IsElevated) ReadProcessOwnerAndElevation(int pid)
    {
        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProc == IntPtr.Zero) return (string.Empty, null);
        try
        {
            if (!OpenProcessToken(hProc, TokenQuery, out IntPtr hToken) || hToken == IntPtr.Zero)
            {
                return (string.Empty, null);
            }
            try
            {
                string owner = ReadTokenUserAccount(hToken);
                bool? elevated = ReadTokenElevation(hToken);
                return (owner, elevated);
            }
            finally
            {
                CloseHandle(hToken);
            }
        }
        catch
        {
            return (string.Empty, null);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static string ReadTokenUserAccount(IntPtr hToken)
    {
        _ = GetTokenInformation(hToken, TokenUserClass, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 4096) return string.Empty;

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenUserClass, buf, needed, out _)) return string.Empty;
            IntPtr sidPtr = Marshal.ReadIntPtr(buf);
            if (sidPtr == IntPtr.Zero) return string.Empty;

            var nameSb = new StringBuilder(128);
            var domSb = new StringBuilder(128);
            uint nameLen = (uint)nameSb.Capacity;
            uint domLen = (uint)domSb.Capacity;
            if (!LookupAccountSidW(null, sidPtr, nameSb, ref nameLen, domSb, ref domLen, out _))
            {
                return string.Empty;
            }
            string dom = domSb.ToString();
            string usr = nameSb.ToString();
            return string.IsNullOrEmpty(dom) ? usr : $"{dom}\\{usr}";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool? ReadTokenElevation(IntPtr hToken)
    {
        int size = sizeof(uint);
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(hToken, TokenElevationClass, buf, (uint)size, out _)) return null;
            return Marshal.ReadInt32(buf) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static string QueryServiceStartupSummary(string hostedServiceName)
    {
        string shortName = PcCare.NetworkAppActionsService.ExtractPrimaryServiceShortName(hostedServiceName);
        if (string.IsNullOrEmpty(shortName)) return string.Empty;

        IntPtr scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return string.Empty;
        try
        {
            IntPtr hSvc = OpenService(scm, shortName, ServiceQueryConfigAccess);
            if (hSvc == IntPtr.Zero) return string.Empty;
            try
            {
                var parts = new List<string>(3);

                _ = QueryServiceConfigW(hSvc, IntPtr.Zero, 0, out uint needed);
                if (needed > 0 && needed < 65536)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        if (QueryServiceConfigW(hSvc, buf, needed, out _))
                        {
                            var cfg = Marshal.PtrToStructure<QueryServiceConfigStruct>(buf);
                            string startType = cfg.dwStartType switch
                            {
                                0 => "Boot",
                                1 => "System",
                                2 => "Automatic",
                                3 => "Manual (On-Demand / Triggered)",
                                4 => "Disabled",
                                _ => $"Type {cfg.dwStartType}"
                            };
                            parts.Add($"Startup: {startType}");
                            string svcAcc = Marshal.PtrToStringUni(cfg.lpServiceStartName) ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(svcAcc)) parts.Add($"LogOn: {svcAcc}");
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }

                _ = QueryServiceConfig2W(hSvc, ServiceConfigDescription, IntPtr.Zero, 0, out uint descNeeded);
                if (descNeeded > 0 && descNeeded < 65536)
                {
                    IntPtr descBuf = Marshal.AllocHGlobal((int)descNeeded);
                    try
                    {
                        if (QueryServiceConfig2W(hSvc, ServiceConfigDescription, descBuf, descNeeded, out _))
                        {
                            IntPtr strPtr = Marshal.ReadIntPtr(descBuf);
                            string? desc = Marshal.PtrToStringUni(strPtr)?.Trim();
                            if (!string.IsNullOrWhiteSpace(desc))
                            {
                                if (desc.Length > 150) desc = desc[..150] + "…";
                                parts.Add(desc);
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(descBuf); }
                }

                return string.Join("  |  ", parts);
            }
            finally { CloseServiceHandle(hSvc); }
        }
        catch { return string.Empty; }
        finally { CloseServiceHandle(scm); }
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryServiceConfigStruct
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupAccountSidW(string? lpSystemName, IntPtr lpSid, StringBuilder lpName, ref uint cchName, StringBuilder lpReferencedDomainName, ref uint cchReferencedDomainName, out int peUse);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfig2W(IntPtr hService, uint dwInfoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);
}
