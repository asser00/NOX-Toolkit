using System.Text;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services;
using NOXtuner.Core.Services.Security;
using NOXtuner.Core.Services.Toolbox;
using NOXtuner.Core.Services.Tuning;
using Xunit;

namespace NOXtuner.Tests;

public sealed class V430MilestoneTests
{
    [Fact]
    public void OfflineSignatureEngine_InstallsStarterPack_AndDetectsHashAndYara()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nox_av_test_{Guid.NewGuid():N}");
        string sampleFile = Path.Combine(tempDir, "synthetic_sample.bin");
        try
        {
            Directory.CreateDirectory(tempDir);
            string packDir = Path.Combine(tempDir, "pack");
            var status = OfflineSignatureEngine.GetPackStatus(packDir);
            Assert.True(status.HashCount >= 1);
            Assert.True(status.YaraRuleCount >= 5);

            // 1. Verify built-in starter pack detects shadow-copy wipe YARA rule + EICAR hash in memory (without triggering Defender on disk)
            byte[] ransomwareSim = Encoding.ASCII.GetBytes("cmd.exe /c vssadmin delete shadows /all /quiet");
            var memHit = OfflineSignatureEngine.ScanBytesAndHash(
                ransomwareSim,
                "275a021bbfb6489e54d471899f7db9d1663fc695ec2fe2a2c4538aabf651fd0f",
                packDir);
            Assert.True(memHit.HashMatched);
            Assert.Equal("EICAR-Test-File", memHit.MatchedHashFamily);
            Assert.Contains(memHit.YaraMatches, y => y.RuleName == "NOX_Ransomware_ShadowCopy_Wipe");

            // 2. Verify full FileThreatScannerService.AnalyzeFileOffline end-to-end on a Defender-safe synthetic file
            File.WriteAllText(sampleFile, "synthetic-benign-test vssadmin delete shadows marker", Encoding.ASCII);
            string fileSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sampleFile))).ToLowerInvariant();
            string hashList = Path.Combine(tempDir, "test_hash.txt");
            File.WriteAllText(hashList, $"{fileSha}|Synthetic.UnitTest.Family\n");
            OfflineSignatureEngine.ImportLocalPackFile(hashList, packDir);

            var report = FileThreatScannerService.AnalyzeFileOffline(sampleFile, signaturePackDir: packDir);
            Assert.Equal("HIGH RISK", report.Verdict);
            Assert.Equal("Synthetic.UnitTest.Family", report.MatchedSignatureFamily);
            Assert.NotNull(report.YaraMatches);
            Assert.Contains(report.YaraMatches!, y => y.RuleName == "NOX_Ransomware_ShadowCopy_Wipe");
            Assert.Contains("Offline Hash DB:", report.FormattedSummary);
            Assert.Contains("Offline YARA Rules:", report.FormattedSummary);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OfflineSignatureEngine_YaraHexWildcardAndQuantifier_MatchesAccurately()
    {
        const string customYara = """
            rule Test_Hex_And_Nocase {
                meta:
                    description = "Detects custom hex header with wildcard and nocase marker"
                    severity = 55
                strings:
                    $hdr = { 4D 5A ?? 00 03 }
                    $txt = "secret_payload" nocase
                condition:
                    all of them
            }
            """;

        var rules = OfflineSignatureEngine.ParseYaraRules(customYara);
        Assert.Single(rules);

        byte[] matching = [0x4D, 0x5A, 0x90, 0x00, 0x03, .. Encoding.ASCII.GetBytes("...SECRET_PAYLOAD...")];
        var hit = OfflineSignatureEngine.EvaluateYaraRules(matching, rules);
        Assert.Single(hit);
        Assert.Equal("Test_Hex_And_Nocase", hit[0].RuleName);

        byte[] nonMatching = [0x4D, 0x5A, 0x90, 0x00, 0x03, .. Encoding.ASCII.GetBytes("benign_content")];
        var miss = OfflineSignatureEngine.EvaluateYaraRules(nonMatching, rules);
        Assert.Empty(miss);
    }

    [Fact]
    public void OfflineSignatureEngine_ImportsLocalHashAndYaraFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nox_av_imp_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            string packDir = Path.Combine(tempDir, "pack");
            string hashFile = Path.Combine(tempDir, "custom_hashes.txt");
            string customSha = new string('a', 64);
            File.WriteAllText(hashFile, $"{customSha}|UnitTest.Trojan\n");

            var (ok, _, st) = OfflineSignatureEngine.ImportLocalPackFile(hashFile, packDir);
            Assert.True(ok);
            Assert.True(st.HashCount >= 2);

            var match = OfflineSignatureEngine.ScanBytesAndHash(ReadOnlySpan<byte>.Empty, customSha, packDir);
            Assert.True(match.HashMatched);
            Assert.Equal("UnitTest.Trojan", match.MatchedHashFamily);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AmdAndIntelGpuProviders_EnforceStrictUndervoltOnlyGuard()
    {
        Assert.Equal(AmdAdlxTuningProvider.StrictMaxUndervoltMv, AmdAdlxTuningProvider.ClampSafeUndervoltMv(1200));
        Assert.Equal(AmdAdlxTuningProvider.StrictMinUndervoltMv, AmdAdlxTuningProvider.ClampSafeUndervoltMv(400));

        // Intel negative voltage offset must NEVER be positive (never overvolts)
        Assert.True(IntelIgclTuningProvider.ComputeSafeNegativeVoltageOffsetMv(1200) <= 0);
        Assert.Equal(-100.0, IntelIgclTuningProvider.ComputeSafeNegativeVoltageOffsetMv(900));

        using var amd = new AmdAdlxTuningProvider();
        var amdOvervolt = amd.ApplyUndervoltCapMv(1100);
        Assert.False(amdOvervolt.Success);
        Assert.Contains("blocked", amdOvervolt.Message, StringComparison.OrdinalIgnoreCase);

        using var intel = new IntelIgclTuningProvider();
        var intelOvervolt = intel.ApplyUndervoltCapMv(1100);
        Assert.False(intelOvervolt.Success);
        Assert.Contains("blocked", intelOvervolt.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScreenOcrService_NormalizeExtractedText_CleansWhitespaceAndLines()
    {
        string raw = "  Hello   \r\n\r\n  NOX Toolkit v4.3.0  \n   \nLine 3  ";
        string normalized = ScreenOcrService.NormalizeExtractedText(raw);
        Assert.Equal($"Hello{Environment.NewLine}NOX Toolkit v4.3.0{Environment.NewLine}Line 3", normalized);
        Assert.Equal(string.Empty, ScreenOcrService.NormalizeExtractedText("   \r\n  "));
    }

    [Fact]
    public void OsdFormatter_FormatsSsdTempAndAppliesThermalColoring()
    {
        Assert.Equal("SSD Temp (°C)", OsdFormatter.GetMetricDisplayName(OsdMetricId.SsdTemp));

        var cfg = new OsdConfig
        {
            EnableDynamicTempColors = true,
            CustomLines =
            [
                new OsdLineConfig("SSD", "#FFFFFF", [OsdMetricId.SsdTemp])
            ]
        };

        var snapWithSensor = TelemetrySnapshot.Empty with
        {
            Storage = new StorageMetrics("NVMe0", 54.0, true)
        };
        var rows = OsdFormatter.FormatRenderedRows(snapWithSensor, cfg);
        Assert.Single(rows);
        Assert.Contains("54°C", rows[0].Text);
        Assert.Equal("#34D399", rows[0].ColorHex);

        var snapHot = TelemetrySnapshot.Empty with
        {
            Cpu = CpuMetrics.Empty with { TempCelsius = 55.0, HasTempSensor = true },
            Storage = new StorageMetrics("NVMe0", 85.0, true)
        };
        var hotCfg = new OsdConfig
        {
            EnableDynamicTempColors = true,
            CustomLines =
            [
                new OsdLineConfig("TEMP", "#FFFFFF", [OsdMetricId.CpuTemp, OsdMetricId.SsdTemp])
            ]
        };
        var hotRows = OsdFormatter.FormatRenderedRows(snapHot, hotCfg);
        Assert.Single(hotRows);
        Assert.Contains("85°C", hotRows[0].Text);
        Assert.Equal("#F87171", hotRows[0].ColorHex);

        var snapEmpty = TelemetrySnapshot.Empty;
        var emptyRows = OsdFormatter.FormatRenderedRows(snapEmpty, cfg);
        Assert.Single(emptyRows);
        Assert.Contains("--°C", emptyRows[0].Text);
        Assert.Equal("#FFFFFF", emptyRows[0].ColorHex);
    }
}
