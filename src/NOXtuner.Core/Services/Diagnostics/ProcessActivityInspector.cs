using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.PcCare;
using NOXtuner.Core.Services.Security;

namespace NOXtuner.Core.Services.Diagnostics;

public sealed record ActiveDownloadInfo(
    string SourceUrl,
    string CallerApp,
    string Status,
    string Priority,
    string TransferMode,
    long DownloadedBytes,
    long TotalBytes,
    double ProgressPercent,
    long BytesFromPeers,
    long BytesToPeers,
    string FileId);

public sealed record ProcessActivityReport(
    string StoredBy,
    string RequestedBy,
    string ActiveMediaOrWindow,
    string ActiveInstallOrTransfer,
    string DiskIoSummary,
    IReadOnlyList<string> ActiveChildProcesses,
    IReadOnlyList<ActiveDownloadInfo> ActiveDownloads);

public sealed record ProcessForensicMetrics(
    int PrimaryPid,
    int SessionId,
    double WorkingSetMb,
    double PrivateMemoryMb,
    double TotalCpuSeconds,
    int ThreadCount,
    int HandleCount,
    ulong DiskReadBytes,
    ulong DiskWriteBytes,
    string SignatureSummary);

public sealed record ProcessForensicReport(
    string AppTitle,
    ProcessActivityReport Activity,
    ProcessForensicMetrics Metrics,
    IReadOnlyList<string> GroupedConnections,
    string FormattedReport);

/// <summary>
/// Deep on-demand forensic &amp; activity inspector for any selected app or Windows Service in the Network tab:
/// - Active Download Details: exact SourceURL, Progress % &amp; bytes, Status/Priority, Transfer Mode (HTTP vs P2P),
///   current rate (% of active downlink), and reverse-DNS grouped TCP connections (IP:Port (host) × N)
/// - Media / Store / Requester: which store owns it, which app wants/requested it, visible media/window titles
/// - Process &amp; Security Identity: PID, Executable + flags, WinVerifyTrust Authenticode Signature, Hosted Service
///   config/state, Account + Session ID, Parent/Child process tree, Start time, Memory (Working Set &amp; Private),
///   CPU time / Threads / Handles, and exact Disk Read/Write bytes.
/// Runs strictly on-demand off the UI thread (0% idle overhead).
/// </summary>
public static partial class ProcessActivityInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint WtdUiNone = 2;
    private const uint WtdRevocationNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdCacheOnlyUrlRetrieval = 0x00000004;
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static ProcessActivityReport Inspect(PerAppTrafficRow row, ProcessOriginInfo? detailed)
    {
        ArgumentNullException.ThrowIfNull(row);

        string storedBy = ClassifyStorageSource(row.ExecutablePath, row.HostedServiceName, row.CompanyName);
        var pids = row.ActivePids ?? [];

        var children = FindActiveChildProcesses(pids);
        var windowTitles = GetVisibleWindowTitles(pids);
        var (readBytes, writeBytes, hasIo) = ReadAggregateIoBytes(pids);
        string diskIo = hasIo ? FormatDiskIoSummary(readBytes, writeBytes) : string.Empty;

        string shortSvc = NetworkAppActionsService.ExtractPrimaryServiceShortName(row.HostedServiceName);
        var downloads = new List<ActiveDownloadInfo>();
        string liveTransfer = string.Empty;
        string serviceRequester = string.Empty;

        if (shortSvc.Equals("DoSvc", StringComparison.OrdinalIgnoreCase))
        {
            downloads = QueryDeliveryOptimizationJobs();
            if (downloads.Count > 0)
            {
                var top = downloads[0];
                var callers = downloads.Select(d => d.CallerApp).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                serviceRequester = callers.Count > 0 ? string.Join(", ", callers) : "Windows Store / Windows Update";
                string pctTxt = top.TotalBytes > 0 ? $"~{top.ProgressPercent:F1}% ({NetworkFormatHelper.FormatBytes(top.DownloadedBytes)} of {NetworkFormatHelper.FormatBytes(top.TotalBytes)})" : NetworkFormatHelper.FormatBytes(top.DownloadedBytes);
                string urlHint = !string.IsNullOrWhiteSpace(top.SourceUrl) ? top.SourceUrl : top.FileId;
                liveTransfer = $"{top.Status} ({top.Priority}) {pctTxt} — {urlHint}";
            }
            else
            {
                serviceRequester = "Windows Update / Microsoft Store (Delivery Optimization)";
                liveTransfer = "No active Delivery Optimization job right now (idle or completed)";
            }
        }
        else if (shortSvc.Equals("BITS", StringComparison.OrdinalIgnoreCase))
        {
            downloads = QueryBitsJobs();
            if (downloads.Count > 0)
            {
                var top = downloads[0];
                serviceRequester = top.CallerApp;
                string pctTxt = top.TotalBytes > 0 ? $"~{top.ProgressPercent:F1}% ({NetworkFormatHelper.FormatBytes(top.DownloadedBytes)} of {NetworkFormatHelper.FormatBytes(top.TotalBytes)})" : NetworkFormatHelper.FormatBytes(top.DownloadedBytes);
                liveTransfer = $"{top.Status} ({top.Priority}) {pctTxt} — {(string.IsNullOrWhiteSpace(top.SourceUrl) ? top.CallerApp : top.SourceUrl)}";
            }
            else
            {
                serviceRequester = "Windows Background Intelligent Transfer (BITS)";
                liveTransfer = "No active BITS transfer job right now";
            }
        }
        else if (shortSvc.Equals("wuauserv", StringComparison.OrdinalIgnoreCase) ||
                 row.ExeName.Equals("TiWorker", StringComparison.OrdinalIgnoreCase) ||
                 row.ExeName.Equals("TrustedInstaller", StringComparison.OrdinalIgnoreCase))
        {
            liveTransfer = "Windows Update / Component Servicing active (installing/verifying OS updates)";
            serviceRequester = "Windows Update Orchestrator (UsoSvc / wuauserv)";
        }

        if (string.IsNullOrWhiteSpace(liveTransfer))
        {
            string cmdHint = ExtractInstallOrMediaHintFromCommandLine(detailed?.CommandLine);
            if (!string.IsNullOrWhiteSpace(cmdHint))
            {
                liveTransfer = cmdHint;
            }
            else if (children.Count > 0)
            {
                liveTransfer = $"Running child helper(s): {string.Join(", ", children.Take(4))}";
            }
            else if (row.DownloadBytesPerSec >= 10_000 || row.UploadBytesPerSec >= 10_000)
            {
                string dir = row.DownloadBytesPerSec >= row.UploadBytesPerSec ? "Downloading / Streaming" : "Uploading / Syncing";
                liveTransfer = $"{dir} now (↓{NetworkFormatHelper.FormatSpeed(row.DownloadBytesPerSec)} / ↑{NetworkFormatHelper.FormatSpeed(row.UploadBytesPerSec)})";
            }
            else
            {
                liveTransfer = "No active installer job detected (idle or background sync)";
            }
        }

        string requestedBy = !string.IsNullOrWhiteSpace(serviceRequester)
            ? serviceRequester
            : BuildRequestedBySummary(row, detailed, children);

        string mediaOrWindow = windowTitles.Count > 0
            ? string.Join("  |  ", windowTitles.Take(3))
            : (string.IsNullOrWhiteSpace(shortSvc) ? "Background / Headless (no visible window)" : $"Background Windows Service ({shortSvc})");

        return new ProcessActivityReport(
            StoredBy: storedBy,
            RequestedBy: requestedBy,
            ActiveMediaOrWindow: mediaOrWindow,
            ActiveInstallOrTransfer: liveTransfer,
            DiskIoSummary: diskIo,
            ActiveChildProcesses: children,
            ActiveDownloads: downloads);
    }

    /// <summary>
    /// Builds the full "I Wanna Know More" forensic report with Source URL, Progress %, Transfer Mode,
    /// grouped reverse-DNS TCP connections, Authenticode Signature, Memory, CPU/Threads/Handles, and Disk I/O.
    /// </summary>
    public static async Task<ProcessForensicReport> BuildForensicReportAsync(
        PerAppTrafficRow row,
        ProcessOriginResolver resolver,
        double totalSystemDownBps,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(resolver);

        int[] pids = row.ActivePids ?? [];
        int primaryPid = pids.Length > 0 ? pids[0] : 0;
        var detailed = primaryPid > 0 ? resolver.InspectDetailed(primaryPid) : null;
        var activity = Inspect(row, detailed);
        var metrics = ReadForensicMetrics(pids, row.ExecutablePath);
        var endpoints = resolver.GetRemoteEndpointsForPids(pids);

        // Group identical remote (IP:Port) TCP connections and resolve reverse DNS hostnames (up to 10 distinct IPs)
        var tcpEndpoints = endpoints.Where(e => e.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase) &&
                                                e.RemoteAddress is not "*" and not "0.0.0.0" and not "::").ToList();
        var groupedCounts = tcpEndpoints
            .GroupBy(e => (e.RemoteAddress, e.RemotePort, e.State))
            .OrderByDescending(g => g.Key.State == "ESTABLISHED")
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key.RemoteAddress, StringComparer.Ordinal)
            .ToList();

        var hostByIp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string ip in groupedCounts.Select(g => g.Key.RemoteAddress).Distinct(StringComparer.OrdinalIgnoreCase).Take(10))
        {
            ct.ThrowIfCancellationRequested();
            hostByIp[ip] = await resolver.ResolveHostnameAsync(ip, ct);
        }

        var groupedConnLines = new List<string>(groupedCounts.Count);
        foreach (var g in groupedCounts)
        {
            hostByIp.TryGetValue(g.Key.RemoteAddress, out string? host);
            string hostPart = !string.IsNullOrWhiteSpace(host) ? $" ({host})" : "";
            string countPart = g.Count() > 1 ? $" × {g.Count()}" : " × 1";
            string statePart = g.Key.State == "ESTABLISHED" ? "" : $" [{g.Key.State}]";
            groupedConnLines.Add($"{g.Key.RemoteAddress}:{g.Key.RemotePort}{hostPart}{countPart}{statePart}");
        }

        string formatted = FormatFullForensicReport(row, detailed, activity, metrics, groupedConnLines, tcpEndpoints.Count(e => e.State == "ESTABLISHED"), totalSystemDownBps);
        return new ProcessForensicReport(row.DisplayName, activity, metrics, groupedConnLines, formatted);
    }

    internal static string FormatFullForensicReport(
        PerAppTrafficRow row,
        ProcessOriginInfo? detailed,
        ProcessActivityReport activity,
        ProcessForensicMetrics metrics,
        IReadOnlyList<string> groupedConnections,
        int establishedTcpCount,
        double totalSystemDownBps)
    {
        var sb = new StringBuilder(1400);

        sb.AppendLine($"═══  FORENSIC REPORT: {row.DisplayName}  ═══");
        sb.AppendLine();

        // 1. Store / Requester / Media Overview
        sb.AppendLine("1. WHO STORES & WANTS THIS");
        sb.AppendLine("──────────────────────────────────────────────────────────────");
        sb.AppendLine($"  • Stored By:           {activity.StoredBy}");
        sb.AppendLine($"  • Requested By:        {activity.RequestedBy}");
        sb.AppendLine($"  • Media / Window:      {activity.ActiveMediaOrWindow}");
        sb.AppendLine($"  • Cumulative Traffic:  {NetworkFormatHelper.FormatBytes(row.TotalBytes)} (↓ {NetworkFormatHelper.FormatBytes(row.TotalDownloadBytes)} / ↑ {NetworkFormatHelper.FormatBytes(row.TotalUploadBytes)}) · {row.ConnectionCount:N0} connections");
        sb.AppendLine();

        // 2. Active Download & Network Details
        sb.AppendLine("2. ACTIVE DOWNLOAD & NETWORK DETAILS");
        sb.AppendLine("──────────────────────────────────────────────────────────────");
        if (activity.ActiveDownloads.Count > 0)
        {
            for (int i = 0; i < activity.ActiveDownloads.Count; i++)
            {
                var d = activity.ActiveDownloads[i];
                if (i > 0) sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(d.SourceUrl))
                {
                    sb.AppendLine($"  • Source URL:          {d.SourceUrl}");
                }
                else if (!string.IsNullOrWhiteSpace(d.FileId))
                {
                    sb.AppendLine($"  • File / Package ID:   {d.FileId}");
                }

                if (!string.IsNullOrWhiteSpace(d.CallerApp))
                {
                    sb.AppendLine($"  • Caller Application:  {d.CallerApp}");
                }

                if (d.TotalBytes > 0)
                {
                    sb.AppendLine($"  • Progress:            ~{d.ProgressPercent:F1}% ({NetworkFormatHelper.FormatBytes(d.DownloadedBytes)} of {NetworkFormatHelper.FormatBytes(d.TotalBytes)} / {d.DownloadedBytes:N0} of {d.TotalBytes:N0} bytes)");
                }
                else if (d.DownloadedBytes > 0)
                {
                    sb.AppendLine($"  • Downloaded:          {NetworkFormatHelper.FormatBytes(d.DownloadedBytes)} ({d.DownloadedBytes:N0} bytes)");
                }

                string statusLine = !string.IsNullOrWhiteSpace(d.Priority) ? $"{d.Status} ({d.Priority})" : d.Status;
                sb.AppendLine($"  • Status / Priority:   {statusLine}");

                if (!string.IsNullOrWhiteSpace(d.TransferMode))
                {
                    string peerDetail = d.BytesFromPeers == 0 && d.BytesToPeers == 0
                        ? "direct HTTP only — 0 bytes uploaded or downloaded via P2P peers"
                        : $"{NetworkFormatHelper.FormatBytes(d.BytesFromPeers)} from peers, {NetworkFormatHelper.FormatBytes(d.BytesToPeers)} uploaded to peers";
                    sb.AppendLine($"  • Transfer Mode:       {d.TransferMode} ({peerDetail})");
                }
            }
        }
        else
        {
            sb.AppendLine($"  • Current Activity:    {activity.ActiveInstallOrTransfer}");
        }

        string shareSuffix = totalSystemDownBps >= 1000 && row.DownloadBytesPerSec > 0
            ? $", using ~{Math.Min(100.0, row.DownloadBytesPerSec / totalSystemDownBps * 100.0):F0}% of detected downlink"
            : "";
        sb.AppendLine($"  • Current Rate:        ↓ {NetworkFormatHelper.FormatSpeed(row.DownloadBytesPerSec)} ({row.DownloadBytesPerSec:N0} B/s{shareSuffix})  |  ↑ {NetworkFormatHelper.FormatSpeed(row.UploadBytesPerSec)}  |  Peak ↓ {NetworkFormatHelper.FormatSpeed(row.PeakDownloadBytesPerSec)}");

        if (groupedConnections.Count > 0)
        {
            sb.AppendLine($"  • Network Connections: {establishedTcpCount} established TCP connection(s):");
            foreach (var line in groupedConnections.Take(12))
            {
                sb.AppendLine($"      • {line}");
            }
        }
        else
        {
            sb.AppendLine("  • Network Connections: No active remote TCP connections right now");
        }
        sb.AppendLine();

        // 3. Process & Security Identity Table
        sb.AppendLine("3. PROCESS & SECURITY IDENTITY");
        sb.AppendLine("──────────────────────────────────────────────────────────────");

        string pidText = row.ActivePids.Length > 0 ? string.Join(", ", row.ActivePids.Take(8)) : "Exited";
        string exeWithArgs = BuildExecutableWithArgs(row.ExecutablePath, detailed?.CommandLine);
        string svcText = !string.IsNullOrWhiteSpace(row.HostedServiceName)
            ? (!string.IsNullOrWhiteSpace(detailed?.ServiceStartupSummary) ? $"{row.HostedServiceName} — {detailed.ServiceStartupSummary}" : row.HostedServiceName)
            : "None (Standalone Process)";
        string acctText = detailed != null && !string.IsNullOrWhiteSpace(detailed.OwnerAccount)
            ? $"{detailed.OwnerAccount} (Session {metrics.SessionId}{(detailed.IsElevated == true ? ", Elevated Admin" : detailed.IsElevated == false ? ", Standard" : "")})"
            : $"Session {metrics.SessionId}";
        string parentText = detailed != null && detailed.LaunchChain.Count > 1
            ? string.Join(" → ", detailed.LaunchChain.Take(detailed.LaunchChain.Count - 1).Reverse())
            : row.InitiatedBySummary;
        string childText = activity.ActiveChildProcesses.Count > 0
            ? string.Join(", ", activity.ActiveChildProcesses)
            : "None";

        string startedText = "Unknown";
        if (detailed != null && detailed.CreationFileTime > 0)
        {
            try
            {
                startedText = DateTime.FromFileTime(detailed.CreationFileTime).ToString("G", CultureInfo.CurrentCulture);
            }
            catch { }
        }

        string memText = metrics.PrimaryPid > 0
            ? $"~{metrics.WorkingSetMb:F1} MB Working Set (~{metrics.PrivateMemoryMb:F1} MB Private)"
            : "Process Exited";
        string cpuText = metrics.PrimaryPid > 0
            ? $"{metrics.TotalCpuSeconds:F2}s total CPU · {metrics.ThreadCount} threads · {metrics.HandleCount} handles"
            : "N/A";
        string ioText = (metrics.DiskReadBytes > 0 || metrics.DiskWriteBytes > 0)
            ? $"{NetworkFormatHelper.FormatBytes((long)Math.Min(metrics.DiskWriteBytes, long.MaxValue))} written ({metrics.DiskWriteBytes:N0} bytes) · {NetworkFormatHelper.FormatBytes((long)Math.Min(metrics.DiskReadBytes, long.MaxValue))} read ({metrics.DiskReadBytes:N0} bytes)"
            : "0 B written · 0 B read";

        AppendTableRow(sb, "PID", pidText);
        AppendTableRow(sb, "Executable", exeWithArgs);
        AppendTableRow(sb, "Signature", metrics.SignatureSummary);
        AppendTableRow(sb, "Hosted Service", svcText);
        AppendTableRow(sb, "Account", acctText);
        AppendTableRow(sb, "Parent Process", parentText);
        AppendTableRow(sb, "Child Processes", childText);
        AppendTableRow(sb, "Started", startedText);
        AppendTableRow(sb, "Memory", memText);
        AppendTableRow(sb, "CPU / Threads / Handles", cpuText);
        AppendTableRow(sb, "Total Disk I/O", ioText);

        // 4. Suspect-App Offline Security & PE/DLL Binary Analysis
        sb.AppendLine();
        sb.AppendLine("4. SUSPECT-APP SECURITY & BINARY ANALYSIS (OFFLINE)");
        sb.AppendLine("──────────────────────────────────────────────────────────────");
        if (!string.IsNullOrWhiteSpace(row.ExecutablePath) && File.Exists(row.ExecutablePath))
        {
            bool signedTrusted = metrics.SignatureSummary.StartsWith("Valid", StringComparison.OrdinalIgnoreCase);
            var scan = FileThreatScannerService.AnalyzeFileOffline(row.ExecutablePath, signedTrusted, metrics.SignatureSummary);
            sb.AppendLine(scan.FormattedSummary);
        }
        else
        {
            sb.AppendLine("  • Executable file path unavailable on disk for static PE/DLL analysis.");
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendTableRow(StringBuilder sb, string label, string value)
    {
        sb.AppendLine($"  {label,-24} | {value}");
    }

    private static string BuildExecutableWithArgs(string exePath, string? cmdLine)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return string.IsNullOrWhiteSpace(cmdLine) ? "Unavailable" : cmdLine;
        if (string.IsNullOrWhiteSpace(cmdLine)) return exePath;

        string trimmed = cmdLine.Trim();
        string args = string.Empty;
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 0 && endQuote + 1 < trimmed.Length)
            {
                args = trimmed[(endQuote + 1)..].Trim();
            }
        }
        else
        {
            int space = trimmed.IndexOf(' ');
            if (space > 0 && space + 1 < trimmed.Length)
            {
                args = trimmed[(space + 1)..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(args)) return exePath;
        if (args.Length > 140) args = args[..140] + "…";
        return $"{exePath} ({args})";
    }

    public static string ClassifyStorageSource(string? exePath, string? hostedServiceName, string? companyName)
    {
        if (!string.IsNullOrWhiteSpace(hostedServiceName))
        {
            return $"Windows Service Host — {hostedServiceName}";
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            return string.IsNullOrWhiteSpace(companyName) ? "Unknown / Protected Store" : companyName.Trim();
        }

        string path = exePath.Trim();
        if (path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
        {
            string pkg = ExtractSegmentAfter(path, @"\WindowsApps\");
            return string.IsNullOrEmpty(pkg) ? "Microsoft Store (MSIX / AppX)" : $"Microsoft Store ({pkg})";
        }
        if (path.Contains(@"\steamapps\common\", StringComparison.OrdinalIgnoreCase))
        {
            string game = ExtractSegmentAfter(path, @"\steamapps\common\");
            return string.IsNullOrEmpty(game) ? "Steam Library" : $"Steam Library ({game})";
        }
        if (path.Contains(@"\Epic Games\", StringComparison.OrdinalIgnoreCase))
        {
            string game = ExtractSegmentAfter(path, @"\Epic Games\");
            return string.IsNullOrEmpty(game) ? "Epic Games Store" : $"Epic Games ({game})";
        }
        if (path.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase))
        {
            string game = ExtractSegmentAfter(path, @"\XboxGames\");
            return string.IsNullOrEmpty(game) ? "Xbox / Microsoft Store" : $"Xbox Games ({game})";
        }
        if (path.Contains(@"\Riot Games\", StringComparison.OrdinalIgnoreCase))
        {
            return $"Riot Games ({ExtractSegmentAfter(path, @"\Riot Games\")})";
        }
        if (path.Contains(@"\AppData\Local\Programs\", StringComparison.OrdinalIgnoreCase))
        {
            string app = ExtractSegmentAfter(path, @"\AppData\Local\Programs\");
            return string.IsNullOrEmpty(app) ? "User AppData Install" : $"User Install ({app})";
        }
        if (path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase))
        {
            string? dir = Path.GetFileName(Path.GetDirectoryName(path));
            return string.IsNullOrEmpty(dir) ? "User AppData" : $"User AppData ({dir})";
        }
        if (path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase))
        {
            return "Windows Operating System";
        }

        string? parentDir = Path.GetFileName(Path.GetDirectoryName(path));
        if (!string.IsNullOrWhiteSpace(companyName))
        {
            return string.IsNullOrWhiteSpace(parentDir) ? companyName.Trim() : $"{companyName.Trim()} ({parentDir})";
        }
        return string.IsNullOrWhiteSpace(parentDir) ? path : $"Local Install ({parentDir})";
    }

    public static string ExtractInstallOrMediaHintFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return string.Empty;

        string cmd = commandLine.Trim();
        var urlMatch = HttpUrlRegex().Match(cmd);
        if (urlMatch.Success)
        {
            string url = urlMatch.Value;
            if (url.Length > 120) url = url[..120] + "…";
            return $"Active URL Target: {url}";
        }

        var pkgMatch = InstallerFileRegex().Match(cmd);
        if (pkgMatch.Success)
        {
            return $"Installing / Opening Package: {pkgMatch.Value}";
        }

        if (cmd.Contains("winget", StringComparison.OrdinalIgnoreCase) &&
            (cmd.Contains("install", StringComparison.OrdinalIgnoreCase) || cmd.Contains("upgrade", StringComparison.OrdinalIgnoreCase)))
        {
            string brief = cmd.Length > 120 ? cmd[..120] + "…" : cmd;
            return $"WinGet Package Manager: {brief}";
        }

        return string.Empty;
    }

    /// <summary>
    /// Verifies the Authenticode digital signature of an executable using WinVerifyTrust + X509 certificate subject.
    /// </summary>
    public static string VerifyAuthenticodeSignature(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return "Unavailable";
        }

        string subject = string.Empty;
        try
        {
            #pragma warning disable SYSLIB0057
            using var cert = X509Certificate.CreateFromSignedFile(exePath);
            #pragma warning restore SYSLIB0057
            subject = cert.Subject ?? string.Empty;
        }
        catch
        {
            // No embedded signature (may still be catalog-signed for Windows system binaries!)
        }

        bool validTrust = CheckWinVerifyTrust(exePath);
        if (!string.IsNullOrWhiteSpace(subject))
        {
            string shortSubj = ExtractConciseCertSubject(subject);
            return validTrust ? $"Valid — {shortSubj}" : $"Signed (Untrusted/Modified) — {shortSubj}";
        }

        if (validTrust)
        {
            return "Valid — Windows Catalog Signed";
        }

        // System32 Windows binaries are often catalog-signed even when cache-only WinVerifyTrust skips catalog lookup
        if (exePath.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(fvi.CompanyName) &&
                    fvi.CompanyName.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                {
                    return $"Windows System Binary — {fvi.CompanyName}";
                }
            }
            catch { }
        }

        return "Unsigned";
    }

    internal static string ExtractConciseCertSubject(string rawSubject)
    {
        if (string.IsNullOrWhiteSpace(rawSubject)) return string.Empty;
        var wanted = new List<string>(2);
        foreach (string part in rawSubject.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith("O=", StringComparison.OrdinalIgnoreCase))
            {
                wanted.Add(part);
                if (wanted.Count == 2) break;
            }
        }
        return wanted.Count > 0 ? string.Join(", ", wanted) : rawSubject;
    }

    private static bool CheckWinVerifyTrust(string filePath)
    {
        IntPtr filePtr = IntPtr.Zero;
        IntPtr infoPtr = IntPtr.Zero;
        try
        {
            filePtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WintrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(),
                pcwszFilePath = filePtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            infoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WintrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, infoPtr, false);

            var data = new WintrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevocationNone,
                dwUnionChoice = WtdChoiceFile,
                pFile = infoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdCacheOnlyUrlRetrieval
            };

            Guid action = WintrustActionGenericVerifyV2;
            int result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);

            data.dwStateAction = WtdStateActionClose;
            _ = WinVerifyTrust(IntPtr.Zero, ref action, ref data);

            return result == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (infoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(infoPtr);
            if (filePtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePtr);
        }
    }

    private static ProcessForensicMetrics ReadForensicMetrics(int[] pids, string exePath)
    {
        int primaryPid = 0;
        int sessionId = 0;
        double wsMb = 0;
        double privMb = 0;
        double totalCpuSec = 0;
        int threads = 0;
        int handles = 0;
        const double bytesPerMb = 1024.0 * 1024.0;

        foreach (int pid in pids.Where(p => p > 4).Distinct().Take(16))
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) continue;
                if (primaryPid == 0)
                {
                    primaryPid = pid;
                    sessionId = p.SessionId;
                }
                wsMb += Math.Max(0, p.WorkingSet64 / bytesPerMb);
                privMb += Math.Max(0, p.PrivateMemorySize64 / bytesPerMb);
                try { totalCpuSec += Math.Max(0, p.TotalProcessorTime.TotalSeconds); } catch { }
                try { threads += p.Threads.Count; } catch { }
                try { handles += p.HandleCount; } catch { }
            }
            catch { }
        }

        var (readBytes, writeBytes, _) = ReadAggregateIoBytes(pids);
        string sig = VerifyAuthenticodeSignature(exePath);

        return new ProcessForensicMetrics(
            primaryPid,
            sessionId,
            wsMb,
            privMb,
            totalCpuSec,
            threads,
            handles,
            readBytes,
            writeBytes,
            sig);
    }

    private static string BuildRequestedBySummary(PerAppTrafficRow row, ProcessOriginInfo? detailed, IReadOnlyList<string> children)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(row.InitiatedBySummary))
        {
            parts.Add(row.InitiatedBySummary);
        }
        if (detailed != null && !string.IsNullOrWhiteSpace(detailed.OwnerAccount))
        {
            parts.Add($"User: {detailed.OwnerAccount}");
        }
        if (children.Count > 0)
        {
            parts.Add($"Spawns: {string.Join(", ", children.Take(3))}");
        }
        return parts.Count > 0 ? string.Join("  |  ", parts) : "Direct / Unknown";
    }

    private static string ExtractSegmentAfter(string fullPath, string marker)
    {
        int idx = fullPath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;
        string rest = fullPath[(idx + marker.Length)..];
        int slash = rest.IndexOfAny(['\\', '/']);
        return slash > 0 ? rest[..slash] : rest;
    }

    private static List<string> FindActiveChildProcesses(IEnumerable<int> parentPids)
    {
        var parentSet = new HashSet<int>(parentPids.Where(p => p > 4));
        var result = new List<string>();
        if (parentSet.Count == 0) return result;

        IntPtr snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return result;
        try
        {
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32FirstW(snap, ref entry))
            {
                do
                {
                    if (parentSet.Contains((int)entry.th32ParentProcessID) && !string.IsNullOrWhiteSpace(entry.szExeFile))
                    {
                        string label = $"{Path.GetFileNameWithoutExtension(entry.szExeFile)} (PID {entry.th32ProcessID})";
                        if (!result.Contains(label, StringComparer.OrdinalIgnoreCase))
                        {
                            result.Add(label);
                        }
                    }
                } while (Process32NextW(snap, ref entry));
            }
        }
        catch { }
        finally { CloseHandle(snap); }

        return result.Take(8).ToList();
    }

    private static List<string> GetVisibleWindowTitles(IEnumerable<int> pids)
    {
        var pidSet = new HashSet<int>(pids.Where(p => p > 4));
        var titles = new List<string>();
        if (pidSet.Count == 0) return titles;

        EnumWindowsProc cb = (IntPtr hwnd, IntPtr lParam) =>
        {
            try
            {
                if (!IsWindowVisible(hwnd)) return true;
                _ = GetWindowThreadProcessId(hwnd, out uint wPid);
                if (!pidSet.Contains((int)wPid)) return true;

                int len = GetWindowTextLengthW(hwnd);
                if (len <= 0 || len > 512) return true;
                var sb = new StringBuilder(len + 1);
                if (GetWindowTextW(hwnd, sb, sb.Capacity) > 0)
                {
                    string title = sb.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(title) && !titles.Contains(title, StringComparer.OrdinalIgnoreCase))
                    {
                        if (title.Length > 90) title = title[..90] + "…";
                        titles.Add(title);
                    }
                }
            }
            catch { }
            return titles.Count < 4;
        };

        _ = EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return titles;
    }

    private static (ulong ReadBytes, ulong WriteBytes, bool Any) ReadAggregateIoBytes(IEnumerable<int> pids)
    {
        ulong readBytes = 0;
        ulong writeBytes = 0;
        bool any = false;

        foreach (int pid in pids.Where(p => p > 4).Distinct().Take(16))
        {
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero) continue;
            try
            {
                if (GetProcessIoCounters(h, out var io))
                {
                    readBytes += io.ReadTransferCount;
                    writeBytes += io.WriteTransferCount;
                    any = true;
                }
            }
            finally { CloseHandle(h); }
        }

        return (readBytes, writeBytes, any);
    }

    private static string FormatDiskIoSummary(ulong readBytes, ulong writeBytes)
    {
        string mode = writeBytes > readBytes * 2 && writeBytes > 5_000_000
            ? "Heavy Disk Write (Installing / Downloading)"
            : (readBytes > writeBytes * 2 && readBytes > 5_000_000 ? "Reading / Streaming" : "Balanced I/O");
        return $"Disk I/O: {NetworkFormatHelper.FormatBytes((long)Math.Min(writeBytes, long.MaxValue))} written · {NetworkFormatHelper.FormatBytes((long)Math.Min(readBytes, long.MaxValue))} read ({mode})";
    }

    private static List<ActiveDownloadInfo> QueryDeliveryOptimizationJobs()
    {
        // Verified exact Windows 11 Delivery Optimization properties: SourceURL, PredefinedCallerApplication, FileSize,
        // TotalBytesDownloaded, Status, Priority, DownloadMode, BytesFromPeers, BytesTo*Peers, FileId
        string script =
            "$j = Get-DeliveryOptimizationStatus -ErrorAction SilentlyContinue | " +
            "Sort-Object -Property @{Expression={if ($_.Status -eq 'Downloading') {0} elseif ($_.Status -eq 'Connecting') {1} else {2}}}, @{Expression={$_.TotalBytesDownloaded}; Descending=$true} | " +
            "Select-Object -First 3; " +
            "foreach ($x in $j) { " +
            "$toPeers = [int64]$x.BytesToLanPeers + [int64]$x.BytesToLinkLocalPeers + [int64]$x.BytesToGroupPeers + [int64]$x.BytesToInternetPeers; " +
            "Write-Output \"$($x.SourceURL)|$($x.PredefinedCallerApplication)|$($x.Status)|$($x.Priority)|$($x.DownloadMode)|$($x.TotalBytesDownloaded)|$($x.FileSize)|$($x.BytesFromPeers)|$toPeers|$($x.FileId)\" }";

        string output = RunQuickPowerShell(script, timeoutMs: 2800);
        var list = new List<ActiveDownloadInfo>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            if (p.Length < 10) continue;
            _ = long.TryParse(p[5], out long done);
            _ = long.TryParse(p[6], out long total);
            _ = long.TryParse(p[7], out long fromPeers);
            _ = long.TryParse(p[8], out long toPeers);
            double pct = total > 0 ? Math.Clamp((double)done / total * 100.0, 0.0, 100.0) : 0.0;

            list.Add(new ActiveDownloadInfo(
                SourceUrl: p[0].Trim(),
                CallerApp: string.IsNullOrWhiteSpace(p[1]) ? "Windows Store / Update" : p[1].Trim(),
                Status: string.IsNullOrWhiteSpace(p[2]) ? "Active" : p[2].Trim(),
                Priority: p[3].Trim(),
                TransferMode: p[4].Trim(),
                DownloadedBytes: done,
                TotalBytes: total,
                ProgressPercent: pct,
                BytesFromPeers: fromPeers,
                BytesToPeers: toPeers,
                FileId: p[9].Trim()));
        }

        return list;
    }

    private static List<ActiveDownloadInfo> QueryBitsJobs()
    {
        string script =
            "$j = Get-BitsTransfer -AllUsers -ErrorAction SilentlyContinue | Select-Object -First 3; " +
            "foreach ($x in $j) { " +
            "$url = ($x.FileList | Select-Object -First 1 -ExpandProperty RemoteName); " +
            "Write-Output \"$url|$($x.DisplayName)|$($x.JobState)|$($x.Priority)|BITS|$($x.BytesTransferred)|$($x.BytesTotal)|0|0|$($x.JobId)\" }";

        string output = RunQuickPowerShell(script, timeoutMs: 2500);
        var list = new List<ActiveDownloadInfo>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            if (p.Length < 10) continue;
            _ = long.TryParse(p[5], out long done);
            _ = long.TryParse(p[6], out long total);
            double pct = total > 0 ? Math.Clamp((double)done / total * 100.0, 0.0, 100.0) : 0.0;

            list.Add(new ActiveDownloadInfo(
                SourceUrl: p[0].Trim(),
                CallerApp: string.IsNullOrWhiteSpace(p[1]) ? "BITS Job" : p[1].Trim(),
                Status: p[2].Trim(),
                Priority: p[3].Trim(),
                TransferMode: "BITS HTTP",
                DownloadedBytes: done,
                TotalBytes: total,
                ProgressPercent: pct,
                BytesFromPeers: 0,
                BytesToPeers: 0,
                FileId: p[9].Trim()));
        }

        return list;
    }

    private static string RunQuickPowerShell(string command, int timeoutMs)
    {
        try
        {
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new ProcessStartInfo
            {
                FileName = File.Exists(psExe) ? psExe : "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(command);

            using var proc = Process.Start(psi);
            if (proc == null) return string.Empty;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(true); } catch { }
                return string.Empty;
            }
            Task.WaitAll([outTask, errTask], 400);
            return outTask.Result?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    [GeneratedRegex(@"[^\\/\s""']+\.(?:msi|msix|msixbundle|appx|appxbundle|cab|msp|mp4|mkv|webm|mp3|flac)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerFileRegex();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WintrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WintrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WintrustData pWVTData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters lpIoCounters);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
}
