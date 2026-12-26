using System.Runtime.InteropServices;
using System.Text;

namespace NOXtuner.Core.Services.Tuning;

public enum NvmlReturn : int
{
    Success = 0,
    Uninitialized = 1,
    InvalidArgument = 2,
    NotSupported = 3,
    NoPermission = 4,
    AlreadyInitialized = 5,
    NotFound = 6,
    InsufficientSize = 7,
    InsufficientPower = 8,
    DriverNotLoaded = 9,
    Timeout = 10,
    IrqIssue = 11,
    LibraryNotFound = 12,
    FunctionNotFound = 13,
    CorruptedInfoRom = 14,
    GpuIsLost = 15,
    ResetRequired = 16,
    OperatingSystem = 17,
    LibRmVersionMismatch = 18,
    InUse = 19,
    Memory = 20,
    NoData = 21,
    Unknown = 999
}

public enum NvmlTemperatureSensor : int
{
    Gpu = 0
}

public enum NvmlClockType : int
{
    Graphics = 0,
    Sm = 1,
    Mem = 2,
    Video = 3
}

public enum NvmlTemperatureThreshold : int
{
    Shutdown = 0,
    Slowdown = 1,
    MemMax = 2,
    GpuMax = 3
}

[StructLayout(LayoutKind.Sequential)]
public struct NvmlUtilization
{
    public uint Gpu;
    public uint Memory;
}

[StructLayout(LayoutKind.Sequential)]
public struct NvmlMemory
{
    public ulong Total;
    public ulong Free;
    public ulong Used;
}

public sealed record NvmlSnapshot(
    string Name,
    uint ClockGraphicsMhz,
    uint ClockMemoryMhz,
    uint PowerMilliwatts,
    uint PowerLimitMilliwatts,
    uint UtilizationGpuPercent,
    uint TempCelsius,
    uint FanPercent,
    ulong MemoryUsedBytes,
    ulong MemoryTotalBytes,
    bool HasPower,
    bool HasTemp,
    bool HasFan);

/// <summary>
/// Safe P/Invoke wrapper around Windows System32\nvml.dll.
/// Works without admin rights for monitoring and with admin rights for power limit changes.
/// </summary>
public sealed class NvmlNative : IDisposable
{
    private const string NvmlDll = "nvml.dll";
    private readonly object _nativeLock = new();
    private bool _initialized;
    private bool _ownsNvmlInit;
    private IntPtr _deviceHandle;
    private bool _disposed;

    public bool IsInitialized => _initialized && _deviceHandle != IntPtr.Zero;
    public string DeviceName { get; private set; } = string.Empty;
    public uint DefaultPowerLimitMw { get; private set; }
    public uint MinPowerLimitMw { get; private set; }
    public uint MaxPowerLimitMw { get; private set; }
    public bool HasPowerLimitConstraints => MinPowerLimitMw > 0 && MaxPowerLimitMw >= MinPowerLimitMw && DefaultPowerLimitMw > 0;
    public string? LastError { get; private set; }

    public bool TryInitialize(uint gpuIndex = 0)
    {
        lock (_nativeLock)
        {
            if (_disposed) return false;
            if (_initialized)
            {
                return _deviceHandle != IntPtr.Zero;
            }

        try
        {
            var initResult = nvmlInit_v2();
            if (initResult != NvmlReturn.Success && initResult != NvmlReturn.AlreadyInitialized)
            {
                LastError = $"nvmlInit_v2 failed: {initResult}";
                return false;
            }

            _initialized = true;
            _ownsNvmlInit = initResult == NvmlReturn.Success;

            var devResult = nvmlDeviceGetHandleByIndex_v2(gpuIndex, out _deviceHandle);
            if (devResult != NvmlReturn.Success || _deviceHandle == IntPtr.Zero)
            {
                LastError = $"nvmlDeviceGetHandleByIndex_v2 failed: {devResult}";
                CleanupPartialInitUnlocked();
                return false;
            }

            var nameBuf = new StringBuilder(96);
            if (nvmlDeviceGetName(_deviceHandle, nameBuf, (uint)nameBuf.Capacity) == NvmlReturn.Success)
            {
                DeviceName = nameBuf.ToString();
            }
            else
            {
                DeviceName = "NVIDIA GPU";
            }

            try
            {
                if (nvmlDeviceGetPowerManagementDefaultLimit(_deviceHandle, out uint defLimit) == NvmlReturn.Success)
                {
                    DefaultPowerLimitMw = defLimit;
                }
            }
            catch { }

            try
            {
                if (nvmlDeviceGetPowerManagementLimitConstraints(_deviceHandle, out uint minLimit, out uint maxLimit) == NvmlReturn.Success)
                {
                    MinPowerLimitMw = minLimit;
                    MaxPowerLimitMw = maxLimit;
                }
            }
            catch { }

            return true;
        }
        catch (DllNotFoundException)
        {
            LastError = "nvml.dll not found on this system.";
            CleanupPartialInitUnlocked();
            return false;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            CleanupPartialInitUnlocked();
            return false;
        }
        }
    }

    private void CleanupPartialInitUnlocked()
    {
        if (_initialized && _ownsNvmlInit)
        {
            try { nvmlShutdown(); } catch { }
        }
        _initialized = false;
        _ownsNvmlInit = false;
        _deviceHandle = IntPtr.Zero;
    }

    public NvmlSnapshot? ReadSnapshot()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized)
            {
                return null;
            }

            try
            {
                uint gfxClk = 0, memClk = 0, powerMw = 0, powerLimitMw = 0, temp = 0, fan = 0;
                bool hasPower = false, hasTemp = false, hasFan = false;

                if (nvmlDeviceGetClockInfo(_deviceHandle, NvmlClockType.Graphics, out uint tmpGfx) == NvmlReturn.Success)
                    gfxClk = tmpGfx;
                if (nvmlDeviceGetClockInfo(_deviceHandle, NvmlClockType.Mem, out uint tmpMem) == NvmlReturn.Success)
                    memClk = tmpMem;

                if (nvmlDeviceGetPowerUsage(_deviceHandle, out powerMw) == NvmlReturn.Success)
                {
                    hasPower = true;
                }

                if (nvmlDeviceGetPowerManagementLimit(_deviceHandle, out uint tmpLimit) == NvmlReturn.Success)
                    powerLimitMw = tmpLimit;

                NvmlUtilization util = default;
                if (nvmlDeviceGetUtilizationRates(_deviceHandle, out var tmpUtil) == NvmlReturn.Success)
                    util = tmpUtil;

                if (nvmlDeviceGetTemperature(_deviceHandle, NvmlTemperatureSensor.Gpu, out temp) == NvmlReturn.Success)
                {
                    hasTemp = true;
                }

                if (nvmlDeviceGetFanSpeed(_deviceHandle, out fan) == NvmlReturn.Success)
                {
                    hasFan = true;
                }

                NvmlMemory memInfo = default;
                if (nvmlDeviceGetMemoryInfo(_deviceHandle, out var tmpMemInfo) == NvmlReturn.Success)
                    memInfo = tmpMemInfo;

                return new NvmlSnapshot(
                    DeviceName,
                    gfxClk,
                    memClk,
                    powerMw,
                    powerLimitMw,
                    util.Gpu,
                    temp,
                    fan,
                    memInfo.Used,
                    memInfo.Total,
                    hasPower,
                    hasTemp,
                    hasFan);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return null;
            }
        }
    }

    public uint? GetCurrentPowerLimitMw()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized) return null;
            try
            {
                return nvmlDeviceGetPowerManagementLimit(_deviceHandle, out uint limitMw) == NvmlReturn.Success
                    ? limitMw
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public TuningResult SetPowerLimitMw(uint limitMw)
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized) return TuningResult.Fail("NVML not initialized.");
            try
            {
                if (HasPowerLimitConstraints)
                {
                    limitMw = Math.Clamp(limitMw, MinPowerLimitMw, MaxPowerLimitMw);
                }

                var res = nvmlDeviceSetPowerManagementLimit(_deviceHandle, limitMw);
                return res switch
                {
                    NvmlReturn.Success => TuningResult.Ok($"Power limit set to {limitMw / 1000.0:F1} W."),
                    NvmlReturn.NotSupported => TuningResult.Fail("Power limit is locked by this GPU's VBIOS (NotSupported)."),
                    NvmlReturn.NoPermission => TuningResult.Fail("Power limit requires Administrator privileges."),
                    _ => TuningResult.Fail($"NVML power limit failed: {res}.")
                };
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"NVML power limit error: {ex.Message}");
            }
        }
    }

    public uint? GetGpuMaxTempThreshold()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized) return null;
            try
            {
                return nvmlDeviceGetTemperatureThreshold(_deviceHandle, NvmlTemperatureThreshold.GpuMax, out uint threshold) == NvmlReturn.Success
                    ? threshold
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        lock (_nativeLock)
        {
            if (_disposed) return;
            _disposed = true;
            CleanupPartialInitUnlocked();
        }
    }

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlInit_v2();

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlShutdown();

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern NvmlReturn nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetTemperature(IntPtr device, NvmlTemperatureSensor sensorType, out uint temp);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetTemperatureThreshold(IntPtr device, NvmlTemperatureThreshold thresholdType, out uint temp);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetPowerUsage(IntPtr device, out uint power);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint limit);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultLimit);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minLimit, out uint maxLimit);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceSetPowerManagementLimit(IntPtr device, uint limit);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetClockInfo(IntPtr device, NvmlClockType type, out uint clock);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern NvmlReturn nvmlDeviceGetFanSpeed(IntPtr device, out uint speed);
}
