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
            string rawLabel = label ?? "session";
            string safeLabel = string.Concat(rawLabel.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (safeLabel.Length > 40) safeLabel = safeLabel[..40];
            if (string.IsNullOrWhiteSpace(safeLabel)) safeLabel = "session";

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
            string candidatePath = Path.Combine(_benchmarksDir, $"NOXToolkit_{safeLabel}_{stamp}.csv");

            StreamWriter? writer = null;
            try
            {
                FileStream? fs = null;
                for (int suffix = 0; suffix < 1000; suffix++)
                {
                    candidatePath = suffix == 0
                        ? Path.Combine(_benchmarksDir, $"NOXToolkit_{safeLabel}_{stamp}.csv")
                        : Path.Combine(_benchmarksDir, $"NOXToolkit_{safeLabel}_{stamp}_{suffix}.csv");
                    try
                    {
                        fs = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        break;
                    }
                    catch (IOException) when (File.Exists(candidatePath))
                    {
                        // Retry with next unique suffix atomically
                    }
                }
                if (fs == null)
                {
                    throw new IOException("Unable to allocate unique benchmark CSV filename.");
                }

                writer = new StreamWriter(fs, Encoding.UTF8) { AutoFlush = false };
                writer.WriteLine("TimestampUtc,Process,FPS,OnePercentLowFps,FrameTimeMs,CpuClockMhz,CpuPowerW,CpuUsagePct,CpuTempC,GpuClockMhz,GpuPowerW,GpuUsagePct,GpuTempC,GpuFanPct,GpuFanRpm,VramUsedMb,RamUsedGb,ProcessRamMb");
                writer.Flush();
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

            static double Finite(double v) => double.IsFinite(v) ? v : 0.0;

            double fps = Finite(f.Fps);
            double low1 = Finite(f.OnePercentLowFps);
            double frameMs = Finite(f.FrameTimeMs);
            double cpuClk = Finite(c.ClockMhz);
            double cpuW = Finite(c.PowerWatts);
            double cpuUse = Finite(c.UsagePercent);
            double cpuTemp = Finite(c.TempCelsius);
            double gpuClk = Finite(g.ClockMhz);
            double gpuW = Finite(g.PowerWatts);
            double gpuUse = Finite(g.UsagePercent);
            double gpuTemp = Finite(g.TempCelsius);
            double vramMb = Finite(g.VramUsedMb);
            double ramGb = Finite(r.UsedGb);
            double procMb = Finite(r.ProcessRamMb);

            string line = string.Join(",",
                snapshot.TimestampUtc.ToString("O", CultureInfo.InvariantCulture),
                EscapeCsv(f.TargetProcessName),
                fps.ToString("F1", CultureInfo.InvariantCulture),
                low1.ToString("F1", CultureInfo.InvariantCulture),
                frameMs.ToString("F2", CultureInfo.InvariantCulture),
                cpuClk.ToString("F0", CultureInfo.InvariantCulture),
                cpuW.ToString("F1", CultureInfo.InvariantCulture),
                cpuUse.ToString("F1", CultureInfo.InvariantCulture),
                cpuTemp.ToString("F1", CultureInfo.InvariantCulture),
                gpuClk.ToString("F0", CultureInfo.InvariantCulture),
                gpuW.ToString("F1", CultureInfo.InvariantCulture),
                gpuUse.ToString("F1", CultureInfo.InvariantCulture),
                gpuTemp.ToString("F1", CultureInfo.InvariantCulture),
                g.FanPercent.ToString(CultureInfo.InvariantCulture),
                g.FanRpm.ToString(CultureInfo.InvariantCulture),
                vramMb.ToString("F0", CultureInfo.InvariantCulture),
                ramGb.ToString("F2", CultureInfo.InvariantCulture),
                procMb.ToString("F1", CultureInfo.InvariantCulture));

            try
            {
                _writer.WriteLine(line);
                _writer.Flush();
                _sampleCount++;
            }
            catch
            {
                return;
            }

            if (fps > 0)
            {
                _fpsSum += fps;
                _fpsSamples++;
            }
            if (low1 > 0 && low1 < _minOnePctLow)
            {
                _minOnePctLow = low1;
            }
            if (c.HasTempSensor && double.IsFinite(c.TempCelsius))
            {
                _cpuTempSum += cpuTemp;
                _cpuTempSamples++;
                if (cpuTemp > _maxCpuTemp) _maxCpuTemp = cpuTemp;
            }
            if (g.HasTempSensor && double.IsFinite(g.TempCelsius))
            {
                _gpuTempSum += gpuTemp;
                _gpuTempSamples++;
                if (gpuTemp > _maxGpuTemp) _maxGpuTemp = gpuTemp;
            }
            if (g.HasPowerSensor && double.IsFinite(g.PowerWatts))
            {
                _gpuPowerSum += gpuW;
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

    internal static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string sanitized = value;
        char first = sanitized[0];
        string trimmedStart = sanitized.TrimStart();
        char firstNonWs = trimmedStart.Length > 0 ? trimmedStart[0] : '\0';
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n'
            || firstNonWs is '=' or '+' or '-' or '@')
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
            else if (ch == '"' && sb.Length == 0)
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
            else if (ch == '"' && sb.Length == 0)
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

            // Validate expected NOX Toolkit benchmark header
            var header = rows[0];
            if (header.Length < 13 || !header[0].Trim().Equals("TimestampUtc", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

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

                bool rowValid = false;
                if (DateTime.TryParse(cols[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts))
                {
                    if (firstTs == DateTime.MinValue) firstTs = ts;
                    lastTs = ts;
                    rowValid = true;
                }
                if (double.TryParse(cols[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double fps) && double.IsFinite(fps))
                {
                    rowValid = true;
                    if (fps > 0)
                    {
                        fpsSum += fps; fpsCount++;
                    }
                }
                if (double.TryParse(cols[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double low1) && double.IsFinite(low1) && low1 > 0 && low1 < minLow1)
                {
                    minLow1 = low1;
                    rowValid = true;
                }
                if (double.TryParse(cols[8], NumberStyles.Float, CultureInfo.InvariantCulture, out double cpuT) && double.IsFinite(cpuT) && cpuT > 0)
                {
                    cpuTempSum += cpuT; cpuTempCount++;
                    if (cpuT > maxCpuTemp) maxCpuTemp = cpuT;
                    rowValid = true;
                }
                if (double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out double gpuW) && double.IsFinite(gpuW) && gpuW > 0)
                {
                    gpuPowSum += gpuW; gpuPowCount++;
                    rowValid = true;
                }
                if (double.TryParse(cols[12], NumberStyles.Float, CultureInfo.InvariantCulture, out double gpuT) && double.IsFinite(gpuT) && gpuT > 0)
                {
                    gpuTempSum += gpuT; gpuTempCount++;
                    if (gpuT > maxGpuTemp) maxGpuTemp = gpuT;
                    rowValid = true;
                }
                if (rowValid)
                {
                    samples++;
                }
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
