using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NOXtuner.Core.Services.Security;

public sealed record OfflinePackStatus(
    string PackDirectory,
    int HashCount,
    int YaraRuleCount,
    DateTime? LastUpdatedUtc,
    string Summary);

public sealed record YaraPattern(string Id, byte[]? Bytes, bool[]? WildcardMask, string? Text, bool NoCase);

public sealed record YaraRule(
    string Name,
    string Description,
    int SeverityScore,
    string Condition,
    IReadOnlyList<YaraPattern> Patterns);

public sealed record YaraMatchResult(string RuleName, string Description, int SeverityScore, IReadOnlyList<string> MatchedPatterns);

public sealed record OfflineSignatureMatch(
    bool HashMatched,
    string? MatchedHashFamily,
    IReadOnlyList<YaraMatchResult> YaraMatches);

/// <summary>
/// v4.3.0 — Offline Multi-Engine Anti-Virus Signature DB &amp; YARA-Compatible Rule Engine.
/// - Zero internet required during scans; reads local SHA-256 hash database &amp; .yar rules from %LocalAppData%\NOXtuner\security_packs\.
/// - Ships with a built-in starter pack (EICAR test hash + curated Windows malware/ransomware/injection YARA rules).
/// - Optionally downloads fresh SHA-256 threat feeds from MalwareBazaar (abuse.ch) or imports user .yar/.txt packs.
/// </summary>
public static class OfflineSignatureEngine
{
    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly object CacheLock = new();

    private static Dictionary<string, string>? _cachedHashes;
    private static List<YaraRule>? _cachedRules;
    private static DateTime _cacheLoadedUtc;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NOXToolkit-OfflineAV/4.3");
        return client;
    }

    public static string DefaultPackDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOXtuner", "security_packs");

    private static string HashesFilePath(string dir) => Path.Combine(dir, "hashes.txt");
    private static string RulesFilePath(string dir) => Path.Combine(dir, "builtin_rules.yar");
    private static string MetaFilePath(string dir) => Path.Combine(dir, "pack_meta.json");

    private const string DefaultStarterHashes = """
        # NOX Toolkit Offline SHA-256 Malware Hash Pack (format: sha256|FamilyName)
        # Standard safe antivirus test file (EICAR) for offline verification:
        275a021bbfb6489e54d471899f7db9d1663fc695ec2fe2a2c4538aabf651fd0f|EICAR-Test-File
        """;

    private const string DefaultStarterYaraRules = """
        rule NOX_EICAR_Test_Signature {
            meta:
                description = "EICAR standard antivirus test string"
                severity = 90
            strings:
                $eicar = "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"
            condition:
                any of them
        }

        rule NOX_Ransomware_ShadowCopy_Wipe {
            meta:
                description = "Deletes Windows Volume Shadow Copies or disables recovery (ransomware behavior)"
                severity = 65
            strings:
                $a = "vssadmin delete shadows" nocase
                $b = "vssadmin.exe delete shadows" nocase
                $c = "wmic shadowcopy delete" nocase
                $d = "bcdedit /set {default} recoveryenabled no" nocase
                $e = "wbadmin delete catalog" nocase
            condition:
                any of them
        }

        rule NOX_PowerShell_Encoded_Cradle {
            meta:
                description = "Obfuscated PowerShell download/execution cradle"
                severity = 45
            strings:
                $enc1 = "-EncodedCommand" nocase
                $enc2 = "-enc " nocase
                $dl1 = "DownloadString(" nocase
                $dl2 = "DownloadFile(" nocase
                $dl3 = "Invoke-Expression" nocase
                $dl4 = "IEX(" nocase
            condition:
                2 of them
        }

        rule NOX_Process_Injection_Combo {
            meta:
                description = "Classic remote process injection API triad (VirtualAllocEx + WriteProcessMemory + CreateRemoteThread)"
                severity = 40
            strings:
                $a = "VirtualAllocEx"
                $b = "WriteProcessMemory"
                $c = "CreateRemoteThread"
            condition:
                all of them
        }

        rule NOX_Credential_Dumper_Indicators {
            meta:
                description = "References LSASS memory dumping or Mimikatz-style credential harvesting"
                severity = 75
            strings:
                $a = "sekurlsa::" nocase
                $b = "lsadump::" nocase
                $c = "MiniDumpWriteDump"
                $d = "lsass.exe" nocase
            condition:
                2 of them
        }

        rule NOX_Suspicious_Autorun_Dropper {
            meta:
                description = "Combines hidden shell execution with Registry Run-key persistence"
                severity = 35
            strings:
                $a = "Software\\Microsoft\\Windows\\CurrentVersion\\Run" nocase
                $b = "schtasks /create" nocase
                $c = "URLDownloadToFile" nocase
            condition:
                2 of them
        }
        """;

    public static void EnsureDefaultPackInstalled(string? packDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(packDir) ? DefaultPackDirectory : packDir;
        Directory.CreateDirectory(dir);

        string hashesPath = HashesFilePath(dir);
        if (!File.Exists(hashesPath))
        {
            File.WriteAllText(hashesPath, DefaultStarterHashes, Encoding.UTF8);
        }

        string rulesPath = RulesFilePath(dir);
        if (!File.Exists(rulesPath))
        {
            File.WriteAllText(rulesPath, DefaultStarterYaraRules, Encoding.UTF8);
        }
    }

    public static OfflinePackStatus GetPackStatus(string? packDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(packDir) ? DefaultPackDirectory : packDir;
        EnsureDefaultPackInstalled(dir);
        var (hashes, rules) = LoadPack(dir, forceReload: false);
        DateTime? lastUpdated = ReadLastUpdatedUtc(dir);
        string updatedText = lastUpdated.HasValue ? lastUpdated.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "Built-in starter";
        return new OfflinePackStatus(
            dir,
            hashes.Count,
            rules.Count,
            lastUpdated,
            $"Offline Pack: {hashes.Count:N0} SHA-256 hashes · {rules.Count} YARA rules (Updated: {updatedText})");
    }

    public static OfflineSignatureMatch ScanBytesAndHash(ReadOnlySpan<byte> fileBytes, string sha256, string? packDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(packDir) ? DefaultPackDirectory : packDir;
        var (hashes, rules) = LoadPack(dir, forceReload: false);

        string? hashFamily = null;
        bool hashMatched = !string.IsNullOrWhiteSpace(sha256) && hashes.TryGetValue(sha256.Trim().ToLowerInvariant(), out hashFamily);

        var yaraMatches = EvaluateYaraRules(fileBytes, rules);
        return new OfflineSignatureMatch(hashMatched, hashFamily, yaraMatches);
    }

    public static IReadOnlyList<YaraMatchResult> EvaluateYaraRules(ReadOnlySpan<byte> data, IReadOnlyList<YaraRule> rules)
    {
        if (data.Length == 0 || rules.Count == 0) return [];

        // Decode once as Latin-1 (1:1 byte-to-char mapping) for fast ASCII / nocase matching
        string latin1 = Encoding.Latin1.GetString(data);
        var results = new List<YaraMatchResult>();

        foreach (var rule in rules)
        {
            if (rule.Patterns.Count == 0) continue;
            var matchedIds = new List<string>();

            foreach (var pat in rule.Patterns)
            {
                bool matched = false;
                if (pat.Text != null)
                {
                    var comp = pat.NoCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    matched = latin1.IndexOf(pat.Text, comp) >= 0;
                }
                else if (pat.Bytes is { Length: > 0 })
                {
                    matched = ContainsBytePattern(data, pat.Bytes, pat.WildcardMask);
                }

                if (matched) matchedIds.Add(pat.Id);
            }

            if (EvaluateCondition(rule.Condition, matchedIds.Count, rule.Patterns.Count))
            {
                results.Add(new YaraMatchResult(rule.Name, rule.Description, rule.SeverityScore, matchedIds));
            }
        }

        return results;
    }

    public static List<YaraRule> ParseYaraRules(string source)
    {
        var rules = new List<YaraRule>();
        if (string.IsNullOrWhiteSpace(source)) return rules;

        // Strip // and /* */ comments safely
        string cleaned = Regex.Replace(source, @"/\*[\s\S]*?\*/", string.Empty);
        cleaned = Regex.Replace(cleaned, @"(?m)^\s*//.*$", string.Empty);

        var ruleMatches = Regex.Matches(cleaned, @"rule\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{([\s\S]*?)\n\s*\}", RegexOptions.Multiline);
        foreach (Match rm in ruleMatches)
        {
            string name = rm.Groups[1].Value.Trim();
            string body = rm.Groups[2].Value;

            string description = $"Matched YARA rule {name}";
            int severity = 40;

            var descMatch = Regex.Match(body, @"description\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
            if (descMatch.Success) description = descMatch.Groups[1].Value.Trim();

            var sevMatch = Regex.Match(body, @"severity\s*=\s*(\d+)", RegexOptions.IgnoreCase);
            if (sevMatch.Success && int.TryParse(sevMatch.Groups[1].Value, out int parsedSev))
                severity = Math.Clamp(parsedSev, 5, 100);

            var patterns = new List<YaraPattern>();

            // String patterns: $id = "literal" [nocase]
            var strMatches = Regex.Matches(body, @"(\$[A-Za-z0-9_]+)\s*=\s*""((?:\\.|[^""\\])*)""([^\r\n]*)");
            foreach (Match sm in strMatches)
            {
                string id = sm.Groups[1].Value;
                string rawText = UnescapeYaraString(sm.Groups[2].Value);
                bool nocase = sm.Groups[3].Value.Contains("nocase", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(rawText))
                    patterns.Add(new YaraPattern(id, null, null, rawText, nocase));
            }

            // Hex patterns: $id = { 4D 5A ?? 00 }
            var hexMatches = Regex.Matches(body, @"(\$[A-Za-z0-9_]+)\s*=\s*\{([0-9A-Fa-f?\s]+)\}");
            foreach (Match hm in hexMatches)
            {
                string id = hm.Groups[1].Value;
                if (TryParseHexPattern(hm.Groups[2].Value, out var bytes, out var wildcards))
                    patterns.Add(new YaraPattern(id, bytes, wildcards, null, false));
            }

            string condition = "any of them";
            var condMatch = Regex.Match(body, @"condition\s*:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
            if (condMatch.Success) condition = condMatch.Groups[1].Value.Trim();

            if (patterns.Count > 0)
            {
                rules.Add(new YaraRule(name, description, severity, condition, patterns));
            }
        }

        return rules;
    }

    /// <summary>
    /// Optional online update: fetches recent known-malware SHA-256 hashes from MalwareBazaar (abuse.ch)
    /// and merges them into the local offline pack so future scans work 100% offline.
    /// </summary>
    public static async Task<(bool Ok, string Message, OfflinePackStatus Status)> DownloadLatestSignaturePackAsync(
        string? packDir = null, CancellationToken ct = default)
    {
        string dir = string.IsNullOrWhiteSpace(packDir) ? DefaultPackDirectory : packDir;
        EnsureDefaultPackInstalled(dir);

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["query"] = "get_recent",
                ["selector"] = "100"
            });
            using var resp = await Http.PostAsync("https://mb-api.abuse.ch/api/v1/", content, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
            {
                var status = GetPackStatus(dir);
                return (false, "MalwareBazaar returned no signature entries.", status);
            }

            var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in dataArr.EnumerateArray())
            {
                if (!entry.TryGetProperty("sha256_hash", out var hProp)) continue;
                string? sha = hProp.GetString()?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(sha) || sha.Length != 64) continue;

                string family = "MalwareBazaar.Generic";
                if (entry.TryGetProperty("signature", out var sigProp) && sigProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sigProp.GetString()))
                    family = sigProp.GetString()!.Trim();
                else if (entry.TryGetProperty("file_type_mime", out var mimeProp) && mimeProp.ValueKind == JsonValueKind.String)
                    family = $"Malware.{mimeProp.GetString()}";

                incoming[sha] = family;
            }

            int added = MergeHashesIntoPack(dir, incoming);
            WriteLastUpdatedUtc(dir, DateTime.UtcNow);
            InvalidateCache();

            var newStatus = GetPackStatus(dir);
            return (true, $"Offline AV pack updated: +{added} new SHA-256 signatures (Total: {newStatus.HashCount:N0} hashes, {newStatus.YaraRuleCount} YARA rules).", newStatus);
        }
        catch (Exception ex)
        {
            var status = GetPackStatus(dir);
            return (false, $"Signature pack update failed: {ex.Message}", status);
        }
    }

    /// <summary>
    /// Imports a local .yar / .yara rule file or .txt SHA-256 hash list into the offline pack directory.
    /// </summary>
    public static (bool Ok, string Message, OfflinePackStatus Status) ImportLocalPackFile(string sourcePath, string? packDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(packDir) ? DefaultPackDirectory : packDir;
        EnsureDefaultPackInstalled(dir);

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (false, "File not found.", GetPackStatus(dir));

        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext is ".yar" or ".yara")
        {
            string text = File.ReadAllText(sourcePath, Encoding.UTF8);
            var parsed = ParseYaraRules(text);
            if (parsed.Count == 0)
                return (false, "No valid YARA rules found in file.", GetPackStatus(dir));

            string safeName = $"imported_{Path.GetFileName(sourcePath)}";
            File.Copy(sourcePath, Path.Combine(dir, safeName), overwrite: true);
            WriteLastUpdatedUtc(dir, DateTime.UtcNow);
            InvalidateCache();
            var st = GetPackStatus(dir);
            return (true, $"Imported {parsed.Count} YARA rule(s) from {Path.GetFileName(sourcePath)}.", st);
        }

        // Treat as SHA-256 hash list (either `sha256` or `sha256|Family`)
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawLine in File.ReadLines(sourcePath))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            string[] parts = line.Split(['|', ',', '\t', ' '], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            string hash = parts[0].Trim().ToLowerInvariant();
            if (hash.Length == 64 && hash.All(Uri.IsHexDigit))
            {
                incoming[hash] = parts.Length > 1 ? parts[1].Trim() : $"Imported.{Path.GetFileNameWithoutExtension(sourcePath)}";
            }
        }

        if (incoming.Count == 0)
            return (false, "No valid 64-char SHA-256 hashes found in file.", GetPackStatus(dir));

        int added = MergeHashesIntoPack(dir, incoming);
        WriteLastUpdatedUtc(dir, DateTime.UtcNow);
        InvalidateCache();
        var status = GetPackStatus(dir);
        return (true, $"Imported +{added} new SHA-256 hash(es) ({incoming.Count} parsed).", status);
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cachedHashes = null;
            _cachedRules = null;
        }
    }

    private static (Dictionary<string, string> Hashes, List<YaraRule> Rules) LoadPack(string dir, bool forceReload)
    {
        bool isDefault = string.Equals(dir, DefaultPackDirectory, StringComparison.OrdinalIgnoreCase);
        if (isDefault && !forceReload)
        {
            lock (CacheLock)
            {
                if (_cachedHashes != null && _cachedRules != null && (DateTime.UtcNow - _cacheLoadedUtc).TotalSeconds < 60)
                    return (_cachedHashes, _cachedRules);
            }
        }

        EnsureDefaultPackInstalled(dir);

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string hashesPath = HashesFilePath(dir);
        if (File.Exists(hashesPath))
        {
            foreach (string raw in File.ReadLines(hashesPath))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
                int sep = line.IndexOf('|');
                string hash = (sep > 0 ? line[..sep] : line).Trim().ToLowerInvariant();
                string family = sep > 0 ? line[(sep + 1)..].Trim() : "OfflineDB.Malware";
                if (hash.Length == 64) hashes[hash] = family;
            }
        }

        var rules = new List<YaraRule>();
        foreach (string yarFile in Directory.EnumerateFiles(dir, "*.yar*"))
        {
            try
            {
                rules.AddRange(ParseYaraRules(File.ReadAllText(yarFile, Encoding.UTF8)));
            }
            catch { }
        }

        if (isDefault)
        {
            lock (CacheLock)
            {
                _cachedHashes = hashes;
                _cachedRules = rules;
                _cacheLoadedUtc = DateTime.UtcNow;
            }
        }

        return (hashes, rules);
    }

    private static int MergeHashesIntoPack(string dir, Dictionary<string, string> incoming)
    {
        string path = HashesFilePath(dir);
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path))
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
                int sep = line.IndexOf('|');
                string hash = (sep > 0 ? line[..sep] : line).Trim().ToLowerInvariant();
                string fam = sep > 0 ? line[(sep + 1)..].Trim() : "OfflineDB.Malware";
                if (hash.Length == 64) existing[hash] = fam;
            }
        }

        int before = existing.Count;
        foreach (var kv in incoming)
            existing[kv.Key] = kv.Value;

        string tmp = path + ".tmp";
        using (var sw = new StreamWriter(tmp, false, Encoding.UTF8))
        {
            sw.WriteLine("# NOX Toolkit Offline SHA-256 Malware Hash Pack (format: sha256|FamilyName)");
            foreach (var kv in existing.OrderBy(k => k.Key, StringComparer.Ordinal))
                sw.WriteLine($"{kv.Key}|{kv.Value}");
        }
        File.Move(tmp, path, overwrite: true);
        return Math.Max(0, existing.Count - before);
    }

    private static DateTime? ReadLastUpdatedUtc(string dir)
    {
        string meta = MetaFilePath(dir);
        if (!File.Exists(meta)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("lastUpdatedUtc", out var prop) && prop.TryGetDateTime(out var dt))
                return dt;
        }
        catch { }
        return null;
    }

    private static void WriteLastUpdatedUtc(string dir, DateTime utc)
    {
        string meta = MetaFilePath(dir);
        File.WriteAllText(meta, JsonSerializer.Serialize(new { lastUpdatedUtc = utc }), Encoding.UTF8);
    }

    private static bool EvaluateCondition(string condition, int matchedCount, int totalCount)
    {
        string c = condition.Trim().ToLowerInvariant();
        if (c.Contains("all of them")) return matchedCount == totalCount && totalCount > 0;
        if (c.Contains("any of them")) return matchedCount >= 1;

        var m = Regex.Match(c, @"^(\d+)\s+of\s+them");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int needed))
            return matchedCount >= needed;

        return matchedCount >= 1;
    }

    private static string UnescapeYaraString(string s) =>
        s.Replace("\\\\", "\\").Replace("\\\"", "\"").Replace("\\r", "\r").Replace("\\n", "\n").Replace("\\t", "\t");

    private static bool TryParseHexPattern(string hexText, out byte[] bytes, out bool[] wildcards)
    {
        var tokens = hexText.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        bytes = new byte[tokens.Length];
        wildcards = new bool[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "??")
            {
                wildcards[i] = true;
            }
            else if (tokens[i].Length == 2 && byte.TryParse(tokens[i], System.Globalization.NumberStyles.HexNumber, null, out byte b))
            {
                bytes[i] = b;
            }
            else
            {
                bytes = [];
                wildcards = [];
                return false;
            }
        }
        return tokens.Length > 0;
    }

    private static bool ContainsBytePattern(ReadOnlySpan<byte> data, byte[] pattern, bool[]? wildcards)
    {
        int patLen = pattern.Length;
        if (patLen == 0 || data.Length < patLen) return false;

        int limit = data.Length - patLen;
        for (int i = 0; i <= limit; i++)
        {
            bool ok = true;
            for (int j = 0; j < patLen; j++)
            {
                if (wildcards != null && wildcards[j]) continue;
                if (data[i + j] != pattern[j]) { ok = false; break; }
            }
            if (ok) return true;
        }
        return false;
    }
}
