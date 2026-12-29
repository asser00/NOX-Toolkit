using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record GameBoostStatus(
    bool IsBoosting,
    int ActiveGamePid,
    string ActiveGameName,
    int ThrottledBackgroundCount,
    double FreedRamMb,
    bool HighResTimerActive,
    bool PowerPlanBoosted,
    string Summary,
    int PausedServicesCount = 0,
    int FrozenAppsCount = 0,
    bool HeavyNoxSuspended = false,
    int ClosedAppsCount = 0,
    double PrefetchedGameMb = 0,
    bool RustModeActive = false)
{
    public static GameBoostStatus Idle(bool enabled) => new(
        IsBoosting: false,
        ActiveGamePid: 0,
        ActiveGameName: string.Empty,
        ThrottledBackgroundCount: 0,
        FreedRamMb: 0,
        HighResTimerActive: false,
        PowerPlanBoosted: false,
        Summary: enabled
            ? "Watching for games (Universal Intel / AMD / NVIDIA / Custom PC) — 0% idle overhead."
            : "Auto Game Boost paused.",
        PausedServicesCount: 0,
        FrozenAppsCount: 0,
        HeavyNoxSuspended: false,
        ClosedAppsCount: 0,
        PrefetchedGameMb: 0,
        RustModeActive: false);
}

/// <summary>
/// Universal Windows Auto Game Booster &amp; Resource Focus Engine (Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops &amp; custom PCs).
/// Automatically detects running games, dedicates CPU scheduler priority + P-cores (EcoQoS off) + High Performance power +
/// 1 ms system timer to the game, throttles noisy background user apps to BelowNormal + Efficiency Mode, trims idle RAM,
/// and cleanly restores 100% of system state the moment the game closes.
/// </summary>
public sealed class GameBoosterService : IDisposable
{
    private const double StableDetectSeconds = 2.0;
    private const double UnfocusedGraceSeconds = 15.0;

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformationAccess = 0x0200;
    private const int ProcessPowerThrottlingInfoClass = 4;
    private const int ProcessMemoryPriorityInfoClass = 0;
    private const int ProcessIoPriorityInfoClass = 33;
    private const uint MemoryPriorityVeryLow = 1;
    private const uint MemoryPriorityNormal = 5;
    private const int IoPriorityVeryLow = 0;
    private const int IoPriorityNormal = 2;
    private const int IoPriorityHigh = 3;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint MonitorDefaultToNearest = 2;

    private static readonly string[] GameLibraryPathMarkers =
    [
        @"\steamapps\common\",
        @"\epic games\",
        @"\riot games\",
        @"\xboxgames\",
        @"\gog galaxy\games\",
        @"\origin games\",
        @"\ea games\",
        @"\ubisoft game launcher\games\",
        @"\battle.net\",
        @"\rockstar games\",
        @"\minecraft\",
        @"\curseforge\instances\",
        @"\prism launcher\",
        @"\prismlauncher\",
        @"\multimc\",
        @"\polymc\",
        @"\atlauncher\",
        @"\modrinth\",
        @"\games\"
    ];

    private static readonly HashSet<string> LauncherAndHelperNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamwebhelper", "steamservice", "epicgameslauncher", "epicwebhelper",
        "riotclientservices", "riotclientux", "riotclientuxrender", "battle.net", "agent",
        "eadesktop", "eabackgroundservice", "origin", "upc", "ubisoftconnect", "gogclient",
        "galaxyclient", "polymc", "prismlauncher", "multimc", "curseforge", "overwolf",
        "overwolfbrowser", "xboxapp", "xboxpcapp", "rockstarservice", "launcher", "launcherpatcher",
        "crashhandler", "crashhandler64", "crashpad_handler", "unrealcefsubprocess", "cefprocess",
        "unitycrashhandler64", "unitycrashhandler32", "setup", "unins000", "updater"
    };

    private static readonly HashSet<string> KnownGameExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs2", "csgo", "valorant", "valorant-win64-shipping", "fortniteclient-win64-shipping",
        "r5apex", "gta5", "gta5_enhanced", "playgtav", "cyberpunk2077", "eldenring",
        "overwatch", "dota2", "league of legends", "cod", "modernwarfare", "blackops6",
        "bf2042", "bfv", "bf1", "bf4", "helldivers2", "tslgame", "rustclient", "destiny2",
        "minecraft.windows", "robloxplayerbeta", "genshinimpact", "starrail", "zenlesszonezero",
        "starfield", "bg3", "bg3_dx11", "witcher3", "rdr2", "escapefromtarkov",
        "palworld-win64-shipping", "rocketleague", "warframe.x64", "pathofexile", "pathofexile_x64",
        "pathofexilesteam", "diablo iv", "rainbowsix", "rainbowsix_vulkan", "hades", "hades2",
        "hollow_knight", "terraria", "stardew valley", "factorio", "satisfactory", "subnautica",
        "valheim", "dayz_x64", "arma3_x64", "squadgame", "marvel-win64-shipping", "deadlock",
        "wow", "wowclassic", "ffxiv_dx11", "lostark", "aces", "worldoftanks", "worldofwarships",
        "forzahorizon5", "assettocorsa", "acs", "beamng.drive.x64", "eurotrucks2", "amtrucks",
        "hl2", "portal2", "left4dead2", "tf_win64", "gmod", "payday2_win32_release", "payday3client-win64-shipping",
        "re4", "monsterhunterworld", "monsterhunterrise", "monsterhunterwilds", "sekiro",
        "darksoulsiii", "armoredcore6", "doom", "doometernalx64vk", "haloinfinite", "skyrimse",
        "fallout4", "nomanssky", "nms", "thefinals", "discovery", "pubg", "fc24", "fc25",
        "nba2k24", "nba2k25", "streetfighter6", "tekken8-win64-shipping"
    };

    private static readonly HashSet<string> NonGameProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "chrome", "msedge", "brave", "firefox", "opera", "opera_gx", "vivaldi", "waterfox",
        "code", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "sublime_text", "notepad", "notepad++",
        "vlc", "mpv", "potplayer", "potplayermini64", "mpc-hc64", "mpc-be64", "wmplayer", "video.ui",
        "obs64", "obs32", "obs", "streamlabs obs", "discord", "teams", "ms-teams", "zoom", "slack", "telegram", "whatsapp",
        "spotify", "itunes", "winword", "excel", "powerpnt", "onenote", "outlook", "acrobat", "acrord32",
        "photoshop", "illustrator", "afterfx", "adobe premiere pro", "resolve", "blender", "gimp-2.10",
        "mstsc", "anydesk", "teamviewer", "parsec", "taskmgr", "perfmon", "regedit", "mmc", "control",
        "powershell", "pwsh", "cmd", "windowsterminal", "conhost", "wt", "git-bash", "mintty",
        "noxtoolkit", "noxtuner.app", "dwm", "searchhost", "searchapp", "shellexperiencehost",
        "startmenuexperiencehost", "applicationframehost", "lockapp", "snippingtool", "screenclippinghost",
        "systemsettings", "textinputhost", "widgetservice", "widgets", "fileexplorer"
    };

    private static readonly HashSet<string> ProtectedBackgroundNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "winlogon", "dwm", "audiodg", "svchost", "explorer",
        "fontdrvhost", "sihost", "ctfmon", "Memory Compression", "SecurityHealthService",
        "MsMpEng", "NisSrv", "NOXToolkit", "NOXtuner.App", "WUDFHost", "dasHost",
        "taskhostw", "spoolsv", "conhost", "dllhost", "RuntimeBroker", "SearchIndexer",
        "WmiPrvSE", "NVDisplay.Container", "nvcontainer", "RadeonSoftware", "AMDRSServ",
        "atiesrxx", "atieclxx", "igfxCUIService", "igfxEM", "EasyAntiCheat", "EasyAntiCheat_EOS",
        "BEService", "BEDaisy", "vgc", "vgtray", "PnkBstrA", "PnkBstrB", "FaceItService",
        "FACEITClient", "steamservice", "GameBar", "GameBarPresenceWriter", "rtss", "RTSSHooksLoader64",
        "msiexec", "TrustedInstaller", "TiWorker", "lsaiso", "csrss"
    };

    private static readonly Guid UltimatePerfGuid = new("e9a4b022-d5df-448d-aa00-03f14749eb61");
    private static readonly Guid UltimatePerfAltGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    private static readonly Guid HighPerfGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private sealed record SavedProcessState(
        long CreationFileTime,
        ProcessPriorityClass? OriginalPriority,
        bool ModifiedEcoQos);

    private readonly object _lock = new();
    private readonly Func<bool>? _isThermalGuardThrottled;
    private readonly Dictionary<int, SavedProcessState> _throttledBackground = [];
    private int _activeGamePid;
    private string _activeGameName = string.Empty;
    private SavedProcessState? _activeGameSavedState;
    private Guid? _savedPowerPlanGuid;
    private Guid? _modifiedCpuPlanGuid;
    private bool _changedPowerPlan;
    private int? _savedCpuMaxPercentAc;
    private int? _savedCpuMaxPercentDc;
    private CpuBoostMode? _savedCpuBoostModeAc;
    private CpuBoostMode? _savedCpuBoostModeDc;
    private bool _changedCpuPolicy;
    private bool _highResTimerActive;
    private bool _powerPlanBoosted;
    private bool _isManualBoost;
    private double _lastFreedRamMb;
    private int _candidatePid;
    private DateTime _candidateSinceUtc;
    private DateTime? _unfocusedSinceUtc;
    private int _dismissedPid;
    private long _dismissedStartFileTime;
    private int _cachedPathPid;
    private long _cachedPathStartFileTime;
    private string? _cachedPathValue;
    private bool _disposed;
    private readonly GameFocusCoordinator _focusCoordinator;
    private GameBoostStatus _status = GameBoostStatus.Idle(enabled: true);

    public GameFocusCoordinator FocusCoordinator => _focusCoordinator;

    public GameBoosterService(Func<bool>? isThermalGuardThrottled = null, string? configDirectory = null)
    {
        _isThermalGuardThrottled = isThermalGuardThrottled;
        _focusCoordinator = new GameFocusCoordinator(configDirectory);
    }

    private bool IsThermalGuardActive(bool explicitFlag) =>
        explicitFlag || (_isThermalGuardThrottled?.Invoke() == true);

    public GameBoostStatus Status
    {
        get
        {
            lock (_lock) return _status;
        }
    }

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    public static bool IsNonGameApp(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return string.IsNullOrEmpty(norm) || NonGameProcessNames.Contains(norm) || LauncherAndHelperNames.Contains(norm);
    }

    public static bool IsProtectedBackgroundProcess(string? processName)
    {
        string norm = NormalizeProcessName(processName);
        return string.IsNullOrEmpty(norm) || ProtectedBackgroundNames.Contains(norm);
    }

    public static bool IsKnownGameExecutable(string? processName, string? executablePath, IEnumerable<string>? customGames = null)
    {
        string norm = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(norm)) return false;

        if (customGames != null)
        {
            foreach (var g in customGames)
            {
                if (!string.IsNullOrWhiteSpace(g) &&
                    NormalizeProcessName(g).Equals(norm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (IsNonGameApp(norm) || IsProtectedBackgroundProcess(norm))
        {
            return false;
        }

        if (KnownGameExecutables.Contains(norm))
        {
            return true;
        }

        if (norm.EndsWith("-win64-shipping", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith("-win64-test", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            foreach (var marker in GameLibraryPathMarkers)
            {
                if (executablePath.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool ShouldDetectAsGame(
        string? processName,
        string? executablePath,
        bool isFullscreen,
        double activeFps,
        GameBoostConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        string norm = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(norm)) return false;

        // Java games (e.g. Minecraft via javaw): require either custom match, Minecraft/launcher path, or fullscreen 3D rendering
        if (norm.Equals("javaw", StringComparison.OrdinalIgnoreCase) || norm.Equals("java", StringComparison.OrdinalIgnoreCase))
        {
            var customList = config.CustomGameProcesses ?? [];
            bool customMatched = customList.Any(g => NormalizeProcessName(g).Equals(norm, StringComparison.OrdinalIgnoreCase));
            bool isMcPath = !string.IsNullOrWhiteSpace(executablePath) &&
                (executablePath.Contains("minecraft", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains("polymc", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains("prism", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains("curseforge", StringComparison.OrdinalIgnoreCase) ||
                 executablePath.Contains("modrinth", StringComparison.OrdinalIgnoreCase));
            return customMatched
                || (isMcPath && (activeFps >= 10.0 || isFullscreen))
                || (config.AutoDetectFullscreenGames && isFullscreen && activeFps >= 15.0);
        }

        if (IsKnownGameExecutable(norm, executablePath, config.CustomGameProcesses ?? []))
        {
            return true;
        }

        if (config.AutoDetectFullscreenGames && isFullscreen && activeFps >= 15.0 &&
            !IsNonGameApp(norm) && !IsProtectedBackgroundProcess(norm))
        {
            return true;
        }

        return false;
    }

    public static PowerPlanInfo? SelectBestGamingPowerPlan(IReadOnlyList<PowerPlanInfo> plans)
    {
        if (plans == null || plans.Count == 0) return null;

        // Match invariant Windows power plan GUIDs first (works on ALL Windows locales), then localized/vendor names
        return plans.FirstOrDefault(p => p.Guid == UltimatePerfAltGuid || p.Guid == UltimatePerfGuid)
            ?? plans.FirstOrDefault(p => p.Name.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(p => p.Name.Contains("Ryzen High Performance", StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(p => p.Guid == HighPerfGuid)
            ?? plans.FirstOrDefault(p => p.Name.Contains("High Performance", StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(p => p.Guid == BalancedGuid)
            ?? plans.FirstOrDefault(p => p.Name.Contains("Balanced", StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<(int Pid, string Name, double WorkingSetMb)> GetBoostableRunningProcesses(int maxCount = 25)
    {
        int selfPid = Environment.ProcessId;
        var list = new List<(int Pid, string Name, double WorkingSetMb)>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == selfPid || proc.SessionId == 0) continue;
                string name = NormalizeProcessName(proc.ProcessName);
                if (IsProtectedBackgroundProcess(name)) continue;
                double mb = proc.WorkingSet64 / (1024.0 * 1024.0);
                list.Add((proc.Id, name, mb));
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return list
            .OrderByDescending(p => p.WorkingSetMb)
            .Take(Math.Clamp(maxCount, 1, 60))
            .ToList();
    }

    /// <summary>
    /// Called periodically from the background telemetry loop (never blocks UI thread).
    /// Detects games, engages boost after a short stability check, and restores automatically on exit.
    /// </summary>
    public GameBoostStatus EvaluateTick(
        int foregroundPid,
        string foregroundProcessName,
        double activeFps,
        GameBoostConfig config,
        DateTime nowUtc,
        bool thermalGuardThrottled = false)
    {
        bool tgActive = IsThermalGuardActive(thermalGuardThrottled);
        lock (_lock)
        {
            if (_disposed) return _status;

            // 1. If already boosting a game, verify it is still alive
            if (_activeGamePid != 0)
            {
                if (!IsProcessAlive(_activeGamePid, _activeGameSavedState?.CreationFileTime ?? 0))
                {
                    string finished = _activeGameName;
                    RestoreAllInternal($"Game '{finished}' closed — PC restored to normal.", enabled: config.Enabled, tgActive);
                    return _status;
                }

                // Manual boost stays active regardless of Auto-Boost toggle or window focus until process exits or user clicks Restore
                if (_isManualBoost)
                {
                    return _status;
                }

                if (!config.Enabled)
                {
                    RestoreAllInternal("Auto Game Boost paused — system restored.", enabled: false, tgActive);
                    return _status;
                }

                if (foregroundPid == _activeGamePid)
                {
                    _unfocusedSinceUtc = null;
                    return _status;
                }

                // Did the user switch directly to a DIFFERENT game (not previously dismissed)?
                if (foregroundPid > 4 && foregroundPid != Environment.ProcessId)
                {
                    bool isDismissed = _dismissedPid == foregroundPid &&
                        TryGetProcessStartFileTime(foregroundPid, out long switchStartFt) &&
                        switchStartFt == _dismissedStartFileTime;
                    if (!isDismissed)
                    {
                        string? fgPath = GetCachedProcessPath(foregroundPid);
                        bool fgFullscreen = IsForegroundWindowFullscreen(foregroundPid);
                        if (ShouldDetectAsGame(foregroundProcessName, fgPath, fgFullscreen, activeFps, config))
                        {
                            RestoreAllInternal("Switching game focus...", enabled: true, tgActive);
                            EngageBoostInternal(foregroundPid, foregroundProcessName, config, isManual: false, tgActive);
                            return _status;
                        }
                    }
                }

                // Grace period for brief Alt-Tabs so we don't thrash power plans
                _unfocusedSinceUtc ??= nowUtc;
                if ((nowUtc - _unfocusedSinceUtc.Value).TotalSeconds >= UnfocusedGraceSeconds)
                {
                    string pausedGame = _activeGameName;
                    RestoreAllInternal($"'{pausedGame}' backgrounded — PC restored to normal.", enabled: true, tgActive);
                }
                return _status;
            }

            if (!config.Enabled)
            {
                _candidatePid = 0;
                _unfocusedSinceUtc = null;
                _status = GameBoostStatus.Idle(enabled: false);
                return _status;
            }

            // 2. Idle: check whether the foreground process is a game
            if (foregroundPid <= 4 || foregroundPid == Environment.ProcessId)
            {
                _candidatePid = 0;
                _status = GameBoostStatus.Idle(enabled: true);
                return _status;
            }

            // Respect user's explicit "Restore Normal" for the currently running game instance
            if (_dismissedPid == foregroundPid &&
                TryGetProcessStartFileTime(foregroundPid, out long fgStartFt) &&
                fgStartFt == _dismissedStartFileTime)
            {
                _candidatePid = 0;
                return _status;
            }

            string? path = GetCachedProcessPath(foregroundPid);
            bool fullscreen = IsForegroundWindowFullscreen(foregroundPid);
            if (!ShouldDetectAsGame(foregroundProcessName, path, fullscreen, activeFps, config))
            {
                _candidatePid = 0;
                if (!_status.IsBoosting && _status.Summary.StartsWith("Auto Game Boost paused", StringComparison.Ordinal))
                {
                    _status = GameBoostStatus.Idle(enabled: true);
                }
                return _status;
            }

            if (_candidatePid != foregroundPid)
            {
                _candidatePid = foregroundPid;
                _candidateSinceUtc = nowUtc;
                return _status;
            }

            if ((nowUtc - _candidateSinceUtc).TotalSeconds >= StableDetectSeconds)
            {
                EngageBoostInternal(foregroundPid, foregroundProcessName, config, isManual: false, tgActive);
            }

            return _status;
        }
    }

    public GameBoostStatus ForceBoostProcess(int pid, string processName, GameBoostConfig config, bool thermalGuardThrottled = false)
    {
        bool tgActive = IsThermalGuardActive(thermalGuardThrottled);
        lock (_lock)
        {
            if (_disposed) return _status;
            if (pid <= 4 || pid == Environment.ProcessId || IsProtectedBackgroundProcess(processName))
            {
                return _status;
            }

            if (!IsProcessAlive(pid, 0))
            {
                _status = _status with { Summary = $"Process '{NormalizeProcessName(processName)}' is no longer running — click Refresh." };
                return _status;
            }

            if (_activeGamePid != 0)
            {
                RestoreAllInternal("Switching boost target...", enabled: config.Enabled, tgActive);
            }

            // User explicitly asked to boost this process — clear any previous dismissal
            _dismissedPid = 0;
            _dismissedStartFileTime = 0;
            EngageBoostInternal(pid, processName, config, isManual: true, tgActive);
            return _status;
        }
    }

    public GameBoostStatus RestoreNow(bool enabled = true, bool thermalGuardThrottled = false)
    {
        bool tgActive = IsThermalGuardActive(thermalGuardThrottled);
        lock (_lock)
        {
            if (_disposed) return _status;
            if (_activeGamePid != 0 && TryGetProcessStartFileTime(_activeGamePid, out long startFt))
            {
                // Suppress auto-reboosting this same game instance until it exits or user boosts manually
                _dismissedPid = _activeGamePid;
                _dismissedStartFileTime = startFt;
            }
            RestoreAllInternal("System restored to normal.", enabled, tgActive);
            return _status;
        }
    }

    private void EngageBoostInternal(int gamePid, string gameName, GameBoostConfig config, bool isManual, bool thermalGuardThrottled)
    {
        // Guard against race where the target game closed before boost engaged, and capture exact creation FILETIME
        if (!TryGetProcessStartFileTime(gamePid, out long gameCreationFt) || gameCreationFt == 0 || !IsProcessAlive(gamePid, gameCreationFt))
        {
            _candidatePid = 0;
            return;
        }

        string cleanName = string.IsNullOrWhiteSpace(gameName) ? $"PID {gamePid}" : NormalizeProcessName(gameName);
        var notes = new List<string>(5);

        // 1. Prioritize the game process + disable EcoQoS (keeps game on P-cores / max boost clocks)
        ProcessPriorityClass? savedGameOrigPrio = null;
        bool savedGameEco = false;
        if (config.BoostGamePriority)
        {
            try
            {
                using var gameProc = Process.GetProcessById(gamePid);
                if (gameProc.HasExited)
                {
                    _candidatePid = 0;
                    return;
                }

                ProcessPriorityClass? origPrio = null;
                try { origPrio = gameProc.PriorityClass; } catch { }

                bool prioSet = false;
                if (origPrio != ProcessPriorityClass.High && origPrio != ProcessPriorityClass.RealTime)
                {
                    try
                    {
                        gameProc.PriorityClass = ProcessPriorityClass.High;
                        prioSet = true;
                    }
                    catch { }
                }

                savedGameEco = SetProcessEcoQosVerified(gamePid, gameCreationFt, enableEcoMode: false);
                SetProcessMemoryAndIoPriority(gamePid, MemoryPriorityNormal, IoPriorityHigh);
                savedGameOrigPrio = prioSet ? origPrio : null;
                if (prioSet || origPrio is ProcessPriorityClass.High or ProcessPriorityClass.RealTime)
                {
                    notes.Add("High CPU+I/O Priority");
                }
            }
            catch
            {
                _candidatePid = 0;
                return;
            }
        }

        _activeGamePid = gamePid;
        _activeGameName = cleanName;
        _isManualBoost = isManual;
        _activeGameSavedState = new SavedProcessState(gameCreationFt, savedGameOrigPrio, savedGameEco);
        _unfocusedSinceUtc = null;
        _candidatePid = 0;

        // 1b. McGameFocus GPU Focus: register game exe for Windows High-Performance GPU (dGPU) + native Windows Game Mode
        if (config.ForceHighPerfGpuPreference)
        {
            try
            {
                string? gameExePath = GetCachedProcessPath(gamePid);
                if (SwapGuardService.EnsureHighPerformanceGpuAndGameMode(gameExePath))
                {
                    notes.Add("dGPU + Game Mode");
                }
            }
            catch { }
        }

        // Drop NOX Toolkit's own scheduler priority to BelowNormal while gaming so it never competes with game threads
        try
        {
            using var self = Process.GetCurrentProcess();
            if (self.PriorityClass == ProcessPriorityClass.Normal)
            {
                self.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
        }
        catch { }

        // 2. Switch to fastest available Windows Power Plan + unlock 100% CPU & Boost (NEVER bypass active Thermal Guard!)
        _powerPlanBoosted = false;
        _changedPowerPlan = false;
        _changedCpuPolicy = false;
        _modifiedCpuPlanGuid = null;
        if (config.SwitchHighPerformancePower)
        {
            if (thermalGuardThrottled)
            {
                notes.Add("Thermal Guard Active");
            }
            else
            {
                try
                {
                    _savedPowerPlanGuid = PowerPlanService.GetActivePlanGuid();
                    var bestPlan = SelectBestGamingPowerPlan(PowerPlanService.ListPowerPlans());
                    if (bestPlan != null && !bestPlan.IsActive)
                    {
                        if (PowerPlanService.SetActivePlan(bestPlan.Guid))
                        {
                            _changedPowerPlan = true;
                        }
                    }

                    Guid? activePlanNow = PowerPlanService.GetActivePlanGuid();
                    var cpuState = CpuPerformanceService.ReadCurrentState();
                    if (cpuState.IsReadable && activePlanNow.HasValue)
                    {
                        _modifiedCpuPlanGuid = activePlanNow.Value;
                        _savedCpuMaxPercentAc = cpuState.MaxPercentAc;
                        _savedCpuMaxPercentDc = cpuState.MaxPercentDc;
                        _savedCpuBoostModeAc = cpuState.BoostModeAc;
                        _savedCpuBoostModeDc = cpuState.BoostModeDc;

                        if (cpuState.MaxPercentAc < 100 || cpuState.MaxPercentDc < 100 ||
                            cpuState.BoostModeAc != CpuBoostMode.Aggressive)
                        {
                            _ = CpuPerformanceService.SetMaxProcessorPercent(100, applyToAc: true, applyToDc: false);
                            _ = CpuPerformanceService.SetBoostMode(CpuBoostMode.Aggressive, applyToAc: true, applyToDc: false);
                            _changedCpuPolicy = true;
                        }
                    }

                    _powerPlanBoosted = _changedPowerPlan || _changedCpuPolicy;
                    notes.Add(bestPlan != null ? bestPlan.Name : "100% CPU");
                }
                catch { }
            }
        }

        // 3. Raise Windows system timer resolution to 1 ms for tighter frame pacing & higher 1% lows
        if (config.EnableHighResTimer && !_highResTimerActive)
        {
            try
            {
                if (timeBeginPeriod(1) == 0)
                {
                    _highResTimerActive = true;
                    notes.Add("1ms Timer");
                }
            }
            catch { }
        }

        // 4. Throttle noisy background user apps (BelowNormal + Efficiency Mode) so CPU/L3 cache stays dedicated to the game
        var excludedList = config.ExcludedBackgroundApps ?? [];
        int throttledCount = 0;
        if (config.ThrottleBackgroundApps)
        {
            var excluded = new HashSet<string>(
                excludedList.Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                StringComparer.OrdinalIgnoreCase);
            excluded.Add(cleanName); // Never throttle sibling processes sharing the active game's name

            int selfPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    int pid = proc.Id;
                    if (pid <= 4 || pid == selfPid || pid == gamePid || proc.SessionId == 0)
                    {
                        continue;
                    }

                    string name = NormalizeProcessName(proc.ProcessName);
                    if (IsProtectedBackgroundProcess(name) || excluded.Contains(name))
                    {
                        continue;
                    }

                    if (!TryGetProcessStartFileTime(pid, out long bgCreationFt) || bgCreationFt == 0)
                    {
                        continue;
                    }

                    ProcessPriorityClass? origPrio = null;
                    bool modifiedPrio = false;
                    try
                    {
                        origPrio = proc.PriorityClass;
                        if (origPrio != ProcessPriorityClass.Idle && origPrio != ProcessPriorityClass.BelowNormal)
                        {
                            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
                            modifiedPrio = true;
                        }
                    }
                    catch { }

                    bool ecoSet = SetProcessEcoQosVerified(pid, bgCreationFt, enableEcoMode: true);
                    SetProcessMemoryAndIoPriority(pid, MemoryPriorityVeryLow, IoPriorityVeryLow);
                    if (modifiedPrio || ecoSet)
                    {
                        _throttledBackground[pid] = new SavedProcessState(bgCreationFt, modifiedPrio ? origPrio : null, ecoSet);
                        throttledCount++;
                    }
                }
                catch { }
                finally
                {
                    proc.Dispose();
                }
            }

            if (throttledCount > 0)
            {
                notes.Add($"{throttledCount} bg apps throttled");
            }
        }

        // 5. Optional WSL2 shutdown + Trim idle background RAM + Swap-Safe Page Combining
        _lastFreedRamMb = 0;
        if (config.ShutdownWslWhileGaming)
        {
            try
            {
                var wslRes = SwapGuardService.TryShutdownIdleWsl();
                if (wslRes.Ran && wslRes.Succeeded)
                {
                    notes.Add("WSL2 off");
                }
            }
            catch { }
        }

        if (config.TrimBackgroundRam)
        {
            try
            {
                var excluded = new HashSet<string>(
                    excludedList.Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)),
                    StringComparer.OrdinalIgnoreCase);
                excluded.Add(cleanName);
                var trim = MemoryOptimizerService.TrimBackgroundProcesses(excludeForegroundPid: gamePid, excludedProcessNames: excluded);
                _lastFreedRamMb = Math.Max(trim.FreedMb, trim.ProcessDeltaMb);

                // Swap-safe aggressive physical page combining + file cache flush + 3-pass standby purge (protects active game)
                var purge = SwapGuardService.RunSmartSwapPurge(gamePid, excluded);
                if (purge.Succeeded)
                {
                    _lastFreedRamMb += purge.CombinedMb + purge.StandbyFreedMb;
                }

                if (_lastFreedRamMb >= 1.0)
                {
                    notes.Add($"{_lastFreedRamMb:F0} MB RAM freed");
                }
            }
            catch { }
        }

        // 6. Level-2 Zero-Overhead Gaming Focus: pause safe running Windows services, close-and-relaunch or freeze selected heavy apps
        var focusRes = _focusCoordinator.Engage(gamePid, cleanName, config);
        if (focusRes.ClosedAppsFreedMb >= 1.0)
        {
            _lastFreedRamMb += focusRes.ClosedAppsFreedMb;
        }
        if (focusRes.PausedServiceCount > 0)
        {
            notes.Add($"{focusRes.PausedServiceCount} Win svc paused");
        }
        if (focusRes.ClosedAppCount > 0)
        {
            notes.Add($"{focusRes.ClosedAppCount} app(s) closed");
        }
        if (focusRes.FrozenAppCount > 0)
        {
            notes.Add($"{focusRes.FrozenAppCount} app(s) frozen");
        }
        if (config.SuspendHeavyNoxFeatures)
        {
            notes.Add("NOX Ultra-Lean");
        }

        // 7. SwapGuard: pull the active game's committed memory out of pagefile.sys into physical RAM (keeping >= 2.5 GB free!)
        double prefetchedGameMb = 0;
        if (config.PullGameFromPagefile)
        {
            try
            {
                var pf = SwapGuardService.TryPrefetchGameFromPagefile(gamePid);
                if (pf.Succeeded && pf.PrefetchedMb >= 1.0)
                {
                    prefetchedGameMb = pf.PrefetchedMb;
                    notes.Add($"Prefetched {prefetchedGameMb:F0} MB from swap");
                }
            }
            catch { }
        }

        // 8. Auto-Activate Native Rust Mode (~6 MB NOXAgent engine + aggressive .NET UI heap compaction)
        bool rustModeActive = false;
        if (config.ActivateRustModeInGame)
        {
            rustModeActive = TryEngageRustMode();
            if (rustModeActive)
            {
                notes.Add("Rust Mode Active");
            }
        }

        string detail = notes.Count > 0 ? string.Join("  •  ", notes) : "Focused";
        string modeTag = isManual ? "MANUAL BOOST" : "BOOSTING";
        _status = new GameBoostStatus(
            IsBoosting: true,
            ActiveGamePid: gamePid,
            ActiveGameName: cleanName,
            ThrottledBackgroundCount: throttledCount,
            FreedRamMb: _lastFreedRamMb,
            HighResTimerActive: _highResTimerActive,
            PowerPlanBoosted: _powerPlanBoosted,
            Summary: $"{modeTag}: {cleanName}  |  {detail}",
            PausedServicesCount: focusRes.PausedServiceCount,
            FrozenAppsCount: focusRes.FrozenAppCount,
            HeavyNoxSuspended: config.SuspendHeavyNoxFeatures,
            ClosedAppsCount: focusRes.ClosedAppCount,
            PrefetchedGameMb: prefetchedGameMb,
            RustModeActive: rustModeActive);
    }

    private bool _launchedRustAgentByBoost;

    public static string? FindCompanionBinary(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;
        string direct = Path.Combine(baseDir, fileName);
        if (File.Exists(direct)) return direct;

        // Dev-build fallback: walk up to repo root and check target/release
        try
        {
            var dir = new DirectoryInfo(baseDir);
            for (int i = 0; i < 6 && dir != null; i++)
            {
                string agentPath = Path.Combine(dir.FullName, "src", "NOXAgent", "target", "release", fileName);
                if (File.Exists(agentPath)) return agentPath;
                string rustUiPath = Path.Combine(dir.FullName, "src", "NOXToolkitRust", "target", "release", fileName);
                if (File.Exists(rustUiPath)) return rustUiPath;
                dir = dir.Parent;
            }
        }
        catch { }

        return null;
    }

    private bool TryEngageRustMode()
    {
        try
        {
            string? agentExe = FindCompanionBinary("NOXAgent.exe");
            bool alreadyRunning = Process.GetProcessesByName("NOXAgent").Length > 0;
            if (!alreadyRunning && !string.IsNullOrEmpty(agentExe))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = agentExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(agentExe) ?? AppContext.BaseDirectory
                };
                _ = Process.Start(psi);
                _launchedRustAgentByBoost = true;
            }

            // Aggressively compact .NET managed heap & trim working set while Rust engine runs
            MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true);
            return alreadyRunning || _launchedRustAgentByBoost;
        }
        catch
        {
            return false;
        }
    }

    private void TryDisengageRustMode()
    {
        if (!_launchedRustAgentByBoost) return;
        _launchedRustAgentByBoost = false;
        try
        {
            string? agentExe = FindCompanionBinary("NOXAgent.exe");
            if (!string.IsNullOrEmpty(agentExe))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = agentExe,
                    Arguments = "--exit",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(1500);
            }
        }
        catch { }
    }

    private void RestoreAllInternal(string reason, bool enabled, bool thermalGuardThrottled = false)
    {
        // 0. Disengage temporary Rust Mode agent & restore Level-2 Gaming Focus
        TryDisengageRustMode();
        try { _ = _focusCoordinator.RestoreAll(); } catch { }

        // Restore NOX Toolkit's own priority back to Normal when leaving Gaming Mode
        try
        {
            using var self = Process.GetCurrentProcess();
            if (self.PriorityClass == ProcessPriorityClass.BelowNormal)
            {
                self.PriorityClass = ProcessPriorityClass.Normal;
            }
        }
        catch { }

        // 1. Restore game priority & EcoQoS default
        if (_activeGamePid != 0 && _activeGameSavedState != null)
        {
            RestoreSingleProcess(_activeGamePid, _activeGameSavedState);
        }

        // 2. Restore all throttled background apps
        foreach (var kv in _throttledBackground)
        {
            RestoreSingleProcess(kv.Key, kv.Value);
        }
        _throttledBackground.Clear();

        // 3. Restore system timer resolution
        if (_highResTimerActive)
        {
            try { _ = timeEndPeriod(1); } catch { }
            _highResTimerActive = false;
        }

        // 4. Restore CPU policy on the EXACT modified plan FIRST, then switch back to the original power plan
        // (If Thermal Guard is currently throttling, preserve its safety cap and do NOT switch to an uncapped plan!)
        if (_powerPlanBoosted)
        {
            try
            {
                if (!thermalGuardThrottled)
                {
                    if (_changedCpuPolicy && _modifiedCpuPlanGuid.HasValue)
                    {
                        var curActive = PowerPlanService.GetActivePlanGuid();
                        if (curActive == _modifiedCpuPlanGuid.Value)
                        {
                            if (_savedCpuMaxPercentAc.HasValue)
                            {
                                _ = CpuPerformanceService.SetMaxProcessorPercent(_savedCpuMaxPercentAc.Value, applyToAc: true, applyToDc: false);
                            }
                            if (_savedCpuBoostModeAc.HasValue && (_savedCpuMaxPercentAc ?? 100) >= 100)
                            {
                                _ = CpuPerformanceService.SetBoostMode(_savedCpuBoostModeAc.Value, applyToAc: true, applyToDc: false);
                            }
                        }
                    }

                    if (_changedPowerPlan && _savedPowerPlanGuid.HasValue && _savedPowerPlanGuid.Value != Guid.Empty)
                    {
                        _ = PowerPlanService.SetActivePlan(_savedPowerPlanGuid.Value);
                    }
                }
            }
            catch { }
            _powerPlanBoosted = false;
            _changedPowerPlan = false;
            _changedCpuPolicy = false;
            _modifiedCpuPlanGuid = null;
            _savedPowerPlanGuid = null;
            _savedCpuMaxPercentAc = null;
            _savedCpuMaxPercentDc = null;
            _savedCpuBoostModeAc = null;
            _savedCpuBoostModeDc = null;
        }

        _activeGamePid = 0;
        _activeGameName = string.Empty;
        _isManualBoost = false;
        _activeGameSavedState = null;
        _lastFreedRamMb = 0;
        _unfocusedSinceUtc = null;
        _candidatePid = 0;

        _status = new GameBoostStatus(
            IsBoosting: false,
            ActiveGamePid: 0,
            ActiveGameName: string.Empty,
            ThrottledBackgroundCount: 0,
            FreedRamMb: 0,
            HighResTimerActive: false,
            PowerPlanBoosted: false,
            Summary: enabled ? reason : "Auto Game Boost paused.");
    }

    private static void RestoreSingleProcess(int pid, SavedProcessState state)
    {
        // Fail-closed PID-reuse guard: require exact matching CreationFileTime
        if (state.CreationFileTime == 0 || !TryGetProcessStartFileTime(pid, out long currentFt) || currentFt != state.CreationFileTime)
        {
            return;
        }

        try
        {
            if (state.OriginalPriority.HasValue)
            {
                using var proc = Process.GetProcessById(pid);
                if (TryGetProcessStartFileTime(pid, out long verifyFt) && verifyFt == state.CreationFileTime)
                {
                    try { proc.PriorityClass = state.OriginalPriority.Value; } catch { }
                }
            }

            if (state.ModifiedEcoQos)
            {
                _ = ResetProcessEcoQosVerified(pid, state.CreationFileTime);
            }

            // Restore Memory & I/O priority back to Normal on verified PID
            if (TryGetProcessStartFileTime(pid, out long verifyIoFt) && verifyIoFt == state.CreationFileTime)
            {
                SetProcessMemoryAndIoPriority(pid, MemoryPriorityNormal, IoPriorityNormal);
            }
        }
        catch
        {
            // Process already exited
        }
    }

    private static bool IsProcessAlive(int pid, long expectedCreationFileTime)
    {
        if (pid <= 4) return false;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (!GetExitCodeProcess(handle, out uint exitCode) || exitCode != StillActiveExitCode)
            {
                return false;
            }
            if (expectedCreationFileTime != 0)
            {
                if (!GetProcessTimes(handle, out long ft, out _, out _, out _) || ft != expectedCreationFileTime)
                {
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private string? GetCachedProcessPath(int pid)
    {
        TryGetProcessStartFileTime(pid, out long startFt);
        if (_cachedPathPid == pid && _cachedPathStartFileTime == startFt && startFt != 0)
        {
            return _cachedPathValue;
        }

        _cachedPathPid = pid;
        _cachedPathStartFileTime = startFt;
        _cachedPathValue = QueryProcessImagePath(pid);
        return _cachedPathValue;
    }

    private static bool TryGetProcessStartFileTime(int pid, out long creationFileTime)
    {
        creationFileTime = 0;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            return GetProcessTimes(handle, out creationFileTime, out _, out _, out _);
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private static string? QueryProcessImagePath(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(512);
            int cap = sb.Capacity;
            return QueryFullProcessImageName(handle, 0, sb, ref cap) ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private static bool IsForegroundWindowFullscreen(int expectedPid)
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return false;

            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if ((int)pid != expectedPid) return false;

            if (!GetWindowRect(hwnd, out Rect winRect)) return false;

            IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero) return false;

            var mi = new MonitorInfo { CbSize = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref mi)) return false;

            const int tol = 4;
            return winRect.Left <= mi.RcMonitor.Left + tol &&
                   winRect.Top <= mi.RcMonitor.Top + tol &&
                   winRect.Right >= mi.RcMonitor.Right - tol &&
                   winRect.Bottom >= mi.RcMonitor.Bottom - tol;
        }
        catch
        {
            return false;
        }
    }

    private const uint StillActiveExitCode = 259;

    private static bool SetProcessEcoQosVerified(int pid, long expectedCreationFt, bool enableEcoMode)
    {
        IntPtr handle = OpenProcess(ProcessSetInformationAccess | ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (expectedCreationFt != 0 && (!GetProcessTimes(handle, out long ft, out _, out _, out _) || ft != expectedCreationFt))
            {
                return false;
            }
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = enableEcoMode ? ProcessPowerThrottlingExecutionSpeed : 0u
            };
            return SetProcessInformation(handle, ProcessPowerThrottlingInfoClass, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    private static bool ResetProcessEcoQosVerified(int pid, long expectedCreationFt)
    {
        IntPtr handle = OpenProcess(ProcessSetInformationAccess | ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            if (expectedCreationFt != 0 && (!GetProcessTimes(handle, out long ft, out _, out _, out _) || ft != expectedCreationFt))
            {
                return false;
            }
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = 0u,
                StateMask = 0u
            };
            return SetProcessInformation(handle, ProcessPowerThrottlingInfoClass, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            return false;
        }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    public void Dispose()
    {
        bool tgActive = IsThermalGuardActive(false);
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_activeGamePid != 0 || _throttledBackground.Count > 0 || _highResTimerActive || _powerPlanBoosted)
            {
                RestoreAllInternal("NOX Toolkit closing — system restored.", enabled: false, tgActive);
            }
        }
    }

    private static void SetProcessMemoryAndIoPriority(int pid, uint memoryPriority, int ioPriority)
    {
        if (pid <= 4) return;
        IntPtr handle = OpenProcess(ProcessSetInformationAccess, false, pid);
        if (handle == IntPtr.Zero) return;
        try
        {
            var memInfo = new MemoryPriorityInformation { MemoryPriority = memoryPriority };
            _ = SetProcessMemoryPriority(handle, ProcessMemoryPriorityInfoClass, ref memInfo, Marshal.SizeOf<MemoryPriorityInformation>());
            _ = NtSetInformationProcess(handle, ProcessIoPriorityInfoClass, ref ioPriority, sizeof(int));
        }
        catch { }
        finally
        {
            _ = CloseHandle(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryPriorityInformation
    {
        public uint MemoryPriority;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int CbSize;
        public Rect RcMonitor;
        public Rect RcWork;
        public uint DwFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState processInformation, int processInformationSize);

    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessMemoryPriority(IntPtr hProcess, int processInformationClass, ref MemoryPriorityInformation processInformation, int processInformationSize);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr processHandle, int processInformationClass, ref int processInformation, int processInformationLength);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);
}
