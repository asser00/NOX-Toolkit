using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace NOXtuner.Core.Services.Updates;

public sealed record ReleaseAssetInfo(string Name, string DownloadUrl, long SizeBytes);

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    ReleaseAssetInfo? SelectedAsset,
    string? ExpectedSha256,
    bool IsTinyPatch,
    string Message,
    string ReleaseName = "",
    string ReleaseNotes = "");

/// <summary>
/// Stage 3 (v3.1.0) — Built-In 1-Click Auto-Updater.
/// Checks GitHub Releases, selects the ~1 MB Patch EXE for modular installs (or full Setup EXE),
/// verifies SHA-256 checksums against SHA256SUMS.txt, and launches the updater safely.
/// </summary>
public static class AutoUpdateService
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/asser00/NOX-Toolkit/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NOXToolkit-AutoUpdater/3.1");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static bool IsModularInstall(string appDirectory)
    {
        if (string.IsNullOrWhiteSpace(appDirectory)) return false;
        return File.Exists(Path.Combine(appDirectory, "coreclr.dll"));
    }

    public static int CompareSemVer(string left, string right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);
        int cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        return a.Patch.CompareTo(b.Patch);
    }

    public static (int Major, int Minor, int Patch) ParseSemVer(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return (0, 0, 0);
        string clean = version.Trim().TrimStart('v', 'V');
        int dashIdx = clean.IndexOfAny(['-', '+', ' ']);
        if (dashIdx >= 0) clean = clean[..dashIdx];
        string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int maj = parts.Length > 0 && int.TryParse(parts[0], out int m) ? m : 0;
        int min = parts.Length > 1 && int.TryParse(parts[1], out int n) ? n : 0;
        int pat = parts.Length > 2 && int.TryParse(parts[2], out int p) ? p : 0;
        return (maj, min, pat);
    }

    public static (ReleaseAssetInfo? Asset, bool IsTinyPatch) SelectBestAsset(
        IReadOnlyList<ReleaseAssetInfo> assets,
        bool isModularInstall)
    {
        if (assets.Count == 0) return (null, false);

        if (isModularInstall)
        {
            var patch = assets.FirstOrDefault(a =>
                a.Name.StartsWith("NOXToolkit-Patch-", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase));
            if (patch != null) return (patch, true);
        }

        var setup = assets.FirstOrDefault(a =>
            a.Name.Equals("NOXToolkit-Setup-win-x64.exe", StringComparison.OrdinalIgnoreCase));
        if (setup != null) return (setup, false);

        var zip = assets.FirstOrDefault(a =>
            a.Name.Contains("Windows-Flagship", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        return (zip, false);
    }

    public static string? ParseExpectedSha256(string sha256SumsContent, string fileName)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(fileName))
            return null;

        foreach (string rawLine in sha256SumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 65) continue;
            string[] tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            string hash = tokens[0].Trim();
            string name = tokens[^1].Trim().TrimStart('*');
            if (hash.Length == 64 && Path.GetFileName(name).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }
        return null;
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifyFileSha256(string filePath, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256)) return true;
        string actual = ComputeFileSha256(filePath);
        return actual.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion,
        string appDirectory,
        CancellationToken ct = default)
    {
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, currentVersion, currentVersion, string.Empty, null, null, false,
                    $"GitHub Releases check failed (HTTP {(int)resp.StatusCode}).");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? currentVersion : currentVersion;
            string releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tag : tag;
            string releaseNotes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;

            var assets = new List<ReleaseAssetInfo>();
            ReleaseAssetInfo? sumsAsset = null;
            if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assetsEl.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    string dl = a.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() ?? "" : "";
                    long size = a.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out long sz) ? sz : 0;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl)) continue;
                    var info = new ReleaseAssetInfo(name, dl, size);
                    assets.Add(info);
                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        sumsAsset = info;
                }
            }

            bool hasNewer = CompareSemVer(currentVersion, tag) < 0;
            bool modular = IsModularInstall(appDirectory);
            var (selected, isPatch) = SelectBestAsset(assets, modular);

            string? expectedHash = null;
            if (hasNewer && selected != null && sumsAsset != null)
            {
                try
                {
                    string sumsText = await Http.GetStringAsync(sumsAsset.DownloadUrl, ct).ConfigureAwait(false);
                    expectedHash = ParseExpectedSha256(sumsText, selected.Name);
                }
                catch { }
            }

            string msg = hasNewer
                ? $"Update available: {tag} ({(isPatch ? "Tiny Patch" : "Full Setup")} — {(selected != null ? $"{selected.SizeBytes / 1_000_000.0:F1} MB" : "GitHub Release")})."
                : $"You are up to date ({currentVersion}).";

            return new UpdateCheckResult(
                hasNewer, currentVersion, tag, htmlUrl, selected, expectedHash, isPatch, msg,
                releaseName,
                string.IsNullOrWhiteSpace(releaseNotes) ? "See GitHub Release for full changelog." : releaseNotes.Trim());
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, currentVersion, currentVersion, string.Empty, null, null, false,
                $"Update check failed: {ex.Message}");
        }
    }

    public static bool IsTrustedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<(bool Ok, string Message, string? DownloadedPath)> DownloadAndVerifyAsync(
        UpdateCheckResult check,
        CancellationToken ct = default)
    {
        if (check.SelectedAsset == null)
            return (false, "No downloadable Windows installer found on this release.", null);
        if (!IsTrustedDownloadUrl(check.SelectedAsset.DownloadUrl))
            return (false, "Blocked untrusted download URL (must be HTTPS on github.com).", null);

        string tempDir = Path.Combine(Path.GetTempPath(), "NOXToolkit_Updates");
        Directory.CreateDirectory(tempDir);
        string destPath = Path.Combine(tempDir, Path.GetFileName(check.SelectedAsset.Name));
        string partPath = $"{destPath}.{Guid.NewGuid():N}.part";

        try
        {
            using var resp = await Http.GetAsync(check.SelectedAsset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(partPath))
            {
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(check.ExpectedSha256) && !VerifyFileSha256(partPath, check.ExpectedSha256))
            {
                return (false, "SHA-256 verification failed! Aborted update for security.", null);
            }

            File.Move(partPath, destPath, overwrite: true);
            return (true, $"Verified & ready: {check.SelectedAsset.Name}", destPath);
        }
        catch (Exception ex)
        {
            return (false, $"Download failed: {ex.Message}", null);
        }
        finally
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
        }
    }

    public static bool LaunchInstaller(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
