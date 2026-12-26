using System.IO;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services;
using NOXtuner.Core.Services.Diagnostics;
using NOXtuner.Core.Services.FrameTiming;
using NOXtuner.Core.Services.Hardware;
using NOXtuner.Core.Services.PcCare;
using NOXtuner.Core.Services.Profiles;
using NOXtuner.Core.Services.SystemControl;
using NOXtuner.Core.Services.Tuning;
using Xunit;
using Xunit.Abstractions;

namespace NOXtuner.Tests;

public class FrameTimeAnalyzerTests
{
    [Fact]
    public void ComputesSteady60FpsMetricsAccurately()
    {
        var analyzer = new FrameTimeAnalyzer(120);
        analyzer.SetTargetProcess(1234, "Game");

        double t = 0;
        for (int i = 0; i < 100; i++)
        {
            analyzer.RecordTimestampMs(t);
            t += 16.6667;
        }

        var metrics = analyzer.ComputeMetrics(t, etwActive: true, "OK", graphSamples: 40);

        Assert.InRange(metrics.Fps, 59.0, 61.0);
        Assert.InRange(metrics.OnePercentLowFps, 59.0, 61.0);
        Assert.InRange(metrics.FrameTimeMs, 16.5, 16.9);
        Assert.Equal(40, metrics.RecentFrameTimesMs.Length);
        Assert.Equal("Game", metrics.TargetProcessName);
    }

    [Fact]
    public void ComputesOnePercentLowOnSpike()
    {
        var analyzer = new FrameTimeAnalyzer(200);
        double t = 0;
        for (int i = 0; i < 98; i++)
        {
            analyzer.RecordFrameTimeMs(10.0, t);
            t += 10.0;
        }
        // Inject 2 slow frames (50 ms => 20 FPS)
        analyzer.RecordFrameTimeMs(50.0, t);
        t += 50.0;
        analyzer.RecordFrameTimeMs(50.0, t);

        var metrics = analyzer.ComputeMetrics(t + 10, etwActive: true, "OK");
        Assert.True(metrics.Fps > 85);
        Assert.InRange(metrics.OnePercentLowFps, 19.0, 21.0);
    }

    [Fact]
    public void ReturnsEmptyWhenStale()
    {
        var analyzer = new FrameTimeAnalyzer(60);
        analyzer.RecordFrameTimeMs(16.6, 100);
        var metrics = analyzer.ComputeMetrics(5000, etwActive: true, "Idle", maxStalenessMs: 1000);
        Assert.Equal(0, metrics.Fps);
        Assert.Empty(metrics.RecentFrameTimesMs);
    }
}

public class OsdFormatterTests
{
    private static TelemetrySnapshot SampleSnapshot() => new(
        DateTime.UtcNow,
        new FrameMetrics(144, 102, 88, 6.94, "Game", 42, true, "OK", [6.9, 7.0]),
        new CpuMetrics("Intel Core i7", 4200, 62.5, 48, 67, true, true),
        new GpuMetrics("NVIDIA GeForce GTX 1060", GpuVendor.Nvidia, 1911, 4004, 118.4, 96, 72, 62, 1650, 4120, 6144, true, true, true),
        new RamMetrics(12.4, 32.0, 4180, "Game"));

    [Fact]
    public void DefaultLayoutFormatsCompactCpuGpuTwoLinesRamAndOther()
    {
        var config = new OsdConfig();
        var lines = OsdFormatter.Format(SampleSnapshot(), config);

        Assert.Equal("144 FPS | 1% 102 | 6.9 ms", lines.FrameLine);
        Assert.Equal("CPU |  48% | 4200 MHz | 67°C |  62.5 W", lines.CpuLine1);
        Assert.Null(lines.CpuLine2);
        Assert.Equal("GPU |  96% | 1911 MHz | 72°C | 118.4 W", lines.GpuLine1);
        Assert.Equal("      VRAM 4120/6144 MB (67%) | 4004 MHz", lines.GpuLine2);
        Assert.Equal("RAM |  39% | 12.4/32.0 GB", lines.RamLine);
        Assert.Equal("PROC| 4180 MB | Game", lines.ProcessLine);
        Assert.Equal("FAN |  62% | 1650 RPM", lines.FanLine);
        Assert.Null(lines.ClockLine);
        Assert.True(lines.ShowGraph);
    }

    [Fact]
    public void SupportsSplitCpuTwoLinesAndLightModeAndPresets()
    {
        var config = new OsdConfig { SplitCpuTwoLines = true };
        var split = OsdFormatter.Format(SampleSnapshot(), config);
        Assert.Equal("CPU |  48% | 4200 MHz", split.CpuLine1);
        Assert.Equal("      67°C |  62.5 W", split.CpuLine2);

        config.ApplyPerformanceMode(OsdPerformanceMode.Light);
        Assert.Equal(1000, config.RefreshIntervalMs);
        Assert.False(config.EnableTextShadow);
        Assert.False(config.ShowFrameTimeGraph);
        Assert.False(config.ShowBorder);

        config.ApplyPresetMinimal();
        config.ShowCpuLine = true;
        config.SplitCpuTwoLines = false;
        config.ShowCpuUsage = false;
        config.ShowCpuPower = false;
        config.ShowMemoryLine = true;
        config.ShowRam = true;
        config.ShowRamPercent = false;

        var minimal = OsdFormatter.Format(SampleSnapshot(), config);
        Assert.Equal("144 FPS", minimal.FrameLine);
        Assert.Equal("CPU | 4200 MHz | 67°C", minimal.CpuLine1);
        Assert.Null(minimal.CpuLine2);
        Assert.Null(minimal.GpuLine1);
        Assert.Null(minimal.GpuLine2);
        Assert.Equal("RAM | 12.4/32.0 GB", minimal.RamLine);
        Assert.Null(minimal.ProcessLine);
        Assert.Null(minimal.FanLine);
        Assert.False(minimal.ShowGraph);
    }

    [Fact]
    public void CustomLineBuilderHonorsMaxLinesMaxItemsPerLineAndSeparator()
    {
        var config = new OsdConfig
        {
            ItemSeparator = " • ",
            MaxItemsPerLine = 2,
            MaxLines = 3,
            EnableDynamicTempColors = false,
            CustomLines =
            [
                new("CPU", "#38BDF8", [OsdMetricId.CpuUsage, OsdMetricId.CpuClock, OsdMetricId.CpuTemp, OsdMetricId.CpuPower]),
                new("GPU", "#34D399", [OsdMetricId.GpuUsage, OsdMetricId.GpuClock])
            ]
        };

        var rows = OsdFormatter.FormatRenderedRows(SampleSnapshot(), config);

        // CPU wraps into 2 rows (2 items each), GPU takes row 3 (capped at MaxLines=3)
        Assert.Equal(3, rows.Count);
        Assert.Equal("CPU  •  48% • 4200 MHz", rows[0].Text);
        Assert.StartsWith("       ", rows[1].Text);
        Assert.Contains("67°C •  62.5 W", rows[1].Text);
        Assert.Equal("GPU  •  96% • 1911 MHz", rows[2].Text);
        Assert.Equal("#38BDF8", rows[0].ColorHex);
        Assert.Equal("#34D399", rows[2].ColorHex);
    }

    [Fact]
    public void CustomLinesRoundTripThroughConfigStore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXtuner_Lines_{Guid.NewGuid():N}");
        try
        {
            var mgr = new ProfileManager(new ConfigStore(tempDir));
            var profile = mgr.ActiveProfile.Clone();
            profile.Osd.MaxLines = 4;
            profile.Osd.MaxItemsPerLine = 2;
            profile.Osd.ItemSeparator = " / ";
            profile.Osd.CustomLines = [new("TOP", "#FF6B2B", [OsdMetricId.Fps, OsdMetricId.GpuTemp])];
            mgr.CreateOrUpdate(profile);

            var reloaded = new ProfileManager(new ConfigStore(tempDir));
            Assert.Equal(4, reloaded.ActiveProfile.Osd.MaxLines);
            Assert.Equal(2, reloaded.ActiveProfile.Osd.MaxItemsPerLine);
            Assert.Equal(" / ", reloaded.ActiveProfile.Osd.ItemSeparator);
            Assert.Single(reloaded.ActiveProfile.Osd.CustomLines);
            Assert.Equal("TOP", reloaded.ActiveProfile.Osd.CustomLines[0].Label);
            Assert.Equal([OsdMetricId.Fps, OsdMetricId.GpuTemp], reloaded.ActiveProfile.Osd.CustomLines[0].Items);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SupportsHorizontalBarModeAndDynamicThermalColors()
    {
        Assert.Equal("#34D399", OsdFormatter.GetThermalColorHex(62, "#FFFFFF"));
        Assert.Equal("#FBBF24", OsdFormatter.GetThermalColorHex(75, "#FFFFFF"));
        Assert.Equal("#F87171", OsdFormatter.GetThermalColorHex(85, "#FFFFFF"));

        var cfg = new OsdConfig
        {
            LayoutMode = OsdLayoutMode.HorizontalBar,
            EnableDynamicTempColors = true,
            CustomLines =
            [
                new("", "#FF6B2B", [OsdMetricId.Fps]),
                new("GPU", "#FFFFFF", [OsdMetricId.GpuTemp])
            ]
        };

        var rows = OsdFormatter.FormatRenderedRows(SampleSnapshot(), cfg);
        Assert.Single(rows);
        Assert.Contains("144 FPS", rows[0].Text);
        Assert.Contains("72°C", rows[0].Text);
        Assert.Contains("•", rows[0].Text);

        cfg.LayoutMode = OsdLayoutMode.Vertical;
        var vRows = OsdFormatter.FormatRenderedRows(SampleSnapshot(), cfg);
        Assert.Equal(2, vRows.Count);
        Assert.Equal("#FBBF24", vRows[1].ColorHex); // 72°C -> Amber
    }
}

public class FanCurveControllerTests
{
    [Fact]
    public void InterpolatesAndClampsLinearCurve()
    {
        var points = new List<FanCurvePoint>
        {
            new(30, 30),
            new(50, 50),
            new(80, 100)
        };

        Assert.Equal(30, FanCurveController.EvaluateCurvePercent(20, points));
        Assert.Equal(40, FanCurveController.EvaluateCurvePercent(40, points));
        Assert.Equal(75, FanCurveController.EvaluateCurvePercent(65, points));
        Assert.Equal(100, FanCurveController.EvaluateCurvePercent(95, points));
    }

    [Fact]
    public void HysteresisPreventsPrematureRampDown()
    {
        var cfg = new GpuTuningConfig
        {
            FanHysteresisCelsius = 5,
            FanCurvePoints =
            [
                new(40, 40),
                new(60, 80)
            ]
        };

        // At 58°C (raw target 76%), currently 76% applied at 58°C -> dropping 2°C stays at 76%
        int hold = FanCurveController.EvaluateTargetFanPercent(56, currentFanPercent: 76, lastTempCelsius: 58, cfg);
        Assert.Equal(76, hold);

        // Dropping 6°C (> hysteresis 5°C) ramps down to raw curve value at 52°C (64%)
        int drop = FanCurveController.EvaluateTargetFanPercent(52, currentFanPercent: 76, lastTempCelsius: 58, cfg);
        Assert.Equal(64, drop);

        // Rising temperature ramps UP immediately
        int rise = FanCurveController.EvaluateTargetFanPercent(60, currentFanPercent: 64, lastTempCelsius: 52, cfg);
        Assert.Equal(80, rise);
    }
}

public class ConfigAndProfileTests
{
    [Fact]
    public void SavesLoadsAndMatchesProfiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXtuner_Test_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var manager = new ProfileManager(store);

            var gaming = new AppProfile
            {
                Name = "Cyberpunk",
                AutoAttachProcessName = "Cyberpunk2077.exe",
                Osd = new OsdConfig { FontSize = 16, ShowRam = true },
                Tuning = new GpuTuningConfig { PowerLimitPercent = 110, CoreClockOffsetMhz = 75 }
            };

            manager.CreateOrUpdate(gaming);

            // Reload from disk
            var reloaded = new ProfileManager(new ConfigStore(tempDir));
            Assert.Equal("Cyberpunk", reloaded.ActiveProfile.Name);
            Assert.Equal(16, reloaded.ActiveProfile.Osd.FontSize);
            Assert.True(reloaded.ActiveProfile.Osd.ShowRam);
            Assert.Equal(110, reloaded.ActiveProfile.Tuning.PowerLimitPercent);

            var matched = reloaded.MatchProcess("cyberpunk2077");
            Assert.NotNull(matched);
            Assert.Equal("Cyberpunk", matched!.Name);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BenchmarkLoggerWritesCsvAndSummary()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXtuner_Bench_{Guid.NewGuid():N}");
        try
        {
            using var logger = new BenchmarkLogger(tempDir);
            string path = logger.Start("unit");

            logger.Record(new TelemetrySnapshot(
                DateTime.UtcNow,
                new FrameMetrics(100, 80, 70, 10, "Game", 1, true, "OK", []),
                new CpuMetrics("CPU", 4000, 50, 40, 60, true, true),
                new GpuMetrics("GPU", GpuVendor.Nvidia, 1800, 4000, 100, 90, 70, 60, 1500, 3000, 6144, true, true, true),
                new RamMetrics(10, 16)));

            logger.Record(new TelemetrySnapshot(
                DateTime.UtcNow,
                new FrameMetrics(120, 90, 80, 8.33, "Game", 1, true, "OK", []),
                new CpuMetrics("CPU", 4100, 55, 45, 64, true, true),
                new GpuMetrics("GPU", GpuVendor.Nvidia, 1850, 4000, 110, 95, 74, 65, 1600, 3200, 6144, true, true, true),
                new RamMetrics(10.5, 16)));

            var summary = logger.Stop();
            Assert.NotNull(summary);
            Assert.True(File.Exists(path));
            Assert.Equal(2, summary!.SampleCount);
            Assert.Equal(110, summary.AverageFps);
            Assert.Equal(80, summary.MinOnePercentLowFps);
            Assert.Equal(74, summary.MaxGpuTempC);
            Assert.Equal(105, summary.AverageGpuPowerW);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

public class SafetyClampingAndHardwareSmokeTests
{
    private readonly ITestOutputHelper _output;

    public SafetyClampingAndHardwareSmokeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void ClampsTuningValuesToSafeBounds()
    {
        var caps = new GpuCapabilities(
            "Test GPU", GpuVendor.Nvidia, true, true, true, true, true, true, true,
            50, 116, 60, 92, -200, 200, -500, 600, "OK");

        Assert.Equal(50, NvidiaGpuTuningProvider.ClampPowerPercent(10, caps));
        Assert.Equal(116, NvidiaGpuTuningProvider.ClampPowerPercent(250, caps));
        Assert.Equal(60, NvidiaGpuTuningProvider.ClampTempCelsius(30, caps));
        Assert.Equal(92, NvidiaGpuTuningProvider.ClampTempCelsius(120, caps));
        Assert.Equal(-200, NvidiaGpuTuningProvider.ClampCoreOffsetMhz(-999, caps));
        Assert.Equal(200, NvidiaGpuTuningProvider.ClampCoreOffsetMhz(999, caps));
        Assert.Equal(-500, NvidiaGpuTuningProvider.ClampMemoryOffsetMhz(-1500, caps));
        Assert.Equal(600, NvidiaGpuTuningProvider.ClampMemoryOffsetMhz(2000, caps));
        // Strict undervolt-only: overvolt requests (> 975 mV) MUST clamp down
        Assert.Equal(650, NvidiaGpuTuningProvider.ClampUndervoltMv(300));
        Assert.Equal(975, NvidiaGpuTuningProvider.ClampUndervoltMv(1200));
    }

    [Fact]
    public void FanCurveEnforcesEmergencyOverrideAndSafeFloor()
    {
        var cfg = new GpuTuningConfig
        {
            FanHysteresisCelsius = 5,
            FanCurvePoints = [new(30, 0), new(80, 70)]
        };

        // Never drops below 30% safe floor
        Assert.Equal(30, FanCurveController.EvaluateTargetFanPercent(30, currentFanPercent: -1, lastTempCelsius: double.NaN, cfg));
        // Hard emergency override >= 88°C -> 100%
        Assert.Equal(100, FanCurveController.EvaluateTargetFanPercent(88, currentFanPercent: 40, lastTempCelsius: 70, cfg));
    }

    [Fact]
    public void RazerHidReportChecksumAndRpmMappingAreValid()
    {
        var rpt = RazerBladeHidFanController.BuildRazerReport(0x0D, 0x81, 0x03, [0x01, 0x01, 0x00]);
        Assert.Equal(RazerBladeHidFanController.ReportLength, rpt.Length);
        Assert.Equal(0x00, rpt[0]);
        Assert.Equal(0x1F, rpt[2]);
        Assert.Equal(0x0D, rpt[7]);
        Assert.Equal(0x81, rpt[8]);
        Assert.Equal(RazerBladeHidFanController.ComputeChecksum(rpt), rpt[89]);

        Assert.Equal(RazerBladeHidFanController.SafeMinRpm, RazerBladeHidFanController.PercentToSafeRpm(0));
        Assert.Equal(RazerBladeHidFanController.SafeMaxRpm, RazerBladeHidFanController.PercentToSafeRpm(100));
    }

    [Fact]
    public void ReadOnlyNvmlDetectionSmokeTest()
    {
        // Strictly read-only — never writes power/clocks/fan speed
        using var nvml = new NvmlNative();
        bool ok = nvml.TryInitialize();
        if (!ok)
        {
            _output.WriteLine($"NVML unavailable: {nvml.LastError}");
            return;
        }

        Assert.False(string.IsNullOrWhiteSpace(nvml.DeviceName));
        var snap = nvml.ReadSnapshot();
        Assert.NotNull(snap);
        Assert.True(snap!.MemoryTotalBytes > 0);
        Assert.InRange(snap.TempCelsius, 0u, 130u);

        _output.WriteLine($"NVML GPU: {snap.Name}");
        _output.WriteLine($"  Core: {snap.ClockGraphicsMhz} MHz | Mem: {snap.ClockMemoryMhz} MHz");
        _output.WriteLine($"  Power: {snap.PowerMilliwatts / 1000.0:F1} W / Limit {snap.PowerLimitMilliwatts / 1000.0:F1} W (Def {nvml.DefaultPowerLimitMw / 1000.0:F1} W, Range {nvml.MinPowerLimitMw / 1000.0:F1}-{nvml.MaxPowerLimitMw / 1000.0:F1} W)");
        _output.WriteLine($"  Usage: {snap.UtilizationGpuPercent}% | Temp: {snap.TempCelsius} C | Fan: {snap.FanPercent}%");
        _output.WriteLine($"  VRAM: {snap.MemoryUsedBytes / (1024 * 1024)} / {snap.MemoryTotalBytes / (1024 * 1024)} MB");
    }

    [Fact]
    public void ReadOnlyNvApiAndProviderProbeTest()
    {
        // Strictly read-only probe against host driver
        using var provider = new NvidiaGpuTuningProvider();
        var caps = provider.Capabilities;
        _output.WriteLine($"Provider: {caps.StatusMessage}");
        _output.WriteLine($"  PowerLimit={caps.SupportsPowerLimit} ({caps.MinPowerLimitPercent}-{caps.MaxPowerLimitPercent}%)");
        _output.WriteLine($"  TempLimit={caps.SupportsTempLimit} ({caps.MinTempLimitCelsius}-{caps.MaxTempLimitCelsius} C)");
        _output.WriteLine($"  ClockOffsets={caps.SupportsClockOffsets} (Core {caps.MinCoreOffsetMhz}..{caps.MaxCoreOffsetMhz}, Mem {caps.MinMemoryOffsetMhz}..{caps.MaxMemoryOffsetMhz})");
        _output.WriteLine($"  FanControl={caps.SupportsFanControl}");

        var state = provider.ReadCurrentState();
        if (state != null)
        {
            _output.WriteLine($"  State: Power={state.PowerLimitPercent}%, Temp={state.TempLimitCelsius} C, CoreOff={state.CoreClockOffsetMhz} MHz, MemOff={state.MemoryClockOffsetMhz} MHz, ManualFan={state.IsManualFan}, Fan={state.FanPercent}%");
        }

        using var nvapi = new NvApiNative();
        if (nvapi.TryInitialize())
        {
            _output.WriteLine($"  NVAPI Fan RPM: {nvapi.ReadFanRpm()?.ToString() ?? "N/A"}");
            var therm = nvapi.ReadThermalLimitCelsius();
            _output.WriteLine($"  NVAPI Thermal: {(therm.HasValue ? $"{therm.Value.CurrentTempC} C (range {therm.Value.MinTempC}-{therm.Value.MaxTempC}, def {therm.Value.DefaultTempC})" : "null")}");
            var cooler = nvapi.ReadCoolerStatus();
            _output.WriteLine($"  NVAPI Cooler: {(cooler.HasValue ? $"level={cooler.Value.CurrentLevel}% manual={cooler.Value.IsManual} range={cooler.Value.MinLevel}-{cooler.Value.MaxLevel}%" : $"null (status={nvapi.LastCoolerStatus})")} ");
            var clk = nvapi.ReadClockOffsetsMhz();
            _output.WriteLine($"  NVAPI PStates20: {(clk.HasValue ? $"core={clk.Value.CoreOffsetMhz} MHz mem={clk.Value.MemoryOffsetMhz} MHz" : $"null (status={nvapi.LastPstates20Status})")}");
            var mv = nvapi.ReadGpuVoltageMv();
            _output.WriteLine($"  NVAPI Voltage: {(mv.HasValue ? $"{mv.Value} mV" : $"null (status={nvapi.LastVoltageStatus})")}");
            var bl = nvapi.ReadClockBoostLockMhz();
            _output.WriteLine($"  NVAPI ClockBoostLock: {(bl.HasValue ? $"{bl.Value} mV (0=unlocked)" : $"null (status={nvapi.LastBoostLockStatus})")}");
        }
        else
        {
            _output.WriteLine($"  NVAPI init failed: {nvapi.LastError}");
        }

        using var razer = new RazerBladeHidFanController();
        _output.WriteLine($"  Razer HID: Supported={razer.IsSupported} | {razer.StatusMessage}");
        if (razer.IsSupported)
        {
            _output.WriteLine($"  Razer HID Fan1 RPM (read-only): {razer.ReadFanRpm(0x01)?.ToString() ?? "N/A"}");
            _output.WriteLine($"  Razer HID Fan2 RPM (read-only): {razer.ReadFanRpm(0x02)?.ToString() ?? "N/A"}");
        }

        using var hw = new HardwareTelemetryService();
        var (cpu, gpu, ram) = hw.Sample();
        _output.WriteLine($"LHM+NVML Sample:");
        _output.WriteLine($"  CPU ({cpu.Name}): {cpu.ClockMhz:F0} MHz | {cpu.PowerWatts:F1} W (has={cpu.HasPowerSensor}) | {cpu.UsagePercent:F0}% | {cpu.TempCelsius:F0} C (has={cpu.HasTempSensor})");
        _output.WriteLine($"  GPU ({gpu.Name}): {gpu.ClockMhz:F0} MHz | {gpu.PowerWatts:F1} W (has={gpu.HasPowerSensor}) | {gpu.UsagePercent:F0}% | {gpu.TempCelsius:F0} C (has={gpu.HasTempSensor}) | Fan {gpu.FanPercent}% ({gpu.FanRpm} RPM)");
        _output.WriteLine($"  RAM: {ram.UsedGb:F1} / {ram.TotalGb:F1} GB");
    }

    [Fact]
    public void ProcessMemoryReaderReturnsValidSystemAndProcessRam()
    {
        var sys = ProcessMemoryReader.ReadSystemRam();
        Assert.True(sys.TotalGb > 1.0);
        Assert.InRange(sys.UsedGb, 0.1, sys.TotalGb);

        double selfMb = ProcessMemoryReader.ReadProcessWorkingSetMb(Environment.ProcessId);
        Assert.True(selfMb > 5.0);
        _output.WriteLine($"System RAM: {sys.UsedGb:F1}/{sys.TotalGb:F1} GB | Test Host WorkingSet: {selfMb:F1} MB");
    }

    [Fact]
    public void HardwareTelemetryHonorsLightPollOptions()
    {
        using var hw = new HardwareTelemetryService(deferHeavyInit: true);
        var (cpu, gpu, ram) = hw.Sample(Environment.ProcessId, "self", new TelemetryPollOptions(
            PollCpu: false,
            PollGpu: false,
            PollSystemRam: false,
            PollProcessRam: false));

        Assert.Equal(0, cpu.UsagePercent);
        Assert.Equal(0, gpu.ClockMhz);
        Assert.Equal(0, ram.TotalGb);
        Assert.Equal(0, ram.ProcessRamMb);
    }

    [Fact]
    public void AppManifestRequiresAdministrator()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NOXtuner.sln")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        string manifestPath = Path.Combine(dir!.FullName, "src", "NOXtuner.App", "app.manifest");
        Assert.True(File.Exists(manifestPath), $"Manifest not found at {manifestPath}");
        string content = File.ReadAllText(manifestPath);
        Assert.Contains("level=\"requireAdministrator\"", content);
    }
}

public class SingleInstanceGuardTests
{
    [Fact]
    public void DetectsExistingInstanceSignalsActivationAndReleasesOnDispose()
    {
        string id = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\NOXtuner_Test_Mutex_{id}";
        string eventName = $@"Local\NOXtuner_Test_Event_{id}";

        using var activated = new ManualResetEventSlim(false);

        using (var first = new SingleInstanceGuard(mutexName, eventName))
        {
            Assert.True(first.IsPrimaryInstance);
            first.ActivationRequested += () => activated.Set();

            // Run secondary guard on a dedicated OS thread because Windows Mutex is re-entrant on the owning thread
            bool secondIsPrimary = true;
            bool signaled = false;
            var worker = new Thread(() =>
            {
                using var second = new SingleInstanceGuard(mutexName, eventName);
                secondIsPrimary = second.IsPrimaryInstance;
                signaled = !second.IsPrimaryInstance && second.SignalExistingInstance();
            });
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(2)));

            Assert.False(secondIsPrimary);
            Assert.True(signaled);
            Assert.True(activated.Wait(TimeSpan.FromSeconds(2)));
        }

        // After first is disposed, a new instance can acquire primary ownership
        using var third = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(third.IsPrimaryInstance);
    }
}

public class SystemControlTests
{
    private readonly ITestOutputHelper _output;

    public SystemControlTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void ListsWindowsPowerPlansAndIdentifiesActive()
    {
        var plans = PowerPlanService.ListPowerPlans();
        Assert.NotEmpty(plans);
        Assert.Contains(plans, p => p.IsActive);
        _output.WriteLine($"Power plans ({plans.Count}): " + string.Join(", ", plans.Select(p => p.IsActive ? $"[{p.Name}*]" : p.Name)));
    }

    [Fact]
    public void ReadsDisplayBrightnessSafelyWithoutModifying()
    {
        var displays = ScreenBrightnessService.GetDisplays();
        Assert.NotNull(displays);
        foreach (var d in displays)
        {
            Assert.InRange(d.CurrentPercent, 0, 100);
            _output.WriteLine($"Display: {d.Name} ({d.Transport}) = {d.CurrentPercent}%");
        }
    }

    [Fact]
    public void TrimSelfWorkingSetDoesNotThrow()
    {
        var ex = Record.Exception(() => MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true));
        Assert.Null(ex);
    }

    [Fact]
    public void ProfilePersistsSystemControlConfig()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXtuner_SysTest_{Guid.NewGuid():N}");
        try
        {
            var mgr = new ProfileManager(new ConfigStore(tempDir));
            mgr.CreateOrUpdate(new AppProfile
            {
                Name = "NightMode",
                System = new SystemControlConfig
                {
                    ApplyBrightnessOnSwitch = true,
                    TargetBrightnessPercent = 30,
                    ApplyPowerPlanOnSwitch = true,
                    TargetPowerPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e"
                }
            });

            var reloaded = new ProfileManager(new ConfigStore(tempDir));
            Assert.True(reloaded.ActiveProfile.System.ApplyBrightnessOnSwitch);
            Assert.Equal(30, reloaded.ActiveProfile.System.TargetBrightnessPercent);
            Assert.True(reloaded.ActiveProfile.System.ApplyPowerPlanOnSwitch);
            Assert.Equal("381b4222-f694-41f0-9685-ff5bb260df2e", reloaded.ActiveProfile.System.TargetPowerPlanGuid);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CpuPerformanceClamps30To100AndReadsHostState()
    {
        Assert.Equal(30, CpuPerformanceService.ClampMaxPercent(5));
        Assert.Equal(30, CpuPerformanceService.ClampMaxPercent(30));
        Assert.Equal(85, CpuPerformanceService.ClampMaxPercent(85));
        Assert.Equal(100, CpuPerformanceService.ClampMaxPercent(150));

        // Verify PROCFREQMAX MHz ceiling calculation
        Assert.Equal(0, CpuPerformanceService.CalculateMaxFreqMhz(2801, 100));
        Assert.Equal(840, CpuPerformanceService.CalculateMaxFreqMhz(2801, 30));
        Assert.Equal(2241, CpuPerformanceService.CalculateMaxFreqMhz(2801, 80));
        Assert.Equal(CpuPerformanceService.SafeMinFreqMhz, CpuPerformanceService.CalculateMaxFreqMhz(1500, 30));

        var state = CpuPerformanceService.ReadCurrentState();
        Assert.InRange(state.MaxPercentAc, 30, 100);
        Assert.InRange(state.MaxPercentDc, 30, 100);
        Assert.True(state.BaseClockMhz >= 800);
        _output.WriteLine($"CPU Power State: AC Max={state.MaxPercentAc}%, DC Max={state.MaxPercentDc}%, Base={state.BaseClockMhz} MHz, MaxFreqCap={state.MaxFreqLimitMhz} MHz, Boost={state.BoostModeAc}");
    }

    [Fact]
    public void DefaultComputerModesContainAll9SafePresets()
    {
        var modes = ComputerModePreset.CreateDefaultModes();
        Assert.Equal(9, modes.Count);
        Assert.Equal(9, modes.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(modes, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Name));
            Assert.InRange(m.CpuMaxPercent, 30, 100);
            Assert.InRange(m.BrightnessPercent, 0, 100);
        });
    }

    [Fact]
    public void PcCareAndDiagnosticsReturnValidReadOnlyData()
    {
        var targets = PcCleanerService.ScanTargets();
        Assert.Equal(8, targets.Count);
        Assert.False(targets.Single(t => t.Id == "prefetch").DefaultChecked);

        var topProcs = RamCareService.GetTopProcesses(5);
        Assert.NotEmpty(topProcs);
        Assert.True(topProcs[0].WorkingSetMb > 0);

        var disks = HardwareHealthService.ReadDiskHealth();
        Assert.NotEmpty(disks);
        var bat = HardwareHealthService.ReadBatteryHealth();
        _output.WriteLine($"Battery: Has={bat.HasBattery}, Health={bat.HealthPercent:F0}%, Wear={bat.WearPercent:F0}% | Disks={disks.Count}");

        var tweaks = DebloatAndStartupService.GetSafeTweaks();
        Assert.Equal(5, tweaks.Count);
    }

    [Fact]
    public void ThermalGuardTriggersOnlyAfterSustainedDuration()
    {
        var guard = new ThermalGuardService();
        var cfg = new ThermalGuardConfig { Enabled = true, ThresholdCelsius = 88, DurationSeconds = 10, AutoThrottleCpu = true };
        var t0 = DateTime.UtcNow;

        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 70, cfg, t0));
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 70, cfg, t0.AddSeconds(5)));
        Assert.Equal(ThermalGuardAction.ThrottleCpu, guard.Evaluate(90, 70, cfg, t0.AddSeconds(11)));
        // Cooldown prevents repeated triggers
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(92, 70, cfg, t0.AddSeconds(25)));
    }

    [Fact]
    public void ConfigStoreExportsAndImportsFullBundle()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"NOXtuner_Bundle_{Guid.NewGuid():N}");
        string exportPath = Path.Combine(dir, "bundle.json");
        try
        {
            var store = new ConfigStore(dir);
            var settings = new NOXtunerSettings { ActiveModeId = "gaming" };
            settings.ThermalGuard.Enabled = true;
            settings.ThermalGuard.ThresholdCelsius = 86;

            store.ExportBundle(settings, exportPath);
            var imported = store.ImportBundle(exportPath);

            Assert.NotNull(imported);
            Assert.Equal("gaming", imported!.ActiveModeId);
            Assert.True(imported.ThermalGuard.Enabled);
            Assert.Equal(86, imported.ThermalGuard.ThresholdCelsius);
            Assert.Equal(9, imported.ComputerModes.Count);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStoreNormalizesLegacyPartialJsonSafely()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"NOXtuner_Legacy_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                """{"ActiveProfileName":"Default","Profiles":[{"Name":"Default","Osd":null,"Tuning":null,"System":null}],"ThermalGuard":null,"ComputerModes":[]}""");
            var loaded = new ConfigStore(dir).Load();

            Assert.NotNull(loaded.ThermalGuard);
            Assert.Equal(9, loaded.ComputerModes.Count);
            Assert.NotNull(loaded.Profiles[0].Osd);
            Assert.NotEmpty(loaded.Profiles[0].Osd.CustomLines);
            Assert.NotNull(loaded.Profiles[0].Tuning);
            Assert.NotNull(loaded.Profiles[0].System);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}

public class Phase2LiveFeatureTests
{
    private readonly ITestOutputHelper _output;

    public Phase2LiveFeatureTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task LiveNetworkPingServiceMeasuresHostLatency()
    {
        // GitHub Actions Azure VMs block outbound ICMP to external hosts; test loopback on CI
        // so the full NetworkPingService ICMP pipeline is still verified end-to-end.
        bool isCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
        string targetHost = isCi ? "127.0.0.1" : "1.1.1.1";
        using var ping = new NetworkPingService(targetHost);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        NetworkMetrics latest = ping.GetLatest();
        while (!latest.IsOnline && DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            latest = ping.GetLatest();
        }

        _output.WriteLine($"Live Ping ({targetHost}): Online={latest.IsOnline}, Ping={latest.PingMs} ms, Jitter={latest.JitterMs} ms");
        Assert.True(latest.IsOnline, $"Expected ICMP ping to {targetHost} to succeed.");
        Assert.True(latest.PingMs >= 0);
        Assert.True(latest.JitterMs >= 0);
    }

    [Fact]
    public async Task LiveDebloatAndStartupServiceReadsRealEntriesAndBloatware()
    {
        var startup = DebloatAndStartupService.GetStartupItems();
        _output.WriteLine($"HKCU Startup Entries ({startup.Count}): " + string.Join(", ", startup.Select(s => $"{s.Name}[{(s.IsEnabled ? "ON" : "OFF")}]")));
        Assert.NotNull(startup);

        var tweaks = DebloatAndStartupService.GetSafeTweaks();
        Assert.Equal(5, tweaks.Count);
        foreach (var t in tweaks)
        {
            _output.WriteLine($"Tweak: {t.Id} ({t.Name}) = {t.IsApplied}");
        }

        var bloat = await DebloatAndStartupService.GetInstalledOptionalBloatwareAsync();
        _output.WriteLine($"Optional Bloatware Found ({bloat.Count}): " + string.Join(", ", bloat.Select(b => b.Name)));
        Assert.NotEmpty(bloat); // Host has Microsoft.Todos installed — verifies live PowerShell JSON parsing!
    }

    [Fact]
    public void LivePcCleanerScanReportsRealTargetsWithoutDeleting()
    {
        var targets = PcCleanerService.ScanTargets();
        Assert.Equal(8, targets.Count);
        Assert.False(targets.Single(t => t.Id == "prefetch").DefaultChecked);
        foreach (var t in targets)
        {
            _output.WriteLine($"Clean Target: {t.Id,-12} | {t.FileCount,5} files | {t.SizeMb,8:F2} MB | default={t.DefaultChecked}");
        }
    }

    [Fact]
    public void LiveRamCareListsTopProcessesAndTrimsSelf()
    {
        var top = RamCareService.GetTopProcesses(10);
        Assert.NotEmpty(top);
        for (int i = 1; i < top.Count; i++)
        {
            Assert.True(top[i - 1].WorkingSetMb >= top[i].WorkingSetMb);
        }
        _output.WriteLine("Top RAM: " + string.Join(", ", top.Take(5).Select(p => $"{p.Name}={p.WorkingSetMb:F0}MB")));

        var (trimmedSelf, freedMb) = RamCareService.TrimProcess(Environment.ProcessId);
        _output.WriteLine($"TrimSelf result={trimmedSelf} freed={freedMb:F1}MB");
        Assert.True(trimmedSelf);
    }

    [Fact]
    public void LiveScreenBrightnessDoesNotDuplicateSingleInternalPanel()
    {
        var displays = ScreenBrightnessService.GetDisplays();
        foreach (var d in displays)
        {
            _output.WriteLine($"Display: {d.Name} ({d.Transport}) = {d.CurrentPercent}%");
        }
        Assert.NotNull(displays);
        Assert.Equal(displays.Count, displays.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")))
        {
            Assert.NotEmpty(displays);
        }
    }

    [Fact]
    public void MultiScreenAutoDetectAndGammaRampWorkCorrectly()
    {
        // Identity ramp check (100% contrast, 0% warmth, 1.00 gamma)
        var identity = ScreenBrightnessService.BuildGammaRamp(100, 0, 1.00);
        Assert.Equal(768, identity.Length);
        Assert.Equal(0, identity[0]);
        Assert.Equal(65535, identity[255]);
        Assert.Equal(identity[128], identity[256 + 128]);
        Assert.Equal(identity[128], identity[512 + 128]);

        // Warmth reduces blue channel strictly below red channel
        var warm = ScreenBrightnessService.BuildGammaRamp(100, 60, 1.00);
        Assert.True(warm[512 + 200] < warm[200]);

        // Profiles check
        var profiles = DisplayProfile.CreateDefaultProfiles();
        Assert.Equal(8, profiles.Count);

        // Live read-only multi-screen auto-detection
        var screens = ScreenBrightnessService.DetectAllDisplays();
        Assert.NotEmpty(screens);
        foreach (var s in screens)
        {
            _output.WriteLine($"Detected: {s.DeviceName} | {s.FriendlyName} | WMI={s.SupportsWmiBrightness} DDC_B={s.SupportsDdcBrightness} DDC_C={s.SupportsDdcContrast} | B={s.CurrentBrightnessPercent}% C={s.CurrentContrastPercent}%");
        }
    }

    [Fact]
    public void BuildGammaRampAppliesRgbColorGainsWithinSafeBounds()
    {
        var ramp = ScreenBrightnessService.BuildGammaRamp(
            contrastPercent: 100,
            warmthPercent: 0,
            gamma: 1.00,
            redGainPercent: 120,
            greenGainPercent: 100,
            blueGainPercent: 70);

        Assert.Equal(768, ramp.Length);
        ushort rMid = ramp[128];
        ushort gMid = ramp[256 + 128];
        ushort bMid = ramp[512 + 128];
        Assert.True(rMid > gMid, $"Expected Red ({rMid}) > Green ({gMid})");
        Assert.True(gMid > bMid, $"Expected Green ({gMid}) > Blue ({bMid})");
        Assert.All(ramp, v => Assert.InRange(v, (ushort)0, ushort.MaxValue));
    }

    [Fact]
    public void DisplayProfileClonePreservesRgbColorGains()
    {
        var original = new DisplayProfile
        {
            Name = "Monitor 2 Warm",
            TargetDisplayId = @"\\.\DISPLAY2",
            BrightnessPercent = 65,
            ContrastPercent = 108,
            WarmthPercent = 20,
            Gamma = 1.04,
            RedGainPercent = 110,
            GreenGainPercent = 98,
            BlueGainPercent = 86
        };

        var copy = original.Clone();
        Assert.Equal(original.Name, copy.Name);
        Assert.Equal(original.TargetDisplayId, copy.TargetDisplayId);
        Assert.Equal(110, copy.RedGainPercent);
        Assert.Equal(98, copy.GreenGainPercent);
        Assert.Equal(86, copy.BlueGainPercent);
    }

    [Fact]
    public void BuildGammaRampOledBlackFloorAndIpsOledModeWorkSafely()
    {
        var stock = ScreenBrightnessService.BuildGammaRamp(100, 0, 1.00);
        var oled = ScreenBrightnessService.BuildGammaRamp(
            contrastPercent: 100, warmthPercent: 0, gamma: 1.00,
            blackFloorPercent: 12, colorEnhancePercent: 55, ipsOledMode: false);
        var ipsOled = ScreenBrightnessService.BuildGammaRamp(
            contrastPercent: 100, warmthPercent: 0, gamma: 1.00,
            blackFloorPercent: 0, colorEnhancePercent: 0, ipsOledMode: true);

        // Deep shadows are strictly darker (deeper black floor) than stock
        Assert.True(oled[20] < stock[20], $"Expected OLED shadow ({oled[20]}) < stock ({stock[20]})");
        Assert.True(ipsOled[20] < stock[20], $"Expected IPS->OLED shadow ({ipsOled[20]}) < stock ({stock[20]})");

        // Monotonic non-decreasing & clamped to [0, 65535]
        for (int i = 1; i < 256; i++)
        {
            Assert.True(oled[i] >= oled[i - 1]);
            Assert.True(ipsOled[i] >= ipsOled[i - 1]);
        }
        Assert.All(oled, v => Assert.InRange(v, (ushort)0, ushort.MaxValue));
        Assert.All(ipsOled, v => Assert.InRange(v, (ushort)0, ushort.MaxValue));
    }

    [Fact]
    public void CpuForceLimiterBuildAffinityMaskAndCandidatesWorkSafely()
    {
        Assert.Equal(0x3L, CpuForceLimiterService.BuildAffinityMask(2, 8));
        Assert.Equal(0xFL, CpuForceLimiterService.BuildAffinityMask(4, 8));
        Assert.Equal(0x1L, CpuForceLimiterService.BuildAffinityMask(0, 8));
        Assert.Equal(0xFFL, CpuForceLimiterService.BuildAffinityMask(16, 8));

        var candidates = CpuForceLimiterService.GetCandidateProcesses(15);
        Assert.NotEmpty(candidates);
        Assert.DoesNotContain(candidates, p => p.Name.Equals("System", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(candidates, p => p.Name.Equals("dwm", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(candidates, p => p.Pid == Environment.ProcessId);
    }

    [Fact]
    public void ConfigStorePersistsSavedScreenSettingsAndIpsPanelFields()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_ScreenTest_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var settings = store.Load();
            settings.AutoRestoreScreenSettingsOnStartup = true;
            settings.SavedScreenSettings[@"\\.\DISPLAY1"] = new DisplayProfile
            {
                Name = "Saved Display 1",
                TargetDisplayId = @"\\.\DISPLAY1",
                PanelType = DisplayPanelType.Ips,
                BrightnessPercent = 85,
                ContrastPercent = 114,
                WarmthPercent = 5,
                Gamma = 0.94,
                RedGainPercent = 103,
                GreenGainPercent = 100,
                BlueGainPercent = 104,
                BlackFloorPercent = 14,
                ColorEnhancePercent = 75,
                IpsOledEmulationEnabled = true
            };
            settings.SavedScreenSettings[@"\\.\DISPLAY2"] = new DisplayProfile
            {
                Name = "Saved Display 2",
                TargetDisplayId = @"\\.\DISPLAY2",
                PanelType = DisplayPanelType.Oled,
                IpsOledEmulationEnabled = true // Should be normalized to false because PanelType != Ips
            };
            store.Save(settings);

            var reloaded = store.Load();
            Assert.True(reloaded.AutoRestoreScreenSettingsOnStartup);
            Assert.True(reloaded.SavedScreenSettings.TryGetValue(@"\\.\DISPLAY1", out var d1));
            Assert.Equal(DisplayPanelType.Ips, d1!.PanelType);
            Assert.Equal(14, d1.BlackFloorPercent);
            Assert.Equal(75, d1.ColorEnhancePercent);
            Assert.True(d1.IpsOledEmulationEnabled);

            Assert.True(reloaded.SavedScreenSettings.TryGetValue(@"\\.\DISPLAY2", out var d2));
            Assert.Equal(DisplayPanelType.Oled, d2!.PanelType);
            Assert.False(d2.IpsOledEmulationEnabled);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void DisplayScheduleHandlesNightAndDayTransitions()
    {
        Assert.True(DisplayScheduleService.IsNightTime(22, 21, 7));
        Assert.True(DisplayScheduleService.IsNightTime(2, 21, 7));
        Assert.False(DisplayScheduleService.IsNightTime(12, 21, 7));
        Assert.False(DisplayScheduleService.IsNightTime(7, 21, 7));
        Assert.True(DisplayScheduleService.IsNightTime(14, 13, 16));
        Assert.False(DisplayScheduleService.IsNightTime(17, 13, 16));

        var svc = new DisplayScheduleService();
        var cfg = new DisplayScheduleConfig { Enabled = true, NightStartHour = 21, DayStartHour = 7, NightProfileName = "Night", DayProfileName = "Day" };
        Assert.Equal("Night", svc.EvaluateProfileToApply(new DateTime(2026, 1, 1, 22, 0, 0), cfg));
        Assert.Null(svc.EvaluateProfileToApply(new DateTime(2026, 1, 1, 23, 0, 0), cfg));
        Assert.Equal("Day", svc.EvaluateProfileToApply(new DateTime(2026, 1, 2, 8, 0, 0), cfg));
        cfg.Enabled = false;
        Assert.Null(svc.EvaluateProfileToApply(new DateTime(2026, 1, 2, 22, 0, 0), cfg));
    }

    [Fact]
    public void BenchmarkLoggerParsesCsvAndComparesDeltas()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_Cmp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string f1 = Path.Combine(tempDir, "before.csv");
            string f2 = Path.Combine(tempDir, "after.csv");
            string header = "TimestampUtc,Process,FPS,OnePercentLowFps,FrameTimeMs,CpuClockMhz,CpuPowerW,CpuUsagePct,CpuTempC,GpuClockMhz,GpuPowerW,GpuUsagePct,GpuTempC,GpuFanPct,GpuFanRpm,VramUsedMb,RamUsedGb,ProcessRamMb";
            File.WriteAllLines(f1,
            [
                header,
                "2026-01-01T10:00:00.0000000Z,Game,100.0,70.0,10.0,3200,30.0,50.0,75.0,1800,70.0,99.0,80.0,70,2000,3000,8.0,2000",
                "2026-01-01T10:00:10.0000000Z,Game,120.0,80.0,8.3,3200,32.0,55.0,77.0,1820,72.0,99.0,82.0,72,2100,3100,8.1,2050"
            ]);
            File.WriteAllLines(f2,
            [
                header,
                "2026-01-01T10:05:00.0000000Z,Game,120.0,85.0,8.3,3200,28.0,48.0,70.0,1850,60.0,98.0,72.0,65,1800,3000,8.0,2000",
                "2026-01-01T10:05:10.0000000Z,Game,124.0,90.0,8.0,3200,28.0,49.0,72.0,1860,62.0,98.0,74.0,66,1850,3050,8.0,2010"
            ]);

            var b = BenchmarkLogger.ParseCsv(f1);
            var a = BenchmarkLogger.ParseCsv(f2);
            Assert.NotNull(b);
            Assert.NotNull(a);

            var cmp = BenchmarkLogger.Compare(b!, a!);
            Assert.Equal(12.0, cmp.DeltaAvgFps, 1);
            Assert.Equal(15.0, cmp.DeltaOnePctLow, 1);
            Assert.Equal(-8.0, cmp.DeltaAvgGpuTempC, 1);
            Assert.Equal(-10.0, cmp.DeltaAvgGpuPowerW, 1);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void OsdFormatterFormatsNetworkDownloadAndUploadMbPerSec()
    {
        var snap = new TelemetrySnapshot(
            DateTime.UtcNow,
            FrameMetrics.Empty(),
            CpuMetrics.Empty,
            GpuMetrics.Empty,
            RamMetrics.Empty,
            new NetworkMetrics(22, 3, true, DownloadMbPerSec: 12.5, UploadMbPerSec: 3.2));

        Assert.Equal("DN 12.5 MB/s", OsdFormatter.FormatMetric(OsdMetricId.NetworkDownload, snap));
        Assert.Equal("UP 3.2 MB/s", OsdFormatter.FormatMetric(OsdMetricId.NetworkUpload, snap));
    }

    [Fact]
    public void ReadOnlySmartAndStartupTaskChecksDoNotThrow()
    {
        var smart = HardwareHealthService.ReadStorageSmart();
        Assert.NotNull(smart);
        foreach (var s in smart)
        {
            _output.WriteLine($"SMART: {s.DriveName} | Temp={s.TempCelsius?.ToString() ?? "N/A"}C | Wear={s.WearPercent?.ToString() ?? "N/A"}% | Warn={s.PredictFailure}");
        }

        // Read-only query only — never modifies Task Scheduler
        bool autoStart = StartupTaskService.IsEnabled();
        _output.WriteLine($"StartupTask IsEnabled={autoStart}");
    }

    [Fact]
    public void ConfigStorePersistsScheduleAndPerProfileAutoRules()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_V21Test_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var settings = store.Load();
            settings.DisplaySchedule = new DisplayScheduleConfig
            {
                Enabled = true,
                NightStartHour = 22,
                DayStartHour = 6,
                NightProfileName = "Night / Eye Care",
                DayProfileName = "Standard / Stock",
                TargetDisplayId = "ALL"
            };
            settings.Profiles[0].System.ApplyDisplayProfileOnSwitch = true;
            settings.Profiles[0].System.TargetDisplayProfileName = "IPS → OLED-Like (IPS Only)";
            settings.Profiles[0].System.ApplyCpuCapOnSwitch = true;
            settings.Profiles[0].System.TargetCpuCapPercent = 85;
            store.Save(settings);

            var reloaded = store.Load();
            Assert.True(reloaded.DisplaySchedule.Enabled);
            Assert.Equal(22, reloaded.DisplaySchedule.NightStartHour);
            Assert.Equal(6, reloaded.DisplaySchedule.DayStartHour);
            Assert.True(reloaded.Profiles[0].System.ApplyDisplayProfileOnSwitch);
            Assert.Equal("IPS → OLED-Like (IPS Only)", reloaded.Profiles[0].System.TargetDisplayProfileName);
            Assert.True(reloaded.Profiles[0].System.ApplyCpuCapOnSwitch);
            Assert.Equal(85, reloaded.Profiles[0].System.TargetCpuCapPercent);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void DisplayUndoHistoryPushesDeduplicatesAndPopsPerScreen()
    {
        var history = new DisplayUndoHistory();
        Assert.False(history.CanUndo("ALL"));
        Assert.Null(history.Pop("ALL"));

        var p1 = new DisplayProfile { BrightnessPercent = 80, ContrastPercent = 100 };
        var p1Dup = p1.Clone();
        var p2 = new DisplayProfile { BrightnessPercent = 40, ContrastPercent = 112, BlackFloorPercent = 10 };
        var otherScreen = new DisplayProfile { BrightnessPercent = 65, PanelType = DisplayPanelType.Oled };

        history.Push(@"\\.\DISPLAY1", p1);
        history.Push(@"\\.\DISPLAY1", p1Dup); // Duplicate skipped
        Assert.Equal(1, history.GetUndoCount(@"\\.\DISPLAY1"));

        history.Push(@"\\.\DISPLAY1", p2);
        history.Push(@"\\.\DISPLAY2", otherScreen);
        Assert.Equal(2, history.GetUndoCount(@"\\.\DISPLAY1"));
        Assert.Equal(1, history.GetUndoCount(@"\\.\DISPLAY2"));

        // LIFO order on DISPLAY1 without affecting DISPLAY2
        var popped1 = history.Pop(@"\\.\DISPLAY1");
        Assert.Equal(40, popped1!.BrightnessPercent);
        Assert.Equal(10, popped1.BlackFloorPercent);
        Assert.Equal(1, history.GetUndoCount(@"\\.\DISPLAY2"));

        var popped2 = history.Pop(@"\\.\DISPLAY1");
        Assert.Equal(80, popped2!.BrightnessPercent);
        Assert.False(history.CanUndo(@"\\.\DISPLAY1"));
        Assert.True(history.CanUndo(@"\\.\DISPLAY2"));
    }

    [Fact]
    public void LiveHardwareHealthReadsHostBatteryAndDisks()
    {
        var bat = HardwareHealthService.ReadBatteryHealth();
        _output.WriteLine($"Battery: Has={bat.HasBattery}, Design={bat.DesignCapacityMwh}mWh, Full={bat.FullChargeCapacityMwh}mWh, Health={bat.HealthPercent:F1}%, Wear={bat.WearPercent:F1}%");

        var disks = HardwareHealthService.ReadDiskHealth();
        Assert.NotEmpty(disks);
        foreach (var d in disks)
        {
            _output.WriteLine($"Disk {d.DriveName}: {d.FreeGb:F1}/{d.TotalGb:F1} GB free ({d.FreePercent:F1}%) Low={d.IsLowSpace}");
        }
    }

    [Fact]
    public void RamOptimizerReportsAccurateTrimCountsAndNonNegativeDelta()
    {
        var res = MemoryOptimizerService.TrimBackgroundProcesses(Environment.ProcessId);
        Assert.InRange(res.TrimmedProcesses, 0, res.ScannedProcesses);
        Assert.True(res.FreedMb >= 0.0);
        Assert.True(res.ProcessDeltaMb >= 0.0);
        _output.WriteLine($"Trimmed {res.TrimmedProcesses} of {res.ScannedProcesses} eligible process(es) — freed {res.FreedMb:F1} MB (process delta {res.ProcessDeltaMb:F1} MB)");
    }

    [Fact]
    public void PcCleanerIncludesCrashDumpsAndBrowserCache()
    {
        var targets = PcCleanerService.ScanTargets();
        Assert.Contains(targets, t => t.Id == "crash_dumps");
        Assert.Contains(targets, t => t.Id == "browser_cache");
        Assert.Contains(targets, t => t.Id == "user_temp");
        Assert.Contains(targets, t => t.Id == "prefetch");
    }

    [Fact]
    public void StartupManagerReadsBothHkcuAndHklmScopes()
    {
        var items = DebloatAndStartupService.GetStartupItems();
        Assert.NotNull(items);
        foreach (var i in items)
        {
            Assert.True(i.Scope is "HKCU" or "HKLM" or "HKLM32");
        }
        _output.WriteLine($"Startup items: {items.Count} (HKCU={items.Count(x => x.Scope == "HKCU")}, HKLM={items.Count(x => x.Scope == "HKLM")}, HKLM32={items.Count(x => x.Scope == "HKLM32")})");
    }

    [Fact]
    public void RamCareConfigRoundTripsThroughConfigStore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXtuner_RamCfg_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var settings = store.Load();
            settings.RamCare.AutoTrimEnabled = true;
            settings.RamCare.AutoTrimThresholdPercent = 75;
            settings.RamCare.ExcludedProcesses = ["javaw", "cs2"];
            store.Save(settings);

            var reloaded = store.Load();
            Assert.True(reloaded.RamCare.AutoTrimEnabled);
            Assert.Equal(75, reloaded.RamCare.AutoTrimThresholdPercent);
            Assert.Equal(["javaw", "cs2"], reloaded.RamCare.ExcludedProcesses);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void AssignWmiInternalPanelTargetsNonDdcInternalScreenEvenWhenExternalIsPrimary()
    {
        var initial = new List<DetectedDisplay>
        {
            new(@"\\.\DISPLAY4", "Screen 1", 1920, 1080, IsPrimary: true, SupportsWmiBrightness: false, SupportsDdcBrightness: true, SupportsDdcContrast: true, CurrentBrightnessPercent: 90, CurrentContrastPercent: 82),
            new(@"\\.\DISPLAY1", "Screen 2", 1920, 1080, IsPrimary: false, SupportsWmiBrightness: false, SupportsDdcBrightness: false, SupportsDdcContrast: false, CurrentBrightnessPercent: 80, CurrentContrastPercent: 100)
        };

        var mapped = ScreenBrightnessService.AssignWmiInternalPanel(initial, wmiBrightness: 65, wmiPanelName: "Internal Panel (LGD0569)");

        // External primary MUST keep DDC/CI and NOT steal WMI
        Assert.False(mapped[0].SupportsWmiBrightness);
        Assert.True(mapped[0].SupportsDdcBrightness);
        Assert.Equal(90, mapped[0].CurrentBrightnessPercent);

        // Laptop secondary internal panel MUST receive WMI brightness
        Assert.True(mapped[1].SupportsWmiBrightness);
        Assert.Equal(65, mapped[1].CurrentBrightnessPercent);
        Assert.Contains("Internal Panel (LGD0569)", mapped[1].FriendlyName);
    }

    [Fact]
    public void LiveDetectAllDisplaysMatchesHostMonitorsCleanly()
    {
        var displays = ScreenBrightnessService.DetectAllDisplays(forceRefresh: true);
        Assert.NotEmpty(displays);
        foreach (var d in displays)
        {
            _output.WriteLine($"{d.DeviceName} | {d.FriendlyName} | WMI={d.SupportsWmiBrightness} DDC_B={d.SupportsDdcBrightness} DDC_C={d.SupportsDdcContrast} CurB={d.CurrentBrightnessPercent}%");
        }
    }

    [Fact]
    public void OsdFormatterNeedsNetworkDetectsNetworkMetrics()
    {
        var cfg = new OsdConfig();
        cfg.ApplyPresetMinimal();
        Assert.False(OsdFormatter.NeedsNetwork(cfg));

        cfg.CustomLines.Add(new OsdLineConfig("NET", "#FFFFFF", [OsdMetricId.NetworkPing]));
        Assert.True(OsdFormatter.NeedsNetwork(cfg));
    }

    [Fact]
    public void NetworkPingServiceSupportsPauseAndSafeDispose()
    {
        using var ping = new NetworkPingService("127.0.0.1");
        ping.Paused = true;
        Assert.True(ping.Paused);
        ping.Dispose();
        ping.Dispose(); // Double-dispose must be safe
    }

    [Fact]
    public void CpuForceLimiterDoubleDisposeIsSafe()
    {
        var limiter = new CpuForceLimiterService();
        limiter.Dispose();
        limiter.Dispose();
        Assert.False(limiter.IsActive);
    }

    [Fact]
    public void FrameTimeAnalyzerArrivalClockDecouplesStalenessFromEtwClock()
    {
        var analyzer = new FrameTimeAnalyzer(60);
        // Simulate ETW timestamps starting near 100 ms while Stopwatch arrival clock is already at 50,000 ms
        analyzer.RecordTimestampMs(100.0, arrivalClockMs: 50000.0);
        analyzer.RecordTimestampMs(116.67, arrivalClockMs: 50016.67);
        analyzer.RecordTimestampMs(133.34, arrivalClockMs: 50033.34);

        var fresh = analyzer.ComputeMetrics(nowTimestampMs: 50200.0, etwActive: true, statusMessage: "OK");
        Assert.InRange(fresh.Fps, 58.0, 62.0);

        // Must properly expire once arrival clock passes staleness window
        var stale = analyzer.ComputeMetrics(nowTimestampMs: 52000.0, etwActive: true, statusMessage: "OK");
        Assert.Equal(0, stale.Fps);
    }

    [Fact]
    public void FanCurveControllerDisposePreventsPostDisposeManualFanWrite()
    {
        var mock = new MockFanTuningProvider();
        using var ctrl = new FanCurveController(mock, () => 75.0);
        var cfg = new GpuTuningConfig { FanCurveEnabled = true };
        ctrl.UpdateConfig(cfg);
        ctrl.StepOnce();

        Assert.True(mock.ManualSetCalls >= 1);
        int callsBeforeDispose = mock.ManualSetCalls;

        ctrl.Dispose();
        Assert.Equal(1, mock.AutoRestoreCalls);

        // Late queued timer ticks or config updates after Dispose MUST NOT re-enable manual fan
        ctrl.StepOnce();
        ctrl.UpdateConfig(cfg);
        Assert.Equal(callsBeforeDispose, mock.ManualSetCalls);
    }

    [Fact]
    public void BenchmarkLoggerParsesQuotedProcessNamesWithCommasAndQuotes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_CsvQuote_{Guid.NewGuid():N}");
        try
        {
            using var logger = new BenchmarkLogger(tempDir);
            string path = logger.Start("quote_test");

            var snap = new TelemetrySnapshot(
                DateTime.UtcNow,
                new FrameMetrics(120.0, 95.0, 80.0, 8.33, "My, \"Quoted\" Game", 1234, true, "OK", []),
                new CpuMetrics("CPU", 3600, 35.0, 45.0, 71.0, true, true),
                new GpuMetrics("GPU", GpuVendor.Nvidia, 1850, 4000, 68.0, 96.0, 74.0, 60, 2500, 3000, 6144, true, true, true),
                new RamMetrics(9.5, 16.0, 1800, "My, \"Quoted\" Game"));

            logger.Record(snap);
            logger.Stop();

            var parsed = BenchmarkLogger.ParseCsv(path);
            Assert.NotNull(parsed);
            Assert.Equal(1, parsed!.SampleCount);
            Assert.Equal(120.0, parsed.AverageFps, 1);
            Assert.Equal(95.0, parsed.MinOnePercentLowFps, 1);
            Assert.Equal(71.0, parsed.AverageCpuTempC, 1);
            Assert.Equal(74.0, parsed.AverageGpuTempC, 1);
            Assert.Equal(68.0, parsed.AverageGpuPowerW, 1);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ConfigStoreHandlesMalformedImportConcurrentSavesAndCaseInsensitiveScreens()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_StoreSafe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ConfigStore(tempDir);
            string badFile = Path.Combine(tempDir, "corrupt.json");
            File.WriteAllText(badFile, "{ not valid json !!!");
            Assert.Null(store.ImportBundle(badFile));

            var settings = store.Load();
            settings.SavedScreenSettings[@"\\.\DISPLAY1"] = new DisplayProfile { Name = "D1", BrightnessPercent = 55 };

            // Concurrent saves must never throw IOException on temp file collision
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.Save(settings))).ToArray();
            await Task.WhenAll(tasks);

            var reloaded = store.Load();
            Assert.True(reloaded.SavedScreenSettings.TryGetValue(@"\\.\display1", out var found));
            Assert.Equal(55, found!.BrightnessPercent);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void PcCleanerSkipsReparsePointJunctionsWithoutDeletingOutsideFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"NOXToolkit_CleanRoot_{Guid.NewGuid():N}");
        string outside = Path.Combine(Path.GetTempPath(), $"NOXToolkit_Outside_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        try
        {
            string localFile = Path.Combine(root, "temp.txt");
            string emptySub = Path.Combine(root, "empty_sub");
            string outsideFile = Path.Combine(outside, "precious.txt");
            string junctionPath = Path.Combine(root, "linked_outside");

            File.WriteAllText(localFile, "junk");
            Directory.CreateDirectory(emptySub);
            File.WriteAllText(outsideFile, "keep-me");

            // Create a Windows NTFS junction inside the cleaned folder pointing outside
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{outside}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            proc?.WaitForExit(3000);

            int deleted = 0, skipped = 0;
            long freed = 0;
            PcCleanerService.CleanDirectory(root, ref deleted, ref skipped, ref freed);

            Assert.False(File.Exists(localFile));
            Assert.False(Directory.Exists(emptySub));
            Assert.True(File.Exists(outsideFile), "Cleaner must NEVER traverse junctions and delete files outside target.");
        }
        finally
        {
            try
            {
                string junctionPath = Path.Combine(root, "linked_outside");
                if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, false);
            }
            catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch { }
        }
    }

    [Fact]
    public async Task DebloatAndStartupService_RejectsCommandInjectionAndUnicodeQuotes()
    {
        var r1 = await DebloatAndStartupService.RemoveAppxPackageAsync("Microsoft.BingNews_1.0'; calc.exe");
        Assert.False(r1.Success);

        var r2 = await DebloatAndStartupService.RemoveAppxPackageAsync("Microsoft.BingNews_1.0\u2019; calc.exe");
        Assert.False(r2.Success);

        var r3 = await DebloatAndStartupService.RemoveAppxPackageAsync("Microsoft.BingNews_1.0\\ calc.exe");
        Assert.False(r3.Success);
    }

    [Fact]
    public void BenchmarkLogger_ReadsActivelyRecordingCsvAndNeutralizesFormulas()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_CsvActive_{Guid.NewGuid():N}");
        try
        {
            using var logger = new BenchmarkLogger(tempDir);
            string path = logger.Start("active_test");

            var snap = new TelemetrySnapshot(
                DateTime.UtcNow,
                new FrameMetrics(144.0, 110.0, 95.0, 6.94, "=CMD|'/C calc'!A0", 1234, true, "OK", []),
                new CpuMetrics("CPU", 4000, 40.0, 50.0, 65.0, true, true),
                new GpuMetrics("GPU", GpuVendor.Nvidia, 1900, 4000, 80.0, 95.0, 70.0, 60, 2500, 3000, 6144, true, true, true),
                new RamMetrics(8.0, 16.0, 1200, "=CMD|'/C calc'!A0"));

            logger.Record(snap);

            // Must parse cleanly even while still actively recording
            var liveSummary = BenchmarkLogger.ParseCsv(path);
            Assert.NotNull(liveSummary);
            Assert.Equal(1, liveSummary!.SampleCount);
            Assert.Equal(144.0, liveSummary.AverageFps, 1);

            _ = logger.Stop();
            string raw = File.ReadAllText(path);
            Assert.Contains("'=CMD", raw);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ConfigStore_NormalizesNullFanCurveAndClampsHardwareBounds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_Clamp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "settings.json"),
                """
                {
                  "ActiveProfileName": "Default",
                  "ThermalGuard": { "Enabled": true, "ThresholdCelsius": 250, "DurationSeconds": 0, "ThrottleCpuPercent": 5 },
                  "Profiles": [
                    {
                      "Name": "Default",
                      "Tuning": {
                        "PowerLimitPercent": 500,
                        "TempLimitCelsius": 150,
                        "CoreClockOffsetMhz": 999,
                        "MemoryClockOffsetMhz": -999,
                        "UndervoltCapEnabled": true,
                        "MaxVoltageCapMv": 1350,
                        "FanCurvePoints": null
                      }
                    }
                  ]
                }
                """);

            var loaded = new ConfigStore(tempDir).Load();
            var tuning = loaded.Profiles[0].Tuning;
            Assert.Equal(150, tuning.PowerLimitPercent);
            Assert.Equal(92, tuning.TempLimitCelsius);
            Assert.Equal(200, tuning.CoreClockOffsetMhz);
            Assert.Equal(-500, tuning.MemoryClockOffsetMhz);
            Assert.Equal(975, tuning.MaxVoltageCapMv);
            Assert.NotNull(tuning.FanCurvePoints);
            Assert.NotEmpty(tuning.FanCurvePoints);
            Assert.NotNull(tuning.Clone().FanCurvePoints);

            Assert.Equal(105, loaded.ThermalGuard.ThresholdCelsius);
            Assert.Equal(1, loaded.ThermalGuard.DurationSeconds);
            Assert.Equal(30, loaded.ThermalGuard.ThrottleCpuPercent);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ProfileManager_MatchProcessNormalizesWhitespaceAndFullPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_Match_{Guid.NewGuid():N}");
        try
        {
            var mgr = new ProfileManager(new ConfigStore(tempDir));
            mgr.CreateOrUpdate(new AppProfile
            {
                Name = "Cyberpunk",
                AutoAttachProcessName = "  C:\\Games\\Cyberpunk2077.exe  "
            });

            var matched = mgr.MatchProcess(" cyberpunk2077 ");
            Assert.NotNull(matched);
            Assert.Equal("Cyberpunk", matched!.Name);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void FanCurveController_HandlesDuplicateTempsNaNAndImmediateUpdate()
    {
        var points = new List<FanCurvePoint>
        {
            new(30, 30),
            new(50, 80),
            new(50, 40),
            new(80, 100)
        };
        int at50 = FanCurveController.EvaluateCurvePercent(50.0, points);
        int at51 = FanCurveController.EvaluateCurvePercent(51.0, points);
        Assert.Equal(80, at50);
        Assert.True(at51 >= at50, "Duplicate temp points must not drop fan speed as temp increases.");

        double temp = double.NaN;
        var mock = new MockFanTuningProvider();
        using var ctrl = new FanCurveController(mock, () => temp, enableBackgroundTimer: false);
        var cfg = new GpuTuningConfig
        {
            FanCurveEnabled = true,
            FanHysteresisCelsius = 5,
            FanCurvePoints = [new(30, 40), new(70, 90)]
        };
        ctrl.UpdateConfig(cfg);
        Assert.True(ctrl.IsEnabled);
        ctrl.StepOnce();
        Assert.Equal(0, mock.ManualSetCalls); // NaN must be ignored

        temp = 70.0;
        ctrl.StepOnce();
        Assert.Equal(90, ctrl.LastAppliedFanPercent);

        // Editing the curve downward at the same temperature must take effect immediately
        cfg.FanCurvePoints = [new(30, 35), new(70, 55)];
        ctrl.UpdateConfig(cfg);
        ctrl.StepOnce();
        Assert.Equal(55, ctrl.LastAppliedFanPercent);
    }

    [Fact]
    public void FrameTimeAnalyzer_RejectsNaNOutOfOrderAndNegativeGraphSamples()
    {
        var analyzer = new FrameTimeAnalyzer(60);
        analyzer.RecordTimestampMs(100.0);
        analyzer.RecordTimestampMs(110.0); // 10ms delta
        analyzer.RecordTimestampMs(95.0);  // Out-of-order negative delta: must NOT move baseline back to 95
        analyzer.RecordTimestampMs(120.0); // Delta from 110.0 => 10ms (NOT 25ms)
        analyzer.RecordFrameTimeMs(double.NaN, 130.0);

        var metrics = analyzer.ComputeMetrics(135.0, etwActive: true, statusMessage: "OK", graphSamples: -5);
        Assert.True(double.IsFinite(metrics.Fps));
        Assert.InRange(metrics.Fps, 95.0, 105.0);
        Assert.Empty(metrics.RecentFrameTimesMs);
    }

    [Fact]
    public void ThermalGuardService_RejectsNaNPreventsSpamAndRestoresOnCooldown()
    {
        var guard = new ThermalGuardService();
        var cfg = new ThermalGuardConfig { Enabled = true, ThresholdCelsius = 88, DurationSeconds = 5, AutoThrottleCpu = true };
        var t0 = DateTime.UtcNow;

        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(double.NaN, 60, cfg, t0));
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(double.NaN, 60, cfg, t0.AddSeconds(10)));

        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 60, cfg, t0.AddSeconds(11)));
        Assert.Equal(ThermalGuardAction.ThrottleCpu, guard.Evaluate(90, 60, cfg, t0.AddSeconds(17)));
        Assert.True(guard.IsThrottled);

        // Must not re-trigger ThrottleCpu even after cooldown window while still throttled
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(91, 60, cfg, t0.AddSeconds(90)));

        // Cool down below Threshold - 10 (<= 78C) for 10+ seconds => RestoreCpu
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(75, 60, cfg, t0.AddSeconds(100)));
        Assert.Equal(ThermalGuardAction.RestoreCpu, guard.Evaluate(74, 60, cfg, t0.AddSeconds(111)));
        Assert.False(guard.IsThrottled);
    }

    [Fact]
    public void DisplayScheduleService_ReEvaluatesWhenProfileOrTargetChangesMidPeriod()
    {
        var sched = new DisplayScheduleService();
        var cfg = new DisplayScheduleConfig
        {
            Enabled = true,
            NightStartHour = 21,
            DayStartHour = 7,
            NightProfileName = "Night / Eye Care",
            DayProfileName = "Standard / Stock",
            TargetDisplayId = "ALL"
        };

        var nightTime = new DateTime(2026, 12, 26, 22, 0, 0);
        Assert.Equal("Night / Eye Care", sched.EvaluateProfileToApply(nightTime, cfg));
        Assert.Null(sched.EvaluateProfileToApply(nightTime.AddMinutes(1), cfg));

        // Changing target profile mid-period must emit the new profile immediately
        cfg.NightProfileName = "Work / Reading";
        Assert.Equal("Work / Reading", sched.EvaluateProfileToApply(nightTime.AddMinutes(2), cfg));
    }

    [Fact]
    public void OsdFormatter_GetRequiredSensorsHandlesNullLineItems()
    {
        var cfg = new OsdConfig
        {
            CustomLines = [new OsdLineConfig { Label = "BAD", ColorHex = "#FFFFFF", Items = null! }]
        };
        var req = OsdFormatter.GetRequiredSensors(cfg);
        Assert.False(req.NeedCpu);
        Assert.False(OsdFormatter.NeedsNetwork(cfg));
    }

    [Fact]
    public void GameBooster_DetectsGamesUniversallyAndNeverFalselyBoostsBrowsersOrOs()
    {
        var cfg = new GameBoostConfig { CustomGameProcesses = ["mycustomgame.exe"] };

        // Known games, Steam/Epic/Riot paths, Unreal Engine binaries, and custom games
        Assert.True(GameBoosterService.ShouldDetectAsGame("cs2", @"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe", true, 180, cfg));
        Assert.True(GameBoosterService.ShouldDetectAsGame("SomeIndieGame", @"D:\SteamLibrary\steamapps\common\SomeIndieGame\SomeIndieGame.exe", false, 0, cfg));
        Assert.True(GameBoosterService.ShouldDetectAsGame("MyTitle-Win64-Shipping", @"D:\Builds\MyTitle-Win64-Shipping.exe", false, 0, cfg));
        Assert.True(GameBoosterService.ShouldDetectAsGame("mycustomgame", null, false, 0, cfg));

        // Fullscreen 3D unknown game with active FPS detected automatically
        Assert.True(GameBoosterService.ShouldDetectAsGame("UnknownVulkanGame", @"D:\Random\UnknownVulkanGame.exe", isFullscreen: true, activeFps: 90, cfg));

        // Browsers, editors, media players, launchers & OS shells MUST NOT be boosted even fullscreen with high FPS
        Assert.False(GameBoosterService.ShouldDetectAsGame("chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe", isFullscreen: true, activeFps: 60, cfg));
        Assert.False(GameBoosterService.ShouldDetectAsGame("vlc", @"C:\Program Files\VideoLAN\VLC\vlc.exe", isFullscreen: true, activeFps: 60, cfg));
        Assert.False(GameBoosterService.ShouldDetectAsGame("steamwebhelper", @"C:\Program Files (x86)\Steam\steamapps\common\steamwebhelper.exe", isFullscreen: true, activeFps: 60, cfg));
        Assert.False(GameBoosterService.ShouldDetectAsGame("explorer", @"C:\Windows\explorer.exe", isFullscreen: true, activeFps: 60, cfg));

        // Java Minecraft only boosts when rendering 3D frames or launched from a Minecraft path
        Assert.False(GameBoosterService.ShouldDetectAsGame("javaw", @"C:\Program Files\Java\jdk-17\bin\javaw.exe", isFullscreen: false, activeFps: 0, cfg));
        Assert.True(GameBoosterService.ShouldDetectAsGame("javaw", @"E:\Games\Minecraft\java\bin\javaw.exe", isFullscreen: true, activeFps: 120, cfg));
    }

    [Fact]
    public void GameBooster_ProtectsCriticalOsAntiCheatAndDriverProcesses()
    {
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("System"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("dwm"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("audiodg"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("EasyAntiCheat_EOS"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("vgc"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("RadeonSoftware"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("NVDisplay.Container"));
        Assert.True(GameBoosterService.IsProtectedBackgroundProcess("NOXToolkit"));

        Assert.False(GameBoosterService.IsProtectedBackgroundProcess("chrome"));
        Assert.False(GameBoosterService.IsProtectedBackgroundProcess("spotify"));
    }

    [Fact]
    public void GameBooster_SelectsFastestPowerPlanAcrossAmdRyzenIntelAndGenericPcs()
    {
        var balanced = new PowerPlanInfo(Guid.NewGuid(), "Balanced", true);
        var highPerf = new PowerPlanInfo(Guid.NewGuid(), "High performance", false);
        var ryzenHigh = new PowerPlanInfo(Guid.NewGuid(), "AMD Ryzen High Performance", false);
        var ultimate = new PowerPlanInfo(Guid.NewGuid(), "Ultimate Performance", false);

        Assert.Equal(ultimate.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced, highPerf, ryzenHigh, ultimate])!.Guid);
        Assert.Equal(ryzenHigh.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced, highPerf, ryzenHigh])!.Guid);
        Assert.Equal(highPerf.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced, highPerf])!.Guid);
        Assert.Equal(balanced.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced])!.Guid);
    }

    [Fact]
    public void GameBooster_ConfigRoundTripsAndDoubleDisposeIsSafe()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_GameBoostCfg_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var settings = store.Load();
            settings.GameBoost.Enabled = true;
            settings.GameBoost.CustomGameProcesses = ["eldenring", "javaw"];
            settings.GameBoost.ExcludedBackgroundApps = ["discord", "obs64"];
            store.Save(settings);

            var reloaded = store.Load();
            Assert.True(reloaded.GameBoost.Enabled);
            Assert.Equal(["eldenring", "javaw"], reloaded.GameBoost.CustomGameProcesses);
            Assert.Equal(["discord", "obs64"], reloaded.GameBoost.ExcludedBackgroundApps);

            var booster = new GameBoosterService();
            Assert.False(booster.Status.IsBoosting);
            booster.Dispose();
            booster.Dispose();
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void GameBooster_ConfigCloneIsolatesListsAndDeadPidBoostNeverEngages()
    {
        var original = new GameBoostConfig
        {
            Enabled = true,
            CustomGameProcesses = ["cs2"],
            ExcludedBackgroundApps = ["discord"]
        };
        var clone = original.Clone();
        original.CustomGameProcesses.Add("eldenring");
        original.ExcludedBackgroundApps.Add("obs64");

        Assert.Single(clone.CustomGameProcesses);
        Assert.Single(clone.ExcludedBackgroundApps);

        using var booster = new GameBoosterService(() => true);
        // Non-existent PID must never engage boost, timer, or power changes
        var status = booster.ForceBoostProcess(999999, "GhostGame", clone);
        Assert.False(status.IsBoosting);
        Assert.False(status.HighResTimerActive);
        Assert.False(status.PowerPlanBoosted);
        Assert.Contains("no longer running", status.Summary, StringComparison.OrdinalIgnoreCase);

        // Protected OS process must also be refused
        var osStatus = booster.ForceBoostProcess(Environment.ProcessId, "NOXToolkit", clone);
        Assert.False(osStatus.IsBoosting);

        // Running process list must never include self or critical OS processes
        var running = GameBoosterService.GetBoostableRunningProcesses(25);
        Assert.DoesNotContain(running, p => p.Pid == Environment.ProcessId);
        Assert.DoesNotContain(running, p => p.Name.Equals("dwm", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ThermalGuard_RestoresCpuImmediatelyWhenAutoThrottleToggledOff()
    {
        var guard = new ThermalGuardService();
        var cfg = new ThermalGuardConfig { Enabled = true, ThresholdCelsius = 85, DurationSeconds = 3, AutoThrottleCpu = true };
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 0, cfg, t0));
        Assert.Equal(ThermalGuardAction.ThrottleCpu, guard.Evaluate(90, 0, cfg, t0.AddSeconds(4)));
        Assert.True(guard.IsThrottled);

        // Switching to Alert Only (AutoThrottleCpu = false) while throttled MUST restore CPU immediately
        cfg.AutoThrottleCpu = false;
        Assert.Equal(ThermalGuardAction.RestoreCpu, guard.Evaluate(88, 0, cfg, t0.AddSeconds(5)));
        Assert.False(guard.IsThrottled);
    }

    [Fact]
    public void NetworkPingService_PauseResetsThroughputMetricsCleanly()
    {
        using var ping = new NetworkPingService("127.0.0.1");
        ping.Paused = true;
        var m = ping.GetLatest();
        Assert.Equal(0.0, m.DownloadMbPerSec);
        Assert.Equal(0.0, m.UploadMbPerSec);
    }

    [Fact]
    public void CpuPerformance_DetectsConflictingMsrTunersSafely()
    {
        var tuners = CpuPerformanceService.DetectConflictingCpuTuners();
        Assert.NotNull(tuners);
        Assert.Equal(840, CpuPerformanceService.CalculateMaxFreqMhz(2800, 30));
        Assert.Equal(0, CpuPerformanceService.CalculateMaxFreqMhz(2800, 100));
    }

    [Fact]
    public void RazerBladeHidFanController_Parses16BitRpmAndRejectsShortChecksumBuffer()
    {
        // 16-bit big-endian 2400 RPM (0x0960) with dataSize = 4
        var resp2400 = new byte[91];
        resp2400[1] = 0x02;
        resp2400[6] = 0x04;
        resp2400[11] = 0x09;
        resp2400[12] = 0x60;
        Assert.Equal(2400, RazerBladeHidFanController.ParseRpmFromReport(resp2400));

        // 16-bit big-endian 5300 RPM (0x14B4) even with dataSize = 3 (low byte non-zero)
        var resp5300 = new byte[91];
        resp5300[1] = 0x02;
        resp5300[6] = 0x03;
        resp5300[11] = 0x14;
        resp5300[12] = 0xB4;
        Assert.Equal(5300, RazerBladeHidFanController.ParseRpmFromReport(resp5300));

        // Single-byte * 100 encoding (36 -> 3600 RPM)
        var resp3600 = new byte[91];
        resp3600[1] = 0x02;
        resp3600[6] = 0x03;
        resp3600[11] = 36;
        resp3600[12] = 0;
        Assert.Equal(3600, RazerBladeHidFanController.ParseRpmFromReport(resp3600));

        // Non-success status byte rejected
        resp3600[1] = 0x03;
        Assert.Null(RazerBladeHidFanController.ParseRpmFromReport(resp3600));

        // Short buffer throws cleanly instead of IndexOutOfRangeException
        Assert.Throws<ArgumentException>(() => RazerBladeHidFanController.ComputeChecksum(new byte[16]));
    }

    [Fact]
    public void FrameTimeAnalyzer_StaleGapClearsOldBufferAndDuplicateDoesNotAdvanceBaseline()
    {
        var analyzer = new FrameTimeAnalyzer(60);
        analyzer.RecordTimestampMs(1000.0);
        analyzer.RecordTimestampMs(1010.0); // 10ms (100 FPS)
        analyzer.RecordTimestampMs(1020.0); // 10ms (100 FPS)
        analyzer.RecordTimestampMs(1020.05); // Duplicate sub-0.2ms timestamp: must not shift baseline
        analyzer.RecordTimestampMs(1030.0); // Still 10ms from 1020.0

        var active = analyzer.ComputeMetrics(1035.0, etwActive: true, statusMessage: "OK");
        Assert.InRange(active.Fps, 95.0, 105.0);

        // Stale gap >= 2000 ms followed by a single repaint must clear old buffer instead of reviving 100 FPS
        analyzer.RecordTimestampMs(5000.0);
        var afterGap = analyzer.ComputeMetrics(5010.0, etwActive: true, statusMessage: "OK");
        Assert.Equal(0.0, afterGap.Fps);
    }

    [Fact]
    public void FanCurveController_RecoversFromExceptionAndRestoresAutoAfterThreeInvalidTempTicks()
    {
        double temp = 70.0;
        var mock = new MockFanTuningProvider { ThrowOnManual = true };
        using var ctrl = new FanCurveController(mock, () => temp, enableBackgroundTimer: false);
        var cfg = new GpuTuningConfig
        {
            FanCurveEnabled = true,
            FanHysteresisCelsius = 3,
            FanCurvePoints = [new(30, 40), new(70, 80)]
        };
        ctrl.UpdateConfig(cfg);

        // Provider exception must be swallowed cleanly without crashing the timer thread
        ctrl.StepOnce();
        Assert.Contains("error", ctrl.LastStatus, StringComparison.OrdinalIgnoreCase);

        // Now allow manual fan apply
        mock.ThrowOnManual = false;
        ctrl.StepOnce();
        Assert.Equal(80, ctrl.LastAppliedFanPercent);
        Assert.Equal(0, mock.AutoRestoreCalls);

        // 3 consecutive invalid temperature readings while manual is active must fail-safe to Auto
        temp = double.NaN;
        ctrl.StepOnce();
        ctrl.StepOnce();
        Assert.Equal(0, mock.AutoRestoreCalls);
        ctrl.StepOnce();
        Assert.Equal(1, mock.AutoRestoreCalls);
        Assert.Equal(-1, ctrl.LastAppliedFanPercent);
    }

    [Fact]
    public void ScreenBrightnessService_LidClosedExternalMonitorDoesNotStealWmiAndGdiBandClampWorks()
    {
        var extOnly = new List<DetectedDisplay>
        {
            new(@"\\.\DISPLAY2", "Screen 1 — External Monitor", 2560, 1440, true, false, true, true, 80, 100)
        };
        // WMI reports internal panel SDC4142, while the only active monitor is external DEL41A2 (lid closed)
        var assigned = ScreenBrightnessService.AssignWmiInternalPanel(
            extOnly,
            wmiBrightness: 65,
            wmiPanelName: "Internal Panel",
            monitorHardwareIds: ["DEL41A2"],
            wmiHardwareId: "SDC4142");

        Assert.Single(assigned);
        Assert.False(assigned[0].SupportsWmiBrightness);
        Assert.True(assigned[0].SupportsDdcBrightness);
        Assert.Equal(80, assigned[0].CurrentBrightnessPercent);

        // Extreme ramp exceeding GDI's +/-32767 identity band must be clamped cleanly inside the safe band
        var extreme = new ushort[768];
        Array.Fill(extreme, (ushort)65535);
        var clamped = ScreenBrightnessService.ClampRampToGdiSafeBand(extreme);
        for (int ch = 0; ch < 3; ch++)
        {
            for (int i = 0; i < 256; i++)
            {
                int identity = i * 256;
                Assert.True(Math.Abs(clamped[ch * 256 + i] - identity) <= 32767);
            }
        }
    }

    [Fact]
    public void ThermalGuardService_HandlesSensorDropoutAndBackwardClockJump()
    {
        var guard = new ThermalGuardService();
        var cfg = new ThermalGuardConfig { Enabled = true, ThresholdCelsius = 85, DurationSeconds = 5, AutoThrottleCpu = true };
        var t0 = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        // Start hot at t0, then simulate NTP backward clock jump — must NOT trigger throttle
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 0, cfg, t0));
        Assert.Equal(ThermalGuardAction.None, guard.Evaluate(90, 0, cfg, t0.AddSeconds(-30)));
        Assert.False(guard.IsThrottled);

        // Hold hot for 6 seconds -> ThrottleCpu
        Assert.Equal(ThermalGuardAction.ThrottleCpu, guard.Evaluate(90, 0, cfg, t0.AddSeconds(-24)));
        Assert.True(guard.IsThrottled);

        // Even if temperature sensors drop to 0/0 when AutoThrottleCpu is toggled off, CPU MUST still restore immediately
        cfg.AutoThrottleCpu = false;
        Assert.Equal(ThermalGuardAction.RestoreCpu, guard.Evaluate(0, 0, cfg, t0.AddSeconds(-23)));
        Assert.False(guard.IsThrottled);
    }

    [Fact]
    public void BenchmarkLogger_HardensCsvFormulaInjectionMidFieldQuotesAndInvalidHeaders()
    {
        Assert.StartsWith("'", BenchmarkLogger.EscapeCsv("  =SUM(A1:A2)"));
        Assert.StartsWith("\"'", BenchmarkLogger.EscapeCsv("\n=CMD|'calc'"));

        var split = BenchmarkLogger.SplitCsvLine("2026-01-01,foo\"bar,120.0");
        Assert.Equal(3, split.Length);
        Assert.Equal("foo\"bar", split[1]);

        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_CsvHarden_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Non-NOX CSV header must be rejected
            string badCsv = Path.Combine(tempDir, "not_nox.csv");
            File.WriteAllText(badCsv, "ColA,ColB,ColC\n1,2,3\n");
            Assert.Null(BenchmarkLogger.ParseCsv(badCsv));

            // NaN / Infinity telemetry must not poison averages
            using var logger = new BenchmarkLogger(tempDir);
            string path = logger.Start(null!);
            var snap = new TelemetrySnapshot(
                DateTime.UtcNow,
                new FrameMetrics(double.NaN, double.PositiveInfinity, 0, double.NaN, "Game", 1, true, "OK", []),
                new CpuMetrics("CPU", double.NaN, 0, 0, double.PositiveInfinity, true, false),
                new GpuMetrics("GPU", GpuVendor.Nvidia, 0, 0, double.NaN, 0, double.NaN, 0, 0, 0, 0, true, true, false),
                new RamMetrics(0, 16, 0, "Game"));
            logger.Record(snap);
            var summary = logger.Stop();
            Assert.NotNull(summary);
            Assert.True(double.IsFinite(summary!.AverageFps));
            Assert.True(double.IsFinite(summary.AverageGpuTempC));
            Assert.True(double.IsFinite(summary.AverageGpuPowerW));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ConfigStoreAndProfileManager_RepairNullCustomLinesPreserveSettingsAndStripQuotedProcess()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_Norm224_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Empty Profiles array must still preserve other settings like GameBoost.Enabled = false
            File.WriteAllText(Path.Combine(tempDir, "settings.json"),
                """
                {
                  "GameBoost": { "Enabled": false },
                  "Profiles": []
                }
                """);
            var store = new ConfigStore(tempDir);
            var loaded = store.Load();
            Assert.False(loaded.GameBoost.Enabled);
            Assert.NotEmpty(loaded.Profiles);

            // ReplaceSettings must normalize [null] CustomLines and invalid hex colors
            var mgr = new ProfileManager(store);
            var badSettings = new NOXtunerSettings
            {
                ActiveModeId = "nonexistent",
                Profiles =
                [
                    new AppProfile
                    {
                        Name = "Test",
                        AutoAttachProcessName = "\"C:\\Games\\MyGame.exe\"",
                        Osd = new OsdConfig
                        {
                            AccentColorHex = "not-a-color",
                            FontSize = 999,
                            CustomLines = [null!]
                        }
                    }
                ]
            };
            mgr.ReplaceSettings(badSettings);
            Assert.NotEqual("nonexistent", mgr.Settings.ActiveModeId);
            Assert.Equal("#FF6B2B", mgr.ActiveProfile.Osd.AccentColorHex);
            Assert.Equal(36.0, mgr.ActiveProfile.Osd.FontSize);
            Assert.NotEmpty(mgr.ActiveProfile.Osd.CustomLines);
            Assert.All(mgr.ActiveProfile.Osd.CustomLines, Assert.NotNull);

            // Quoted AutoAttachProcessName matches cleanly
            Assert.NotNull(mgr.MatchProcess("MyGame"));

            // ApplyPresetDefault & ApplyPresetCompact reset legacy Show* flags cleanly
            var osd = new OsdConfig();
            osd.ApplyPresetMinimal();
            Assert.False(osd.ShowCpuLine);
            osd.ApplyPresetDefault();
            Assert.True(osd.ShowCpuLine);
            Assert.True(osd.ShowGpuLine);
            Assert.True(osd.ShowMemoryLine);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void GameBooster_MatchesInvariantPowerPlanGuidsAndExcludesNonMinecraftJava()
    {
        var balanced = new PowerPlanInfo(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), "Ausbalanciert", true);
        var highPerfLocalized = new PowerPlanInfo(new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), "Höchstleistung", false);
        var ultimateLocalized = new PowerPlanInfo(new Guid("e9a42b02-d5df-448d-aa00-03f14749eb61"), "Ultimative Leistung", false);

        Assert.Equal(ultimateLocalized.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced, highPerfLocalized, ultimateLocalized])!.Guid);
        Assert.Equal(highPerfLocalized.Guid, GameBoosterService.SelectBestGamingPowerPlan([balanced, highPerfLocalized])!.Guid);

        // Non-Minecraft Java IDE / tool windowed at 20 FPS must NOT be falsely boosted; Minecraft rendering frames MUST boost
        var cfg = new GameBoostConfig();
        Assert.False(GameBoosterService.ShouldDetectAsGame("javaw", @"C:\Program Files\JetBrains\jbr\bin\javaw.exe", isFullscreen: false, activeFps: 20, cfg));
        Assert.True(GameBoosterService.ShouldDetectAsGame("javaw", @"E:\Games\Minecraft\runtime\bin\javaw.exe", isFullscreen: false, activeFps: 60, cfg));
    }

    [Fact]
    public void NetworkFormatHelper_FormatsBytesAndBitsPerSecondCleanly()
    {
        // Decimal SI internet units: 1 KB = 1,000 B, 1 MB = 1,000 KB, 1 GB = 1,000 MB
        Assert.Equal("512 B", NetworkFormatHelper.FormatBytes(512));
        Assert.Equal("2.0 KB", NetworkFormatHelper.FormatBytes(2_000));
        Assert.Equal("1.5 MB", NetworkFormatHelper.FormatBytes(1_500_000));
        Assert.Equal("2.50 GB", NetworkFormatHelper.FormatBytes(2_500_000_000));

        Assert.Equal("1.00 MB/s", NetworkFormatHelper.FormatSpeed(1_000_000, useBitsPerSecond: false));
        Assert.Equal("8.0 Mbps", NetworkFormatHelper.FormatSpeed(1_000_000, useBitsPerSecond: true));
        Assert.Equal("0.0 KB/s", NetworkFormatHelper.FormatSpeed(double.NaN, useBitsPerSecond: false));
    }

    [Fact]
    public void NetworkTrafficService_TracksRollover30DayHistoryDailyCapAndPersists()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_NetStats_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = new NetworkMonitorConfig { DailyCapAlertEnabled = true, DailyCapGb = 0.5 };
            int alertCount = 0;

            using (var svc = new NetworkTrafficService(tempDir, cfg, startBackgroundLoop: false))
            {
                svc.DailyCapExceeded += (_, _) => alertCount++;

                var day1 = new DateTime(2026, 12, 10, 14, 0, 0);
                // Feed 35 distinct days to verify 30-day trimming + midnight/month rollover
                for (int d = 0; d < 35; d++)
                {
                    svc.ApplyDelta(1024 * 1024, 512 * 1024, 1.0, day1.AddDays(d));
                }

                var hist = svc.GetDailyHistory();
                Assert.True(hist.Count <= 30, "Daily history must be capped to 30 days.");

                // Exceed 0.5 GB cap on the latest day -> must trigger alert ONCE per day
                var latestDay = day1.AddDays(34);
                long halfGb = (long)(0.6 * 1024 * 1024 * 1024);
                Assert.True(svc.ApplyDelta(halfGb, 0, 2.0, latestDay));
                Assert.False(svc.ApplyDelta(1024, 0, 1.0, latestDay)); // Must not spam same day
                Assert.Equal(1, alertCount);

                svc.Flush();
            }

            // Reload from disk and verify AllTime persistence
            using var reloaded = new NetworkTrafficService(tempDir, cfg, startBackgroundLoop: false);
            Assert.True(reloaded.GetSnapshot().AllTimeDownloadBytes > 500_000_000L);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ProcessOriginResolver_RejectsRecycledParentTimestampAndResolvesCurrentProcess()
    {
        // Parent started AFTER child => PID reuse, MUST be rejected!
        Assert.False(ProcessOriginResolver.IsValidParentTimestamp(parentCreationFileTime: 2000, childCreationFileTime: 1000));
        Assert.False(ProcessOriginResolver.IsValidParentTimestamp(parentCreationFileTime: 0, childCreationFileTime: 1000));
        Assert.True(ProcessOriginResolver.IsValidParentTimestamp(parentCreationFileTime: 1000, childCreationFileTime: 2000));

        var resolver = new ProcessOriginResolver();
        var selfOrigin = resolver.Resolve(Environment.ProcessId);
        Assert.Equal(Environment.ProcessId, selfOrigin.Pid);
        Assert.NotEmpty(selfOrigin.ProcessName);
        Assert.NotEmpty(selfOrigin.LaunchChain);
    }

    [Fact]
    public void PerAppNetworkMonitor_FiltersLocalhostMergesExeSplitsSvchostAndExportsCsv()
    {
        var mon = new PerAppNetworkMonitor { ExcludeLocalhost = true };
        var now = DateTime.UtcNow;

        var chrome1 = new ProcessOriginInfo(1001, 10, "chrome", @"C:\Chrome\chrome.exe", "Google", "Chrome", "", "User (explorer.exe)", "User Launched", ["explorer", "chrome"], "");
        var chrome2 = new ProcessOriginInfo(1002, 11, "chrome", @"C:\Chrome\chrome.exe", "Google", "Chrome", "", "User (explorer.exe)", "User Launched", ["explorer", "chrome"], "");
        var svcDo = new ProcessOriginInfo(2001, 12, "svchost", @"C:\Windows\System32\svchost.exe", "Microsoft", "Windows", "Delivery Optimization (DoSvc)", "Windows Service: Delivery Optimization (DoSvc)", "Windows Service", ["services", "svchost"], "");
        var svcWu = new ProcessOriginInfo(2002, 13, "svchost", @"C:\Windows\System32\svchost.exe", "Microsoft", "Windows", "Windows Update (wuauserv)", "Windows Service: Windows Update (wuauserv)", "Windows Service", ["services", "svchost"], "");

        // Localhost event MUST be ignored when ExcludeLocalhost = true
        mon.RecordTrafficEvent(1001, 999_999, isUpload: false, isLoopback: true, now, chrome1);

        // Two Chrome PIDs merge into 1 row; two svchost services split into 2 rows
        mon.RecordTrafficEvent(1001, 50_000, isUpload: false, isLoopback: false, now, chrome1);
        mon.RecordTrafficEvent(1002, 30_000, isUpload: true, isLoopback: false, now, chrome2);
        mon.RecordTrafficEvent(2001, 120_000, isUpload: false, isLoopback: false, now, svcDo);
        mon.RecordTrafficEvent(2002, 40_000, isUpload: false, isLoopback: false, now, svcWu);

        var rows = mon.GetSnapshot();
        Assert.Equal(3, rows.Count);

        var chromeRow = Assert.Single(rows, r => r.ExeName == "chrome");
        Assert.Equal(50_000, chromeRow.TotalDownloadBytes);
        Assert.Equal(30_000, chromeRow.TotalUploadBytes);
        Assert.Equal(2, chromeRow.ActivePids.Length);

        Assert.Contains(rows, r => r.DisplayName.Contains("DoSvc"));
        Assert.Contains(rows, r => r.DisplayName.Contains("wuauserv"));

        // Verify CSV export escapes formula injection cleanly
        string tempCsv = Path.Combine(Path.GetTempPath(), $"NOXToolkit_NetExport_{Guid.NewGuid():N}.csv");
        try
        {
            PerAppNetworkMonitor.ExportToCsv(tempCsv, rows);
            string csv = File.ReadAllText(tempCsv);
            Assert.Contains("AppName,ExecutablePath,HostedService", csv);
            Assert.Contains("Delivery Optimization (DoSvc)", csv);
        }
        finally
        {
            try { if (File.Exists(tempCsv)) File.Delete(tempCsv); } catch { }
        }
    }

    [Fact]
    public void NetworkAppActionsService_BuildsDeterministicFirewallRulesAndProtectsSelfAndSystem()
    {
        var (out1, in1) = NetworkAppActionsService.BuildFirewallRuleNames(@"C:\Apps\Demo.exe");
        var (out2, in2) = NetworkAppActionsService.BuildFirewallRuleNames(@"c:\apps\demo.exe");
        Assert.Equal(out1, out2);
        Assert.Equal(in1, in2);
        Assert.StartsWith("NOXToolkit_Block_Out_", out1);

        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_NetAct_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var actions = new NetworkAppActionsService(tempDir);
            // Must refuse to suspend self or protected Windows processes
            Assert.False(actions.SuspendApp([Environment.ProcessId], "NOXToolkit").Success);
            Assert.False(actions.ToggleFirewallBlock(Path.Combine(Environment.SystemDirectory, "svchost.exe"), "svchost").Success);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void GameFocusCoordinator_EnforcesServiceAllowlistAndRecoversCrashManifest()
    {
        // Safe allowlisted services ONLY
        Assert.True(GameFocusCoordinator.IsServiceAllowedToPause("WSearch"));
        Assert.True(GameFocusCoordinator.IsServiceAllowedToPause("BITS"));
        Assert.True(GameFocusCoordinator.IsServiceAllowedToPause("DoSvc"));
        Assert.True(GameFocusCoordinator.IsServiceAllowedToPause("SysMain"));

        // Critical OS, Security, Audio, Network & Anti-Cheat MUST ALWAYS be rejected
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("WinDefend"));
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("mpssvc"));
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("Audiosrv"));
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("Dnscache"));
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("EasyAntiCheat_EOS"));
        Assert.False(GameFocusCoordinator.IsServiceAllowedToPause("vgc"));

        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_FocusCrash_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var coord = new GameFocusCoordinator(tempDir);
            coord.WriteRecoveryManifestForTest(new GameFocusRecoveryManifest
            {
                PausedServices = ["WSearch", "WinDefend", "BITS"], // WinDefend must be ignored!
                FrozenProcesses = [new FrozenProcessRecord(999999, 12345, "GhostApp")]
            });
            Assert.True(coord.RecoveryManifestExists);

            var (restoredServices, thawedProcs) = coord.RecoverFromPreviousCrash(actuallyRestartServices: false);
            Assert.Equal(2, restoredServices); // Only WSearch + BITS counted, never WinDefend
            Assert.Equal(0, thawedProcs);
            Assert.False(coord.RecoveryManifestExists);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void OsdFormatter_RendersNewNetworkTotalAndTopAppMetricsAndSeparatesPingFromSpeed()
    {
        var snap = new TelemetrySnapshot(
            DateTime.UtcNow,
            FrameMetrics.Empty("OK"),
            CpuMetrics.Empty,
            GpuMetrics.Empty,
            RamMetrics.Empty,
            new NetworkMetrics(22, 3, true, DownloadMbPerSec: 4.5, UploadMbPerSec: 0.5, SessionTotalBytes: 200_000_000, TodayTotalBytes: 2_000_000_000L, TopAppSummary: "steam (4.2 MB/s)"));

        var speedOnlyOsd = new OsdConfig
        {
            CustomLines = [new("NET", "#38BDF8", [OsdMetricId.NetworkSessionTotal, OsdMetricId.NetworkTodayTotal, OsdMetricId.NetworkTopApp])]
        };
        Assert.False(OsdFormatter.NeedsNetworkPing(speedOnlyOsd));
        Assert.True(OsdFormatter.NeedsNetworkSpeed(speedOnlyOsd));

        var rows = OsdFormatter.FormatRenderedRows(snap, speedOnlyOsd);
        Assert.Single(rows);
        Assert.Contains("NET 200.0 MB", rows[0].Text);
        Assert.Contains("DAY 2.00 GB", rows[0].Text);
        Assert.Contains("TOP steam (4.2 MB/s)", rows[0].Text);
    }

    [Fact]
    public void TaskbarNetworkPlacement_ComputesDpiAwarePositionAndHidesWhenTaskbarCollapsed()
    {
        // Standard 1920x1080 taskbar (48px tall at 100% DPI), TrayNotifyWnd starts at X=1680
        var (vis1, left1, top1) = NetworkFormatHelper.ComputeTaskbarWidgetPlacement(
            taskbarLeftPx: 0, taskbarTopPx: 1032, taskbarRightPx: 1920, taskbarBottomPx: 1080,
            trayLeftPx: 1680, trayTopPx: 1032, trayRightPx: 1920, trayBottomPx: 1080,
            dpiScaleX: 1.0, dpiScaleY: 1.0,
            widgetWidthDip: 98, widgetHeightDip: 34, gapPx: 6);
        Assert.True(vis1);
        Assert.Equal(1576.0, left1, 1); // 1680 - 6 - 98 = 1576
        Assert.Equal(1039.0, top1, 1);  // 1032 + (48 - 34)/2 = 1039

        // 150% DPI monitor (2880x1620 taskbar 72px tall, TrayNotifyWnd starts at X=2520)
        var (vis2, left2, top2) = NetworkFormatHelper.ComputeTaskbarWidgetPlacement(
            taskbarLeftPx: 0, taskbarTopPx: 1548, taskbarRightPx: 2880, taskbarBottomPx: 1620,
            trayLeftPx: 2520, trayTopPx: 1548, trayRightPx: 2880, trayBottomPx: 1620,
            dpiScaleX: 1.5, dpiScaleY: 1.5,
            widgetWidthDip: 98, widgetHeightDip: 34, gapPx: 6);
        Assert.True(vis2);
        Assert.Equal((2520 - 6) / 1.5 - 98, left2, 1);
        Assert.Equal(1548 / 1.5 + (48 - 34) / 2.0, top2, 1);

        // Auto-hidden / collapsed taskbar (height = 2px) MUST return Visible = false
        var (visHidden, _, _) = NetworkFormatHelper.ComputeTaskbarWidgetPlacement(
            taskbarLeftPx: 0, taskbarTopPx: 1078, taskbarRightPx: 1920, taskbarBottomPx: 1080,
            trayLeftPx: 1680, trayTopPx: 1078, trayRightPx: 1920, trayBottomPx: 1080,
            dpiScaleX: 1.0, dpiScaleY: 1.0,
            widgetWidthDip: 98, widgetHeightDip: 34);
        Assert.False(visHidden);
    }

    [Fact]
    public void NetworkTrafficService_ExcludesNdisFilterInterfacesFromAllAdaptersSum()
    {
        // Physical Wi-Fi/Ethernet NIC (OperStatus=Up, Type=71, HW=true (0x01), Flt=false) -> INCLUDE
        Assert.True(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 71, flags: 0x01, hasAnyHardwareAdapter: true));

        // NDIS LightWeight Filter driver (WFP, QoS, Killer Bandwidth Control: HW=false, Flt=true (0x02)) -> EXCLUDE!
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 71, flags: 0x02, hasAnyHardwareAdapter: true));
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 71, flags: 0x03, hasAnyHardwareAdapter: true));

        // Virtual VPN / bridge adapter (HW=false, Flt=false) when real hardware NIC exists -> EXCLUDE from ALL sum so VPN packets aren't double-counted
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 6, flags: 0x00, hasAnyHardwareAdapter: true));
        // But in a VM with zero hardware NICs, allow non-filter adapter as fallback
        Assert.True(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 6, flags: 0x00, hasAnyHardwareAdapter: false));

        // Loopback (24), Tunnel (131), and Down (2) -> ALWAYS EXCLUDE
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 24, flags: 0x01, hasAnyHardwareAdapter: true));
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 1, ifType: 131, flags: 0x01, hasAnyHardwareAdapter: true));
        Assert.False(NetworkTrafficService.ShouldIncludeInAllAdapters(operStatus: 2, ifType: 71, flags: 0x01, hasAnyHardwareAdapter: true));
    }

    [Fact]
    public void SwapGuardService_ComputesRamCommitPagefileAndReserveBudgetAccurately()
    {
        const ulong gb = 1024UL * 1024UL * 1024UL;
        var snap = SwapGuardService.ComputeSnapshot(
            totalPhysBytes: 16 * gb,
            availPhysBytes: 4 * gb,
            totalCommitBytes: 32 * gb,
            availCommitBytes: 8 * gb,
            pagefileTotalBytes: 16 * gb,
            pagefileInUseBytes: 6 * gb);

        Assert.Equal(75.0, snap.PhysicalUsagePercent, 2);
        Assert.Equal(75.0, snap.CommitUsagePercent, 2);
        Assert.Equal(37.5, snap.PagefileUsagePercent, 2);
        Assert.Equal(12.0, snap.UsedPhysicalGb, 2);
        Assert.Equal(24.0, snap.UsedCommitGb, 2);
        Assert.Equal(6.0, snap.PagefileInUseGb, 2);

        // Enforce 2.5 GB safety reserve: 2.0 GB free => 0 budget!
        Assert.Equal(0UL, SwapGuardService.ComputeSafePrefetchBudgetBytes(2 * gb));
        Assert.Equal(0UL, SwapGuardService.ComputeSafePrefetchBudgetBytes(SwapGuardService.DefaultMinFreePhysicalReserveBytes));

        // 5.5 GB free => 3.0 GB budget (below 4 GB cap)
        ulong budget3Gb = SwapGuardService.ComputeSafePrefetchBudgetBytes(5UL * gb + 512UL * 1024UL * 1024UL);
        Assert.Equal(3 * gb, budget3Gb);

        // 12 GB free => clamped to 4 GB cap per pass
        ulong budgetCapped = SwapGuardService.ComputeSafePrefetchBudgetBytes(12 * gb);
        Assert.Equal(SwapGuardService.DefaultMaxPrefetchCapBytes, budgetCapped);

        // Live read-only smoke test on host
        var live = SwapGuardService.ReadLiveSnapshot();
        Assert.True(live.TotalPhysicalBytes > 0);
        Assert.InRange(live.PhysicalUsagePercent, 0.0, 100.0);
        Assert.InRange(live.CommitUsagePercent, 0.0, 100.0);
    }

    [Fact]
    public void SwapGuardService_ClampsFixedPagefilePolicyValuesSafely()
    {
        Assert.Equal(@"C:\pagefile.sys 4096 4096", SwapGuardService.BuildFixedPagingFileValue(1024, 2048));
        Assert.Equal(@"C:\pagefile.sys 8192 16384", SwapGuardService.BuildFixedPagingFileValue(8192, 16384));
        Assert.Equal(@"C:\pagefile.sys 16384 16384", SwapGuardService.BuildFixedPagingFileValue(16384, 8192));
        Assert.Equal(@"D:\pagefile.sys 32768 32768", SwapGuardService.BuildFixedPagingFileValue(99999, 99999, "d"));

        // Read-only live policy inspection
        var policy = SwapGuardService.GetPagefilePolicy();
        Assert.False(string.IsNullOrWhiteSpace(policy.CurrentSettingSummary));
    }

    [Fact]
    public void ProcessRamCapService_EnforcesSafeBoundsProtectsCriticalAppsAndRejectsSelfPid()
    {
        Assert.Equal(ProcessRamCapService.SafeMinCapMb, ProcessRamCapService.ClampCapMb(16));
        Assert.Equal(512, ProcessRamCapService.ClampCapMb(512));
        Assert.Equal(ProcessRamCapService.SafeMaxCapMb, ProcessRamCapService.ClampCapMb(999999));

        Assert.True(ProcessRamCapService.IsProtectedProcess("System"));
        Assert.True(ProcessRamCapService.IsProtectedProcess("csrss.exe"));
        Assert.True(ProcessRamCapService.IsProtectedProcess("lsass"));
        Assert.True(ProcessRamCapService.IsProtectedProcess("dwm"));
        Assert.True(ProcessRamCapService.IsProtectedProcess("EasyAntiCheat"));
        Assert.True(ProcessRamCapService.IsProtectedProcess("NOXToolkit.exe"));
        Assert.False(ProcessRamCapService.IsProtectedProcess("notepad"));
        Assert.False(ProcessRamCapService.IsProtectedProcess("brave.exe"));

        using var svc = new ProcessRamCapService();
        Assert.False(svc.ApplyCap(0, "System", 512).Success);
        Assert.False(svc.ApplyCap(Environment.ProcessId, "NOXToolkit", 512).Success);
        Assert.Equal(0, svc.ActiveCapCount);
        Assert.True(svc.ReleaseAllCaps().Success);
    }

    [Fact]
    public void GameFocusCoordinator_PersistsAndRecoversClosedAppsManifestSafely()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_FocusClose_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var coord = new GameFocusCoordinator(tempDir);
            coord.WriteRecoveryManifestForTest(new GameFocusRecoveryManifest
            {
                PausedServices = ["WSearch", "WinDefend"],
                ClosedApps =
                [
                    new ClosedAppRecoveryRecord("brave", @"C:\NonExistent\brave.exe", 950.5),
                    new ClosedAppRecoveryRecord("code", @"C:\NonExistent\code.exe", 640.0)
                ]
            });

            Assert.True(coord.RecoveryManifestExists);
            var (restoredServices, thawed) = coord.RecoverFromPreviousCrash(
                actuallyRestartServices: false,
                actuallyRelaunchApps: false);
            Assert.Equal(1, restoredServices); // WSearch allowed; WinDefend ignored
            Assert.Equal(0, thawed);
            Assert.False(coord.RecoveryManifestExists);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void GameBoostConfig_CloneCopiesSwapGuardSettingsAndListsIndependently()
    {
        var orig = new GameBoostConfig
        {
            ForceHighPerfGpuPreference = true,
            PullGameFromPagefile = true,
            ShutdownWslWhileGaming = true,
            CloseAndRelaunchSelectedApps = true,
            AutoCloseHeavySwapApps = true,
            AppsToCloseAndRelaunchWhileGaming = ["brave", "code"]
        };
        var clone = orig.Clone();
        clone.AppsToCloseAndRelaunchWhileGaming.Add("spotify");

        Assert.True(clone.ForceHighPerfGpuPreference);
        Assert.True(clone.PullGameFromPagefile);
        Assert.True(clone.ShutdownWslWhileGaming);
        Assert.True(clone.CloseAndRelaunchSelectedApps);
        Assert.True(clone.AutoCloseHeavySwapApps);
        Assert.Equal(2, orig.AppsToCloseAndRelaunchWhileGaming.Count);
        Assert.Equal(3, clone.AppsToCloseAndRelaunchWhileGaming.Count);

        // Verify DirectX GPU Preference merging preserves existing flags cleanly
        Assert.Equal("GpuPreference=2;", SwapGuardService.MergeHighPerfGpuPreferenceValue(null));
        Assert.Equal("GpuPreference=2;", SwapGuardService.MergeHighPerfGpuPreferenceValue("GpuPreference=1;"));
        Assert.Equal("SwapEffectUpgradeEnable=1;GpuPreference=2;",
            SwapGuardService.MergeHighPerfGpuPreferenceValue("SwapEffectUpgradeEnable=1;GpuPreference=0;"));
    }

    [Fact]
    public void NetworkAppActions_ExtractsServiceShortNameProtectsCoreServicesAndValidatesIpBlocks()
    {
        Assert.Equal("DoSvc", NetworkAppActionsService.ExtractPrimaryServiceShortName("Delivery Optimization (DoSvc)"));
        Assert.Equal("Dhcp", NetworkAppActionsService.ExtractPrimaryServiceShortName("DHCP Client (Dhcp) (+3 services)"));
        Assert.Equal("wuauserv", NetworkAppActionsService.ExtractPrimaryServiceShortName("Windows Update (wuauserv), BITS (BITS)"));
        Assert.Equal("BITS", NetworkAppActionsService.ExtractPrimaryServiceShortName("BITS"));

        // Noisy background services MUST be allowed to stop/firewall-block
        Assert.False(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("DoSvc"));
        Assert.False(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("BITS"));
        Assert.False(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("wuauserv"));
        Assert.False(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("DiagTrack"));
        Assert.False(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("WSearch"));

        // Core OS/firewall/network/audio/security services MUST remain protected
        Assert.True(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("mpssvc"));
        Assert.True(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("Dhcp"));
        Assert.True(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("WinDefend"));
        Assert.True(NetworkAppActionsService.IsServiceProtectedFromStopOrBlock("RpcSs"));

        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_NetAct_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var actions = new NetworkAppActionsService(tempDir);
            Assert.False(actions.ToggleFirewallBlockIp("127.0.0.1").Success);
            Assert.False(actions.ToggleFirewallBlockIp("::1").Success);
            Assert.False(actions.ToggleFirewallBlockIp("0.0.0.0").Success);
            Assert.False(actions.ToggleFirewallBlockIp("*").Success);
            Assert.False(actions.ToggleFirewallBlockIp("not-an-ip").Success);
            Assert.False(actions.ToggleFirewallBlockService("mpssvc", "Windows Firewall").Success);
            Assert.False(NetworkAppActionsService.StopWindowsServiceSafe("WinDefend").Success);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ProcessOriginResolver_InspectDetailedResolvesOwnerAccountAndCleanInitiator()
    {
        var resolver = new ProcessOriginResolver();
        var info = resolver.InspectDetailed(Environment.ProcessId);

        Assert.False(string.IsNullOrWhiteSpace(info.OwnerAccount));
        Assert.NotNull(info.IsElevated);
        Assert.DoesNotContain("PID ", info.InitiatedBySummary + ".exe");
        Assert.DoesNotContain(".exe.exe", info.InitiatedBySummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProcessActivityInspector_ClassifiesStoresAndExtractsInstallerOrMediaHints()
    {
        Assert.Contains("Microsoft Store", ProcessActivityInspector.ClassifyStorageSource(
            @"C:\Program Files\WindowsApps\Microsoft.MinecraftUWP_1.21\Minecraft.Windows.exe", "", "Microsoft"));
        Assert.Contains("Steam Library", ProcessActivityInspector.ClassifyStorageSource(
            @"D:\SteamLibrary\steamapps\common\CS2\cs2.exe", "", "Valve"));
        Assert.Contains("Windows Service Host", ProcessActivityInspector.ClassifyStorageSource(
            @"C:\Windows\System32\svchost.exe", "Delivery Optimization (DoSvc)", "Microsoft"));

        Assert.Contains("https://cdn.example.com/update.msix",
            ProcessActivityInspector.ExtractInstallOrMediaHintFromCommandLine(@"curl.exe -O https://cdn.example.com/update.msix"));
        Assert.Contains("setup_v2.msi",
            ProcessActivityInspector.ExtractInstallOrMediaHintFromCommandLine(@"msiexec.exe /i C:\Temp\setup_v2.msi /qn"));
        Assert.Contains("WinGet",
            ProcessActivityInspector.ExtractInstallOrMediaHintFromCommandLine(@"winget install --id Microsoft.PowerToys"));

        Assert.Equal("CN=Microsoft Windows, O=Microsoft Corporation",
            ProcessActivityInspector.ExtractConciseCertSubject("CN=Microsoft Windows, O=Microsoft Corporation, L=Redmond, S=Washington, C=US"));

        string svchostPath = Path.Combine(Environment.SystemDirectory, "svchost.exe");
        if (File.Exists(svchostPath))
        {
            string sig = ProcessActivityInspector.VerifyAuthenticodeSignature(svchostPath);
            Assert.Contains("Microsoft", sig, StringComparison.OrdinalIgnoreCase);
        }

        // Verify full "I Wanna Know More" forensic report layout renders SourceURL, Progress %, Connections & Identity Table
        var row = new PerAppTrafficRow(
            "svchost::DoSvc", "svchost — Delivery Optimization (DoSvc)", "svchost", svchostPath,
            "Delivery Optimization (DoSvc)", "Microsoft Corporation", "Windows Service: Delivery Optimization (DoSvc)",
            "Windows Service", 1_082_264, 0, 2_000_000, 0, 2_365_587_456, 0, 1000, DateTime.UtcNow, DateTime.UtcNow,
            [7112], false, false, 12);
        var detailed = new ProcessOriginInfo(
            7112, DateTime.Now.ToFileTime(), "svchost", svchostPath, "Microsoft Corporation", "Windows",
            "Delivery Optimization (DoSvc)", "Windows Service: Delivery Optimization (DoSvc)", "Windows Service",
            ["wininit (PID 924)", "services (PID 848)", "svchost (PID 7112)"],
            @"C:\Windows\System32\svchost.exe -k NetworkService -p",
            OwnerAccount: @"NT AUTHORITY\NETWORK SERVICE", IsElevated: true,
            ServiceStartupSummary: "Startup: Manual (On-Demand / Triggered)");
        var activity = new ProcessActivityReport(
            "Windows Service Host — Delivery Optimization (DoSvc)",
            "Windows Package Manager",
            "Background Windows Service (DoSvc)",
            "Downloading (Foreground)",
            "Disk I/O: 3.10 GB written",
            [],
            [new ActiveDownloadInfo(
                "https://developer.download.nvidia.com/compute/cuda/13.5.1/local_installers/cuda_13.5.1_windows_x86_64.exe",
                "Windows Package Manager", "Downloading", "Foreground", "Simple",
                2_365_587_456, 2_844_760_624, 83.2, 0, 0, "abc123")]);
        var metrics = new ProcessForensicMetrics(7112, 0, 28.7, 11.7, 88.88, 18, 482, 4500, 3_100_620_444, "Valid — CN=Microsoft Windows, O=Microsoft Corporation");
        string report = ProcessActivityInspector.FormatFullForensicReport(
            row, detailed, activity, metrics,
            ["2.19.124.150:443 (a2-19-124-150.deploy.static.akamaitechnologies.com) × 2"],
            establishedTcpCount: 3,
            totalSystemDownBps: 1_200_000);

        Assert.Contains("cuda_13.5.1_windows_x86_64.exe", report);
        Assert.Contains("~83.2%", report);
        Assert.Contains("direct HTTP only", report);
        Assert.Contains("a2-19-124-150.deploy.static.akamaitechnologies.com", report);
        Assert.Contains("Valid — CN=Microsoft Windows, O=Microsoft Corporation", report);
        Assert.Contains("88.88s total CPU · 18 threads · 482 handles", report);
        Assert.Contains("3.10 GB written", report);
    }

    [Fact]
    public void NetworkPersistence_CarriesOverSessionPerAppAndHourlyDailyWeeklyMonthlyConnections()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"NOXToolkit_NetPersist_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cfg = new NetworkMonitorConfig();
            var t1 = new DateTime(2026, 12, 21, 14, 15, 0); // Monday
            var t2 = new DateTime(2026, 12, 21, 15, 10, 0); // Same day, next hour
            var t3 = new DateTime(2026, 12, 22, 10, 0, 0);  // Tuesday (same week)
            var t4 = new DateTime(2026, 12, 28, 9, 0, 0);   // Next Monday (different week!)

            using (var traffic = new NetworkTrafficService(tempDir, cfg, startBackgroundLoop: false))
            {
                traffic.ApplyDelta(5_000_000, 1_000_000, 2.0, t1);
                traffic.RecordConnectionEvent(t1, 12);
                traffic.ApplyDelta(3_000_000, 500_000, 1.0, t2);
                traffic.RecordConnectionEvent(t2, 8);
                traffic.ApplyDelta(4_000_000, 1_000_000, 2.0, t3);
                traffic.RecordConnectionEvent(t3, 5);
                traffic.ApplyDelta(2_000_000, 500_000, 1.0, t4);
                traffic.RecordConnectionEvent(t4, 3);
                traffic.Flush();
            }

            // Reopen from disk — Session, Peaks, Hourly, Daily, Weekly & Monthly MUST carry over!
            using (var reloaded = new NetworkTrafficService(tempDir, cfg, startBackgroundLoop: false))
            {
                var snap = reloaded.GetSnapshot();
                Assert.Equal(14_000_000L, snap.SessionDownloadBytes);
                Assert.Equal(3_000_000L, snap.SessionUploadBytes);
                Assert.True(snap.PeakDownloadBytesPerSec >= 3_000_000.0);

                var hourly = reloaded.GetUsageByPeriod(NetworkUsagePeriod.Hourly);
                Assert.Contains(hourly, h => h.PeriodKey == "2026-12-21 14" && h.DownloadBytes == 5_000_000L && h.ConnectionCount == 12);
                Assert.Contains(hourly, h => h.PeriodKey == "2026-12-21 15" && h.DownloadBytes == 3_000_000L && h.ConnectionCount == 8);

                var daily = reloaded.GetUsageByPeriod(NetworkUsagePeriod.Daily);
                Assert.Contains(daily, d => d.PeriodKey == "2026-12-21" && d.DownloadBytes == 8_000_000L && d.ConnectionCount == 20);

                var weekly = reloaded.GetUsageByPeriod(NetworkUsagePeriod.Weekly);
                Assert.Contains(weekly, w => w.PeriodKey == "2026-12-21" && w.DownloadBytes == 12_000_000L && w.ConnectionCount == 25);
                Assert.Contains(weekly, w => w.PeriodKey == "2026-12-28" && w.DownloadBytes == 2_000_000L && w.ConnectionCount == 3);

                var monthly = reloaded.GetUsageByPeriod(NetworkUsagePeriod.Monthly);
                Assert.Contains(monthly, m => m.PeriodKey == "2026-12" && m.DownloadBytes == 14_000_000L && m.ConnectionCount == 28);
            }

            // PerAppNetworkMonitor MUST persist per-app traffic & connections across close/reopen
            var fakeOrigin = new ProcessOriginInfo(500, 12345, "brave", @"C:\Program Files\Brave\brave.exe", "Brave", "Brave", "", "User (explorer.exe)", "User Launched", ["explorer", "brave"], "");
            using (var perApp = new PerAppNetworkMonitor(configDirectory: tempDir))
            {
                perApp.RecordTrafficEvent(500, 12_000_000, isUpload: false, isLoopback: false, DateTime.UtcNow, fakeOrigin);
                perApp.RecordConnectionEvent(500, isLoopback: false, DateTime.UtcNow, fakeOrigin);
                perApp.RecordConnectionEvent(500, isLoopback: false, DateTime.UtcNow, fakeOrigin);
                perApp.Flush();
            }

            using (var perAppReloaded = new PerAppNetworkMonitor(configDirectory: tempDir))
            {
                var rows = perAppReloaded.GetSnapshot();
                Assert.Single(rows);
                Assert.Equal(12_000_000L, rows[0].TotalDownloadBytes);
                Assert.Equal(2L, rows[0].ConnectionCount);

                // Accumulate more traffic on top of saved totals
                perAppReloaded.RecordTrafficEvent(500, 3_000_000, isUpload: false, isLoopback: false, DateTime.UtcNow, fakeOrigin);
                Assert.Equal(15_000_000L, perAppReloaded.GetSnapshot()[0].TotalDownloadBytes);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void CpuHogGuardService_ComputesCpuPercentProtectsCoreProcessesAndClonesConfig()
    {
        // 2 seconds of CPU time over 2 wall-clock seconds on an 8-thread CPU => 12.5%
        Assert.Equal(12.5, CpuHogGuardService.ComputeCpuPercent(20_000_000L, 2.0, 8), 2);
        Assert.Equal(0.0, CpuHogGuardService.ComputeCpuPercent(0L, 2.0, 8), 2);
        Assert.Equal(0.0, CpuHogGuardService.ComputeCpuPercent(10_000_000L, 0.0, 8), 2);

        Assert.Equal(System.Diagnostics.ProcessPriorityClass.BelowNormal, CpuHogGuardService.ParsePriorityClass("BelowNormal"));
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.Idle, CpuHogGuardService.ParsePriorityClass("idle"));
        Assert.Equal(System.Diagnostics.ProcessPriorityClass.High, CpuHogGuardService.ParsePriorityClass("High"));

        Assert.False(CpuHogGuardService.IsSafeRuleTarget("csrss"));
        Assert.False(CpuHogGuardService.IsSafeRuleTarget("EasyAntiCheat"));
        Assert.False(CpuHogGuardService.IsSafeRuleTarget("NOXToolkit.exe"));
        Assert.True(CpuHogGuardService.IsSafeRuleTarget("chrome.exe"));

        var cfg = new CpuHogGuardConfig
        {
            Enabled = false,
            CpuThresholdPercent = 30,
            DurationSeconds = 6,
            PerAppRules = [new ProcessCpuRule { ProcessName = "chrome", Priority = "BelowNormal", MaxCores = 4, EnableEcoMode = true }]
        };
        var clone = cfg.Clone();
        clone.PerAppRules.Add(new ProcessCpuRule { ProcessName = "msedge", Priority = "Idle", MaxCores = 2 });
        Assert.Single(cfg.PerAppRules);
        Assert.Equal(2, clone.PerAppRules.Count);

        // Disabled guard must have 0% work and return Disabled snapshot cleanly
        using var svc = new CpuHogGuardService();
        var snap = svc.EvaluateTick(0, 0, cfg, DateTime.UtcNow, manualTriggerNow: false);
        Assert.False(snap.IsEnabled);
        Assert.Equal(0, snap.ActiveThrottledCount);
    }

    private sealed class MockFanTuningProvider : IGpuTuningProvider
    {
        public int ManualSetCalls { get; private set; }
        public int AutoRestoreCalls { get; private set; }
        public bool ThrowOnManual { get; set; }

        public GpuCapabilities Capabilities { get; } = new(
            "Mock GPU", GpuVendor.Nvidia, true, false, false, false, true, false, false,
            50, 100, 60, 90, -100, 100, -100, 100, "Mock", "Mock Fan");

        public GpuTuningState? ReadCurrentState() => null;
        public TuningResult ApplyPowerLimit(int powerLimitPercent) => TuningResult.Fail("N/A");
        public TuningResult ApplyTempLimit(int tempLimitCelsius) => TuningResult.Fail("N/A");
        public TuningResult ApplyClockOffsets(int coreOffsetMhz, int memoryOffsetMhz) => TuningResult.Fail("N/A");
        public TuningResult ApplyUndervoltCapMv(int maxVoltageMv) => TuningResult.Fail("N/A");
        public TuningResult ClearUndervoltCap() => TuningResult.Ok("OK");
        public TuningResult SetFanSpeed(int fanPercent)
        {
            if (ThrowOnManual) throw new InvalidOperationException("Simulated HID/NVAPI failure");
            ManualSetCalls++;
            return TuningResult.Ok("OK");
        }
        public TuningResult SetFanAuto() { AutoRestoreCalls++; return TuningResult.Ok("OK"); }
        public TuningResult ResetToDefaults() => TuningResult.Ok("OK");
        public void Dispose() { }
    }
}
