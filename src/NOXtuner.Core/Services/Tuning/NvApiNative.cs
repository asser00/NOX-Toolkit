using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// Safe P/Invoke wrapper around Windows System32\nvapi64.dll via nvapi_QueryInterface.
/// Provides cooler (fan) control, P-State 2.0 core/memory clock offsets, and thermal/power policies.
/// </summary>
public sealed class NvApiNative : IDisposable
{
    private const string NvApiDll = "nvapi64.dll";
    private const int MaxPhysicalGpus = 64;
    private const int MaxCoolersPerGpu = 20;
    private const int MaxPstates = 16;
    private const int MaxClocksPerPstate = 8;
    private const int MaxBaseVoltagesPerPstate = 4;
    private const int MaxPowerPolicies = 4;
    private const int MaxThermalPolicies = 4;

    private const uint IdInitialize = 0x0150E828;
    private const uint IdUnload = 0xD22BDD7E;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdGpuGetCoolerSettings = 0xDA141340;
    private const uint IdGpuSetCoolerLevels = 0x891FA0AE;
    private const uint IdGpuRestoreCoolerSettings = 0x8F6ED0FB;
    private const uint IdGpuGetTachReading = 0x5F608315;
    private const uint IdGpuGetPstates20 = 0x6FF81213;
    private const uint IdGpuSetPstates20 = 0x0F4DAE6B;
    private const uint IdGpuClientThermalPoliciesGetInfo = 0x0D258BB5;
    private const uint IdGpuClientThermalPoliciesGetStatus = 0xE9C425A1;
    private const uint IdGpuClientThermalPoliciesSetStatus = 0x34C0B13D;
    private const uint IdGpuClientVoltRailsGetStatus = 0x465F9BCF;
    private const uint IdGpuGetClockBoostLock = 0xE440B867;
    private const uint IdGpuSetClockBoostLock = 0x39442CFB;

    private const uint DomainGraphics = 0; // NVAPI_GPU_PUBLIC_CLOCK_GRAPHICS
    private const uint DomainMemory = 4;   // NVAPI_GPU_PUBLIC_CLOCK_MEMORY

    private readonly object _nativeLock = new();
    private bool _initialized;
    private bool _disposed;
    private IntPtr _gpuHandle;
    private uint _pstates20Version = 2;

    private NvApiInitializeDelegate? _initialize;
    private NvApiUnloadDelegate? _unload;
    private NvApiEnumPhysicalGpusDelegate? _enumPhysicalGpus;
    private NvApiGpuGetCoolerSettingsDelegate? _getCoolerSettings;
    private NvApiGpuSetCoolerLevelsDelegate? _setCoolerLevels;
    private NvApiGpuRestoreCoolerSettingsDelegate? _restoreCoolerSettings;
    private NvApiGpuGetTachReadingDelegate? _getTachReading;
    private NvApiGpuGetPstates20Delegate? _getPstates20;
    private NvApiGpuSetPstates20Delegate? _setPstates20;
    private NvApiGpuGetPstates20V1Delegate? _getPstates20V1;
    private NvApiGpuSetPstates20V1Delegate? _setPstates20V1;
    private NvApiGpuClientThermalPoliciesGetInfoDelegate? _getThermalPoliciesInfo;
    private NvApiGpuClientThermalPoliciesGetStatusDelegate? _getThermalPoliciesStatus;
    private NvApiGpuClientThermalPoliciesSetStatusDelegate? _setThermalPoliciesStatus;
    private NvApiGpuClientVoltRailsGetStatusDelegate? _getVoltRailsStatus;
    private NvApiGpuGetClockBoostLockDelegate? _getClockBoostLock;
    private NvApiGpuSetClockBoostLockDelegate? _setClockBoostLock;

    public bool IsInitialized => _initialized && _gpuHandle != IntPtr.Zero;
    public bool SupportsCoolerControl { get; private set; }
    public bool SupportsPstates20 { get; private set; }
    public bool SupportsThermalPolicy { get; private set; }
    public bool SupportsVoltageRead { get; private set; }
    public bool SupportsUndervoltCap { get; private set; }
    public int? LastCoolerStatus { get; private set; }
    public int? LastPstates20Status { get; private set; }
    public int? LastVoltageStatus { get; private set; }
    public int? LastBoostLockStatus { get; private set; }
    public string? LastError { get; private set; }

    public bool TryInitialize(int gpuIndex = 0)
    {
        lock (_nativeLock)
        {
            if (_disposed) return false;
            if (gpuIndex < 0 || gpuIndex >= MaxPhysicalGpus)
            {
                LastError = "Invalid GPU index.";
                return false;
            }
            if (_initialized) return _gpuHandle != IntPtr.Zero;

        try
        {
            _initialize = GetDelegate<NvApiInitializeDelegate>(IdInitialize);
            _unload = GetDelegate<NvApiUnloadDelegate>(IdUnload);
            _enumPhysicalGpus = GetDelegate<NvApiEnumPhysicalGpusDelegate>(IdEnumPhysicalGpus);

            if (_initialize == null || _enumPhysicalGpus == null)
            {
                LastError = "Required NVAPI entry points not available.";
                return false;
            }

            int initStatus = _initialize();
            if (initStatus != 0)
            {
                LastError = $"NvAPI_Initialize failed with status {initStatus}.";
                return false;
            }

            _initialized = true;

            var handles = new IntPtr[MaxPhysicalGpus];
            int enumStatus = _enumPhysicalGpus(handles, out int count);
            if (enumStatus != 0 || count <= gpuIndex || handles[gpuIndex] == IntPtr.Zero)
            {
                LastError = $"NvAPI_EnumPhysicalGPUs failed (status={enumStatus}, count={count}).";
                CleanupPartialInitUnlocked();
                return false;
            }

            _gpuHandle = handles[gpuIndex];

            _getCoolerSettings = GetDelegate<NvApiGpuGetCoolerSettingsDelegate>(IdGpuGetCoolerSettings);
            _setCoolerLevels = GetDelegate<NvApiGpuSetCoolerLevelsDelegate>(IdGpuSetCoolerLevels);
            _restoreCoolerSettings = GetDelegate<NvApiGpuRestoreCoolerSettingsDelegate>(IdGpuRestoreCoolerSettings);
            _getTachReading = GetDelegate<NvApiGpuGetTachReadingDelegate>(IdGpuGetTachReading);
            _getPstates20 = GetDelegate<NvApiGpuGetPstates20Delegate>(IdGpuGetPstates20);
            _setPstates20 = GetDelegate<NvApiGpuSetPstates20Delegate>(IdGpuSetPstates20);
            _getPstates20V1 = GetDelegate<NvApiGpuGetPstates20V1Delegate>(IdGpuGetPstates20);
            _setPstates20V1 = GetDelegate<NvApiGpuSetPstates20V1Delegate>(IdGpuSetPstates20);
            _getThermalPoliciesInfo = GetDelegate<NvApiGpuClientThermalPoliciesGetInfoDelegate>(IdGpuClientThermalPoliciesGetInfo);
            _getThermalPoliciesStatus = GetDelegate<NvApiGpuClientThermalPoliciesGetStatusDelegate>(IdGpuClientThermalPoliciesGetStatus);
            _setThermalPoliciesStatus = GetDelegate<NvApiGpuClientThermalPoliciesSetStatusDelegate>(IdGpuClientThermalPoliciesSetStatus);
            _getVoltRailsStatus = GetDelegate<NvApiGpuClientVoltRailsGetStatusDelegate>(IdGpuClientVoltRailsGetStatus);
            _getClockBoostLock = GetDelegate<NvApiGpuGetClockBoostLockDelegate>(IdGpuGetClockBoostLock);
            _setClockBoostLock = GetDelegate<NvApiGpuSetClockBoostLockDelegate>(IdGpuSetClockBoostLock);

            // Probe actual runtime support so laptop/locked GPUs don't report false capabilities
            if (_getThermalPoliciesStatus != null && _setThermalPoliciesStatus != null)
            {
                SupportsThermalPolicy = true;
                if (ReadThermalLimitCelsius() == null)
                {
                    SupportsThermalPolicy = false;
                }
            }

            if (_getCoolerSettings != null && _setCoolerLevels != null)
            {
                SupportsCoolerControl = true;
                if (ReadCoolerStatus() == null)
                {
                    SupportsCoolerControl = false;
                }
            }

            if (_getPstates20 != null && _setPstates20 != null)
            {
                SupportsPstates20 = true;
                if (ReadClockOffsetsMhz() == null)
                {
                    SupportsPstates20 = false;
                }
            }

            if (_getVoltRailsStatus != null)
            {
                SupportsVoltageRead = true;
                if (ReadGpuVoltageMv() == null)
                {
                    SupportsVoltageRead = false;
                }
            }

            if (_getClockBoostLock != null && _setClockBoostLock != null)
            {
                SupportsUndervoltCap = true;
                if (ReadClockBoostLockMhz() == null)
                {
                    SupportsUndervoltCap = false;
                }
            }

            return true;
        }
        catch (DllNotFoundException)
        {
            CleanupPartialInitUnlocked();
            LastError = "nvapi64.dll not found.";
            return false;
        }
        catch (Exception ex)
        {
            CleanupPartialInitUnlocked();
            LastError = ex.Message;
            return false;
        }
        }
    }

    private void CleanupPartialInitUnlocked()
    {
        if (_initialized)
        {
            try { _unload?.Invoke(); } catch { }
        }
        _initialized = false;
        _gpuHandle = IntPtr.Zero;
        SupportsCoolerControl = false;
        SupportsPstates20 = false;
        SupportsThermalPolicy = false;
        SupportsVoltageRead = false;
        SupportsUndervoltCap = false;
    }

    public int? ReadFanRpm()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized || _getTachReading == null) return null;
            try
            {
                int status = _getTachReading(_gpuHandle, out uint value);
                return status == 0 ? (int)value : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public (int CurrentLevel, bool IsManual, int MinLevel, int MaxLevel)? ReadCoolerStatus()
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsCoolerControl) return null;
            try
            {
                var settings = new NvGpuCoolerSettings
                {
                    Version = MakeVersion<NvGpuCoolerSettings>(1),
                    Coolers = new NvCoolerSetting[MaxCoolersPerGpu]
                };

                int status = _getCoolerSettings!(_gpuHandle, 0, ref settings);
                LastCoolerStatus = status;
                if (status != 0 || settings.Count == 0)
                {
                    return null;
                }

                var c = settings.Coolers[0];
                bool isManual = c.CurrentPolicy == 1; // NVAPI_COOLER_POLICY_MANUAL
                return (c.CurrentLevel, isManual, Math.Max(0, c.DefaultMinLevel), Math.Min(100, c.DefaultMaxLevel > 0 ? c.DefaultMaxLevel : 100));
            }
            catch
            {
                return null;
            }
        }
    }

    public TuningResult SetFanPercent(int percent)
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsCoolerControl) return TuningResult.Fail("NVAPI cooler control not available.");
            try
            {
                int clamped = Math.Clamp(percent, 0, 100);
                var levels = new NvGpuCoolerLevels
                {
                    Version = MakeVersion<NvGpuCoolerLevels>(1),
                    Levels = new NvCoolerLevel[MaxCoolersPerGpu]
                };

                levels.Levels[0] = new NvCoolerLevel
                {
                    Level = clamped,
                    Policy = 1 // Manual
                };

                int status = _setCoolerLevels!(_gpuHandle, 0, ref levels);
                return status == 0
                    ? TuningResult.Ok($"Fan speed set to {clamped}%.")
                    : TuningResult.Fail($"NvAPI_GPU_SetCoolerLevels failed (status {status}).");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Fan control error: {ex.Message}");
            }
        }
    }

    public TuningResult RestoreFanAuto()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized) return TuningResult.Fail("NVAPI not initialized.");
            try
            {
                if (_restoreCoolerSettings != null)
                {
                    int status = _restoreCoolerSettings(_gpuHandle, IntPtr.Zero, 0);
                    if (status == 0)
                    {
                        return TuningResult.Ok("Fan control restored to automatic.");
                    }
                }

                if (_setCoolerLevels != null)
                {
                    var levels = new NvGpuCoolerLevels
                    {
                        Version = MakeVersion<NvGpuCoolerLevels>(1),
                        Levels = new NvCoolerLevel[MaxCoolersPerGpu]
                    };
                    levels.Levels[0] = new NvCoolerLevel { Level = 0, Policy = 0x20 }; // Default/Auto
                    int status = _setCoolerLevels(_gpuHandle, 0, ref levels);
                    return status == 0
                        ? TuningResult.Ok("Fan control restored to automatic.")
                        : TuningResult.Fail($"Failed to restore auto fan (status {status}).");
                }

                return TuningResult.Fail("NVAPI cooler restore unavailable.");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Restore auto fan error: {ex.Message}");
            }
        }
    }

    public (int CoreOffsetMhz, int MemoryOffsetMhz)? ReadClockOffsetsMhz()
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsPstates20) return null;
            try
            {
                uint versionUsed = 2;
                var pstatesV2 = CreatePstates20V2();
                int status = _getPstates20!(_gpuHandle, ref pstatesV2);
                uint numPstates = pstatesV2.NumPstates;
                uint numClocks = pstatesV2.NumClocks;
                NvPstate20Entry[] entries = pstatesV2.Pstates;

                if (status != 0 && _getPstates20V1 != null)
                {
                    // Fallback to PStates20 v1 struct layout (without V2 Ov field)
                    versionUsed = 1;
                    var pstatesV1 = CreatePstates20V1();
                    status = _getPstates20V1(_gpuHandle, ref pstatesV1);
                    numPstates = pstatesV1.NumPstates;
                    numClocks = pstatesV1.NumClocks;
                    entries = pstatesV1.Pstates;
                }

                LastPstates20Status = status;
                if (status != 0)
                {
                    return null;
                }
                _pstates20Version = versionUsed;

                int coreKhz = 0;
                int memKhz = 0;

                for (int i = 0; i < Math.Min(numPstates, (uint)MaxPstates); i++)
                {
                    var ps = entries[i];
                    if (ps.PstateId != 0) continue; // P0 boost state

                    for (int c = 0; c < Math.Min(numClocks, (uint)MaxClocksPerPstate); c++)
                    {
                        var clk = ps.Clocks[c];
                        if (clk.DomainId == DomainGraphics) coreKhz = clk.FreqDeltaKhz.Value;
                        if (clk.DomainId == DomainMemory) memKhz = clk.FreqDeltaKhz.Value;
                    }
                    break;
                }

                return (coreKhz / 1000, memKhz / 1000);
            }
            catch
            {
                return null;
            }
        }
    }

    public TuningResult SetClockOffsetsMhz(int coreOffsetMhz, int memoryOffsetMhz)
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsPstates20) return TuningResult.Fail("NVAPI P-State 2.0 clock tuning not available.");
            int clampedCore = Math.Clamp(coreOffsetMhz, -500, 500);
            int clampedMem = Math.Clamp(memoryOffsetMhz, -1000, 2000);
            try
            {
                int setStatus = ApplyPstates20Offsets(_pstates20Version, clampedCore, clampedMem);
                if (setStatus != 0)
                {
                    uint altVersion = _pstates20Version == 2 ? 1u : 2u;
                    int altStatus = ApplyPstates20Offsets(altVersion, clampedCore, clampedMem);
                    if (altStatus == 0)
                    {
                        _pstates20Version = altVersion;
                        setStatus = 0;
                    }
                }

                return setStatus == 0
                    ? TuningResult.Ok($"Clock offsets applied (Core {clampedCore:+#;-#;0} MHz, Mem {clampedMem:+#;-#;0} MHz).")
                    : TuningResult.Fail($"NvAPI_GPU_SetPstates20 failed (status {setStatus}). Try running as Administrator.");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Clock offset error: {ex.Message}");
            }
        }
    }

    private int ApplyPstates20Offsets(uint version, int coreOffsetMhz, int memoryOffsetMhz)
    {
        if (version == 1 && _setPstates20V1 != null)
        {
            var reqV1 = CreatePstates20V1();
            reqV1.NumPstates = 1;
            reqV1.NumClocks = 2;
            reqV1.NumBaseVoltages = 0;
            reqV1.Pstates[0].PstateId = 0;
            reqV1.Pstates[0].Clocks[0].DomainId = DomainGraphics;
            reqV1.Pstates[0].Clocks[0].FreqDeltaKhz.Value = coreOffsetMhz * 1000;
            reqV1.Pstates[0].Clocks[1].DomainId = DomainMemory;
            reqV1.Pstates[0].Clocks[1].FreqDeltaKhz.Value = memoryOffsetMhz * 1000;
            return _setPstates20V1(_gpuHandle, ref reqV1);
        }

        var reqV2 = CreatePstates20V2();
        reqV2.NumPstates = 1;
        reqV2.NumClocks = 2;
        reqV2.NumBaseVoltages = 0;
        reqV2.Pstates[0].PstateId = 0;
        reqV2.Pstates[0].Clocks[0].DomainId = DomainGraphics;
        reqV2.Pstates[0].Clocks[0].FreqDeltaKhz.Value = coreOffsetMhz * 1000;
        reqV2.Pstates[0].Clocks[1].DomainId = DomainMemory;
        reqV2.Pstates[0].Clocks[1].FreqDeltaKhz.Value = memoryOffsetMhz * 1000;
        return _setPstates20!(_gpuHandle, ref reqV2);
    }

    public (int CurrentTempC, int MinTempC, int MaxTempC, int DefaultTempC)? ReadThermalLimitCelsius()
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsThermalPolicy) return null;
            try
            {
                var statusStruct = new NvGpuThermalPoliciesStatus
                {
                    Version = MakeVersion<NvGpuThermalPoliciesStatus>(2),
                    Entries = new NvGpuThermalPolicyStatusEntry[MaxThermalPolicies]
                };

                if (_getThermalPoliciesStatus!(_gpuHandle, ref statusStruct) != 0 || statusStruct.Count == 0)
                {
                    return null;
                }

                int currentC = (int)(statusStruct.Entries[0].Value >> 8);
                int minC = 60, maxC = 92, defC = 83;

                if (_getThermalPoliciesInfo != null)
                {
                    var info = new NvGpuThermalPoliciesInfo
                    {
                        Version = MakeVersion<NvGpuThermalPoliciesInfo>(2),
                        Entries = new NvGpuThermalPolicyInfoEntry[MaxThermalPolicies]
                    };

                    if (_getThermalPoliciesInfo(_gpuHandle, ref info) == 0 && info.Count > 0)
                    {
                        minC = (int)(info.Entries[0].Min >> 8);
                        maxC = (int)(info.Entries[0].Max >> 8);
                        defC = (int)(info.Entries[0].Default >> 8);
                    }
                }

                return (currentC, minC, maxC, defC);
            }
            catch
            {
                return null;
            }
        }
    }

    public TuningResult SetThermalLimitCelsius(int tempLimitCelsius)
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsThermalPolicy) return TuningResult.Fail("NVAPI thermal policy control not available.");
            try
            {
                var statusStruct = new NvGpuThermalPoliciesStatus
                {
                    Version = MakeVersion<NvGpuThermalPoliciesStatus>(2),
                    Entries = new NvGpuThermalPolicyStatusEntry[MaxThermalPolicies]
                };

                if (_getThermalPoliciesStatus!(_gpuHandle, ref statusStruct) != 0 || statusStruct.Count == 0)
                {
                    return TuningResult.Fail("Unable to read current thermal policy.");
                }

                int clampedC = Math.Clamp(tempLimitCelsius, 60, 92);
                statusStruct.Entries[0].Value = (uint)(clampedC << 8);
                int setRes = _setThermalPoliciesStatus!(_gpuHandle, ref statusStruct);
                return setRes == 0
                    ? TuningResult.Ok($"Temp limit set to {clampedC}°C.")
                    : TuningResult.Fail($"NvAPI thermal policy failed (status {setRes}).");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Temp limit error: {ex.Message}");
            }
        }
    }

    public int? ReadGpuVoltageMv()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized || _getVoltRailsStatus == null) return null;
            try
            {
                var status = new NvGpuClientVoltRailsStatus
                {
                    Version = MakeVersion<NvGpuClientVoltRailsStatus>(1)
                };

                int res = _getVoltRailsStatus(_gpuHandle, ref status);
                LastVoltageStatus = res;
                if (res != 0)
                {
                    return null;
                }

                uint uv = status.VoltageUv;
                return uv > 0 ? (int)Math.Round(uv / 1000.0) : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public int? ReadClockBoostLockMhz()
    {
        lock (_nativeLock)
        {
            if (_disposed || !IsInitialized || _getClockBoostLock == null) return null;
            try
            {
                var lockInfo = new NvGpuClockLock
                {
                    Version = MakeVersion<NvGpuClockLock>(2),
                    Entries = new NvGpuClockLockEntry[32]
                };

                int res = _getClockBoostLock(_gpuHandle, ref lockInfo);
                LastBoostLockStatus = res;
                if (res != 0)
                {
                    return null;
                }

                for (int i = 0; i < Math.Min(lockInfo.NumLocks, 32u); i++)
                {
                    var entry = lockInfo.Entries[i];
                    if (entry.ClockDomain == DomainGraphics && entry.LockMode == 2 && entry.VoltageUv > 0)
                    {
                        return (int)Math.Round(entry.VoltageUv / 1000.0);
                    }
                }

                return 0;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Strict UNDERVOLT-ONLY voltage cap via NvAPI_GPU_SetClockBoostLock.
    /// Hard-clamped to 650–975 mV max (well below Pascal's stock 1050 mV ceiling) — overvolting is impossible.
    /// </summary>
    public TuningResult SetStrictVoltageCapMv(int maxVoltageMv)
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsUndervoltCap || _getClockBoostLock == null || _setClockBoostLock == null)
            {
                return TuningResult.Fail("Undervolt lock (ClockBoostLock) is not available on this GPU/driver.");
            }

            const int safeMinMv = 650;
            const int safeMaxMv = 975; // Strictly below stock ~1050 mV ceiling — NO OVERVOLT POSSIBLE
            int clampedMv = Math.Clamp(maxVoltageMv, safeMinMv, safeMaxMv);

            try
            {
                var lockInfo = new NvGpuClockLock
                {
                    Version = MakeVersion<NvGpuClockLock>(2),
                    Entries = new NvGpuClockLockEntry[32]
                };

                int getRes = _getClockBoostLock(_gpuHandle, ref lockInfo);
                if (getRes != 0)
                {
                    return TuningResult.Fail($"GetClockBoostLock failed (status {getRes}).");
                }

                bool found = false;
                for (int i = 0; i < Math.Min(lockInfo.NumLocks, 32u); i++)
                {
                    if (lockInfo.Entries[i].ClockDomain == DomainGraphics)
                    {
                        lockInfo.Entries[i].LockMode = 2;
                        lockInfo.Entries[i].VoltageUv = (uint)(clampedMv * 1000);
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    if (lockInfo.NumLocks >= 32u)
                    {
                        return TuningResult.Fail("ClockBoostLock entry table is full.");
                    }
                    uint insertIndex = lockInfo.NumLocks;
                    lockInfo.Entries[insertIndex] = new NvGpuClockLockEntry
                    {
                        Id = insertIndex,
                        ClockDomain = DomainGraphics,
                        LockMode = 2,
                        VoltageUv = (uint)(clampedMv * 1000)
                    };
                    lockInfo.NumLocks = insertIndex + 1;
                }

                int setRes = _setClockBoostLock(_gpuHandle, ref lockInfo);
                return setRes == 0
                    ? TuningResult.Ok($"Strict undervolt cap applied: max {clampedMv} mV (overvolt blocked).")
                    : TuningResult.Fail($"SetClockBoostLock failed (status {setRes}).");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Undervolt cap error: {ex.Message}");
            }
        }
    }

    public TuningResult ClearVoltageCap()
    {
        lock (_nativeLock)
        {
            if (_disposed || !SupportsUndervoltCap || _getClockBoostLock == null || _setClockBoostLock == null)
            {
                return TuningResult.Ok("Stock dynamic voltage active.");
            }

            try
            {
                var lockInfo = new NvGpuClockLock
                {
                    Version = MakeVersion<NvGpuClockLock>(2),
                    Entries = new NvGpuClockLockEntry[32]
                };

                int getRes = _getClockBoostLock(_gpuHandle, ref lockInfo);
                if (getRes != 0)
                {
                    return TuningResult.Fail($"GetClockBoostLock failed (status {getRes}).");
                }

                for (int i = 0; i < Math.Min(lockInfo.NumLocks, 32u); i++)
                {
                    if (lockInfo.Entries[i].ClockDomain == DomainGraphics)
                    {
                        lockInfo.Entries[i].LockMode = 0; // Reset to dynamic auto
                        lockInfo.Entries[i].VoltageUv = 0;
                    }
                }

                int setRes = _setClockBoostLock(_gpuHandle, ref lockInfo);
                return setRes == 0
                    ? TuningResult.Ok("GPU voltage cap cleared (stock dynamic curve).")
                    : TuningResult.Fail($"Clear voltage cap failed (status {setRes}).");
            }
            catch (Exception ex)
            {
                return TuningResult.Fail($"Clear voltage cap error: {ex.Message}");
            }
        }
    }

    private static NvGpuPerfPstates20Info CreatePstates20V2()
    {
        var pstates = new NvGpuPerfPstates20Info
        {
            Version = MakeVersion<NvGpuPerfPstates20Info>(2),
            Pstates = new NvPstate20Entry[MaxPstates],
            Ov = new NvPstate20OverVolting
            {
                Voltages = new NvPstate20BaseVoltage[MaxBaseVoltagesPerPstate]
            }
        };

        for (int i = 0; i < MaxPstates; i++)
        {
            pstates.Pstates[i].Clocks = new NvPstate20Clock[MaxClocksPerPstate];
            pstates.Pstates[i].BaseVoltages = new NvPstate20BaseVoltage[MaxBaseVoltagesPerPstate];
        }

        return pstates;
    }

    private static NvGpuPerfPstates20InfoV1 CreatePstates20V1()
    {
        var pstates = new NvGpuPerfPstates20InfoV1
        {
            Version = MakeVersion<NvGpuPerfPstates20InfoV1>(1),
            Pstates = new NvPstate20Entry[MaxPstates]
        };

        for (int i = 0; i < MaxPstates; i++)
        {
            pstates.Pstates[i].Clocks = new NvPstate20Clock[MaxClocksPerPstate];
            pstates.Pstates[i].BaseVoltages = new NvPstate20BaseVoltage[MaxBaseVoltagesPerPstate];
        }

        return pstates;
    }

    private static uint MakeVersion<T>(uint version) where T : struct =>
        (uint)Marshal.SizeOf<T>() | (version << 16);

    private static T? GetDelegate<T>(uint id) where T : class
    {
        IntPtr ptr = nvapi_QueryInterface(id);
        return ptr == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public void Dispose()
    {
        lock (_nativeLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_initialized)
            {
                try
                {
                    _unload?.Invoke();
                }
                catch { }
                _initialized = false;
                _gpuHandle = IntPtr.Zero;
            }
        }
    }

    [DllImport(NvApiDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvapi_QueryInterface")]
    private static extern IntPtr nvapi_QueryInterface(uint interfaceId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiInitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiUnloadDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetCoolerSettingsDelegate(IntPtr handle, int coolerIndex, ref NvGpuCoolerSettings settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuSetCoolerLevelsDelegate(IntPtr handle, int coolerIndex, ref NvGpuCoolerLevels levels);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuRestoreCoolerSettingsDelegate(IntPtr handle, IntPtr coolerIndex, uint coolerCount);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetTachReadingDelegate(IntPtr handle, out uint value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetPstates20Delegate(IntPtr handle, ref NvGpuPerfPstates20Info pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuSetPstates20Delegate(IntPtr handle, ref NvGpuPerfPstates20Info pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetPstates20V1Delegate(IntPtr handle, ref NvGpuPerfPstates20InfoV1 pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuSetPstates20V1Delegate(IntPtr handle, ref NvGpuPerfPstates20InfoV1 pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuClientThermalPoliciesGetInfoDelegate(IntPtr handle, ref NvGpuThermalPoliciesInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuClientThermalPoliciesGetStatusDelegate(IntPtr handle, ref NvGpuThermalPoliciesStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuClientThermalPoliciesSetStatusDelegate(IntPtr handle, ref NvGpuThermalPoliciesStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuClientVoltRailsGetStatusDelegate(IntPtr handle, ref NvGpuClientVoltRailsStatus status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetClockBoostLockDelegate(IntPtr handle, ref NvGpuClockLock lockInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuSetClockBoostLockDelegate(IntPtr handle, ref NvGpuClockLock lockInfo);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvCoolerSetting
    {
        public int Type;
        public int Controller;
        public int DefaultMinLevel;
        public int DefaultMaxLevel;
        public int CurrentMinLevel;
        public int CurrentMaxLevel;
        public int CurrentLevel;
        public int DefaultPolicy;
        public int CurrentPolicy;
        public int Target;
        public int ControlType;
        public int Active;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuCoolerSettings
    {
        public uint Version;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxCoolersPerGpu)]
        public NvCoolerSetting[] Coolers;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvCoolerLevel
    {
        public int Level;
        public int Policy;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuCoolerLevels
    {
        public uint Version;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxCoolersPerGpu)]
        public NvCoolerLevel[] Levels;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvPstate20ParamDelta
    {
        public int Value;
        public int Min;
        public int Max;
    }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct NvPstate20ClockData
    {
        [FieldOffset(0)]
        public uint FreqKhz;
        [FieldOffset(0)]
        public uint MinFreqKhz;
        [FieldOffset(4)]
        public uint MaxFreqKhz;
        [FieldOffset(8)]
        public uint VoltageDomainId;
        [FieldOffset(12)]
        public uint MinVoltageUv;
        [FieldOffset(16)]
        public uint MaxVoltageUv;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvPstate20Clock
    {
        public uint DomainId;
        public uint TypeId;
        public uint Flags;
        public NvPstate20ParamDelta FreqDeltaKhz;
        public NvPstate20ClockData Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvPstate20BaseVoltage
    {
        public uint DomainId;
        public uint Flags;
        public uint ValueUv;
        public NvPstate20ParamDelta ValueDeltaUv;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvPstate20Entry
    {
        public uint PstateId;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxClocksPerPstate)]
        public NvPstate20Clock[] Clocks;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxBaseVoltagesPerPstate)]
        public NvPstate20BaseVoltage[] BaseVoltages;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvPstate20OverVolting
    {
        public uint NumVoltages;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxBaseVoltagesPerPstate)]
        public NvPstate20BaseVoltage[] Voltages;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPerfPstates20InfoV1
    {
        public uint Version;
        public uint Flags;
        public uint NumPstates;
        public uint NumClocks;
        public uint NumBaseVoltages;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxPstates)]
        public NvPstate20Entry[] Pstates;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuPerfPstates20Info
    {
        public uint Version;
        public uint Flags;
        public uint NumPstates;
        public uint NumClocks;
        public uint NumBaseVoltages;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxPstates)]
        public NvPstate20Entry[] Pstates;
        public NvPstate20OverVolting Ov;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuThermalPolicyInfoEntry
    {
        public uint Controller;
        public uint Unknown;
        public uint Min;
        public uint Default;
        public uint Max;
        public uint DefaultFlags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuThermalPoliciesInfo
    {
        public uint Version;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxThermalPolicies)]
        public NvGpuThermalPolicyInfoEntry[] Entries;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuThermalPolicyStatusEntry
    {
        public uint Controller;
        public uint Value;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NvGpuThermalPoliciesStatus
    {
        public uint Version;
        public uint Count;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = MaxThermalPolicies)]
        public NvGpuThermalPolicyStatusEntry[] Entries;
    }

    // Exact 0x4C (76-byte) NVAPI_GPU_GetCurrentVoltage (0x465F9BCF) struct with voltage_uV at offset +0x28 (40)
    [StructLayout(LayoutKind.Explicit, Size = 0x4C)]
    private struct NvGpuClientVoltRailsStatus
    {
        [FieldOffset(0x00)]
        public uint Version;
        [FieldOffset(0x04)]
        public uint Flags;
        [FieldOffset(0x28)]
        public uint VoltageUv;
    }

    // Exact 24-byte NV_GPU_CLOCK_LOCK entry used by 0xE440B867 / 0x39442CFB
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NvGpuClockLockEntry
    {
        public uint Id;
        public uint ClockDomain; // unknown1 / domain index
        public uint LockMode;
        public uint Unknown2;
        public uint VoltageUv;
        public uint Unknown3;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NvGpuClockLock
    {
        public uint Version;
        public uint Flags;
        public uint NumLocks;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public NvGpuClockLockEntry[] Entries;
    }
}
