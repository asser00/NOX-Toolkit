using System.IO;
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
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
