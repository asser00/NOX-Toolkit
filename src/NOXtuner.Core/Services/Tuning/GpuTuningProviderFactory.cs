using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// Universal multi-vendor GPU tuning provider selector:
/// Probes NVIDIA (NVAPI/NVML) → AMD Radeon (ADLX/ADL2) → Intel Arc (IGCL) → Universal PC fallback.
/// </summary>
public static class GpuTuningProviderFactory
{
    public static IGpuTuningProvider CreateBest(NvmlNative sharedNvml)
    {
        var nvidia = new NvidiaGpuTuningProvider(sharedNvml);
        if (nvidia.Capabilities.IsSupported)
            return nvidia;
        nvidia.Dispose();

        var amd = new AmdAdlxTuningProvider();
        if (amd.Capabilities.IsSupported || amd.Capabilities.Vendor == GpuVendor.Amd)
            return amd;
        amd.Dispose();

        var intel = new IntelIgclTuningProvider();
        if (intel.Capabilities.IsSupported || intel.Capabilities.Vendor == GpuVendor.Intel)
            return intel;
        intel.Dispose();

        return new UniversalFallbackGpuProvider();
    }

    private sealed class UniversalFallbackGpuProvider : IGpuTuningProvider
    {
        public GpuCapabilities Capabilities { get; } = GpuCapabilities.Unsupported(
            GpuVendor.Unknown,
            "Universal PC Mode — Hardware monitoring, CPU control, Display & Auto Game Boost active.");

        public GpuTuningState? ReadCurrentState() => null;
        public TuningResult ApplyPowerLimit(int powerLimitPercent) => TuningResult.Fail(Capabilities.StatusMessage);
        public TuningResult ApplyTempLimit(int tempLimitCelsius) => TuningResult.Fail(Capabilities.StatusMessage);
        public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz) => TuningResult.Fail(Capabilities.StatusMessage);
        public TuningResult ApplyUndervoltCapMv(int maxVoltageMv) => TuningResult.Fail(Capabilities.StatusMessage);
        public TuningResult ClearUndervoltCap() => TuningResult.Ok("No GPU undervolt active.");
        public TuningResult SetFanSpeed(int fanPercent) => TuningResult.Fail(Capabilities.StatusMessage);
        public TuningResult SetFanAuto() => TuningResult.Ok("Fan already on Automatic.");
        public TuningResult ResetToDefaults() => TuningResult.Ok("System at stock defaults.");
        public void Dispose() { }
    }
}
