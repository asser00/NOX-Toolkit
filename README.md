# NOX Toolkit

[![Version](https://img.shields.io/badge/version-v4.4.0-ff6b2b.svg)](CHANGELOG.md)
[![License: PolyForm Strict 1.0.0](https://img.shields.io/badge/License-PolyForm%20Strict%201.0.0-orange.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-38bdf8.svg)](#cross-platform--native-rust-architecture)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4.svg)](https://dotnet.microsoft.com/)
[![Rust](https://img.shields.io/badge/Rust-NOXAgent%20%2B%20UI-dea584.svg)](src/NOXAgent)

<img width="1126" height="740" alt="image" src="https://github.com/user-attachments/assets/d8382e84-110a-43c1-9b0c-ad015cc8ec27" />


**NOX Toolkit** is a free, source-available, **anti-cheat-safe**, all-in-one **System Performance, Hardware Monitoring, In-Game OSD, Game Booster, Network Forensic Inspector, SwapGuard, Multi-Vendor GPU Tuner, Offline AV/YARA Security Scanner & Native Rust Utility Suite**.

Designed to replace **RivaTuner / RTSS, TrafficMonitor, AppNetworkCounter, SwapGuard, McRamCleaner, and McGameFocus** in one ultra-lightweight desktop application — with **zero game DLL injection**, **strict hardware safety guards**, and **native 1-file installers for Windows, macOS, and Linux**.

---

## ⚡ Easy Install (1-File Native Installers — No .NET Required)

Download the installer for your OS from **[GitHub Releases](https://github.com/asser00/NOX-Toolkit/releases)**:

| Operating System / Package | Installer | How to Install |
|---|---|---|
| **Windows 10 / 11 (x64)** | **`NOXToolkit-Setup-win-x64.exe`** | Double-click → Next → Install (Start Menu, Desktop shortcut, Uninstaller, `NOXAgent.exe` & `NOXToolkitRust.exe`) |
| **Windows Fast Patch (~1 MB)** | **`NOXToolkit-Patch-v*-win-x64.exe`** | Incremental patch for existing modular Windows installs (updates app, Core, `NOXAgent.exe` & `NOXToolkitRust.exe` while keeping profiles) |
| **macOS (Apple Silicon)** | **`NOXToolkit-osx-arm64.dmg`** | Double-click `.dmg` → drag **NOX Toolkit.app** into **Applications** |
| **macOS (Intel)** | **`NOXToolkit-osx-x64.dmg`** | Double-click `.dmg` → drag **NOX Toolkit.app** into **Applications** |
| **Linux (Ubuntu / Debian x64)** | **`nox-toolkit_*_amd64.deb`** | Double-click or run `sudo apt install ./nox-toolkit_*_amd64.deb` |

### Or Install via Terminal (1-Line Command)
- **Windows (PowerShell)**: `irm https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/Install-NOXToolkit.ps1 | iex`
- **macOS / Linux (Bash)**: `curl -fsSL https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/install.sh | bash`

Package manifests for **Winget** ([packaging/winget/NOXROV.NOXToolkit.yaml](packaging/winget/NOXROV.NOXToolkit.yaml)) and **Homebrew Cask** ([packaging/homebrew/nox-toolkit.rb](packaging/homebrew/nox-toolkit.rb)), plus maintainer automation & SignPath open-source code-signing docs ([packaging/DISTRIBUTION_AND_SIGNING.md](packaging/DISTRIBUTION_AND_SIGNING.md)), are included in the repository.

---

## Cross-Platform & Native Rust Architecture

NOX Toolkit ships as a synchronized **`.NET 10` + Native Rust** suite:

| Component | Project | Supported OS | Architecture & Capabilities |
|---|---|---|---|
| **Windows Flagship Edition** | `src/NOXtuner.App` (WPF) | **Windows 10 / 11 (x64)** | **12-Tab Cockpit UI with 6 Live Themes** (`NOX Ember`, `Cyber Telemetry`, `Bio-Grid Emerald`, `Amethyst Pulse`, `Crimson Stealth`, `Arctic Glass` + Windows DWM dark/light titlebar sync), Borderless Anti-Cheat-Safe ETW OSD, Level-2 Game Booster, SwapGuard, Per-Process RAM Cap, Universal Multi-Vendor GPU Tuning, Multi-Screen Display Studio, Offline AV/YARA Scanner, Windows OCR Snip, Winget Updater & Forensic Network Inspector |
| **Native Rust Background Agent** | `src/NOXAgent` (`NOXAgent.exe`) | **Windows 10 / 11 (x64)** | Ultra-lean native Win32 daemon (~471 KB binary, ~8 MB RAM): 24/7 system tray icon & live menu, global hotkeys, native GDI taskbar speed monitor, standalone anti-cheat-safe OSD, Game Booster, CPU Hog Guard & 60s-cooldown Auto-RAM Trim |
| **Native Rust UI** | `src/NOXToolkitRust` (`NOXToolkitRust.exe`) | **Windows 10 / 11 (x64)** | 11-tab native Win32 Rust UI (~444 KB binary) with Game Booster, Swap & RAM, OSD & Hotkeys, live `agent_config.json` hot-reload, and **Unified Rust Mode** (auto-engages while gaming and restores on exit) |
| **Cross-Platform Desktop Edition** | `src/NOXtuner.Desktop` (Avalonia UI) + `src/NOXtuner.CrossPlatform` | **Windows · macOS (Apple Silicon & Intel) · Linux (x64)** | Native cross-platform UI with OS-native telemetry & system controls: **Linux** (`/proc/stat`, `/proc/meminfo`, `/proc/net/dev`, `/sys/class/thermal`, `nvidia-smi`, `ss`, `ufw`, `ddcutil`), **macOS** (`sysctl`, `vm_stat`, `netstat -ib`, `ps`, `lsof`, `pfctl`, `m1ddc`), and **Windows** (`GlobalMemoryStatusEx`, `NetworkInterface`, `nvidia-smi`, `netsh`). Persistent SI Network Traffic (`Per Hour` / `Per Day` / `Per Week` / `Per Month`), Top Processes (RAM & Swap), active connections, firewall rules, monitor brightness & Safe Process Control |

Automated **GitHub Actions CI** (`.github/workflows/build-release.yml`) builds and tests all `.NET` and Rust targets on every push and packages standalone binaries, installers, and `SHA256SUMS.txt` on every `v*` release tag.

---

## Flagship Features (Windows Edition)

### 1. Anti-Cheat-Safe Dashboard, SSD Telemetry & Custom OSD Builder
- **Zero DLL Injection & Universal FPS**: Reads live **FPS, 1% Low, 0.1% Low, and Frame-Time (ms)** directly from Windows ETW (`DXGI / D3D9 / DWM` + `Microsoft-Windows-DxgKrnl` for OpenGL/Minecraft `javaw`, Vulkan, DX11/DX12, plus UWP child PID resolution inside `ApplicationFrameHost.exe`), making it safe for **EAC, BattlEye, Vanguard, and VAC**.
- **Live SSD / NVMe Temperature**: Monitors drive temperature in the Dashboard and OSD (`{SsdTemp}`) with dynamic thermal coloring (`Green < 60°C`, `Amber 60–74°C`, `Red ≥ 75°C`).
- **Custom Line & Item Builder**: Control exact lines, `Max Lines`, `Items / Line (Wrap)`, separators (`|`, `•`, `/`), **Vertical Stacked** or **Horizontal Bar** layout, **Dynamic Thermal Colors** (`Green < 70°C` → `Amber 70–81°C` → `Red ≥ 82°C`), font family/weight/size/shadow/opacity, **29 live metrics**, and **Light / Balanced / Heavy** refresh modes.
- **CSV Benchmark Logger & Post-Game Session Reports**: Record runs to CSV, compare exact FPS / 1% Low / Temp / Wattage deltas, and review automatic post-game summaries (Avg FPS, 1% Low, Peak CPU/GPU Temps, Reclaimed RAM & Data Used).

### 2. Universal Auto Game Booster & Level-2 Gaming Focus
- **Works on Every PC** (Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops & custom desktops).
- Automatically detects **Steam, Epic, Riot, Xbox, GOG, EA, Ubisoft, Battle.net, Minecraft, Unreal Engine**, custom games, and fullscreen 3D games (`ETW ≥ 15 FPS`) with **0% idle overhead**.
- **While Gaming**:
  - **High CPU, I/O & Memory Priority + P-Cores** (disables EcoQoS on the game) + **High-Performance dGPU (`GpuPreference=2;`)** + native **Windows Game Mode**.
  - **Background Noise Suppression**: Throttles non-essential background apps to `BelowNormal` + Efficiency Mode + VeryLow I/O/Memory priority while protecting OS, audio, GPU drivers, anti-cheat, and your **Keep Unthrottled** list (`Discord`, `OBS`, `Voicemeeter`).
  - **SwapGuard Anti-Stutter**: Trims idle working sets before purging Standby, pulls active game memory out of `pagefile.sys` back into physical RAM (`PrefetchVirtualMemory`, strictly reserving **2.5 GB free physical RAM**), runs **Swap-Safe Physical Page Combining + Standby Purge**, and optionally closes & **auto-relaunches** selected or heavy swap-bloating apps (`≥ 250 MB` private or `≥ 100 MB` in swap) + shuts down idle **WSL2 (`vmmem`)**.
  - **Level-2 Ultra-Lean Focus & Unified Rust Mode**: Optionally swaps the WPF cockpit UI into `NOXToolkitRust.exe` while gaming, suspends heavy NOX monitors, pauses verified-running `WSearch` / `BITS` / `DoSvc` (optional `SysMain`), enables `1 ms` timer resolution, drops NOX Toolkit to `BelowNormal`, and **100% auto-restores** everything on game exit — with crash/power-loss recovery via `active_game_focus.json`.

### 3. Network Traffic, Per-App Initiator & "I Wanna Know More" Forensic Inspector
- **Exact Byte-Accurate Live Speed & Persistent Traffic**: Uses direct Win32 `iphlpapi.dll` `GetIfTable2` (`MIB_IF_ROW2`, eliminating NDIS filter duplication) with **Decimal SI internet units (`1 KB = 1,000 B`, `1 MB = 1,000 KB`, `1 GB = 1,000 MB`)**.
- **Native Windows 11/10 Taskbar Network Monitor + Floating Speed Pill**: Docks beside the system tray showing live `↑ Up / ↓ Down` speed + **Total Traffic (`TODAY` / `SESSION`)**, adapts to Light/Dark themes & DPI, switches `MB/s ↔ Mbps`, and auto-hides in fullscreen games.
- **Per-App Usage & "Who Started This Process"**: Non-exclusive `Microsoft-Windows-Kernel-Network` ETW tracking that splits `svchost.exe` by exact hosted Windows Service (`Delivery Optimization (DoSvc)`, `Windows Update (wuauserv)`, `DNS Client`, etc.).
- **1-Click Network Controls**:
  - **`Cut Net`**: Immediately severs active IPv4 TCP connections via `SetTcpEntry(MIB_TCP_STATE_DELETE_TCB)`.
  - **`Block Net` / `Block IP`**: Reversible Windows Firewall rules for **any** app, **service-scoped** rules (`service=DoSvc`) for Windows Services, or **remote IP** blocks — automatically cutting live sockets so downloads drop to `0.0 KB/s` instantly.
  - **`Stop Service` / `End Task`**: Cleanly stops non-critical Windows Services (`DoSvc`, `BITS`, `wuauserv`) via Win32 SCM or terminates user apps with fail-closed BSOD protection.
- **"I Wanna Know More" Deep Forensic Report** (double-click any app or click **`I Wanna Know More`**):
  - **Active Download Details**: Exact **`SourceURL`** and **`PredefinedCallerApplication`** from Windows Delivery Optimization / BITS, progress `%` & exact bytes, transfer mode (HTTP vs P2P), current rate (`%` of downlink), and grouped reverse-DNS TCP connections (`IP:Port (hostname) × N`).
  - **Process & Security Identity**: PID, Executable + flags, live **`WinVerifyTrust` Authenticode Signature**, Hosted Service config/trigger, Account + Session + Elevation, Parent/Child tree, Start time, Memory (Working Set & Private), CPU / Threads / Handles, and exact Disk Read/Write I/O bytes.
- **100% Network Persistence & Selectable Period Analytics**: Saves Session, Peaks, Per-App totals, and **168-hour / 365-day / 24-month** history across restarts, with clickable **`Per Hour` · `Per Day` · `Per Week` · `Per Month`** usage & connection counts, plus 1-click **Flush DNS**.

### 4. SwapGuard, Deep RAM Care & Per-Process RAM Cap
- **Live Physical RAM, Commit Charge & `pagefile.sys` Telemetry** + per-app **Estimated Paged-Out (Swap) MB** (`Sort: RAM` ↔ `Sort: Swap`).
- **Kernel Physical Page Combining** (`SystemCombinePhysicalMemoryInformation`) + **Swap-Safe 2-Pass Standby Purge** + manual **Deep Clean** (System File Cache + Modified Page List + 2-Pass Page Combining + 3-Pass Standby) + **WSL2 Off** + **Auto Self-RAM Cap (`> 110 MB`)**.
- **Per-Process RAM Cap**: **Soft Working-Set Cap** (`SetProcessWorkingSetSizeEx`, `128 MB – 8 GB`, safe/recommended) + optional **Hard Job Object Memory Cap** (`JOB_OBJECT_LIMIT_PROCESS_MEMORY`) — auto-released on exit.
- **Windows Pagefile Policy Manager**: Configure System Managed vs Fixed Cap (`4–32 GB`) and `ClearPageFileAtShutdown`.

### 5. Universal Multi-Vendor GPU Tuning, CPU Control & Multi-Screen Display Studio
- **Universal Multi-Vendor GPU Tuning** (`GpuTuningProviderFactory` — auto-detects `NVIDIA → AMD → Intel → Universal PC`):
  - **NVIDIA (`NVAPI`)**, **AMD Radeon (`ADL2` / `ADLX` via `atiadlxx.dll` / `amdadlx64.dll`)**, and **Intel Arc / Iris Xe (`IGCL` via `ControlLib.dll`)** support for Power Limit, Temperature Limit, Core/Memory offsets (where supported), **Strict Undervolt-Only Cap (`650–975 mV` / negative-only Intel offsets — overvolting is blocked in code across all vendors)**, and interactive **Fan Curve** (with Razer Blade EC HID support, `30%` safe floor, `100%` emergency override at `≥ 88°C`, and auto-restore on exit).
- **CPU Performance Lock (`30%–100%`) + Forced Kernel CPU Limiter + Thermal Guard**: Unified CPU + Power Plan (`PROCTHROTTLEMAX` + `PROCFREQMAX` + Turbo Boost) plus Windows Job Object Hard CPU Rate Control & Core Affinity masking.
- **Multi-Screen Display Studio**: Dedicated Screens tab with per-monitor Brightness (WMI + DDC/CI), Contrast, Warmth/Blue-Light Filter, Gamma, RGB Balance, Deep Black Floor, Color Enhancement S-Curve, **OLED** & **IPS → OLED-Like** presets, multi-step Undo, and Day/Night Auto-Schedule.
- **Set My PC (9 Modes)**, **PC Cleaner (Dry-Run Preview)**, **Safe Reversible Debloater**, **Startup Manager**, **Hardware Health (Battery Wear + SSD SMART)**, **Export/Import Config Bundles (`.json`)**, and an auto-detected **Razer Blade Control** companion card (hidden when `RazerBladeControl.exe` is not present).

### 6. Native Rust Engine (`NOXAgent.exe` & `NOXToolkitRust.exe`)
- **Stage 2 `NOXAgent.exe` (`v4.4.0`, ~471 KB, ~8 MB RAM)**:
  - Native Win32 system tray icon (`Shell_NotifyIconW`) with live `↓ / ↑ / RAM%` tooltip and quick-action popup menu.
  - Native Win32 GDI taskbar speed monitor (`Shell_TrayWnd` / `TrayNotifyWnd` anchored) with Decimal SI `↑ / ↓` + `DAY`/`SES` totals, fullscreen game auto-hide, and `MB/s ↔ Mbps` toggle.
  - Global Win32 hotkeys (`Ctrl+Shift+O` / `M` / `P`), standalone anti-cheat-safe OSD, Game Booster, CPU Hog Guard, `GetLocalTime` midnight/month traffic rollover, and 60s-cooldown **Auto-RAM Trim** (`EmptyWorkingSet`) with critical/protected process allowlists.
- **Expanded `NOXToolkitRust.exe` (`v4.4.0`, ~444 KB)**:
  - **11 native Win32 tabs** including **Game Booster**, **Swap & RAM** (`Trim Background RAM Now`), and **OSD & Hotkeys** with live `agent_config.json` hot-reload (`#[serde(flatten)]` preserves all advanced settings).

### 7. Offline Multi-Engine Anti-Virus & YARA Security Scanner
- **Local Hash & YARA Engine** (`FileThreatScannerService` + `OfflineSignatureEngine`):
  - Local SHA-256 malware hash database + built-in **YARA-compatible rule engine** (ASCII/`nocase`, hex wildcards `??`, `any of them`, `all of them`, `N of them`) stored in `%LocalAppData%\NOXtuner\security_packs\`.
  - Includes a built-in starter pack (EICAR, shadow-copy wipe behaviors, obfuscated PowerShell cradles, remote process injection triads, credential dumpers, autorun droppers), **Update Offline Pack** (downloads recent MalwareBazaar SHA-256 hashes for 100% offline scanning), and **Import `.yar` / Hashes**.
  - **Static Forensic & Online Checks**: PE/DLL header & Shannon entropy analyzer, imported DLLs & suspicious Win32 API inspection, SHA-256/MD5, Windows Defender CLI offline scan, and optional MalwareBazaar/VirusTotal hash lookup.

### 8. Windows OCR Text Extractor, Modular Toolbox & What's New Updater
- **Windows OCR Screen Text Extractor** (`ScreenOcrService` + `ScreenSnipWindow`): PowerToys-style multi-monitor drag-to-snip overlay powered by built-in Windows 10/11 `Windows.Media.Ocr.OcrEngine` (`0 MB` idle RAM, zero extra dependencies) that copies text straight to your Clipboard and Clipboard History.
- **What's New Auto-Updater & Winget App Updater**: Dedicated **Updates** tab combining bulk Winget app updates with NOX Toolkit's in-app release highlights dialog (`UpdateDialogWindow`), strict HTTPS GitHub origin enforcement, atomic `.part` download, and `SHA256SUMS.txt` verification.
- **Feature Manager & Profile Templates**: Toggle ETW FPS, Per-App Network ETW, Startup Update Check, and Auto Self-RAM Cap, plus 4 starter templates for brand-new profiles.

---

## Global Hotkeys (Windows)
- **`Ctrl + Shift + O`** — Toggle In-Game Overlay (OSD)
- **`Ctrl + Shift + M`** — Open Quick Floating Mode Switcher / Launch UI
- **`Ctrl + Shift + P`** — Toggle Always-on-Top Window Pin

---

## Build, Test & Run From Source

### Prerequisites
- **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (Windows, macOS, or Linux)
- **[Rust Toolchain (`cargo`)](https://rustup.rs/)** *(optional on Windows, required to compile `NOXAgent.exe` & `NOXToolkitRust.exe` from source)*

### 1. Windows Flagship Edition (WPF + Native Rust Companions)
```powershell
git clone https://github.com/asser00/NOX-Toolkit.git
cd NOX-Toolkit

# Build & run all Windows .NET unit tests
dotnet build NOXtuner.sln -c Release
dotnet test NOXtuner.sln -c Release --no-build

# Test & build Native Rust companions directly
cd src\NOXAgent && cargo test && cargo build --release
cd ..\NOXToolkitRust && cargo test && cargo build --release
cd ..\..

# Smoke-test Rust binaries
.\src\NOXAgent\target\release\NOXAgent.exe --self-check
.\src\NOXToolkitRust\target\release\NOXToolkitRust.exe --self-check

# Run Flagship UI (requests Administrator for ETW, Firewall, SwapGuard & Tuning)
.\src\NOXtuner.App\bin\x64\Release\net10.0-windows\NOXToolkit.exe

# Optional: Single-file self-contained Windows publish
.\scripts\Build-SingleFileRelease.ps1
```

### 2. Cross-Platform Desktop Edition (Windows · macOS · Linux)
```bash
git clone https://github.com/asser00/NOX-Toolkit.git
cd NOX-Toolkit

# Build & run cross-platform unit tests on Windows, macOS, or Linux (145 total tests across .NET & Rust)
dotnet build NOXtuner.CrossPlatform.sln -c Release
dotnet test NOXtuner.CrossPlatform.sln -c Release --no-build

# Run native Avalonia desktop app
dotnet run --project src/NOXtuner.Desktop/NOXtuner.Desktop.csproj -c Release
```

#### Publish Standalone Binaries per OS
```bash
# Windows (x64)
dotnet publish src/NOXtuner.Desktop/NOXtuner.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish/desktop-win-x64

# macOS (Apple Silicon / Intel)
dotnet publish src/NOXtuner.Desktop/NOXtuner.Desktop.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -o publish/desktop-osx-arm64
dotnet publish src/NOXtuner.Desktop/NOXtuner.Desktop.csproj -c Release -r osx-x64   --self-contained true -p:PublishSingleFile=true -o publish/desktop-osx-x64

# Linux (x64)
dotnet publish src/NOXtuner.Desktop/NOXtuner.Desktop.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish/desktop-linux-x64
```

---

## Versioning & Instant Rollback

Every release is tagged in Git (`v2.1.0` → `v4.4.0`). See [CHANGELOG.md](CHANGELOG.md) for the complete version-by-version history.

```powershell
# List all tagged versions
.\scripts\Rollback-Version.ps1 -List

# Roll back cleanly to any version
.\scripts\Rollback-Version.ps1 -Version v4.4.0
```

---

## Security & Safety Design
- **Fail-Closed Process Protection**: Never terminates, suspends, trims, or caps critical OS processes (`csrss`, `lsass`, `smss`, `dwm`, Session 0 critical services) or anti-cheat engines (`EasyAntiCheat`, `BEService`, `vgc`).
- **PID-Reuse Guards**: Verifies exact process creation timestamps (`GetProcessTimes`) before resuming, restoring priority, or releasing caps.
- **Hardware Guards**: GPU voltage is hard-capped at `≤ 975 mV` across NVIDIA, AMD, and Intel (undervolt only); fan curves enforce a `30%` minimum floor and `100%` emergency override at `≥ 88°C`, always restoring automatic fan control on exit or crash.
- **Auto-Updater Integrity**: Enforces HTTPS GitHub release origins, atomic `.part` staging, and `SHA256SUMS.txt` verification before running updates.
- **Crash-Safe Recovery**: Level-2 Gaming Focus persists `active_game_focus.json` so paused services, frozen apps, Unified Rust Mode, and closed apps auto-recover even after a sudden crash or power loss.

---

## License

**NOX Toolkit** is source-available software licensed under the **[PolyForm Strict License 1.0.0](LICENSE)**.

- **Permitted**: Read the source code, study/learn from how it works, and compile or run it for your own personal use.
- **Not Permitted**: Redistributing, republishing, rebranding, or commercially distributing the source code or compiled binaries without prior written permission from **NOXROV (`asser00`)**.
- *Note*: Earlier tagged releases (`v2.7.0`–`v4.4.0`) remain under their original GNU GPLv3 license.
