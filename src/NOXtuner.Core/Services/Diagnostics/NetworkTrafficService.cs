using System.Net.NetworkInformation;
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
            new("ALL", "All Active Adapters", "Combined Wi-Fi + Ethernet", true)
        };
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
            long capBytes = (long)(_dailyCapGb * 1024.0 * 1024.0 * 1024.0);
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
                long capBytes = (long)(_dailyCapGb * 1024.0 * 1024.0 * 1024.0);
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

    private static bool TryReadAdapterBytes(string adapterId, out long rx, out long tx)
    {
        rx = 0;
        tx = 0;
        bool all = string.IsNullOrWhiteSpace(adapterId) || adapterId.Equals("ALL", StringComparison.OrdinalIgnoreCase);
        bool matchedAny = false;

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }
                if (all)
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                }
                else if (!ni.Id.Equals(adapterId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var stats = ni.GetIPStatistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                    matchedAny = true;
                }
                catch { }
            }
        }
        catch { }

        return matchedAny;
    }

    private static string ResolveAdapterName(string adapterId)
    {
        if (string.IsNullOrWhiteSpace(adapterId) || adapterId.Equals("ALL", StringComparison.OrdinalIgnoreCase))
        {
            return "All Active Adapters";
        }
        try
        {
            var ni = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Id.Equals(adapterId, StringComparison.OrdinalIgnoreCase));
            return ni?.Name ?? adapterId;
        }
        catch
        {
            return adapterId;
        }
    }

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
