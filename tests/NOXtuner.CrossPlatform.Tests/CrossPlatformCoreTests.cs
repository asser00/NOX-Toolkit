using NOXtuner.CrossPlatform.Models;
using NOXtuner.CrossPlatform.Services;
using Xunit;

namespace NOXtuner.CrossPlatform.Tests;

public sealed class CrossPlatformCoreTests
{
    [Fact]
    public void SiFormatHelper_UsesDecimal1000InternetUnits()
    {
        Assert.Equal("500 B", SiFormatHelper.FormatBytes(500));
        Assert.Equal("1.5 KB", SiFormatHelper.FormatBytes(1_500));
        Assert.Equal("2.5 MB", SiFormatHelper.FormatBytes(2_500_000));
        Assert.Equal("3.00 GB", SiFormatHelper.FormatBytes(3_000_000_000));
        Assert.Equal("1.00 MB/s", SiFormatHelper.FormatSpeed(1_000_000));
        Assert.Equal("8.0 Mbps", SiFormatHelper.FormatSpeed(1_000_000, useBitsPerSecond: true));
    }

    [Fact]
    public void LinuxParsers_ParseMemInfoProcNetDevAndProcStatAccurately()
    {
        const string memInfo = """
            MemTotal:       16384000 kB
            MemFree:         2048000 kB
            MemAvailable:    6144000 kB
            SwapTotal:       8192000 kB
            SwapFree:        6144000 kB
            """;
        var (tot, avail, swTot, swUsed) = SystemPlatformProvider.ParseLinuxMemInfo(memInfo);
        Assert.Equal(16384000UL * 1024UL, tot);
        Assert.Equal(6144000UL * 1024UL, avail);
        Assert.Equal(8192000UL * 1024UL, swTot);
        Assert.Equal(2048000UL * 1024UL, swUsed);

        const string netDev = """
            Inter-|   Receive                                                |  Transmit
             face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
                lo: 9999999    1000    0    0    0     0          0         0  9999999    1000    0    0    0     0       0          0
              eth0: 1500000    1200    0    0    0     0          0         0   400000     800    0    0    0     0       0          0
             wlan0:  500000     400    0    0    0     0          0         0   100000     200    0    0    0     0       0          0
            """;
        var (rx, tx) = SystemPlatformProvider.ParseLinuxProcNetDev(netDev);
        Assert.Equal(2_000_000L, rx);
        Assert.Equal(500_000L, tx);

        var (idle, total) = SystemPlatformProvider.ParseLinuxProcStatCpu("cpu  100 20 30 800 50 0 0 0");
        Assert.Equal(850UL, idle);
        Assert.Equal(1000UL, total);
    }

    [Fact]
    public void MacOsAndNvidiaParsers_ParseVmStatNetstatIbAndNvidiaSmiCsvAccurately()
    {
        const string vmStat = """
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages free:                               100000.
            Pages active:                             200000.
            Pages inactive:                            50000.
            Pages speculative:                         10000.
            """;
        ulong totalPhys = 16UL * 1024UL * 1024UL * 1024UL;
        var (used, avail) = SystemPlatformProvider.ParseMacVmStat(vmStat, totalPhys);
        Assert.Equal(160000UL * 16384UL, avail);
        Assert.Equal(totalPhys - avail, used);

        const string netstatIb = """
            Name  Mtu   Network       Address            Ipkts Ierrs     Ibytes    Opkts Oerrs     Obytes  Coll
            lo0   16384 <Link#1>                         10000     0   99999999    10000     0   99999999     0
            en0   1500  <Link#4>      aa:bb:cc:dd:ee:ff   5000     0    4000000     2000     0    1000000     0
            en0   1500  192.168.1     192.168.1.50        5000     0    4000000     2000     0    1000000     0
            """;
        var (rx, tx) = SystemPlatformProvider.ParseMacNetstatIb(netstatIb);
        Assert.Equal(4_000_000L, rx);
        Assert.Equal(1_000_000L, tx);

        var gpu = SystemPlatformProvider.ParseNvidiaSmiCsv("NVIDIA GeForce RTX 4070, 58, 72, 4120, 12288");
        Assert.Equal("NVIDIA GeForce RTX 4070", gpu.Name);
        Assert.Equal(58.0, gpu.TempC);
        Assert.Equal(72.0, gpu.UtilPct);
        Assert.Equal(4120.0, gpu.VramUsedMb);
        Assert.Equal(12288.0, gpu.VramTotalMb);
    }

    [Fact]
    public void CrossPlatformNetworkTracker_PersistsAcrossRestartsAndAggregatesPeriods()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOX_CrossNet_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var t1 = new DateTime(2026, 12, 21, 10, 0, 0);
            var t2 = new DateTime(2026, 12, 22, 11, 0, 0);
            using (var tracker = new CrossPlatformNetworkTracker(tempDir))
            {
                tracker.ApplyDelta(6_000_000, 1_000_000, 2.0, t1, 15);
                tracker.ApplyDelta(4_000_000, 500_000, 1.0, t2, 20);
                tracker.Flush();
            }

            using var reloaded = new CrossPlatformNetworkTracker(tempDir);
            var snap = reloaded.GetSnapshot();
            Assert.Equal(10_000_000L, snap.SessionDownloadBytes);
            Assert.Equal(1_500_000L, snap.SessionUploadBytes);
            Assert.NotEmpty(reloaded.GetPeriodHistory(CrossPlatformPeriodMode.Hourly));
            Assert.NotEmpty(reloaded.GetPeriodHistory(CrossPlatformPeriodMode.Daily));
            Assert.Single(reloaded.GetPeriodHistory(CrossPlatformPeriodMode.Weekly));
            Assert.Single(reloaded.GetPeriodHistory(CrossPlatformPeriodMode.Monthly));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void SystemPlatformProvider_ProtectsCriticalOsProcessesOnAllPlatforms()
    {
        Assert.True(SystemPlatformProvider.IsProtectedProcessName("lsass"));
        Assert.True(SystemPlatformProvider.IsProtectedProcessName("systemd"));
        Assert.True(SystemPlatformProvider.IsProtectedProcessName("kernel_task"));
        Assert.True(SystemPlatformProvider.IsProtectedProcessName("launchd"));
        Assert.False(SystemPlatformProvider.IsProtectedProcessName("firefox"));
        Assert.False(SystemPlatformProvider.SafeEndProcess(Environment.ProcessId).Success);
    }
}
