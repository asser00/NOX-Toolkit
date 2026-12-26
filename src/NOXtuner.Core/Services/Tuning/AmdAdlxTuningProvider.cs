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
                "AMD ADLX runtime detected (amdadlx64.dll) — ADLX tuning adapter placeholder ready.");
            return;
        }

        bool hasAdl = NativeLibrary.TryLoad("atiadlxx.dll", out var adlHandle);
        if (hasAdl)
        {
            NativeLibrary.Free(adlHandle);
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Amd,
                "AMD ADL runtime detected (atiadlxx.dll) — ADL tuning adapter placeholder ready.");
            return;
        }

        Capabilities = GpuCapabilities.Unsupported(
            GpuVendor.Amd,
            "No AMD GPU runtime detected.");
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
