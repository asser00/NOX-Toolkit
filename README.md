# NOX Toolkit v2.0

A lightweight, **anti-cheat-safe**, universal Windows 10/11 **Performance, Monitoring, OSD, Display & PC Care Suite** (formerly NOXtuner). Works on **any** laptop or desktop PC with zero game DLL injection.

## Hotkeys
- **`Ctrl + Shift + O`** — Toggle In-Game Overlay (OSD)
- **`Ctrl + Shift + M`** — Open Quick Floating Mode Switcher

## Tabs & Features
1. **Dashboard** — Anti-cheat-safe ETW FPS / 1% Low / Frame-Time graph, CPU & GPU telemetry (including live GPU Voltage `mV`), System RAM / GPU VRAM / Active Process RAM cards, and CSV Benchmark Logger.
2. **Set My PC (9 Modes)** — One-click editable presets: **Gaming**, **Rendering / 3D**, **Programming**, **Work / Office**, **Movie / Media**, **Night / Reading**, **Battery / Travel**, **Streaming**, and **Stock / Reset**.
3. **CPU Performance (30%–100% Lock)** — Universal `powrprof.dll` processor ceiling enforcing `PROCTHROTTLEMAX` + hard `PROCFREQMAX` MHz cap + Turbo Boost control (works on Intel & AMD with zero kernel drivers).
4. **OSD Layout (Line & Item Builder)** — Custom lines, `Max Lines`, `Items / Line (Wrap)`, separator styles, **Vertical Stacked / Horizontal Bar** modes, **Dynamic Thermal Colors** (Green `< 70°C` → Amber `70–81°C` → Red `≥ 82°C`), live in-tab preview box, font family/thickness/size/shadow/colors, 25 live metrics (including Network **Ping** & **Jitter**), and **Light / Balanced / Heavy** performance modes.
5. **GPU Tuning** — Power/Temp limits, Core & Memory clock offsets, **Strict Undervolt-Only Cap (`650–975 mV`, zero overvolt possible)**, and custom **Fan Curve** (Desktop NVAPI + **Razer Blade EC USB HID**, `30%` safe floor, `100%` emergency override at `≥ 88°C`, auto-restore on exit).
6. **System & Display** — Universal **Screen Brightness** (laptop WMI + external DDC/CI), **Windows Power Plan** switcher, **Battery Wear % & Disk Health**, **Thermal Guard Auto-Action**, and **Memory Maintenance**.
7. **PC Care** — **RAM Care** (top apps + per-app/global trim), **PC Cleaner** (dry-run preview; User/Win Temp, Shader Cache, WU Cache, Recycle Bin, optional Prefetch), **System Restore Point**, **5 reversible Windows tweaks**, **Startup Apps manager**, and curated safe **Bloatware Appx** removal.
8. **Profiles** — Per-game/app auto-switching + **Export / Import Config Bundle (`.json`)**.
9. **`? Help` Button** — Context-aware explanations for every tab plus built-in manuals for GPU OC/Undervolting, CPU Control, RAM Care, Browser hygiene, and SSD maintenance.

## Build, Test & Standalone Publish

```powershell
cd "E:\03_DEVELOPMENT\newlymade progs\NOXtuner"
dotnet build NOXtuner.sln -c Release --no-restore
dotnet test NOXtuner.sln -c Release --no-build
dotnet publish src\NOXtuner.App\NOXtuner.App.csproj -c Release -r win-x64 --self-contained true --no-restore -o publish\NOXToolkit-win-x64
```

Copy `publish\NOXToolkit-win-x64\` to any Windows 10/11 PC to run standalone with zero `.NET` installation required.
