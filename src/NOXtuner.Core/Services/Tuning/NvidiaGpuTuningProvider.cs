using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

public sealed class NvidiaGpuTuningProvider : IGpuTuningProvider
{
    public const int SafeMinPowerPercent = 50;
    public const int SafeMaxPowerPercent = 116;
    public const int SafeMinTempCelsius = 60;
    public const int SafeMaxTempCelsius = 92;
    public const int SafeMinCoreOffsetMhz = -200;
    public const int SafeMaxCoreOffsetMhz = 200;
    public const int SafeMinMemoryOffsetMhz = -500;
    public const int SafeMaxMemoryOffsetMhz = 600;
    public const int SafeMinUndervoltMv = 650;
    public const int SafeMaxUndervoltMv = 975; // Strict undervolt-only cap — NEVER overvolts

    private readonly NvmlNative _nvml;
    private readonly NvApiNative _nvapi;
    private readonly RazerBladeHidFanController _razerFan;
    private readonly bool _ownsNvml;
    private readonly bool _useRazerFan;
    private bool _nvapiManualFanActive;
    private bool _disposed;
    private readonly uint _defaultPowerLimitMw;
    private readonly int _defaultTempLimitC = 83;

    public GpuCapabilities Capabilities { get; }

    public NvidiaGpuTuningProvider(NvmlNative? sharedNvml = null)
    {
        _ownsNvml = sharedNvml == null;
        _nvml = sharedNvml ?? new NvmlNative();
        if (!_nvml.IsInitialized)
        {
            _nvml.TryInitialize();
        }

        _nvapi = new NvApiNative();
        _nvapi.TryInitialize();
        _razerFan = new RazerBladeHidFanController();

        if (!_nvml.IsInitialized && !_nvapi.IsInitialized)
        {
            Capabilities = GpuCapabilities.Unsupported(GpuVendor.Nvidia, "No NVIDIA GPU detected via NVML or NVAPI.");
            return;
        }

        _useRazerFan = !_nvapi.SupportsCoolerControl && _razerFan.IsSupported;

        _defaultPowerLimitMw = _nvml.DefaultPowerLimitMw;

        int minPowerPct = SafeMinPowerPercent;
        int maxPowerPct = SafeMaxPowerPercent;
        if (_nvml.HasPowerLimitConstraints)
        {
            minPowerPct = Math.Clamp((int)Math.Round(_nvml.MinPowerLimitMw * 100.0 / _nvml.DefaultPowerLimitMw), SafeMinPowerPercent, 100);
            maxPowerPct = Math.Clamp((int)Math.Round(_nvml.MaxPowerLimitMw * 100.0 / _nvml.DefaultPowerLimitMw), 100, SafeMaxPowerPercent);
        }

        int minTempC = SafeMinTempCelsius;
        int maxTempC = SafeMaxTempCelsius;
        var therm = _nvapi.ReadThermalLimitCelsius();
        if (therm.HasValue)
        {
            minTempC = Math.Clamp(therm.Value.MinTempC, SafeMinTempCelsius, 85);
            maxTempC = Math.Clamp(therm.Value.MaxTempC, 75, SafeMaxTempCelsius);
            if (minTempC > maxTempC)
            {
                (minTempC, maxTempC) = (maxTempC, minTempC);
            }
            _defaultTempLimitC = Math.Clamp(therm.Value.DefaultTempC, minTempC, maxTempC);
        }

        string fanSource = _nvapi.SupportsCoolerControl
            ? "NVAPI GPU Cooler"
            : _useRazerFan
                ? $"Razer Blade EC (HID PID_{_razerFan.ProductId:X4})"
                : "EC/BIOS Locked";

        string gpuName = string.IsNullOrWhiteSpace(_nvml.DeviceName) ? "NVIDIA GPU" : _nvml.DeviceName;
        string status = _nvapi.IsInitialized
            ? $"Connected: {gpuName} (NVML + NVAPI | Fan: {fanSource})"
            : $"Connected: {gpuName} (NVML only; NVAPI: {_nvapi.LastError})";

        bool supportsPowerLimit = _nvml.HasPowerLimitConstraints &&
            _nvml.MaxPowerLimitMw > _nvml.MinPowerLimitMw &&
            maxPowerPct > minPowerPct &&
            _nvml.GetCurrentPowerLimitMw().HasValue;

        Capabilities = new GpuCapabilities(
            gpuName,
            GpuVendor.Nvidia,
            true,
            supportsPowerLimit,
            _nvapi.SupportsThermalPolicy,
            _nvapi.SupportsPstates20,
            _nvapi.SupportsCoolerControl || _useRazerFan,
            _nvapi.SupportsVoltageRead,
            _nvapi.SupportsUndervoltCap,
            minPowerPct,
            maxPowerPct,
            minTempC,
            maxTempC,
            SafeMinCoreOffsetMhz,
            SafeMaxCoreOffsetMhz,
            SafeMinMemoryOffsetMhz,
            SafeMaxMemoryOffsetMhz,
            status,
            fanSource,
            SafeMinUndervoltMv,
            SafeMaxUndervoltMv);
    }

    public static int ClampPowerPercent(int value, GpuCapabilities caps) =>
        Math.Clamp(value, caps.MinPowerLimitPercent, caps.MaxPowerLimitPercent);

    public static int ClampTempCelsius(int value, GpuCapabilities caps) =>
        Math.Clamp(value, caps.MinTempLimitCelsius, caps.MaxTempLimitCelsius);

    public static int ClampCoreOffsetMhz(int value, GpuCapabilities caps) =>
        Math.Clamp(value, caps.MinCoreOffsetMhz, caps.MaxCoreOffsetMhz);

    public static int ClampMemoryOffsetMhz(int value, GpuCapabilities caps) =>
        Math.Clamp(value, caps.MinMemoryOffsetMhz, caps.MaxMemoryOffsetMhz);

    public GpuTuningState? ReadCurrentState()
    {
        if (!Capabilities.IsSupported) return null;

        int powerPct = 100;
        if (_defaultPowerLimitMw > 0)
        {
            uint? currentMw = _nvml.GetCurrentPowerLimitMw();
            if (currentMw.HasValue)
            {
                powerPct = (int)Math.Round(currentMw.Value * 100.0 / _defaultPowerLimitMw);
            }
        }

        int tempC = _nvapi.ReadThermalLimitCelsius()?.CurrentTempC ?? _defaultTempLimitC;
        var offsets = _nvapi.ReadClockOffsetsMhz();
        bool isManualFan;
        int fanPercent;
        if (_useRazerFan)
        {
            isManualFan = _razerFan.IsManualActive;
            int? rpm = _razerFan.ReadFanRpm();
            fanPercent = rpm.HasValue
                ? RazerBladeHidFanController.RpmToPercent(rpm.Value)
                : (int)(_nvml.ReadSnapshot()?.FanPercent ?? 0);
        }
        else
        {
            var cooler = _nvapi.ReadCoolerStatus();
            isManualFan = cooler?.IsManual ?? false;
            fanPercent = cooler?.CurrentLevel ?? (int)(_nvml.ReadSnapshot()?.FanPercent ?? 0);
        }

        return new GpuTuningState(
            powerPct,
            tempC,
            offsets?.CoreOffsetMhz ?? 0,
            offsets?.MemoryOffsetMhz ?? 0,
            isManualFan,
            fanPercent);
    }

    public TuningResult ApplyPowerLimit(int powerLimitPercent)
    {
        if (!Capabilities.SupportsPowerLimit || _defaultPowerLimitMw == 0)
        {
            return TuningResult.Fail("Power limit control is not supported on this GPU.");
        }

        int clamped = ClampPowerPercent(powerLimitPercent, Capabilities);
        uint targetMw = (uint)Math.Round(_defaultPowerLimitMw * (clamped / 100.0));
        return _nvml.SetPowerLimitMw(targetMw);
    }

    public TuningResult ApplyTempLimit(int tempLimitCelsius)
    {
        if (!Capabilities.SupportsTempLimit)
        {
            return TuningResult.Fail("Temperature limit control is not supported on this GPU.");
        }

        int clamped = ClampTempCelsius(tempLimitCelsius, Capabilities);
        return _nvapi.SetThermalLimitCelsius(clamped);
    }

    public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz)
    {
        if (!Capabilities.SupportsClockOffsets)
        {
            return TuningResult.Fail("Clock offset control is not supported on this GPU.");
        }

        int clampedCore = ClampCoreOffsetMhz(coreOffsetMhz, Capabilities);
        int clampedMem = ClampMemoryOffsetMhz(memoryOffsetMhz, Capabilities);
        return _nvapi.SetClockOffsetsMhz(clampedCore, clampedMem);
    }

    public static int ClampUndervoltMv(int value) =>
        Math.Clamp(value, SafeMinUndervoltMv, SafeMaxUndervoltMv);

    public TuningResult ApplyUndervoltCapMv(int maxVoltageMv)
    {
        if (!Capabilities.SupportsUndervoltCap)
        {
            return TuningResult.Fail("Strict undervolt cap (ClockBoostLock) is not supported on this GPU/driver.");
        }

        return _nvapi.SetStrictVoltageCapMv(ClampUndervoltMv(maxVoltageMv));
    }

    public TuningResult ClearUndervoltCap()
    {
        return _nvapi.ClearVoltageCap();
    }

    public TuningResult SetFanSpeed(int fanPercent)
    {
        if (!Capabilities.SupportsFanControl)
        {
            return TuningResult.Fail("Fan speed control is not supported on this GPU.");
        }

        int clamped = Math.Clamp(fanPercent, FanCurveController.SafeManualFloorPercent, 100);
        if (_useRazerFan)
        {
            return _razerFan.SetFanPercent(clamped);
        }

        var res = _nvapi.SetFanPercent(clamped);
        if (res.Success)
        {
            _nvapiManualFanActive = true;
        }
        return res;
    }

    public TuningResult SetFanAuto()
    {
        if (!Capabilities.SupportsFanControl)
        {
            return TuningResult.Fail("Fan speed control is not supported on this GPU.");
        }

        if (_useRazerFan)
        {
            return _razerFan.SetFanAuto();
        }

        var res = _nvapi.RestoreFanAuto();
        if (res.Success)
        {
            _nvapiManualFanActive = false;
        }
        return res;
    }

    public TuningResult ResetToDefaults()
    {
        var messages = new List<string>();
        bool anyFailure = false;

        if (Capabilities.SupportsPowerLimit && _defaultPowerLimitMw > 0)
        {
            var r = _nvml.SetPowerLimitMw(_defaultPowerLimitMw);
            if (!r.Success) anyFailure = true;
            messages.Add(r.Message);
        }

        if (Capabilities.SupportsTempLimit)
        {
            var r = _nvapi.SetThermalLimitCelsius(_defaultTempLimitC);
            if (!r.Success) anyFailure = true;
            messages.Add(r.Message);
        }

        if (Capabilities.SupportsClockOffsets)
        {
            var r = _nvapi.SetClockOffsetsMhz(0, 0);
            if (!r.Success) anyFailure = true;
            messages.Add(r.Message);
        }

        if (Capabilities.SupportsUndervoltCap)
        {
            var r = _nvapi.ClearVoltageCap();
            if (!r.Success) anyFailure = true;
            messages.Add(r.Message);
        }

        if (Capabilities.SupportsFanControl)
        {
            var r = SetFanAuto();
            if (!r.Success) anyFailure = true;
            messages.Add(r.Message);
        }

        return anyFailure
            ? TuningResult.Fail(string.Join(" | ", messages))
            : TuningResult.Ok("GPU reset to safe stock defaults (Auto fan + stock voltage).");
    }

    public void Dispose() => Dispose(restoreAuto: true);

    public void Dispose(bool restoreAuto)
    {
        if (_disposed) return;
        _disposed = true;

        _razerFan.Dispose(restoreAuto);
        if (restoreAuto && _nvapiManualFanActive)
        {
            try { _ = _nvapi.RestoreFanAuto(); } catch { }
            _nvapiManualFanActive = false;
        }
        _nvapi.Dispose();
        if (_ownsNvml)
        {
            _nvml.Dispose();
        }
    }
}
