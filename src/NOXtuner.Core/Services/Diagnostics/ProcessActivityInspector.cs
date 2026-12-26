using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.PcCare;

namespace NOXtuner.Core.Services.Diagnostics;

public sealed record ProcessActivityReport(
    string StoredBy,
    string RequestedBy,
    string ActiveMediaOrWindow,
    string ActiveInstallOrTransfer,
    string DiskIoSummary,
    IReadOnlyList<string> ActiveChildProcesses);

/// <summary>
/// On-demand deep activity inspector for any selected app or Windows Service in the Network tab:
/// - Identifies WHICH app/store owns &amp; stores the binary (Microsoft Store MSIX, Steam, Epic, WinGet, Windows OS, etc.)
/// - Identifies WHICH app wants/requested it (parent chain, spawned child installers, and live Delivery Optimization / BITS callers)
/// - Grabs active media / browser / player window titles, disk Read/Write I/O, and live Delivery Optimization / BITS / installer downloads
/// Always invoked on-demand off the UI thread so idle overhead is strictly 0%.
/// </summary>
public static partial class ProcessActivityInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Th32csSnapProcess = 0x00000002;

    public static ProcessActivityReport Inspect(PerAppTrafficRow row, ProcessOriginInfo? detailed)
    {
        ArgumentNullException.ThrowIfNull(row);

        string storedBy = ClassifyStorageSource(row.ExecutablePath, row.HostedServiceName, row.CompanyName);
        var pids = row.ActivePids ?? [];

        var children = FindActiveChildProcesses(pids);
        var windowTitles = GetVisibleWindowTitles(pids);
        string diskIo = ReadAggregateIoSummary(pids);

        string shortSvc = NetworkAppActionsService.ExtractPrimaryServiceShortName(row.HostedServiceName);
        string liveTransfer = string.Empty;
        string serviceRequester = string.Empty;

        if (shortSvc.Equals("DoSvc", StringComparison.OrdinalIgnoreCase))
        {
            var (req, xfer) = QueryDeliveryOptimizationActiveJobs();
            serviceRequester = req;
            liveTransfer = xfer;
        }
        else if (shortSvc.Equals("BITS", StringComparison.OrdinalIgnoreCase))
        {
            var (req, xfer) = QueryBitsActiveJobs();
            serviceRequester = req;
            liveTransfer = xfer;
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
                liveTransfer = "No active installer job detected (idle or background telemetry/sync)";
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
            ActiveChildProcesses: children);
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
            if (url.Length > 90) url = url[..90] + "…";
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
            string brief = cmd.Length > 110 ? cmd[..110] + "…" : cmd;
            return $"WinGet Package Manager: {brief}";
        }

        return string.Empty;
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

    private static string ReadAggregateIoSummary(IEnumerable<int> pids)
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

        if (!any) return string.Empty;
        string mode = writeBytes > readBytes * 2 && writeBytes > 5_000_000
            ? "Heavy Disk Write (Installing / Downloading)"
            : (readBytes > writeBytes * 2 && readBytes > 5_000_000 ? "Reading / Streaming" : "Balanced I/O");
        return $"Disk Read: {NetworkFormatHelper.FormatBytes((long)Math.Min(readBytes, long.MaxValue))}  |  Disk Write: {NetworkFormatHelper.FormatBytes((long)Math.Min(writeBytes, long.MaxValue))}  ({mode})";
    }

    private static (string Requester, string Transfer) QueryDeliveryOptimizationActiveJobs()
    {
        // Fast read-only query of Windows Delivery Optimization active downloads (tells EXACT Microsoft Store app / Windows Update package!)
        string script =
            "$j = Get-DeliveryOptimizationStatus -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.Status -in @('Downloading','Caching','Connecting') -or $_.BytesFromHttp -gt 0 -or $_.BytesFromPeers -gt 0 } | " +
            "Sort-Object -Property BytesFromHttp -Descending | Select-Object -First 3; " +
            "foreach ($x in $j) { " +
            "$pct = if ($x.FileSize -gt 0) { [math]::Round(($x.TotalBytesDownloaded / $x.FileSize) * 100, 1) } else { 0 }; " +
            "Write-Output \"$($x.CallerName)|$($x.Status)|$pct%|$($x.TotalBytesDownloaded)|$($x.FileSize)|$($x.FileId)\" }";

        string output = RunQuickPowerShell(script, timeoutMs: 2500);
        if (string.IsNullOrWhiteSpace(output))
        {
            return ("Windows Update / Microsoft Store (Delivery Optimization)", "No active DO download job reported right now (may be finishing/caching)");
        }

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var callers = new List<string>();
        var items = new List<string>();

        foreach (var line in lines.Take(3))
        {
            var p = line.Split('|');
            if (p.Length < 6) continue;
            string caller = string.IsNullOrWhiteSpace(p[0]) ? "Windows Store / Update" : p[0].Trim();
            if (!callers.Contains(caller, StringComparer.OrdinalIgnoreCase)) callers.Add(caller);

            _ = long.TryParse(p[3], out long done);
            _ = long.TryParse(p[4], out long total);
            string fileId = p[5].Length > 42 ? p[5][..42] + "…" : p[5];
            string sizeTxt = total > 0
                ? $"{NetworkFormatHelper.FormatBytes(done)} / {NetworkFormatHelper.FormatBytes(total)} ({p[2]})"
                : NetworkFormatHelper.FormatBytes(done);
            items.Add($"{caller} [{p[1]}]: {sizeTxt} — {fileId}");
        }

        string requester = callers.Count > 0 ? $"Requested by: {string.Join(", ", callers)}" : "Microsoft Store / Windows Update";
        string transfer = items.Count > 0 ? string.Join(" ; ", items) : "Delivery Optimization background cache";
        return (requester, transfer);
    }

    private static (string Requester, string Transfer) QueryBitsActiveJobs()
    {
        string script =
            "$j = Get-BitsTransfer -AllUsers -ErrorAction SilentlyContinue | Select-Object -First 3; " +
            "foreach ($x in $j) { Write-Output \"$($x.DisplayName)|$($x.JobState)|$($x.BytesTransferred)|$($x.BytesTotal)\" }";

        string output = RunQuickPowerShell(script, timeoutMs: 2500);
        if (string.IsNullOrWhiteSpace(output))
        {
            return ("Windows Background Intelligent Transfer (BITS)", "No active BITS queue job right now");
        }

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var items = new List<string>();
        foreach (var line in lines.Take(3))
        {
            var p = line.Split('|');
            if (p.Length < 4) continue;
            _ = long.TryParse(p[2], out long done);
            _ = long.TryParse(p[3], out long total);
            string sizeTxt = total > 0
                ? $"{NetworkFormatHelper.FormatBytes(done)} / {NetworkFormatHelper.FormatBytes(total)}"
                : NetworkFormatHelper.FormatBytes(done);
            items.Add($"{p[0]} [{p[1]}]: {sizeTxt}");
        }

        return ("BITS Transfer Queue", items.Count > 0 ? string.Join(" ; ", items) : "BITS idle");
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

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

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
