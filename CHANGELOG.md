# NOX Toolkit — Version History & Rollback Guide

Every release is named using **Semantic Versioning** (`vMAJOR.MINOR.PATCH`) + a descriptive codename so you always know what changed and which version to roll back to.

> **Git Snapshot Baseline**: Version tagging in Git begins at **`v2.1.0`**. Every future feature update will be committed and tagged (`v2.2.0`, `v2.3.0`, etc.) so you can roll back cleanly in one command.

---

## Quick Version & Feature Map

| Version | Name | Key Features | Safe Rollback Target? |
|---|---|---|---|
| **v2.2.3** *(current)* | **Game Booster Dark UI Fix & Real CPU Cap Enforcement** | **UI Fixes**: Added global dark `ListBox` & `ListBoxItem` styles in `App.xaml` (fixes white-background unreadable lists in Game Booster & across the app), fixed overlapping `RUNNING APPS` header behind buttons, fixed wrapped bullets on Game Booster & CPU tabs, and added `TextWrapping="Wrap"` on `CpuPerfCurrentText`. **Real CPU Performance Lock Fix**: Added missing Windows processor power GUIDs (`PERFAUTONOMOUS=0` OS P-state mode, `PERFBOOSTPOL=0%`, `Allow Throttle States=Enabled`, plus Efficiency Class 2 GUIDs) so custom/AtlasOS power plans can no longer bypass CPU % caps, AND added automatic detection + amber warning banner when a conflicting hardware MSR tuner (`ThrottleStop`, `XTU`, `Ryzen Master`, `QuickCPU`, `ParkControl`) is overriding CPU clocks at the silicon level | ✅ **Git Tag `v2.2.3`** |
| **v2.2.2** | **Deep Bug Hunt Part 2** | Prevented `GameBoosterService` from auto-reboosting the same game instance 2 s after the user clicks **Restore Normal** (`_dismissedPid` + `GetProcessTimes` zero-allocation cache); updated `ScreenBrightnessService` cached brightness in place instead of nuking the entire 10 s display cache on every slider move + dispatched slider applies off the UI thread with sequence guard; added 300 ms debounced `ScheduleSaveActiveProfile()` on OSD/display sliders (flushed on close) to eliminate SSD flush storms; auto-refreshed Game Booster running apps & PC Care top RAM on tab selection; immediately restored CPU when `ThermalGuard.AutoThrottleCpu` is unchecked while throttled; reset `NetworkPingService` throughput baselines on `Paused = true` to prevent unpause spikes; disposed WMI `ManagementBaseObject`s in `CreateRestorePoint` and locked `powershell.exe` to exact System32 path | ✅ **Git Tag `v2.2.2`** |
| **v2.2.1** | **Dedicated Game Booster Tab & Deep Bug Hunt** | Moved **Game Booster** into its own dedicated top-level tab (live Hero status card, 4 live session KPI cards, 6 individual optimization toggles, 3 one-click Boost Presets, live Running Apps picker with 1-click **Boost Selected** / **+ Add Game**, and interactive Extra Games & Keep-Unthrottled lists) with a slim status strip on Dashboard. **Deep Bug Hunt Fixes**: fixed manual boost being auto-reverted after 15 s or when Auto-Boost is off (`_isManualBoost`), snapshotted `GameBoostConfig.Clone()` to eliminate UI/background list mutation races, aborted boost cleanly if target PID already exited + protected sibling processes sharing the active game name, integrated live `ThermalGuard.IsThrottled` guard so Game Booster never overrides active thermal safety throttling, avoided redundant `powrprof` writes when already at 100% Aggressive, cached process path by `(PID, StartTimeUtc)` to prevent PID-reuse false positives, moved `QuickSwitcherWindow` display profile applies off the UI thread + stopped `_brightnessDebounce` on close, and tightened `TabItem` padding so all 9 tabs fit on one clean row | ✅ **Git Tag `v2.2.1`** |
| **v2.2.0** | **Universal Auto Game Booster & Ultra-Light Engine** | **Phase 1 — Universal Auto Game Booster (Every PC: Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops & custom builds)**: Automatically detects games (Steam/Epic/Riot/Minecraft/Xbox/Unreal/custom/fullscreen 3D), grants **High CPU Priority + P-core EcoQoS-off**, throttles noisy background user apps to **BelowNormal + Windows Efficiency Mode** (skipping OS/audio/anti-cheat/GPU drivers & user exclusions like Discord/OBS), trims idle RAM on launch, switches to fastest available power plan (`Ultimate` / `AMD Ryzen High Performance` / `High Performance`) + `100%` CPU boost + **1 ms system timer (`timeBeginPeriod(1)`)**, and cleanly auto-restores 100% of settings when the game closes or on exit. Added clean **Easy Mode Game Booster** card right at the top of the Dashboard + tray restore action. **Phase 2 — Ultra-Low RAM & Efficiency**: Lazy `PerformanceCounter` allocation (saves ~10 MB PDH overhead when LHM works), adaptive `2000 ms` idle poll cadence when minimized with OSD hidden (4–10× fewer wakeups), pre-frozen WPF brushes & dirty-check skip in `FanCurveCanvas` / OSD preview, and `<ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>` low-RAM GC tuning | ✅ **Git Tag `v2.2.0`** |
| **v2.1.4** | **Full-Sweep Hotfix & Lifecycle Hardening** | Cleared `CpuForceLimiterService` Job Object hard caps before `CloseHandle` + added 64-core affinity mask, PID-reuse guard & Session 0 protection; switched `StartupTaskService` to battery-safe unlimited-runtime (`PT0S`) XML task registration + path check; measured true `NtQuerySystemInformation` Standby purge MB & physical RAM delta; fixed `CpuPerformanceService` failed-read defaults, Turbo Boost restore & Balanced DC defaults; matched WMI internal panels via PnP `DISPLAY_DEVICE.DeviceID`, eliminated double DDC/LUT contrast & invalidated display cache; added locale-independent power plan GUID matching; hardened `App.xaml.cs` with `OnSessionEnding`/`OnExit`/crash fan-auto restore, `RestoreAutoFanOnExit=false` support, `ThermalGuardAction.RestoreCpu`, background automation polling & `QuickSwitcherWindow` `Alt+F4` fix; ordered `MainWindow` capability init before profile load, fixed non-active profile auto-rule edits, `OnRestartAdminClick` mutex handoff & display debounce cancellation; fixed `SingleInstanceGuard` cross-integrity catch, `NetworkPingService` IPv6 + `_cts` race, and live CSV flush in `BenchmarkLogger`; verified **72 / 72 tests** | ✅ **Git Tag `v2.1.4`** |
| **v2.1.3** | **Aggressive Bug Hunt Phase 2** | Fixed ETW vs Stopwatch clock mismatch causing false stale/0 FPS readings + post-dispose `Start()` guard, fixed `FanCurveController` & `RazerBladeHidFanController` shutdown races that could re-enable manual fan after exit, skipped NTFS junctions/symlinks in `PcCleanerService` + fixed empty-dir cleanup abort & Recycle Bin count, synchronized `ConfigStore.Save()` temp files + restored case-insensitive `SavedScreenSettings` + safe malformed bundle handling, fixed `OnImportBundleClick` dropping display/RAM/schedule settings, skipped unnecessary `hw.Update()` in `HardwareTelemetryService`, added RFC-4180 CSV parser + periodic flush in `BenchmarkLogger`, thread-safe `NvApiNative`/`NvmlNative` disposal + PStates20 v1/v2 fallback, virtual-screen multi-monitor OSD custom position clamp, async WMI hardware health loading, preserved PC Cleaner summary after re-scan, and guarded fan curve drag against zero-size division | ✅ **Git Tag `v2.1.3`** |
| **v2.1.2** | **Aggressive Bug Hunt Hotfix** | Fixed `schtasks.exe` & PowerShell pipe buffer deadlocks (+ 15 s timeout), added `NetworkPingService.Paused` to stop idle ICMP wakeups when unused, fixed `CpuForceLimiterService.Dispose()` lock race, fixed `QuickSwitcherWindow` multi-monitor brightness mapping + 75 ms debounce + async RAM trim count, switched `ActiveProfileChanged` to non-blocking `BeginInvoke` with `_exiting` guard, disposed tray `Icon` & closed `OverlayWindow` cleanly on exit, wrapped `async void` bloatware handlers in `try/catch`, moved minimize self-trim off UI thread | ✅ **Git Tag `v2.1.2`** |
| **v2.1.1** | **Multi-Screen Display Fix** | Fixed inverted WMI/DDC/CI assignment when an external DDC/CI monitor is Primary (so external monitor uses DDC/CI and laptop panel uses WMI independently), added 10 s display discovery cache + 75 ms slider debounce to eliminate lag, tried `CreateDC("DISPLAY", ...)` first for Gamma LUTs | ✅ **Git Tag `v2.1.1`** |
| **v2.1.0** | **RAM Care & Precision Trim** | Fixed real before/after `Trim All Idle` counter (`≥ 0.25 MB`), live `NOX: XX MB` badge, `Flush Standby`, `Trim NOX` (aggressive GC + LOH compact), safe `End Task`, `Auto-Trim RAM > X%`, Crash Dumps + Browser Cache cleaner (8 targets), `Flush DNS`, `HKCU + HKLM` Startup Manager, low-RAM runtime settings (`ServerGC=false`), **version badge & changelog**, Git baseline tag | ✅ **Git Tag `v2.1.0`** |
| *v2.0.0* | *NOX Toolkit Suite* | Rebranded to **NOX Toolkit**, 9-mode **Set My PC**, **CPU Performance Lock (30–100% + Turbo Boost)**, **Display Profiles & Schedule**, **Hardware Health (Battery/Disk/SMART/Ping)**, **Thermal Guard**, **Quick Switcher**, **PC Care / Safe Debloater**, **Help & Manuals**, Single-File publisher | Pre-Git milestone |
| *v1.5.0* | *Custom OSD Builder* | Custom Line & Item Builder (`Max Lines`, `Items / Line` wrap, separator, per-line labels/colors, 23 metrics), zero-allocation pooled overlay, smart sensor skipping | Pre-Git milestone |
| *v1.4.0* | *Universal Display & Power* | Global Screen Brightness (laptop WMI + external DDC/CI), Windows Power Plan switcher (`powrprof.dll`), initial RAM trim on minimize | Pre-Git milestone |
| *v1.3.0* | *Strict Undervolt & Razer Fan* | Live GPU Voltage (`mV`), **strict undervolt-only cap (`650–975 mV`)**, **Razer Blade EC USB HID fan control (`VID_1532 PID_0224`)**, `30%` safe floor, `100%` override at `≥ 88°C` | Pre-Git milestone |
| *v1.2.0* | *Dark UI & Custom Icon* | Multi-res `NOXtuner.ico`, dark `ComboBox` / `ScrollBar` / DWM title bar, VBIOS-locked laptop power limit detection | Pre-Git milestone |
| *v1.1.0* | *Compact Layout & Single-Instance* | Bold compact multi-line layout, Light/Balanced/Heavy modes, `requireAdministrator` manifest, `SingleInstanceGuard`, fast `ProcessMemoryReader` | Pre-Git milestone |
| *v1.0.0* | *Initial Release (NOXtuner)* | Anti-cheat-safe borderless OSD, ETW FPS/1% Low/0.1% Low, NVML/NVAPI monitoring & clock offsets, profiles, CSV benchmark logger | Pre-Git milestone |

---

## Versioning Rule for Every Future Update

- **PATCH (`v2.1.x`)**: Bug fixes, minor UI tweaks, sensor fixes.
- **MINOR (`v2.x.0`)**: New features/tabs (e.g., *v2.2.0 — Private Working Set & Horizontal OSD*, *v2.3.0 — Rust Native Helper*).
- **MAJOR (`vx.0.0`)**: Big architecture shifts or breaking config changes.

Before starting any new feature, tag the current working state:
```powershell
git tag -a vX.Y.Z -m "vX.Y.Z — Feature Name"
```

---

## How to Roll Back to Any Tagged Version

Use the included helper script:
```powershell
# List all saved versions
.\scripts\Rollback-Version.ps1 -List

# Roll back to a specific version and rebuild Release
.\scripts\Rollback-Version.ps1 -Version v2.1.0
```
*(Or manually with Git: `git checkout -b rollback-v2.1.0 v2.1.0`, then `dotnet build NOXtuner.sln -c Release --no-restore`.)*
