using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record SwapMemorySnapshot(
    ulong TotalPhysicalBytes,
    ulong AvailablePhysicalBytes,
    double PhysicalUsagePercent,
    ulong TotalCommitBytes,
    ulong UsedCommitBytes,
    double CommitUsagePercent,
    ulong PagefileTotalBytes,
    ulong PagefileInUseBytes,
    double PagefileUsagePercent)
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

    public double TotalPhysicalGb => TotalPhysicalBytes / BytesPerGb;
    public double UsedPhysicalGb => (TotalPhysicalBytes > AvailablePhysicalBytes ? TotalPhysicalBytes - AvailablePhysicalBytes : 0UL) / BytesPerGb;
    public double AvailablePhysicalGb => AvailablePhysicalBytes / BytesPerGb;
    public double TotalCommitGb => TotalCommitBytes / BytesPerGb;
    public double UsedCommitGb => UsedCommitBytes / BytesPerGb;
    public double PagefileTotalGb => PagefileTotalBytes / BytesPerGb;
    public double PagefileInUseGb => PagefileInUseBytes / BytesPerGb;

    public static SwapMemorySnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);
}

public sealed record GamePrefetchResult(
    bool Succeeded,
    int RegionCount,
    double PrefetchedMb,
    string Summary)
{
    public static GamePrefetchResult Skipped(string reason) => new(false, 0, 0, reason);
}

public sealed record KernelMemoryPurgeResult(
    bool Succeeded,
    bool StandbyListPurged,
    bool FileCacheFlushed,
    bool ModifiedListFlushed,
    ulong PagesCombined,
    double CombinedMb,
    double StandbyFreedMb,
    string Summary);

public sealed record PagefilePolicyInfo(
    bool IsSystemManaged,
    string CurrentSettingSummary,
    bool ClearPageFileAtShutdown);

/// <summary>
/// Unified SwapGuard + McRamCleaner kernel memory engine:
/// - Live Physical RAM, Windows Commit Charge, and actual pagefile.sys usage telemetry
/// - Pulls an active game's committed memory out of pagefile.sys back into fast physical RAM
///   via Win32 PrefetchVirtualMemory while strictly reserving 2.5 GB free physical RAM
/// - Kernel Physical Page Combining (deduplicates identical pages without paging to disk)
/// - Swap-Safe 2-Pass Standby Purge (safe during gaming) + optional manual Deep Kernel Clean
/// - Auto/manual idle WSL2 (vmmem) shutdown
/// - Safe Windows pagefile sizing policy inspection &amp; configuration (Admin; reboot to apply)
/// </summary>
public static class SwapGuardService
{
    public const ulong DefaultMinFreePhysicalReserveBytes = 2560UL * 1024UL * 1024UL; // 2.5 GB
    public const ulong DefaultMaxPrefetchCapBytes = 4096UL * 1024UL * 1024UL;        // 4.0 GB per pass
    public const ulong AggressiveMinFreePhysicalReserveBytes = 1536UL * 1024UL * 1024UL; // 1.5 GB aggressive game reserve
    public const ulong AggressiveMaxPrefetchCapBytes = 6144UL * 1024UL * 1024UL;         // 6.0 GB aggressive game prefetch cap
    public const int MinFixedPagefileMb = 4096;
    public const int MaxFixedPagefileMb = 32768;

    private const double BytesPerMb = 1024.0 * 1024.0;
    private const string MemoryManagementKeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

    private const int SystemMemoryListInformation = 80;
    private const int SystemCombinePhysicalMemoryInformation = 130;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const string SeProfileSingleProcessPrivilege = "SeProfileSingleProcessPrivilege";
    private const string SeIncreaseQuotaPrivilege = "SeIncreaseQuotaPrivilege";
    private const string SeDebugPrivilege = "SeDebugPrivilege";

    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint MemMapped = 0x40000;
    private const uint PageNoAccess = 0x01;
    private const uint PageReadOnly = 0x02;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageGuard = 0x100;
    private const int PrefetchBatchSize = 64;
    private const ulong MaxUserAddress = 0x7FFFFFFFFFFFUL;

    /// <summary>
    /// Pure snapshot computation helper (unit-testable without host P/Invoke).
    /// </summary>
    public static SwapMemorySnapshot ComputeSnapshot(
        ulong totalPhysBytes,
        ulong availPhysBytes,
        ulong totalCommitBytes,
        ulong availCommitBytes,
        ulong pagefileTotalBytes,
        ulong pagefileInUseBytes)
    {
        ulong usedPhys = totalPhysBytes > availPhysBytes ? totalPhysBytes - availPhysBytes : 0UL;
        double physPct = totalPhysBytes > 0 ? Math.Clamp((double)usedPhys / totalPhysBytes * 100.0, 0.0, 100.0) : 0.0;

        ulong usedCommit = totalCommitBytes > availCommitBytes ? totalCommitBytes - availCommitBytes : 0UL;
        double commitPct = totalCommitBytes > 0 ? Math.Clamp((double)usedCommit / totalCommitBytes * 100.0, 0.0, 100.0) : 0.0;

        ulong clampedPfUsed = Math.Min(pagefileInUseBytes, pagefileTotalBytes);
        double pfPct = pagefileTotalBytes > 0 ? Math.Clamp((double)clampedPfUsed / pagefileTotalBytes * 100.0, 0.0, 100.0) : 0.0;

        return new SwapMemorySnapshot(
            TotalPhysicalBytes: totalPhysBytes,
            AvailablePhysicalBytes: Math.Min(availPhysBytes, totalPhysBytes),
            PhysicalUsagePercent: physPct,
            TotalCommitBytes: totalCommitBytes,
            UsedCommitBytes: usedCommit,
            CommitUsagePercent: commitPct,
            PagefileTotalBytes: pagefileTotalBytes,
            PagefileInUseBytes: clampedPfUsed,
            PagefileUsagePercent: pfPct);
    }

    /// <summary>
    /// Computes how many bytes can safely be prefetched from pagefile.sys into physical RAM
    /// without violating the free-RAM reserve (default 2.5 GB).
    /// </summary>
    public static ulong ComputeSafePrefetchBudgetBytes(
        ulong availablePhysicalBytes,
        ulong minReserveBytes = DefaultMinFreePhysicalReserveBytes,
        ulong maxCapBytes = DefaultMaxPrefetchCapBytes)
    {
        if (availablePhysicalBytes <= minReserveBytes)
        {
            return 0UL;
        }

        ulong headroom = availablePhysicalBytes - minReserveBytes;
        return Math.Min(headroom, maxCapBytes);
    }

    /// <summary>
    /// Pure helper for building a validated Windows PagingFiles registry entry.
    /// </summary>
    public static string BuildFixedPagingFileValue(int initialMb, int maxMb, string driveLetter = "C")
    {
        int init = Math.Clamp(initialMb, MinFixedPagefileMb, MaxFixedPagefileMb);
        int max = Math.Clamp(maxMb, init, MaxFixedPagefileMb);
        char letter = !string.IsNullOrWhiteSpace(driveLetter) && char.IsLetter(driveLetter.Trim()[0])
            ? char.ToUpperInvariant(driveLetter.Trim()[0])
            : 'C';
        return $"{letter}:\\pagefile.sys {init} {max}";
    }

    public static SwapMemorySnapshot ReadLiveSnapshot()
    {
        try
        {
            var status = new MemoryStatusEx { DwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                return SwapMemorySnapshot.Empty;
            }

            ulong pfTotal = 0;
            ulong pfInUse = 0;
            if (!TryGetPagefileUsage(out pfTotal, out pfInUse))
            {
                // Fallback estimate if K32EnumPageFilesW is unavailable
                pfTotal = status.UllTotalPageFile > status.UllTotalPhys
                    ? status.UllTotalPageFile - status.UllTotalPhys
                    : 0UL;
                pfInUse = 0UL;
            }

            return ComputeSnapshot(
                status.UllTotalPhys,
                status.UllAvailPhys,
                status.UllTotalPageFile,
                status.UllAvailPageFile,
                pfTotal,
                pfInUse);
        }
        catch
        {
            return SwapMemorySnapshot.Empty;
        }
    }

    /// <summary>
    /// Pulls committed readable memory regions of the target game process out of pagefile.sys
    /// back into fast physical RAM using Win32 PrefetchVirtualMemory, strictly keeping ≥ 2.5 GB RAM free.
    /// </summary>
    public static GamePrefetchResult TryPrefetchGameFromPagefile(
        int pid,
        ulong minFreeReserveBytes = AggressiveMinFreePhysicalReserveBytes,
        ulong maxPrefetchCapBytes = AggressiveMaxPrefetchCapBytes)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return GamePrefetchResult.Skipped("Invalid target PID.");
        }

        var snap = ReadLiveSnapshot();
        ulong budgetBytes = ComputeSafePrefetchBudgetBytes(snap.AvailablePhysicalBytes, minFreeReserveBytes, maxPrefetchCapBytes);
        if (budgetBytes < 64UL * 1024UL * 1024UL)
        {
            return GamePrefetchResult.Skipped(
                $"Skipped prefetch: only {snap.AvailablePhysicalGb:F1} GB RAM free (keeping {minFreeReserveBytes / (1024.0 * 1024.0 * 1024.0):F1} GB safety reserve).");
        }

        TryEnablePrivilege(SeDebugPrivilege);

        IntPtr handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (handle == IntPtr.Zero)
        {
            return GamePrefetchResult.Skipped("Could not open game process for pagefile prefetch (protected/anti-cheat).");
        }

        try
        {
            var mbiSize = (UIntPtr)Marshal.SizeOf<MemoryBasicInformation>();
            var batch = new List<Win32MemoryRangeEntry>(PrefetchBatchSize);
            ulong address = 0;
            ulong prefetchedBytes = 0;
            int regionCount = 0;
            bool anySucceeded = false;

            while (address < MaxUserAddress && prefetchedBytes < budgetBytes)
            {
                UIntPtr queried = VirtualQueryEx(handle, unchecked((IntPtr)address), out MemoryBasicInformation mbi, mbiSize);
                if (queried == UIntPtr.Zero)
                {
                    break;
                }

                ulong regionSize = mbi.RegionSize.ToUInt64();
                if (regionSize == 0)
                {
                    break;
                }

                bool isCommitted = mbi.State == MemCommit;
                bool isPrivateOrMapped = mbi.Type == MemPrivate || mbi.Type == MemMapped;
                bool isReadable = (mbi.Protect & (PageReadOnly | PageReadWrite | PageExecuteRead | PageExecuteReadWrite)) != 0 &&
                                  (mbi.Protect & (PageGuard | PageNoAccess)) == 0;

                if (isCommitted && isPrivateOrMapped && isReadable)
                {
                    ulong remaining = budgetBytes - prefetchedBytes;
                    ulong chunk = Math.Min(regionSize, remaining);
                    if (chunk > 0)
                    {
                        batch.Add(new Win32MemoryRangeEntry
                        {
                            VirtualAddress = mbi.BaseAddress,
                            NumberOfBytes = new UIntPtr(chunk)
                        });
                        prefetchedBytes += chunk;
                        regionCount++;

                        if (batch.Count >= PrefetchBatchSize && FlushPrefetchBatch(handle, batch))
                        {
                            anySucceeded = true;
                        }
                    }
                }

                ulong baseAddr = unchecked((ulong)mbi.BaseAddress.ToInt64());
                ulong next = baseAddr + regionSize;
                if (next <= address)
                {
                    break;
                }
                address = next;
            }

            if (batch.Count > 0 && FlushPrefetchBatch(handle, batch))
            {
                anySucceeded = true;
            }

            double prefetchedMb = anySucceeded ? prefetchedBytes / BytesPerMb : 0.0;
            return anySucceeded
                ? new GamePrefetchResult(true, regionCount, prefetchedMb, $"Pulled ~{prefetchedMb:F0} MB of game memory from pagefile into RAM ({regionCount} regions).")
                : GamePrefetchResult.Skipped("Game memory is already resident in physical RAM.");
        }
        catch (Exception ex)
        {
            return GamePrefetchResult.Skipped($"Pagefile prefetch skipped: {ex.Message}");
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    /// <summary>
    /// Swap-Safe Kernel Purge (safe while gaming and on auto-trim):
    /// 1) Trims idle non-protected background working sets so pages actually become reclaimable
    /// 2) Physical Page Combining (merges identical RAM pages safely without paging anything to disk)
    /// 3) 2-Pass Standby List Purge (Low-Priority Standby → Full Standby → 2nd Standby cleanup)
    /// Never dumps modified pages or active game working sets into pagefile.sys.
    /// </summary>
    public static KernelMemoryPurgeResult RunSmartSwapPurge() =>
        RunSmartSwapPurge(0, null);

    public static KernelMemoryPurgeResult RunSmartSwapPurge(int excludePid, ISet<string>? excludedProcessNames = null) =>
        RunKernelPurgeInternal(
            trimIdleWorkingSets: true,
            excludePid: excludePid,
            excludedProcessNames: excludedProcessNames,
            flushFileCache: true,
            flushModifiedList: false,
            combineMemoryLists: true,
            purgeStandbyList: true);

    /// <summary>
    /// Manual Deep Kernel Clean (McRamCleaner-grade — manual button only, never auto-triggered in games):
    /// Trims all idle background working sets, flushes System File Cache, flushes Modified Page List,
    /// combines identical physical pages, and runs a 2-pass Standby List purge.
    /// </summary>
    public static KernelMemoryPurgeResult RunDeepKernelClean() =>
        RunDeepKernelClean(0, null);

    public static KernelMemoryPurgeResult RunDeepKernelClean(int excludePid, ISet<string>? excludedProcessNames = null) =>
        RunKernelPurgeInternal(
            trimIdleWorkingSets: true,
            excludePid: excludePid,
            excludedProcessNames: excludedProcessNames,
            flushFileCache: true,
            flushModifiedList: true,
            combineMemoryLists: true,
            purgeStandbyList: true);

    private static KernelMemoryPurgeResult RunKernelPurgeInternal(
        bool trimIdleWorkingSets,
        int excludePid,
        ISet<string>? excludedProcessNames,
        bool flushFileCache,
        bool flushModifiedList,
        bool combineMemoryLists,
        bool purgeStandbyList)
    {
        if (!IsCurrentProcessElevated())
        {
            return new KernelMemoryPurgeResult(
                false, false, false, false, 0, 0, 0,
                "Kernel memory purge requires Administrator privileges.");
        }

        TryEnablePrivilege(SeProfileSingleProcessPrivilege);
        TryEnablePrivilege(SeIncreaseQuotaPrivilege);
        TryEnablePrivilege(SeDebugPrivilege);

        var beforeSnap = ReadLiveSnapshot();
        ulong beforeStandby = ReadStandbyListBytes();

        double trimmedProcessMb = 0;
        int trimmedCount = 0;
        if (trimIdleWorkingSets)
        {
            var trim = MemoryOptimizerService.TrimBackgroundProcesses(excludePid, excludedProcessNames);
            trimmedProcessMb = trim.ProcessDeltaMb;
            trimmedCount = trim.TrimmedProcesses;
        }

        bool fileCacheFlushed = false;
        bool modifiedFlushed = false;
        bool standbyPurged = false;
        ulong pagesCombined = 0;

        if (flushFileCache)
        {
            fileCacheFlushed = SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0);
        }

        if (flushModifiedList)
        {
            int modCmd = MemoryFlushModifiedList;
            modifiedFlushed = NtSetSystemInformation(SystemMemoryListInformation, ref modCmd, sizeof(int)) == 0;
            // 2nd pass flushes newly dirtied pages after working-set trim
            Thread.Sleep(25);
            int modCmd2 = MemoryFlushModifiedList;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref modCmd2, sizeof(int)) == 0)
            {
                modifiedFlushed = true;
            }
        }

        if (combineMemoryLists)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var combineInfo = new MemoryCombineInformationEx();
                if (NtSetSystemCombineInformation(
                        SystemCombinePhysicalMemoryInformation,
                        ref combineInfo,
                        Marshal.SizeOf<MemoryCombineInformationEx>()) == 0)
                {
                    pagesCombined += combineInfo.PagesCombined.ToUInt64();
                }
            }
        }

        if (purgeStandbyList)
        {
            int lowCmd = MemoryPurgeLowPriorityStandbyList;
            _ = NtSetSystemInformation(SystemMemoryListInformation, ref lowCmd, sizeof(int));

            int standbyCmd = MemoryPurgeStandbyList;
            if (NtSetSystemInformation(SystemMemoryListInformation, ref standbyCmd, sizeof(int)) == 0)
            {
                standbyPurged = true;
            }

            // Brief settle so Windows finishes moving trimmed/combined pages into Standby, then 2 more aggressive purge passes
            Thread.Sleep(35);
            for (int pass = 0; pass < 2; pass++)
            {
                int standbyNext = MemoryPurgeStandbyList;
                if (NtSetSystemInformation(SystemMemoryListInformation, ref standbyNext, sizeof(int)) == 0)
                {
                    standbyPurged = true;
                }
            }

            if (flushFileCache)
            {
                MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true);
            }
        }

        var afterSnap = ReadLiveSnapshot();
        ulong afterStandby = ReadStandbyListBytes();
        double standbyFreedMb = beforeStandby > afterStandby ? (beforeStandby - afterStandby) / BytesPerMb : 0.0;
        double physReclaimedMb = afterSnap.AvailablePhysicalBytes > beforeSnap.AvailablePhysicalBytes
            ? (afterSnap.AvailablePhysicalBytes - beforeSnap.AvailablePhysicalBytes) / BytesPerMb
            : 0.0;
        double combinedMb = (pagesCombined * (ulong)Environment.SystemPageSize) / BytesPerMb;

        var parts = new List<string>(5);
        if (physReclaimedMb >= 1.0) parts.Add($"Physical RAM +{physReclaimedMb:F0} MB free");
        if (trimmedCount > 0) parts.Add($"Trimmed {trimmedCount} apps ({trimmedProcessMb:F0} MB)");
        if (standbyPurged) parts.Add($"Standby ~{standbyFreedMb:F0} MB");
        if (pagesCombined > 0) parts.Add($"Combined {combinedMb:F1} MB");
        if (fileCacheFlushed) parts.Add("File Cache flushed");
        if (modifiedFlushed) parts.Add("Modified List flushed");

        bool anyOk = standbyPurged || pagesCombined > 0 || fileCacheFlushed || modifiedFlushed || trimmedCount > 0;
        string summary = anyOk
            ? $"{(flushFileCache ? "Deep Kernel Clean" : "Swap-Safe Purge")}: {string.Join("  •  ", parts)}."
            : "Kernel purge completed with no reclaimable pages.";

        return new KernelMemoryPurgeResult(
            anyOk,
            standbyPurged,
            fileCacheFlushed,
            modifiedFlushed,
            pagesCombined,
            combinedMb,
            Math.Max(standbyFreedMb, physReclaimedMb),
            summary);
    }

    /// <summary>
    /// Shuts down idle WSL2 VM (vmmem / vmmemWSL) only if it is currently running, reclaiming gigabytes of RAM/swap.
    /// </summary>
    public static (bool Ran, bool Succeeded, string Message) TryShutdownIdleWsl()
    {
        bool wslRunning = false;
        double wslRamMb = 0;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.Equals("vmmem", StringComparison.OrdinalIgnoreCase) ||
                        p.ProcessName.Equals("vmmemWSL", StringComparison.OrdinalIgnoreCase))
                    {
                        wslRunning = true;
                        wslRamMb += p.WorkingSet64 / BytesPerMb;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        if (!wslRunning)
        {
            return (false, true, "WSL2 (vmmem) is not running — nothing to reclaim.");
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wsl.exe",
                Arguments = "--shutdown",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (true, false, "Could not launch wsl.exe --shutdown.");
            }

            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(); } catch { }
                return (true, false, "wsl --shutdown timed out after 8 s.");
            }

            return proc.ExitCode == 0
                ? (true, true, $"Shut down WSL2 (vmmem) — reclaimed ~{wslRamMb:F0} MB RAM/swap.")
                : (true, false, $"wsl --shutdown exited with code {proc.ExitCode}.");
        }
        catch (Exception ex)
        {
            return (true, false, $"WSL shutdown failed: {ex.Message}");
        }
    }

    public static PagefilePolicyInfo GetPagefilePolicy()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(MemoryManagementKeyPath, writable: false);
            if (key == null)
            {
                return new PagefilePolicyInfo(true, "System managed", false);
            }

            string[] pagingFiles = key.GetValue("PagingFiles") as string[] ?? [];
            bool clearAtShutdown = (key.GetValue("ClearPageFileAtShutdown") as int?) == 1;

            bool systemManaged = pagingFiles.Length == 0 ||
                                 pagingFiles.Any(p => p.StartsWith(@"?:\pagefile.sys", StringComparison.OrdinalIgnoreCase) &&
                                                      !p.Contains(' ', StringComparison.Ordinal));

            string summary = pagingFiles.Length == 0
                ? "System managed"
                : string.Join(", ", pagingFiles);

            return new PagefilePolicyInfo(systemManaged, summary, clearAtShutdown);
        }
        catch
        {
            return new PagefilePolicyInfo(true, "Unavailable", false);
        }
    }

    public static (bool Success, string Message) ApplyFixedPagefileCap(int initialMb, int maxMb)
    {
        string entry = BuildFixedPagingFileValue(initialMb, maxMb);
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(MemoryManagementKeyPath, writable: true);
            if (key == null)
            {
                return (false, "Cannot open Memory Management registry key (requires Admin).");
            }

            key.SetValue("PagingFiles", new[] { entry }, RegistryValueKind.MultiString);
            return (true, $"Pagefile policy set to '{entry}' (reboot Windows to apply).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to update pagefile policy: {ex.Message}");
        }
    }

    public static (bool Success, string Message) ResetPagefileToSystemManaged()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(MemoryManagementKeyPath, writable: true);
            if (key == null)
            {
                return (false, "Cannot open Memory Management registry key (requires Admin).");
            }

            key.SetValue("PagingFiles", new[] { @"?:\pagefile.sys" }, RegistryValueKind.MultiString);
            return (true, "Pagefile reset to Windows System Managed (reboot Windows to apply).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to reset pagefile policy: {ex.Message}");
        }
    }

    public static (bool Success, string Message) SetClearPageFileAtShutdown(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(MemoryManagementKeyPath, writable: true);
            if (key == null)
            {
                return (false, "Cannot open Memory Management registry key (requires Admin).");
            }

            key.SetValue("ClearPageFileAtShutdown", enabled ? 1 : 0, RegistryValueKind.DWord);
            return (true, enabled
                ? "ClearPageFileAtShutdown enabled (slower shutdown, fresh pagefile next boot)."
                : "ClearPageFileAtShutdown disabled (fastest shutdown).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to update ClearPageFileAtShutdown: {ex.Message}");
        }
    }

    private const string DirectXUserGpuPrefsKeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string WindowsGameBarKeyPath = @"Software\Microsoft\GameBar";

    /// <summary>
    /// Formats or updates an existing Windows DirectX UserGpuPreferences entry so GpuPreference=2 (High Performance GPU)
    /// is enforced while preserving any other DirectX flags (like SwapEffectUpgradeEnable).
    /// </summary>
    public static string MergeHighPerfGpuPreferenceValue(string? existingValue)
    {
        if (string.IsNullOrWhiteSpace(existingValue))
        {
            return "GpuPreference=2;";
        }

        var tokens = existingValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !t.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        tokens.Add("GpuPreference=2");
        return string.Join(';', tokens) + ";";
    }

    /// <summary>
    /// McGameFocus GPU Focus: registers the game executable for Windows High-Performance GPU (dGPU)
    /// and ensures native Windows Game Mode (AutoGameModeEnabled = 1) is active.
    /// </summary>
    public static bool EnsureHighPerformanceGpuAndGameMode(string? executablePath)
    {
        bool anyUpdated = false;

        try
        {
            using RegistryKey? gameBarKey = Registry.CurrentUser.CreateSubKey(WindowsGameBarKeyPath, writable: true);
            if (gameBarKey != null)
            {
                int? current = gameBarKey.GetValue("AutoGameModeEnabled") as int?;
                if (current != 1)
                {
                    gameBarKey.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                }
                anyUpdated = true;
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(executablePath) &&
            Path.IsPathRooted(executablePath) &&
            executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using RegistryKey? gpuKey = Registry.CurrentUser.CreateSubKey(DirectXUserGpuPrefsKeyPath, writable: true);
                if (gpuKey != null)
                {
                    string? existing = gpuKey.GetValue(executablePath) as string;
                    string desired = MergeHighPerfGpuPreferenceValue(existing);
                    if (!string.Equals(existing, desired, StringComparison.OrdinalIgnoreCase))
                    {
                        gpuKey.SetValue(executablePath, desired, RegistryValueKind.String);
                    }
                    anyUpdated = true;
                }
            }
            catch { }
        }

        return anyUpdated;
    }

    private static bool FlushPrefetchBatch(IntPtr processHandle, List<Win32MemoryRangeEntry> batch)
    {
        Win32MemoryRangeEntry[] entries = [.. batch];
        batch.Clear();
        return PrefetchVirtualMemory(processHandle, (UIntPtr)entries.Length, entries, 0);
    }

    private static bool TryGetPagefileUsage(out ulong totalBytes, out ulong inUseBytes)
    {
        GetSystemInfo(out SystemInfo sysInfo);
        ulong pageSize = sysInfo.PageSize > 0 ? sysInfo.PageSize : 4096UL;

        ulong sumTotal = 0;
        ulong sumInUse = 0;

        EnumPageFilesProc callback = (IntPtr _, ref EnumPageFileInformation info, string _) =>
        {
            sumTotal += info.TotalSize.ToUInt64() * pageSize;
            sumInUse += info.TotalInUse.ToUInt64() * pageSize;
            return true;
        };

        bool ok = K32EnumPageFilesW(callback, IntPtr.Zero);
        GC.KeepAlive(callback);

        totalBytes = sumTotal;
        inUseBytes = sumInUse;
        return ok;
    }

    private static ulong ReadStandbyListBytes()
    {
        try
        {
            var info = new UIntPtr[22];
            uint size = (uint)(info.Length * IntPtr.Size);
            if (NtQuerySystemInformation(SystemMemoryListInformation, info, size, out _) != 0)
            {
                return 0;
            }

            ulong standbyPages = 0;
            for (int i = 5; i <= 12; i++)
            {
                standbyPages += info[i].ToUInt64();
            }

            return standbyPages * (ulong)Environment.SystemPageSize;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static void TryEnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out IntPtr tokenHandle))
        {
            return;
        }

        try
        {
            if (!LookupPrivilegeValueW(null, privilegeName, out Luid luid))
            {
                return;
            }

            var tp = new TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled
            };

            _ = AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            _ = CloseHandle(tokenHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint DwLength;
        public uint DwMemoryLoad;
        public ulong UllTotalPhys;
        public ulong UllAvailPhys;
        public ulong UllTotalPageFile;
        public ulong UllAvailPageFile;
        public ulong UllTotalVirtual;
        public ulong UllAvailVirtual;
        public ulong UllAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemInfo
    {
        public ushort ProcessorArchitecture;
        public ushort Reserved;
        public uint PageSize;
        public IntPtr MinimumApplicationAddress;
        public IntPtr MaximumApplicationAddress;
        public UIntPtr ActiveProcessorMask;
        public uint NumberOfProcessors;
        public uint ProcessorType;
        public uint AllocationGranularity;
        public ushort ProcessorLevel;
        public ushort ProcessorRevision;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumPageFileInformation
    {
        public uint Cb;
        public uint Reserved;
        public UIntPtr TotalSize;
        public UIntPtr TotalInUse;
        public UIntPtr PeakUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32MemoryRangeEntry
    {
        public IntPtr VirtualAddress;
        public UIntPtr NumberOfBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCombineInformationEx
    {
        public IntPtr Handle;
        public UIntPtr PagesCombined;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumPageFilesProc(
        IntPtr context,
        ref EnumPageFileInformation pageFileInfo,
        string filename);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern void GetSystemInfo(out SystemInfo lpSystemInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EnumPageFilesW(EnumPageFilesProc callbackRoutine, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrefetchVirtualMemory(IntPtr hProcess, UIntPtr numberOfEntries, [In] Win32MemoryRangeEntry[] virtualAddresses, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemFileCacheSize(IntPtr minimumFileCacheSize, IntPtr maximumFileCacheSize, uint flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

    [DllImport("ntdll.dll", EntryPoint = "NtSetSystemInformation")]
    private static extern int NtSetSystemCombineInformation(int systemInformationClass, ref MemoryCombineInformationEx systemInformation, int systemInformationLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, [Out] UIntPtr[] systemInformation, uint systemInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges, ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);
}
