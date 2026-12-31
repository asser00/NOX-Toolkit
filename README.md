# NOX Toolkit

[![Version](https://img.shields.io/badge/version-v4.4.0-ff6b2b.svg)](CHANGELOG.md)
[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-38bdf8.svg)](#cross-platform-support-windows--macos--linux)
[![.NET](https://img.shields.io/badge/.NET-10.0-512bd4.svg)](https://dotnet.microsoft.com/)

<img width="1126" height="740" alt="image" src="https://github.com/user-attachments/assets/d8382e84-110a-43c1-9b0c-ad015cc8ec27" />


**NOX Toolkit** is a free, open-source, **anti-cheat-safe**, all-in-one **System Performance, Hardware Monitoring, In-Game OSD, Game Booster, Network Forensic Inspector, SwapGuard & PC Care Suite**.

Designed to replace **RivaTuner / RTSS, TrafficMonitor, AppNetworkCounter, SwapGuard, McRamCleaner, and McGameFocus** in one ultra-lightweight desktop application — with **zero game DLL injection**, **strict hardware safety guards**, and **native 1-file installers for Windows, macOS, and Linux**.

---

## ⚡ Easy Install (1-File Native Installers — No .NET Required)

Download the single installer for your OS from **[GitHub Releases](https://github.com/asser00/NOX-Toolkit/releases)**:

| Operating System | 1-File Installer | How to Install |
|---|---|---|
| **Windows 10 / 11 (x64)** | **`NOXToolkit-Setup-win-x64.exe`** | Double-click → Next → Install (includes Start Menu, Desktop shortcut & Windows Uninstaller) |
| **macOS (Apple Silicon)** | **`NOXToolkit-osx-arm64.dmg`** | Double-click `.dmg` → drag **NOX Toolkit.app** into **Applications** |
| **macOS (Intel)** | **`NOXToolkit-osx-x64.dmg`** | Double-click `.dmg` → drag **NOX Toolkit.app** into **Applications** |
| **Linux (Ubuntu / Debian x64)** | **`nox-toolkit_*_amd64.deb`** | Double-click or run `sudo apt install ./nox-toolkit_*_amd64.deb` |

### Or Install via Terminal (1-Line Command)
- **Windows (PowerShell)**: `irm https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/Install-NOXToolkit.ps1 | iex`
- **macOS / Linux (Bash)**: `curl -fsSL https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/install.sh | bash`

---

## Cross-Platform Support (Windows · macOS · Linux)

NOX Toolkit ships in **two synchronized editions** sharing the same `.NET 10` codebase:

| Edition | Project | Supported OS | Architecture & Capabilities |
|---|---|---|---|
| **Windows Flagship Edition** | `src/NOXtuner.App` (WPF) | **Windows 10 / 11 (x64)** | Full 10-page Pro Sidebar UI + Borderless Anti-Cheat-Safe ETW OSD + Native Windows 11/10 Taskbar Network Monitor + Level-2 Game Booster + SwapGuard + Per-Process RAM Cap + GPU Tuning/Undervolt/Fan Curve + Multi-Screen Display Studio + Forensic Inspector (`WinVerifyTrust`, Delivery Optimization `SourceURL`, `SetTcpEntry`) |
| **Cross-Platform Desktop Edition** | `src/NOXtuner.Desktop` (Avalonia UI) + `src/NOXtuner.CrossPlatform` | **Windows · macOS (Apple Silicon & Intel) · Linux (x64)** | Native cross-platform UI with OS-native backends: **Linux** (`/proc/stat`, `/proc/meminfo`, `/proc/net/dev`, `/sys/class/thermal`, `nvidia-smi`), **macOS** (`sysctl`, `vm_stat`, `netstat -ib`, `ps`), and **Windows** (`GlobalMemoryStatusEx`, `NetworkInterface`, `nvidia-smi`). Live CPU/RAM/Swap/GPU telemetry, Persistent SI Network Traffic (`Per Hour` / `Per Day` / `Per Week` / `Per Month`), Top Processes (RAM & Swap), and Safe Process Control |

Automated **GitHub Actions CI** (`.github/workflows/build-release.yml`) builds and tests all three operating systems on every push and packages standalone binaries on every `v*` release tag.

---

## Flagship Features (Windows Edition)

### 1. Anti-Cheat-Safe Dashboard & Custom OSD Builder
- **Zero DLL Injection**: Reads live **FPS, 1% Low, 0.1% Low, and Frame-Time (ms)** directly from Windows ETW (`DXGI / D3D9 / DWM`), making it safe for **EAC, BattlEye, Vanguard, and VAC**.
- **Custom Line & Item Builder**: Control exact lines, `Max Lines`, `Items / Line (Wrap)`, separators (`|`, `•`, `/`), **Vertical Stacked** or **Horizontal Bar** layout, **Dynamic Thermal Colors** (Green `< 70°C` → Amber `70–81°C` → Red `≥ 82°C`), font family/weight/size/shadow/opacity, **28 live metrics**, and **Light / Balanced / Heavy** refresh modes.
- **CSV Benchmark Logger & Before/After Comparison**: Record runs to CSV and compare exact FPS, 1% Low, Temp, and Wattage deltas.

### 2. Universal Auto Game Booster & Level-2 Gaming Focus
- **Works on Every PC** (Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops & custom desktops).
- Automatically detects **Steam, Epic, Riot, Xbox, GOG, EA, Ubisoft, Battle.net, Minecraft, Unreal Engine**, custom games, and fullscreen 3D games (`ETW ≥ 15 FPS`) with **0% idle overhead**.
- **While Gaming**:
  - **High CPU Priority + P-Cores** (disables EcoQoS on the game) + **High-Performance dGPU (`GpuPreference=2;`)** + native **Windows Game Mode**.
  - **Background Noise Suppression**: Throttles non-essential background apps to `BelowNormal` + Efficiency Mode while protecting OS, audio, GPU drivers, anti-cheat, and your **Keep Unthrottled** list (`Discord`, `OBS`, `Voicemeeter`).
  - **SwapGuard Anti-Stutter**: Pulls active game memory out of `pagefile.sys` back into physical RAM (`PrefetchVirtualMemory`, strictly reserving **2.5 GB free physical RAM**), runs **Swap-Safe Physical Page Combining + 2-Pass Standby Purge**, and optionally closes & **auto-relaunches** selected or heavy swap-bloating apps (`≥ 250 MB` private or `≥ 100 MB` in swap) + shuts down idle **WSL2 (`vmmem`)**.
  - **Level-2 Ultra-Lean Focus**: Suspends heavy NOX monitors, pauses verified-running `WSearch` / `BITS` / `DoSvc` (optional `SysMain`), enables `1 ms` timer resolution, drops NOX Toolkit to `BelowNormal`, and **100% auto-restores** everything on game exit — with crash/power-loss recovery via `active_game_focus.json`.

### 3. Network Traffic, Per-App Initiator & "I Wanna Know More" Forensic Inspector
- **Exact Byte-Accurate Live Speed & Persistent Traffic**: Uses direct Win32 `iphlpapi.dll` `GetIfTable2` (`MIB_IF_ROW2`, eliminating NDIS filter duplication) with **Decimal SI internet units (`1 KB = 1,000 B`, `1 MB = 1,000 KB`, `1 GB = 1,000 MB`)**.
- **Native Windows 11/10 Taskbar Network Monitor + Floating Speed Pill**: Docks beside the system tray showing live `↑ Up / ↓ Down` speed + **Total Traffic (`TODAY` / `SESSION`)**, adapts to Light/Dark themes & DPI, and auto-hides in fullscreen games.
- **Per-App Usage & "Who Started This Process"**: Non-exclusive `Microsoft-Windows-Kernel-Network` ETW tracking that splits `svchost.exe` by exact hosted Windows Service (`Delivery Optimization (DoSvc)`, `Windows Update (wuauserv)`, `DNS Client`, etc.).
- **1-Click Network Controls**:
  - **`Cut Net`**: Immediately severs active IPv4 TCP connections via `SetTcpEntry(MIB_TCP_STATE_DELETE_TCB)`.
  - **`Block Net` / `Block IP`**: Reversible Windows Firewall rules for **any** app, **service-scoped** rules (`service=DoSvc`) for Windows Services, or **remote IP** blocks — automatically cutting live sockets so downloads drop to `0.0 KB/s` instantly.
  - **`Stop Service` / `End Task`**: Cleanly stops non-critical Windows Services (like `DoSvc`, `BITS`, `wuauserv`) via Win32 SCM or terminates user apps with fail-closed BSOD protection.
- **"I Wanna Know More" Deep Forensic Report** (double-click any app or click **`I Wanna Know More`**):
  - **Active Download Details**: Exact **`SourceURL`** and **`PredefinedCallerApplication`** from Windows Delivery Optimization / BITS, progress `%` & exact bytes, transfer mode (HTTP vs P2P), current rate (`%` of downlink), and grouped reverse-DNS TCP connections (`IP:Port (hostname) × N`).
  - **Process & Security Identity**: PID, Executable + flags, live **`WinVerifyTrust` Authenticode Signature**, Hosted Service config/trigger, Account + Session + Elevation, Parent/Child tree, Start time, Memory (Working Set & Private), CPU / Threads / Handles, and exact Disk Read/Write I/O bytes.
- **100% Network Persistence & Selectable Period Analytics**: Saves Session, Peaks, Per-App totals, and **168-hour / 365-day / 24-month** history across restarts, with clickable **`Per Hour` · `Per Day` · `Per Week` · `Per Month`** usage & connection counts.

### 4. SwapGuard, Deep RAM Care & Per-Process RAM Cap
- **Live Physical RAM, Commit Charge & `pagefile.sys` Telemetry** + per-app **Estimated Paged-Out (Swap) MB** (`Sort: RAM` ↔ `Sort: Swap`).
- **Kernel Physical Page Combining** (`SystemCombinePhysicalMemoryInformation`) + **Swap-Safe 2-Pass Standby Purge** + manual **Deep Clean** (System File Cache + Modified Page List + Page Combining + Standby) + **WSL2 Off**.
- **Per-Process RAM Cap**: **Soft Working-Set Cap** (`SetProcessWorkingSetSizeEx`, `128 MB – 8 GB`, safe/recommended) + optional **Hard Job Object Memory Cap** (`JOB_OBJECT_LIMIT_PROCESS_MEMORY`) — auto-released on exit.
- **Windows Pagefile Policy Manager**: Configure System Managed vs Fixed Cap (`4–32 GB`) and `ClearPageFileAtShutdown`.

### 5. GPU Tuning, Strict Undervolt, CPU Control & Multi-Screen Display Studio
- **GPU Tuning**: Power/Temp limits, Core & Memory offsets, **Strict Undervolt-Only Cap (`650–975 mV` — overvolting is blocked in code)**, and interactive **Fan Curve** (NVAPI + Razer Blade EC HID, `30%` safe floor, `100%` emergency override at `≥ 88°C`, auto-restore on exit).
- **CPU Performance Lock (`30%–100%`) + Forced Kernel CPU Limiter**: Power plan ceiling (`PROCTHROTTLEMAX` + `PROCFREQMAX` + Turbo Boost) plus Windows Job Object Hard CPU Rate Control & Core Affinity masking.
- **Multi-Screen Display Studio**: Per-monitor Brightness (WMI + DDC/CI), Contrast, Warmth/Blue-Light Filter, Gamma, RGB Balance, Deep Black Floor, Color Enhancement S-Curve, **OLED** & **IPS → OLED-Like** presets, multi-step Undo, and Day/Night Auto-Schedule.
- **Set My PC (9 Modes)**, **PC Cleaner (Dry-Run Preview)**, **Safe Reversible Debloater**, **Startup Manager**, **Hardware Health (Battery Wear + SSD SMART)**, **Thermal Guard**, and **Export/Import Config Bundles (`.json`)**.

---

## Global Hotkeys (Windows)
- **`Ctrl + Shift + O`** — Toggle In-Game Overlay (OSD)
- **`Ctrl + Shift + M`** — Open Quick Floating Mode Switcher

---

## Build, Test & Run From Source

### Prerequisites
- **[.NET 10 SDK](https://dotnet.microsoft.com/download)** (Windows, macOS, or Linux)

### 1. Windows Flagship Edition (WPF — Full Feature Set)
```powershell
git clone https://github.com/asser00/NOX-Toolkit.git
cd NOX-Toolkit

# Build & run all unit tests (106+ tests)
dotnet build NOXtuner.sln -c Release
dotnet test NOXtuner.sln -c Release --no-build

# Run (requests Administrator for ETW, Firewall, SwapGuard & Tuning)
.\src\NOXtuner.App\bin\x64\Release\net10.0-windows\NOXToolkit.exe

# Optional: Single-file self-contained Windows publish
.\scripts\Build-SingleFileRelease.ps1
```

### 2. Cross-Platform Desktop Edition (Windows · macOS · Linux)
```bash
git clone https://github.com/asser00/NOX-Toolkit.git
cd NOX-Toolkit

# Build & run cross-platform unit tests on Windows, macOS, or Linux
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

Every release is tagged in Git (`v2.1.0` → `v2.7.0`). See [CHANGELOG.md](CHANGELOG.md) for the complete version-by-version history.

```powershell
# List all tagged versions
.\scripts\Rollback-Version.ps1 -List

# Roll back cleanly to any version
.\scripts\Rollback-Version.ps1 -Version v2.6.1
```

---

## Security & Safety Design
- **Fail-Closed Process Protection**: Never terminates, suspends, or caps critical OS processes (`csrss`, `lsass`, `smss`, `dwm`, Session 0 critical services) or anti-cheat engines (`EasyAntiCheat`, `BEService`, `vgc`).
- **PID-Reuse Guards**: Verifies exact process creation timestamps before resuming, restoring priority, or releasing caps.
- **Hardware Guards**: GPU voltage is hard-capped at `≤ 975 mV` (undervolt only); fan curves enforce a `30%` minimum floor and `100%` emergency override at `≥ 88°C`, always restoring automatic fan control on exit or crash.
- **Crash-Safe Recovery**: Level-2 Gaming Focus persists `active_game_focus.json` so paused services, frozen apps, and closed apps auto-recover even after a sudden crash or power loss.

---

## License

**NOX Toolkit** is open-source software licensed under the **[GNU General Public License v3.0 (GPL-3.0-or-later)](LICENSE)**.

You are free to use, study, modify, and share NOX Toolkit — and any distributed modifications must remain open-source under GPLv3.
