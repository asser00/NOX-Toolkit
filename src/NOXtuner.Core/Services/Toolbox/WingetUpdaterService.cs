using System.Diagnostics;
using System.Text.RegularExpressions;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record WingetUpgradeItem(
    string Name,
    string Id,
    string CurrentVersion,
    string AvailableVersion,
    string Source);

/// <summary>
/// Stage 5 (v3.3.0) — 1-Click App & Runtime Updater (Winget wrapper).
/// Lists upgradable packages cleanly, supports skip-lists, and runs safe silent upgrades.
/// </summary>
public static class WingetUpdaterService
{
    private static readonly Regex MultiSpaceSplit = new(@"\s{2,}", RegexOptions.Compiled);
    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);

    public static async Task<(bool Ok, IReadOnlyList<WingetUpgradeItem> Items, string Message)> ListUpgradesAsync(
        ISet<string>? skipIds = null,
        CancellationToken ct = default)
    {
        var (ok, stdout, err) = await RunWingetAsync("upgrade --include-unknown --accept-source-agreements", 45_000, ct).ConfigureAwait(false);
        if (!ok && string.IsNullOrWhiteSpace(stdout))
            return (false, Array.Empty<WingetUpgradeItem>(), string.IsNullOrWhiteSpace(err) ? "winget not available." : err);

        var parsed = ParseUpgradeOutput(stdout, skipIds);
        return (true, parsed, $"Found {parsed.Count} upgradable app(s).");
    }

    public static IReadOnlyList<WingetUpgradeItem> ParseUpgradeOutput(string stdout, ISet<string>? skipIds = null)
    {
        var results = new List<WingetUpgradeItem>();
        if (string.IsNullOrWhiteSpace(stdout)) return results;

        string cleaned = AnsiEscapeRegex.Replace(stdout, string.Empty);
        bool afterDivider = false;
        foreach (string rawLine in cleaned.Split('\n'))
        {
            // Winget uses '\r' to overwrite progress spinners on the same line; take the last segment after '\r'
            string lastSegment = rawLine.Contains('\r') ? rawLine.Split('\r')[^1] : rawLine;
            string line = lastSegment.Trim();
            if (line.Length < 10) continue;

            if (!afterDivider)
            {
                if (line.StartsWith("----", StringComparison.Ordinal))
                    afterDivider = true;
                continue;
            }

            if (line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("The following", StringComparison.OrdinalIgnoreCase))
                break;

            string[] cols = MultiSpaceSplit.Split(line);
            if (cols.Length < 4) continue;

            string name = cols[0].Trim();
            string id = cols[1].Trim();
            string current = cols[2].Trim();
            string avail = cols[3].Trim();
            string source = cols.Length >= 5 ? cols[4].Trim() : "winget";

            if (string.IsNullOrWhiteSpace(id) || id.Contains(' ')) continue;
            if (skipIds != null && skipIds.Contains(id)) continue;

            results.Add(new WingetUpgradeItem(name, id, current, avail, source));
        }

        return results;
    }

    public static async Task<(bool Ok, string Output)> UpgradePackageAsync(string packageId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(packageId) || packageId.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '&' || c == '|'))
            return (false, "Invalid winget package ID.");

        var (ok, stdout, err) = await RunWingetAsync(
            $"upgrade --id \"{packageId}\" --exact --silent --accept-package-agreements --accept-source-agreements",
            120_000,
            ct).ConfigureAwait(false);
        return (ok, ok ? $"Updated {packageId}." : $"Upgrade failed for {packageId}: {(string.IsNullOrWhiteSpace(err) ? stdout : err)}");
    }

    private static async Task<(bool Ok, string StdOut, string StdErr)> RunWingetAsync(string args, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo("winget.exe", args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, string.Empty, "winget timed out.");
            }

            return (p.ExitCode == 0, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }
}
