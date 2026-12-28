using System.IO;
using NOXtuner.Core.Services.Profiles;
using NOXtuner.Core.Services.Security;
using NOXtuner.Core.Services.Toolbox;
using NOXtuner.Core.Services.Updates;
using Xunit;

namespace NOXtuner.Tests;

public sealed class Stage3To7Tests
{
    [Fact]
    public void AutoUpdate_SemVerComparison_HandlesTagsAndSuffixes()
    {
        Assert.True(AutoUpdateService.CompareSemVer("2.8.2", "v3.1.0") < 0);
        Assert.True(AutoUpdateService.CompareSemVer("v3.1.0", "3.1.0") == 0);
        Assert.True(AutoUpdateService.CompareSemVer("4.0.0", "3.4.9") > 0);
        Assert.True(AutoUpdateService.CompareSemVer("3.1.0-beta", "3.1.0") == 0);
    }

    [Fact]
    public void AutoUpdate_SelectsTinyPatchOnModularInstallAndFullSetupOnLegacy()
    {
        var assets = new[]
        {
            new ReleaseAssetInfo("NOXToolkit-Setup-win-x64.exe", "https://example.test/setup.exe", 75_000_000),
            new ReleaseAssetInfo("NOXToolkit-Patch-v3.1.0-win-x64.exe", "https://example.test/patch.exe", 950_000),
            new ReleaseAssetInfo("NOXToolkit-Windows-Flagship-win-x64.zip", "https://example.test/zip.zip", 80_000_000),
        };

        var (modularAsset, isPatch) = AutoUpdateService.SelectBestAsset(assets, isModularInstall: true);
        Assert.True(isPatch);
        Assert.Equal("NOXToolkit-Patch-v3.1.0-win-x64.exe", modularAsset?.Name);

        var (legacyAsset, legacyIsPatch) = AutoUpdateService.SelectBestAsset(assets, isModularInstall: false);
        Assert.False(legacyIsPatch);
        Assert.Equal("NOXToolkit-Setup-win-x64.exe", legacyAsset?.Name);
    }

    [Fact]
    public void AutoUpdate_Sha256ParsingAndVerification_PassesMatchAndRejectsMismatch()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"nox_sha_test_{Guid.NewGuid():N}.bin");
        try
        {
            File.WriteAllText(tmp, "NOX Toolkit v3.1.0 test payload");
            string realHash = AutoUpdateService.ComputeFileSha256(tmp);
            string sums = $"{realHash}  NOXToolkit-Patch-v3.1.0-win-x64.exe\n";

            string? parsed = AutoUpdateService.ParseExpectedSha256(sums, "NOXToolkit-Patch-v3.1.0-win-x64.exe");
            Assert.Equal(realHash, parsed);
            Assert.True(AutoUpdateService.VerifyFileSha256(tmp, parsed!));
            Assert.False(AutoUpdateService.VerifyFileSha256(tmp, new string('0', 64)));
            Assert.True(AutoUpdateService.IsTrustedDownloadUrl("https://github.com/asser00/NOX-Toolkit/releases/download/v4.0.1/NOXToolkit-Patch.exe"));
            Assert.True(AutoUpdateService.IsTrustedDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset/foo.exe"));
            Assert.False(AutoUpdateService.IsTrustedDownloadUrl("http://github.com/asser00/foo.exe"));
            Assert.False(AutoUpdateService.IsTrustedDownloadUrl("https://evil.example.com/foo.exe"));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void DiskSpaceAnalyzer_ScansTempDirectoryAccurately()
    {
        string root = Path.Combine(Path.GetTempPath(), $"nox_disk_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "big"));
        Directory.CreateDirectory(Path.Combine(root, "small"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "big", "chunk.bin"), new byte[120_000]);
            File.WriteAllBytes(Path.Combine(root, "small", "note.txt"), new byte[2_000]);

            var report = DiskSpaceAnalyzerService.Scan(root, topCount: 10);
            Assert.Equal(122_000, report.TotalBytes);
            Assert.Equal(2, report.TotalFiles);
            Assert.Equal(Path.Combine(root, "big"), report.TopFolders[0].Path);
            Assert.Equal(".bin", report.TopExtensions[0].Extension);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WingetUpdater_ParsesUpgradeTableAndHonorsSkipList()
    {
        string sample = "\u001b[32m-\r\\\r|\rName                 Id                     Version   Available Source\n" +
            "\u001b[0m----------------------------------------------------------------------\n" +
            "7-Zip                7zip.7zip              23.01     24.08     winget\n" +
            "Git                  Git.Git                2.44.0    2.47.1    winget\n" +
            "2 upgrades available.\n";
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Git.Git" };
        var parsed = WingetUpdaterService.ParseUpgradeOutput(sample, skip);
        Assert.Single(parsed);
        Assert.Equal("7zip.7zip", parsed[0].Id);
        Assert.Equal("24.08", parsed[0].AvailableVersion);
    }

    [Fact]
    public void ServiceManager_ProtectsCriticalServicesAndListsRealServices()
    {
        Assert.True(ServiceAndTaskManagerService.IsProtectedService("RpcSs"));
        Assert.True(ServiceAndTaskManagerService.IsProtectedService("WinDefend"));
        Assert.False(ServiceAndTaskManagerService.IsProtectedService("DiagTrack"));

        var (ok, msg) = ServiceAndTaskManagerService.StopServiceSafe("RpcSs");
        Assert.False(ok);
        Assert.Contains("protected", msg, StringComparison.OrdinalIgnoreCase);

        var services = ServiceAndTaskManagerService.ListServices(onlyRunningOrCandidates: true);
        Assert.NotEmpty(services);
    }

    [Fact]
    public void BootTimeAnalyzer_ClassifiesHealthAndExtractsXmlFields()
    {
        Assert.Equal("Fast (< 20s)", BootTimeAnalyzerService.ClassifyBootHealth(14_500, 4));
        Assert.Equal("Normal (20–40s)", BootTimeAnalyzerService.ClassifyBootHealth(28_000, 5));
        Assert.Equal("Slow (> 40s — trim startup apps)", BootTimeAnalyzerService.ClassifyBootHealth(55_000, 12));

        var summary = BootTimeAnalyzerService.Analyze();
        Assert.False(string.IsNullOrWhiteSpace(summary.HealthLabel));
        Assert.True(summary.EnabledStartupCount >= 0);
    }

    [Fact]
    public void DailyUtilities_ColorFormattingAndClipboardRingBufferWork()
    {
        var orange = new PickedColorInfo(0xFF, 0x6B, 0x2B, 100, 200);
        Assert.Equal("#FF6B2B", orange.Hex);
        Assert.Equal("rgb(255, 107, 43)", orange.Rgb);
        Assert.StartsWith("hsl(", orange.Hsl);

        var buf = new ClipboardHistoryBuffer(capacity: 5);
        buf.Add("first");
        buf.Add("second");
        buf.Add("first"); // deduplicates & moves to top
        Assert.Equal(2, buf.Items.Count);
        Assert.Equal("first", buf.Items[0].Text);

        Assert.True(buf.TogglePin(0));
        buf.ClearUnpinned();
        Assert.Single(buf.Items);
        Assert.Equal("first", buf.Items[0].Text);
    }

    [Fact]
    public void PostGameSessionReport_ComputesAveragesPeaksAndDataDelta()
    {
        var svc = new PostGameSessionReportService();
        svc.BeginSession("Cyberpunk2077", ramReclaimedMb: 1240, currentTotalNetworkBytes: 50_000_000);
        svc.RecordSample(120, 68, 65);
        svc.RecordSample(95, 74, 71);
        svc.RecordSample(145, 72, 69);

        var report = svc.FinishSession(currentTotalNetworkBytes: 62_500_000);
        Assert.NotNull(report);
        Assert.Equal("Cyberpunk2077", report!.GameName);
        Assert.Equal(120.0, report.AverageFps);
        Assert.Equal(95.0, report.OnePercentLowFps);
        Assert.Equal(74.0, report.PeakCpuTempC);
        Assert.Equal(71.0, report.PeakGpuTempC);
        Assert.Equal(12_500_000, report.NetworkBytesUsed);
        Assert.Contains("Cyberpunk2077", report.ToSummaryString());
    }

    [Fact]
    public void FileThreatScanner_AnalyzesRealPeBinaryOfflineAndComputesEntropy()
    {
        // Zero entropy on constant bytes, high entropy on full 0..255 distribution
        Assert.Equal(0.0, FileThreatScannerService.ComputeShannonEntropy(new byte[256]), 3);
        byte[] uniform = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        Assert.InRange(FileThreatScannerService.ComputeShannonEntropy(uniform), 7.99, 8.01);

        string coreDll = typeof(AutoUpdateService).Assembly.Location;
        var report = FileThreatScannerService.AnalyzeFileOffline(coreDll, isSignedTrusted: true, "Valid");
        Assert.Equal(64, report.Sha256.Length);
        Assert.Equal(32, report.Md5.Length);
        Assert.NotEmpty(report.Sections);
        Assert.Contains("Risk Verdict", report.FormattedSummary);
        Assert.Contains(report.Sha256, FileThreatScannerService.BuildVirusTotalUrl(report.Sha256));
    }
}
