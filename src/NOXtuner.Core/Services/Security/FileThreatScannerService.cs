using System.Diagnostics;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NOXtuner.Core.Services.Security;

public sealed record PeSectionEntropy(string Name, int RawSize, double Entropy, bool IsHighEntropy);

public sealed record OfflineThreatScanReport(
    string FilePath,
    long FileSizeBytes,
    string Sha256,
    string Md5,
    string Architecture,
    bool IsSignedAndTrusted,
    string SignatureDetail,
    double MaxSectionEntropy,
    IReadOnlyList<PeSectionEntropy> Sections,
    IReadOnlyList<string> ImportedDlls,
    IReadOnlyList<string> SuspiciousApis,
    IReadOnlyList<string> RiskFindings,
    int RiskScore,
    string Verdict,
    string FormattedSummary,
    string? MatchedSignatureFamily = null,
    IReadOnlyList<YaraMatchResult>? YaraMatches = null);

public sealed record DefenderScanResult(bool Ran, bool ThreatFound, string Summary);

public sealed record OnlineHashLookupResult(bool Queried, bool KnownMalware, string Summary, string VirusTotalUrl);

/// <summary>
/// Offline + Optional Online Multi-Engine File &amp; App Threat Scanner:
/// - Offline PE/DLL Static Analyzer (reads PE headers, section Shannon entropy, imported DLLs, suspicious Win32 APIs,
///   SHA-256/MD5 hashes, masquerading/temp-path heuristics — zero internet required)
/// - Offline Windows Defender CLI scan (MpCmdRun.exe -Scan -ScanType 3 -File)
/// - Optional Online Hash Lookup (VirusTotal SHA-256 link + MalwareBazaar abuse.ch hash query — never uploads files).
/// </summary>
public static class FileThreatScannerService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NOXToolkit-SecurityScanner/4.1");
        return client;
    }

    private static readonly HashSet<string> SystemNamesToVerify = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost.exe", "csrss.exe", "lsass.exe", "winlogon.exe", "services.exe",
        "smss.exe", "wininit.exe", "explorer.exe", "dwm.exe", "taskhostw.exe", "conhost.exe"
    };

    private static readonly Dictionary<string, string> SuspiciousApiCatalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VirtualAllocEx"] = "Remote process memory allocation (injection)",
        ["WriteProcessMemory"] = "Writes into another process's memory (injection)",
        ["CreateRemoteThread"] = "Spawns thread in another process (injection)",
        ["NtUnmapViewOfSection"] = "Process hollowing API",
        ["SetWindowsHookExW"] = "Global keyboard/mouse hook (keylogger/overlay)",
        ["SetWindowsHookExA"] = "Global keyboard/mouse hook (keylogger/overlay)",
        ["GetAsyncKeyState"] = "Polls global keyboard state",
        ["URLDownloadToFileW"] = "Downloads remote file to disk",
        ["URLDownloadToFileA"] = "Downloads remote file to disk",
        ["CryptEncrypt"] = "Windows Crypto API encryption",
        ["IsDebuggerPresent"] = "Anti-debugging check",
        ["CheckRemoteDebuggerPresent"] = "Anti-debugging check",
        ["OpenProcessToken"] = "Privilege token inspection/escalation",
        ["AdjustTokenPrivileges"] = "Privilege escalation attempt"
    };

    public static OfflineThreatScanReport AnalyzeFileOffline(
        string filePath,
        bool isSignedTrusted = false,
        string signatureSummary = "Not checked",
        string? signaturePackDir = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new OfflineThreatScanReport(
                filePath ?? string.Empty, 0, "", "", "Unknown", false, "File not found",
                0, [], [], [], ["Executable file could not be read on disk."], 0, "UNAVAILABLE",
                "File not found on disk.");
        }

        byte[] fileBytes;
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            // Cap in-memory static scan at 64 MB for safety; hash streams fully
            long len = fs.Length;
            if (len <= 64L * 1024 * 1024)
            {
                fileBytes = new byte[len];
                int offset = 0;
                while (offset < fileBytes.Length)
                {
                    int read = fs.Read(fileBytes, offset, fileBytes.Length - offset);
                    if (read <= 0) break;
                    offset += read;
                }
            }
            else
            {
                // Hash first/full via streaming, parse PE from first 8 MB
                fileBytes = new byte[8 * 1024 * 1024];
                _ = fs.Read(fileBytes, 0, fileBytes.Length);
            }
        }

        long fileSize = new FileInfo(filePath).Length;
        string sha256;
        string md5;
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            fs.Position = 0;
            md5 = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
        }

        string arch = "Non-PE / Script";
        var sections = new List<PeSectionEntropy>();
        var importedDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var suspiciousApis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        double maxEntropy = 0;

        try
        {
            using var ms = new MemoryStream(fileBytes, writable: false);
            using var pe = new PEReader(ms);
            if (pe.PEHeaders.CoffHeader is { } coff)
            {
                arch = coff.Machine.ToString();
            }

            foreach (var sec in pe.PEHeaders.SectionHeaders)
            {
                int rawPtr = sec.PointerToRawData;
                int rawSize = sec.SizeOfRawData;
                double ent = 0;
                if (rawPtr >= 0 && rawSize > 0 && rawPtr + rawSize <= fileBytes.Length)
                {
                    ent = ComputeShannonEntropy(fileBytes.AsSpan(rawPtr, rawSize));
                }
                if (ent > maxEntropy) maxEntropy = ent;
                sections.Add(new PeSectionEntropy(sec.Name, rawSize, Math.Round(ent, 2), ent >= 7.2));
            }

            // Scan ASCII strings in the binary for known DLL names and suspicious Win32 API imports
            ScanAsciiIndicators(fileBytes, importedDlls, suspiciousApis);
        }
        catch
        {
            // Non-PE or truncated header — still run path & hash heuristics
        }

        var findings = new List<string>();
        int score = 0;

        string fileName = Path.GetFileName(filePath);
        string fullLower = filePath.ToLowerInvariant();

        if (!isSignedTrusted)
        {
            score += 20;
            findings.Add($"Unsigned or untrusted Authenticode signature ({signatureSummary}).");
        }

        if (SystemNamesToVerify.Contains(fileName) &&
            !fullLower.StartsWith(@"c:\windows\system32\", StringComparison.OrdinalIgnoreCase) &&
            !fullLower.StartsWith(@"c:\windows\syswow64\", StringComparison.OrdinalIgnoreCase) &&
            !fullLower.Equals(@"c:\windows\explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            score += 45;
            findings.Add($"CRITICAL: Masquerading Windows system name '{fileName}' running outside C:\\Windows\\System32!");
        }

        if (fullLower.Contains(@"\temp\") || fullLower.Contains(@"\tmp\") ||
            fullLower.Contains(@"\downloads\") || fullLower.Contains(@"\users\public\"))
        {
            score += 20;
            findings.Add("Running from a high-risk temporary or Downloads/Public directory.");
        }

        if (maxEntropy >= 7.35)
        {
            score += 20;
            findings.Add($"High PE section entropy ({maxEntropy:F2}/8.00) — binary may be packed, compressed, or obfuscated.");
        }

        if (sections.Any(s => s.Name.Contains("UPX", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("themida", StringComparison.OrdinalIgnoreCase) ||
                              s.Name.Contains("vmp", StringComparison.OrdinalIgnoreCase)))
        {
            score += 15;
            findings.Add("Packer/protector section name detected (UPX / Themida / VMProtect).");
        }

        if (suspiciousApis.Count >= 3)
        {
            score += 20;
            findings.Add($"References {suspiciousApis.Count} sensitive Win32 APIs ({string.Join(", ", suspiciousApis.Take(5))}).");
        }
        else if (suspiciousApis.Count > 0)
        {
            score += 8;
            findings.Add($"References sensitive API(s): {string.Join(", ", suspiciousApis)}.");
        }

        // Offline Multi-Engine Signature DB + YARA Rule Scan (100% local, zero internet)
        var sigMatch = OfflineSignatureEngine.ScanBytesAndHash(fileBytes, sha256, signaturePackDir);
        if (sigMatch.HashMatched)
        {
            score += 85;
            findings.Add($"SIGNATURE MATCH: Offline SHA-256 database flagged as '{sigMatch.MatchedHashFamily}'.");
        }

        foreach (var ym in sigMatch.YaraMatches)
        {
            score += ym.SeverityScore;
            findings.Add($"YARA MATCH [{ym.RuleName}]: {ym.Description} ({string.Join(", ", ym.MatchedPatterns)}).");
        }

        score = Math.Clamp(score, 0, 100);
        string verdict = (sigMatch.HashMatched || score >= 65) ? "HIGH RISK" : score switch
        {
            >= 40 => "SUSPICIOUS",
            >= 20 => "LOW RISK (Review)",
            _ => "CLEAN"
        };

        var dllList = importedDlls.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Take(30).ToList();
        var apiList = suspiciousApis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"  • Risk Verdict:        {verdict} (Score {score}/100)");
        if (sigMatch.HashMatched)
            sb.AppendLine($"  • Offline Hash DB:     MATCHED — {sigMatch.MatchedHashFamily}");
        if (sigMatch.YaraMatches.Count > 0)
            sb.AppendLine($"  • Offline YARA Rules:  {string.Join(", ", sigMatch.YaraMatches.Select(y => y.RuleName))}");
        sb.AppendLine($"  • SHA-256:             {sha256}");
        sb.AppendLine($"  • MD5:                 {md5}");
        sb.AppendLine($"  • PE Architecture:     {arch} · {fileSize / 1024.0:N1} KB · Max Entropy {maxEntropy:F2}/8.00");
        if (dllList.Count > 0)
            sb.AppendLine($"  • Referenced DLLs:     {string.Join(", ", dllList.Take(12))}{(dllList.Count > 12 ? $" (+{dllList.Count - 12} more)" : "")}");
        if (apiList.Count > 0)
            sb.AppendLine($"  • Sensitive APIs:      {string.Join(", ", apiList.Take(8))}");
        if (findings.Count > 0)
        {
            sb.AppendLine("  • Heuristic Findings:");
            foreach (string f in findings) sb.AppendLine($"      - {f}");
        }
        else
        {
            sb.AppendLine("  • Heuristic Findings:  No suspicious static indicators detected.");
        }

        return new OfflineThreatScanReport(
            filePath, fileSize, sha256, md5, arch, isSignedTrusted, signatureSummary,
            Math.Round(maxEntropy, 2), sections, dllList, apiList, findings, score, verdict, sb.ToString().TrimEnd(),
            sigMatch.MatchedHashFamily, sigMatch.YaraMatches);
    }

    public static double ComputeShannonEntropy(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return 0.0;
        Span<int> counts = stackalloc int[256];
        foreach (byte b in data) counts[b]++;

        double len = data.Length;
        double entropy = 0.0;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] / len;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    private static void ScanAsciiIndicators(byte[] bytes, HashSet<string> dlls, HashSet<string> apis)
    {
        var sb = new StringBuilder(64);
        foreach (byte b in bytes)
        {
            if (b is >= 32 and <= 126)
            {
                if (sb.Length < 80) sb.Append((char)b);
            }
            else
            {
                if (sb.Length >= 6)
                {
                    string token = sb.ToString();
                    if (token.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !token.Contains(' ') && token.Length <= 48)
                    {
                        dlls.Add(token);
                    }
                    else if (SuspiciousApiCatalog.ContainsKey(token))
                    {
                        apis.Add(token);
                    }
                }
                sb.Clear();
            }
        }
    }

    public static async Task<DefenderScanResult> RunWindowsDefenderOfflineScanAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new DefenderScanResult(false, false, "File not found.");

        string mpCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(mpCmd))
            return new DefenderScanResult(false, false, "Windows Defender CLI (MpCmdRun.exe) not found on this system.");

        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(mpCmd, $"-Scan -ScanType 3 -File \"{filePath}\" -DisableRemediation")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            p.Start();
            string stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(30_000);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);

            bool threat = p.ExitCode == 2 || stdout.Contains("found threats", StringComparison.OrdinalIgnoreCase);
            string summary = p.ExitCode == 0
                ? "Windows Defender Offline Scan: CLEAN (0 threats found)."
                : threat
                    ? "Windows Defender Offline Scan: THREAT DETECTED! Inspect immediately."
                    : $"Windows Defender finished (exit code {p.ExitCode}).";
            return new DefenderScanResult(true, threat, summary);
        }
        catch (Exception ex)
        {
            return new DefenderScanResult(false, false, $"Defender scan failed: {ex.Message}");
        }
    }

    public static string BuildVirusTotalUrl(string sha256) =>
        string.IsNullOrWhiteSpace(sha256) ? "https://www.virustotal.com/" : $"https://www.virustotal.com/gui/file/{sha256.Trim().ToLowerInvariant()}";

    public static async Task<OnlineHashLookupResult> QueryMalwareBazaarHashAsync(string sha256, CancellationToken ct = default)
    {
        string vtUrl = BuildVirusTotalUrl(sha256);
        if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64)
            return new OnlineHashLookupResult(false, false, "Invalid SHA-256 hash.", vtUrl);

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["query"] = "get_info",
                ["hash"] = sha256.Trim().ToLowerInvariant()
            });
            using var resp = await Http.PostAsync("https://mb-api.abuse.ch/api/v1/", content, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(body);
            string status = doc.RootElement.TryGetProperty("query_status", out var qs) ? qs.GetString() ?? "" : "";
            if (status.Equals("ok", StringComparison.OrdinalIgnoreCase))
            {
                return new OnlineHashLookupResult(true, true, "ALERT: Hash MATCHED known malware in MalwareBazaar (abuse.ch)!", vtUrl);
            }
            if (status.Equals("hash_not_found", StringComparison.OrdinalIgnoreCase))
            {
                return new OnlineHashLookupResult(true, false, "MalwareBazaar: Not in known-malware database (also check VirusTotal link).", vtUrl);
            }
            return new OnlineHashLookupResult(true, false, $"MalwareBazaar response: {status}", vtUrl);
        }
        catch (Exception ex)
        {
            return new OnlineHashLookupResult(false, false, $"Online hash lookup unavailable: {ex.Message}", vtUrl);
        }
    }
}
