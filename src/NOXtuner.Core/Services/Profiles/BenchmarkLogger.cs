using System.Globalization;
using System.Text;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Profiles;

public sealed record BenchmarkSummary(
    string FilePath,
    int SampleCount,
    double DurationSeconds,
    double AverageFps,
    double MinOnePercentLowFps,
    double AverageCpuTempC,
    double MaxCpuTempC,
    double AverageGpuTempC,
    double MaxGpuTempC,
    double AverageGpuPowerW);

public sealed record BenchmarkComparison(
    BenchmarkSummary Baseline,
    BenchmarkSummary Candidate,
    double DeltaAvgFps,
    double DeltaOnePctLow,
    double DeltaAvgGpuTempC,
    double DeltaMaxGpuTempC,
    double DeltaAvgCpuTempC,
    double DeltaAvgGpuPowerW);

public sealed class BenchmarkLogger : IDisposable
{
    private readonly string _benchmarksDir;
    private readonly object _lock = new();
    private StreamWriter? _writer;
    private volatile bool _isRecording;
    private string? _currentPath;
    private DateTime _startUtc;
    private int _sampleCount;
    private double _fpsSum;
    private int _fpsSamples;
    private double _minOnePctLow = double.MaxValue;
    private double _cpuTempSum;
    private int _cpuTempSamples;
    private double _maxCpuTemp;
    private double _gpuTempSum;
    private int _gpuTempSamples;
    private double _maxGpuTemp;
    private double _gpuPowerSum;
    private int _gpuPowerSamples;

    public bool IsRecording
    {
        get { lock (_lock) return _isRecording; }
    }

    public string? CurrentFilePath
    {
        get { lock (_lock) return _currentPath; }
    }

    public BenchmarkLogger(string benchmarksDirectory)
    {
        _benchmarksDir = benchmarksDirectory;
    }

    public string Start(string label = "session")
    {
        lock (_lock)
        {
            if (_isRecording && _currentPath != null)
            {
                return _currentPath;
            }

            Directory.CreateDirectory(_benchmarksDir);
            string safeLabel = string.Concat(label.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeLabel)) safeLabel = "session";

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string fileName = $"NOXToolkit_{safeLabel}_{stamp}.csv";
            string candidatePath = Path.Combine(_benchmarksDir, fileName);
            int suffix = 1;
            while (File.Exists(candidatePath))
            {
                candidatePath = Path.Combine(_benchmarksDir, $"NOXToolkit_{safeLabel}_{stamp}_{suffix++}.csv");
            }

            StreamWriter? writer = null;
            try
            {
                writer = new StreamWriter(candidatePath, append: false, Encoding.UTF8) { AutoFlush = false };
                writer.WriteLine("TimestampUtc,Process,FPS,OnePercentLowFps,FrameTimeMs,CpuClockMhz,CpuPowerW,CpuUsagePct,CpuTempC,GpuClockMhz,GpuPowerW,GpuUsagePct,GpuTempC,GpuFanPct,GpuFanRpm,VramUsedMb,RamUsedGb,ProcessRamMb");
                _writer = writer;
                _currentPath = candidatePath;
                writer = null;
            }
            finally
            {
                writer?.Dispose();
            }

            _startUtc = DateTime.UtcNow;
            _sampleCount = 0;
            _fpsSum = 0;
            _fpsSamples = 0;
            _minOnePctLow = double.MaxValue;
            _cpuTempSum = 0;
            _cpuTempSamples = 0;
            _maxCpuTemp = 0;
            _gpuTempSum = 0;
            _gpuTempSamples = 0;
            _maxGpuTemp = 0;
            _gpuPowerSum = 0;
            _gpuPowerSamples = 0;

            _isRecording = true;
            return _currentPath;
        }
    }

    public void Record(TelemetrySnapshot snapshot)
    {
        lock (_lock)
        {
            if (!_isRecording || _writer == null)
            {
                return;
            }

            var f = snapshot.Frame;
            var c = snapshot.Cpu;
            var g = snapshot.Gpu;
            var r = snapshot.Ram;

            string line = string.Join(",",
                snapshot.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                EscapeCsv(f.TargetProcessName),
                f.Fps.ToString("F1", CultureInfo.InvariantCulture),
                f.OnePercentLowFps.ToString("F1", CultureInfo.InvariantCulture),
                f.FrameTimeMs.ToString("F2", CultureInfo.InvariantCulture),
                c.ClockMhz.ToString("F0", CultureInfo.InvariantCulture),
                c.PowerWatts.ToString("F1", CultureInfo.InvariantCulture),
                c.UsagePercent.ToString("F1", CultureInfo.InvariantCulture),
                c.TempCelsius.ToString("F1", CultureInfo.InvariantCulture),
                g.ClockMhz.ToString("F0", CultureInfo.InvariantCulture),
                g.PowerWatts.ToString("F1", CultureInfo.InvariantCulture),
                g.UsagePercent.ToString("F1", CultureInfo.InvariantCulture),
                g.TempCelsius.ToString("F1", CultureInfo.InvariantCulture),
                g.FanPercent.ToString(CultureInfo.InvariantCulture),
                g.FanRpm.ToString(CultureInfo.InvariantCulture),
                g.VramUsedMb.ToString("F0", CultureInfo.InvariantCulture),
                r.UsedGb.ToString("F2", CultureInfo.InvariantCulture),
                r.ProcessRamMb.ToString("F1", CultureInfo.InvariantCulture));

            try
            {
                _writer.WriteLine(line);
                _sampleCount++;
                if ((_sampleCount % 10) == 0)
                {
                    _writer.Flush();
                }
            }
            catch
            {
                return;
            }

            if (f.Fps > 0)
            {
                _fpsSum += f.Fps;
                _fpsSamples++;
            }
            if (f.OnePercentLowFps > 0 && f.OnePercentLowFps < _minOnePctLow)
            {
                _minOnePctLow = f.OnePercentLowFps;
            }
            if (c.HasTempSensor)
            {
                _cpuTempSum += c.TempCelsius;
                _cpuTempSamples++;
                if (c.TempCelsius > _maxCpuTemp) _maxCpuTemp = c.TempCelsius;
            }
            if (g.HasTempSensor)
            {
                _gpuTempSum += g.TempCelsius;
                _gpuTempSamples++;
                if (g.TempCelsius > _maxGpuTemp) _maxGpuTemp = g.TempCelsius;
            }
            if (g.HasPowerSensor)
            {
                _gpuPowerSum += g.PowerWatts;
                _gpuPowerSamples++;
            }
        }
    }

    public BenchmarkSummary? Stop()
    {
        lock (_lock)
        {
            if (!_isRecording || _writer == null || _currentPath == null)
            {
                return null;
            }

            string path = _currentPath;
            try
            {
                _writer.Flush();
            }
            catch { }
            finally
            {
                try { _writer.Dispose(); } catch { }
                _writer = null;
                _isRecording = false;
            }

            double duration = Math.Max(0.0, (DateTime.UtcNow - _startUtc).TotalSeconds);
            return new BenchmarkSummary(
                path,
                _sampleCount,
                duration,
                _fpsSamples > 0 ? _fpsSum / _fpsSamples : 0,
                _minOnePctLow < double.MaxValue ? _minOnePctLow : 0,
                _cpuTempSamples > 0 ? _cpuTempSum / _cpuTempSamples : 0,
                _maxCpuTemp,
                _gpuTempSamples > 0 ? _gpuTempSum / _gpuTempSamples : 0,
                _maxGpuTemp,
                _gpuPowerSamples > 0 ? _gpuPowerSum / _gpuPowerSamples : 0);
        }
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string sanitized = value;
        char first = sanitized[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            sanitized = "'" + sanitized;
        }
        if (sanitized.Contains(',') || sanitized.Contains('"') || sanitized.Contains('\n') || sanitized.Contains('\r'))
        {
            return $"\"{sanitized.Replace("\"", "\"\"")}\"";
        }
        return sanitized;
    }

    internal static string[] SplitCsvLine(string line)
    {
        var fields = new List<string>(18);
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }

        fields.Add(sb.ToString());
        return [.. fields];
    }

    public static IReadOnlyList<string> ListBenchmarkFiles(string benchmarksDir)
    {
        try
        {
            if (!Directory.Exists(benchmarksDir)) return [];
            return Directory.GetFiles(benchmarksDir, "*.csv")
                .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<string[]> ReadCsvRows(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string content = sr.ReadToEnd();
        var rows = new List<string[]>();
        var fields = new List<string>(18);
        var sb = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < content.Length; i++)
        {
            char ch = content[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < content.Length && content[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < content.Length && content[i + 1] == '\n')
                {
                    i++;
                }
                fields.Add(sb.ToString());
                sb.Clear();
                if (fields.Count > 1 || !string.IsNullOrWhiteSpace(fields[0]))
                {
                    rows.Add([.. fields]);
                }
                fields.Clear();
            }
            else
            {
                sb.Append(ch);
            }
        }

        if (sb.Length > 0 || fields.Count > 0)
        {
            fields.Add(sb.ToString());
            if (fields.Count > 1 || !string.IsNullOrWhiteSpace(fields[0]))
            {
                rows.Add([.. fields]);
            }
        }

        return rows;
    }

    public static BenchmarkSummary? ParseCsv(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var rows = ReadCsvRows(filePath);
            if (rows.Count < 2) return null;

            int samples = 0;
            double fpsSum = 0; int fpsCount = 0;
            double minLow1 = double.MaxValue;
            double cpuTempSum = 0; int cpuTempCount = 0; double maxCpuTemp = 0;
            double gpuTempSum = 0; int gpuTempCount = 0; double maxGpuTemp = 0;
            double gpuPowSum = 0; int gpuPowCount = 0;
            DateTime firstTs = DateTime.MinValue, lastTs = DateTime.MinValue;

            for (int i = 1; i < rows.Count; i++)
            {
                var cols = rows[i];
                if (cols.Length < 13) continue;

                if (DateTime.TryParse(cols[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts))
                {
                    if (firstTs == DateTime.MinValue) firstTs = ts;
                    lastTs = ts;
                }
                if (double.TryParse(cols[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) && fps > 0)
                {
                    fpsSum += fps; fpsCount++;
                }
                if (double.TryParse(cols[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double low1) && low1 > 0 && low1 < minLow1)
                {
                    minLow1 = low1;
                }
                if (double.TryParse(cols[8], NumberStyles.Float, CultureInfo.InvariantCulture, out double cpuT) && cpuT > 0)
                {
                    cpuTempSum += cpuT; cpuTempCount++;
                    if (cpuT > maxCpuTemp) maxCpuTemp = cpuT;
                }
                if (double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out double gpuW) && gpuW > 0)
                {
                    gpuPowSum += gpuW; gpuPowCount++;
                }
                if (double.TryParse(cols[12], NumberStyles.Float, CultureInfo.InvariantCulture, out double gpuT) && gpuT > 0)
                {
                    gpuTempSum += gpuT; gpuTempCount++;
                    if (gpuT > maxGpuTemp) maxGpuTemp = gpuT;
                }
                samples++;
            }

            if (samples == 0) return null;
            double duration = (firstTs != DateTime.MinValue && lastTs >= firstTs) ? (lastTs - firstTs).TotalSeconds : 0;

            return new BenchmarkSummary(
                filePath,
                samples,
                duration,
                fpsCount > 0 ? fpsSum / fpsCount : 0,
                minLow1 < double.MaxValue ? minLow1 : 0,
                cpuTempCount > 0 ? cpuTempSum / cpuTempCount : 0,
                maxCpuTemp,
                gpuTempCount > 0 ? gpuTempSum / gpuTempCount : 0,
                maxGpuTemp,
                gpuPowCount > 0 ? gpuPowSum / gpuPowCount : 0);
        }
        catch
        {
            return null;
        }
    }

    public static BenchmarkComparison Compare(BenchmarkSummary baseline, BenchmarkSummary candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);
        return new BenchmarkComparison(
            baseline,
            candidate,
            candidate.AverageFps - baseline.AverageFps,
            candidate.MinOnePercentLowFps - baseline.MinOnePercentLowFps,
            candidate.AverageGpuTempC - baseline.AverageGpuTempC,
            candidate.MaxGpuTempC - baseline.MaxGpuTempC,
            candidate.AverageCpuTempC - baseline.AverageCpuTempC,
            candidate.AverageGpuPowerW - baseline.AverageGpuPowerW);
    }

    public void Dispose()
    {
        _ = Stop();
    }
}
