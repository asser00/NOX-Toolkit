using NOXtuner.Core.Services.SystemControl;

namespace NOXtuner.Core.Models;

public sealed class ComputerModePreset
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string IconGlyph { get; set; } = "●";
    public string AccentColorHex { get; set; } = "#FF6B2B";

    public int CpuMaxPercent { get; set; } = 100;
    public CpuBoostMode BoostMode { get; set; } = CpuBoostMode.Aggressive;
    public string PreferredPowerPlanKeyword { get; set; } = "Balanced";
    public bool ChangeBrightness { get; set; } = true;
    public int BrightnessPercent { get; set; } = 80;
    public bool ShowOsd { get; set; } = true;
    public bool TrimRamOnApply { get; set; } = false;
    public bool ResetGpuToStock { get; set; } = false;

    public ComputerModePreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        Subtitle = Subtitle,
        IconGlyph = IconGlyph,
        AccentColorHex = AccentColorHex,
        CpuMaxPercent = CpuMaxPercent,
        BoostMode = BoostMode,
        PreferredPowerPlanKeyword = PreferredPowerPlanKeyword,
        ChangeBrightness = ChangeBrightness,
        BrightnessPercent = BrightnessPercent,
        ShowOsd = ShowOsd,
        TrimRamOnApply = TrimRamOnApply,
        ResetGpuToStock = ResetGpuToStock
    };

    public static List<ComputerModePreset> CreateDefaultModes() =>
    [
        new()
        {
            Id = "gaming",
            Name = "Gaming",
            Subtitle = "Max FPS, High Perf, OSD On, RAM Trim",
            IconGlyph = "🎮",
            AccentColorHex = "#FF6B2B",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.Aggressive,
            PreferredPowerPlanKeyword = "High",
            ChangeBrightness = true,
            BrightnessPercent = 90,
            ShowOsd = true,
            TrimRamOnApply = true,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "rendering",
            Name = "Rendering / 3D",
            Subtitle = "Full CPU/GPU power for exports & 3D",
            IconGlyph = "🎬",
            AccentColorHex = "#F43F5E",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.Aggressive,
            PreferredPowerPlanKeyword = "High",
            ChangeBrightness = true,
            BrightnessPercent = 80,
            ShowOsd = true,
            TrimRamOnApply = true,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "programming",
            Name = "Programming",
            Subtitle = "Fast builds, cool idle, clean RAM",
            IconGlyph = "💻",
            AccentColorHex = "#38BDF8",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.EfficientEnabled,
            PreferredPowerPlanKeyword = "Balanced",
            ChangeBrightness = true,
            BrightnessPercent = 65,
            ShowOsd = false,
            TrimRamOnApply = true,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "work",
            Name = "Work / Office",
            Subtitle = "Quiet fans, balanced speed & comfort",
            IconGlyph = "📊",
            AccentColorHex = "#34D399",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.EfficientEnabled,
            PreferredPowerPlanKeyword = "Balanced",
            ChangeBrightness = true,
            BrightnessPercent = 55,
            ShowOsd = false,
            TrimRamOnApply = false,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "movie",
            Name = "Movie / Media",
            Subtitle = "Silent cooling, relaxed brightness",
            IconGlyph = "🍿",
            AccentColorHex = "#A78BFA",
            CpuMaxPercent = 50,
            BoostMode = CpuBoostMode.Disabled,
            PreferredPowerPlanKeyword = "Balanced",
            ChangeBrightness = true,
            BrightnessPercent = 45,
            ShowOsd = false,
            TrimRamOnApply = false,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "night",
            Name = "Night / Reading",
            Subtitle = "Low glare, ultra-quiet, low power",
            IconGlyph = "🌙",
            AccentColorHex = "#6366F1",
            CpuMaxPercent = 45,
            BoostMode = CpuBoostMode.Disabled,
            PreferredPowerPlanKeyword = "Power",
            ChangeBrightness = true,
            BrightnessPercent = 25,
            ShowOsd = false,
            TrimRamOnApply = false,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "battery",
            Name = "Battery / Travel",
            Subtitle = "Max battery life, Turbo Boost off",
            IconGlyph = "🔋",
            AccentColorHex = "#22C55E",
            CpuMaxPercent = 40,
            BoostMode = CpuBoostMode.Disabled,
            PreferredPowerPlanKeyword = "Power",
            ChangeBrightness = true,
            BrightnessPercent = 35,
            ShowOsd = false,
            TrimRamOnApply = true,
            ResetGpuToStock = true
        },
        new()
        {
            Id = "streaming",
            Name = "Streaming",
            Subtitle = "Stable FPS + encoder headroom",
            IconGlyph = "📡",
            AccentColorHex = "#FBBF24",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.Enabled,
            PreferredPowerPlanKeyword = "High",
            ChangeBrightness = true,
            BrightnessPercent = 80,
            ShowOsd = true,
            TrimRamOnApply = true,
            ResetGpuToStock = false
        },
        new()
        {
            Id = "stock",
            Name = "Stock / Reset",
            Subtitle = "Balanced plan, 100% CPU, stock GPU",
            IconGlyph = "↺",
            AccentColorHex = "#94A3B8",
            CpuMaxPercent = 100,
            BoostMode = CpuBoostMode.Aggressive,
            PreferredPowerPlanKeyword = "Balanced",
            ChangeBrightness = false,
            BrightnessPercent = 70,
            ShowOsd = true,
            TrimRamOnApply = false,
            ResetGpuToStock = true
        }
    ];
}
