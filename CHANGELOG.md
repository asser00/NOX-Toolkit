# NOX Toolkit — Changelog

All notable changes to **NOX Toolkit** are documented here using [Semantic Versioning](https://semver.org/) (`vMAJOR.MINOR.PATCH`).

Every release is tagged in Git (`vX.Y.Z`) so you can inspect diffs or roll back cleanly in one command:
```powershell
.\scripts\Rollback-Version.ps1 -List
.\scripts\Rollback-Version.ps1 -Version v4.4.0
```

---

## [v4.4.0] — SSD/NVMe Temp Telemetry, Stage 2 Native Rust NOXAgent & Expanded NOXToolkitRust
**2027-01-01** · Tag: `v4.4.0`

### ✨ New Features
- **Live SSD / NVMe Temperature Telemetry** (`HardwareTelemetryService`, Dashboard & `OsdFormatter`)
  - Reads live NVMe / SATA drive temperatures for the Dashboard SSD card and anti-cheat-safe OSD (`{SsdTemp}`) with dynamic thermal coloring (`Green < 60°C`, `Amber 60–74°C`, `Red ≥ 75°C`).
- **Stage 2 Native Rust `NOXAgent.exe` (`v4.4.0`)** (`tray_and_hotkeys.rs`, `taskbar_monitor.rs`, `memory.rs`)
  - Native Win32 system tray icon (`Shell_NotifyIconW`) with live `↓ / ↑ / RAM%` tooltip and quick-action menu.
  - Global Win32 hotkeys (`RegisterHotKey`): `Ctrl+Shift+O` (toggle native OSD), `Ctrl+Shift+M` (launch UI), `Ctrl+Shift+P` (Always-on-Top window pin).
  - Native Win32 GDI taskbar speed monitor (`Shell_TrayWnd` / `TrayNotifyWnd` anchored) with Decimal SI `↑ / ↓`, `DAY`/`SES` totals, fullscreen game auto-hide, and `MB/s ↔ Mbps` toggle.
  - 60-second cooldown Auto-RAM Trim (`EmptyWorkingSet`) with critical/protected process allowlist guards.
- **Expanded Native Rust UI `NOXToolkitRust.exe` (`v4.4.0`)**
  - Added **Game Booster**, **Swap & RAM**, and **OSD & Hotkeys** tabs (11 tabs total) plus live `agent_config.json` hot-reload controls (`#[serde(flatten)]` preserves unknown settings).
- **Packaging, Distribution & Companion Controls**
  - Added `winget` (`packaging/winget/NOXROV.NOXToolkit.yaml`) and Homebrew (`packaging/homebrew/nox-toolkit.rb`) manifests, automated `scripts/Update-PackageManifests.ps1`, and SignPath Foundation open-source code-signing guide (`packaging/DISTRIBUTION_AND_SIGNING.md`).
  - Added an auto-detected **Razer Blade Control** companion card on the Dashboard that automatically stays hidden when `RazerBladeControl.exe` is not present.
  - Bundled `NOXToolkitRust.exe` into `NOXToolkit-Patch.iss`.

### 🛡️ Verification
- Verified across `.NET` Windows (`NOXtuner.Tests`), Cross-Platform (`NOXtuner.CrossPlatform.Tests`), and native Rust (`NOXAgent` & `NOXToolkitRust`) test suites (`145 / 145` passing).

---

## [v4.3.0] — Offline AV & YARA Packs, Universal AMD/Intel GPU Tuning & Windows OCR
**2026-12-30** · Tag: `v4.3.0`

### ✨ New Features
- **Offline Multi-Engine Anti-Virus & YARA Packs** (`OfflineSignatureEngine`)
  - Local SHA-256 malware hash database + built-in **YARA-compatible rule engine** (ASCII/`nocase`, hex wildcards `??`, `any of them`, `all of them`, `N of them`) stored in `%LocalAppData%\NOXtuner\security_packs\`.
  - Ships with a ready-to-use starter pack covering EICAR, ransomware shadow-copy wipes, obfuscated PowerShell cradles, remote process injection triads, credential dumpers, and autorun droppers.
  - Added **Update Offline Pack** (downloads recent MalwareBazaar SHA-256 hashes for 100% offline scanning) and **Import `.yar` / Hashes** buttons in **NOX Toolbox → File & App Security Scanner**.
- **Universal Multi-Vendor GPU Tuning** (`AmdAdlxTuningProvider`, `IntelIgclTuningProvider`, `GpuTuningProviderFactory`)
  - **AMD Radeon (`ADL2` / `ADLX`)**: Dynamic `atiadlxx.dll` / `amdadlx64.dll` support for Power Limit %, Max Operating Temp, and Manual/Auto Fan Control (`30%` safe floor + auto-restore on exit).
  - **Intel Arc / Iris Xe (`IGCL`)**: Dynamic `ControlLib.dll` support for Power Limit, Temperature Limit, Core Frequency Offset, and strict **undervolt-only** negative voltage offsets (`≤ 975 mV`).
  - Automatic vendor detection chain: `NVIDIA → AMD → Intel → Universal PC`.
- **Windows OCR Screen Text Extractor** (`ScreenOcrService` + `ScreenSnipWindow`)
  - PowerToys-style multi-monitor drag-to-snip overlay powered by built-in Windows 10/11 `Windows.Media.Ocr.OcrEngine` (`0 MB` idle RAM, zero extra dependencies).
  - Automatically copies recognized text to your clipboard and adds it to Clipboard History.

### 🛡️ Safety & Verification
- Strictly blocks GPU overvolting across all vendors (`650–975 mV` cap on NVIDIA/AMD, negative-only voltage offsets on Intel IGCL).
- Verified with dedicated `V430MilestoneTests` (`5 / 5` passing) and zero-warning `Release | x64` build.

---

## [v4.2.0] — Cockpit UI, 6 Live Themes, 12-Tab Suite & Unified Rust Mode
**2026-12-29** · Tag: `v4.2.0`

### ✨ New Features
- **Cockpit UI & 6 Live Themes** (`ThemeManager`): Instant-switch `NOX Ember`, `Cyber Telemetry`, `Bio-Grid Emerald`, `Amethyst Pulse`, `Crimson Stealth`, and `Arctic Glass` with automatic Windows DWM dark/light titlebar sync.
- **Reorganized 12-Tab Suite**: Unified CPU + Power Plan + Thermal Guard in **CPU Performance**, dedicated **Screens** tab, Flush DNS moved to **Network**, Memory/Hardware Health in **PC Care**, and a new **Updates** tab combining Winget App Updater + NOX Releases.
- **Unified Rust Mode (`NOXToolkitRust.exe`)**: Bundles the 391 KB native Win32 Rust UI alongside `NOXToolkit.exe` + `NOXAgent.exe`; Game Booster auto-engages Rust Mode while gaming and restores cleanly on exit.
- **Aggressive RAM & Swap Cleaners**: 2-pass elevated working-set trim, 1.5 GB / 6.0 GB game pagefile prefetch, System File Cache flush, 2-pass Page Combining, and 3-pass Standby purge.
- **GitHub Community Standards & CI**: Added `CODE_OF_CONDUCT.md`, `CONTRIBUTING.md`, `SECURITY.md`, Issue/PR templates, and switched macOS CI to `macos-15-intel`.

---

## [v4.1.0] — Universal FPS Fix, Real Game Boost, Security Scanner & What's New Updater
**2026-12-28** · Tag: `v4.1.0`

### ✨ New Features
- **Suspect-App Forensic & Offline AV Scanner** (`FileThreatScannerService`): Static PE/DLL header & Shannon entropy analyzer, imported DLLs, suspicious Win32 APIs, SHA-256/MD5, Windows Defender CLI offline scan, and optional MalwareBazaar/VirusTotal hash lookup.
- **What's New Auto-Updater** (`UpdateDialogWindow`): Displays release highlights directly inside NOX Toolkit with optional silent startup checks.
- **Feature Manager & Profile Templates**: Toggle ETW FPS, Per-App Network ETW, Startup Update Check, and Auto Self-RAM Cap (`> 110 MB`), plus 4 starter templates for brand-new profiles.

### ⚡ Performance & Fixes
- **Universal FPS Tracking**: Enabled `Microsoft-Windows-DxgKrnl` (OpenGL/Minecraft `javaw`, Vulkan, DX11/DX12) and UWP child PID resolution inside `ApplicationFrameHost.exe`.
- **Stronger Game Boost & SwapGuard**: Added Win32 High I/O & Memory Priority for active games (VeryLow for throttled background apps) and idle working-set trimming before Standby purge.

---

## [v4.0.1] – [v4.0.3] — Ultra-Deep Debug Hardening Sweeps (20 Fixes)
**2026-12-27** · Tags: `v4.0.1`, `v4.0.2`, `v4.0.3`

### 🐛 Key Fixes
- **Rust `NOXAgent`**: Preserved `traffic_stats.json` history arrays (`#[serde(flatten)]`), added `GetLocalTime` midnight/month rollover, pruned exited PIDs in `cpu_hog.rs`, added `GetProcessTimes` PID-reuse verification in `game_boost.rs`, added standalone live fallback + `DestroyWindow` cleanup in `osd.rs`, and 5-second `agent_config.json` hot-reload.
- **Auto-Updater & Toolbox**: Added strict HTTPS GitHub origin guard, atomic `.part` download + SHA-256 verification, ANSI/spinner stripping in Winget output parser, bounded Disk Analyzer memory, `ERROR_SERVICE_NOT_ACTIVE (1062)` handling, and `async void` safety guards.

---

## [v4.0.0] — NOX Toolbox Suite (Stage 7 Complete)
**2026-12-27** · Tag: `v4.0.0`

### ✨ New Features
- **Cross-Platform System Controls** (`NOXtuner.CrossPlatform`): Linux `ss` / macOS `lsof` active connections, `ufw`/`pfctl`/`netsh` firewall rules, and `ddcutil`/`m1ddc` monitor brightness.
- **Post-Game Session Reports**: Summarizes Avg FPS, 1% Low, Peak CPU/GPU temps, Reclaimed RAM, and Data Used after every game session.
- **Distribution**: Bundled native Rust `NOXAgent.exe` into CI Setup & Patch EXEs, plus added Winget and Homebrew Cask manifests.

---

## [v3.0.0] – [v3.4.0] — Native Rust Engine, Auto-Updater & Modular NOX Toolbox
**2026-12-26 – 2026-12-27** · Tags: `v3.0.0`, `v3.1.0`, `v3.2.0`, `v3.3.0`, `v3.4.0`

- **`v3.4.0` — NOX Toolbox UI & Daily Utilities**: Dedicated `NOX Toolbox` tab with Always-on-Top Window Pin, Screen Color Picker (HEX/RGB/HSL), and Pinned Clipboard Ring Buffer.
- **`v3.3.0` — System & Storage Power Modules**: Parallel Disk Space Analyzer, 1-Click Winget App Updater, Win32 SCM Service & Scheduled Task Manager, and Boot Time Analyzer.
- **`v3.2.0` — Native Rust Click-Through OSD**: Zero-injection native Win32 layered OSD (`NOXAgent --osd`) with `< 10 MB` combined RAM.
- **`v3.1.0` — 1-Click SHA-256 Auto-Updater**: SemVer checker, ~1 MB patch selector, and strict `SHA256SUMS.txt` verification.
- **`v3.0.0` — Native Rust `NOXAgent.exe` (~5.8 MB RAM)**: Standalone 24/7 engine with `GetIfTable2` traffic, SwapGuard, Game Booster, CPU-Hog Guard, and `--self-check` / `--exit` / `--launch-ui`.

---

## [v2.5.0] – [v2.8.2] — Network Forensics, SwapGuard, CPU-Hog Guard & Cross-Platform
**2026-12-24 – 2026-12-26** · Tags: `v2.5.0` → `v2.8.2`

- **`v2.8.2`**: 3-second delayed rich hover tooltips across all 170 buttons, 5-tab Help & Manuals, tiny ~1 MB Patch Installer (`NOXToolkit-Patch.iss`), single-runner macOS CI.
- **`v2.8.0` – `v2.8.1`**: Bill2-style opt-in CPU-Hog Guard + persistent per-app Affinity/Priority/Eco rules; dark theme text & layout polish across all tabs.
- **`v2.7.0` – `v2.7.2`**: Public Open Source (**GNU GPLv3**), Cross-Platform Avalonia 11 Desktop Edition (Windows/macOS/Linux), 1-file native installers (`.exe`, `.dmg`, `.deb`) + 1-line install scripts.
- **`v2.6.0` – `v2.6.1`**: `I Wanna Know More` deep forensic report (`SourceURL`, `WinVerifyTrust`, reverse-DNS, exact CPU/RAM/Disk I/O), `Cut Net` (`SetTcpEntry`), 100% network persistence, and `Per Hour / Day / Week / Month` analytics.
- **`v2.5.0` – `v2.5.1`**: Absorbed `SwapGuard`, `McRamCleaner`, and `McGameFocus`; Per-Process RAM Cap; Decimal SI units (`1 MB = 1,000 KB`); direct Windows Service stop & service-scoped Firewall blocking.

---

## [v1.0.0] – [v2.4.2] — Foundation, Universal Game Booster & Network Suite
**Pre-Git – 2026-12-24** · Tags: `v2.1.0` → `v2.4.2`

- **`v2.4.0` – `v2.4.2`**: Grouped Left Navigation Sidebar, native Windows Taskbar Network Monitor (+ Today/Session total), exact `GetIfTable2` NIC filtering, ultra-light on-demand tray mode.
- **`v2.3.0`**: Per-App ETW Network Monitor + "Initiated By" launch chain, Floating Speed Pill, Level-2 Zero-Overhead Gaming Focus with 100% Auto-Undo.
- **`v2.2.0` – `v2.2.4`**: Universal Auto Game Booster (Intel/AMD/NVIDIA/custom PCs), dedicated Game Booster tab, real CPU % lock GUIDs, full 54-file safety & hardening audit.
- **`v2.0.0` – `v2.1.4`**: Rebrand to **NOX Toolkit**, 9-mode Set My PC, CPU Performance Lock (30–100%), Multi-Screen Display Studio, Hardware Health, Thermal Guard, PC Care & Safe Debloater, RAM Care.
- **`v1.0.0` – `v1.5.0`**: Original anti-cheat-safe ETW OSD, Custom Line Builder, NVAPI/NVML strict undervolt (`≤ 975 mV`), and Razer Blade EC HID fan control.

---

## Quick Rollback Reference

| Tag | Codename |
| --- | --- |
| `v4.3.0` | Offline AV & YARA Packs, AMD/Intel GPU Tuning & Windows OCR |
| `v4.2.0` | Cockpit UI, 6 Live Themes, 12-Tab Suite & Unified Rust Mode |
| `v4.1.0` | Universal FPS Fix, Security Scanner & What's New Updater |
| `v4.0.3` | Ultra-Deep Debug Hardening Complete |
| `v4.0.0` | NOX Toolbox Suite (Stage 7) |
| `v3.0.0` | Native Rust `NOXAgent.exe` |
| `v2.8.2` | 3s Hover Tooltips, Manuals & ~1 MB Patcher |
| `v2.7.2` | Single-File Native Installers (EXE/DMG/DEB) |
| `v2.5.0` | SwapGuard, RAM Cap & SI Units |
| `v2.1.0` | First Git Tag Baseline |
