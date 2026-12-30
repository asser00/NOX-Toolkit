using System.Runtime.InteropServices;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// v4.3.0 — Universal Intel Arc / Iris Xe GPU Tuning Provider via dynamic Intel Graphics Control Library (IGCL: ControlLib.dll).
/// Supports safe Power Limit, Temperature Limit, Core Frequency Offset, and strict Undervolt-Only negative voltage offsets.
/// Gracefully detects Intel GPUs and falls back cleanly on non-Intel systems or locked integrated UHD/Iris graphics.
/// </summary>
public sealed class IntelIgclTuningProvider : IGpuTuningProvider
{
    public const int StrictMinUndervoltMv = 650;
    public const int StrictMaxUndervoltMv = 975;
    public const int MinSafeFanPercent = 30;

    private const int CtlResultSuccess = 0;
    private const uint CtlImplVersion1_0 = (1u << 16) | 0u;
    private const int CtlMaxDeviceNameLen = 100;

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlInitArgs
    {
        public uint Size;
        public byte Version;
        public uint AppVersion;
        public uint Flags;
        public uint SupportedVersion;
        public Guid ApplicationUID;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct CtlDeviceAdapterProperties
    {
        public uint Size;
        public byte Version;
        public IntPtr pDeviceID;
        public uint device_id_size;
        public int device_type; // 1 = Graphics
        public uint supported_subfunction_flags;
        public ulong driver_version;
        public uint firmware_version_major;
        public uint firmware_version_minor;
        public uint firmware_version_build;
        public uint pci_vendor_id;
        public uint pci_device_id;
        public uint rev_id;
        public uint num_eus_per_sub_slice;
        public uint num_sub_slices_per_slice;
        public uint num_slices;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CtlMaxDeviceNameLen)]
        public string name;
        public uint graphics_adapter_properties;
        public uint Frequency;
        public ushort pci_subsys_id;
        public ushort pci_subsys_vendor_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlOcTelemetryItem
    {
        [MarshalAs(UnmanagedType.I1)]
        public bool bSupported;
        public int units;
        public int type;
        public double value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CtlOcProperties
    {
        public uint Size;
        public byte Version;
        [MarshalAs(UnmanagedType.I1)]
        public bool isSupported;
        [MarshalAs(UnmanagedType.I1)]
        public bool isLocked;
        public double gpuFrequencyOffsetMin;
        public double gpuFrequencyOffsetMax;
        public double gpuFrequencyOffsetStep;
        public double gpuVoltageOffsetMin;
        public double gpuVoltageOffsetMax;
        public double gpuVoltageOffsetStep;
        public double powerLimitMin;
        public double powerLimitMax;
        public double powerLimitStep;
        public double temperatureLimitMin;
        public double temperatureLimitMax;
        public double temperatureLimitStep;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlInitDelegate(ref CtlInitArgs initArgs, out IntPtr apiHandle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlCloseDelegate(IntPtr apiHandle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlEnumerateDevicesDelegate(IntPtr apiHandle, ref uint count, IntPtr[]? handles);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlGetDevicePropertiesDelegate(IntPtr deviceHandle, ref CtlDeviceAdapterProperties props);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockGetPropertiesDelegate(IntPtr deviceHandle, ref CtlOcProperties props);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockPowerLimitGetDelegate(IntPtr deviceHandle, out double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockPowerLimitSetDelegate(IntPtr deviceHandle, double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockTempLimitGetDelegate(IntPtr deviceHandle, out double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockTempLimitSetDelegate(IntPtr deviceHandle, double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockGpuFreqOffsetGetDelegate(IntPtr deviceHandle, out double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockGpuFreqOffsetSetDelegate(IntPtr deviceHandle, double value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CtlOverclockGpuVoltageOffsetSetDelegate(IntPtr deviceHandle, double value);

    private readonly object _lock = new();
    private IntPtr _igclLibrary;
    private IntPtr _apiHandle;
    private IntPtr _deviceHandle;
    private bool _disposed;

    private CtlCloseDelegate? _ctlClose;
    private CtlOverclockPowerLimitGetDelegate? _pwrGet;
    private CtlOverclockPowerLimitSetDelegate? _pwrSet;
    private CtlOverclockTempLimitGetDelegate? _tempGet;
    private CtlOverclockTempLimitSetDelegate? _tempSet;
    private CtlOverclockGpuFreqOffsetGetDelegate? _freqGet;
    private CtlOverclockGpuFreqOffsetSetDelegate? _freqSet;
    private CtlOverclockGpuVoltageOffsetSetDelegate? _voltSet;

    private double _defaultPowerWatts = 150;
    private double _powerMinWatts = 75;
    private double _powerMaxWatts = 175;
    private int _lastPowerPercent = 100;
    private int _lastTempLimit = 85;
    private int _lastCoreOffsetMhz;

    public GpuCapabilities Capabilities { get; }

    public IntelIgclTuningProvider()
    {
        bool loaded = NativeLibrary.TryLoad("ControlLib.dll", out _igclLibrary) ||
                      NativeLibrary.TryLoad("ControlLib64.dll", out _igclLibrary);

        if (!loaded || _igclLibrary == IntPtr.Zero)
        {
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Unknown,
                "No Intel IGCL library (ControlLib.dll) detected.");
            return;
        }

        if (!TryInitializeIgcl(out string gpuName, out var ocProps))
        {
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Intel,
                "Intel GPU detected (IGCL) — Monitoring, CPU control & Auto Game Boost active.");
            return;
        }

        bool canTune = ocProps.isSupported && !ocProps.isLocked;
        bool supportsPower = canTune && _pwrGet != null && _pwrSet != null && ocProps.powerLimitMax > ocProps.powerLimitMin;
        bool supportsTemp = canTune && _tempGet != null && _tempSet != null && ocProps.temperatureLimitMax > ocProps.temperatureLimitMin;
        bool supportsClock = canTune && _freqGet != null && _freqSet != null && ocProps.gpuFrequencyOffsetMax > ocProps.gpuFrequencyOffsetMin;
        bool supportsUndervolt = canTune && _voltSet != null && ocProps.gpuVoltageOffsetMin < 0;

        if (supportsPower)
        {
            _powerMinWatts = ocProps.powerLimitMin;
            _powerMaxWatts = ocProps.powerLimitMax;
            if (_pwrGet!(_deviceHandle, out double curW) == CtlResultSuccess && curW > 0)
                _defaultPowerWatts = curW;
        }

        if (supportsPower || supportsTemp || supportsClock || supportsUndervolt)
        {
            int minPwrPct = _defaultPowerWatts > 0 ? Math.Clamp((int)Math.Round(_powerMinWatts / _defaultPowerWatts * 100.0), 40, 100) : 50;
            int maxPwrPct = _defaultPowerWatts > 0 ? Math.Clamp((int)Math.Round(_powerMaxWatts / _defaultPowerWatts * 100.0), 100, 125) : 115;

            Capabilities = new GpuCapabilities(
                GpuName: gpuName,
                Vendor: GpuVendor.Intel,
                IsSupported: true,
                SupportsPowerLimit: supportsPower,
                SupportsTempLimit: supportsTemp,
                SupportsClockOffsets: supportsClock,
                SupportsFanControl: false,
                SupportsVoltageRead: false,
                SupportsUndervoltCap: supportsUndervolt,
                MinPowerLimitPercent: minPwrPct,
                MaxPowerLimitPercent: maxPwrPct,
                MinTempLimitCelsius: Math.Clamp((int)Math.Round(ocProps.temperatureLimitMin), 60, 85),
                MaxTempLimitCelsius: Math.Clamp((int)Math.Round(ocProps.temperatureLimitMax), 80, 105),
                MinCoreOffsetMhz: Math.Clamp((int)Math.Round(ocProps.gpuFrequencyOffsetMin), -300, 0),
                MaxCoreOffsetMhz: Math.Clamp((int)Math.Round(ocProps.gpuFrequencyOffsetMax), 0, 300),
                MinMemoryOffsetMhz: 0,
                MaxMemoryOffsetMhz: 0,
                StatusMessage: $"{gpuName} (Intel IGCL) — Safe GPU tuning active (undervolt-only voltage guard).",
                FanSourceName: "Intel IGCL",
                MinUndervoltMv: StrictMinUndervoltMv,
                MaxUndervoltMv: StrictMaxUndervoltMv);
        }
        else
        {
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Intel,
                $"{gpuName} (Intel IGCL) — Monitoring, CPU control & Auto Game Boost active (OC locked on iGPU/VBIOS).");
        }
    }

    private bool TryInitializeIgcl(out string gpuName, out CtlOcProperties ocProps)
    {
        gpuName = "Intel Arc / Iris GPU";
        ocProps = default;

        try
        {
            if (!TryGetDelegate<CtlInitDelegate>(_igclLibrary, "ctlInit", out var ctlInit) ||
                !TryGetDelegate<CtlCloseDelegate>(_igclLibrary, "ctlClose", out _ctlClose) ||
                !TryGetDelegate<CtlEnumerateDevicesDelegate>(_igclLibrary, "ctlEnumerateDevices", out var ctlEnum))
            {
                return false;
            }

            var initArgs = new CtlInitArgs
            {
                Size = (uint)Marshal.SizeOf<CtlInitArgs>(),
                Version = 0,
                AppVersion = CtlImplVersion1_0,
                Flags = 0,
                ApplicationUID = new Guid("7E2A9B14-5D12-4A4E-9D1C-4E12B8F24300")
            };

            if (ctlInit!(ref initArgs, out _apiHandle) != CtlResultSuccess || _apiHandle == IntPtr.Zero)
                return false;

            uint count = 0;
            if (ctlEnum!(_apiHandle, ref count, null) != CtlResultSuccess || count == 0)
                return false;

            var handles = new IntPtr[count];
            if (ctlEnum(_apiHandle, ref count, handles) != CtlResultSuccess || count == 0)
                return false;

            TryGetDelegate<CtlGetDevicePropertiesDelegate>(_igclLibrary, "ctlGetDeviceProperties", out var getProps);
            TryGetDelegate<CtlOverclockGetPropertiesDelegate>(_igclLibrary, "ctlOverclockGetProperties", out var getOcProps);

            _deviceHandle = handles[0];
            if (getProps != null)
            {
                foreach (var h in handles)
                {
                    var p = new CtlDeviceAdapterProperties { Size = (uint)Marshal.SizeOf<CtlDeviceAdapterProperties>(), Version = 0 };
                    if (getProps(h, ref p) == CtlResultSuccess && p.pci_vendor_id == 0x8086)
                    {
                        _deviceHandle = h;
                        if (!string.IsNullOrWhiteSpace(p.name))
                            gpuName = p.name.Trim();
                        // Prefer discrete Intel Arc over integrated graphics if multiple Intel adapters exist
                        if (gpuName.Contains("Arc", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }

            if (getOcProps != null)
            {
                var oc = new CtlOcProperties { Size = (uint)Marshal.SizeOf<CtlOcProperties>(), Version = 0 };
                if (getOcProps(_deviceHandle, ref oc) == CtlResultSuccess)
                    ocProps = oc;
            }

            TryGetDelegate(_igclLibrary, "ctlOverclockPowerLimitGet", out _pwrGet);
            TryGetDelegate(_igclLibrary, "ctlOverclockPowerLimitSet", out _pwrSet);
            TryGetDelegate(_igclLibrary, "ctlOverclockTemperatureLimitGet", out _tempGet);
            TryGetDelegate(_igclLibrary, "ctlOverclockTemperatureLimitSet", out _tempSet);
            TryGetDelegate(_igclLibrary, "ctlOverclockGpuFrequencyOffsetGet", out _freqGet);
            TryGetDelegate(_igclLibrary, "ctlOverclockGpuFrequencyOffsetSet", out _freqSet);
            TryGetDelegate(_igclLibrary, "ctlOverclockGpuVoltageOffsetSet", out _voltSet);

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetDelegate<T>(IntPtr lib, string exportName, out T? del) where T : Delegate
    {
        del = null;
        if (lib == IntPtr.Zero || !NativeLibrary.TryGetExport(lib, exportName, out IntPtr addr))
            return false;
        del = Marshal.GetDelegateForFunctionPointer<T>(addr);
        return true;
    }

    public static double ComputeSafeNegativeVoltageOffsetMv(int maxVoltageCapMv)
    {
        int safeCap = Math.Clamp(maxVoltageCapMv, StrictMinUndervoltMv, StrictMaxUndervoltMv);
        // Convert target cap (650–975 mV) into a strictly negative offset (never > 0 mV!)
        return Math.Min(0.0, safeCap - 1000.0);
    }

    public GpuTuningState? ReadCurrentState()
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.IsSupported) return null;
            if (_pwrGet != null && _pwrGet(_deviceHandle, out double w) == CtlResultSuccess && _defaultPowerWatts > 0)
                _lastPowerPercent = Math.Clamp((int)Math.Round(w / _defaultPowerWatts * 100.0), Capabilities.MinPowerLimitPercent, Capabilities.MaxPowerLimitPercent);
            if (_tempGet != null && _tempGet(_deviceHandle, out double t) == CtlResultSuccess)
                _lastTempLimit = (int)Math.Round(t);
            if (_freqGet != null && _freqGet(_deviceHandle, out double f) == CtlResultSuccess)
                _lastCoreOffsetMhz = (int)Math.Round(f);

            return new GpuTuningState(_lastPowerPercent, _lastTempLimit, _lastCoreOffsetMhz, 0, false, 0);
        }
    }

    public TuningResult ApplyPowerLimit(int powerLimitPercent)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsPowerLimit || _pwrSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int clampedPct = Math.Clamp(powerLimitPercent, Capabilities.MinPowerLimitPercent, Capabilities.MaxPowerLimitPercent);
            double watts = Math.Clamp(_defaultPowerWatts * (clampedPct / 100.0), _powerMinWatts, _powerMaxWatts);
            int rc = _pwrSet(_deviceHandle, watts);
            if (rc != CtlResultSuccess)
                return TuningResult.Fail($"Intel IGCL rejected power limit {watts:F0} W (code {rc}).");

            _lastPowerPercent = clampedPct;
            return TuningResult.Ok($"Intel GPU Power Limit set to {clampedPct}% ({watts:F0} W).");
        }
    }

    public TuningResult ApplyTempLimit(int tempLimitCelsius)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsTempLimit || _tempSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int clamped = Math.Clamp(tempLimitCelsius, Capabilities.MinTempLimitCelsius, Capabilities.MaxTempLimitCelsius);
            int rc = _tempSet(_deviceHandle, clamped);
            if (rc != CtlResultSuccess)
                return TuningResult.Fail($"Intel IGCL rejected temp limit {clamped}°C (code {rc}).");

            _lastTempLimit = clamped;
            return TuningResult.Ok($"Intel GPU Temperature Limit set to {clamped}°C.");
        }
    }

    public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsClockOffsets || _freqSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int clampedCore = Math.Clamp(coreOffsetMhz, Capabilities.MinCoreOffsetMhz, Capabilities.MaxCoreOffsetMhz);
            int rc = _freqSet(_deviceHandle, clampedCore);
            if (rc != CtlResultSuccess)
                return TuningResult.Fail($"Intel IGCL rejected core clock offset {clampedCore:+#;-#;0} MHz (code {rc}).");

            _lastCoreOffsetMhz = clampedCore;
            return TuningResult.Ok($"Intel GPU Core Frequency Offset set to {clampedCore:+#;-#;0} MHz.");
        }
    }

    public TuningResult ApplyUndervoltCapMv(int maxVoltageMv)
    {
        lock (_lock)
        {
            if (maxVoltageMv > StrictMaxUndervoltMv)
                return TuningResult.Fail($"Overvolting is strictly blocked. Maximum allowed cap is {StrictMaxUndervoltMv} mV.");

            if (_disposed || !Capabilities.SupportsUndervoltCap || _voltSet == null)
                return TuningResult.Fail("Intel IGCL voltage offset is not unlocked on this GPU.");

            double negOffsetMv = ComputeSafeNegativeVoltageOffsetMv(maxVoltageMv);
            int rc = _voltSet(_deviceHandle, negOffsetMv);
            if (rc != CtlResultSuccess)
                return TuningResult.Fail($"Intel IGCL rejected undervolt offset {negOffsetMv:F0} mV (code {rc}).");

            return TuningResult.Ok($"Intel GPU strict undervolt applied ({negOffsetMv:F0} mV offset, cap ≤ {maxVoltageMv} mV).");
        }
    }

    public TuningResult ClearUndervoltCap()
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsUndervoltCap || _voltSet == null)
                return TuningResult.Ok("Intel GPU voltage at stock default.");
            _voltSet(_deviceHandle, 0.0);
            return TuningResult.Ok("Intel GPU voltage offset reset to 0 mV.");
        }
    }

    public TuningResult SetFanSpeed(int fanPercent) =>
        TuningResult.Fail("Intel Arc fan curve is managed by Intel Graphics Software / firmware on this adapter.");

    public TuningResult SetFanAuto() => TuningResult.Ok("Intel GPU fan on Automatic.");

    public TuningResult ResetToDefaults()
    {
        var msgs = new List<string>();
        if (Capabilities.SupportsPowerLimit) msgs.Add(ApplyPowerLimit(100).Message);
        if (Capabilities.SupportsClockOffsets) msgs.Add(ApplyClockOffsets(0, 0).Message);
        if (Capabilities.SupportsUndervoltCap) msgs.Add(ClearUndervoltCap().Message);
        return TuningResult.Ok(msgs.Count > 0 ? string.Join(" | ", msgs) : "Intel GPU at stock defaults.");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_apiHandle != IntPtr.Zero && _ctlClose != null)
            {
                try { _ctlClose(_apiHandle); } catch { }
                _apiHandle = IntPtr.Zero;
            }
            if (_igclLibrary != IntPtr.Zero)
            {
                NativeLibrary.Free(_igclLibrary);
                _igclLibrary = IntPtr.Zero;
            }
        }
    }
}
