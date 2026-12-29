using System.Windows;
using System.Windows.Interop;
using NOXtuner.App.Interop;

namespace NOXtuner.App;

public partial class HelpWindow : Window
{
    public HelpWindow(string activeTabHeader)
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.EnableDarkTitleBar(hwnd);
        };

        var (title, body) = GetTabGuide(activeTabHeader);
        CurrentTabTitle.Text = title;
        CurrentTabBody.Text = body;

        GpuManualText.Text = GpuManual;
        CpuManualText.Text = CpuManual;
        CareManualText.Text = CareManual;
        NetworkManualText.Text = NetworkManual;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private static (string Title, string Body) GetTabGuide(string header)
    {
        return header switch
        {
            "Dashboard" => (
                "Dashboard Tab — Auto Game Booster, Live Monitoring & Benchmarks",
                "• Auto Game Booster (Easy Mode — Works on Every PC): Automatically detects running games (Steam, Epic, Riot, Minecraft, Xbox, Unreal, or fullscreen 3D games) on Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops & custom builds. Gives the game High CPU Priority + disables EcoQoS (keeps it on fast P-cores), throttles noisy background apps into Efficiency Mode, trims idle RAM, switches to High/Ultimate Performance power, and enables 1 ms system timer resolution — then restores 100% of settings automatically when the game closes!\n\n" +
                "• Frame Rate (ETW Safe): Reads FPS, 1% Low, and frame time directly from Windows' graphics stack (DXGI/D3D9/DWM) with ZERO game DLL injection — safe for anti-cheat multiplayer games.\n\n" +
                "• CPU & GPU Cards: Show live temperatures, clocks (MHz), wattage (W), usage (%), and GPU voltage (mV).\n\n" +
                "• Memory Strip: Shows System RAM, GPU VRAM, and the exact RAM used by the active foreground app/game.\n\n" +
                "• Live Frame-Time Graph & Benchmark Comparison: Record CSV runs before/after tuning and compare exact FPS, 1% Low, Temp & Watt deltas."
            ),
            "Game Booster" => (
                "Game Booster Tab — Dedicated Universal Performance Engine (All PCs)",
                "Designed for EVERY PC (Intel, AMD Ryzen, NVIDIA, AMD Radeon, laptops & custom builds):\n\n" +
                "• Automatic Detection: Watches for Steam, Epic, Riot, Xbox, GOG, EA, Ubisoft, Battle.net, Minecraft, Unreal Engine, custom games, or fullscreen 3D games (ETW ≥ 15 FPS) with 0% idle overhead.\n\n" +
                "• What It Optimizes While You Play:\n" +
                "  1. High CPU Priority + P-Cores (disables Windows EcoQoS on the game).\n" +
                "  2. High-Performance dGPU (GpuPreference=2) + native Windows Game Mode (AutoGameModeEnabled = 1).\n" +
                "  3. Background Noise Suppression (sets non-essential user apps to BelowNormal + Windows Efficiency Mode while protecting OS, audio, GPU drivers, anti-cheat & your Keep-Unthrottled apps like Discord/OBS; drops NOX Toolkit itself to BelowNormal).\n" +
                "  4. Idle RAM Trim on game launch.\n" +
                "  5. Fastest available Power Plan (Ultimate / AMD Ryzen High Performance / High Performance) + 100% CPU (respects Thermal Guard safety if hot).\n" +
                "  6. High-Resolution 1 ms Windows Timer for smoother frame pacing and higher 1% lows.\n\n" +
                "• Running Apps Picker: Manually boost any running app with one click or add it permanently to your Extra Custom Games list.\n" +
                "• Level-2 Zero-Overhead Gaming Focus & SwapGuard (100% Auto-Undo + Crash Recovery): Automatically suspends NOX Toolkit's heavy background monitors (Per-App Network ETW, Taskbar/Floating speed widgets, Auto-RAM scans, Display Schedule), safely pauses running Windows Search (WSearch) & Windows Update transfers (BITS / DoSvc), runs Swap-Safe Physical Page Combining + Standby Purge, pulls your active game's memory out of pagefile.sys back into fast physical RAM (PrefetchVirtualMemory with a strict 2.5 GB RAM safety reserve), and optionally freezes OR gracefully closes & auto-relaunches selected heavy apps (freeing real Commit Charge / swap) + shuts down idle WSL2 (vmmem) — then restores 100% of services, apps, priorities, power plan & timer the second the game exits (or on next startup if power was lost)."
            ),
            "Network" => (
                "Network Tab — Live Speed, Forensics, Force Cut & Period Analytics",
                "Replaces TrafficMonitor + AppNetworkCounter + Process Hacker network tracking in one ultra-light view:\n\n" +
                "• Exact Hardware-NIC Accuracy & Decimal SI Units: Uses Win32 GetIfTable2 (zero NDIS filter inflation — matches Windows Task Manager byte-for-byte) with Decimal SI units (1 KB = 1,000 B, 1 MB = 1,000 KB, 1 GB = 1,000 MB) and 1-click MB/s ↔ Mbps toggle.\n\n" +
                "• Native Taskbar Monitor & Floating Speed Pill: Dock a two-line ↑ Up / ↓ Down + Total Traffic (TODAY or SESSION) widget right beside the Windows system tray, or use the draggable Floating Speed Pill (both auto-hide in games).\n\n" +
                "• Per-App ETW Usage & 'What Initiated This App': Anti-cheat-safe Kernel ETW merges multi-process apps while splitting svchost.exe by exact Windows Service (e.g., Delivery Optimization DoSvc, Windows Update). Select any row to see Owner Account, Elevation, Start Time, Parent → Child launch chain, service config, and live remote TCP/UDP connections — with Copy Info, Copy IP, Copy All & right-click menus.\n\n" +
                "• 'I Wanna Know More' Deep Forensic Inspector (Double-Click or Button): Opens a full selectable report showing Stored By, Requested By, live Delivery Optimization / BITS SourceURL + Progress % + P2P vs HTTP mode, grouped reverse-DNS connections (IP:Port (host) × N), WinVerifyTrust Authenticode Signature, Memory (Working Set + Private), CPU/Threads/Handles, and exact Disk Read/Write I/O.\n\n" +
                "• Force Cut, Firewall Block & Stop Service: 'Cut Net' kills live IPv4 TCP sockets in < 1 ms (SetTcpEntry); 'Block Net' creates reversible app or service-scoped (service=DoSvc) Windows Firewall rules + cuts live sockets; 'Block IP' blocks any remote IP; 'Stop Service / End Task' cleanly stops non-core Windows services or apps.\n\n" +
                "• 100% Persistence & Period History: Saves Session, Peaks, Per-App totals, and selectable Per Hour / Per Day / Per Week / Per Month usage & real ETW connection counts across restarts."
            ),
            "Set My PC" => (
                "Set My PC Tab — 9 One-Click Modes",
                "Choose what you are doing right now and NOX Toolkit automatically configures:\n" +
                "• Windows Power Plan (High Performance / Balanced / Power Saver)\n" +
                "• CPU Maximum Performance Lock (30%–100%) and Turbo Boost Mode\n" +
                "• Screen Brightness (laptop WMI + external DDC/CI)\n" +
                "• OSD Overlay visibility\n" +
                "• Optional idle background RAM trim\n" +
                "• Optional GPU reset to stock (e.g. for Battery or Stock mode)\n\n" +
                "Select any mode card and click 'Apply' for instant switching, or tweak its CPU %, Brightness, and checkboxes in the Customize bar below and click 'Save Mode'."
            ),
            "CPU Performance" => (
                "CPU Performance Tab — Power Plan Lock, Power Plans, Thermal Guard, Forced Limiter & Bill2 Auto CPU-Hog Guard",
                "Complete CPU performance, power & thermal control in one place:\n\n" +
                "• Layer 1 — Windows Power Plan Lock (30%–100%): Sets PROCTHROTTLEMAX, hard PROCFREQMAX MHz cap, Intel Speed Shift EPP, Core Parking limits, and Turbo Boost mode.\n\n" +
                "• Windows Power Plan: Lists every installed power plan on ANY Windows PC and switches in < 1 ms.\n\n" +
                "• Thermal Guard (Auto-Action): Optionally alerts or auto-caps CPU to 85% if hot for 10 seconds.\n\n" +
                "• Layer 2 — FORCED CPU LIMITER (Kernel Hard Cap + Cores): Uses Windows Job Object Hard CPU Rate Control (15%–100%) + Process Core Affinity masking + optional BelowNormal priority. Works even when firmware ignores power plan sliders.\n\n" +
                "• Layer 3 — Triggerable Auto CPU-Hog Guard & Per-App Affinity Rules (Bill2-Style): Toggle ON anytime (0% overhead when OFF) or click 'Throttle Hogs Now' manually. Automatically detects background apps sustaining high CPU % and lowers them to BelowNormal + Eco Mode until they calm down — plus lets you save permanent per-app Priority, Eco Mode, and Max Core Affinity rules."
            ),
            "OSD Layout" => (
                "OSD Layout Tab — Custom Line & Item Builder",
                "Build your exact in-game overlay with zero wasted space:\n\n" +
                "• Max Lines: Limit total rows shown (Auto or 1–12).\n" +
                "• Items / Line (Wrap): Automatically wrap any line into multiple aligned rows if it exceeds your chosen count.\n" +
                "• Separator: Switch between Pipe ( | ), Dot ( • ), Slash ( / ), or Space.\n" +
                "• Line & Item Editor: Add/remove/reorder rows, set custom Labels (CPU, GPU, RAM), pick per-line colors, switch Vertical Stacked vs Horizontal Bar, enable Dynamic Thermal Colors (< 70°C / 70–81°C / ≥ 82°C), and choose from all 28 live metrics (including Ping, Jitter, Download/Upload speed, Session/Today traffic, and Top App) with Live OSD Preview.\n" +
                "• Performance Mode:\n" +
                "  - Light: 1000 ms refresh, no shadow/graph/border (lowest overhead).\n" +
                "  - Balanced: 500 ms refresh, crisp shadow & graph.\n" +
                "  - Heavy: 200 ms refresh for rapid frame-time monitoring.\n" +
                "• Hotkey: Press Ctrl + Shift + O anytime to hide/show the overlay.\n" +
                "• Unlock & Drag: Temporarily disables click-through so you can drag the overlay anywhere on screen."
            ),
            "GPU Tuning" => (
                "GPU Tuning Tab — Safe Overclock, Strict Undervolt & Fan Curve",
                "• Power Limit: Raises/lowers max wattage on desktop GPUs (locked by VBIOS on most laptops).\n" +
                "• Temp Limit: Tells the GPU when to start slowing down to protect itself (safe: 80–86°C).\n" +
                "• Core / Memory Clock Offsets: Shift GPU clock speed safely in small steps (+25 MHz Core, +50–100 MHz Mem).\n" +
                "• Strict Undervolt (No Overvolt): Hard-capped at 650–975 mV — overvolting is strictly blocked in code.\n" +
                "• Custom Fan Curve: Software curve with safe 30% minimum floor and a hard 100% emergency override at ≥ 88°C. Always restores Auto EC/driver control on exit.\n" +
                "• Reset to Defaults: Instantly restores stock clocks, clears voltage cap, and returns fan to Auto."
            ),
            "PC Care" => (
                "PC Care Tab — RAM Care, SwapGuard, Per-Process RAM Cap, Cleaner & Safe Debloater",
                "• RAM Care & SwapGuard (Replaces McRamCleaner + SwapGuard):\n" +
                "  - Live Memory Strip shows Physical RAM %, Total Windows Commit %, and exact pagefile.sys usage.\n" +
                "  - Toggle 'Sort: RAM' ↔ 'Sort: Swap' to see which background apps are bloating your pagefile.\n" +
                "  - 'Swap-Safe Purge' combines identical physical RAM pages across processes + runs a 2-pass Standby purge WITHOUT dumping active apps into pagefile.sys.\n" +
                "  - 'Deep Clean' adds System File Cache & Modified Page List flushing (manual only).\n" +
                "  - 'WSL Off' cleanly shuts down idle WSL2 (vmmem) if running.\n\n" +
                "• Per-Process RAM Cap:\n" +
                "  - Soft RAM Cap (Recommended): Caps an app's resident physical Working Set via SetProcessWorkingSetSizeEx — excess spills safely to swap without crashing the app.\n" +
                "  - Hard Job Cap (Optional): Assigns a Windows Job Object memory limit to stop runaway memory leaks. All caps are auto-released when NOX Toolkit exits.\n\n" +
                "• Windows Pagefile Policy: View/set System Managed vs Fixed Cap (4–32 GB) and ClearPageFileAtShutdown (requires Admin; reboot to apply).\n\n" +
                "• PC Cleaner, Safe Debloater & Startup Manager: Dry-run preview before deleting temp/cache files, create a System Restore Point, toggle reversible tweaks, manage HKCU+HKLM startup apps, and remove optional bloatware safely."
            ),
            "Screens" or "System & Display" or "Display & Power" => (
                "Screens Tab — Multi-Screen Display Studio & Day/Night Schedule",
                "Dedicated screen & display control only:\n\n" +
                "• Multi-Screen Display Studio:\n" +
                "  - Auto-Detects all connected monitors (internal laptop panels + external displays). Click 'Detect Screens' anytime after plugging in a monitor.\n" +
                "  - Target Screen: Choose 'All Screens' or an individual screen (e.g. Screen 1 or Screen 2).\n" +
                "  - Panel Type: Set each screen to IPS, OLED, VA, or TN.\n" +
                "  - Quick Modes: 'Configure as OLED' (true black toe + rich balance), 'Enhance Color' (photographic S-curve vibrancy), and 'IPS → OLED-Like' (unlocked for IPS panels ONLY).\n" +
                "  - Brightness (WMI / DDC-CI), Contrast (DDC-CI + Color LUT), Warmth / Blue-Light Filter, Gamma, RGB Color Balance (50–150%), Deep Black Floor (0–20%), and Color Enhancement S-Curve (0–100%).\n" +
                "  - Save Current Screen Settings: Persists per-screen tuning and optionally auto-restores every saved screen on startup.\n" +
                "  - Display Profiles: Pick from 8 built-in presets, or type a custom name to Save / Update / Delete your own profiles. Use 'Reset Screen to Stock' anytime.\n\n" +
                "• Day / Night Display Schedule: Auto-switch Day/Night display profiles on your chosen schedule."
            ),
            "Profiles" => (
                "Profiles Tab — Automatic Per-Game / Per-App Switching",
                "Save different combinations of OSD layouts, GPU tuning, brightness, and power plans as named profiles.\n\n" +
                "• Auto-Switch Rules: Enter a process name like 'javaw', 'cs2', or 'Cyberpunk2077'. Optionally auto-switch your Display Profile (e.g. IPS → OLED-Like) and CPU Max % lock automatically when that app launches.\n" +
                "• Silent Auto-Start (No UAC Popup): Enable 'Start NOX Toolkit with Windows' to launch elevated & minimized to the system tray at login via Windows Task Scheduler.\n" +
                "• Quick Switcher (Ctrl + Shift + M): Switch PC modes, Display profiles, Brightness, OSD, Trim RAM, or toggle Force CPU 30% in 1 second.\n" +
                "• Minimize to Tray: Keeps NOX Toolkit running quietly in the taskbar tray (with near-zero CPU/RAM usage) when you close the window."
            ),
            "NOX Toolbox" => (
                "NOX Toolbox Tab — Modular On-Demand System & Daily Utilities",
                "100% on-demand utilities that consume 0 MB RAM until opened:\n\n" +
                "• Fast Disk Space Analyzer: Scans any drive or folder in parallel (safely skipping NTFS junctions/symlinks) to spot the largest folders and file extensions.\n\n" +
                "• File & App Security Scanner: Offline PE/DLL static analysis, Windows Defender CLI scan, and optional online SHA-256 hash lookup.\n\n" +
                "• Boot Time & Windows Services: Reads Windows Diagnostics-Performance Event ID 100/101–109 to measure boot duration, lists running services + telemetry candidates, and safely stops non-critical services while protecting core OS/security/audio.\n\n" +
                "• Daily Utilities (PowerToys-Style): Pin any window Always-on-Top, pick exact screen pixel colors (HEX/RGB/HSL auto-copied), and keep a lightweight pinned Clipboard History."
            ),
            "Updates" => (
                "Updates Tab — App Updates (Winget) & NOX Toolkit Updates",
                "All application updates in one dedicated place:\n\n" +
                "• 1-Click App Updater (Winget): Lists installed Windows apps with newer versions available and upgrades them silently with one click.\n\n" +
                "• NOX Toolkit Updates (GitHub Releases): Toggle automatic startup update checks, check GitHub Releases manually, verify SHA-256 checksums, and download the lightweight ~1 MB Patch or full Setup EXE."
            ),
            _ => (
                "NOX Toolkit Overview",
                "Use the grouped Left Sidebar to monitor hardware (Dashboard, Network, OSD Layout), boost & tune performance (Game Booster, Set My PC, CPU Performance, GPU Tuning), and manage system health (Display & Power, PC Care, Profiles)."
            )
        };
    }

    private const string GpuManual =
        "SAFE GPU OVERCLOCKING & UNDERVOLTING MANUAL\n" +
        "══════════════════════════════════════════\n\n" +
        "1. WILL OVERCLOCKING OR UNDERVOLTING KILL MY GPU?\n" +
        "No. Modern GPUs have strict hardware protections built into the chip and VBIOS. Software tuning CANNOT bypass thermal shutdown, and NOX Toolkit strictly blocks overvolting (hard-capped at 975 mV max). If you push a clock offset too high, the driver simply resets or the game closes — a reboot always restores stock behavior.\n\n" +
        "2. STEP 1 — GET YOUR STOCK BASELINE (3–5 MIN)\n" +
        "• Launch a demanding game or GPU benchmark with NOX Toolkit's OSD visible (enable Voltage mV on GPU if desired).\n" +
        "• Wait 3–5 minutes for temps to settle. Write down:\n" +
        "  - GPU Temp (°C), Core Clock (MHz), Power (W), Voltage (mV), FPS & 1% Low.\n" +
        "• If stock temp is already > 85°C on a laptop, elevate the back or clean dust from the vents first.\n\n" +
        "3. STEP 2 — CORE CLOCK OFFSET (KEEP MEMORY AT 0 MHz)\n" +
        "• Keep Temp Limit at 83–86°C.\n" +
        "• Start at +50 MHz Core → Apply Tuning → test 2–3 minutes.\n" +
        "• Step up +25 MHz at a time (+75, +100, +125...).\n" +
        "• STOP if you see flashing pixels, stretched textures, flicker, or a game crash.\n" +
        "• Back off 25–30 MHz from the first unstable step.\n\n" +
        "4. STEP 3 — MEMORY CLOCK OFFSET\n" +
        "• Keep your stable Core offset, then raise Memory in +100 MHz steps.\n" +
        "• Watch BOTH artifacts AND FPS: GDDR memory silently retries errors before crashing, which causes FPS to drop.\n" +
        "• Back off 50–100 MHz from your highest fast, clean step.\n\n" +
        "5. STEP 4 — STRICT UNDERVOLTING (COOLER & QUIETER)\n" +
        "• Check 'Enable Max Voltage Cap (Undervolt Only)' and start at 900 mV (or 875 mV).\n" +
        "• Pair with a modest Core offset (e.g. +50 to +100 MHz) so you keep strong boost clocks at lower voltage.\n" +
        "• HOW TO VERIFY IT WORKS: Under 95–99% 3D load, watch live GPU Voltage (mV) — instead of climbing to ~1000–1050 mV, it should cap near your target (~893–900 mV) with 5–15 W lower power and 3–8°C lower temperature.\n\n" +
        "6. EMERGENCY RESET\n" +
        "Click 'Reset to Defaults' anytime (or reboot Windows) to return to stock clocks, stock dynamic voltage, and automatic fan control.";

    private const string CpuManual =
        "CPU PERFORMANCE & THERMAL MANAGEMENT GUIDE\n" +
        "══════════════════════════════════════════\n\n" +
        "1. WHY LIMIT CPU MAX %?\n" +
        "Most laptops and some desktops boost aggressively to 100%, spiking heat and fan noise even when browsing, coding, or watching movies. Windows lets you control the exact processor ceiling (30%–100%) safely with zero drivers.\n\n" +
        "2. RECOMMENDED VALUES\n" +
        "• 30% – 50% (Turbo Disabled): Movies, reading, max battery life, nearly silent fans.\n" +
        "• 75% – 85% (Efficient Enabled): Office work, calls, web browsing — fast and cool.\n" +
        "• 99% (Secret Laptop Cooling Trick): On most Intel/AMD CPUs, setting Max CPU to 99% disables Turbo Boost while keeping full base frequency. Temps frequently drop 10–15°C with minimal FPS impact in GPU-bound games!\n" +
        "• 100% (Aggressive): Full speed for heavy CPU games, compiling code, or 3D rendering.\n\n" +
        "3. UNDERCLOCK / COOLING VS UNDERVOLT\n" +
        "• On older Intel laptops (like i7-7700HQ), lowering Max % or turning Turbo Boost to Disabled/Efficient Enabled immediately reduces voltage and heat automatically because higher boost multipliers require exponentially higher voltage.\n" +
        "• Keep vents unobstructed, elevate the rear of laptops by 1–2 cm, and clean dust filters every 6–12 months.\n\n" +
        "4. BILL2-STYLE AUTO CPU-HOG GUARD & PER-APP AFFINITY RULES\n" +
        "• Strictly opt-in (0% idle overhead when OFF). Enable Auto CPU-Hog Guard in the CPU Performance tab or click 'Throttle Hogs Now' anytime.\n" +
        "• When a background app pegs CPU above your threshold (e.g. 25%) for several seconds, NOX automatically drops it to BelowNormal + Eco Mode and restores it once calm — while protecting your active foreground window, active games, OS services, and anti-cheat.\n" +
        "• Use Per-App Rules to permanently cap heavy background apps (like browsers or updaters) to fewer CPU cores so they can never cause micro-stutters during gaming or work.";

    private const string CareManual =
        "RAM, DATA, BROWSER & PC CARE GUIDE\n" +
        "══════════════════════════════════\n\n" +
        "1. HOW TO MANAGE RAM\n" +
        "• Unused RAM is wasted RAM — Windows caches recent files there automatically and drops them when games need memory.\n" +
        "• What slows you down is idle background apps holding active memory pages.\n" +
        "• Use 'Trim Background RAM' before launching heavy games or builds. NOX Toolkit never touches critical Windows services or your active game.\n\n" +
        "2. KEEPING BROWSERS & WEB APPS LIGHT\n" +
        "• Close unused video/stream tabs before gaming — a single heavy tab can consume 300–1200 MB RAM and keep the GPU partially awake.\n" +
        "• Enable 'Memory Saver' / 'Sleeping Tabs' in Chrome, Edge, or Brave.\n" +
        "• Disable unnecessary browser extensions running in the background.\n\n" +
        "3. MANAGING YOUR DATA & STORAGE HEALTH\n" +
        "• Keep at least 15–20% FREE SPACE on your Windows SSD — full SSDs slow down dramatically and wear out faster.\n" +
        "• Clean temporary files, Recycle Bin, and old installers regularly (never delete personal files without checking first).\n" +
        "• Avoid constantly clearing Windows Prefetch — Windows uses it to make apps open faster. Only clear it occasionally if troubleshooting.\n" +
        "• Back up important projects/saves to a second drive or cloud storage.\n\n" +
        "4. STARTUP & BACKGROUND HYGIENE\n" +
        "• Disable launchers, updaters, and chat apps you don't need at boot.\n" +
        "• Use the 'Set My PC' tab to switch cleanly between Gaming, Work, Programming, Movie, and Battery modes so your PC only uses maximum power when you actually need it.\n\n" +
        "5. SWAPGUARD, WORKING SET VS PRIVATE MEMORY & PER-PROCESS RAM CAPS\n" +
        "• Working Set = memory currently sitting in fast physical RAM. Private Memory = total private RAM an app has reserved (physical RAM + paged out in pagefile.sys).\n" +
        "• Estimated Paged-Out (Swap) = Max(0, Private − Working Set). Click 'Sort: Swap' in PC Care to spot apps bloating pagefile.sys.\n" +
        "• 'Swap-Safe Purge' combines duplicate physical pages + clears non-dirty Standby cache WITHOUT pushing active games into pagefile.sys. 'Deep Clean' adds File Cache & Modified List flushing for manual use.\n" +
        "• Per-Process RAM Cap (128 MB – 8 GB): Soft Cap (recommended) keeps an app's resident RAM trimmed safely; Hard Job Cap strictly blocks runaway memory leaks. All caps release automatically when NOX Toolkit exits.";

    private const string NetworkManual =
        "NETWORK MONITORING, FORENSICS & FIREWALL GUIDE\n" +
        "══════════════════════════════════════════════\n\n" +
        "1. WHY SPEEDS MATCH TASK MANAGER (GETIFTABLE2 + SI UNITS)\n" +
        "• NOX Toolkit reads hardware NIC counters directly via Win32 GetIfTable2, filtering out duplicate NDIS LightWeight Filters (WFP/QoS/Killer) so speeds are 100% accurate.\n" +
        "• Internet units use Decimal SI (1 KB = 1,000 B, 1 MB = 1,000 KB, 1 GB = 1,000 MB). Click 'Units: MB/s' anytime to switch between MB/s and Mbps.\n\n" +
        "2. FINDING OUT WHAT IS USING YOUR INTERNET\n" +
        "• Open the Network tab — the Per-App table splits svchost.exe by exact Windows Service (e.g., Delivery Optimization DoSvc or Windows Update) and shows who launched every app.\n" +
        "• Double-click any row (or click 'I Wanna Know More') to open the Deep Forensic Inspector: see Stored By, Requested By, live download SourceURL & Progress %, Authenticode Signature, grouped reverse-DNS connections, Memory, CPU, and exact Disk Write I/O.\n\n" +
        "3. STOPPING UNWANTED TRAFFIC SAFELY\n" +
        "• Cut Net: Immediately terminates live IPv4 TCP connections (SetTcpEntry) so downloads drop to 0 KB/s in < 1 ms.\n" +
        "• Block Net: Adds a 1-click reversible Windows Firewall rule (including service-scoped rules like service=DoSvc) AND cuts live sockets.\n" +
        "• Block IP: Select any remote IP in Active Remote Connections and block just that server.\n" +
        "• Stop Service / End Task: Cleanly stops non-core background services (DoSvc, BITS, wuauserv, WSearch) without touching critical OS/network/security services.\n\n" +
        "4. PERSISTENCE & PERIOD HISTORY\n" +
        "• All Session, Today, Peak, Per-App totals, and connection counts are saved automatically across restarts (traffic_stats.json & per_app_network.json).\n" +
        "• Switch between Per Hour, Per Day, Per Week, and Per Month in Usage & Connections History to track long-term bandwidth and active TCP connection spikes.";
}
