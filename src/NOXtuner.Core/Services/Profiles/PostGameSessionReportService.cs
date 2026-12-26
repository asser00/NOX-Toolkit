namespace NOXtuner.Core.Services.Profiles;

public sealed record PostGameSessionReport(
    string GameName,
    DateTime StartedUtc,
    DateTime EndedUtc,
    TimeSpan Duration,
    double AverageFps,
    double OnePercentLowFps,
    double PeakCpuTempC,
    double PeakGpuTempC,
    double RamReclaimedMb,
    long NetworkBytesUsed)
{
    public string ToSummaryString() =>
        $"Match Summary — {GameName} ({Duration:hh\\:mm\\:ss})\n" +
        $"  FPS: {AverageFps:F1} avg | 1% Low: {OnePercentLowFps:F1}\n" +
        $"  Peak Temps: CPU {PeakCpuTempC:F0}°C | GPU {PeakGpuTempC:F0}°C\n" +
        $"  Memory Reclaimed: {RamReclaimedMb:F0} MB | Data Used: {NetworkBytesUsed / 1_000_000.0:F1} MB";
}

/// <summary>
/// Stage 7 (v4.0.0) — Post-Game Session Report accumulator.
/// Tracks FPS, 1% Low, peak CPU/GPU temperatures, reclaimed RAM, and data usage during a gaming session.
/// </summary>
public sealed class PostGameSessionReportService
{
    private readonly List<double> _fpsSamples = [];
    private string? _gameName;
    private DateTime _startedUtc;
    private double _peakCpuTempC;
    private double _peakGpuTempC;
    private double _ramReclaimedMb;
    private long _startNetworkBytes;

    public bool IsActive => _gameName != null;

    public void BeginSession(string gameName, double ramReclaimedMb, long currentTotalNetworkBytes)
    {
        _gameName = string.IsNullOrWhiteSpace(gameName) ? "Game" : gameName.Trim();
        _startedUtc = DateTime.UtcNow;
        _fpsSamples.Clear();
        _peakCpuTempC = 0;
        _peakGpuTempC = 0;
        _ramReclaimedMb = Math.Max(0, ramReclaimedMb);
        _startNetworkBytes = Math.Max(0, currentTotalNetworkBytes);
    }

    public void RecordSample(double fps, double cpuTempC, double gpuTempC)
    {
        if (!IsActive) return;
        if (fps > 0 && double.IsFinite(fps)) _fpsSamples.Add(fps);
        if (cpuTempC > _peakCpuTempC && double.IsFinite(cpuTempC)) _peakCpuTempC = cpuTempC;
        if (gpuTempC > _peakGpuTempC && double.IsFinite(gpuTempC)) _peakGpuTempC = gpuTempC;
    }

    public PostGameSessionReport? FinishSession(long currentTotalNetworkBytes)
    {
        if (!IsActive) return null;

        DateTime ended = DateTime.UtcNow;
        double avgFps = _fpsSamples.Count > 0 ? _fpsSamples.Average() : 0;
        double onePctLow = 0;
        if (_fpsSamples.Count > 0)
        {
            var sorted = _fpsSamples.OrderBy(v => v).ToList();
            int idx = Math.Max(0, (int)Math.Floor(sorted.Count * 0.01));
            onePctLow = sorted[idx];
        }

        var report = new PostGameSessionReport(
            _gameName!,
            _startedUtc,
            ended,
            ended - _startedUtc,
            Math.Round(avgFps, 1),
            Math.Round(onePctLow, 1),
            Math.Round(_peakCpuTempC, 1),
            Math.Round(_peakGpuTempC, 1),
            Math.Round(_ramReclaimedMb, 1),
            Math.Max(0, currentTotalNetworkBytes - _startNetworkBytes));

        _gameName = null;
        _fpsSamples.Clear();
        return report;
    }
}
