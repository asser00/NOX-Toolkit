using System.Globalization;

namespace NOXtuner.CrossPlatform.Models;

public enum CrossPlatformPeriodMode
{
    Hourly = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3
}

public sealed record CrossPlatformTelemetry(
    string OsPlatformName,
    string CpuName,
    int LogicalCores,
    double CpuUsagePercent,
    double? CpuTempCelsius,
    double UsedRamGb,
    double TotalRamGb,
    double RamUsagePercent,
    double UsedSwapGb,
    double TotalSwapGb,
    string GpuName,
    double? GpuTempCelsius,
    double? GpuUsagePercent,
    double? GpuVramUsedMb,
    double? GpuVramTotalMb,
    int ActiveTcpConnections)
{
    public static CrossPlatformTelemetry Empty { get; } = new(
        "Unknown", "CPU", Environment.ProcessorCount, 0, null,
        0, 0, 0, 0, 0, "Not Detected", null, null, null, null, 0);
}

public sealed record CrossPlatformProcessItem(
    int Pid,
    string Name,
    double WorkingSetMb,
    double PrivateMemoryMb,
    double EstimatedSwapMb,
    string ExecutablePath);

public sealed record CrossPlatformNetworkSnapshot(
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    double PeakDownloadBytesPerSec,
    double PeakUploadBytesPerSec,
    long SessionDownloadBytes,
    long SessionUploadBytes,
    long TodayDownloadBytes,
    long TodayUploadBytes,
    long MonthDownloadBytes,
    long MonthUploadBytes,
    long AllTimeDownloadBytes,
    long AllTimeUploadBytes)
{
    public long SessionTotalBytes => SessionDownloadBytes + SessionUploadBytes;
    public long TodayTotalBytes => TodayDownloadBytes + TodayUploadBytes;
    public long MonthTotalBytes => MonthDownloadBytes + MonthUploadBytes;
    public long AllTimeTotalBytes => AllTimeDownloadBytes + AllTimeUploadBytes;

    public static CrossPlatformNetworkSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record CrossPlatformPeriodBucket(
    string PeriodKey,
    string DisplayLabel,
    long DownloadBytes,
    long UploadBytes,
    long ConnectionCount)
{
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public static class SiFormatHelper
{
    public const double BytesPerKb = 1_000.0;
    public const double BytesPerMb = 1_000_000.0;
    public const double BytesPerGb = 1_000_000_000.0;
    public const double BytesPerTb = 1_000_000_000_000.0;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes >= BytesPerTb) return string.Format(CultureInfo.InvariantCulture, "{0:F2} TB", bytes / BytesPerTb);
        if (bytes >= BytesPerGb) return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB", bytes / BytesPerGb);
        if (bytes >= BytesPerMb) return string.Format(CultureInfo.InvariantCulture, "{0:F1} MB", bytes / BytesPerMb);
        if (bytes >= BytesPerKb) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB", bytes / BytesPerKb);
        return $"{bytes} B";
    }

    public static string FormatSpeed(double bytesPerSec, bool useBitsPerSecond = false)
    {
        if (!double.IsFinite(bytesPerSec) || bytesPerSec <= 0)
        {
            return useBitsPerSecond ? "0.0 Kbps" : "0.0 KB/s";
        }

        if (useBitsPerSecond)
        {
            double bits = bytesPerSec * 8.0;
            if (bits >= 1_000_000_000.0) return string.Format(CultureInfo.InvariantCulture, "{0:F2} Gbps", bits / 1_000_000_000.0);
            if (bits >= 1_000_000.0) return string.Format(CultureInfo.InvariantCulture, "{0:F1} Mbps", bits / 1_000_000.0);
            if (bits >= 1_000.0) return string.Format(CultureInfo.InvariantCulture, "{0:F0} Kbps", bits / 1_000.0);
            return string.Format(CultureInfo.InvariantCulture, "{0:F0} bps", bits);
        }

        if (bytesPerSec >= BytesPerGb) return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB/s", bytesPerSec / BytesPerGb);
        if (bytesPerSec >= BytesPerMb) return string.Format(CultureInfo.InvariantCulture, "{0:F2} MB/s", bytesPerSec / BytesPerMb);
        if (bytesPerSec >= BytesPerKb) return string.Format(CultureInfo.InvariantCulture, "{0:F1} KB/s", bytesPerSec / BytesPerKb);
        return string.Format(CultureInfo.InvariantCulture, "{0:F0} B/s", bytesPerSec);
    }
}
