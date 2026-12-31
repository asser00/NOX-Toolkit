using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services;

public sealed record OsdRenderedRow(string Text, string ColorHex);

public sealed record OsdDisplayLines(
    string? FrameLine,
    string? CpuLine1,
    string? CpuLine2,
    string? GpuLine1,
    string? GpuLine2,
    string? RamLine,
    string? ProcessLine,
    string? FanLine,
    string? ClockLine,
    bool ShowGraph);

public static class OsdFormatter
{
    public static string GetMetricDisplayName(OsdMetricId id) => id switch
    {
        OsdMetricId.Fps => "FPS",
        OsdMetricId.OnePercentLow => "1% Low FPS",
        OsdMetricId.PointOnePercentLow => "0.1% Low FPS",
        OsdMetricId.FrameTimeMs => "Frame Time (ms)",
        OsdMetricId.CpuUsage => "CPU Usage (%)",
        OsdMetricId.CpuClock => "CPU Clock (MHz)",
        OsdMetricId.CpuTemp => "CPU Temp (°C)",
        OsdMetricId.CpuPower => "CPU Power (W)",
        OsdMetricId.GpuUsage => "GPU Usage (%)",
        OsdMetricId.GpuClock => "GPU Core Clock (MHz)",
        OsdMetricId.GpuTemp => "GPU Temp (°C)",
        OsdMetricId.GpuPower => "GPU Power (W)",
        OsdMetricId.GpuVoltage => "GPU Voltage (mV)",
        OsdMetricId.GpuVram => "GPU VRAM (MB)",
        OsdMetricId.GpuVramPercent => "GPU VRAM (%)",
        OsdMetricId.GpuMemClock => "GPU Mem Clock (MHz)",
        OsdMetricId.GpuFanPercent => "GPU Fan (%)",
        OsdMetricId.GpuFanRpm => "GPU Fan (RPM)",
        OsdMetricId.RamPercent => "RAM Usage (%)",
        OsdMetricId.RamGb => "RAM Used/Total (GB)",
        OsdMetricId.ProcessRam => "Active Process RAM (MB)",
        OsdMetricId.ProcessName => "Active Process Name",
        OsdMetricId.ClockTime => "Clock Time",
        OsdMetricId.NetworkPing => "Network Ping (ms)",
        OsdMetricId.NetworkJitter => "Network Jitter (ms)",
        OsdMetricId.NetworkDownload => "Network Down (MB/s)",
        OsdMetricId.NetworkUpload => "Network Up (MB/s)",
        OsdMetricId.NetworkSessionTotal => "Network Session Total",
        OsdMetricId.NetworkTodayTotal => "Network Today Total",
        OsdMetricId.NetworkTopApp => "Top Network App",
        OsdMetricId.SsdTemp => "SSD Temp (°C)",
        _ => id.ToString()
    };

    public static string? FormatMetric(OsdMetricId id, TelemetrySnapshot snapshot)
    {
        var f = snapshot.Frame;
        var c = snapshot.Cpu;
        var g = snapshot.Gpu;
        var r = snapshot.Ram;

        return id switch
        {
            OsdMetricId.Fps => f.Fps > 0 ? $"{f.Fps,3:F0} FPS" : "--- FPS",
            OsdMetricId.OnePercentLow => f.OnePercentLowFps > 0 ? $"1% {f.OnePercentLowFps:F0}" : "1% ---",
            OsdMetricId.PointOnePercentLow => f.PointOnePercentLowFps > 0 ? $"0.1% {f.PointOnePercentLowFps:F0}" : "0.1% ---",
            OsdMetricId.FrameTimeMs => f.FrameTimeMs > 0 ? $"{f.FrameTimeMs:F1} ms" : "--.- ms",

            OsdMetricId.CpuUsage => $"{c.UsagePercent,3:F0}%",
            OsdMetricId.CpuClock => c.ClockMhz > 0 ? $"{c.ClockMhz,4:F0} MHz" : "---- MHz",
            OsdMetricId.CpuTemp => c.HasTempSensor ? $"{c.TempCelsius,2:F0}°C" : "--°C",
            OsdMetricId.CpuPower => c.HasPowerSensor ? $"{c.PowerWatts,5:F1} W" : "--.- W",

            OsdMetricId.GpuUsage => $"{g.UsagePercent,3:F0}%",
            OsdMetricId.GpuClock => g.ClockMhz > 0 ? $"{g.ClockMhz,4:F0} MHz" : "---- MHz",
            OsdMetricId.GpuTemp => g.HasTempSensor ? $"{g.TempCelsius,2:F0}°C" : "--°C",
            OsdMetricId.GpuPower => g.HasPowerSensor ? $"{g.PowerWatts,5:F1} W" : "--.- W",
            OsdMetricId.GpuVoltage => g.HasVoltageSensor ? $"{g.VoltageMv} mV" : "--- mV",
            OsdMetricId.GpuVram => g.VramTotalMb > 0 ? $"VRAM {g.VramUsedMb:F0}/{g.VramTotalMb:F0} MB" : null,
            OsdMetricId.GpuVramPercent => g.VramTotalMb > 0
                ? $"{Math.Clamp(g.VramUsedMb / g.VramTotalMb * 100.0, 0, 100):F0}%"
                : null,
            OsdMetricId.GpuMemClock => g.MemoryClockMhz > 0 ? $"{g.MemoryClockMhz:F0} MHz" : "---- MHz",
            OsdMetricId.GpuFanPercent => g.HasFanSensor ? $"{g.FanPercent,3}%" : null,
            OsdMetricId.GpuFanRpm => g.FanRpm > 0 ? $"{g.FanRpm} RPM" : null,

            OsdMetricId.RamPercent => r.TotalGb > 0 ? $"{r.UsagePercent,3:F0}%" : null,
            OsdMetricId.RamGb => r.TotalGb > 0 ? $"{r.UsedGb:F1}/{r.TotalGb:F1} GB" : null,

            OsdMetricId.ProcessRam => r.ProcessRamMb > 0 ? $"{r.ProcessRamMb:F0} MB" : null,
            OsdMetricId.ProcessName => !string.IsNullOrWhiteSpace(f.TargetProcessName) ? f.TargetProcessName : null,
            OsdMetricId.ClockTime => (snapshot.TimestampUtc == DateTime.MinValue ? DateTime.UtcNow : snapshot.TimestampUtc).ToLocalTime().ToString("HH:mm:ss"),
            OsdMetricId.NetworkPing => snapshot.Network is { IsOnline: true, PingMs: >= 0 } ? $"PING {snapshot.Network.PingMs} ms" : "PING ---",
            OsdMetricId.NetworkJitter => snapshot.Network is { IsOnline: true } ? $"JIT {snapshot.Network.JitterMs} ms" : "JIT ---",
            OsdMetricId.NetworkDownload => snapshot.Network != null ? $"DN {snapshot.Network.DownloadMbPerSec:F1} MB/s" : "DN ---",
            OsdMetricId.NetworkUpload => snapshot.Network != null ? $"UP {snapshot.Network.UploadMbPerSec:F1} MB/s" : "UP ---",
            OsdMetricId.NetworkSessionTotal => snapshot.Network != null ? $"NET {NetworkFormatHelper.FormatBytes(snapshot.Network.SessionTotalBytes)}" : "NET ---",
            OsdMetricId.NetworkTodayTotal => snapshot.Network != null ? $"DAY {NetworkFormatHelper.FormatBytes(snapshot.Network.TodayTotalBytes)}" : "DAY ---",
            OsdMetricId.NetworkTopApp => snapshot.Network is { TopAppSummary.Length: > 0 } ? $"TOP {snapshot.Network.TopAppSummary}" : null,
            OsdMetricId.SsdTemp => snapshot.Storage is { HasTempSensor: true } st ? $"{st.TempCelsius,2:F0}°C" : "--°C",
            _ => null
        };
    }

    public static string GetThermalColorHex(double tempCelsius, string fallbackHex)
    {
        if (tempCelsius <= 0) return fallbackHex;
        if (tempCelsius < 70.0) return "#34D399"; // Cool (Green)
        if (tempCelsius < 82.0) return "#FBBF24"; // Warm (Amber)
        return "#F87171";                         // Hot (Red)
    }

    /// <summary>
    /// Renders custom OSD lines honoring MaxItemsPerLine (auto-wrapping), MaxLines (capping),
    /// ItemSeparator, dynamic thermal color thresholds, and HorizontalBar mode.
    /// </summary>
    public static IReadOnlyList<OsdRenderedRow> FormatRenderedRows(TelemetrySnapshot snapshot, OsdConfig config)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(config);

        var lines = config.CustomLines is { Count: > 0 }
            ? config.CustomLines
            : OsdConfig.CreateDefaultLines(config.AccentColorHex, config.CpuColorHex, config.GpuColorHex, config.RamColorHex, config.OtherColorHex);

        string sep = string.IsNullOrEmpty(config.ItemSeparator) ? " | " : config.ItemSeparator;
        int maxPerLine = Math.Max(0, config.MaxItemsPerLine);
        int maxLines = Math.Max(0, config.MaxLines);

        var rows = new List<OsdRenderedRow>(lines.Count);

        foreach (var line in lines)
        {
            if (maxLines > 0 && rows.Count >= maxLines) break;
            if (line?.Items == null || line.Items.Count == 0) continue;

            var values = new List<string>(line.Items.Count);
            double lineMaxTemp = 0;
            bool lineHasTemp = false;

            foreach (var metricId in line.Items)
            {
                string? formatted = FormatMetric(metricId, snapshot);
                if (!string.IsNullOrEmpty(formatted))
                {
                    values.Add(formatted);
                }

                if (metricId == OsdMetricId.CpuTemp && snapshot.Cpu.HasTempSensor)
                {
                    lineHasTemp = true;
                    lineMaxTemp = Math.Max(lineMaxTemp, snapshot.Cpu.TempCelsius);
                }
                else if (metricId == OsdMetricId.GpuTemp && snapshot.Gpu.HasTempSensor)
                {
                    lineHasTemp = true;
                    lineMaxTemp = Math.Max(lineMaxTemp, snapshot.Gpu.TempCelsius);
                }
                else if (metricId == OsdMetricId.SsdTemp && snapshot.Storage is { HasTempSensor: true } st)
                {
                    lineHasTemp = true;
                    lineMaxTemp = Math.Max(lineMaxTemp, st.TempCelsius);
                }
            }

            if (values.Count == 0) continue;

            string baseColor = string.IsNullOrWhiteSpace(line.ColorHex) ? config.TextColorHex : line.ColorHex;
            string rowColor = config.EnableDynamicTempColors && lineHasTemp
                ? GetThermalColorHex(lineMaxTemp, baseColor)
                : baseColor;

            string rawLabel = line.Label ?? string.Empty;
            bool hasVisibleLabel = !string.IsNullOrWhiteSpace(rawLabel);
            bool hasIndentOnly = rawLabel.Length > 0 && !hasVisibleLabel;
            string prefix = hasVisibleLabel
                ? $"{rawLabel,-4}{sep}"
                : hasIndentOnly
                    ? rawLabel
                    : string.Empty;
            string contPrefix = new string(' ', prefix.Length);

            int chunkSize = maxPerLine > 0 ? maxPerLine : values.Count;
            for (int i = 0; i < values.Count; i += chunkSize)
            {
                if (maxLines > 0 && rows.Count >= maxLines) break;
                int take = Math.Min(chunkSize, values.Count - i);
                string joined = string.Join(sep, values.GetRange(i, take));
                string text = i == 0 ? prefix + joined : contPrefix + joined;
                rows.Add(new OsdRenderedRow(text, rowColor));
            }
        }

        if (config.LayoutMode == OsdLayoutMode.HorizontalBar && rows.Count > 1)
        {
            string combined = string.Join("   •   ", rows.Select(r => r.Text.Trim()));
            return [new OsdRenderedRow(combined, config.TextColorHex)];
        }

        return rows;
    }

    public static (bool NeedCpu, bool NeedGpu, bool NeedRam, bool NeedProcessRam) GetRequiredSensors(OsdConfig config)
    {
        bool cpu = false, gpu = false, ram = false, proc = false;
        var lines = config.CustomLines is { Count: > 0 } ? config.CustomLines : OsdConfig.CreateDefaultLines();
        foreach (var line in lines)
        {
            if (line?.Items == null) continue;
            foreach (var m in line.Items)
            {
                switch (m)
                {
                    case OsdMetricId.CpuUsage or OsdMetricId.CpuClock or OsdMetricId.CpuTemp or OsdMetricId.CpuPower:
                        cpu = true;
                        break;
                    case OsdMetricId.GpuUsage or OsdMetricId.GpuClock or OsdMetricId.GpuTemp or OsdMetricId.GpuPower
                        or OsdMetricId.GpuVoltage or OsdMetricId.GpuVram or OsdMetricId.GpuVramPercent
                        or OsdMetricId.GpuMemClock or OsdMetricId.GpuFanPercent or OsdMetricId.GpuFanRpm:
                        gpu = true;
                        break;
                    case OsdMetricId.RamPercent or OsdMetricId.RamGb:
                        ram = true;
                        break;
                    case OsdMetricId.ProcessRam:
                        proc = true;
                        break;
                }
            }
        }
        return (cpu, gpu, ram, proc);
    }

    public static bool NeedsNetwork(OsdConfig config) =>
        NeedsNetworkPing(config) || NeedsNetworkSpeed(config);

    public static bool NeedsNetworkPing(OsdConfig config)
    {
        var lines = config.CustomLines is { Count: > 0 } ? config.CustomLines : OsdConfig.CreateDefaultLines();
        foreach (var line in lines)
        {
            if (line?.Items == null) continue;
            foreach (var m in line.Items)
            {
                if (m is OsdMetricId.NetworkPing or OsdMetricId.NetworkJitter)
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static bool NeedsNetworkSpeed(OsdConfig config)
    {
        var lines = config.CustomLines is { Count: > 0 } ? config.CustomLines : OsdConfig.CreateDefaultLines();
        foreach (var line in lines)
        {
            if (line?.Items == null) continue;
            foreach (var m in line.Items)
            {
                if (m is OsdMetricId.NetworkDownload or OsdMetricId.NetworkUpload
                    or OsdMetricId.NetworkSessionTotal or OsdMetricId.NetworkTodayTotal or OsdMetricId.NetworkTopApp)
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static OsdDisplayLines Format(TelemetrySnapshot snapshot, OsdConfig config)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(config);

        var (cpu1, cpu2) = FormatCpuLines(snapshot.Cpu, config);
        var (gpu1, gpu2) = FormatGpuLines(snapshot.Gpu, config);

        return new OsdDisplayLines(
            FormatFrameLine(snapshot.Frame, config),
            cpu1,
            cpu2,
            gpu1,
            gpu2,
            FormatRamLine(snapshot.Ram, config),
            FormatProcessLine(snapshot.Frame, snapshot.Ram, config),
            FormatFanLine(snapshot.Gpu, config),
            FormatClockLine(snapshot.TimestampUtc, config),
            config.ShowFrameTimeGraph);
    }

    public static string? FormatFrameLine(FrameMetrics frame, OsdConfig config)
    {
        var parts = new List<string>(4);
        if (config.ShowFps) parts.Add(frame.Fps > 0 ? $"{frame.Fps,3:F0} FPS" : "--- FPS");
        if (config.ShowOnePercentLow) parts.Add(frame.OnePercentLowFps > 0 ? $"1% {frame.OnePercentLowFps:F0}" : "1% ---");
        if (config.ShowPointOnePercentLow) parts.Add(frame.PointOnePercentLowFps > 0 ? $"0.1% {frame.PointOnePercentLowFps:F0}" : "0.1% ---");
        if (config.ShowFrameTimeMs) parts.Add(frame.FrameTimeMs > 0 ? $"{frame.FrameTimeMs:F1} ms" : "--.- ms");
        return parts.Count > 0 ? string.Join(" | ", parts) : null;
    }

    public static (string? Line1, string? Line2) FormatCpuLines(CpuMetrics cpu, OsdConfig config)
    {
        if (!config.ShowCpuLine) return (null, null);

        string? usage = config.ShowCpuUsage ? $"{cpu.UsagePercent,3:F0}%" : null;
        string? clock = config.ShowCpuClock ? (cpu.ClockMhz > 0 ? $"{cpu.ClockMhz,4:F0} MHz" : "---- MHz") : null;
        string? temp = config.ShowCpuTemp ? (cpu.HasTempSensor ? $"{cpu.TempCelsius,2:F0}°C" : "--°C") : null;
        string? power = config.ShowCpuPower ? (cpu.HasPowerSensor ? $"{cpu.PowerWatts,5:F1} W" : "--.- W") : null;

        if (!config.SplitCpuTwoLines)
        {
            var all = new List<string>(4);
            if (usage != null) all.Add(usage);
            if (clock != null) all.Add(clock);
            if (temp != null) all.Add(temp);
            if (power != null) all.Add(power);
            return (all.Count > 0 ? $"CPU | {string.Join(" | ", all)}" : null, null);
        }

        var row1 = new List<string>(2);
        if (usage != null) row1.Add(usage);
        if (clock != null) row1.Add(clock);

        var row2 = new List<string>(2);
        if (temp != null) row2.Add(temp);
        if (power != null) row2.Add(power);

        string? line1 = row1.Count > 0 ? $"CPU | {string.Join(" | ", row1)}" : null;
        string? line2 = row2.Count > 0
            ? (line1 != null ? $"      {string.Join(" | ", row2)}" : $"CPU | {string.Join(" | ", row2)}")
            : null;

        return (line1, line2);
    }

    public static (string? Line1, string? Line2) FormatGpuLines(GpuMetrics gpu, OsdConfig config)
    {
        if (!config.ShowGpuLine) return (null, null);

        var row1 = new List<string>(5);
        if (config.ShowGpuUsage) row1.Add($"{gpu.UsagePercent,3:F0}%");
        if (config.ShowGpuClock) row1.Add(gpu.ClockMhz > 0 ? $"{gpu.ClockMhz,4:F0} MHz" : "---- MHz");
        if (config.ShowGpuTemp) row1.Add(gpu.HasTempSensor ? $"{gpu.TempCelsius,2:F0}°C" : "--°C");
        if (config.ShowGpuPower) row1.Add(gpu.HasPowerSensor ? $"{gpu.PowerWatts,5:F1} W" : "--.- W");
        if (config.ShowGpuVoltage) row1.Add(gpu.HasVoltageSensor ? $"{gpu.VoltageMv} mV" : "--- mV");

        var sub = new List<string>(2);
        if (config.ShowGpuVram && gpu.VramTotalMb > 0)
        {
            if (config.ShowGpuVramPercent)
            {
                double pct = Math.Clamp(gpu.VramUsedMb / gpu.VramTotalMb * 100.0, 0, 100);
                sub.Add($"VRAM {gpu.VramUsedMb:F0}/{gpu.VramTotalMb:F0} MB ({pct:F0}%)");
            }
            else
            {
                sub.Add($"VRAM {gpu.VramUsedMb:F0}/{gpu.VramTotalMb:F0} MB");
            }
        }
        if (config.ShowGpuMemClock)
        {
            sub.Add(gpu.MemoryClockMhz > 0 ? $"{gpu.MemoryClockMhz:F0} MHz" : "---- MHz");
        }

        if (!config.SplitGpuTwoLines)
        {
            row1.AddRange(sub);
            return (row1.Count > 0 ? $"GPU | {string.Join(" | ", row1)}" : null, null);
        }

        string? line1 = row1.Count > 0 ? $"GPU | {string.Join(" | ", row1)}" : null;
        string? line2 = sub.Count > 0
            ? (line1 != null ? $"      {string.Join(" | ", sub)}" : $"GPU | {string.Join(" | ", sub)}")
            : null;

        return (line1, line2);
    }

    public static string? FormatRamLine(RamMetrics ram, OsdConfig config)
    {
        if (!config.ShowMemoryLine || ram.TotalGb <= 0) return null;
        var parts = new List<string>(2);
        if (config.ShowRamPercent) parts.Add($"{ram.UsagePercent,3:F0}%");
        if (config.ShowRam) parts.Add($"{ram.UsedGb:F1}/{ram.TotalGb:F1} GB");
        return parts.Count > 0 ? $"RAM | {string.Join(" | ", parts)}" : null;
    }

    public static string? FormatProcessLine(FrameMetrics frame, RamMetrics ram, OsdConfig config)
    {
        var parts = new List<string>(2);
        if (config.ShowProcessRam && ram.ProcessRamMb > 0) parts.Add($"{ram.ProcessRamMb:F0} MB");
        if (config.ShowProcessName && !string.IsNullOrWhiteSpace(frame.TargetProcessName)) parts.Add(frame.TargetProcessName);
        return parts.Count > 0 ? $"PROC| {string.Join(" | ", parts)}" : null;
    }

    public static string? FormatFanLine(GpuMetrics gpu, OsdConfig config)
    {
        var parts = new List<string>(2);
        if (config.ShowGpuFanPercent && gpu.HasFanSensor) parts.Add($"{gpu.FanPercent,3}%");
        if (config.ShowGpuFanRpm && gpu.FanRpm > 0) parts.Add($"{gpu.FanRpm} RPM");
        return parts.Count > 0 ? $"FAN | {string.Join(" | ", parts)}" : null;
    }

    public static string? FormatClockLine(DateTime timestampUtc, OsdConfig config)
    {
        if (!config.ShowClockTime) return null;
        var safeUtc = timestampUtc == DateTime.MinValue ? DateTime.UtcNow : timestampUtc;
        return $"TIME| {safeUtc.ToLocalTime():HH:mm:ss}";
    }
}
