using System.Globalization;
using System.Text;
using System.Text.Json;
using NOXtuner.CrossPlatform.Models;

namespace NOXtuner.CrossPlatform.Services;

/// <summary>
/// Cross-platform persistent network speed &amp; traffic tracker (Windows, macOS, Linux).
/// Uses Decimal SI units (1 MB = 1,000 KB) and persists Session, Today, Month, All-Time,
/// Hourly (168h), Daily (365d), Weekly (aggregated), and Monthly (24m) usage across restarts.
/// </summary>
public sealed class CrossPlatformNetworkTracker : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private sealed class BucketRecord
    {
        public string Key { get; set; } = string.Empty;
        public long Down { get; set; }
        public long Up { get; set; }
        public long Conns { get; set; }
    }

    private sealed class PersistedData
    {
        public string TodayKey { get; set; } = string.Empty;
        public string MonthKey { get; set; } = string.Empty;
        public long SessionDown { get; set; }
        public long SessionUp { get; set; }
        public double PeakDownBps { get; set; }
        public double PeakUpBps { get; set; }
        public long TodayDown { get; set; }
        public long TodayUp { get; set; }
        public long MonthDown { get; set; }
        public long MonthUp { get; set; }
        public long AllTimeDown { get; set; }
        public long AllTimeUp { get; set; }
        public List<BucketRecord> Hourly { get; set; } = [];
        public List<BucketRecord> Daily { get; set; } = [];
        public List<BucketRecord> Monthly { get; set; } = [];
    }

    private readonly string _filePath;
    private readonly object _lock = new();
    private PersistedData _data = new();
    private long _prevRx = -1;
    private long _prevTx = -1;
    private DateTime _prevSampleUtc = DateTime.MinValue;
    private double _downBps;
    private double _upBps;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private bool _dirty;

    public CrossPlatformNetworkTracker(string? configDirectory = null)
    {
        string dir = string.IsNullOrWhiteSpace(configDirectory)
            ? SystemPlatformProvider.GetDefaultConfigDirectory()
            : configDirectory;
        _filePath = Path.Combine(dir, "cross_traffic_stats.json");
        Load();
    }

    public CrossPlatformNetworkSnapshot Sample(SystemPlatformProvider provider)
    {
        if (!provider.TryReadTotalNetworkBytes(out long rx, out long tx))
        {
            return GetSnapshot();
        }

        DateTime nowUtc = DateTime.UtcNow;
        long dRx = 0, dTx = 0;
        double dt = 0;
        bool hasBase = false;

        lock (_lock)
        {
            if (_prevRx >= 0 && _prevTx >= 0 && _prevSampleUtc != DateTime.MinValue)
            {
                dt = (nowUtc - _prevSampleUtc).TotalSeconds;
                if (dt >= 0.25 && rx >= _prevRx && tx >= _prevTx)
                {
                    dRx = rx - _prevRx;
                    dTx = tx - _prevTx;
                    hasBase = true;
                }
            }
            _prevRx = rx;
            _prevTx = tx;
            _prevSampleUtc = nowUtc;
        }

        if (hasBase)
        {
            ApplyDelta(dRx, dTx, dt, DateTime.Now, SystemPlatformProvider.GetActiveTcpConnectionCount());
        }

        lock (_lock)
        {
            if (_dirty && (nowUtc - _lastFlushUtc).TotalSeconds >= 25.0)
            {
                FlushLocked();
            }
        }

        return GetSnapshot();
    }

    public void ApplyDelta(long deltaRx, long deltaTx, double elapsedSeconds, DateTime localNow, long observedConnections = 0)
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(localNow);

            long rx = Math.Max(0, deltaRx);
            long tx = Math.Max(0, deltaTx);

            if (elapsedSeconds >= 0.25 && double.IsFinite(elapsedSeconds))
            {
                _downBps = rx / elapsedSeconds;
                _upBps = tx / elapsedSeconds;
                if (_downBps > _data.PeakDownBps) { _data.PeakDownBps = _downBps; _dirty = true; }
                if (_upBps > _data.PeakUpBps) { _data.PeakUpBps = _upBps; _dirty = true; }
            }

            string hourKey = localNow.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture);
            string dateKey = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string monthKey = localNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

            if (rx > 0 || tx > 0 || observedConnections > 0)
            {
                _data.SessionDown += rx;
                _data.SessionUp += tx;
                _data.TodayDown += rx;
                _data.TodayUp += tx;
                _data.MonthDown += rx;
                _data.MonthUp += tx;
                _data.AllTimeDown += rx;
                _data.AllTimeUp += tx;

                UpsertBucket(_data.Hourly, hourKey, rx, tx, observedConnections);
                UpsertBucket(_data.Daily, dateKey, rx, tx, observedConnections);
                UpsertBucket(_data.Monthly, monthKey, rx, tx, observedConnections);
                TrimUnlocked();
                _dirty = true;
            }
        }
    }

    public CrossPlatformNetworkSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(DateTime.Now);
            return new CrossPlatformNetworkSnapshot(
                _downBps, _upBps, _data.PeakDownBps, _data.PeakUpBps,
                _data.SessionDown, _data.SessionUp,
                _data.TodayDown, _data.TodayUp,
                _data.MonthDown, _data.MonthUp,
                _data.AllTimeDown, _data.AllTimeUp);
        }
    }

    public IReadOnlyList<CrossPlatformPeriodBucket> GetPeriodHistory(CrossPlatformPeriodMode mode)
    {
        lock (_lock)
        {
            EnsureRolloverUnlocked(DateTime.Now);

            return mode switch
            {
                CrossPlatformPeriodMode.Hourly => _data.Hourly
                    .OrderByDescending(b => b.Key, StringComparer.Ordinal)
                    .Take(168)
                    .Select(b =>
                    {
                        string lbl = DateTime.TryParseExact(b.Key, "yyyy-MM-dd HH", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                            ? $"{dt:MMM dd}  {dt:HH}:00–{dt.AddHours(1):HH}:00"
                            : b.Key;
                        return new CrossPlatformPeriodBucket(b.Key, lbl, b.Down, b.Up, b.Conns);
                    })
                    .ToList(),

                CrossPlatformPeriodMode.Daily => _data.Daily
                    .OrderByDescending(b => b.Key, StringComparer.Ordinal)
                    .Take(90)
                    .Select(b =>
                    {
                        string lbl = DateTime.TryParseExact(b.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                            ? $"{b.Key} ({dt:ddd})"
                            : b.Key;
                        return new CrossPlatformPeriodBucket(b.Key, lbl, b.Down, b.Up, b.Conns);
                    })
                    .ToList(),

                CrossPlatformPeriodMode.Weekly => AggregateWeeklyUnlocked(),

                _ => _data.Monthly
                    .OrderByDescending(b => b.Key, StringComparer.Ordinal)
                    .Take(24)
                    .Select(b =>
                    {
                        string lbl = DateTime.TryParseExact(b.Key, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                            ? $"{dt:MMMM yyyy} ({b.Key})"
                            : b.Key;
                        return new CrossPlatformPeriodBucket(b.Key, lbl, b.Down, b.Up, b.Conns);
                    })
                    .ToList()
            };
        }
    }

    public void ResetSession()
    {
        lock (_lock)
        {
            _data.SessionDown = 0;
            _data.SessionUp = 0;
            _data.PeakDownBps = 0;
            _data.PeakUpBps = 0;
            _dirty = true;
            FlushLocked();
        }
    }

    public void Flush()
    {
        lock (_lock) FlushLocked();
    }

    private List<CrossPlatformPeriodBucket> AggregateWeeklyUnlocked()
    {
        var weeks = new Dictionary<string, (DateTime Start, long Down, long Up, long Conns)>(StringComparer.Ordinal);
        foreach (var d in _data.Daily)
        {
            if (!DateTime.TryParseExact(d.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) continue;
            int diff = ((int)dt.DayOfWeek + 6) % 7;
            var start = dt.Date.AddDays(-diff);
            string key = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (weeks.TryGetValue(key, out var cur))
                weeks[key] = (cur.Start, cur.Down + d.Down, cur.Up + d.Up, Math.Max(cur.Conns, d.Conns));
            else
                weeks[key] = (start, d.Down, d.Up, d.Conns);
        }

        return weeks
            .OrderByDescending(kv => kv.Key, StringComparer.Ordinal)
            .Take(52)
            .Select(kv => new CrossPlatformPeriodBucket(
                kv.Key,
                $"Week {kv.Value.Start:MMM dd} – {kv.Value.Start.AddDays(6):MMM dd, yyyy}",
                kv.Value.Down,
                kv.Value.Up,
                kv.Value.Conns))
            .ToList();
    }

    private static void UpsertBucket(List<BucketRecord> list, string key, long rx, long tx, long conns)
    {
        var b = list.FirstOrDefault(x => x.Key == key);
        if (b == null)
        {
            b = new BucketRecord { Key = key };
            list.Add(b);
        }
        b.Down += rx;
        b.Up += tx;
        if (conns > b.Conns) b.Conns = conns;
    }

    private void EnsureRolloverUnlocked(DateTime localNow)
    {
        string dateKey = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string monthKey = localNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        if (_data.TodayKey != dateKey)
        {
            _data.TodayKey = dateKey;
            var ex = _data.Daily.FirstOrDefault(d => d.Key == dateKey);
            _data.TodayDown = ex?.Down ?? 0;
            _data.TodayUp = ex?.Up ?? 0;
            _dirty = true;
        }
        if (_data.MonthKey != monthKey)
        {
            _data.MonthKey = monthKey;
            var ex = _data.Monthly.FirstOrDefault(m => m.Key == monthKey);
            _data.MonthDown = ex?.Down ?? _data.TodayDown;
            _data.MonthUp = ex?.Up ?? _data.TodayUp;
            _dirty = true;
        }
    }

    private void TrimUnlocked()
    {
        if (_data.Hourly.Count > 168) _data.Hourly = _data.Hourly.OrderByDescending(x => x.Key, StringComparer.Ordinal).Take(168).ToList();
        if (_data.Daily.Count > 365) _data.Daily = _data.Daily.OrderByDescending(x => x.Key, StringComparer.Ordinal).Take(365).ToList();
        if (_data.Monthly.Count > 24) _data.Monthly = _data.Monthly.OrderByDescending(x => x.Key, StringComparer.Ordinal).Take(24).ToList();
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var loaded = JsonSerializer.Deserialize<PersistedData>(File.ReadAllText(_filePath, Encoding.UTF8), JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Hourly ??= [];
                        loaded.Daily ??= [];
                        loaded.Monthly ??= [];
                        _data = loaded;
                    }
                }
            }
            catch
            {
                _data = new PersistedData();
            }
            EnsureRolloverUnlocked(DateTime.Now);
        }
    }

    private void FlushLocked()
    {
        if (!_dirty) return;
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = $"{_filePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_data, JsonOptions), Encoding.UTF8);
            File.Move(tmp, _filePath, overwrite: true);
            _dirty = false;
            _lastFlushUtc = DateTime.UtcNow;
        }
        catch { }
    }

    public void Dispose() => Flush();
}
