namespace NOXtuner.Core.Models;

public enum GpuVendor
{
    Unknown,
    Nvidia,
    Amd,
    Intel
}

public sealed record CpuMetrics(
    string Name,
    double ClockMhz,
    double PowerWatts,
    double UsagePercent,
    double TempCelsius,
    bool HasPowerSensor,
    bool HasTempSensor)
{
    public static CpuMetrics Empty { get; } = new("CPU", 0, 0, 0, 0, false, false);
}

public sealed record GpuMetrics(
    string Name,
    GpuVendor Vendor,
    double ClockMhz,
    double MemoryClockMhz,
    double PowerWatts,
    double UsagePercent,
    double TempCelsius,
    int FanPercent,
    int FanRpm,
    double VramUsedMb,
    double VramTotalMb,
    bool HasPowerSensor,
    bool HasTempSensor,
    bool HasFanSensor,
    int VoltageMv = 0,
    bool HasVoltageSensor = false)
{
    public static GpuMetrics Empty { get; } = new("GPU", GpuVendor.Unknown, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, false, 0, false);
}

public sealed record RamMetrics(
    double UsedGb,
    double TotalGb,
    double ProcessRamMb = 0,
    string ProcessName = "")
{
    public double UsagePercent => TotalGb > 0 ? Math.Clamp(UsedGb / TotalGb * 100.0, 0.0, 100.0) : 0.0;
    public static RamMetrics Empty { get; } = new(0, 0, 0, string.Empty);
}

public sealed record FrameMetrics(
    double Fps,
    double OnePercentLowFps,
    double PointOnePercentLowFps,
    double FrameTimeMs,
    string TargetProcessName,
    int TargetProcessId,
    bool EtwActive,
    string StatusMessage,
    double[] RecentFrameTimesMs)
{
    public static FrameMetrics Empty(string statusMessage = "Idle") =>
        new(0, 0, 0, 0, string.Empty, 0, false, statusMessage, Array.Empty<double>());
}

public sealed record NetworkMetrics(
    int PingMs,
    int JitterMs,
    bool IsOnline,
    double DownloadMbPerSec = 0,
    double UploadMbPerSec = 0,
    long SessionTotalBytes = 0,
    long TodayTotalBytes = 0,
    string TopAppSummary = "")
{
    public static NetworkMetrics Empty { get; } = new(-1, 0, false, 0, 0, 0, 0, "");
}

public sealed record StorageMetrics(
    string DriveName,
    double TempCelsius,
    bool HasTempSensor)
{
    public static StorageMetrics Empty { get; } = new("SSD", 0, false);
}

public sealed record TelemetrySnapshot(
    DateTime TimestampUtc,
    FrameMetrics Frame,
    CpuMetrics Cpu,
    GpuMetrics Gpu,
    RamMetrics Ram,
    NetworkMetrics? Network = null,
    StorageMetrics? Storage = null)
{
    public static TelemetrySnapshot Empty { get; } = new(
        DateTime.MinValue,
        FrameMetrics.Empty(),
        CpuMetrics.Empty,
        GpuMetrics.Empty,
        RamMetrics.Empty,
        NetworkMetrics.Empty,
        StorageMetrics.Empty);
}
