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
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return CreateDefaultSettings();
            }

            string json = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<NOXtunerSettings>(json, JsonOptions);
            if (settings == null || settings.Profiles.Count == 0)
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

    public void Save(NOXtunerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(ConfigDirectory);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tempPath = SettingsFilePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }

    public void ExportBundle(NOXtunerSettings settings, string filePath)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string? parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(filePath, json);
    }

    public NOXtunerSettings? ImportBundle(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        string json = File.ReadAllText(filePath);
        var imported = JsonSerializer.Deserialize<NOXtunerSettings>(json, JsonOptions);
        if (imported == null || imported.Profiles.Count == 0) return null;
        Normalize(imported);
        Save(imported);
        return imported;
    }

    private static NOXtunerSettings Normalize(NOXtunerSettings settings)
    {
        settings.ThermalGuard ??= new ThermalGuardConfig();
        settings.RamCare ??= new RamCareConfig();
        settings.RamCare.AutoTrimThresholdPercent = Math.Clamp(settings.RamCare.AutoTrimThresholdPercent, 50, 95);
        settings.RamCare.ExcludedProcesses ??= [];
        settings.DisplaySchedule ??= new DisplayScheduleConfig();
        settings.DisplaySchedule.NightStartHour = Math.Clamp(settings.DisplaySchedule.NightStartHour, 0, 23);
        settings.DisplaySchedule.DayStartHour = Math.Clamp(settings.DisplaySchedule.DayStartHour, 0, 23);
        if (settings.ComputerModes == null || settings.ComputerModes.Count == 0)
        {
            settings.ComputerModes = ComputerModePreset.CreateDefaultModes();
        }
        if (settings.DisplayProfiles == null || settings.DisplayProfiles.Count == 0)
        {
            settings.DisplayProfiles = DisplayProfile.CreateDefaultProfiles();
        }
        else
        {
            foreach (var dp in settings.DisplayProfiles) NormalizeDisplayProfile(dp);
        }

        settings.SavedScreenSettings ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var dp in settings.SavedScreenSettings.Values)
        {
            if (dp != null) NormalizeDisplayProfile(dp);
        }

        foreach (var profile in settings.Profiles)
        {
            profile.Osd ??= new OsdConfig();
            profile.Tuning ??= new GpuTuningConfig();
            profile.System ??= new SystemControlConfig();
            if (profile.Osd.CustomLines == null || profile.Osd.CustomLines.Count == 0)
            {
                profile.Osd.CustomLines = OsdConfig.CreateDefaultLines(
                    profile.Osd.AccentColorHex,
                    profile.Osd.CpuColorHex,
                    profile.Osd.GpuColorHex,
                    profile.Osd.RamColorHex,
                    profile.Osd.OtherColorHex);
            }
        }

        return settings;
    }

    private static void NormalizeDisplayProfile(DisplayProfile dp)
    {
        if (dp.ContrastPercent <= 0) dp.ContrastPercent = 100;
        if (dp.Gamma <= 0) dp.Gamma = 1.00;
        if (dp.RedGainPercent <= 0) dp.RedGainPercent = 100;
        if (dp.GreenGainPercent <= 0) dp.GreenGainPercent = 100;
        if (dp.BlueGainPercent <= 0) dp.BlueGainPercent = 100;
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
