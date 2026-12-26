using System.Collections.Concurrent;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record DiskEntrySize(string Path, long Bytes, int FileCount, bool IsDirectory);

public sealed record DiskExtensionSummary(string Extension, long Bytes, int FileCount);

public sealed record DiskScanReport(
    string RootPath,
    long TotalBytes,
    int TotalFiles,
    int TotalDirectories,
    double ElapsedSeconds,
    IReadOnlyList<DiskEntrySize> TopFolders,
    IReadOnlyList<DiskEntrySize> TopFiles,
    IReadOnlyList<DiskExtensionSummary> TopExtensions);

/// <summary>
/// Stage 5 (v3.3.0) — Fast Parallel Disk Space Analyzer.
/// Skips NTFS reparse points / symlinks to prevent infinite loops and reports
/// largest folders, largest files, and extension breakdown.
/// </summary>
public static class DiskSpaceAnalyzerService
{
    public static Task<DiskScanReport> ScanAsync(
        string rootPath,
        int topCount = 25,
        CancellationToken ct = default)
    {
        return Task.Run(() => Scan(rootPath, topCount, ct), ct);
    }

    public static DiskScanReport Scan(string rootPath, int topCount = 25, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Directory not found: {rootPath}");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var topLevelSizes = new ConcurrentDictionary<string, (long Bytes, int Files)>(StringComparer.OrdinalIgnoreCase);
        var extSizes = new ConcurrentDictionary<string, (long Bytes, int Files)>(StringComparer.OrdinalIgnoreCase);
        var largestFiles = new ConcurrentBag<DiskEntrySize>();

        long totalBytes = 0;
        int totalFiles = 0;
        int totalDirs = 0;

        string normalizedRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootSubDirs = new List<string>();

        try
        {
            foreach (var entry in new DirectoryInfo(rootPath).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                if (entry is FileInfo fi)
                {
                    long len = SafeLength(fi);
                    Interlocked.Add(ref totalBytes, len);
                    Interlocked.Increment(ref totalFiles);
                    AccumulateExt(extSizes, fi.Extension, len);
                    largestFiles.Add(new DiskEntrySize(fi.FullName, len, 1, false));
                }
                else if (entry is DirectoryInfo di)
                {
                    rootSubDirs.Add(di.FullName);
                }
            }
        }
        catch (UnauthorizedAccessException) { }

        Parallel.ForEach(rootSubDirs, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) }, subDir =>
        {
            long dirBytes = 0;
            int dirFiles = 0;
            var localTop = new List<DiskEntrySize>(topCount + 1);
            var stack = new Stack<string>();
            stack.Push(subDir);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string current = stack.Pop();
                Interlocked.Increment(ref totalDirs);

                try
                {
                    var di = new DirectoryInfo(current);
                    foreach (var fsi in di.EnumerateFileSystemInfos())
                    {
                        if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (fsi is FileInfo fi)
                        {
                            long len = SafeLength(fi);
                            dirBytes += len;
                            dirFiles++;
                            AccumulateExt(extSizes, fi.Extension, len);
                            if (localTop.Count < topCount || len > localTop[^1].Bytes)
                            {
                                localTop.Add(new DiskEntrySize(fi.FullName, len, 1, false));
                                localTop.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
                                if (localTop.Count > topCount) localTop.RemoveAt(localTop.Count - 1);
                            }
                        }
                        else if (fsi is DirectoryInfo child)
                        {
                            stack.Push(child.FullName);
                        }
                    }
                }
                catch { }
            }

            foreach (var item in localTop) largestFiles.Add(item);
            topLevelSizes[subDir] = (dirBytes, dirFiles);
            Interlocked.Add(ref totalBytes, dirBytes);
            Interlocked.Add(ref totalFiles, dirFiles);
        });

        sw.Stop();

        var topFolders = topLevelSizes
            .OrderByDescending(kv => kv.Value.Bytes)
            .Take(topCount)
            .Select(kv => new DiskEntrySize(kv.Key, kv.Value.Bytes, kv.Value.Files, true))
            .ToList();

        var topFilesList = largestFiles
            .OrderByDescending(f => f.Bytes)
            .Take(topCount)
            .ToList();

        var topExts = extSizes
            .OrderByDescending(kv => kv.Value.Bytes)
            .Take(topCount)
            .Select(kv => new DiskExtensionSummary(kv.Key, kv.Value.Bytes, kv.Value.Files))
            .ToList();

        return new DiskScanReport(
            normalizedRoot,
            totalBytes,
            totalFiles,
            totalDirs,
            Math.Round(sw.Elapsed.TotalSeconds, 2),
            topFolders,
            topFilesList,
            topExts);
    }

    private static long SafeLength(FileInfo fi)
    {
        try { return fi.Length; } catch { return 0; }
    }

    private static void AccumulateExt(ConcurrentDictionary<string, (long Bytes, int Files)> dict, string ext, long len)
    {
        string key = string.IsNullOrWhiteSpace(ext) ? "(no ext)" : ext.ToLowerInvariant();
        dict.AddOrUpdate(key, (len, 1), (_, prev) => (prev.Bytes + len, prev.Files + 1));
    }
}
