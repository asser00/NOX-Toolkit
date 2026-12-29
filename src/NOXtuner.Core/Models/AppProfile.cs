namespace NOXtuner.Core.Models;

public sealed class SystemControlConfig
{
    public bool ApplyBrightnessOnSwitch { get; set; } = false;
    public int TargetBrightnessPercent { get; set; } = 85;
    public bool ApplyPowerPlanOnSwitch { get; set; } = false;
    public string TargetPowerPlanGuid { get; set; } = string.Empty;
    public bool ApplyDisplayProfileOnSwitch { get; set; } = false;
    public string TargetDisplayProfileName { get; set; } = string.Empty;
    public bool ApplyCpuCapOnSwitch { get; set; } = false;
    public int TargetCpuCapPercent { get; set; } = 100;

    public SystemControlConfig Clone() => new()
    {
        ApplyBrightnessOnSwitch = ApplyBrightnessOnSwitch,
        TargetBrightnessPercent = TargetBrightnessPercent,
        ApplyPowerPlanOnSwitch = ApplyPowerPlanOnSwitch,
        TargetPowerPlanGuid = TargetPowerPlanGuid,
        ApplyDisplayProfileOnSwitch = ApplyDisplayProfileOnSwitch,
        TargetDisplayProfileName = TargetDisplayProfileName,
        ApplyCpuCapOnSwitch = ApplyCpuCapOnSwitch,
        TargetCpuCapPercent = TargetCpuCapPercent
    };
}

public sealed class DisplayScheduleConfig
{
    public bool Enabled { get; set; } = false;
    public int NightStartHour { get; set; } = 21;
    public int DayStartHour { get; set; } = 7;
    public string NightProfileName { get; set; } = "Night / Eye Care";
    public string DayProfileName { get; set; } = "Standard / Stock";
    public string TargetDisplayId { get; set; } = "ALL";
}

public sealed class AppProfile
{
    public string Name { get; set; } = "Default";
    public string AutoAttachProcessName { get; set; } = string.Empty;
    public OsdConfig Osd { get; set; } = new();
    public GpuTuningConfig Tuning { get; set; } = new();
    public SystemControlConfig System { get; set; } = new();

    public AppProfile Clone() => new()
    {
        Name = Name ?? "Default",
        AutoAttachProcessName = AutoAttachProcessName ?? string.Empty,
        Osd = (Osd ?? new OsdConfig()).Clone(),
        Tuning = (Tuning ?? new GpuTuningConfig()).Clone(),
        System = (System ?? new SystemControlConfig()).Clone()
    };
}

public sealed class ThermalGuardConfig
{
    public bool Enabled { get; set; } = false;
    public int ThresholdCelsius { get; set; } = 88;
    public int DurationSeconds { get; set; } = 10;
    public bool AutoThrottleCpu { get; set; } = true;
    public int ThrottleCpuPercent { get; set; } = 85;
}

public sealed class ProcessCpuRule
{
    public string ProcessName { get; set; } = string.Empty;
    public string Priority { get; set; } = "BelowNormal"; // Idle, BelowNormal, Normal, AboveNormal, High
    public bool EnableEcoMode { get; set; } = true;
    public int MaxCores { get; set; } = 0; // 0 = All logical cores

    public ProcessCpuRule Clone() => new()
    {
        ProcessName = ProcessName ?? string.Empty,
        Priority = Priority ?? "BelowNormal",
        EnableEcoMode = EnableEcoMode,
        MaxCores = MaxCores
    };
}

public sealed class CpuHogGuardConfig
{
    public bool Enabled { get; set; } = false; // Triggerable on/off — 0% overhead when off
    public int CpuThresholdPercent { get; set; } = 25;
    public int DurationSeconds { get; set; } = 5;
    public bool UseEcoMode { get; set; } = true;
    public bool SkipForegroundApp { get; set; } = true;
    public bool AutoRestoreWhenCalm { get; set; } = true;
    public List<string> ExcludedApps { get; set; } = ["discord", "obs64", "obs", "streamlabs obs", "voicemeeter"];
    public List<ProcessCpuRule> PerAppRules { get; set; } = [];

    public CpuHogGuardConfig Clone() => new()
    {
        Enabled = Enabled,
        CpuThresholdPercent = CpuThresholdPercent,
        DurationSeconds = DurationSeconds,
        UseEcoMode = UseEcoMode,
        SkipForegroundApp = SkipForegroundApp,
        AutoRestoreWhenCalm = AutoRestoreWhenCalm,
        ExcludedApps = [.. (ExcludedApps ?? [])],
        PerAppRules = (PerAppRules ?? []).Where(r => r != null).Select(r => r.Clone()).ToList()
    };
}

public sealed class RamCareConfig
{
    public bool AutoTrimEnabled { get; set; } = false;
    public int AutoTrimThresholdPercent { get; set; } = 80;
    public bool CombinePagesOnAutoTrim { get; set; } = true;
    public bool AutoShutdownWslOnHighSwap { get; set; } = false;
    public List<string> ExcludedProcesses { get; set; } = [];
}

public sealed class GameBoostConfig
{
    public bool Enabled { get; set; } = true;
    public bool BoostGamePriority { get; set; } = true;
    public bool ThrottleBackgroundApps { get; set; } = true;
    public bool TrimBackgroundRam { get; set; } = true;
    public bool SwitchHighPerformancePower { get; set; } = true;
    public bool EnableHighResTimer { get; set; } = true;
    public bool AutoDetectFullscreenGames { get; set; } = true;

    // Level-2 Zero-Overhead Gaming Focus (100% Auto-Undone on Exit & Crash-Recovered)
    public bool SuspendHeavyNoxFeatures { get; set; } = true;
    public bool PauseWindowsSearch { get; set; } = true;
    public bool PauseUpdateTransfers { get; set; } = true; // BITS + DoSvc
    public bool PauseSysMain { get; set; } = false;
    public bool FreezeSelectedApps { get; set; } = false;
    public List<string> AppsToFreezeWhileGaming { get; set; } = [];

    // SwapGuard & McGameFocus Suite (v2.5.0)
    public bool ForceHighPerfGpuPreference { get; set; } = true;
    public bool PullGameFromPagefile { get; set; } = true;
    public bool ShutdownWslWhileGaming { get; set; } = false;
    public bool CloseAndRelaunchSelectedApps { get; set; } = false;
    public bool AutoCloseHeavySwapApps { get; set; } = false;
    public bool ActivateRustModeInGame { get; set; } = true;
    public List<string> AppsToCloseAndRelaunchWhileGaming { get; set; } = [];

    public List<string> CustomGameProcesses { get; set; } = [];
    public List<string> ExcludedBackgroundApps { get; set; } = ["discord", "obs64", "obs", "streamlabs obs", "voicemeeter"];

    public GameBoostConfig Clone() => new()
    {
        Enabled = Enabled,
        BoostGamePriority = BoostGamePriority,
        ThrottleBackgroundApps = ThrottleBackgroundApps,
        TrimBackgroundRam = TrimBackgroundRam,
        SwitchHighPerformancePower = SwitchHighPerformancePower,
        EnableHighResTimer = EnableHighResTimer,
        AutoDetectFullscreenGames = AutoDetectFullscreenGames,
        SuspendHeavyNoxFeatures = SuspendHeavyNoxFeatures,
        PauseWindowsSearch = PauseWindowsSearch,
        PauseUpdateTransfers = PauseUpdateTransfers,
        PauseSysMain = PauseSysMain,
        FreezeSelectedApps = FreezeSelectedApps,
        AppsToFreezeWhileGaming = [.. (AppsToFreezeWhileGaming ?? [])],
        ForceHighPerfGpuPreference = ForceHighPerfGpuPreference,
        PullGameFromPagefile = PullGameFromPagefile,
        ShutdownWslWhileGaming = ShutdownWslWhileGaming,
        CloseAndRelaunchSelectedApps = CloseAndRelaunchSelectedApps,
        AutoCloseHeavySwapApps = AutoCloseHeavySwapApps,
        ActivateRustModeInGame = ActivateRustModeInGame,
        AppsToCloseAndRelaunchWhileGaming = [.. (AppsToCloseAndRelaunchWhileGaming ?? [])],
        CustomGameProcesses = [.. (CustomGameProcesses ?? [])],
        ExcludedBackgroundApps = [.. (ExcludedBackgroundApps ?? [])]
    };
}

public sealed class FeatureFlagsConfig
{
    public bool EnableEtwFpsMonitor { get; set; } = true;
    public bool EnablePerAppNetworkEtw { get; set; } = true;
    public bool EnableAutoUpdateCheckOnStartup { get; set; } = true;
    public bool EnableAutoSelfRamTrim { get; set; } = true;
}

public sealed class NOXtunerSettings
{
    public string ActiveProfileName { get; set; } = "Default";
    public string ActiveModeId { get; set; } = "stock";
    public string ThemeId { get; set; } = "nox-ember";
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoStartOverlay { get; set; } = true;
    public bool RestoreAutoFanOnExit { get; set; } = true;
    public bool AutoRestoreScreenSettingsOnStartup { get; set; } = true;
    public FeatureFlagsConfig Features { get; set; } = new();
    public ThermalGuardConfig ThermalGuard { get; set; } = new();
    public RamCareConfig RamCare { get; set; } = new();
    public CpuHogGuardConfig CpuHogGuard { get; set; } = new();
    public GameBoostConfig GameBoost { get; set; } = new();
    public NetworkMonitorConfig Network { get; set; } = new();
    public DisplayScheduleConfig DisplaySchedule { get; set; } = new();
    public List<AppProfile> Profiles { get; set; } = [new AppProfile()];
    public List<ComputerModePreset> ComputerModes { get; set; } = ComputerModePreset.CreateDefaultModes();
    public List<DisplayProfile> DisplayProfiles { get; set; } = DisplayProfile.CreateDefaultProfiles();
    public Dictionary<string, DisplayProfile> SavedScreenSettings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
