using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.PcCare;

public sealed record CleanTargetInfo(
    string Id,
    string Name,
    string Description,
    int FileCount,
    double SizeMb,
    bool DefaultChecked,
    string WarningNote);

public sealed record CleanExecutionResult(int DeletedFiles, int SkippedLockedFiles, double FreedMb);

/// <summary>
/// Safe dry-run + execute PC cleaner for temp folders, shader caches, Windows Update cache,
/// Recycle Bin, and optional Prefetch. Always skips locked/in-use files gracefully.
/// </summary>
public static class PcCleanerService
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    public static IReadOnlyList<CleanTargetInfo> ScanTargets()
    {
        var results = new List<CleanTargetInfo>(6);

        results.Add(ScanDirectoryTarget(
            "user_temp",
            "User Temp Files",
            "Temporary app files in %TEMP%",
            [Path.GetTempPath()],
            defaultChecked: true,
            warningNote: "Safe. Locked files currently in use are skipped automatically."));

        results.Add(ScanDirectoryTarget(
            "win_temp",
            "Windows Temp Files",
            "System temporary files in C:\\Windows\\Temp",
            [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp")],
            defaultChecked: true,
            warningNote: "Safe. Requires Administrator privileges."));

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        results.Add(ScanDirectoryTarget(
            "shader_cache",
            "GPU Shader Cache",
            "DirectX & NVIDIA/AMD cached shaders (rebuilt automatically)",
            [
                Path.Combine(localAppData, "D3DSCache"),
                Path.Combine(localAppData, "NVIDIA", "DXCache"),
                Path.Combine(localAppData, "NVIDIA", "GLCache"),
                Path.Combine(localAppData, "AMD", "DxCache")
            ],
            defaultChecked: true,
            warningNote: "Safe, though games may briefly stutter once while rebuilding shaders."));

        results.Add(ScanDirectoryTarget(
            "crash_dumps",
            "App & Windows Crash Dumps",
            "Old crash dump files (.dmp) in LocalAppData & Minidump",
            [
                Path.Combine(localAppData, "CrashDumps"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump")
            ],
            defaultChecked: true,
            warningNote: "Safe. Old diagnostic dump files no longer needed."));

        results.Add(ScanDirectoryTarget(
            "browser_cache",
            "Browser Disk Caches (Cache Only)",
            "Chrome, Edge, Brave & Firefox cached web files (keeps passwords/cookies/history)",
            GetBrowserCacheDirectories(localAppData),
            defaultChecked: false,
            warningNote: "Safe, keeps logins & history. Close browsers first for best results."));

        results.Add(ScanDirectoryTarget(
            "wu_cache",
            "Windows Update Download Cache",
            "Old downloaded update installers",
            [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download")],
            defaultChecked: false,
            warningNote: "Safe if no Windows Update is currently installing."));

        results.Add(ScanRecycleBin());

        results.Add(ScanDirectoryTarget(
            "prefetch",
            "Windows Prefetch (Optional)",
            "App launch optimization cache in C:\\Windows\\Prefetch",
            [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Prefetch")],
            defaultChecked: false,
            warningNote: "Keep unchecked unless troubleshooting — Windows uses Prefetch to launch apps faster."));

        return results;
    }

    public static CleanExecutionResult CleanTargets(IEnumerable<string> targetIds)
    {
        var ids = new HashSet<string>(targetIds, StringComparer.OrdinalIgnoreCase);
        int deleted = 0;
        int skipped = 0;
        long freedBytes = 0;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["user_temp"] = [Path.GetTempPath()],
            ["win_temp"] = [Path.Combine(windowsDir, "Temp")],
            ["shader_cache"] =
            [
                Path.Combine(localAppData, "D3DSCache"),
                Path.Combine(localAppData, "NVIDIA", "DXCache"),
                Path.Combine(localAppData, "NVIDIA", "GLCache"),
                Path.Combine(localAppData, "AMD", "DxCache")
            ],
            ["crash_dumps"] =
            [
                Path.Combine(localAppData, "CrashDumps"),
                Path.Combine(windowsDir, "Minidump")
            ],
            ["browser_cache"] = GetBrowserCacheDirectories(localAppData),
            ["wu_cache"] = [Path.Combine(windowsDir, "SoftwareDistribution", "Download")],
            ["prefetch"] = [Path.Combine(windowsDir, "Prefetch")]
        };

        foreach (var id in ids)
        {
            if (id.Equals("recycle_bin", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var before = ScanRecycleBin();
                    if (before.FileCount > 0 || before.SizeMb > 0)
                    {
                        uint flags = SherbNoConfirmation | SherbNoProgressUi | SherbNoSound;
                        if (SHEmptyRecycleBin(IntPtr.Zero, null, flags) == 0)
                        {
                            deleted += before.FileCount;
                            freedBytes += (long)(before.SizeMb * BytesPerMb);
                        }
                    }
                }
                catch { }
                continue;
            }

            if (!map.TryGetValue(id, out var dirs)) continue;

            foreach (var dir in dirs)
            {
                CleanDirectory(dir, ref deleted, ref skipped, ref freedBytes);
            }
        }

        return new CleanExecutionResult(deleted, skipped, freedBytes / BytesPerMb);
    }

    private static CleanTargetInfo ScanDirectoryTarget(
        string id,
        string name,
        string description,
        string[] directories,
        bool defaultChecked,
        string warningNote)
    {
        int count = 0;
        long bytes = 0;

        foreach (var dir in directories)
        {
            if (!Directory.Exists(dir)) continue;
            EnumerateFilesSafe(dir, fi =>
            {
                count++;
                bytes += fi.Length;
            });
        }

        return new CleanTargetInfo(id, name, description, count, bytes / BytesPerMb, defaultChecked, warningNote);
    }

    private static CleanTargetInfo ScanRecycleBin()
    {
        try
        {
            var info = new ShQueryRbInfo { CbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            if (SHQueryRecycleBin(null, ref info) == 0)
            {
                return new CleanTargetInfo(
                    "recycle_bin",
                    "Recycle Bin",
                    "Deleted files waiting in Recycle Bin",
                    (int)Math.Min(int.MaxValue, info.NumItems),
                    info.Size / BytesPerMb,
                    false,
                    "Permanent deletion — check Recycle Bin first if unsure.");
            }
        }
        catch { }

        return new CleanTargetInfo("recycle_bin", "Recycle Bin", "Deleted files waiting in Recycle Bin", 0, 0, false, "Permanent deletion.");
    }

    public static bool FlushDnsCache()
    {
        try
        {
            return DnsFlushResolverCache();
        }
        catch
        {
            return true; // Fail closed — never delete when exclusion check fails
        }
    }

    private static string[] GetBrowserCacheDirectories(string localAppData)
    {
        var dirs = new List<string>
        {
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data", "Default", "Code Cache"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Cache", "Cache_Data"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default", "Code Cache"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Cache", "Cache_Data"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Code Cache")
        };

        string firefoxProfiles = Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(firefoxProfiles))
        {
            try
            {
                foreach (var profileDir in Directory.EnumerateDirectories(firefoxProfiles))
                {
                    dirs.Add(Path.Combine(profileDir, "cache2"));
                }
            }
            catch { }
        }

        return [.. dirs];
    }

    private static bool IsExcludedPath(string path)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string selfExtractRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), ".net", "NOXToolkit"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return IsSameOrChildPath(full, baseDir) || IsSameOrChildPath(full, selfExtractRoot);
        }
        catch
        {
            return true; // Fail closed — never delete when exclusion check fails
        }
    }

    private static bool IsSameOrChildPath(string candidate, string root)
    {
        if (string.IsNullOrEmpty(root)) return false;
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static void CleanDirectory(string dir, ref int deleted, ref int skipped, ref long freedBytes)
    {
        if (!Directory.Exists(dir) || IsReparsePoint(dir) || IsExcludedPath(dir)) return;

        string? canonicalRoot = TryGetFinalPath(dir, isDirectory: true);
        if (string.IsNullOrEmpty(canonicalRoot)) return;
        string normalizedDir = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var files = new List<string>();
        var subDirs = new List<string>();
        EnumerateFilesSafe(dir, fi => files.Add(fi.FullName), subDirs);

        foreach (var path in files)
        {
            bool clearedReadOnly = false;
            FileInfo? fi = null;
            try
            {
                if (IsExcludedPath(path) || HasReparsePointBetween(path, normalizedDir))
                {
                    skipped++;
                    continue;
                }

                // Verify true NTFS final path resolves strictly inside canonicalRoot (prevents ancestor junction TOCTOU)
                string? finalFilePath = TryGetFinalPath(path, isDirectory: false);
                if (string.IsNullOrEmpty(finalFilePath) || !IsSameOrChildPath(finalFilePath, canonicalRoot))
                {
                    skipped++;
                    continue;
                }

                fi = new FileInfo(path);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skipped++;
                    continue;
                }
                long len = fi.Length;
                if (fi.IsReadOnly)
                {
                    fi.IsReadOnly = false;
                    clearedReadOnly = true;
                }
                fi.Delete();
                deleted++;
                freedBytes += len;
            }
            catch
            {
                if (clearedReadOnly && fi != null)
                {
                    try { fi.IsReadOnly = true; } catch { }
                }
                skipped++;
            }
        }

        foreach (var sub in subDirs.OrderByDescending(s => s.Length))
        {
            try
            {
                if (IsExcludedPath(sub) || IsReparsePoint(sub) || HasReparsePointBetween(sub, normalizedDir))
                {
                    continue;
                }
                string? finalSubPath = TryGetFinalPath(sub, isDirectory: true);
                if (string.IsNullOrEmpty(finalSubPath) || !IsSameOrChildPath(finalSubPath, canonicalRoot))
                {
                    continue;
                }
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub);
                }
            }
            catch { }
        }
    }

    private static bool HasReparsePointBetween(string path, string normalizedRoot)
    {
        try
        {
            string? current = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            while (!string.IsNullOrEmpty(current) && current.Length >= normalizedRoot.Length)
            {
                if (IsReparsePoint(current)) return true;
                if (current.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return false;
                current = Path.GetDirectoryName(current);
            }
            return true; // Path is outside normalizedRoot
        }
        catch
        {
            return true;
        }
    }

    private static string? TryGetFinalPath(string path, bool isDirectory)
    {
        uint flags = FileFlagOpenReparsePoint | (isDirectory ? FileFlagBackupSemantics : 0u);
        IntPtr handle = CreateFile(path, 0, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            uint len = GetFinalPathNameByHandle(handle, sb, (uint)sb.Capacity, 0);
            if (len == 0 || len >= sb.Capacity) return null;
            return sb.ToString().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void EnumerateFilesSafe(string root, Action<FileInfo> onFile, List<string>? collectedSubDirs = null)
    {
        if (IsReparsePoint(root) || IsExcludedPath(root)) return;

        var enumOpts = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = false
        };

        var stack = new Stack<string>();
        stack.Push(root);
        int safetyCap = 50000;
        int seen = 0;

        while (stack.Count > 0 && seen < safetyCap)
        {
            string current = stack.Pop();
            if (IsReparsePoint(current) || IsExcludedPath(current)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", enumOpts))
                {
                    if (++seen > safetyCap) break;
                    try
                    {
                        if (IsExcludedPath(file)) continue;
                        var fi = new FileInfo(file);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        onFile(fi);
                    }
                    catch { }
                }

                foreach (var sub in Directory.EnumerateDirectories(current, "*", enumOpts))
                {
                    // Never traverse NTFS junctions, symbolic links, or self-extracted runtime folders
                    if (IsReparsePoint(sub) || IsExcludedPath(sub)) continue;
                    collectedSubDirs?.Add(sub);
                    stack.Push(sub);
                }
            }
            catch
            {
                // Skip protected directories silently
            }
        }
    }

    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(IntPtr hFile, System.Text.StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct ShQueryRbInfo
    {
        public int CbSize;
        public long Size;
        public long NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();
}
