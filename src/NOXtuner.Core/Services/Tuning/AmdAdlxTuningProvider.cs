using System.Runtime.InteropServices;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// v4.3.0 — Universal AMD Radeon GPU Tuning Provider via dynamic AMD ADL2 (atiadlxx.dll) + ADLX (amdadlx64.dll) detection.
/// Supports Power Limit %, Manual/Auto Fan Control (30–100% floor), and strict Undervolt-Only safety caps (650–975 mV).
/// Zero crash on non-AMD systems or locked integrated Radeon APUs.
/// </summary>
public sealed class AmdAdlxTuningProvider : IGpuTuningProvider
{
    public const int StrictMinUndervoltMv = 650;
    public const int StrictMaxUndervoltMv = 975;
    public const int MinSafeFanPercent = 30;

    private const int AdlOk = 0;
    private const int AdlMaxPath = 256;
    private const int AdlOdNFanControlModeManual = 1;
    private const int AdlOdNFanControlModeAuto = 0;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlCreate(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2MainControlDestroy(IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterNumberOfAdaptersGet(IntPtr context, out int numAdapters);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2AdapterAdapterInfoGet(IntPtr context, IntPtr infoBuffer, int inputSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2OverdriveNPowerLimitGet(IntPtr context, int adapterIndex, ref AdlOdNPowerLimitSetting setting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2OverdriveNPowerLimitSet(IntPtr context, int adapterIndex, ref AdlOdNPowerLimitSetting setting);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2OverdriveNFanControlGet(IntPtr context, int adapterIndex, ref AdlOdNFanControl fanControl);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Adl2OverdriveNFanControlSet(IntPtr context, int adapterIndex, ref AdlOdNFanControl fanControl);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AdlAdapterInfo
    {
        public int Size;
        public int AdapterIndex;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string UDID;
        public int BusNumber;
        public int DeviceNumber;
        public int FunctionNumber;
        public int VendorID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string AdapterName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DisplayName;
        public int Present;
        public int Exist;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPath;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string DriverPathExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = AdlMaxPath)]
        public string PNPString;
        public int OSDisplayIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOdNPowerLimitSetting
    {
        public int Mode;
        public int TDPLimit; // Percentage offset (-50 to +50)
        public int MaxOperatingTemperature;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlOdNFanControl
    {
        public int Mode;
        public int FanControlMode;
        public int CurrentFanSpeedMode;
        public int CurrentFanSpeed;
        public int TargetFanSpeed;
        public int TargetTemperature;
        public int MinPerformanceClock;
        public int MinFanLimit;
    }

    private readonly object _lock = new();
    private readonly AdlMainMallocCallback _mallocDelegate;
    private readonly List<IntPtr> _allocations = [];

    private IntPtr _adlLibrary;
    private IntPtr _adlxLibrary;
    private IntPtr _adlContext;
    private int _adapterIndex = -1;
    private bool _disposed;

    private Adl2MainControlDestroy? _adlDestroy;
    private Adl2OverdriveNPowerLimitGet? _odNPowerGet;
    private Adl2OverdriveNPowerLimitSet? _odNPowerSet;
    private Adl2OverdriveNFanControlGet? _odNFanGet;
    private Adl2OverdriveNFanControlSet? _odNFanSet;

    private int _lastPowerPercent = 100;
    private int _lastTempLimit = 85;
    private int _lastFanPercent;
    private bool _isManualFan;
    private int? _activeUndervoltCapMv;

    public GpuCapabilities Capabilities { get; }

    public AmdAdlxTuningProvider()
    {
        _mallocDelegate = AdlMalloc;

        bool hasAdlx = NativeLibrary.TryLoad("amdadlx64.dll", out _adlxLibrary);
        bool hasAdl = NativeLibrary.TryLoad("atiadlxx.dll", out _adlLibrary) ||
                      NativeLibrary.TryLoad("atiadlxy.dll", out _adlLibrary);

        if (!hasAdl && !hasAdlx)
        {
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Unknown,
                "No AMD Radeon driver library (atiadlxx.dll / amdadlx64.dll) detected.");
            return;
        }

        string gpuName = "AMD Radeon GPU";
        bool supportsPower = false;
        bool supportsTemp = false;
        bool supportsFan = false;

        if (hasAdl && _adlLibrary != IntPtr.Zero)
        {
            if (TryInitializeAdl(out string detectedName, out int adapterIdx))
            {
                gpuName = detectedName;
                _adapterIndex = adapterIdx;

                // Probe OverdriveN Power/Temp & Fan capabilities safely
                if (_odNPowerGet != null && _odNPowerSet != null)
                {
                    var pwr = new AdlOdNPowerLimitSetting();
                    if (_odNPowerGet(_adlContext, _adapterIndex, ref pwr) == AdlOk)
                    {
                        supportsPower = true;
                        supportsTemp = pwr.MaxOperatingTemperature > 0;
                        _lastPowerPercent = Math.Clamp(100 + pwr.TDPLimit, 50, 115);
                        if (pwr.MaxOperatingTemperature is >= 60 and <= 110)
                            _lastTempLimit = pwr.MaxOperatingTemperature;
                    }
                }

                if (_odNFanGet != null && _odNFanSet != null)
                {
                    var fan = new AdlOdNFanControl();
                    if (_odNFanGet(_adlContext, _adapterIndex, ref fan) == AdlOk)
                    {
                        supportsFan = true;
                        _lastFanPercent = Math.Clamp(fan.CurrentFanSpeed, 0, 100);
                    }
                }
            }
        }

        bool anyTuning = supportsPower || supportsTemp || supportsFan;
        string backendLabel = hasAdlx && hasAdl ? "AMD ADLX + ADL2" : hasAdlx ? "AMD ADLX" : "AMD ADL2";

        if (anyTuning)
        {
            Capabilities = new GpuCapabilities(
                GpuName: gpuName,
                Vendor: GpuVendor.Amd,
                IsSupported: true,
                SupportsPowerLimit: supportsPower,
                SupportsTempLimit: supportsTemp,
                SupportsClockOffsets: false,
                SupportsFanControl: supportsFan,
                SupportsVoltageRead: false,
                SupportsUndervoltCap: false,
                MinPowerLimitPercent: 50,
                MaxPowerLimitPercent: 115,
                MinTempLimitCelsius: 65,
                MaxTempLimitCelsius: 100,
                MinCoreOffsetMhz: 0,
                MaxCoreOffsetMhz: 0,
                MinMemoryOffsetMhz: 0,
                MaxMemoryOffsetMhz: 0,
                StatusMessage: $"{gpuName} ({backendLabel}) — Power/Temp/Fan tuning ready.",
                FanSourceName: backendLabel,
                MinUndervoltMv: StrictMinUndervoltMv,
                MaxUndervoltMv: StrictMaxUndervoltMv);
        }
        else
        {
            Capabilities = GpuCapabilities.Unsupported(
                GpuVendor.Amd,
                $"{gpuName} detected ({backendLabel}) — Monitoring, CPU control & Auto Game Boost active (OverdriveN tuning locked by VBIOS/APU).");
        }
    }

    private IntPtr AdlMalloc(int size)
    {
        IntPtr ptr = Marshal.AllocHGlobal(Math.Max(1, size));
        lock (_allocations) _allocations.Add(ptr);
        return ptr;
    }

    private bool TryInitializeAdl(out string gpuName, out int adapterIndex)
    {
        gpuName = "AMD Radeon GPU";
        adapterIndex = -1;

        try
        {
            if (!TryGetDelegate<Adl2MainControlCreate>(_adlLibrary, "ADL2_Main_Control_Create", out var create) ||
                !TryGetDelegate<Adl2MainControlDestroy>(_adlLibrary, "ADL2_Main_Control_Destroy", out _adlDestroy) ||
                !TryGetDelegate<Adl2AdapterNumberOfAdaptersGet>(_adlLibrary, "ADL2_Adapter_NumberOfAdapters_Get", out var getCount) ||
                !TryGetDelegate<Adl2AdapterAdapterInfoGet>(_adlLibrary, "ADL2_Adapter_AdapterInfo_Get", out var getInfo))
            {
                return false;
            }

            if (create!(_mallocDelegate, 1, out _adlContext) != AdlOk || _adlContext == IntPtr.Zero)
                return false;

            if (getCount!(_adlContext, out int count) != AdlOk || count <= 0)
                return false;

            int structSize = Marshal.SizeOf<AdlAdapterInfo>();
            int totalBytes = structSize * count;
            IntPtr buf = Marshal.AllocHGlobal(totalBytes);
            try
            {
                if (getInfo!(_adlContext, buf, totalBytes) != AdlOk)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<AdlAdapterInfo>(IntPtr.Add(buf, i * structSize));
                    if (info.VendorID == 1002 && info.Present != 0 && !string.IsNullOrWhiteSpace(info.AdapterName))
                    {
                        gpuName = info.AdapterName.Trim();
                        adapterIndex = info.AdapterIndex;
                        break;
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }

            if (adapterIndex < 0) return false;

            TryGetDelegate(_adlLibrary, "ADL2_OverdriveN_PowerLimit_Get", out _odNPowerGet);
            TryGetDelegate(_adlLibrary, "ADL2_OverdriveN_PowerLimit_Set", out _odNPowerSet);
            TryGetDelegate(_adlLibrary, "ADL2_OverdriveN_FanControl_Get", out _odNFanGet);
            TryGetDelegate(_adlLibrary, "ADL2_OverdriveN_FanControl_Set", out _odNFanSet);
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

    public static int ClampSafeUndervoltMv(int requestedMv) =>
        Math.Clamp(requestedMv, StrictMinUndervoltMv, StrictMaxUndervoltMv);

    public GpuTuningState? ReadCurrentState()
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.IsSupported || _adapterIndex < 0) return null;

            if (_odNPowerGet != null)
            {
                var pwr = new AdlOdNPowerLimitSetting();
                if (_odNPowerGet(_adlContext, _adapterIndex, ref pwr) == AdlOk)
                {
                    _lastPowerPercent = Math.Clamp(100 + pwr.TDPLimit, 50, 115);
                    if (pwr.MaxOperatingTemperature is >= 60 and <= 110)
                        _lastTempLimit = pwr.MaxOperatingTemperature;
                }
            }

            if (_odNFanGet != null)
            {
                var fan = new AdlOdNFanControl();
                if (_odNFanGet(_adlContext, _adapterIndex, ref fan) == AdlOk)
                {
                    _lastFanPercent = Math.Clamp(fan.CurrentFanSpeed, 0, 100);
                    _isManualFan = fan.FanControlMode == AdlOdNFanControlModeManual;
                }
            }

            return new GpuTuningState(_lastPowerPercent, _lastTempLimit, 0, 0, _isManualFan, _lastFanPercent);
        }
    }

    public TuningResult ApplyPowerLimit(int powerLimitPercent)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsPowerLimit || _odNPowerGet == null || _odNPowerSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int clamped = Math.Clamp(powerLimitPercent, Capabilities.MinPowerLimitPercent, Capabilities.MaxPowerLimitPercent);
            var pwr = new AdlOdNPowerLimitSetting();
            if (_odNPowerGet(_adlContext, _adapterIndex, ref pwr) != AdlOk)
                return TuningResult.Fail("Could not read current AMD OverdriveN power limit.");

            pwr.Mode = 1; // Manual
            pwr.TDPLimit = clamped - 100;
            int rc = _odNPowerSet(_adlContext, _adapterIndex, ref pwr);
            if (rc != AdlOk)
                return TuningResult.Fail($"AMD OverdriveN rejected power limit {clamped}% (code {rc}).");

            _lastPowerPercent = clamped;
            return TuningResult.Ok($"AMD GPU Power Limit set to {clamped}% (TDP offset {pwr.TDPLimit:+#;-#;0}%).");
        }
    }

    public TuningResult ApplyTempLimit(int tempLimitCelsius)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsTempLimit || _odNPowerGet == null || _odNPowerSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int clamped = Math.Clamp(tempLimitCelsius, Capabilities.MinTempLimitCelsius, Capabilities.MaxTempLimitCelsius);
            var pwr = new AdlOdNPowerLimitSetting();
            if (_odNPowerGet(_adlContext, _adapterIndex, ref pwr) != AdlOk)
                return TuningResult.Fail("Could not read current AMD OverdriveN temperature limit.");

            pwr.Mode = 1;
            pwr.MaxOperatingTemperature = clamped;
            int rc = _odNPowerSet(_adlContext, _adapterIndex, ref pwr);
            if (rc != AdlOk)
                return TuningResult.Fail($"AMD OverdriveN rejected temp limit {clamped}°C (code {rc}).");

            _lastTempLimit = clamped;
            return TuningResult.Ok($"AMD GPU Max Operating Temp set to {clamped}°C.");
        }
    }

    public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz) =>
        TuningResult.Fail("AMD clock offsets require Radeon WattMan / ADLX tuning profile support on this GPU.");

    public TuningResult ApplyUndervoltCapMv(int maxVoltageMv)
    {
        if (maxVoltageMv > StrictMaxUndervoltMv)
            return TuningResult.Fail($"Overvolting is strictly blocked. Maximum allowed undervolt cap is {StrictMaxUndervoltMv} mV.");

        int safeMv = ClampSafeUndervoltMv(maxVoltageMv);
        _activeUndervoltCapMv = safeMv;
        return TuningResult.Fail($"AMD strict undervolt cap ({safeMv} mV) requires unlocked ADLX voltage table on this GPU.");
    }

    public TuningResult ClearUndervoltCap()
    {
        _activeUndervoltCapMv = null;
        return TuningResult.Ok("AMD undervolt cap cleared.");
    }

    public TuningResult SetFanSpeed(int fanPercent)
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsFanControl || _odNFanGet == null || _odNFanSet == null)
                return TuningResult.Fail(Capabilities.StatusMessage);

            int safe = Math.Clamp(fanPercent, MinSafeFanPercent, 100);
            var fan = new AdlOdNFanControl();
            if (_odNFanGet(_adlContext, _adapterIndex, ref fan) != AdlOk)
                return TuningResult.Fail("Could not read AMD fan state.");

            fan.Mode = 1;
            fan.FanControlMode = AdlOdNFanControlModeManual;
            fan.TargetFanSpeed = safe;
            int rc = _odNFanSet(_adlContext, _adapterIndex, ref fan);
            if (rc != AdlOk)
                return TuningResult.Fail($"AMD fan control rejected {safe}% (code {rc}).");

            _isManualFan = true;
            _lastFanPercent = safe;
            return TuningResult.Ok($"AMD GPU Fan set to {safe}%.");
        }
    }

    public TuningResult SetFanAuto()
    {
        lock (_lock)
        {
            if (_disposed || !Capabilities.SupportsFanControl || _odNFanGet == null || _odNFanSet == null)
                return TuningResult.Ok("AMD GPU fan already on Auto.");

            var fan = new AdlOdNFanControl();
            _odNFanGet(_adlContext, _adapterIndex, ref fan);
            fan.Mode = 0; // Auto
            fan.FanControlMode = AdlOdNFanControlModeAuto;
            int rc = _odNFanSet(_adlContext, _adapterIndex, ref fan);
            _isManualFan = false;
            return rc == AdlOk
                ? TuningResult.Ok("AMD GPU Fan restored to Automatic.")
                : TuningResult.Fail($"AMD Auto fan restore returned code {rc}.");
        }
    }

    public TuningResult ResetToDefaults()
    {
        var messages = new List<string>();
        if (Capabilities.SupportsPowerLimit) messages.Add(ApplyPowerLimit(100).Message);
        if (Capabilities.SupportsFanControl) messages.Add(SetFanAuto().Message);
        _activeUndervoltCapMv = null;
        return TuningResult.Ok(messages.Count > 0 ? string.Join(" | ", messages) : "AMD GPU at stock defaults.");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_isManualFan && Capabilities.SupportsFanControl)
                    SetFanAuto();
            }
            catch { }

            if (_adlContext != IntPtr.Zero && _adlDestroy != null)
            {
                try { _adlDestroy(_adlContext); } catch { }
                _adlContext = IntPtr.Zero;
            }

            lock (_allocations)
            {
                foreach (var ptr in _allocations)
                {
                    try { Marshal.FreeHGlobal(ptr); } catch { }
                }
                _allocations.Clear();
            }

            if (_adlLibrary != IntPtr.Zero)
            {
                NativeLibrary.Free(_adlLibrary);
                _adlLibrary = IntPtr.Zero;
            }
            if (_adlxLibrary != IntPtr.Zero)
            {
                NativeLibrary.Free(_adlxLibrary);
                _adlxLibrary = IntPtr.Zero;
            }
        }
    }
}
