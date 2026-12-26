using System.Diagnostics.Eventing.Reader;
using NOXtuner.Core.Services.PcCare;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record BootEventSummary(
    DateTime? BootTimeLocal,
    int TotalBootDurationMs,
    int MainPathBootMs,
    int PostBootMs,
    int EnabledStartupCount,
    string HealthLabel,
    IReadOnlyList<string> SlowBootNotes);

/// <summary>
/// Stage 5 (v3.3.0) — Startup & Boot Time Analyzer.
/// Reads Windows Diagnostics-Performance Event Log (Event ID 100 / 101-109) + HKCU/HKLM startup entries.
/// </summary>
public static class BootTimeAnalyzerService
{
    public static BootEventSummary Analyze()
    {
        var startupItems = DebloatAndStartupService.GetStartupItems();
        int enabledCount = startupItems.Count(s => s.IsEnabled);
        var notes = new List<string>();

        DateTime? bootTime = null;
        int totalMs = 0;
        int mainPathMs = 0;
        int postBootMs = 0;

        try
        {
            var query = new EventLogQuery(
                "Microsoft-Windows-Diagnostics-Performance/Operational",
                PathType.LogName,
                "*[System[(EventID=100 or (EventID>=101 and EventID<=109))]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            int inspected = 0;
            while (inspected < 25)
            {
                using var ev = reader.ReadEvent();
                if (ev == null) break;
                inspected++;

                if (ev.Id == 100 && totalMs == 0)
                {
                    bootTime = ev.TimeCreated;
                    string xml = ev.ToXml();
                    totalMs = ExtractXmlInt(xml, "BootTime");
                    mainPathMs = ExtractXmlInt(xml, "MainPathBootTime");
                    postBootMs = ExtractXmlInt(xml, "BootPostBootTime");
                }
                else if (ev.Id >= 101 && ev.Id <= 109 && notes.Count < 8)
                {
                    string desc = ev.FormatDescription() ?? $"Boot degradation event {ev.Id}";
                    string firstLine = desc.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? desc;
                    notes.Add($"[ID {ev.Id}] {firstLine}");
                }
            }
        }
        catch (Exception ex)
        {
            notes.Add($"Diagnostics-Performance log unavailable ({ex.Message}).");
        }

        string health = ClassifyBootHealth(totalMs, enabledCount);
        return new BootEventSummary(bootTime, totalMs, mainPathMs, postBootMs, enabledCount, health, notes);
    }

    public static string ClassifyBootHealth(int totalBootMs, int enabledStartupCount)
    {
        if (totalBootMs <= 0)
            return enabledStartupCount <= 6 ? "Good (Low Startup Load)" : "Moderate (Review Startup Apps)";
        if (totalBootMs < 20_000) return "Fast (< 20s)";
        if (totalBootMs < 40_000) return "Normal (20–40s)";
        return "Slow (> 40s — trim startup apps)";
    }

    internal static int ExtractXmlInt(string xml, string dataName)
    {
        if (string.IsNullOrWhiteSpace(xml)) return 0;
        string marker = $"Name='{dataName}'>";
        int idx = xml.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            marker = $"Name=\"{dataName}\">";
            idx = xml.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        }
        if (idx < 0) return 0;
        int start = idx + marker.Length;
        int end = xml.IndexOf('<', start);
        if (end <= start) return 0;
        return int.TryParse(xml[start..end].Trim(), out int v) ? v : 0;
    }
}
