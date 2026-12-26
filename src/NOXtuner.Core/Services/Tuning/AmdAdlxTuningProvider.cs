using System.Runtime.InteropServices;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// Vendor-decoupled AMD ADLX/ADL adapter stub so NOXtuner is ready for future AMD GPUs.
/// Detects amdadlx64.dll or atiadlxx.dll availability without crashing on non-AMD machines.
/// </summary>
public sealed class AmdAdlxTuningProvider : IGpuTuningProvider
{
    public GpuCapabilities Capabilities { get; }

    public AmdAdlxTuningProvider()
    {
        bool hasAdlx = NativeLibrary.TryLoad("amdadlx64.dll", out var adlxHandle);
        if (hasAdlx)
        {
            NativeLibrary.Free(adlxHandle);
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Amd,
                "AMD Radeon GPU detected (ADLX) — Universal monitoring, CPU control & Auto Game Boost active.");
            return;
        }

        bool hasAdl = NativeLibrary.TryLoad("atiadlxx.dll", out var adlHandle);
        if (hasAdl)
        {
            NativeLibrary.Free(adlHandle);
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Amd,
                "AMD Radeon GPU detected (ADL) — Universal monitoring, CPU control & Auto Game Boost active.");
            return;
        }

        Capabilities = GpuCapabilities.Unsupported(
            GpuVendor.Unknown,
            "Universal PC Mode — Hardware monitoring, CPU control, Display & Auto Game Boost active.");
    }

    public GpuTuningState? ReadCurrentState() => null;
    public TuningResult ApplyPowerLimit(int powerLimitPercent) => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult ApplyTempLimit(int tempLimitCelsius) => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz) => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult ApplyUndervoltCapMv(int maxVoltageMv) => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult ClearUndervoltCap() => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult SetFanSpeed(int fanPercent) => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult SetFanAuto() => TuningResult.Fail(Capabilities.StatusMessage);
    public TuningResult ResetToDefaults() => TuningResult.Fail(Capabilities.StatusMessage);
    public void Dispose() { }
}
