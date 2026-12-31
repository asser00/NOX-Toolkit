using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.Tuning;

namespace NOXtuner.Core.Services.Hardware;

public sealed record TelemetryPollOptions(
    bool PollCpu = true,
    bool PollGpu = true,
    bool PollSystemRam = true,
    bool PollProcessRam = true)
{
    public static TelemetryPollOptions All { get; } = new(true, true, true, true);
}

public sealed class HardwareTelemetryService : IDisposable
{
    private readonly Computer _computer;
    private readonly NvmlNative _nvml;
    private readonly NvApiNative _nvapi;
    private readonly bool _ownsNvml;
    private readonly object _lock = new();
    private readonly object _storageLock = new();
    private DateTime _lastStorageSampleUtc = DateTime.MinValue;
    private StorageMetrics _cachedStorage = StorageMetrics.Empty;
    private PerformanceCounter? _cpuUsageCounter;
    private PerformanceCounter? _cpuBaseFreqCounter;
    private PerformanceCounter? _cpuPerfPctCounter;
    private bool _perfCountersInitialized;
    private bool _computerOpen;
    private bool _disposed;

    public NvmlNative SharedNvml => _nvml;
    public string CpuName { get; private set; } = "CPU";
    public string GpuName { get; private set; } = "GPU";
    public string StatusMessage { get; private set; } = "Initializing sensors...";

    public HardwareTelemetryService(NvmlNative? sharedNvml = null, bool deferHeavyInit = false)
    {
        _ownsNvml = sharedNvml == null;
        _nvml = sharedNvml ?? new NvmlNative();
        _nvml.TryInitialize();

        _nvapi = new NvApiNative();
        _nvapi.TryInitialize();

        if (_nvml.IsInitialized && !string.IsNullOrWhiteSpace(_nvml.DeviceName))
        {
            GpuName = _nvml.DeviceName;
        }

        _computer = new Computer
        {
            IsCpuEnabled = true,
            // Performance optimization: skip LHM GPU & Memory polling when fast native APIs handle them
            IsGpuEnabled = !_nvml.IsInitialized,
            IsMemoryEnabled = false,
            IsMotherboardEnabled = false,
            IsStorageEnabled = false,
            IsNetworkEnabled = false,
            IsControllerEnabled = false
        };

        if (deferHeavyInit)
        {
            StatusMessage = _nvml.IsInitialized
                ? $"NVML active ({_nvml.DeviceName}); loading CPU/RAM sensors..."
                : "Loading hardware sensors...";
            _ = Task.Run(InitializeHeavySensors);
        }
        else
        {
            InitializeHeavySensors();
        }
    }

    private void InitializeHeavySensors()
    {
        lock (_lock)
        {
            if (_disposed) return;

            try
            {
                _computer.Open();
                _computerOpen = true;
                foreach (var hw in _computer.Hardware)
                {
                    if (hw.HardwareType == HardwareType.Cpu) CpuName = hw.Name;
                    if (hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && !_nvml.IsInitialized)
                    {
                        GpuName = hw.Name;
                    }
                }
                StatusMessage = _nvml.IsInitialized
                    ? $"Sensors active (NVML: {_nvml.DeviceName} + LHM)"
                    : "Sensors active (LibreHardwareMonitor)";
            }
            catch (Exception ex)
            {
                if (_computerOpen)
                {
                    try { _computer.Close(); } catch { }
                    _computerOpen = false;
                }
                StatusMessage = _nvml.IsInitialized
                    ? $"NVML active (LHM limited: {ex.Message})"
                    : $"Sensor init limited: {ex.Message}";
                EnsurePerfCountersUnlocked();
            }
        }
    }

    private void EnsurePerfCountersUnlocked()
    {
        if (_perfCountersInitialized) return;
        _perfCountersInitialized = true;

        try
        {
            _cpuUsageCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
            _ = _cpuUsageCounter.NextValue();
        }
        catch
        {
            _cpuUsageCounter?.Dispose();
            _cpuUsageCounter = null;
        }

        try
        {
            _cpuBaseFreqCounter = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total", true);
            _cpuPerfPctCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", true);
            _ = _cpuBaseFreqCounter.NextValue();
            _ = _cpuPerfPctCounter.NextValue();
        }
        catch
        {
            _cpuBaseFreqCounter?.Dispose();
            _cpuPerfPctCounter?.Dispose();
            _cpuBaseFreqCounter = null;
            _cpuPerfPctCounter = null;
        }
    }

    public (CpuMetrics Cpu, GpuMetrics Gpu, RamMetrics Ram) Sample(
        int foregroundPid = 0,
        string foregroundProcessName = "",
        TelemetryPollOptions? options = null)
    {
        var opts = options ?? TelemetryPollOptions.All;

        lock (_lock)
        {
            if (_disposed)
            {
                return (CpuMetrics.Empty, GpuMetrics.Empty, RamMetrics.Empty);
            }

            double cpuClock = 0, cpuPower = 0, cpuUsage = 0, cpuTemp = 0;
            bool cpuHasPower = false, cpuHasTemp = false, cpuHasPreferredTemp = false;

            double gpuClock = 0, gpuMemClock = 0, gpuPower = 0, gpuUsage = 0, gpuTemp = 0;
            int gpuFanPct = 0, gpuFanRpm = 0, gpuVoltageMv = 0;
            double vramUsedMb = 0, vramTotalMb = 0;
            bool gpuHasPower = false, gpuHasPreferredPower = false, gpuHasTemp = false, gpuHasFan = false, gpuHasVoltage = false;
            GpuVendor gpuVendor = _nvml.IsInitialized ? GpuVendor.Nvidia : GpuVendor.Unknown;

            double ramUsedGb = 0, ramTotalGb = 0;

            if (_computerOpen && (opts.PollCpu || (opts.PollGpu && !_nvml.IsInitialized)))
            {
                try
                {
                    // Pick the single highest-priority LHM GPU (discrete NVIDIA/AMD over Intel iGPU) BEFORE calling hw.Update()
                    IHardware? selectedLhmGpu = null;
                    if (opts.PollGpu && !_nvml.IsInitialized)
                    {
                        foreach (var candidate in _computer.Hardware)
                        {
                            if (candidate.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd)
                            {
                                selectedLhmGpu = candidate;
                                break;
                            }
                            if (candidate.HardwareType == HardwareType.GpuIntel && selectedLhmGpu == null)
                            {
                                selectedLhmGpu = candidate;
                            }
                        }
                    }

                    foreach (var hw in _computer.Hardware)
                    {
                        bool pollThisCpu = hw.HardwareType == HardwareType.Cpu && opts.PollCpu;
                        bool pollThisGpu = ReferenceEquals(hw, selectedLhmGpu);

                        if (!pollThisCpu && !pollThisGpu)
                        {
                            continue;
                        }

                        hw.Update();

                        if (pollThisCpu)
                        {
                            CpuName = hw.Name;
                            double maxCoreClock = 0;
                            double sumCoreClock = 0;
                            int cpuClockSamples = 0;

                            foreach (var sensor in hw.Sensors)
                            {
                                if (!sensor.Value.HasValue) continue;
                                float val = sensor.Value.Value;
                                if (!float.IsFinite(val)) continue;

                                switch (sensor.SensorType)
                                {
                                    case SensorType.Load when sensor.Name.Equals("CPU Total", StringComparison.OrdinalIgnoreCase):
                                        cpuUsage = Math.Clamp(val, 0, 100);
                                        break;
                                    case SensorType.Temperature:
                                        if (sensor.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("TjMax", StringComparison.OrdinalIgnoreCase))
                                        {
                                            break;
                                        }
                                        bool isPreferredTemp =
                                            sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("Tdie", StringComparison.OrdinalIgnoreCase);
                                        if (val is > 0 and < 130)
                                        {
                                            if (isPreferredTemp)
                                            {
                                                cpuTemp = cpuHasPreferredTemp ? Math.Max(cpuTemp, val) : val;
                                                cpuHasPreferredTemp = true;
                                                cpuHasTemp = true;
                                            }
                                            else if (!cpuHasPreferredTemp)
                                            {
                                                cpuTemp = Math.Max(cpuTemp, val);
                                                cpuHasTemp = true;
                                            }
                                        }
                                        break;
                                    case SensorType.Power:
                                        if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || !cpuHasPower)
                                        {
                                            if (val >= 0 && val < 1000)
                                            {
                                                cpuPower = val;
                                                cpuHasPower = true;
                                            }
                                        }
                                        break;
                                    case SensorType.Clock:
                                        if (sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase) && val > 100)
                                        {
                                            sumCoreClock += val;
                                            cpuClockSamples++;
                                            if (val > maxCoreClock) maxCoreClock = val;
                                        }
                                        break;
                                }
                            }

                            if (cpuClockSamples > 0)
                            {
                                cpuClock = sumCoreClock / cpuClockSamples;
                            }
                            else if (maxCoreClock > 0)
                            {
                                cpuClock = maxCoreClock;
                            }
                        }
                        else if (pollThisGpu)
                        {
                            gpuVendor = hw.HardwareType switch
                            {
                                HardwareType.GpuNvidia => GpuVendor.Nvidia,
                                HardwareType.GpuAmd => GpuVendor.Amd,
                                HardwareType.GpuIntel => GpuVendor.Intel,
                                _ => GpuVendor.Unknown
                            };

                            if (string.IsNullOrWhiteSpace(GpuName) || !_nvml.IsInitialized)
                            {
                                GpuName = hw.Name;
                            }

                            foreach (var sensor in hw.Sensors)
                            {
                                if (!sensor.Value.HasValue) continue;
                                float val = sensor.Value.Value;
                                if (!float.IsFinite(val)) continue;

                                switch (sensor.SensorType)
                                {
                                    case SensorType.Clock when sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                                        gpuClock = Math.Max(0, val);
                                        break;
                                    case SensorType.Clock when sensor.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase):
                                        gpuMemClock = Math.Max(0, val);
                                        break;
                                    case SensorType.Power:
                                        bool isPreferredGpuPower =
                                            sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("PPT", StringComparison.OrdinalIgnoreCase) ||
                                            sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase);
                                        if (val >= 0 && val < 1500 && (isPreferredGpuPower || !gpuHasPower))
                                        {
                                            if (isPreferredGpuPower || !gpuHasPreferredPower)
                                            {
                                                gpuPower = val;
                                                gpuHasPower = true;
                                                if (isPreferredGpuPower) gpuHasPreferredPower = true;
                                            }
                                        }
                                        break;
                                    case SensorType.Load when sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                                        gpuUsage = Math.Clamp(val, 0, 100);
                                        break;
                                    case SensorType.Temperature when sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase):
                                        if (val is > 0 and < 130)
                                        {
                                            gpuTemp = val;
                                            gpuHasTemp = true;
                                        }
                                        break;
                                    case SensorType.Control when sensor.Name.Contains("Fan", StringComparison.OrdinalIgnoreCase):
                                        gpuFanPct = Math.Clamp((int)Math.Round(val), 0, 100);
                                        gpuHasFan = true;
                                        break;
                                    case SensorType.Fan:
                                        gpuFanRpm = Math.Max(0, (int)Math.Round(val));
                                        break;
                                    case SensorType.SmallData when sensor.Name.Contains("Memory Used", StringComparison.OrdinalIgnoreCase) &&
                                                                   !sensor.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase):
                                        vramUsedMb = Math.Max(0, val);
                                        break;
                                    case SensorType.SmallData when sensor.Name.Contains("Memory Total", StringComparison.OrdinalIgnoreCase) &&
                                                                   !sensor.Name.Contains("Shared", StringComparison.OrdinalIgnoreCase):
                                        vramTotalMb = Math.Max(0, val);
                                        break;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Never crash telemetry loop on transient sensor errors
                }
            }

            // NVML fast-path overlay for NVIDIA GPUs (works accurately even without admin!)
            if (opts.PollGpu && _nvml.IsInitialized)
            {
                var nv = _nvml.ReadSnapshot();
                if (nv != null)
                {
                    GpuName = nv.Name;
                    gpuVendor = GpuVendor.Nvidia;
                    gpuClock = nv.ClockGraphicsMhz;
                    gpuMemClock = nv.ClockMemoryMhz;
                    gpuUsage = nv.UtilizationGpuPercent;
                    if (nv.HasPower)
                    {
                        gpuPower = nv.PowerMilliwatts / 1000.0;
                        gpuHasPower = true;
                    }
                    if (nv.HasTemp)
                    {
                        gpuTemp = nv.TempCelsius;
                        gpuHasTemp = true;
                    }
                    if (nv.HasFan)
                    {
                        gpuFanPct = (int)nv.FanPercent;
                        gpuHasFan = true;
                    }
                    if (nv.MemoryTotalBytes > 0)
                    {
                        vramUsedMb = nv.MemoryUsedBytes / (1024.0 * 1024.0);
                        vramTotalMb = nv.MemoryTotalBytes / (1024.0 * 1024.0);
                    }
                }

                int? rpm = _nvapi.ReadFanRpm();
                if (rpm.HasValue && rpm.Value >= 0)
                {
                    gpuFanRpm = rpm.Value;
                }

                int? mv = _nvapi.ReadGpuVoltageMv();
                if (mv.HasValue && mv.Value > 0)
                {
                    gpuVoltageMv = mv.Value;
                    gpuHasVoltage = true;
                }
            }

            // Lazy fallback CPU usage & clock frequency via Windows PerformanceCounter (avoids ~10 MB PDH overhead when LHM works)
            if (opts.PollCpu && (cpuUsage <= 0.01 || cpuClock <= 1.0) && !_perfCountersInitialized)
            {
                EnsurePerfCountersUnlocked();
            }

            if (opts.PollCpu && cpuUsage <= 0.01 && _cpuUsageCounter != null)
            {
                try
                {
                    cpuUsage = Math.Clamp(_cpuUsageCounter.NextValue(), 0, 100);
                }
                catch { }
            }

            if (opts.PollCpu && cpuClock <= 1.0 && _cpuBaseFreqCounter != null && _cpuPerfPctCounter != null)
            {
                try
                {
                    float baseMhz = _cpuBaseFreqCounter.NextValue();
                    float perfPct = _cpuPerfPctCounter.NextValue();
                    if (baseMhz > 100 && perfPct > 1)
                    {
                        cpuClock = baseMhz * (perfPct / 100.0);
                    }
                }
                catch { }
            }

            // Fast Win32 system RAM + per-process working set (sub-0.1 ms, works with zero LHM overhead)
            if (opts.PollSystemRam)
            {
                var sysRam = ProcessMemoryReader.ReadSystemRam();
                ramUsedGb = sysRam.UsedGb;
                ramTotalGb = sysRam.TotalGb;
            }

            double procRamMb = opts.PollProcessRam && foregroundPid > 0
                ? ProcessMemoryReader.ReadProcessWorkingSetMb(foregroundPid)
                : 0;

            var cpu = new CpuMetrics(CpuName, cpuClock, cpuPower, cpuUsage, cpuTemp, cpuHasPower, cpuHasTemp);
            var gpu = new GpuMetrics(
                GpuName,
                gpuVendor,
                gpuClock,
                gpuMemClock,
                gpuPower,
                gpuUsage,
                gpuTemp,
                gpuFanPct,
                gpuFanRpm,
                vramUsedMb,
                vramTotalMb,
                gpuHasPower,
                gpuHasTemp,
                gpuHasFan,
                gpuVoltageMv,
                gpuHasVoltage);
            var ram = new RamMetrics(ramUsedGb, ramTotalGb, procRamMb, foregroundProcessName ?? string.Empty);

            return (cpu, gpu, ram);
        }
    }

    public StorageMetrics SampleStorage(TimeSpan? minInterval = null)
    {
        lock (_storageLock)
        {
            if (_disposed)
            {
                return StorageMetrics.Empty;
            }

            TimeSpan interval = minInterval ?? TimeSpan.FromSeconds(5);
            if (_lastStorageSampleUtc != DateTime.MinValue && (DateTime.UtcNow - _lastStorageSampleUtc) < interval)
            {
                return _cachedStorage;
            }

            var smart = NOXtuner.Core.Services.Diagnostics.HardwareHealthService.ReadStorageSmart();
            var hottest = smart
                .Where(d => d.TempCelsius.HasValue)
                .OrderByDescending(d => d.TempCelsius!.Value)
                .FirstOrDefault();

            _cachedStorage = hottest is not null && hottest.TempCelsius.HasValue
                ? new StorageMetrics(hottest.DriveName, hottest.TempCelsius.Value, true)
                : StorageMetrics.Empty;
            _lastStorageSampleUtc = DateTime.UtcNow;
            return _cachedStorage;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            _cpuUsageCounter?.Dispose();
            _cpuUsageCounter = null;
            _cpuBaseFreqCounter?.Dispose();
            _cpuBaseFreqCounter = null;
            _cpuPerfPctCounter?.Dispose();
            _cpuPerfPctCounter = null;

            _nvapi.Dispose();
            if (_ownsNvml)
            {
                _nvml.Dispose();
            }

            if (_computerOpen)
            {
                try
                {
                    _computer.Close();
                }
                catch { }
                _computerOpen = false;
            }
        }
    }
}
