using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Diagnostics;

/// <summary>
/// Tracks live 64-bit interface Upload/Download speeds and persistent Session, Today,
/// 30-Day, Monthly, and All-Time total network traffic with optional Daily Data Cap alerts.
/// </summary>
public sealed class NetworkTrafficService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _statsFilePath;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    private PersistedTrafficStats _persisted = new();
    private string _selectedAdapterId = "ALL";
    private string _selectedAdapterName = "All Active Adapters";
    private bool _dailyCapAlertEnabled;
    private double _dailyCapGb = 10.0;
    private string _capAlertedDateKey = string.Empty;

    private long _prevRxBytes = -1;
    private long _prevTxBytes = -1;
    private DateTime _prevSampleUtc = DateTime.MinValue;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private bool _dirty;

    private double _downBps;
    private double _upBps;
    private double _peakDownBps;
    private double _peakUpBps;
    private long _sessionDownBytes;
    private long _sessionUpBytes;

    private volatile bool _paused;
    private int _disposed;

    public event Action<long, double>? DailyCapExceeded;

    public bool Paused
    {
        get => _paused;
        set
        {
            lock (_lock)
            {
                if (value && !_paused)
                {
                    ResetBaselinesUnlocked();
                    _downBps = 0;
                    _upBps = 0;
                }
                _paused = value;
            }
        }
    }

    public NetworkTrafficService(string configDirectory, NetworkMonitorConfig? initialConfig = null, bool startBackgroundLoop = true)
    {
        _statsFilePath = Path.Combine(configDirectory, "traffic_stats.json");
        LoadPersisted();
        if (initialConfig != null)
        {
            ApplyConfig(initialConfig);
        }

        _loopTask = startBackgroundLoop ? Task.Run(LoopAsync) : Task.CompletedTask;
    }

    public void ApplyConfig(NetworkMonitorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_lock)
        {
            string nextAdapter = string.IsNullOrWhiteSpace(config.SelectedAdapterId) ? "ALL" : config.SelectedAdapterId.Trim();
            if (!nextAdapter.Equals(_selectedAdapterId, StringComparison.OrdinalIgnoreCase))
            {
                _selectedAdapterId = nextAdapter;
                _selectedAdapterName = ResolveAdapterName(nextAdapter);
                ResetBaselinesUnlocked();
                _downBps = 0;
                _upBps = 0;
            }
            _dailyCapAlertEnabled = config.DailyCapAlertEnabled;
            _dailyCapGb = double.IsFinite(config.DailyCapGb) ? Math.Clamp(config.DailyCapGb, 0.1, 10_000.0) : 10.0;
        }
    }

    public static IReadOnlyList<NetworkAdapterOption> ListAdapters()
    {
        var list = new List<NetworkAdapterOption>
        {
            new("ALL", "All Active Adapters", "Physical Wi-Fi & Ethernet (No NDIS Filter Duplication)", true)
        };

        var rows = ReadAllIfRows();
        if (rows.Count > 0)
        {
            foreach (var r in rows)
            {
                if (r.IsFilter || r.Type is IfTypeLoopback or IfTypeTunnel) continue;
                bool isUp = r.OperStatus == IfOperStatusUp;
                string id = r.InterfaceGuid.ToString("B").ToUpperInvariant();
                string name = string.IsNullOrWhiteSpace(r.Alias) ? r.Description : r.Alias;
                list.Add(new NetworkAdapterOption(id, name, r.Description, isUp));
            }
            return list;
        }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }
                bool isUp = ni.OperationalStatus == OperationalStatus.Up;
                list.Add(new NetworkAdapterOption(ni.Id, ni.Name, ni.Description, isUp));
            }
        }
        catch { }
        return list;
    }

    public NetworkSpeedSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(DateTime.Now);
            long capBytes = (long)(_dailyCapGb * NetworkFormatHelper.BytesPerGb);
            bool capExceeded = _dailyCapAlertEnabled && (_persisted.TodayDownloadBytes + _persisted.TodayUploadBytes) >= capBytes;
            return new NetworkSpeedSnapshot(
                _selectedAdapterId,
                _selectedAdapterName,
                _downBps,
                _upBps,
                _peakDownBps,
                _peakUpBps,
                _sessionDownBytes,
                _sessionUpBytes,
                _persisted.TodayDownloadBytes,
                _persisted.TodayUploadBytes,
                _persisted.MonthDownloadBytes,
                _persisted.MonthUploadBytes,
                _persisted.AllTimeDownloadBytes,
                _persisted.AllTimeUploadBytes,
                capExceeded);
        }
    }

    public IReadOnlyList<DailyTrafficEntry> GetDailyHistory()
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(DateTime.Now);
            return _persisted.DailyHistory
                .Select(d => new DailyTrafficEntry
                {
                    DateKey = d.DateKey,
                    DownloadBytes = d.DownloadBytes,
                    UploadBytes = d.UploadBytes
                })
                .OrderByDescending(d => d.DateKey, StringComparer.Ordinal)
                .ToList();
        }
    }

    public void ResetSession()
    {
        lock (_lock)
        {
            _sessionDownBytes = 0;
            _sessionUpBytes = 0;
            _peakDownBps = 0;
            _peakUpBps = 0;
        }
    }

    public void ResetToday()
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(DateTime.Now);
            _persisted.TodayDownloadBytes = 0;
            _persisted.TodayUploadBytes = 0;
            _capAlertedDateKey = string.Empty;
            var todayEntry = _persisted.DailyHistory.FirstOrDefault(d => d.DateKey == _persisted.TodayDateKey);
            if (todayEntry != null)
            {
                todayEntry.DownloadBytes = 0;
                todayEntry.UploadBytes = 0;
            }
            _dirty = true;
            FlushLocked();
        }
    }

    internal bool ApplyDelta(long deltaRxBytes, long deltaTxBytes, double elapsedSeconds, DateTime localNow)
    {
        bool triggerCapAlert = false;
        long todayTotalForAlert = 0;
        double capGbForAlert = 0;

        lock (_lock)
        {
            EnsureRolloverUnlocked(localNow);

            long rx = Math.Max(0L, deltaRxBytes);
            long tx = Math.Max(0L, deltaTxBytes);

            if (elapsedSeconds >= 0.25 && double.IsFinite(elapsedSeconds))
            {
                _downBps = rx / elapsedSeconds;
                _upBps = tx / elapsedSeconds;
                if (_downBps > _peakDownBps) _peakDownBps = _downBps;
                if (_upBps > _peakUpBps) _peakUpBps = _upBps;
            }

            if (rx > 0 || tx > 0)
            {
                _sessionDownBytes += rx;
                _sessionUpBytes += tx;
                _persisted.TodayDownloadBytes += rx;
                _persisted.TodayUploadBytes += tx;
                _persisted.MonthDownloadBytes += rx;
                _persisted.MonthUploadBytes += tx;
                _persisted.AllTimeDownloadBytes += rx;
                _persisted.AllTimeUploadBytes += tx;

                var todayEntry = _persisted.DailyHistory.FirstOrDefault(d => d.DateKey == _persisted.TodayDateKey);
                if (todayEntry == null)
                {
                    todayEntry = new DailyTrafficEntry { DateKey = _persisted.TodayDateKey };
                    _persisted.DailyHistory.Add(todayEntry);
                }
                todayEntry.DownloadBytes = _persisted.TodayDownloadBytes;
                todayEntry.UploadBytes = _persisted.TodayUploadBytes;
                TrimHistoryUnlocked();
                _dirty = true;
            }

            if (_dailyCapAlertEnabled && _capAlertedDateKey != _persisted.TodayDateKey)
            {
                long capBytes = (long)(_dailyCapGb * NetworkFormatHelper.BytesPerGb);
                long todayTotal = _persisted.TodayDownloadBytes + _persisted.TodayUploadBytes;
                if (todayTotal >= capBytes)
                {
                    _capAlertedDateKey = _persisted.TodayDateKey;
                    triggerCapAlert = true;
                    todayTotalForAlert = todayTotal;
                    capGbForAlert = _dailyCapGb;
                }
            }
        }

        if (triggerCapAlert)
        {
            try { DailyCapExceeded?.Invoke(todayTotalForAlert, capGbForAlert); } catch { }
        }
        return triggerCapAlert;
    }

    public void Flush()
    {
        lock (_lock)
        {
            FlushLocked();
        }
    }

    private void SampleOnce()
    {
        string adapterId;
        lock (_lock)
        {
            if (_paused) return;
            adapterId = _selectedAdapterId;
        }

        if (!TryReadAdapterBytes(adapterId, out long rx, out long tx))
        {
            return;
        }

        long deltaRx = 0;
        long deltaTx = 0;
        double dt = 0;
        bool hasBaseline = false;

        lock (_lock)
        {
            if (_paused || !adapterId.Equals(_selectedAdapterId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DateTime nowUtc = DateTime.UtcNow;
            if (_prevRxBytes >= 0 && _prevTxBytes >= 0 && _prevSampleUtc != DateTime.MinValue)
            {
                dt = (nowUtc - _prevSampleUtc).TotalSeconds;
                if (dt >= 0.25 && rx >= _prevRxBytes && tx >= _prevTxBytes)
                {
                    deltaRx = rx - _prevRxBytes;
                    deltaTx = tx - _prevTxBytes;
                    hasBaseline = true;
                }
            }

            _prevRxBytes = rx;
            _prevTxBytes = tx;
            _prevSampleUtc = nowUtc;
        }

        if (hasBaseline)
        {
            ApplyDelta(deltaRx, deltaTx, dt, DateTime.Now);
        }

        lock (_lock)
        {
            if (_dirty && (DateTime.UtcNow - _lastFlushUtc).TotalSeconds >= 30.0)
            {
                FlushLocked();
            }
        }
    }

    private const uint IfOperStatusUp = 1;
    private const uint IfTypeLoopback = 24;
    private const uint IfTypeTunnel = 131;

    internal static bool ShouldIncludeInAllAdapters(uint operStatus, uint ifType, byte flags, bool hasAnyHardwareAdapter)
    {
        if (operStatus != IfOperStatusUp) return false;
        if (ifType is IfTypeLoopback or IfTypeTunnel) return false;

        bool isHardware = (flags & 0x01) != 0;
        bool isFilter = (flags & 0x02) != 0;
        if (isFilter) return false; // Never sum NDIS LightWeight Filters (WFP, QoS, Killer LWF, etc.) — they duplicate physical NIC bytes!

        return hasAnyHardwareAdapter ? isHardware : true;
    }

    internal static bool TryReadAdapterBytes(string adapterId, out long rx, out long tx)
    {
        rx = 0;
        tx = 0;
        bool all = string.IsNullOrWhiteSpace(adapterId) || adapterId.Equals("ALL", StringComparison.OrdinalIgnoreCase);

        var rows = ReadAllIfRows();
        if (rows.Count > 0)
        {
            bool hasAnyHwUp = rows.Any(r =>
                r.OperStatus == IfOperStatusUp &&
                r.Type is not IfTypeLoopback and not IfTypeTunnel &&
                r.IsHardware &&
                !r.IsFilter);

            ulong totalRx = 0;
            ulong totalTx = 0;
            bool matchedAny = false;

            foreach (var r in rows)
            {
                if (all)
                {
                    if (!ShouldIncludeInAllAdapters(r.OperStatus, r.Type, r.Flags, hasAnyHwUp)) continue;
                }
                else
                {
                    if (r.IsFilter) continue;
                    string guidB = r.InterfaceGuid.ToString("B");
                    string guidD = r.InterfaceGuid.ToString("D");
                    if (!adapterId.Equals(guidB, StringComparison.OrdinalIgnoreCase) &&
                        !adapterId.Equals(guidD, StringComparison.OrdinalIgnoreCase) &&
                        !adapterId.Equals(r.Alias, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                totalRx += r.InOctets;
                totalTx += r.OutOctets;
                matchedAny = true;
            }

            if (matchedAny)
            {
                rx = (long)Math.Min(totalRx, (ulong)long.MaxValue);
                tx = (long)Math.Min(totalTx, (ulong)long.MaxValue);
                return true;
            }
        }

        return false;
    }

    private static string ResolveAdapterName(string adapterId)
    {
        if (string.IsNullOrWhiteSpace(adapterId) || adapterId.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            return "All Active Adapters";
        }
        try
        {
            var rows = ReadAllIfRows();
            var match = rows.FirstOrDefault(r => !r.IsFilter &&
                (adapterId.Equals(r.InterfaceGuid.ToString("B"), StringComparison.OrdinalIgnoreCase) ||
                 adapterId.Equals(r.InterfaceGuid.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                 adapterId.Equals(r.Alias, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrWhiteSpace(match.Alias)) return match.Alias;
            if (!string.IsNullOrWhiteSpace(match.Description)) return match.Description;
        }
        catch { }
        return adapterId;
    }

    private readonly record struct IfRowSummary(
        Guid InterfaceGuid,
        string Alias,
        string Description,
        uint Type,
        uint OperStatus,
        byte Flags,
        ulong InOctets,
        ulong OutOctets)
    {
        public bool IsHardware => (Flags & 0x01) != 0;
        public bool IsFilter => (Flags & 0x02) != 0;
    }

    private static List<IfRowSummary> ReadAllIfRows()
    {
        var list = new List<IfRowSummary>();
        if (GetIfTable2(out IntPtr tablePtr) != 0 || tablePtr == IntPtr.Zero)
        {
            return list;
        }

        try
        {
            int count = Marshal.ReadInt32(tablePtr);
            IntPtr rowPtr = IntPtr.Add(tablePtr, 8); // MIB_IF_TABLE2: ULONG NumEntries + 4-byte x64 alignment pad before MIB_IF_ROW2[0]
            int rowSize = Marshal.SizeOf<MibIfRow2>();
            for (int i = 0; i < count; i++)
            {
                var r = Marshal.PtrToStructure<MibIfRow2>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                list.Add(new IfRowSummary(
                    r.InterfaceGuid,
                    r.Alias ?? string.Empty,
                    r.Description ?? string.Empty,
                    r.Type,
                    r.OperStatus,
                    r.InterfaceAndOperStatusFlags,
                    r.InOctets,
                    r.OutOctets));
            }
        }
        catch { }
        finally
        {
            FreeMibTable(tablePtr);
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MibIfRow2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Alias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Description;
        public uint PhysicalAddressLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PhysicalAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PermanentPhysicalAddress;
        public uint Mtu;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte InterfaceAndOperStatusFlags;
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed;
        public ulong ReceiveLinkSpeed;
        public ulong InOctets;
        public ulong InUcastPkts;
        public ulong InNUcastPkts;
        public ulong InDiscards;
        public ulong InErrors;
        public ulong InUnknownProtos;
        public ulong InUcastOctets;
        public ulong InMulticastOctets;
        public ulong InBroadcastOctets;
        public ulong OutOctets;
        public ulong OutUcastPkts;
        public ulong OutNUcastPkts;
        public ulong OutDiscards;
        public ulong OutErrors;
        public ulong OutUcastOctets;
        public ulong OutMulticastOctets;
        public ulong OutBroadcastOctets;
        public ulong OutQLen;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr ptr);

    private void ResetBaselinesUnlocked()
    {
        _prevRxBytes = -1;
        _prevTxBytes = -1;
        _prevSampleUtc = DateTime.MinValue;
    }

    private void EnsureRolloverUnlocked(DateTime localNow)
    {
        string dateKey = localNow.ToString("yyyy-MM-dd");
        string monthKey = localNow.ToString("yyyy-MM");

        if (_persisted.TodayDateKey != dateKey)
        {
            _persisted.TodayDateKey = dateKey;
            _persisted.TodayDownloadBytes = 0;
            _persisted.TodayUploadBytes = 0;
            _capAlertedDateKey = string.Empty;

            var existing = _persisted.DailyHistory.FirstOrDefault(d => d.DateKey == dateKey);
            if (existing != null)
            {
                _persisted.TodayDownloadBytes = Math.Max(0, existing.DownloadBytes);
                _persisted.TodayUploadBytes = Math.Max(0, existing.UploadBytes);
            }
            else
            {
                _persisted.DailyHistory.Add(new DailyTrafficEntry { DateKey = dateKey });
                TrimHistoryUnlocked();
            }
            _dirty = true;
        }

        if (_persisted.MonthKey != monthKey)
        {
            _persisted.MonthKey = monthKey;
            _persisted.MonthDownloadBytes = _persisted.TodayDownloadBytes;
            _persisted.MonthUploadBytes = _persisted.TodayUploadBytes;
            _dirty = true;
        }
    }

    private void TrimHistoryUnlocked()
    {
        if (_persisted.DailyHistory.Count <= 30) return;
        _persisted.DailyHistory = _persisted.DailyHistory
            .Where(d => d != null && !string.IsNullOrWhiteSpace(d.DateKey))
            .OrderByDescending(d => d.DateKey, StringComparer.Ordinal)
            .Take(30)
            .ToList();
    }

    private void LoadPersisted()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_statsFilePath))
                {
                    string json = File.ReadAllText(_statsFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<PersistedTrafficStats>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.DailyHistory ??= [];
                        loaded.DailyHistory.RemoveAll(d => d == null || string.IsNullOrWhiteSpace(d.DateKey));
                        loaded.TodayDownloadBytes = Math.Max(0, loaded.TodayDownloadBytes);
                        loaded.TodayUploadBytes = Math.Max(0, loaded.TodayUploadBytes);
                        loaded.MonthDownloadBytes = Math.Max(0, loaded.MonthDownloadBytes);
                        loaded.MonthUploadBytes = Math.Max(0, loaded.MonthUploadBytes);
                        loaded.AllTimeDownloadBytes = Math.Max(0, loaded.AllTimeDownloadBytes);
                        loaded.AllTimeUploadBytes = Math.Max(0, loaded.AllTimeUploadBytes);
                        _persisted = loaded;
                    }
                }
            }
            catch
            {
                _persisted = new PersistedTrafficStats();
            }

            EnsureRolloverUnlocked(DateTime.Now);
        }
    }

    private void FlushLocked()
    {
        if (!_dirty) return;
        try
        {
            string? dir = Path.GetDirectoryName(_statsFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(_persisted, JsonOptions);
            string tmp = $"{_statsFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, Encoding.UTF8))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, _statsFilePath, overwrite: true);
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

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_paused)
                {
                    SampleOnce();
                }
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _loopTask.Wait(1000); } catch { }
        lock (_lock)
        {
            FlushLocked();
        }
        try { _cts.Dispose(); } catch { }
    }
}
