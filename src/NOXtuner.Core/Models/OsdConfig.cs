namespace NOXtuner.Core.Models;

public enum OsdAnchor
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    Custom
}

public enum OsdPerformanceMode
{
    Light,
    Balanced,
    Heavy
}

public enum OsdLayoutMode
{
    Vertical,
    HorizontalBar
}

public enum OsdMetricId
{
    Fps,
    OnePercentLow,
    PointOnePercentLow,
    FrameTimeMs,
    CpuUsage,
    CpuClock,
    CpuTemp,
    CpuPower,
    GpuUsage,
    GpuClock,
    GpuTemp,
    GpuPower,
    GpuVoltage,
    GpuVram,
    GpuVramPercent,
    GpuMemClock,
    GpuFanPercent,
    GpuFanRpm,
    RamPercent,
    RamGb,
    ProcessRam,
    ProcessName,
    ClockTime,
    NetworkPing,
    NetworkJitter,
    NetworkDownload,
    NetworkUpload,
    NetworkSessionTotal,
    NetworkTodayTotal,
    NetworkTopApp,
    SsdTemp
}

public sealed class OsdLineConfig
{
    public string Label { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#FFFFFF";
    public List<OsdMetricId> Items { get; set; } = [];

    public OsdLineConfig() { }

    public OsdLineConfig(string label, string colorHex, IEnumerable<OsdMetricId> items)
    {
        Label = label;
        ColorHex = colorHex;
        Items = [.. items];
    }

    public OsdLineConfig Clone() => new(Label ?? string.Empty, ColorHex ?? "#FFFFFF", Items ?? []);
}

public sealed class OsdConfig
{
    // Custom line & item layout engine
    public OsdLayoutMode LayoutMode { get; set; } = OsdLayoutMode.Vertical;
    public bool EnableDynamicTempColors { get; set; } = true;
    public int MaxLines { get; set; } = 0;          // 0 = unlimited
    public int MaxItemsPerLine { get; set; } = 0;   // 0 = unlimited (auto-wrap when > 0)
    public string ItemSeparator { get; set; } = " | ";
    public List<OsdLineConfig> CustomLines { get; set; } = CreateDefaultLines();

    // Legacy / preset helper flags
    public bool ShowFps { get; set; } = true;
    public bool ShowOnePercentLow { get; set; } = true;
    public bool ShowPointOnePercentLow { get; set; } = false;
    public bool ShowFrameTimeMs { get; set; } = true;
    public bool ShowFrameTimeGraph { get; set; } = true;
    public bool ShowProcessName { get; set; } = true;
    public bool ShowClockTime { get; set; } = false;

    public bool ShowCpuLine { get; set; } = true;
    public bool SplitCpuTwoLines { get; set; } = false;
    public bool ShowCpuUsage { get; set; } = true;
    public bool ShowCpuClock { get; set; } = true;
    public bool ShowCpuTemp { get; set; } = true;
    public bool ShowCpuPower { get; set; } = true;

    public bool ShowGpuLine { get; set; } = true;
    public bool SplitGpuTwoLines { get; set; } = true;
    public bool ShowGpuUsage { get; set; } = true;
    public bool ShowGpuClock { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public bool ShowGpuPower { get; set; } = true;
    public bool ShowGpuVoltage { get; set; } = false;
    public bool ShowGpuVram { get; set; } = true;
    public bool ShowGpuVramPercent { get; set; } = true;
    public bool ShowGpuMemClock { get; set; } = true;

    public bool ShowMemoryLine { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowRamPercent { get; set; } = true;

    public bool ShowProcessRam { get; set; } = true;
    public bool ShowGpuFanPercent { get; set; } = true;
    public bool ShowGpuFanRpm { get; set; } = true;

    // Style & Typography
    public string FontFamilyName { get; set; } = "Consolas";
    public string FontWeightName { get; set; } = "Bold";
    public double FontSize { get; set; } = 12.5;
    public double LineSpacing { get; set; } = 1;
    public double PaddingSize { get; set; } = 7;
    public double CornerRadius { get; set; } = 5;
    public double BackgroundOpacity { get; set; } = 0.62;
    public bool EnableTextShadow { get; set; } = true;
    public bool ShowBorder { get; set; } = true;
    public double GraphWidth { get; set; } = 185;
    public double GraphHeight { get; set; } = 24;

    // Category Colors
    public string AccentColorHex { get; set; } = "#FF6B2B";
    public string CpuColorHex { get; set; } = "#38BDF8";
    public string GpuColorHex { get; set; } = "#34D399";
    public string RamColorHex { get; set; } = "#FBBF24";
    public string OtherColorHex { get; set; } = "#CBD5E1";
    public string TextColorHex { get; set; } = "#FFFFFF";
    public string BackgroundColorHex { get; set; } = "#0B0D12";

    // Positioning & Performance
    public OsdAnchor Anchor { get; set; } = OsdAnchor.TopLeft;
    public OsdPerformanceMode PerformanceMode { get; set; } = OsdPerformanceMode.Balanced;
    public double CustomX { get; set; } = 24;
    public double CustomY { get; set; } = 24;
    public int RefreshIntervalMs { get; set; } = 500;

    // Hotkey (default Ctrl+Shift+O -> MOD_CONTROL | MOD_SHIFT = 0x0002 | 0x0004 = 0x0006, VK_O = 0x4F)
    public uint HotkeyModifiers { get; set; } = 0x0006;
    public uint HotkeyKey { get; set; } = 0x4F;
    public bool OverlayVisible { get; set; } = true;
    public bool ClickThrough { get; set; } = true;

    public static List<OsdLineConfig> CreateDefaultLines(
        string accent = "#FF6B2B",
        string cpu = "#38BDF8",
        string gpu = "#34D399",
        string ram = "#FBBF24",
        string other = "#CBD5E1") =>
    [
        new("", accent, [OsdMetricId.Fps, OsdMetricId.OnePercentLow, OsdMetricId.FrameTimeMs]),
        new("CPU", cpu, [OsdMetricId.CpuUsage, OsdMetricId.CpuClock, OsdMetricId.CpuTemp, OsdMetricId.CpuPower]),
        new("GPU", gpu, [OsdMetricId.GpuUsage, OsdMetricId.GpuClock, OsdMetricId.GpuTemp, OsdMetricId.GpuPower]),
        new("   ", gpu, [OsdMetricId.GpuVram, OsdMetricId.GpuVramPercent, OsdMetricId.GpuMemClock]),
        new("RAM", ram, [OsdMetricId.RamPercent, OsdMetricId.RamGb]),
        new("PROC", other, [OsdMetricId.ProcessRam, OsdMetricId.ProcessName]),
        new("FAN", other, [OsdMetricId.GpuFanPercent, OsdMetricId.GpuFanRpm])
    ];

    public OsdConfig Clone() => new()
    {
        LayoutMode = LayoutMode,
        EnableDynamicTempColors = EnableDynamicTempColors,
        MaxLines = MaxLines,
        MaxItemsPerLine = MaxItemsPerLine,
        ItemSeparator = ItemSeparator,
        CustomLines = (CustomLines ?? []).Where(l => l != null).Select(l => l.Clone()).ToList(),
        ShowFps = ShowFps,
        ShowOnePercentLow = ShowOnePercentLow,
        ShowPointOnePercentLow = ShowPointOnePercentLow,
        ShowFrameTimeMs = ShowFrameTimeMs,
        ShowFrameTimeGraph = ShowFrameTimeGraph,
        ShowProcessName = ShowProcessName,
        ShowClockTime = ShowClockTime,
        ShowCpuLine = ShowCpuLine,
        SplitCpuTwoLines = SplitCpuTwoLines,
        ShowCpuUsage = ShowCpuUsage,
        ShowCpuClock = ShowCpuClock,
        ShowCpuTemp = ShowCpuTemp,
        ShowCpuPower = ShowCpuPower,
        ShowGpuLine = ShowGpuLine,
        SplitGpuTwoLines = SplitGpuTwoLines,
        ShowGpuUsage = ShowGpuUsage,
        ShowGpuClock = ShowGpuClock,
        ShowGpuTemp = ShowGpuTemp,
        ShowGpuPower = ShowGpuPower,
        ShowGpuVoltage = ShowGpuVoltage,
        ShowGpuVram = ShowGpuVram,
        ShowGpuVramPercent = ShowGpuVramPercent,
        ShowGpuMemClock = ShowGpuMemClock,
        ShowMemoryLine = ShowMemoryLine,
        ShowRam = ShowRam,
        ShowRamPercent = ShowRamPercent,
        ShowProcessRam = ShowProcessRam,
        ShowGpuFanPercent = ShowGpuFanPercent,
        ShowGpuFanRpm = ShowGpuFanRpm,
        FontFamilyName = FontFamilyName,
        FontWeightName = FontWeightName,
        FontSize = FontSize,
        LineSpacing = LineSpacing,
        PaddingSize = PaddingSize,
        CornerRadius = CornerRadius,
        BackgroundOpacity = BackgroundOpacity,
        EnableTextShadow = EnableTextShadow,
        ShowBorder = ShowBorder,
        GraphWidth = GraphWidth,
        GraphHeight = GraphHeight,
        AccentColorHex = AccentColorHex,
        CpuColorHex = CpuColorHex,
        GpuColorHex = GpuColorHex,
        RamColorHex = RamColorHex,
        OtherColorHex = OtherColorHex,
        TextColorHex = TextColorHex,
        BackgroundColorHex = BackgroundColorHex,
        Anchor = Anchor,
        PerformanceMode = PerformanceMode,
        CustomX = CustomX,
        CustomY = CustomY,
        RefreshIntervalMs = RefreshIntervalMs,
        HotkeyModifiers = HotkeyModifiers,
        HotkeyKey = HotkeyKey,
        OverlayVisible = OverlayVisible,
        ClickThrough = ClickThrough
    };

    public void ApplyPerformanceMode(OsdPerformanceMode mode)
    {
        PerformanceMode = mode;
        switch (mode)
        {
            case OsdPerformanceMode.Light:
                RefreshIntervalMs = 1000;
                EnableTextShadow = false;
                ShowFrameTimeGraph = false;
                ShowBorder = false;
                break;
            case OsdPerformanceMode.Balanced:
                RefreshIntervalMs = 500;
                EnableTextShadow = true;
                ShowFrameTimeGraph = true;
                ShowBorder = true;
                break;
            case OsdPerformanceMode.Heavy:
                RefreshIntervalMs = 200;
                EnableTextShadow = true;
                ShowFrameTimeGraph = true;
                ShowBorder = true;
                break;
        }
    }

    public void ApplyPresetAll()
    {
        MaxLines = 0;
        MaxItemsPerLine = 0;
        ShowFrameTimeGraph = true;
        ShowFps = true;
        ShowOnePercentLow = true;
        ShowPointOnePercentLow = true;
        ShowFrameTimeMs = true;
        ShowProcessName = true;
        ShowClockTime = true;
        ShowCpuLine = true;
        SplitCpuTwoLines = true;
        ShowCpuUsage = true;
        ShowCpuClock = true;
        ShowCpuTemp = true;
        ShowCpuPower = true;
        ShowGpuLine = true;
        SplitGpuTwoLines = true;
        ShowGpuUsage = true;
        ShowGpuClock = true;
        ShowGpuTemp = true;
        ShowGpuPower = true;
        ShowGpuVoltage = true;
        ShowGpuVram = true;
        ShowGpuVramPercent = true;
        ShowGpuMemClock = true;
        ShowMemoryLine = true;
        ShowRam = true;
        ShowRamPercent = true;
        ShowProcessRam = true;
        ShowGpuFanPercent = true;
        ShowGpuFanRpm = true;
        CustomLines =
        [
            new("", AccentColorHex, [OsdMetricId.Fps, OsdMetricId.OnePercentLow, OsdMetricId.PointOnePercentLow, OsdMetricId.FrameTimeMs]),
            new("CPU", CpuColorHex, [OsdMetricId.CpuUsage, OsdMetricId.CpuClock]),
            new("   ", CpuColorHex, [OsdMetricId.CpuTemp, OsdMetricId.CpuPower]),
            new("GPU", GpuColorHex, [OsdMetricId.GpuUsage, OsdMetricId.GpuClock, OsdMetricId.GpuTemp, OsdMetricId.GpuPower, OsdMetricId.GpuVoltage]),
            new("   ", GpuColorHex, [OsdMetricId.GpuVram, OsdMetricId.GpuVramPercent, OsdMetricId.GpuMemClock]),
            new("RAM", RamColorHex, [OsdMetricId.RamPercent, OsdMetricId.RamGb]),
            new("PROC", OtherColorHex, [OsdMetricId.ProcessRam, OsdMetricId.ProcessName]),
            new("FAN", OtherColorHex, [OsdMetricId.GpuFanPercent, OsdMetricId.GpuFanRpm]),
            new("TIME", OtherColorHex, [OsdMetricId.ClockTime])
        ];
    }

    public void ApplyPresetCompact()
    {
        MaxLines = 0;
        MaxItemsPerLine = 0;
        ShowFrameTimeGraph = false;
        ShowFps = true;
        ShowOnePercentLow = true;
        ShowPointOnePercentLow = false;
        ShowFrameTimeMs = true;
        ShowProcessName = false;
        ShowClockTime = false;
        ShowCpuLine = true;
        SplitCpuTwoLines = false;
        ShowCpuUsage = true;
        ShowCpuClock = true;
        ShowCpuTemp = true;
        ShowCpuPower = true;
        ShowGpuLine = true;
        SplitGpuTwoLines = true;
        ShowGpuUsage = true;
        ShowGpuClock = true;
        ShowGpuTemp = true;
        ShowGpuPower = true;
        ShowGpuVoltage = false;
        ShowGpuVram = true;
        ShowGpuVramPercent = false;
        ShowGpuMemClock = true;
        ShowMemoryLine = true;
        ShowRam = true;
        ShowRamPercent = true;
        ShowProcessRam = false;
        ShowGpuFanPercent = false;
        ShowGpuFanRpm = false;
        CustomLines =
        [
            new("", AccentColorHex, [OsdMetricId.Fps, OsdMetricId.OnePercentLow, OsdMetricId.FrameTimeMs]),
            new("CPU", CpuColorHex, [OsdMetricId.CpuUsage, OsdMetricId.CpuClock, OsdMetricId.CpuTemp, OsdMetricId.CpuPower]),
            new("GPU", GpuColorHex, [OsdMetricId.GpuUsage, OsdMetricId.GpuClock, OsdMetricId.GpuTemp, OsdMetricId.GpuPower]),
            new("   ", GpuColorHex, [OsdMetricId.GpuVram, OsdMetricId.GpuMemClock]),
            new("RAM", RamColorHex, [OsdMetricId.RamPercent, OsdMetricId.RamGb])
        ];
    }

    public void ApplyPresetMinimal()
    {
        MaxLines = 1;
        MaxItemsPerLine = 0;
        ShowFrameTimeGraph = false;
        ShowFps = true;
        ShowOnePercentLow = false;
        ShowPointOnePercentLow = false;
        ShowFrameTimeMs = false;
        ShowProcessName = false;
        ShowClockTime = false;
        ShowCpuLine = false;
        ShowGpuLine = false;
        ShowMemoryLine = false;
        ShowRam = false;
        ShowRamPercent = false;
        ShowProcessRam = false;
        ShowGpuFanPercent = false;
        ShowGpuFanRpm = false;
        CustomLines =
        [
            new("", AccentColorHex, [OsdMetricId.Fps])
        ];
    }

    public void ApplyPresetDefault()
    {
        MaxLines = 0;
        MaxItemsPerLine = 0;
        ItemSeparator = " | ";
        ShowFrameTimeGraph = true;
        ShowFps = true;
        ShowOnePercentLow = true;
        ShowPointOnePercentLow = false;
        ShowFrameTimeMs = true;
        ShowProcessName = true;
        ShowClockTime = false;
        ShowCpuLine = true;
        SplitCpuTwoLines = false;
        ShowCpuUsage = true;
        ShowCpuClock = true;
        ShowCpuTemp = true;
        ShowCpuPower = true;
        ShowGpuLine = true;
        SplitGpuTwoLines = true;
        ShowGpuUsage = true;
        ShowGpuClock = true;
        ShowGpuTemp = true;
        ShowGpuPower = true;
        ShowGpuVoltage = false;
        ShowGpuVram = true;
        ShowGpuVramPercent = true;
        ShowGpuMemClock = true;
        ShowMemoryLine = true;
        ShowRam = true;
        ShowRamPercent = true;
        ShowProcessRam = true;
        ShowGpuFanPercent = true;
        ShowGpuFanRpm = true;
        CustomLines = CreateDefaultLines(AccentColorHex, CpuColorHex, GpuColorHex, RamColorHex, OtherColorHex);
    }
}
