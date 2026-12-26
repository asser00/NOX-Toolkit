using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

public sealed record GpuCapabilities(
    string GpuName,
    GpuVendor Vendor,
    bool IsSupported,
    bool SupportsPowerLimit,
    bool SupportsTempLimit,
    bool SupportsClockOffsets,
    bool SupportsFanControl,
    bool SupportsVoltageRead,
    bool SupportsUndervoltCap,
    int MinPowerLimitPercent,
    int MaxPowerLimitPercent,
    int MinTempLimitCelsius,
    int MaxTempLimitCelsius,
    int MinCoreOffsetMhz,
    int MaxCoreOffsetMhz,
    int MinMemoryOffsetMhz,
    int MaxMemoryOffsetMhz,
    string StatusMessage,
    string FanSourceName = "Driver",
    int MinUndervoltMv = 650,
    int MaxUndervoltMv = 975)
{
    public static GpuCapabilities Unsupported(GpuVendor vendor, string message) => new(
        "Unavailable",
        vendor,
        false,
        false,
        false,
        false,
        false,
        false,
        false,
        50,
        100,
        60,
        85,
        0,
        0,
        0,
        0,
        message);
}

public sealed record GpuTuningState(
    int PowerLimitPercent,
    int TempLimitCelsius,
    int CoreClockOffsetMhz,
    int MemoryClockOffsetMhz,
    bool IsManualFan,
    int FanPercent);

public sealed record TuningResult(bool Success, string Message)
{
    public static TuningResult Ok(string message) => new(true, message);
    public static TuningResult Fail(string message) => new(false, message);
}

public interface IGpuTuningProvider : IDisposable
{
    GpuCapabilities Capabilities { get; }
    GpuTuningState? ReadCurrentState();
    TuningResult ApplyPowerLimit(int powerLimitPercent);
    TuningResult ApplyTempLimit(int tempLimitCelsius);
    TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz);
    TuningResult ApplyUndervoltCapMv(int maxVoltageMv);
    TuningResult ClearUndervoltCap();
    TuningResult SetFanSpeed(int fanPercent);
    TuningResult SetFanAuto();
    TuningResult ResetToDefaults();
}
