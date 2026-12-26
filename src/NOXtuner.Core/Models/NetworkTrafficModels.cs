using System.Globalization;

namespace NOXtuner.Core.Models;

public sealed class NetworkMonitorConfig
{
    public string SelectedAdapterId { get; set; } = "ALL";
    public bool UseBitsPerSecond { get; set; } = false;
    public bool ExcludeLocalhost { get; set; } = true;
    public bool ShowTaskbarMonitor { get; set; } = true;
    public bool ShowTaskbarTotalTraffic { get; set; } = true;
    public bool TaskbarTotalShowSession { get; set; } = false;
    public bool HideTaskbarMonitorWhileGaming { get; set; } = true;
    public bool ShowFloatingPill { get; set; } = false;
    public double FloatingPillX { get; set; } = -1;
    public double FloatingPillY { get; set; } = -1;
    public bool HideFloatingPillWhileGaming { get; set; } = true;
    public bool TrackPerAppInBackground { get; set; } = true;
    public bool DailyCapAlertEnabled { get; set; } = false;
    public double DailyCapGb { get; set; } = 10.0;

    public NetworkMonitorConfig Clone() => new()
    {
        SelectedAdapterId = SelectedAdapterId ?? "ALL",
        UseBitsPerSecond = UseBitsPerSecond,
        ExcludeLocalhost = ExcludeLocalhost,
        ShowTaskbarMonitor = ShowTaskbarMonitor,
        ShowTaskbarTotalTraffic = ShowTaskbarTotalTraffic,
        TaskbarTotalShowSession = TaskbarTotalShowSession,
        HideTaskbarMonitorWhileGaming = HideTaskbarMonitorWhileGaming,
        ShowFloatingPill = ShowFloatingPill,
        FloatingPillX = FloatingPillX,
        FloatingPillY = FloatingPillY,
        HideFloatingPillWhileGaming = HideFloatingPillWhileGaming,
        TrackPerAppInBackground = TrackPerAppInBackground,
        DailyCapAlertEnabled = DailyCapAlertEnabled,
        DailyCapGb = DailyCapGb
    };
}

public enum NetworkUsagePeriod
{
    Hourly = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3
}

public sealed class HourlyTrafficEntry
{
    public string HourKey { get; set; } = string.Empty; // yyyy-MM-dd HH (local time)
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long ConnectionCount { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public sealed class DailyTrafficEntry
{
    public string DateKey { get; set; } = string.Empty; // yyyy-MM-dd (local date)
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long ConnectionCount { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public sealed class MonthlyTrafficEntry
{
    public string MonthKey { get; set; } = string.Empty; // yyyy-MM (local month)
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long ConnectionCount { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public sealed record NetworkPeriodRow(
    string PeriodKey,
    string DisplayLabel,
    long DownloadBytes,
    long UploadBytes,
    long ConnectionCount)
{
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public sealed class PersistedTrafficStats
{
    public string TodayDateKey { get; set; } = string.Empty;
    public long TodayDownloadBytes { get; set; }
    public long TodayUploadBytes { get; set; }
    public string MonthKey { get; set; } = string.Empty;
    public long MonthDownloadBytes { get; set; }
    public long MonthUploadBytes { get; set; }
    public long AllTimeDownloadBytes { get; set; }
    public long AllTimeUploadBytes { get; set; }
    public long SessionDownloadBytes { get; set; }
    public long SessionUploadBytes { get; set; }
    public double PeakDownloadBytesPerSec { get; set; }
    public double PeakUploadBytesPerSec { get; set; }
    public List<HourlyTrafficEntry> HourlyHistory { get; set; } = [];
    public List<DailyTrafficEntry> DailyHistory { get; set; } = [];
    public List<MonthlyTrafficEntry> MonthlyHistory { get; set; } = [];
}

public sealed class PersistedPerAppBucket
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
    public double PeakDownBps { get; set; }
    public double PeakUpBps { get; set; }
    public long PacketCount { get; set; }
    public long ConnectionCount { get; set; }
    public DateTime FirstActivityUtc { get; set; }
    public DateTime LastActivityUtc { get; set; }
}

public sealed record NetworkAdapterOption(string Id, string Name, string Description, bool IsUp);

public sealed record NetworkSpeedSnapshot(
    string AdapterId,
    string AdapterName,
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
    long AllTimeUploadBytes,
    bool DailyCapExceeded)
{
    public long SessionTotalBytes => SessionDownloadBytes + SessionUploadBytes;
    public long TodayTotalBytes => TodayDownloadBytes + TodayUploadBytes;
    public long MonthTotalBytes => MonthDownloadBytes + MonthUploadBytes;
    public long AllTimeTotalBytes => AllTimeDownloadBytes + AllTimeUploadBytes;

    public static NetworkSpeedSnapshot Empty { get; } = new(
        "ALL", "All Active Adapters", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false);
}

public sealed record RemoteEndpointInfo(
    string Protocol,
    int LocalPort,
    string RemoteAddress,
    int RemotePort,
    string State,
    string RemoteHost = "");

public sealed record ProcessOriginInfo(
    int Pid,
    long CreationFileTime,
    string ProcessName,
    string ExecutablePath,
    string CompanyName,
    string ProductName,
    string HostedServiceName,
    string InitiatedBySummary,
    string OriginCategory,
    IReadOnlyList<string> LaunchChain,
    string CommandLine,
    string OwnerAccount = "",
    bool? IsElevated = null,
    string ParentExecutablePath = "",
    string ServiceStartupSummary = "");

public sealed record PerAppTrafficRow(
    string GroupKey,
    string DisplayName,
    string ExeName,
    string ExecutablePath,
    string HostedServiceName,
    string CompanyName,
    string InitiatedBySummary,
    string OriginCategory,
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    double PeakDownloadBytesPerSec,
    double PeakUploadBytesPerSec,
    long TotalDownloadBytes,
    long TotalUploadBytes,
    long PacketCount,
    DateTime FirstActivityUtc,
    DateTime LastActivityUtc,
    int[] ActivePids,
    bool IsSuspended,
    bool IsFirewallBlocked,
    long ConnectionCount = 0)
{
    public long TotalBytes => TotalDownloadBytes + TotalUploadBytes;
    public double TotalBytesPerSec => DownloadBytesPerSec + UploadBytesPerSec;
}

public static class NetworkFormatHelper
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

    /// <summary>
    /// Computes the DPI-independent (DIP) placement of the Taskbar Network Monitor
    /// immediately to the left of the Windows system tray (TrayNotifyWnd) on a horizontal taskbar.
    /// Returns Visible = false when the taskbar is collapsed/auto-hidden off-screen.
    /// </summary>
    public static (bool Visible, double LeftDip, double TopDip) ComputeTaskbarWidgetPlacement(
        int taskbarLeftPx, int taskbarTopPx, int taskbarRightPx, int taskbarBottomPx,
        int trayLeftPx, int trayTopPx, int trayRightPx, int trayBottomPx,
        double dpiScaleX, double dpiScaleY,
        double widgetWidthDip, double widgetHeightDip,
        int gapPx = 6)
    {
        double sx = dpiScaleX > 0.1 ? dpiScaleX : 1.0;
        double sy = dpiScaleY > 0.1 ? dpiScaleY : 1.0;

        int tbWidthPx = taskbarRightPx - taskbarLeftPx;
        int tbHeightPx = taskbarBottomPx - taskbarTopPx;

        // Taskbar is auto-hidden or collapsed
        if (tbWidthPx < 200 || tbHeightPx < 20)
        {
            return (false, 0, 0);
        }

        double tbLeft = taskbarLeftPx / sx;
        double tbTop = taskbarTopPx / sy;
        double tbRight = taskbarRightPx / sx;
        double tbHeight = tbHeightPx / sy;

        double anchorRightDip = (trayLeftPx > taskbarLeftPx && trayLeftPx < taskbarRightPx)
            ? (trayLeftPx - gapPx) / sx
            : tbRight - 140.0;

        double leftDip = anchorRightDip - widgetWidthDip;
        double minLeftDip = tbLeft + 80.0;
        if (leftDip < minLeftDip) leftDip = minLeftDip;
        if (leftDip + widgetWidthDip > tbRight - 4.0) leftDip = Math.Max(tbLeft + 4.0, tbRight - widgetWidthDip - 4.0);

        double topDip = tbTop + Math.Max(0.0, (tbHeight - widgetHeightDip) / 2.0);
        return (true, leftDip, topDip);
    }
}
