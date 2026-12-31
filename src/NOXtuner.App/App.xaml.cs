using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NOXtuner.App.Interop;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services;
using NOXtuner.Core.Services.Diagnostics;
using NOXtuner.Core.Services.FrameTiming;
using NOXtuner.Core.Services.Hardware;
using NOXtuner.Core.Services.PcCare;
using NOXtuner.Core.Services.Profiles;
using NOXtuner.Core.Services.SystemControl;
using NOXtuner.Core.Services.Tuning;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace NOXtuner.App;

public partial class App : System.Windows.Application
{
    private const int HotkeyId = 9001;
    private const int QuickSwitcherHotkeyId = 9002;

    private SingleInstanceGuard? _singleInstance;
    private ConfigStore? _store;
    private ProfileManager? _profiles;
    private HardwareTelemetryService? _hardware;
    private EtwFrameRateMonitor? _etw;
    private NetworkPingService? _ping;
    private NetworkTrafficService? _networkTraffic;
    private PerAppNetworkMonitor? _perAppNetwork;
    private NetworkAppActionsService? _networkActions;
    private ThermalGuardService _thermalGuard = new();
    private DisplayScheduleService _displaySchedule = new();
    private DateTime _lastScheduleCheckUtc = DateTime.MinValue;
    private DateTime _lastAutoRamCheckUtc = DateTime.MinValue;
    private DateTime _lastAutoRamTrimUtc = DateTime.MinValue;
    private DateTime _lastCpuHogCheckUtc = DateTime.MinValue;
    private long _lastSelfTrimUtcTicks;
    private IGpuTuningProvider? _tuningProvider;
    private FanCurveController? _fanCurve;
    private CpuForceLimiterService? _cpuForceLimiter;
    private CpuHogGuardService? _cpuHogGuard;
    private ProcessRamCapService? _ramCapService;
    private GameBoosterService? _gameBooster;
    private bool _wasGameBoosting;
    private bool _gamingUltraLeanActive;
    private BenchmarkLogger? _benchmark;
    private OverlayWindow? _overlay;
    private NetworkPillWindow? _networkPill;
    private TaskbarNetworkWindow? _taskbarNetwork;
    private QuickSwitcherWindow? _quickSwitcher;
    private MainWindow? _mainWindow;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ContextMenuStrip? _trayMenu;
    private Drawing.Icon? _trayAppIcon;
    private DispatcherTimer? _pollTimer;
    private HwndSource? _hotkeySource;
    private double _lastGpuTempC;
    private string _lastAutoSwitchedProcess = string.Empty;
    private int? _preThermalGuardCpuCap;
    private Task? _inFlightSamplingTask;
    private int _pollInFlight;
    private int _crashCleanupOnce;
    private volatile bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            BestEffortRestoreFansOnCrash();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogCrash("AppDomainUnhandledException", ex);
            }
            BestEffortRestoreFansOnCrash();
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.IsPrimaryInstance)
        {
            _singleInstance.SignalExistingInstance();
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown(0);
            return;
        }
        _singleInstance.ActivationRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);

        _store = new ConfigStore();
        _profiles = new ProfileManager(_store);
        _hardware = new HardwareTelemetryService(deferHeavyInit: true);
        _etw = new EtwFrameRateMonitor();
        if (_profiles.Settings.Features.EnableEtwFpsMonitor)
        {
            _etw.Start();
        }
        _ping = new NetworkPingService();
        _networkTraffic = new NetworkTrafficService(_store.ConfigDirectory, _profiles.Settings.Network);
        _networkTraffic.DailyCapExceeded += (todayBytes, capGb) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_exiting) return;
                _trayIcon?.ShowBalloonTip(
                    4500,
                    "NOX Toolkit — Daily Data Cap Reached",
                    $"Today's network traffic reached {NetworkFormatHelper.FormatBytes(todayBytes)} (limit: {capGb:F1} GB).",
                    WinForms.ToolTipIcon.Warning);
            });
        };
        _perAppNetwork = new PerAppNetworkMonitor(
            originResolver: null,
            configDirectory: _store.ConfigDirectory,
            onConnectionEvent: localNow => _networkTraffic?.RecordConnectionEvent(localNow))
        {
            ExcludeLocalhost = _profiles.Settings.Network.ExcludeLocalhost
        };
        if (_profiles.Settings.Network.TrackPerAppInBackground && _profiles.Settings.Features.EnablePerAppNetworkEtw)
        {
            _perAppNetwork.Start();
        }
        _networkActions = new NetworkAppActionsService(_store.ConfigDirectory);

        _tuningProvider = CreateTuningProvider(_hardware.SharedNvml);
        _fanCurve = new FanCurveController(_tuningProvider, () => Volatile.Read(ref _lastGpuTempC));
        _cpuForceLimiter = new CpuForceLimiterService();
        _cpuHogGuard = new CpuHogGuardService();
        _ramCapService = new ProcessRamCapService();
        _gameBooster = new GameBoosterService(() => _thermalGuard.IsThrottled, _store.ConfigDirectory);
        _ = Task.Run(() => _gameBooster.FocusCoordinator.RecoverFromPreviousCrash());
        _benchmark = new BenchmarkLogger(_store.BenchmarksDirectory);

        _overlay = new OverlayWindow();
        _overlay.CustomPositionChanged += (x, y) => _mainWindow?.SyncCustomPosition(x, y);

        _networkPill = new NetworkPillWindow(
            onToggleUnits: () =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.UseBitsPerSecond = !_profiles.Settings.Network.UseBitsPerSecond;
                _profiles.Save();
                _mainWindow?.SyncNetworkConfigToUi();
            },
            onOpenNetworkTab: () =>
            {
                ShowMainWindow();
                _mainWindow?.OpenNetworkTab();
            },
            onHideRequested: () =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.ShowFloatingPill = false;
                _profiles.Save();
                _networkPill?.Hide();
                _mainWindow?.SyncNetworkConfigToUi();
            },
            onPositionChanged: (x, y) =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.FloatingPillX = x;
                _profiles.Settings.Network.FloatingPillY = y;
                _profiles.Save();
            });
        _networkPill.RestorePosition(_profiles.Settings.Network.FloatingPillX, _profiles.Settings.Network.FloatingPillY);
        if (_profiles.Settings.Network.ShowFloatingPill)
        {
            _networkPill.Show();
        }

        _taskbarNetwork = new TaskbarNetworkWindow(
            onToggleUnits: () =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.UseBitsPerSecond = !_profiles.Settings.Network.UseBitsPerSecond;
                _profiles.Save();
                _mainWindow?.SyncNetworkConfigToUi();
            },
            onToggleTotalScope: () =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.TaskbarTotalShowSession = !_profiles.Settings.Network.TaskbarTotalShowSession;
                _profiles.Save();
                _taskbarNetwork?.ApplyDisplayOptions(
                    _profiles.Settings.Network.ShowTaskbarTotalTraffic,
                    _profiles.Settings.Network.TaskbarTotalShowSession);
            },
            onToggleShowTotal: () =>
            {
                if (_profiles == null) return;
                _profiles.Settings.Network.ShowTaskbarTotalTraffic = !_profiles.Settings.Network.ShowTaskbarTotalTraffic;
                _profiles.Save();
                _taskbarNetwork?.ApplyDisplayOptions(
                    _profiles.Settings.Network.ShowTaskbarTotalTraffic,
                    _profiles.Settings.Network.TaskbarTotalShowSession);
            },
            onOpenNetworkTab: () =>
            {
                ShowMainWindow();
                _mainWindow?.OpenNetworkTab();
            },
            onHideRequested: () =>
            {
                SetTaskbarMonitorVisible(false);
                _mainWindow?.SyncNetworkConfigToUi();
            });
        _taskbarNetwork.ApplyDisplayOptions(
            _profiles.Settings.Network.ShowTaskbarTotalTraffic,
            _profiles.Settings.Network.TaskbarTotalShowSession);
        _taskbarNetwork.SetDesiredVisible(_profiles.Settings.Network.ShowTaskbarMonitor);

        SetupTrayIcon();
        SetupGlobalHotkey();

        _profiles.ActiveProfileChanged += p =>
        {
            if (_exiting) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_exiting) return;
                _mainWindow?.LoadActiveProfileIntoUi();
                UpdatePollInterval(p.Osd.RefreshIntervalMs);
                RegisterOsdHotkey(p.Osd);
                if (p.System.ApplyBrightnessOnSwitch)
                {
                    int targetBr = p.System.TargetBrightnessPercent;
                    _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(targetBr));
                }
                if (p.System.ApplyPowerPlanOnSwitch && !string.IsNullOrWhiteSpace(p.System.TargetPowerPlanGuid))
                {
                    string planGuid = p.System.TargetPowerPlanGuid;
                    _ = Task.Run(() => PowerPlanService.SetActivePlan(planGuid));
                }
                if (p.System.ApplyDisplayProfileOnSwitch && !string.IsNullOrWhiteSpace(p.System.TargetDisplayProfileName))
                {
                    var dp = _profiles.Settings.DisplayProfiles.FirstOrDefault(
                        d => d.Name.Equals(p.System.TargetDisplayProfileName, StringComparison.OrdinalIgnoreCase))?.Clone();
                    if (dp != null)
                    {
                        _ = Task.Run(() => ScreenBrightnessService.ApplyDisplayProfile(dp.TargetDisplayId, dp));
                    }
                }
                if (p.System.ApplyCpuCapOnSwitch)
                {
                    int targetCpu = p.System.TargetCpuCapPercent;
                    _ = Task.Run(() => CpuPerformanceService.SetMaxProcessorPercent(targetCpu));
                }
            });
        };

        ApplyOsd(_profiles.ActiveProfile.Osd, unlocked: !_profiles.ActiveProfile.Osd.ClickThrough);
        _fanCurve.UpdateConfig(_profiles.ActiveProfile.Tuning);

        // Auto-restore saved per-screen display settings off the UI thread so slow DDC/CI I2C doesn't stall startup
        if (_profiles.Settings.AutoRestoreScreenSettingsOnStartup && _profiles.Settings.SavedScreenSettings.Count > 0)
        {
            var savedScreens = _profiles.Settings.SavedScreenSettings
                .Select(kv => (Key: kv.Key, Profile: kv.Value.Clone()))
                .ToList();
            _ = Task.Run(() =>
            {
                foreach (var item in savedScreens)
                {
                    if (_exiting) break;
                    try { _ = ScreenBrightnessService.ApplyDisplayProfile(item.Key, item.Profile); } catch { }
                }
            });
        }

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized)
        {
            MemoryOptimizerService.TrimSelfWorkingSet();
        }
        else
        {
            ShowMainWindow();
        }

        // Background-safe fast polling timer (updates UI & overlay smoothly)
        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_profiles.ActiveProfile.Osd.RefreshIntervalMs, 100, 2000))
        };
        _pollTimer.Tick += (_, _) => PollTelemetryTick();
        _pollTimer.Start();

        // Initial immediate sample
        PollTelemetryTick();

        // Trim startup allocations once initialization settles so NOX Toolkit stays ~15–25 MB resident
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            if (!_exiting)
            {
                MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true);
                Interlocked.Exchange(ref _lastSelfTrimUtcTicks, DateTime.UtcNow.Ticks);
            }
        });

        // Optional silent background check for GitHub updates (shows What's New dialog if newer)
        if (_profiles.Settings.Features.EnableAutoUpdateCheckOnStartup)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(6000);
                if (_exiting) return;
                var ver = typeof(App).Assembly.GetName().Version;
                string current = ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "4.1.0";
                var check = await NOXtuner.Core.Services.Updates.AutoUpdateService.CheckForUpdateAsync(current, AppContext.BaseDirectory);
                if (!_exiting && check.UpdateAvailable && check.SelectedAsset != null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_exiting) return;
                        var dlg = new UpdateDialogWindow(check);
                        if (_mainWindow != null && _mainWindow.IsVisible) dlg.Owner = _mainWindow;
                        dlg.Show();
                    });
                }
            });
        }
    }

    private void SetTaskbarMonitorVisible(bool visible)
    {
        if (_taskbarNetwork == null || _profiles == null) return;
        _profiles.Settings.Network.ShowTaskbarMonitor = visible;
        _profiles.Save();

        bool allowNow = visible && !(_gamingUltraLeanActive && _profiles.Settings.Network.HideTaskbarMonitorWhileGaming);
        _taskbarNetwork.SetDesiredVisible(allowNow);
    }

    private void SetFloatingPillVisible(bool visible)
    {
        if (_networkPill == null || _profiles == null) return;
        _profiles.Settings.Network.ShowFloatingPill = visible;
        _profiles.Save();

        if (visible && !(_gamingUltraLeanActive && _profiles.Settings.Network.HideFloatingPillWhileGaming))
        {
            _networkPill.RestorePosition(_profiles.Settings.Network.FloatingPillX, _profiles.Settings.Network.FloatingPillY);
            if (!_networkPill.IsVisible) _networkPill.Show();
        }
        else if (!visible && _networkPill.IsVisible)
        {
            _networkPill.Hide();
        }
    }

    private void SyncGamingUltraLeanMode(bool active)
    {
        if (_profiles == null) return;
        if (active == _gamingUltraLeanActive) return;
        _gamingUltraLeanActive = active;

        if (active)
        {
            // Suspend heavy NOX features immediately for 0% in-game overhead
            _ = Task.Run(() => _perAppNetwork?.Pause());
            if (_profiles.Settings.Network.HideFloatingPillWhileGaming && _networkPill is { IsVisible: true })
            {
                _networkPill.Hide();
            }
            if (_profiles.Settings.Network.HideTaskbarMonitorWhileGaming)
            {
                _taskbarNetwork?.SetDesiredVisible(false);
            }
        }
        else
        {
            // 100% auto-restore NOX features when game closes
            if (_profiles.Settings.Network.TrackPerAppInBackground || _mainWindow?.IsNetworkTabActive == true)
            {
                _ = Task.Run(() => _perAppNetwork?.Start());
            }
            if (_profiles.Settings.Network.ShowFloatingPill && _networkPill is { IsVisible: false })
            {
                _networkPill.RestorePosition(_profiles.Settings.Network.FloatingPillX, _profiles.Settings.Network.FloatingPillY);
                _networkPill.Show();
            }
            if (_profiles.Settings.Network.ShowTaskbarMonitor)
            {
                _taskbarNetwork?.SetDesiredVisible(true);
            }
            if (_networkTraffic != null)
            {
                _networkTraffic.Paused = false;
            }
        }
    }

    private void ApplyOsd(OsdConfig config, bool unlocked)
    {
        _overlay?.ApplyConfig(config, unlocked);
        UpdatePollInterval(config.RefreshIntervalMs);
    }

    private void UpdatePollInterval(int intervalMs)
    {
        if (_pollTimer == null) return;
        var next = TimeSpan.FromMilliseconds(Math.Clamp(intervalMs, 100, 2000));
        if (_pollTimer.Interval != next)
        {
            _pollTimer.Interval = next;
        }
    }

    private void PollTelemetryTick()
    {
        if (_hardware == null || _etw == null || _profiles == null || _exiting) return;

        bool dashboardVisible = _mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized;
        bool benchmarkActive = _benchmark?.IsRecording == true;
        bool fanCurveEnabled = _fanCurve?.IsEnabled == true;
        bool thermalGuardEnabled = _profiles.Settings.ThermalGuard.Enabled || _thermalGuard.IsThrottled;
        bool scheduleEnabled = _profiles.Settings.DisplaySchedule.Enabled;
        bool autoRamEnabled = _profiles.Settings.RamCare.AutoTrimEnabled;
        bool cpuHogEnabled = _profiles.Settings.CpuHogGuard.Enabled;
        bool gameBoostEnabled = _profiles.Settings.GameBoost.Enabled || _gameBooster?.Status.IsBoosting == true;
        bool autoAttachActive = _profiles.Settings.Profiles.Any(p => !string.IsNullOrWhiteSpace(p.AutoAttachProcessName));
        bool pillVisible = _networkPill?.IsVisible == true;
        bool taskbarNetVisible = _profiles.Settings.Network.ShowTaskbarMonitor &&
            !(_gamingUltraLeanActive && _profiles.Settings.Network.HideTaskbarMonitorWhileGaming);
        var osd = _profiles.ActiveProfile.Osd;

        bool gamingUltraLean = _gameBooster?.Status.IsBoosting == true && _profiles.Settings.GameBoost.SuspendHeavyNoxFeatures;
        SyncGamingUltraLeanMode(gamingUltraLean);

        // Adaptive low-overhead cadence: 1000 ms for taskbar/pill speed only, 2000 ms when completely hidden
        if (dashboardVisible || osd.OverlayVisible || benchmarkActive)
        {
            UpdatePollInterval(osd.RefreshIntervalMs);
        }
        else if (pillVisible || taskbarNetVisible)
        {
            UpdatePollInterval(1000);
        }
        else
        {
            UpdatePollInterval(2000);
        }

        // Ultra-Lean Gaming Mode: keep Ping & total Net Speed ONLY if placed on the active OSD!
        if (_ping != null)
        {
            _ping.Paused = gamingUltraLean
                ? !(osd.OverlayVisible && OsdFormatter.NeedsNetworkPing(osd))
                : !dashboardVisible && !benchmarkActive && (!osd.OverlayVisible || !OsdFormatter.NeedsNetworkPing(osd));
        }

        if (_networkTraffic != null)
        {
            _networkTraffic.Paused = gamingUltraLean && !(osd.OverlayVisible && OsdFormatter.NeedsNetworkSpeed(osd));
        }

        // Zero idle overhead only when UI, OSD, Pill, Taskbar Monitor, benchmark, and all background automation features are off
        if (!dashboardVisible && !osd.OverlayVisible && !pillVisible && !taskbarNetVisible && !benchmarkActive && !fanCurveEnabled &&
            !thermalGuardEnabled && !scheduleEnabled && !autoRamEnabled && !cpuHogEnabled && !autoAttachActive && !gameBoostEnabled)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0) return;

        TelemetryPollOptions pollOptions;
        if (dashboardVisible || benchmarkActive)
        {
            pollOptions = TelemetryPollOptions.All;
        }
        else
        {
            var (needCpu, needGpu, needRam, needProc) = OsdFormatter.GetRequiredSensors(osd);
            pollOptions = new TelemetryPollOptions(
                PollCpu: (osd.OverlayVisible && needCpu) || thermalGuardEnabled,
                PollGpu: (osd.OverlayVisible && needGpu) || fanCurveEnabled || thermalGuardEnabled,
                PollSystemRam: (osd.OverlayVisible && needRam) || autoRamEnabled,
                PollProcessRam: osd.OverlayVisible && needProc);
        }

        var gameBoostCfg = _profiles.Settings.GameBoost.Clone();
        bool tgThrottled = _thermalGuard.IsThrottled;
        bool needTopAppOsd = osd.OverlayVisible && !gamingUltraLean &&
            (osd.CustomLines?.Any(l => l?.Items?.Contains(OsdMetricId.NetworkTopApp) == true) == true);
        bool needSsd = dashboardVisible || benchmarkActive ||
            (osd.OverlayVisible && (osd.CustomLines?.Any(l => l?.Items?.Contains(OsdMetricId.SsdTemp) == true) == true));
        bool useBits = _profiles.Settings.Network.UseBitsPerSecond;

        var sampleTask = Task.Run(() =>
        {
            if (_exiting)
            {
                return (Snapshot: TelemetrySnapshot.Empty, Boost: _gameBooster?.Status ?? GameBoostStatus.Idle(false), NetSnap: NetworkSpeedSnapshot.Empty);
            }
            var frame = _etw.GetLatestMetrics();
            var (cpu, gpu, ram) = _hardware.Sample(frame.TargetProcessId, frame.TargetProcessName, pollOptions);
            var storage = needSsd ? _hardware.SampleStorage() : StorageMetrics.Empty;
            var pingNet = _ping?.GetLatest() ?? NetworkMetrics.Empty;
            var netSnap = _networkTraffic?.GetSnapshot() ?? NetworkSpeedSnapshot.Empty;
            string topApp = needTopAppOsd ? (_perAppNetwork?.GetTopActiveAppSummary(useBits) ?? string.Empty) : string.Empty;
            var mergedNet = pingNet with
            {
                DownloadMbPerSec = netSnap.DownloadBytesPerSec / NetworkFormatHelper.BytesPerMb,
                UploadMbPerSec = netSnap.UploadBytesPerSec / NetworkFormatHelper.BytesPerMb,
                SessionTotalBytes = netSnap.SessionTotalBytes,
                TodayTotalBytes = netSnap.TodayTotalBytes,
                TopAppSummary = topApp
            };
            var snap = new TelemetrySnapshot(DateTime.UtcNow, frame, cpu, gpu, ram, mergedNet, storage);
            var boostStatus = _gameBooster != null
                ? _gameBooster.EvaluateTick(frame.TargetProcessId, frame.TargetProcessName, frame.Fps, gameBoostCfg, snap.TimestampUtc, tgThrottled)
                : GameBoostStatus.Idle(false);
            return (Snapshot: snap, Boost: boostStatus, NetSnap: netSnap);
        });
        _inFlightSamplingTask = sampleTask;

        sampleTask.ContinueWith(t =>
        {
            try
            {
                if (t.IsFaulted)
                {
                    if (t.Exception != null) LogCrash("TelemetryPoll", t.Exception);
                    return;
                }
                if (_exiting) return;

                var snapshot = t.Result.Snapshot;
                var boostStatus = t.Result.Boost;
                var netSnap = t.Result.NetSnap;
                Volatile.Write(ref _lastGpuTempC, snapshot.Gpu.TempCelsius);

                bool nowUltraLean = boostStatus.IsBoosting && _profiles.Settings.GameBoost.SuspendHeavyNoxFeatures;
                SyncGamingUltraLeanMode(nowUltraLean);

                if (boostStatus.IsBoosting && !_wasGameBoosting)
                {
                    _wasGameBoosting = true;
                    if (!dashboardVisible)
                    {
                        _trayIcon?.ShowBalloonTip(3500, "NOX Toolkit — Game Boost Active", boostStatus.Summary, WinForms.ToolTipIcon.Info);
                    }
                }
                else if (!boostStatus.IsBoosting && _wasGameBoosting)
                {
                    _wasGameBoosting = false;
                }

                // Thermal Guard safety NEVER pauses during Gaming Mode!
                var tgAction = _thermalGuard.Evaluate(
                    snapshot.Cpu.HasTempSensor ? snapshot.Cpu.TempCelsius : 0,
                    snapshot.Gpu.HasTempSensor ? snapshot.Gpu.TempCelsius : 0,
                    _profiles.Settings.ThermalGuard,
                    snapshot.TimestampUtc);
                if (tgAction == ThermalGuardAction.ThrottleCpu)
                {
                    int safePct = CpuPerformanceService.ClampMaxPercent(_profiles.Settings.ThermalGuard.ThrottleCpuPercent);
                    _ = Task.Run(() =>
                    {
                        _preThermalGuardCpuCap ??= CpuPerformanceService.ReadCurrentState().MaxPercentAc;
                        _ = CpuPerformanceService.SetMaxProcessorPercent(safePct);
                    });
                    _trayIcon?.ShowBalloonTip(4000, "NOX Toolkit — Thermal Guard", $"High temperature detected! CPU capped to {safePct}% for safety.", WinForms.ToolTipIcon.Warning);
                }
                else if (tgAction == ThermalGuardAction.RestoreCpu)
                {
                    int restorePct = CpuPerformanceService.ClampMaxPercent(_preThermalGuardCpuCap ?? 100);
                    _preThermalGuardCpuCap = null;
                    _ = Task.Run(() => CpuPerformanceService.SetMaxProcessorPercent(restorePct));
                    _trayIcon?.ShowBalloonTip(3500, "NOX Toolkit — Thermal Guard", $"Temperatures cooled down — CPU cap restored to {restorePct}%.", WinForms.ToolTipIcon.Info);
                }
                else if (tgAction == ThermalGuardAction.AlertOnly)
                {
                    _trayIcon?.ShowBalloonTip(4000, "NOX Toolkit — Thermal Alert", $"Temperature exceeded {_profiles.Settings.ThermalGuard.ThresholdCelsius}°C.", WinForms.ToolTipIcon.Warning);
                }

                _benchmark?.Record(snapshot);

                // Skip Display Schedule & Auto-RAM periodic scans during Ultra-Lean Gaming Mode to prevent mid-match stutters
                if (!nowUltraLean)
                {
                    // Scheduled Day / Night Display Auto-Switch (checked every ~30 s)
                    if ((snapshot.TimestampUtc - _lastScheduleCheckUtc).TotalSeconds >= 30.0)
                    {
                        _lastScheduleCheckUtc = snapshot.TimestampUtc;
                        var schedCfg = _profiles.Settings.DisplaySchedule;
                        string? targetDpName = _displaySchedule.EvaluateProfileToApply(DateTime.Now, schedCfg);
                        if (!string.IsNullOrEmpty(targetDpName))
                        {
                            var dp = _profiles.Settings.DisplayProfiles.FirstOrDefault(
                                d => d.Name.Equals(targetDpName, StringComparison.OrdinalIgnoreCase))?.Clone();
                            if (dp != null)
                            {
                                string targetDisplayId = schedCfg.TargetDisplayId;
                                _ = Task.Run(() => ScreenBrightnessService.ApplyDisplayProfile(targetDisplayId, dp));
                            }
                        }
                    }

                    // Auto-RAM Care + SwapGuard (checked every 15 s, 60 s cooldown after trimming)
                    if (_profiles.Settings.RamCare.AutoTrimEnabled &&
                        (snapshot.TimestampUtc - _lastAutoRamCheckUtc).TotalSeconds >= 15.0)
                    {
                        _lastAutoRamCheckUtc = snapshot.TimestampUtc;
                        int threshold = _profiles.Settings.RamCare.AutoTrimThresholdPercent;
                        bool combinePages = _profiles.Settings.RamCare.CombinePagesOnAutoTrim;
                        bool autoWsl = _profiles.Settings.RamCare.AutoShutdownWslOnHighSwap;
                        if (snapshot.Ram.UsagePercent >= threshold &&
                            (snapshot.TimestampUtc - _lastAutoRamTrimUtc).TotalSeconds >= 60.0)
                        {
                            _lastAutoRamTrimUtc = snapshot.TimestampUtc;
                            var excluded = new HashSet<string>(_profiles.Settings.RamCare.ExcludedProcesses, StringComparer.OrdinalIgnoreCase);
                            int fgPid = snapshot.Frame.TargetProcessId;
                            _ = Task.Run(() =>
                            {
                                _ = MemoryOptimizerService.TrimBackgroundProcesses(fgPid, excluded);
                                if (combinePages)
                                {
                                    _ = SwapGuardService.RunSmartSwapPurge();
                                }
                                if (autoWsl && SwapGuardService.ReadLiveSnapshot().CommitUsagePercent >= threshold)
                                {
                                    _ = SwapGuardService.TryShutdownIdleWsl();
                                }
                            });
                        }
                    }

                    // Triggerable Bill2-Style Auto CPU-Hog Guard (evaluated every 2 s ONLY when enabled)
                    if (_profiles.Settings.CpuHogGuard.Enabled && _cpuHogGuard != null &&
                        (snapshot.TimestampUtc - _lastCpuHogCheckUtc).TotalSeconds >= 2.0)
                    {
                        _lastCpuHogCheckUtc = snapshot.TimestampUtc;
                        var hogCfg = _profiles.Settings.CpuHogGuard.Clone();
                        int fgPid = snapshot.Frame.TargetProcessId;
                        int gamePid = boostStatus.IsBoosting ? boostStatus.ActiveGamePid : 0;
                        DateTime ts = snapshot.TimestampUtc;
                        _ = Task.Run(() => _cpuHogGuard.EvaluateTick(fgPid, gamePid, hogCfg, ts));
                    }
                }

                // Periodic self-trim while hidden/minimized (keep ~15–25 MB) OR while visible if RAM > 110 MB (prevent 250 MB bloat)
                bool hiddenNow = _mainWindow == null || !_mainWindow.IsVisible || _mainWindow.WindowState == WindowState.Minimized;
                long lastSelfTrimTicks = Interlocked.Read(ref _lastSelfTrimUtcTicks);
                double secsSinceTrim = (snapshot.TimestampUtc - new DateTime(lastSelfTrimTicks, DateTimeKind.Utc)).TotalSeconds;
                bool overVisibleBudget = !hiddenNow && _profiles.Settings.Features.EnableAutoSelfRamTrim &&
                                         secsSinceTrim >= 45.0 && RamCareService.GetSelfWorkingSetMb() > 110.0;
                if (((hiddenNow && secsSinceTrim >= 60.0) || overVisibleBudget) && !nowUltraLean)
                {
                    Interlocked.Exchange(ref _lastSelfTrimUtcTicks, snapshot.TimestampUtc.Ticks);
                    _ = Task.Run(() => MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true));
                }

                // Auto-switch profile when foreground process matches
                string procName = snapshot.Frame.TargetProcessName;
                if (!string.IsNullOrEmpty(procName) && !procName.Equals(_lastAutoSwitchedProcess, StringComparison.OrdinalIgnoreCase))
                {
                    _lastAutoSwitchedProcess = procName;
                    var match = _profiles.MatchProcess(procName);
                    if (match != null && !match.Name.Equals(_profiles.ActiveProfile.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        _profiles.Activate(match.Name);
                    }
                }

                if (_profiles.ActiveProfile.Osd.OverlayVisible)
                {
                    _overlay?.UpdateTelemetry(snapshot);
                }

                if (_networkPill is { IsVisible: true })
                {
                    _networkPill.UpdateSpeed(netSnap, _profiles.Settings.Network.UseBitsPerSecond);
                }

                if (_taskbarNetwork != null && _profiles.Settings.Network.ShowTaskbarMonitor)
                {
                    _taskbarNetwork.UpdateSpeed(netSnap, _profiles.Settings.Network.UseBitsPerSecond);
                }

                // Skip dashboard layout/rendering work when hidden in tray or minimized
                if (_mainWindow != null && _mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
                {
                    _mainWindow.UpdateTelemetry(snapshot, boostStatus, netSnap);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _pollInFlight, 0);
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void LogCrash(string context, Exception ex)
    {
        try
        {
            string dir = _store?.ConfigDirectory ?? System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NOXtuner");
            System.IO.Directory.CreateDirectory(dir);
            string logPath = System.IO.Path.Combine(dir, "crash.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{context}] {ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            System.IO.File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Never throw inside crash logger
        }
    }

    private void SetupTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        _trayMenu = menu;
        menu.Items.Add("Open NOX Toolkit", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Toggle OSD", null, (_, _) => ToggleOverlay());
        menu.Items.Add("Toggle Taskbar Speed", null, (_, _) =>
        {
            if (_profiles == null) return;
            bool next = !_profiles.Settings.Network.ShowTaskbarMonitor;
            SetTaskbarMonitorVisible(next);
            _mainWindow?.SyncNetworkConfigToUi();
        });
        menu.Items.Add("Toggle Floating Speed Pill", null, (_, _) =>
        {
            if (_profiles == null) return;
            bool next = !_profiles.Settings.Network.ShowFloatingPill;
            SetFloatingPillVisible(next);
            _mainWindow?.SyncNetworkConfigToUi();
        });
        var brightnessMenu = new WinForms.ToolStripMenuItem("Brightness");
        brightnessMenu.DropDownItems.Add("Night (25%)", null, (_, _) => _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(25)));
        brightnessMenu.DropDownItems.Add("Work (55%)", null, (_, _) => _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(55)));
        brightnessMenu.DropDownItems.Add("Game (85%)", null, (_, _) => _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(85)));
        brightnessMenu.DropDownItems.Add("Max (100%)", null, (_, _) => _ = Task.Run(() => ScreenBrightnessService.SetBrightnessAll(100)));
        menu.Items.Add(brightnessMenu);
        menu.Items.Add("Trim Background RAM", null, (_, _) => _ = Task.Run(() => MemoryOptimizerService.TrimBackgroundProcesses(_etw?.ForegroundProcessId ?? 0)));
        menu.Items.Add("Swap-Safe Purge + Combine", null, (_, _) => _ = Task.Run(SwapGuardService.RunSmartSwapPurge));
        menu.Items.Add("Restore Game Boost", null, (_, _) => _ = Task.Run(() => _gameBooster?.RestoreNow(_profiles?.Settings.GameBoost.Enabled ?? true, _thermalGuard.IsThrottled)));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath))
            {
                _trayAppIcon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            }
        }
        catch { }

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _trayAppIcon ?? Drawing.SystemIcons.Application,
            Text = "NOX Toolkit — Performance, Display & PC Care",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void SetupGlobalHotkey()
    {
        if (_profiles == null) return;
        // Host global hotkeys on a dedicated message-only HWND so MainWindow can be fully destroyed & released in tray!
        var parameters = new HwndSourceParameters("NOXToolkitHotkeyHost")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            Width = 0,
            Height = 0
        };
        _hotkeySource = new HwndSource(parameters);
        _hotkeySource.AddHook(WndProc);

        var osd = _profiles.ActiveProfile.Osd;
        RegisterOsdHotkey(osd);
        // Ctrl + Shift + M for Quick Floating Mode Switcher
        Win32Interop.RegisterGlobalHotKey(_hotkeySource.Handle, QuickSwitcherHotkeyId, Win32Interop.ModControl | Win32Interop.ModShift, 0x4D);
    }

    private void RegisterOsdHotkey(OsdConfig osd)
    {
        if (_hotkeySource == null || _hotkeySource.Handle == IntPtr.Zero) return;
        Win32Interop.UnregisterGlobalHotKey(_hotkeySource.Handle, HotkeyId);
        Win32Interop.RegisterGlobalHotKey(_hotkeySource.Handle, HotkeyId, osd.HotkeyModifiers, osd.HotkeyKey);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Interop.WmHotKey)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyId)
            {
                ToggleOverlay();
                handled = true;
            }
            else if (id == QuickSwitcherHotkeyId)
            {
                ShowQuickSwitcher();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowQuickSwitcher()
    {
        if (_profiles == null) return;
        if (_quickSwitcher == null)
        {
            _quickSwitcher = new QuickSwitcherWindow(
                () => _profiles.Settings.ComputerModes,
                mode =>
                {
                    if (_mainWindow != null)
                    {
                        _mainWindow.ApplyModeFromExternal(mode);
                    }
                    else
                    {
                        int fgPid = _etw?.ForegroundProcessId ?? 0;
                        _ = Task.Run(() => ComputerModeService.ApplyMode(mode, fgPid));
                        _profiles.Settings.ActiveModeId = mode.Id;
                        _profiles.ActiveProfile.Osd.OverlayVisible = mode.ShowOsd;
                        _profiles.Save();
                        ApplyOsd(_profiles.ActiveProfile.Osd, unlocked: !_profiles.ActiveProfile.Osd.ClickThrough);
                    }
                },
                () => _profiles.Settings.DisplayProfiles,
                dp => _ = Task.Run(() => ScreenBrightnessService.ApplyDisplayProfile(dp.TargetDisplayId, dp)),
                () => _cpuForceLimiter?.IsActive == true,
                () =>
                {
                    if (_cpuForceLimiter == null) return "CPU limiter unavailable";
                    if (_cpuForceLimiter.IsActive)
                    {
                        _ = _cpuForceLimiter.ReleaseAllLimits();
                        return "CPU cap released";
                    }
                    var res = _cpuForceLimiter.ApplyForceLimit(30, Math.Max(1, Environment.ProcessorCount / 2), null, true);
                    return res.JobCapActive ? "Forced 30% CPU cap" : "Affinity applied";
                },
                ToggleOverlay,
                () =>
                {
                    var excluded = new HashSet<string>(_profiles.Settings.RamCare.ExcludedProcesses, StringComparer.OrdinalIgnoreCase);
                    int fgPid = _etw?.ForegroundProcessId ?? 0;
                    return Task.Run(() => MemoryOptimizerService.TrimBackgroundProcesses(fgPid, excluded));
                });
            _quickSwitcher.Closed += (_, _) => _quickSwitcher = null;
        }
        _quickSwitcher.RefreshAndShow();
    }

    private MainWindow EnsureMainWindow()
    {
        if (_mainWindow != null) return _mainWindow;

        var win = new MainWindow(
            _profiles!,
            _store!,
            _tuningProvider!,
            _fanCurve!,
            _cpuForceLimiter!,
            _cpuHogGuard!,
            _ramCapService!,
            _gameBooster!,
            _benchmark!,
            _networkTraffic!,
            _perAppNetwork!,
            _networkActions!,
            SetTaskbarMonitorVisible,
            SetFloatingPillVisible,
            ApplyOsd,
            ExitApplication);
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(_mainWindow, win))
            {
                _mainWindow = null;
                if (!_exiting)
                {
                    // Release all 10 WPF pages from RAM immediately after window disposal
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(350);
                        if (!_exiting && _mainWindow == null)
                        {
                            MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true);
                            Interlocked.Exchange(ref _lastSelfTrimUtcTicks, DateTime.UtcNow.Ticks);
                        }
                    });
                }
            }
        };
        _mainWindow = win;
        MainWindow = win;
        return win;
    }

    private void ShowMainWindow()
    {
        if (_exiting) return;
        var win = EnsureMainWindow();
        if (!win.IsVisible) win.Show();
        if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
        win.Activate();
    }

    private void ToggleOverlay()
    {
        if (_profiles == null || _overlay == null) return;
        var osd = _profiles.ActiveProfile.Osd;
        osd.OverlayVisible = !osd.OverlayVisible;
        _profiles.Save();
        _overlay.ApplyConfig(osd, !osd.ClickThrough);
        _mainWindow?.SetOverlayToggleState(osd.OverlayVisible);
    }

    private static IGpuTuningProvider CreateTuningProvider(NvmlNative sharedNvml) =>
        GpuTuningProviderFactory.CreateBest(sharedNvml);

    internal void ReleaseSingleInstanceForRestart()
    {
        try { _singleInstance?.Dispose(); } catch { }
        _singleInstance = null;
    }

    internal void ReacquireSingleInstanceAfterFailedRestart()
    {
        if (_singleInstance != null) return;
        var guard = new SingleInstanceGuard();
        if (guard.IsPrimaryInstance)
        {
            guard.ActivationRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
            _singleInstance = guard;
        }
        else
        {
            guard.Dispose();
        }
    }

    private void BestEffortRestoreFansOnCrash()
    {
        if (Interlocked.Exchange(ref _crashCleanupOnce, 1) != 0) return;

        try { _fanCurve?.RestoreAuto(); } catch { }
        try { _ = _tuningProvider?.SetFanAuto(); } catch { }
        try
        {
            if (_thermalGuard.IsThrottled)
            {
                int restorePct = CpuPerformanceService.ClampMaxPercent(_preThermalGuardCpuCap ?? 100);
                _ = CpuPerformanceService.SetMaxProcessorPercent(restorePct);
            }
        }
        catch { }
        try { _gameBooster?.Dispose(); } catch { }
        try { _networkActions?.Dispose(); } catch { }
        try { _perAppNetwork?.Dispose(); } catch { }
        try { _networkTraffic?.Dispose(); } catch { }
        try { _cpuForceLimiter?.Dispose(); } catch { }
        try { _cpuHogGuard?.Dispose(); } catch { }
        try { _ramCapService?.Dispose(); } catch { }
        try { _etw?.Dispose(); } catch { }
        try
        {
            if (_trayIcon != null) _trayIcon.Visible = false;
        }
        catch { }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        ExitApplication(invokeShutdown: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ExitApplication(invokeShutdown: false);
        base.OnExit(e);
    }

    private void ExitApplication() => ExitApplication(invokeShutdown: true);

    private void ExitApplication(bool invokeShutdown)
    {
        if (_exiting) return;
        _exiting = true;

        _pollTimer?.Stop();

        // Wait boundedly for any active ThreadPool sampling task before disposing native hardware services
        try
        {
            _inFlightSamplingTask?.Wait(1500);
        }
        catch { }

        if (_hotkeySource != null && _hotkeySource.Handle != IntPtr.Zero)
        {
            Win32Interop.UnregisterGlobalHotKey(_hotkeySource.Handle, HotkeyId);
            Win32Interop.UnregisterGlobalHotKey(_hotkeySource.Handle, QuickSwitcherHotkeyId);
        }

        if (_mainWindow != null)
        {
            _mainWindow.FlushPendingProfileSave();
            _mainWindow.CancelPendingDisplayApply();
            _mainWindow.AllowShutdown();
            try { _mainWindow.Close(); } catch { }
            _mainWindow = null;
        }

        try { _quickSwitcher?.Close(); } catch { }
        try
        {
            _taskbarNetwork?.AllowShutdown();
            _taskbarNetwork?.Close();
        }
        catch { }
        try
        {
            _networkPill?.AllowShutdown();
            _networkPill?.Close();
        }
        catch { }
        try
        {
            _overlay?.AllowShutdown();
            _overlay?.Close();
        }
        catch { }
        try { _ping?.Dispose(); } catch { }
        try { _perAppNetwork?.Dispose(); } catch { }
        try { _networkTraffic?.Dispose(); } catch { }
        try { _networkActions?.Dispose(); } catch { }

        if (_hotkeySource != null)
        {
            _hotkeySource.RemoveHook(WndProc);
            try { _hotkeySource.Dispose(); } catch { }
            _hotkeySource = null;
        }

        try
        {
            _benchmark?.Dispose();
        }
        catch { }

        if (_thermalGuard.IsThrottled)
        {
            try
            {
                int restorePct = CpuPerformanceService.ClampMaxPercent(_preThermalGuardCpuCap ?? 100);
                _ = CpuPerformanceService.SetMaxProcessorPercent(restorePct);
            }
            catch { }
            _preThermalGuardCpuCap = null;
        }

        bool restoreAutoFan = _profiles?.Settings.RestoreAutoFanOnExit != false;
        try
        {
            _fanCurve?.Dispose(restoreAutoFan);
        }
        catch { }

        try { _gameBooster?.Dispose(); } catch { }
        try { _networkActions?.Dispose(); } catch { }
        try { _perAppNetwork?.Dispose(); } catch { }
        try { _networkTraffic?.Dispose(); } catch { }
        try { _cpuForceLimiter?.Dispose(); } catch { }
        try { _cpuHogGuard?.Dispose(); } catch { }
        try { _ramCapService?.Dispose(); } catch { }
        try { _etw?.Dispose(); } catch { }

        try
        {
            if (_tuningProvider is NvidiaGpuTuningProvider nv)
            {
                nv.Dispose(restoreAutoFan);
            }
            else
            {
                _tuningProvider?.Dispose();
            }
        }
        catch { }

        try { _hardware?.Dispose(); } catch { }
        try { _profiles?.Save(); } catch { }
        try { _singleInstance?.Dispose(); } catch { }
        _singleInstance = null;

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayMenu?.Dispose();
        _trayMenu = null;
        _trayAppIcon?.Dispose();
        _trayAppIcon = null;

        if (invokeShutdown)
        {
            Shutdown();
        }
    }
}
