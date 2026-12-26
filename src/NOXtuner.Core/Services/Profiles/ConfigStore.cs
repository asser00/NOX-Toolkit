using System.Text.Json;
using System.Text.Json.Serialization;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Profiles;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _ioLock = new();

    public string ConfigDirectory { get; }
    public string SettingsFilePath { get; }
    public string BenchmarksDirectory { get; }

    public ConfigStore(string? baseDirectory = null)
    {
        ConfigDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "NOXtuner");
        SettingsFilePath = Path.Combine(ConfigDirectory, "settings.json");
        BenchmarksDirectory = Path.Combine(ConfigDirectory, "benchmarks");
    }

    public NOXtunerSettings Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(SettingsFilePath))
                {
                    return CreateDefaultSettings();
                }

                string json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<NOXtunerSettings>(json, JsonOptions);
                if (settings == null)
                {
                    return CreateDefaultSettings();
                }

                return Normalize(settings);
            }
            catch
            {
                return CreateDefaultSettings();
            }
        }
    }

    public void Save(NOXtunerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_ioLock)
        {
            WriteAtomicJson(SettingsFilePath, settings);
        }
    }

    public void ExportBundle(NOXtunerSettings settings, string filePath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        lock (_ioLock)
        {
            WriteAtomicJson(filePath, settings);
        }
    }

    private static void WriteAtomicJson(string targetPath, NOXtunerSettings settings)
    {
        string? parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, System.Text.Encoding.UTF8))
            {
                sw.Write(json);
                sw.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    public NOXtunerSettings? ImportBundle(string filePath)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(filePath)) return null;
                string json = File.ReadAllText(filePath);
                var imported = JsonSerializer.Deserialize<NOXtunerSettings>(json, JsonOptions);
                if (imported == null || imported.Profiles == null || !imported.Profiles.Any(p => p != null)) return null;
                Normalize(imported);
                WriteAtomicJson(SettingsFilePath, imported);
                return imported;
            }
            catch
            {
                return null;
            }
        }
    }

    internal static NOXtunerSettings Normalize(NOXtunerSettings settings)
    {
        settings.ThermalGuard ??= new ThermalGuardConfig();
        settings.ThermalGuard.ThresholdCelsius = Math.Clamp(settings.ThermalGuard.ThresholdCelsius, 65, 105);
        settings.ThermalGuard.DurationSeconds = Math.Clamp(settings.ThermalGuard.DurationSeconds, 1, 300);
        settings.ThermalGuard.ThrottleCpuPercent = Math.Clamp(settings.ThermalGuard.ThrottleCpuPercent, 30, 100);

        settings.RamCare ??= new RamCareConfig();
        settings.RamCare.AutoTrimThresholdPercent = Math.Clamp(settings.RamCare.AutoTrimThresholdPercent, 50, 95);
        settings.RamCare.ExcludedProcesses = (settings.RamCare.ExcludedProcesses ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        settings.GameBoost ??= new GameBoostConfig();
        settings.GameBoost.CustomGameProcesses = (settings.GameBoost.CustomGameProcesses ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.GameBoost.ExcludedBackgroundApps = (settings.GameBoost.ExcludedBackgroundApps ?? ["discord", "obs64", "obs", "streamlabs obs", "voicemeeter"])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        settings.GameBoost.AppsToFreezeWhileGaming = (settings.GameBoost.AppsToFreezeWhileGaming ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        settings.Network ??= new NetworkMonitorConfig();
        settings.Network.SelectedAdapterId = string.IsNullOrWhiteSpace(settings.Network.SelectedAdapterId)
            ? "ALL"
            : settings.Network.SelectedAdapterId.Trim();
        settings.Network.DailyCapGb = double.IsFinite(settings.Network.DailyCapGb)
            ? Math.Clamp(settings.Network.DailyCapGb, 0.1, 10_000.0)
            : 10.0;
        if (!double.IsFinite(settings.Network.FloatingPillX)) settings.Network.FloatingPillX = -1;
        if (!double.IsFinite(settings.Network.FloatingPillY)) settings.Network.FloatingPillY = -1;

        settings.DisplaySchedule ??= new DisplayScheduleConfig();
        settings.DisplaySchedule.NightStartHour = Math.Clamp(settings.DisplaySchedule.NightStartHour, 0, 23);
        settings.DisplaySchedule.DayStartHour = Math.Clamp(settings.DisplaySchedule.DayStartHour, 0, 23);
        settings.DisplaySchedule.NightProfileName = string.IsNullOrWhiteSpace(settings.DisplaySchedule.NightProfileName)
            ? "Night / Eye Care"
            : settings.DisplaySchedule.NightProfileName.Trim();
        settings.DisplaySchedule.DayProfileName = string.IsNullOrWhiteSpace(settings.DisplaySchedule.DayProfileName)
            ? "Standard / Stock"
            : settings.DisplaySchedule.DayProfileName.Trim();
        settings.DisplaySchedule.TargetDisplayId = string.IsNullOrWhiteSpace(settings.DisplaySchedule.TargetDisplayId)
            ? "ALL"
            : settings.DisplaySchedule.TargetDisplayId;

        if (settings.ComputerModes == null || settings.ComputerModes.Count == 0)
        {
            settings.ComputerModes = ComputerModePreset.CreateDefaultModes();
        }
        else
        {
            settings.ComputerModes.RemoveAll(m => m == null);
            if (settings.ComputerModes.Count == 0) settings.ComputerModes = ComputerModePreset.CreateDefaultModes();
            foreach (var m in settings.ComputerModes)
            {
                m.Id = string.IsNullOrWhiteSpace(m.Id) ? "mode" : m.Id.Trim();
                m.Name = string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name.Trim();
                m.CpuMaxPercent = Math.Clamp(m.CpuMaxPercent, 30, 100);
                m.BrightnessPercent = Math.Clamp(m.BrightnessPercent, 0, 100);
            }
        }
        if (string.IsNullOrWhiteSpace(settings.ActiveModeId) ||
            !settings.ComputerModes.Any(m => m.Id.Equals(settings.ActiveModeId, StringComparison.OrdinalIgnoreCase)))
        {
            settings.ActiveModeId = settings.ComputerModes.FirstOrDefault(m => m.Id.Equals("stock", StringComparison.OrdinalIgnoreCase))?.Id
                ?? settings.ComputerModes[0].Id;
        }

        if (settings.DisplayProfiles == null || settings.DisplayProfiles.Count == 0)
        {
            settings.DisplayProfiles = DisplayProfile.CreateDefaultProfiles();
        }
        else
        {
            settings.DisplayProfiles.RemoveAll(dp => dp == null);
            if (settings.DisplayProfiles.Count == 0)
            {
                settings.DisplayProfiles = DisplayProfile.CreateDefaultProfiles();
            }
            else
            {
                foreach (var dp in settings.DisplayProfiles) NormalizeDisplayProfile(dp);
            }
        }

        // Rebuild SavedScreenSettings with OrdinalIgnoreCase (System.Text.Json creates case-sensitive dictionaries)
        var normalizedScreens = new Dictionary<string, DisplayProfile>(StringComparer.OrdinalIgnoreCase);
        if (settings.SavedScreenSettings != null)
        {
            foreach (var kv in settings.SavedScreenSettings)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                {
                    NormalizeDisplayProfile(kv.Value);
                    normalizedScreens[kv.Key] = kv.Value;
                }
            }
        }
        settings.SavedScreenSettings = normalizedScreens;

        settings.Profiles ??= [];
        settings.Profiles.RemoveAll(p => p == null);
        if (settings.Profiles.Count == 0)
        {
            settings.Profiles.Add(new AppProfile { Name = "Default" });
        }

        foreach (var profile in settings.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Name)) profile.Name = "Profile";
            profile.AutoAttachProcessName ??= string.Empty;
            profile.Osd ??= new OsdConfig();
            NormalizeOsd(profile.Osd);
            profile.Tuning ??= new GpuTuningConfig();
            NormalizeGpuTuning(profile.Tuning);
            profile.System ??= new SystemControlConfig();
            profile.System.TargetBrightnessPercent = Math.Clamp(profile.System.TargetBrightnessPercent, 0, 100);
            profile.System.TargetCpuCapPercent = Math.Clamp(profile.System.TargetCpuCapPercent, 30, 100);
        }

        if (string.IsNullOrWhiteSpace(settings.ActiveProfileName) ||
            !settings.Profiles.Any(p => p.Name.Equals(settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase)))
        {
            settings.ActiveProfileName = settings.Profiles[0].Name;
        }

        return settings;
    }

    private static void NormalizeOsd(OsdConfig osd)
    {
        osd.FontFamilyName = string.IsNullOrWhiteSpace(osd.FontFamilyName) ? "Consolas" : osd.FontFamilyName.Trim();
        osd.FontWeightName = string.IsNullOrWhiteSpace(osd.FontWeightName) ? "Bold" : osd.FontWeightName.Trim();
        osd.FontSize = double.IsFinite(osd.FontSize) ? Math.Clamp(osd.FontSize, 8.0, 36.0) : 12.5;
        osd.LineSpacing = double.IsFinite(osd.LineSpacing) ? Math.Clamp(osd.LineSpacing, 0.0, 16.0) : 1.0;
        osd.PaddingSize = double.IsFinite(osd.PaddingSize) ? Math.Clamp(osd.PaddingSize, 0.0, 24.0) : 7.0;
        osd.CornerRadius = double.IsFinite(osd.CornerRadius) ? Math.Clamp(osd.CornerRadius, 0.0, 20.0) : 5.0;
        osd.BackgroundOpacity = double.IsFinite(osd.BackgroundOpacity) ? Math.Clamp(osd.BackgroundOpacity, 0.0, 1.0) : 0.62;
        osd.GraphWidth = double.IsFinite(osd.GraphWidth) ? Math.Clamp(osd.GraphWidth, 80.0, 400.0) : 185.0;
        osd.GraphHeight = double.IsFinite(osd.GraphHeight) ? Math.Clamp(osd.GraphHeight, 12.0, 80.0) : 24.0;
        osd.RefreshIntervalMs = Math.Clamp(osd.RefreshIntervalMs, 100, 5000);
        osd.MaxLines = Math.Max(0, osd.MaxLines);
        osd.MaxItemsPerLine = Math.Max(0, osd.MaxItemsPerLine);
        if (string.IsNullOrEmpty(osd.ItemSeparator)) osd.ItemSeparator = " | ";
        if (!double.IsFinite(osd.CustomX)) osd.CustomX = 24;
        if (!double.IsFinite(osd.CustomY)) osd.CustomY = 24;

        osd.AccentColorHex = SanitizeHex(osd.AccentColorHex, "#FF6B2B");
        osd.CpuColorHex = SanitizeHex(osd.CpuColorHex, "#38BDF8");
        osd.GpuColorHex = SanitizeHex(osd.GpuColorHex, "#34D399");
        osd.RamColorHex = SanitizeHex(osd.RamColorHex, "#FBBF24");
        osd.OtherColorHex = SanitizeHex(osd.OtherColorHex, "#CBD5E1");
        osd.TextColorHex = SanitizeHex(osd.TextColorHex, "#FFFFFF");
        osd.BackgroundColorHex = SanitizeHex(osd.BackgroundColorHex, "#0B0D12");

        osd.CustomLines ??= [];
        osd.CustomLines.RemoveAll(l => l == null);
        if (osd.CustomLines.Count == 0)
        {
            osd.CustomLines = OsdConfig.CreateDefaultLines(
                osd.AccentColorHex,
                osd.CpuColorHex,
                osd.GpuColorHex,
                osd.RamColorHex,
                osd.OtherColorHex);
        }
        else
        {
            foreach (var l in osd.CustomLines)
            {
                l.Items ??= [];
                l.Label ??= string.Empty;
                l.ColorHex = SanitizeHex(l.ColorHex, osd.TextColorHex);
            }
        }
    }

    private static string SanitizeHex(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string trimmed = hex.Trim();
        if (trimmed[0] != '#' || (trimmed.Length != 7 && trimmed.Length != 9)) return fallback;
        for (int i = 1; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return fallback;
        }
        return trimmed;
    }

    private static void NormalizeGpuTuning(GpuTuningConfig tuning)
    {
        tuning.PowerLimitPercent = Math.Clamp(tuning.PowerLimitPercent, 50, 150);
        tuning.TempLimitCelsius = Math.Clamp(tuning.TempLimitCelsius, 60, 92);
        tuning.CoreClockOffsetMhz = Math.Clamp(tuning.CoreClockOffsetMhz, -200, 200);
        tuning.MemoryClockOffsetMhz = Math.Clamp(tuning.MemoryClockOffsetMhz, -500, 600);
        tuning.MaxVoltageCapMv = Math.Clamp(tuning.MaxVoltageCapMv, 650, 975);
        tuning.FanHysteresisCelsius = Math.Clamp(tuning.FanHysteresisCelsius, 0, 15);

        var cleaned = (tuning.FanCurvePoints ?? [])
            .Where(p => p != null && double.IsFinite(p.TempCelsius))
            .Select(p => new FanCurvePoint(Math.Clamp(p.TempCelsius, 20, 105), Math.Clamp(p.FanPercent, 30, 100)))
            .ToList();
        tuning.FanCurvePoints = cleaned.Count > 0 ? cleaned : GpuTuningConfig.CreateDefaultFanCurve();
    }

    private static void NormalizeDisplayProfile(DisplayProfile dp)
    {
        dp.Name = string.IsNullOrWhiteSpace(dp.Name) ? "Standard" : dp.Name;
        dp.TargetDisplayId = string.IsNullOrWhiteSpace(dp.TargetDisplayId) ? "ALL" : dp.TargetDisplayId;
        dp.BrightnessPercent = Math.Clamp(dp.BrightnessPercent, 0, 100);
        dp.ContrastPercent = dp.ContrastPercent <= 0 ? 100 : Math.Clamp(dp.ContrastPercent, 50, 150);
        dp.WarmthPercent = Math.Clamp(dp.WarmthPercent, 0, 100);
        dp.Gamma = (!double.IsFinite(dp.Gamma) || dp.Gamma <= 0) ? 1.00 : Math.Clamp(dp.Gamma, 0.70, 1.50);
        dp.RedGainPercent = dp.RedGainPercent <= 0 ? 100 : Math.Clamp(dp.RedGainPercent, 50, 150);
        dp.GreenGainPercent = dp.GreenGainPercent <= 0 ? 100 : Math.Clamp(dp.GreenGainPercent, 50, 150);
        dp.BlueGainPercent = dp.BlueGainPercent <= 0 ? 100 : Math.Clamp(dp.BlueGainPercent, 50, 150);
        dp.BlackFloorPercent = Math.Clamp(dp.BlackFloorPercent, 0, 20);
        dp.ColorEnhancePercent = Math.Clamp(dp.ColorEnhancePercent, 0, 100);
        if (dp.PanelType != DisplayPanelType.Ips)
        {
            dp.IpsOledEmulationEnabled = false;
        }
    }

    private static NOXtunerSettings CreateDefaultSettings() => new()
    {
        ActiveProfileName = "Default",
        Profiles = [new AppProfile { Name = "Default" }]
    };
}
