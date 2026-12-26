namespace NOXtuner.Core.Models;

public sealed class FanCurvePoint
{
    public double TempCelsius { get; set; }
    public int FanPercent { get; set; }

    public FanCurvePoint() { }

    public FanCurvePoint(double tempCelsius, int fanPercent)
    {
        TempCelsius = tempCelsius;
        FanPercent = fanPercent;
    }

    public FanCurvePoint Clone() => new(TempCelsius, FanPercent);
}

public sealed class GpuTuningConfig
{
    public int PowerLimitPercent { get; set; } = 100;
    public int TempLimitCelsius { get; set; } = 83;
    public int CoreClockOffsetMhz { get; set; } = 0;
    public int MemoryClockOffsetMhz { get; set; } = 0;

    // Strict undervolt-only cap (caps max GPU voltage downward: 650–975 mV — NEVER overvolts)
    public bool UndervoltCapEnabled { get; set; } = false;
    public int MaxVoltageCapMv { get; set; } = 900;

    public bool FanCurveEnabled { get; set; } = false;
    public int FanHysteresisCelsius { get; set; } = 3;
    public List<FanCurvePoint> FanCurvePoints { get; set; } = CreateDefaultFanCurve();

    public static List<FanCurvePoint> CreateDefaultFanCurve() =>
    [
        new(30, 35),
        new(50, 45),
        new(65, 65),
        new(75, 85),
        new(85, 100)
    ];

    public GpuTuningConfig Clone() => new()
    {
        PowerLimitPercent = PowerLimitPercent,
        TempLimitCelsius = TempLimitCelsius,
        CoreClockOffsetMhz = CoreClockOffsetMhz,
        MemoryClockOffsetMhz = MemoryClockOffsetMhz,
        UndervoltCapEnabled = UndervoltCapEnabled,
        MaxVoltageCapMv = MaxVoltageCapMv,
        FanCurveEnabled = FanCurveEnabled,
        FanHysteresisCelsius = FanHysteresisCelsius,
        FanCurvePoints = (FanCurvePoints ?? CreateDefaultFanCurve())
            .Where(p => p != null)
            .Select(p => p.Clone())
            .ToList()
    };
}
