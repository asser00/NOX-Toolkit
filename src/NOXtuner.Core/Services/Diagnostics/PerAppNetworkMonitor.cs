using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.Profiles;

namespace NOXtuner.Core.Services.Diagnostics;

/// <summary>
/// Non-exclusive Windows ETW (Microsoft-Windows-Kernel-Network) per-application internet monitor.
/// Tracks live Download/Upload speed, cumulative totals, and real TCP/UDP connection counts per app
/// (merging same .exe while splitting svchost.exe by hosted Windows Service name).
/// Persists all per-app network totals to per_app_network.json so closing and reopening NOX Toolkit
/// picks up right where it left off. Cleanly pauses during Gaming Focus Mode for 0% in-game overhead.
/// </summary>
public sealed class PerAppNetworkMonitor : IDisposable
{
    private const string SessionName = "NOXToolkit-PerAppNet-ETW";
    private static readonly Guid KernelNetworkProviderGuid = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ProcessOriginResolver _originResolver;
    private readonly string? _persistFilePath;
    private readonly Action<DateTime>? _onConnectionEvent;
    private readonly object _stateLock = new();
    private readonly object _dataLock = new();
    private readonly Dictionary<string, AppBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

    private TraceEventSession? _session;
    private Task? _processingTask;
    private volatile bool _isRunning;
    private volatile bool _excludeLocalhost = true;
    private bool _disposed;
    private bool _dirty;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private string _statusMessage = "Idle";

    public ProcessOriginResolver OriginResolver => _originResolver;
    public bool IsRunning => _isRunning;
    public string StatusMessage { get { lock (_stateLock) return _statusMessage; } }

    public bool ExcludeLocalhost
    {
        get => _excludeLocalhost;
        set => _excludeLocalhost = value;
    }

    public PerAppNetworkMonitor(
        ProcessOriginResolver? originResolver = null,
        string? configDirectory = null,
        Action<DateTime>? onConnectionEvent = null)
    {
        _originResolver = originResolver ?? new ProcessOriginResolver();
        _persistFilePath = string.IsNullOrWhiteSpace(configDirectory)
            ? null
            : Path.Combine(configDirectory, "per_app_network.json");
        _onConnectionEvent = onConnectionEvent;
        LoadPersisted();
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_disposed || _isRunning) return;

            if (!(TraceEventSession.IsElevated() ?? false))
            {
                _statusMessage = "Administrator required for per-app ETW tracking";
                return;
            }

            try
            {
                try
                {
                    using var stale = new TraceEventSession(SessionName) { StopOnDispose = true };
                    stale.Stop(true);
                }
                catch { }

                _session = new TraceEventSession(SessionName)
                {
                    StopOnDispose = true,
                    BufferSizeMB = 2
                };
                _session.EnableProvider(KernelNetworkProviderGuid, TraceEventLevel.Informational, ulong.MaxValue);

                _isRunning = true;
                _statusMessage = "Per-app ETW Network Active";
                var activeSession = _session;
                _processingTask = Task.Factory.StartNew(
                    () => ProcessEvents(activeSession),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                _isRunning = false;
                _statusMessage = $"ETW Network unavailable: {ex.Message}";
                try { _session?.Dispose(); } catch { }
                _session = null;
            }
        }
    }

    /// <summary>
    /// Cleanly stops the ETW network session (e.g. during Gaming Focus Mode) while preserving collected totals.
    /// </summary>
    public void Pause()
    {
        TraceEventSession? sessionToStop;
        Task? taskToWait;

        lock (_stateLock)
        {
            if (!_isRunning && _session == null) return;
            _isRunning = false;
            _statusMessage = "Paused (Gaming Focus / Idle)";
            sessionToStop = _session;
            _session = null;
            taskToWait = _processingTask;
            _processingTask = null;
        }

        // Release _stateLock before Stop/Wait to prevent lock-inversion deadlock
        try { sessionToStop?.Stop(true); } catch { }
        try { taskToWait?.Wait(1000); } catch { }
        try { sessionToStop?.Dispose(); } catch { }

        // Zero instantaneous window speeds so UI doesn't display stale speed while paused, and persist totals
        lock (_dataLock)
        {
            foreach (var b in _buckets.Values)
            {
                b.WindowDownBytes = 0;
                b.WindowUpBytes = 0;
                b.LastDownBps = 0;
                b.LastUpBps = 0;
            }
            FlushLocked();
        }
    }

    public void ResetCounters()
    {
        lock (_dataLock)
        {
            _buckets.Clear();
            _dirty = true;
            FlushLocked();
        }
    }

    public void Flush()
    {
        lock (_dataLock)
        {
            FlushLocked();
        }
    }

    public IReadOnlyList<PerAppTrafficRow> GetSnapshot(
        Func<IEnumerable<int>, bool>? isAnyPidSuspended = null,
        Func<string, string, bool>? isRowBlocked = null)
    {
        DateTime nowUtc = DateTime.UtcNow;
        var rows = new List<PerAppTrafficRow>();

        lock (_dataLock)
        {
            foreach (var b in _buckets.Values)
            {
                double dt = (nowUtc - b.WindowStartUtc).TotalSeconds;
                if (dt >= 0.5)
                {
                    b.LastDownBps = b.WindowDownBytes / dt;
                    b.LastUpBps = b.WindowUpBytes / dt;
                    if (b.LastDownBps > b.PeakDownBps) b.PeakDownBps = b.LastDownBps;
                    if (b.LastUpBps > b.PeakUpBps) b.PeakUpBps = b.LastUpBps;
                    b.WindowDownBytes = 0;
                    b.WindowUpBytes = 0;
                    b.WindowStartUtc = nowUtc;
                }
                else if ((nowUtc - b.LastActivityUtc).TotalSeconds > 2.5)
                {
                    b.LastDownBps = 0;
                    b.LastUpBps = 0;
                }

                int[] pids = [.. b.ActivePids];
                bool suspended = isAnyPidSuspended != null && pids.Length > 0 && isAnyPidSuspended(pids);
                bool blocked = isRowBlocked != null && isRowBlocked(b.ExecutablePath, b.HostedServiceName);

                rows.Add(new PerAppTrafficRow(
                    b.GroupKey,
                    b.DisplayName,
                    b.ExeName,
                    b.ExecutablePath,
                    b.HostedServiceName,
                    b.CompanyName,
                    b.InitiatedBySummary,
                    b.OriginCategory,
                    b.LastDownBps,
                    b.LastUpBps,
                    b.PeakDownBps,
                    b.PeakUpBps,
                    b.TotalDownBytes,
                    b.TotalUpBytes,
                    b.PacketCount,
                    b.FirstActivityUtc,
                    b.LastActivityUtc,
                    pids,
                    suspended,
                    blocked,
                    b.ConnectionCount));
            }
        }

        return rows
            .OrderByDescending(r => r.TotalBytesPerSec)
            .ThenByDescending(r => r.TotalBytes)
            .ToList();
    }

    public string GetTopActiveAppSummary(bool useBitsPerSecond = false)
    {
        var top = GetSnapshot().FirstOrDefault(r => r.TotalBytesPerSec >= NetworkFormatHelper.BytesPerKb);
        if (top == null) return string.Empty;
        string speed = NetworkFormatHelper.FormatSpeed(top.TotalBytesPerSec, useBitsPerSecond);
        return $"{top.DisplayName} ({speed})";
    }

    public static void ExportToCsv(string filePath, IReadOnlyList<PerAppTrafficRow> rows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new StringBuilder();
        sb.AppendLine("AppName,ExecutablePath,HostedService,Company,InitiatedBy,OriginCategory,DownBytesPerSec,UpBytesPerSec,TotalDownloadBytes,TotalUploadBytes,TotalBytes,Packets,FirstActivityUtc,LastActivityUtc");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",",
                BenchmarkLogger.EscapeCsv(r.DisplayName),
                BenchmarkLogger.EscapeCsv(r.ExecutablePath),
                BenchmarkLogger.EscapeCsv(r.HostedServiceName),
                BenchmarkLogger.EscapeCsv(r.CompanyName),
                BenchmarkLogger.EscapeCsv(r.InitiatedBySummary),
                BenchmarkLogger.EscapeCsv(r.OriginCategory),
                r.DownloadBytesPerSec.ToString("F0", CultureInfo.InvariantCulture),
                r.UploadBytesPerSec.ToString("F0", CultureInfo.InvariantCulture),
                r.TotalDownloadBytes.ToString(CultureInfo.InvariantCulture),
                r.TotalUploadBytes.ToString(CultureInfo.InvariantCulture),
                r.TotalBytes.ToString(CultureInfo.InvariantCulture),
                r.PacketCount.ToString(CultureInfo.InvariantCulture),
                r.FirstActivityUtc.ToString("O", CultureInfo.InvariantCulture),
                r.LastActivityUtc.ToString("O", CultureInfo.InvariantCulture)));
        }

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    internal static (string GroupKey, string DisplayName) ComputeGroupKeyAndDisplayName(ProcessOriginInfo origin)
    {
        string exeName = string.IsNullOrWhiteSpace(origin.ProcessName) ? $"PID {origin.Pid}" : origin.ProcessName;

        // Split svchost.exe by hosted Windows Service name so Windows Update / Delivery Optimization stand out cleanly!
        if (exeName.Equals("svchost", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(origin.HostedServiceName))
            {
                return ($"svchost::{origin.HostedServiceName}", $"svchost — {origin.HostedServiceName}");
            }
            return ($"svchost::pid_{origin.Pid}", $"svchost (PID {origin.Pid})");
        }

        string key = !string.IsNullOrWhiteSpace(origin.ExecutablePath)
            ? origin.ExecutablePath
            : exeName;
        return (key, exeName);
    }

    internal void RecordTrafficEvent(
        int pid,
        long bytes,
        bool isUpload,
        bool isLoopback,
        DateTime utcNow,
        ProcessOriginInfo? originOverride = null)
    {
        if (bytes <= 0) return;
        if (_excludeLocalhost && isLoopback) return;

        var origin = originOverride ?? _originResolver.Resolve(pid);
        var (groupKey, displayName) = ComputeGroupKeyAndDisplayName(origin);

        lock (_dataLock)
        {
            if (!_buckets.TryGetValue(groupKey, out var b))
            {
                b = new AppBucket
                {
                    GroupKey = groupKey,
                    DisplayName = displayName,
                    ExeName = origin.ProcessName,
                    ExecutablePath = origin.ExecutablePath,
                    HostedServiceName = origin.HostedServiceName,
                    CompanyName = origin.CompanyName,
                    InitiatedBySummary = origin.InitiatedBySummary,
                    OriginCategory = origin.OriginCategory,
                    FirstActivityUtc = utcNow,
                    LastActivityUtc = utcNow,
                    WindowStartUtc = utcNow
                };
                _buckets[groupKey] = b;
            }

            if (pid > 0) b.ActivePids.Add(pid);
            if (isUpload)
            {
                b.TotalUpBytes += bytes;
                b.WindowUpBytes += bytes;
            }
            else
            {
                b.TotalDownBytes += bytes;
                b.WindowDownBytes += bytes;
            }
            b.PacketCount++;
            b.LastActivityUtc = utcNow;
            _dirty = true;
            if ((utcNow - _lastFlushUtc).TotalSeconds >= 30.0)
            {
                FlushLocked();
            }
        }
    }

    internal void RecordConnectionEvent(
        int pid,
        bool isLoopback,
        DateTime utcNow,
        ProcessOriginInfo? originOverride = null)
    {
        if (_excludeLocalhost && isLoopback) return;

        var origin = originOverride ?? _originResolver.Resolve(pid);
        var (groupKey, displayName) = ComputeGroupKeyAndDisplayName(origin);

        lock (_dataLock)
        {
            if (!_buckets.TryGetValue(groupKey, out var b))
            {
                b = new AppBucket
                {
                    GroupKey = groupKey,
                    DisplayName = displayName,
                    ExeName = origin.ProcessName,
                    ExecutablePath = origin.ExecutablePath,
                    HostedServiceName = origin.HostedServiceName,
                    CompanyName = origin.CompanyName,
                    InitiatedBySummary = origin.InitiatedBySummary,
                    OriginCategory = origin.OriginCategory,
                    FirstActivityUtc = utcNow,
                    LastActivityUtc = utcNow,
                    WindowStartUtc = utcNow
                };
                _buckets[groupKey] = b;
            }

            if (pid > 0) b.ActivePids.Add(pid);
            b.ConnectionCount++;
            b.LastActivityUtc = utcNow;
            _dirty = true;
        }

        try { _onConnectionEvent?.Invoke(utcNow.ToLocalTime()); } catch { }
    }

    private void LoadPersisted()
    {
        if (string.IsNullOrWhiteSpace(_persistFilePath)) return;
        lock (_dataLock)
        {
            try
            {
                if (!File.Exists(_persistFilePath)) return;
                string json = File.ReadAllText(_persistFilePath, Encoding.UTF8);
                var list = JsonSerializer.Deserialize<List<PersistedPerAppBucket>>(json, JsonOptions);
                if (list == null) return;

                DateTime nowUtc = DateTime.UtcNow;
                foreach (var item in list)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.GroupKey)) continue;
                    _buckets[item.GroupKey] = new AppBucket
                    {
                        GroupKey = item.GroupKey,
                        DisplayName = item.DisplayName ?? item.GroupKey,
                        ExeName = item.ExeName ?? string.Empty,
                        ExecutablePath = item.ExecutablePath ?? string.Empty,
                        HostedServiceName = item.HostedServiceName ?? string.Empty,
                        CompanyName = item.CompanyName ?? string.Empty,
                        InitiatedBySummary = item.InitiatedBySummary ?? string.Empty,
                        OriginCategory = item.OriginCategory ?? string.Empty,
                        TotalDownBytes = Math.Max(0, item.TotalDownBytes),
                        TotalUpBytes = Math.Max(0, item.TotalUpBytes),
                        PeakDownBps = double.IsFinite(item.PeakDownBps) ? Math.Max(0, item.PeakDownBps) : 0,
                        PeakUpBps = double.IsFinite(item.PeakUpBps) ? Math.Max(0, item.PeakUpBps) : 0,
                        PacketCount = Math.Max(0, item.PacketCount),
                        ConnectionCount = Math.Max(0, item.ConnectionCount),
                        FirstActivityUtc = item.FirstActivityUtc == default ? nowUtc : item.FirstActivityUtc,
                        LastActivityUtc = item.LastActivityUtc == default ? nowUtc : item.LastActivityUtc,
                        WindowStartUtc = nowUtc
                    };
                }
            }
            catch { }
        }
    }

    private void FlushLocked()
    {
        if (!_dirty || string.IsNullOrWhiteSpace(_persistFilePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(_persistFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var snapshot = _buckets.Values
                .OrderByDescending(b => b.TotalDownBytes + b.TotalUpBytes)
                .Take(300)
                .Select(b => new PersistedPerAppBucket
                {
                    GroupKey = b.GroupKey,
                    DisplayName = b.DisplayName,
                    ExeName = b.ExeName,
                    ExecutablePath = b.ExecutablePath,
                    HostedServiceName = b.HostedServiceName,
                    CompanyName = b.CompanyName,
                    InitiatedBySummary = b.InitiatedBySummary,
                    OriginCategory = b.OriginCategory,
                    TotalDownBytes = b.TotalDownBytes,
                    TotalUpBytes = b.TotalUpBytes,
                    PeakDownBps = b.PeakDownBps,
                    PeakUpBps = b.PeakUpBps,
                    PacketCount = b.PacketCount,
                    ConnectionCount = b.ConnectionCount,
                    FirstActivityUtc = b.FirstActivityUtc,
                    LastActivityUtc = b.LastActivityUtc
                })
                .ToList();

            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            string tmp = $"{_persistFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, _persistFilePath, overwrite: true);
                _dirty = false;
                _lastFlushUtc = DateTime.UtcNow;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    private void ProcessEvents(TraceEventSession session)
    {
        try
        {
            using var source = session.Source;
            source.Dynamic.All += data =>
            {
                if (!_isRunning) return;

                int id = (int)data.ID;

                // TCP Connect / Accept connection events (IPv4: 12/15, IPv6: 28/31)
                if (id is 12 or 15 or 28 or 31)
                {
                    int connPid = (int)ReadPayloadLong(data, "PID");
                    if (connPid <= 0) connPid = data.ProcessID;
                    bool connLoopback = _excludeLocalhost && IsLoopbackEvent(data);
                    RecordConnectionEvent(connPid, connLoopback, DateTime.UtcNow);
                    return;
                }

                bool isUpload;
                // Microsoft-Windows-Kernel-Network data-transfer Event IDs:
                // 10=TCPv4 Send, 11=TCPv4 Recv, 26=TCPv6 Send, 27=TCPv6 Recv,
                // 42=UDPv4 Send, 43=UDPv4 Recv, 58=UDPv6 Send, 59=UDPv6 Recv
                if (id is 10 or 26 or 42 or 58)
                {
                    isUpload = true;
                }
                else if (id is 11 or 27 or 43 or 59)
                {
                    isUpload = false;
                }
                else
                {
                    return;
                }

                long size = ReadPayloadLong(data, "size");
                if (size <= 0) return;

                int pid = (int)ReadPayloadLong(data, "PID");
                if (pid <= 0) pid = data.ProcessID;

                bool isLoopback = _excludeLocalhost && IsLoopbackEvent(data);
                RecordTrafficEvent(pid, size, isUpload, isLoopback, DateTime.UtcNow);
            };
            source.Process();
        }
        catch { }
    }

    private static long ReadPayloadLong(TraceEvent data, string fieldName)
    {
        try
        {
            int idx = data.PayloadIndex(fieldName);
            if (idx < 0) return 0;
            object? val = data.PayloadValue(idx);
            return val switch
            {
                int i => i,
                uint u => u,
                long l => l,
                ulong ul => (long)Math.Min(ul, long.MaxValue),
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsLoopbackEvent(TraceEvent data)
    {
        try
        {
            return IsPayloadIpLoopback(data, "daddr") || IsPayloadIpLoopback(data, "saddr");
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPayloadIpLoopback(TraceEvent data, string fieldName)
    {
        int idx = data.PayloadIndex(fieldName);
        if (idx < 0) return false;
        object? val = data.PayloadValue(idx);
        if (val is IPAddress ip) return IPAddress.IsLoopback(ip);
        if (val is uint ipv4) return (ipv4 & 0xFF) == 127;
        if (val is int ipv4Signed) return (ipv4Signed & 0xFF) == 127;
        if (val is byte[] bytes && (bytes.Length == 4 || bytes.Length == 16))
        {
            return IPAddress.IsLoopback(new IPAddress(bytes));
        }
        return false;
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Pause();
    }

    private sealed class AppBucket
    {
        public string GroupKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ExeName { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public string HostedServiceName { get; set; } = string.Empty;
        public string CompanyName { get; set; } = string.Empty;
        public string InitiatedBySummary { get; set; } = string.Empty;
        public string OriginCategory { get; set; } = string.Empty;
        public long TotalDownBytes { get; set; }
        public long TotalUpBytes { get; set; }
        public long WindowDownBytes { get; set; }
        public long WindowUpBytes { get; set; }
        public double LastDownBps { get; set; }
        public double LastUpBps { get; set; }
        public double PeakDownBps { get; set; }
        public double PeakUpBps { get; set; }
        public long PacketCount { get; set; }
        public long ConnectionCount { get; set; }
        public DateTime FirstActivityUtc { get; set; }
        public DateTime LastActivityUtc { get; set; }
        public DateTime WindowStartUtc { get; set; }
        public HashSet<int> ActivePids { get; } = [];
    }
}
