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

    public bool IsRecording { get; private set; }
    public string? CurrentFilePath => _currentPath;

    public BenchmarkLogger(string benchmarksDirectory)
    {
        _benchmarksDir = benchmarksDirectory;
    }

    public string Start(string label = "session")
    {
        lock (_lock)
        {
            if (IsRecording && _currentPath != null)
            {
                return _currentPath;
            }

            Directory.CreateDirectory(_benchmarksDir);
            string safeLabel = string.Concat(label.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeLabel)) safeLabel = "session";

            string fileName = $"NOXToolkit_{safeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            _currentPath = Path.Combine(_benchmarksDir, fileName);
            _writer = new StreamWriter(_currentPath, append: false, Encoding.UTF8) { AutoFlush = false };
            _writer.WriteLine("TimestampUtc,Process,FPS,OnePercentLowFps,FrameTimeMs,CpuClockMhz,CpuPowerW,CpuUsagePct,CpuTempC,GpuClockMhz,GpuPowerW,GpuUsagePct,GpuTempC,GpuFanPct,GpuFanRpm,VramUsedMb,RamUsedGb,ProcessRamMb");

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

            IsRecording = true;
            return _currentPath;
        }
    }

    public void Record(TelemetrySnapshot snapshot)
    {
        lock (_lock)
        {
            if (!IsRecording || _writer == null)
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

            _writer.WriteLine(line);
            _sampleCount++;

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
            if (!IsRecording || _writer == null || _currentPath == null)
            {
                return null;
            }

            string path = _currentPath;
            _writer.Flush();
            _writer.Dispose();
            _writer = null;
            IsRecording = false;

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
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
        {
            return $"\"{value.Replace("\"", "\"\"")}\"";
        }
        return value;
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

    public static BenchmarkSummary? ParseCsv(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            var lines = File.ReadAllLines(filePath);
            if (lines.Length < 2) return null;

            int samples = 0;
            double fpsSum = 0; int fpsCount = 0;
            double minLow1 = double.MaxValue;
            double cpuTempSum = 0; int cpuTempCount = 0; double maxCpuTemp = 0;
            double gpuTempSum = 0; int gpuTempCount = 0; double maxGpuTemp = 0;
            double gpuPowSum = 0; int gpuPowCount = 0;
            DateTime firstTs = DateTime.MinValue, lastTs = DateTime.MinValue;

            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                var cols = lines[i].Split(',');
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
