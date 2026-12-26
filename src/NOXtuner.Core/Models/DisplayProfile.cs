namespace NOXtuner.Core.Models;

public enum DisplayPanelType
{
    Ips,
    Oled,
    Va,
    Tn
}

public sealed class DisplayProfile
{
    public string Name { get; set; } = "Standard";
    public string TargetDisplayId { get; set; } = "ALL"; // "ALL" or \\.\DISPLAY1, \\.\DISPLAY2, etc.
    public DisplayPanelType PanelType { get; set; } = DisplayPanelType.Ips;
    public int BrightnessPercent { get; set; } = 80;
    public int ContrastPercent { get; set; } = 100;      // 50..150 (100 = neutral)
    public int WarmthPercent { get; set; } = 0;          // 0..100 (0 = neutral, higher = warmer/less blue)
    public double Gamma { get; set; } = 1.00;            // 0.70..1.50 (1.00 = neutral)
    public int RedGainPercent { get; set; } = 100;       // 50..150 (100 = neutral)
    public int GreenGainPercent { get; set; } = 100;     // 50..150 (100 = neutral)
    public int BlueGainPercent { get; set; } = 100;      // 50..150 (100 = neutral)
    public int BlackFloorPercent { get; set; } = 0;      // 0..20 (deeper shadow toe / OLED-like blacks)
    public int ColorEnhancePercent { get; set; } = 0;    // 0..100 (S-curve richness/depth boost)
    public bool IpsOledEmulationEnabled { get; set; } = false; // Valid only when PanelType == Ips

    public DisplayProfile Clone() => new()
    {
        Name = Name,
        TargetDisplayId = TargetDisplayId,
        PanelType = PanelType,
        BrightnessPercent = BrightnessPercent,
        ContrastPercent = ContrastPercent,
        WarmthPercent = WarmthPercent,
        Gamma = Gamma,
        RedGainPercent = RedGainPercent,
        GreenGainPercent = GreenGainPercent,
        BlueGainPercent = BlueGainPercent,
        BlackFloorPercent = BlackFloorPercent,
        ColorEnhancePercent = ColorEnhancePercent,
        IpsOledEmulationEnabled = IpsOledEmulationEnabled
    };

    public static List<DisplayProfile> CreateDefaultProfiles() =>
    [
        new() { Name = "Standard / Stock", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 80, ContrastPercent = 100, WarmthPercent = 0, Gamma = 1.00, RedGainPercent = 100, GreenGainPercent = 100, BlueGainPercent = 100, BlackFloorPercent = 0, ColorEnhancePercent = 0 },
        new() { Name = "OLED — True Black & Rich", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Oled, BrightnessPercent = 70, ContrastPercent = 108, WarmthPercent = 0, Gamma = 0.96, RedGainPercent = 102, GreenGainPercent = 100, BlueGainPercent = 102, BlackFloorPercent = 12, ColorEnhancePercent = 55 },
        new() { Name = "IPS → OLED-Like (IPS Only)", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 85, ContrastPercent = 114, WarmthPercent = 0, Gamma = 0.94, RedGainPercent = 103, GreenGainPercent = 100, BlueGainPercent = 104, BlackFloorPercent = 14, ColorEnhancePercent = 75, IpsOledEmulationEnabled = true },
        new() { Name = "Enhanced Color Vivid", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 90, ContrastPercent = 112, WarmthPercent = 0, Gamma = 1.04, RedGainPercent = 105, GreenGainPercent = 102, BlueGainPercent = 105, BlackFloorPercent = 4, ColorEnhancePercent = 80 },
        new() { Name = "Gaming Vivid", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 95, ContrastPercent = 115, WarmthPercent = 0, Gamma = 1.12, RedGainPercent = 102, GreenGainPercent = 100, BlueGainPercent = 104, BlackFloorPercent = 0, ColorEnhancePercent = 30 },
        new() { Name = "Night / Eye Care", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 25, ContrastPercent = 92, WarmthPercent = 60, Gamma = 0.95, RedGainPercent = 100, GreenGainPercent = 100, BlueGainPercent = 100, BlackFloorPercent = 0, ColorEnhancePercent = 0 },
        new() { Name = "Movie / Cinema", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 55, ContrastPercent = 112, WarmthPercent = 18, Gamma = 1.05, RedGainPercent = 102, GreenGainPercent = 100, BlueGainPercent = 96, BlackFloorPercent = 6, ColorEnhancePercent = 40 },
        new() { Name = "Work / Reading", TargetDisplayId = "ALL", PanelType = DisplayPanelType.Ips, BrightnessPercent = 60, ContrastPercent = 98, WarmthPercent = 25, Gamma = 1.00, RedGainPercent = 100, GreenGainPercent = 100, BlueGainPercent = 98, BlackFloorPercent = 0, ColorEnhancePercent = 0 }
    ];

    public bool HasSameVisualSettings(DisplayProfile other) =>
        PanelType == other.PanelType &&
        BrightnessPercent == other.BrightnessPercent &&
        ContrastPercent == other.ContrastPercent &&
        WarmthPercent == other.WarmthPercent &&
        Math.Abs(Gamma - other.Gamma) < 0.005 &&
        RedGainPercent == other.RedGainPercent &&
        GreenGainPercent == other.GreenGainPercent &&
        BlueGainPercent == other.BlueGainPercent &&
        BlackFloorPercent == other.BlackFloorPercent &&
        ColorEnhancePercent == other.ColorEnhancePercent &&
        IpsOledEmulationEnabled == other.IpsOledEmulationEnabled;
}

/// <summary>
/// Per-screen multi-step Undo stack (bounded to 25 steps per display).
/// Skips consecutive duplicate snapshots cleanly.
/// </summary>
public sealed class DisplayUndoHistory
{
    public const int MaxDepth = 25;
    private readonly Dictionary<string, List<DisplayProfile>> _stacks = new(StringComparer.OrdinalIgnoreCase);

    public void Push(string targetDisplayId, DisplayProfile snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string key = string.IsNullOrWhiteSpace(targetDisplayId) ? "ALL" : targetDisplayId;
        if (!_stacks.TryGetValue(key, out var list))
        {
            list = [];
            _stacks[key] = list;
        }

        if (list.Count > 0 && list[^1].HasSameVisualSettings(snapshot))
        {
            return;
        }

        list.Add(snapshot.Clone());
        if (list.Count > MaxDepth)
        {
            list.RemoveAt(0);
        }
    }

    public int GetUndoCount(string targetDisplayId)
    {
        string key = string.IsNullOrWhiteSpace(targetDisplayId) ? "ALL" : targetDisplayId;
        return _stacks.TryGetValue(key, out var list) ? list.Count : 0;
    }

    public bool CanUndo(string targetDisplayId) => GetUndoCount(targetDisplayId) > 0;

    public DisplayProfile? Pop(string targetDisplayId)
    {
        string key = string.IsNullOrWhiteSpace(targetDisplayId) ? "ALL" : targetDisplayId;
        if (!_stacks.TryGetValue(key, out var list) || list.Count == 0)
        {
            return null;
        }

        var last = list[^1];
        list.RemoveAt(list.Count - 1);
        return last;
    }
}
