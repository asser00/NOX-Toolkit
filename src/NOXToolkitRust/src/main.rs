#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod forensics;
mod telemetry;
mod themes;

use forensics::{
    apply_gamma_preset, block_remote_ip, clear_nox_firewall_blocks, extract_ip_from_endpoint,
    list_active_tcp_connections, query_hardware_health, quick_scan_startup_and_temp,
    scan_nox_binaries_self_test, GammaPreset, TcpConnectionRow,
};
use serde::{Deserialize, Serialize};
use std::cell::RefCell;
use telemetry::{
    config_dir, format_speed_si, launch_sibling_exe, load_agent_config, run_command_line,
    save_agent_config, trim_background_ram_now, AgentConfigLite, TelemetryPoller,
};
use themes::{resolve, NoxTheme, THEMES};

const APP_VERSION: &str = env!("CARGO_PKG_VERSION");

#[derive(Clone, Copy, PartialEq, Eq)]
enum NavTab {
    Dashboard,
    Network,
    GameBooster,
    SwapGuard,
    OsdHotkeys,
    Cpu,
    Gpu,
    Screens,
    PcCare,
    Security,
    Updates,
    Themes,
}

const NAV_ITEMS: &[(NavTab, &str)] = &[
    (NavTab::Dashboard, "Dashboard"),
    (NavTab::Network, "Network"),
    (NavTab::GameBooster, "Game Booster"),
    (NavTab::SwapGuard, "Swap & RAM"),
    (NavTab::OsdHotkeys, "OSD & Hotkeys"),
    (NavTab::Cpu, "CPU Performance"),
    (NavTab::Gpu, "GPU Tuning"),
    (NavTab::Screens, "Screens"),
    (NavTab::PcCare, "PC Care"),
    (NavTab::Security, "Security AV"),
    (NavTab::Updates, "Updates"),
    (NavTab::Themes, "Theme Studio"),
];

#[derive(Serialize, Deserialize)]
struct RustUiPrefs {
    theme_id: String,
}

impl Default for RustUiPrefs {
    fn default() -> Self {
        Self {
            theme_id: "nox-ember".to_string(),
        }
    }
}

struct HitZone {
    x1: i32,
    y1: i32,
    x2: i32,
    y2: i32,
    action: Action,
}

#[derive(Clone)]
enum Action {
    SwitchTab(NavTab),
    SelectTheme(&'static str),
    CycleTheme,
    FlushDns,
    ScanWinget,
    OpenReleases,
    SetBrightness(u32),
    ToggleAutoBoost,
    ToggleCpuHogGuard,
    ToggleTaskbarMonitor,
    ToggleAutoRamTrim,
    StartNoxAgent,
    StopNoxAgent,
    OpenDotnetUi,
    TrimRamNow,
    LaunchNativeOsd,
    PinForegroundWindow,
    RefreshConnections,
    BlockIp(String),
    ClearFirewallBlocks,
    ApplyGamma(GammaPreset),
    RefreshHealth,
    QuickScanSecurity,
    ScanSelfBinaries,
}

struct AppState {
    tab: NavTab,
    theme_id: String,
    poller: TelemetryPoller,
    agent_cfg: AgentConfigLite,
    status: String,
    winget_summary: String,
    power_plan_summary: String,
    connections: Vec<TcpConnectionRow>,
    health_summary: String,
    scan_summary: String,
    hits: Vec<HitZone>,
    tick: u32,
}

thread_local! {
    static STATE: RefCell<Option<AppState>> = const { RefCell::new(None) };
}

fn load_prefs() -> RustUiPrefs {
    let p = config_dir().join("rust_ui_theme.json");
    std::fs::read_to_string(p)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

fn save_prefs(theme_id: &str) {
    let dir = config_dir();
    let _ = std::fs::create_dir_all(&dir);
    let prefs = RustUiPrefs {
        theme_id: theme_id.to_string(),
    };
    if let Ok(json) = serde_json::to_string_pretty(&prefs) {
        let _ = std::fs::write(dir.join("rust_ui_theme.json"), json);
    }
}

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.iter().any(|a| a == "--self-check") {
        let poller = TelemetryPoller::new();
        println!("NOXToolkitRust v{APP_VERSION} Self-Check OK");
        println!(
            "  CPU: {}% | RAM: {:.1}/{:.1} GB ({}%) | GPU: {} ({})",
            poller.snap.cpu_pct,
            poller.snap.ram_used_gb,
            poller.snap.ram_total_gb,
            poller.snap.ram_pct,
            poller.snap.gpu_name,
            poller.snap.gpu_temp
        );
        println!("  Themes Available: {}", THEMES.len());
        return;
    }

    #[cfg(windows)]
    run_win32_app();
}

#[cfg(windows)]
fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

#[cfg(windows)]
fn apply_dwm_titlebar(hwnd: windows_sys::Win32::Foundation::HWND, is_light: bool) {
    use windows_sys::Win32::Graphics::Dwm::DwmSetWindowAttribute;
    let use_dark: i32 = if is_light { 0 } else { 1 };
    unsafe {
        let _ = DwmSetWindowAttribute(
            hwnd,
            20,
            &use_dark as *const i32 as *const _,
            std::mem::size_of::<i32>() as u32,
        );
    }
}

#[cfg(windows)]
fn run_win32_app() {
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    let prefs = load_prefs();
    let theme = resolve(&prefs.theme_id);
    let init_state = AppState {
        tab: NavTab::Dashboard,
        theme_id: theme.id.to_string(),
        poller: TelemetryPoller::new(),
        agent_cfg: load_agent_config(),
        status: format!("NOX Toolkit Native Rust v{APP_VERSION} — Theme: {}", theme.name),
        winget_summary: "Click 'Scan Winget Updates' to check installed Windows apps.".to_string(),
        power_plan_summary: run_command_line("powercfg", &["/getactivescheme"]),
        connections: Vec::new(),
        health_summary: "Click 'Refresh Health' to inspect battery & SSD SMART counters.".to_string(),
        scan_summary: "Click 'Quick Scan Startup & Temp' or 'Scan NOX Binaries' to run offline SHA-256 + YARA checks.".to_string(),
        hits: Vec::new(),
        tick: 0,
    };

    STATE.with(|s| *s.borrow_mut() = Some(init_state));

    let class_name = to_wide("NOXToolkitRustCockpitWindow");
    let title = to_wide("NOX Toolkit — Native Rust Edition");

    unsafe {
        let wc = WNDCLASSW {
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(wnd_proc),
            cbClsExtra: 0,
            cbWndExtra: 0,
            hInstance: std::ptr::null_mut(),
            hIcon: std::ptr::null_mut(),
            hCursor: LoadCursorW(std::ptr::null_mut(), IDC_ARROW),
            hbrBackground: std::ptr::null_mut(),
            lpszMenuName: std::ptr::null(),
            lpszClassName: class_name.as_ptr(),
        };
        RegisterClassW(&wc);

        let hwnd = CreateWindowExW(
            0,
            class_name.as_ptr(),
            title.as_ptr(),
            WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            CW_USEDEFAULT,
            CW_USEDEFAULT,
            1060,
            680,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null(),
        );
        if hwnd.is_null() {
            return;
        }

        apply_dwm_titlebar(hwnd, theme.is_light);
        SetTimer(hwnd, 1, 1000, None);

        let mut msg: MSG = std::mem::zeroed();
        while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}

#[cfg(windows)]
unsafe extern "system" fn wnd_proc(
    hwnd: windows_sys::Win32::Foundation::HWND,
    msg: u32,
    wparam: windows_sys::Win32::Foundation::WPARAM,
    lparam: windows_sys::Win32::Foundation::LPARAM,
) -> windows_sys::Win32::Foundation::LRESULT {
    use windows_sys::Win32::Graphics::Gdi::InvalidateRect;
    use windows_sys::Win32::UI::WindowsAndMessaging::*;

    match msg {
        WM_TIMER => {
            STATE.with(|cell| {
                if let Some(st) = cell.borrow_mut().as_mut() {
                    st.tick = st.tick.wrapping_add(1);
                    st.poller.poll();
                    if st.tick % 4 == 0 {
                        st.poller.poll_gpu();
                    }
                }
            });
            InvalidateRect(hwnd, std::ptr::null(), 0);
            0
        }
        WM_LBUTTONDOWN => {
            let x = (lparam & 0xFFFF) as i16 as i32;
            let y = ((lparam >> 16) & 0xFFFF) as i16 as i32;
            let mut changed_theme_light: Option<bool> = None;

            STATE.with(|cell| {
                if let Some(st) = cell.borrow_mut().as_mut() {
                    let action = st
                        .hits
                        .iter()
                        .find(|h| x >= h.x1 && x <= h.x2 && y >= h.y1 && y <= h.y2)
                        .map(|h| h.action.clone());

                    if let Some(act) = action {
                        match act {
                            Action::SwitchTab(t) => {
                                st.tab = t;
                                st.agent_cfg = load_agent_config();
                                if t == NavTab::Network && st.connections.is_empty() {
                                    st.connections = list_active_tcp_connections(7);
                                }
                            }
                            Action::SelectTheme(id) => {
                                let t = resolve(id);
                                st.theme_id = t.id.to_string();
                                save_prefs(t.id);
                                st.status = format!("Theme switched to {} — {}", t.name, t.tagline);
                                changed_theme_light = Some(t.is_light);
                            }
                            Action::CycleTheme => {
                                let idx = THEMES
                                    .iter()
                                    .position(|t| t.id == st.theme_id)
                                    .unwrap_or(0);
                                let next = &THEMES[(idx + 1) % THEMES.len()];
                                st.theme_id = next.id.to_string();
                                save_prefs(next.id);
                                st.status = format!("Theme switched to {} — {}", next.name, next.tagline);
                                changed_theme_light = Some(next.is_light);
                            }
                            Action::FlushDns => {
                                st.status = run_command_line("ipconfig", &["/flushdns"]);
                            }
                            Action::ScanWinget => {
                                st.winget_summary = run_command_line("winget", &["upgrade"]);
                                st.status = "Winget app update scan completed.".to_string();
                            }
                            Action::OpenReleases => {
                                let _ = run_command_line(
                                    "cmd",
                                    &["/C", "start", "https://github.com/asser00/NOX-Toolkit/releases"],
                                );
                                st.status = "Opened GitHub Releases in browser.".to_string();
                            }
                            Action::SetBrightness(pct) => {
                                let cmd = format!(
                                    "(Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightnessMethods).WmiSetBrightness(1,{pct})"
                                );
                                st.status = run_command_line("powershell", &["-NoProfile", "-Command", &cmd]);
                            }
                            Action::ToggleAutoBoost => {
                                st.agent_cfg.auto_boost_games = !st.agent_cfg.auto_boost_games;
                                let _ = save_agent_config(&st.agent_cfg);
                                st.status = format!(
                                    "Auto Game Boost: {} (syncs to NOXAgent within 5s)",
                                    if st.agent_cfg.auto_boost_games { "ON" } else { "OFF" }
                                );
                            }
                            Action::ToggleCpuHogGuard => {
                                st.agent_cfg.cpu_hog_guard_enabled = !st.agent_cfg.cpu_hog_guard_enabled;
                                let _ = save_agent_config(&st.agent_cfg);
                                st.status = format!(
                                    "CPU-Hog Guard: {} (syncs to NOXAgent within 5s)",
                                    if st.agent_cfg.cpu_hog_guard_enabled { "ON" } else { "OFF" }
                                );
                            }
                            Action::ToggleTaskbarMonitor => {
                                st.agent_cfg.show_taskbar_monitor = !st.agent_cfg.show_taskbar_monitor;
                                let _ = save_agent_config(&st.agent_cfg);
                                st.status = format!(
                                    "Taskbar Speed Monitor: {} (syncs to NOXAgent within 5s)",
                                    if st.agent_cfg.show_taskbar_monitor { "ON" } else { "OFF" }
                                );
                            }
                            Action::ToggleAutoRamTrim => {
                                st.agent_cfg.auto_ram_trim_enabled = !st.agent_cfg.auto_ram_trim_enabled;
                                let _ = save_agent_config(&st.agent_cfg);
                                st.status = format!(
                                    "Auto-RAM Trim (>= {}%): {}",
                                    st.agent_cfg.auto_ram_trim_threshold_pct,
                                    if st.agent_cfg.auto_ram_trim_enabled { "ON" } else { "OFF" }
                                );
                            }
                            Action::StartNoxAgent => {
                                st.status = if launch_sibling_exe("NOXAgent.exe", &[]) {
                                    "Started NOXAgent.exe in system tray.".to_string()
                                } else {
                                    "NOXAgent.exe not found beside NOXToolkitRust.exe.".to_string()
                                };
                            }
                            Action::StopNoxAgent => {
                                st.status = if launch_sibling_exe("NOXAgent.exe", &["--exit"]) {
                                    "Signaled NOXAgent.exe to exit cleanly.".to_string()
                                } else {
                                    "NOXAgent.exe not found beside NOXToolkitRust.exe.".to_string()
                                };
                            }
                            Action::OpenDotnetUi => {
                                st.status = if launch_sibling_exe("NOXToolkit.exe", &[]) {
                                    "Launched full .NET NOXToolkit UI.".to_string()
                                } else {
                                    "NOXToolkit.exe not found beside NOXToolkitRust.exe.".to_string()
                                };
                            }
                            Action::TrimRamNow => {
                                let count = trim_background_ram_now();
                                st.status = format!("Trimmed background working sets on {count} processes.");
                            }
                            Action::LaunchNativeOsd => {
                                st.status = if launch_sibling_exe("NOXAgent.exe", &["--osd"]) {
                                    "Launched Native Rust Click-Through OSD.".to_string()
                                } else {
                                    "NOXAgent.exe not found beside NOXToolkitRust.exe.".to_string()
                                };
                            }
                            Action::PinForegroundWindow => {
                                st.status = if launch_sibling_exe("NOXAgent.exe", &["--pin-window"]) {
                                    "Triggered Always-on-Top window pin.".to_string()
                                } else {
                                    "NOXAgent.exe not found beside NOXToolkitRust.exe.".to_string()
                                };
                            }
                            Action::RefreshConnections => {
                                st.connections = list_active_tcp_connections(7);
                                st.status = format!("Refreshed {} active TCP connections.", st.connections.len());
                            }
                            Action::BlockIp(ip) => {
                                st.status = block_remote_ip(&ip);
                            }
                            Action::ClearFirewallBlocks => {
                                st.status = clear_nox_firewall_blocks();
                            }
                            Action::ApplyGamma(preset) => {
                                st.status = apply_gamma_preset(preset);
                            }
                            Action::RefreshHealth => {
                                st.health_summary = query_hardware_health();
                                st.status = "Refreshed battery & SMART disk health telemetry.".to_string();
                            }
                            Action::QuickScanSecurity => {
                                st.scan_summary = quick_scan_startup_and_temp();
                                st.status = "Completed offline Startup/Temp SHA-256 + YARA scan.".to_string();
                            }
                            Action::ScanSelfBinaries => {
                                st.scan_summary = scan_nox_binaries_self_test();
                                st.status = "Scanned local NOX Rust binaries.".to_string();
                            }
                        }
                    }
                }
            });

            if let Some(is_light) = changed_theme_light {
                apply_dwm_titlebar(hwnd, is_light);
            }
            InvalidateRect(hwnd, std::ptr::null(), 0);
            0
        }
        WM_ERASEBKGND => 1,
        WM_PAINT => {
            paint_window(hwnd);
            0
        }
        WM_DESTROY => {
            KillTimer(hwnd, 1);
            PostQuitMessage(0);
            0
        }
        _ => DefWindowProcW(hwnd, msg, wparam, lparam),
    }
}

#[cfg(windows)]
fn paint_window(hwnd: windows_sys::Win32::Foundation::HWND) {
    use windows_sys::Win32::Foundation::RECT;
    use windows_sys::Win32::Graphics::Gdi::*;
    use windows_sys::Win32::UI::WindowsAndMessaging::GetClientRect;

    unsafe {
        let mut ps: PAINTSTRUCT = std::mem::zeroed();
        let hdc = BeginPaint(hwnd, &mut ps);
        let mut rc: RECT = std::mem::zeroed();
        GetClientRect(hwnd, &mut rc);
        let w = (rc.right - rc.left).max(1);
        let h = (rc.bottom - rc.top).max(1);

        let mem_dc = CreateCompatibleDC(hdc);
        let bmp = CreateCompatibleBitmap(hdc, w, h);
        let old_bmp = SelectObject(mem_dc, bmp);

        let font_title = make_font(18, 700, "Segoe UI");
        let font_body = make_font(15, 500, "Segoe UI");
        let font_small = make_font(13, 600, "Segoe UI");
        let font_mono = make_font(18, 700, "Consolas");

        STATE.with(|cell| {
            if let Some(st) = cell.borrow_mut().as_mut() {
                st.hits.clear();
                let theme = resolve(&st.theme_id);

                // Background
                fill_rect(mem_dc, 0, 0, w, h, theme.bg_deep);

                // Header bar (height 56)
                fill_rect(mem_dc, 0, 0, w, 56, theme.bg_card);
                fill_rect(mem_dc, 0, 54, w, 56, theme.accent);

                // NOX Emblem
                round_box(mem_dc, 16, 13, 68, 42, theme.accent, theme.accent);
                draw_text(mem_dc, font_title, 24, 18, 66, 40, 0x00FFFFFF, "NOX");
                draw_text(mem_dc, font_title, 80, 17, 320, 42, theme.text_primary, "NOX TOOLKIT  [RUST]");
                draw_text(mem_dc, font_small, 290, 21, w - 210, 40, theme.text_muted, &st.poller.snap.gpu_name);

                // Header Theme Cycle Button
                let tb_x1 = w - 190;
                let tb_x2 = w - 16;
                round_box(mem_dc, tb_x1, 13, tb_x2, 42, theme.accent_soft, theme.accent);
                draw_text(
                    mem_dc,
                    font_small,
                    tb_x1 + 10,
                    20,
                    tb_x2 - 8,
                    38,
                    theme.text_primary,
                    &format!("Theme: {} >", theme.name),
                );
                st.hits.push(HitZone {
                    x1: tb_x1,
                    y1: 13,
                    x2: tb_x2,
                    y2: 42,
                    action: Action::CycleTheme,
                });

                // Sidebar (width 200)
                fill_rect(mem_dc, 0, 56, 200, h - 30, theme.bg_sidebar);
                fill_rect(mem_dc, 199, 56, 200, h - 30, theme.border);

                let mut ny = 64;
                for (tab, label) in NAV_ITEMS {
                    let active = st.tab == *tab;
                    if active {
                        round_box(mem_dc, 10, ny, 190, ny + 29, theme.accent_soft, theme.accent);
                        fill_rect(mem_dc, 12, ny + 5, 16, ny + 24, theme.accent);
                    }
                    draw_text(
                        mem_dc,
                        font_body,
                        24,
                        ny + 5,
                        184,
                        ny + 25,
                        if active { theme.text_primary } else { theme.text_muted },
                        label,
                    );
                    st.hits.push(HitZone {
                        x1: 10,
                        y1: ny,
                        x2: 190,
                        y2: ny + 29,
                        action: Action::SwitchTab(*tab),
                    });
                    ny += 33;
                }

                // Sidebar Mini Engine Card
                round_box(mem_dc, 10, h - 110, 190, h - 40, theme.bg_card, theme.border);
                draw_text(mem_dc, font_small, 20, h - 102, 182, h - 84, theme.accent, "NOX RUST ENGINE");
                draw_text(
                    mem_dc,
                    font_small,
                    20,
                    h - 82,
                    182,
                    h - 64,
                    theme.good,
                    &format!("D: {}  U: {}", format_speed_si(st.poller.snap.down_bps), format_speed_si(st.poller.snap.up_bps)),
                );
                draw_text(
                    mem_dc,
                    font_small,
                    20,
                    h - 62,
                    182,
                    h - 44,
                    theme.text_muted,
                    &format!("RAM: {}%  CPU: {}%", st.poller.snap.ram_pct, st.poller.snap.cpu_pct),
                );

                // Content Area
                let cx = 220;
                let cw = (w - 240).max(300);
                paint_tab_content(mem_dc, st, theme, cx, 74, cw, font_title, font_body, font_small, font_mono);

                // Footer
                fill_rect(mem_dc, 0, h - 30, w, h, theme.bg_card);
                fill_rect(mem_dc, 0, h - 30, w, h - 29, theme.border);
                draw_text(mem_dc, font_small, 14, h - 22, w - 220, h - 4, theme.text_muted, &st.status);
                draw_text(mem_dc, font_small, w - 210, h - 22, w - 12, h - 4, theme.good, &st.poller.snap.agent_info);
            }
        });

        BitBlt(hdc, 0, 0, w, h, mem_dc, 0, 0, SRCCOPY);
        SelectObject(mem_dc, old_bmp);
        DeleteObject(bmp);
        DeleteObject(font_title);
        DeleteObject(font_body);
        DeleteObject(font_small);
        DeleteObject(font_mono);
        DeleteDC(mem_dc);
        EndPaint(hwnd, &ps);
    }
}

#[cfg(windows)]
fn paint_tab_content(
    hdc: windows_sys::Win32::Graphics::Gdi::HDC,
    st: &mut AppState,
    theme: &NoxTheme,
    x: i32,
    y: i32,
    w: i32,
    font_title: windows_sys::Win32::Graphics::Gdi::HFONT,
    font_body: windows_sys::Win32::Graphics::Gdi::HFONT,
    font_small: windows_sys::Win32::Graphics::Gdi::HFONT,
    font_mono: windows_sys::Win32::Graphics::Gdi::HFONT,
) {
    match st.tab {
        NavTab::Dashboard => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "DASHBOARD — LIVE HARDWARE TELEMETRY");
            let card_w = (w - 24) / 3;
            let cy = y + 38;
            round_box(hdc, x, cy, x + card_w, cy + 108, theme.bg_card, theme.border);
            draw_text(hdc, font_small, x + 14, cy + 12, x + card_w - 10, cy + 32, theme.text_muted, "CPU LOAD");
            draw_text(hdc, font_mono, x + 14, cy + 40, x + card_w - 10, cy + 70, theme.accent, &format!("{}%", st.poller.snap.cpu_pct));

            let x2 = x + card_w + 12;
            round_box(hdc, x2, cy, x2 + card_w, cy + 108, theme.bg_card, theme.border);
            draw_text(hdc, font_small, x2 + 14, cy + 12, x2 + card_w - 10, cy + 32, theme.text_muted, "SYSTEM RAM");
            draw_text(hdc, font_mono, x2 + 14, cy + 40, x2 + card_w - 10, cy + 70, theme.good, &format!("{:.1}/{:.1} GB", st.poller.snap.ram_used_gb, st.poller.snap.ram_total_gb));
            draw_text(hdc, font_small, x2 + 14, cy + 76, x2 + card_w - 10, cy + 96, theme.text_muted, &format!("Swap: {}%", st.poller.snap.swap_pct));

            let x3 = x2 + card_w + 12;
            round_box(hdc, x3, cy, x + w, cy + 108, theme.bg_card, theme.border);
            draw_text(hdc, font_small, x3 + 14, cy + 12, x + w - 10, cy + 32, theme.text_muted, "GPU TELEMETRY");
            draw_text(hdc, font_mono, x3 + 14, cy + 40, x + w - 10, cy + 70, theme.warn, &st.poller.snap.gpu_temp);
            draw_text(hdc, font_small, x3 + 14, cy + 76, x + w - 10, cy + 96, theme.text_muted, &format!("Load {} | {}", st.poller.snap.gpu_util, st.poller.snap.gpu_power));
        }
        NavTab::Network => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "NETWORK — LIVE TRAFFIC & TCP FORENSICS");
            round_box(hdc, x, y + 38, x + w, y + 170, theme.bg_card, theme.border);
            draw_text(hdc, font_mono, x + 16, y + 54, x + w - 16, y + 82, theme.good, &format!("Download: {}", format_speed_si(st.poller.snap.down_bps)));
            draw_text(hdc, font_mono, x + 16, y + 86, x + w - 16, y + 114, theme.accent, &format!("Upload:   {}", format_speed_si(st.poller.snap.up_bps)));

            round_box(hdc, x + 16, y + 124, x + 180, y + 156, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 36, y + 132, x + 172, y + 152, 0x00FFFFFF, "Flush DNS Cache");
            st.hits.push(HitZone { x1: x + 16, y1: y + 124, x2: x + 180, y2: y + 156, action: Action::FlushDns });

            round_box(hdc, x + 194, y + 124, x + 372, y + 156, theme.bg_surface, theme.accent);
            draw_text(hdc, font_small, x + 212, y + 132, x + 366, y + 152, theme.text_primary, "Refresh Connections");
            st.hits.push(HitZone { x1: x + 194, y1: y + 124, x2: x + 372, y2: y + 156, action: Action::RefreshConnections });

            round_box(hdc, x + 386, y + 124, x + 556, y + 156, theme.bg_surface, theme.border);
            draw_text(hdc, font_small, x + 404, y + 132, x + 548, y + 152, theme.text_primary, "Clear NOX Blocks");
            st.hits.push(HitZone { x1: x + 386, y1: y + 124, x2: x + 556, y2: y + 156, action: Action::ClearFirewallBlocks });

            round_box(hdc, x, y + 184, x + w, y + 448, theme.bg_card, theme.border);
            draw_text(hdc, font_small, x + 16, y + 196, x + w - 16, y + 216, theme.text_muted, "ACTIVE ESTABLISHED TCP CONNECTIONS (1-CLICK FIREWALL BLOCK)");
            if st.connections.is_empty() {
                draw_text(hdc, font_body, x + 16, y + 230, x + w - 16, y + 258, theme.text_muted, "No external established TCP sockets found. Click 'Refresh Connections'.");
            } else {
                for (idx, row) in st.connections.iter().take(7).enumerate() {
                    let ry = y + 224 + (idx as i32) * 30;
                    draw_text(
                        hdc,
                        font_small,
                        x + 16,
                        ry + 4,
                        x + w - 120,
                        ry + 24,
                        theme.text_primary,
                        &format!("{} ({}) -> {}", row.process, row.pid, row.remote),
                    );
                    if let Some(ip) = extract_ip_from_endpoint(&row.remote) {
                        round_box(hdc, x + w - 106, ry, x + w - 16, ry + 24, theme.bg_surface, theme.warn);
                        draw_text(hdc, font_small, x + w - 92, ry + 4, x + w - 22, ry + 22, theme.warn, "Block IP");
                        st.hits.push(HitZone { x1: x + w - 106, y1: ry, x2: x + w - 16, y2: ry + 24, action: Action::BlockIp(ip) });
                    }
                }
            }
        }
        NavTab::GameBooster => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "GAME BOOSTER & NOXAGENT CONTROL");
            round_box(hdc, x, y + 38, x + w, y + 156, theme.bg_card, theme.border);
            let agent_lbl = if st.poller.snap.agent_running { "ONLINE" } else { "STOPPED" };
            let game_lbl = st.poller.snap.active_game.as_deref().unwrap_or("Watching (No active game)");
            draw_text(
                hdc,
                font_mono,
                x + 16,
                y + 52,
                x + w - 16,
                y + 80,
                if st.poller.snap.agent_running { theme.good } else { theme.warn },
                &format!("NOXAgent: {agent_lbl}   |   Active Game: {game_lbl}"),
            );
            draw_text(
                hdc,
                font_small,
                x + 16,
                y + 84,
                x + w - 16,
                y + 104,
                theme.text_muted,
                &format!("CPU-Hog Guard throttled processes: {}", st.poller.snap.throttled_hogs),
            );

            round_box(hdc, x + 16, y + 112, x + 176, y + 144, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 36, y + 120, x + 170, y + 138, 0x00FFFFFF, "Start NOXAgent");
            st.hits.push(HitZone { x1: x + 16, y1: y + 112, x2: x + 176, y2: y + 144, action: Action::StartNoxAgent });

            round_box(hdc, x + 190, y + 112, x + 350, y + 144, theme.bg_surface, theme.border);
            draw_text(hdc, font_small, x + 214, y + 120, x + 344, y + 138, theme.text_primary, "Stop NOXAgent");
            st.hits.push(HitZone { x1: x + 190, y1: y + 112, x2: x + 350, y2: y + 144, action: Action::StopNoxAgent });

            round_box(hdc, x + 364, y + 112, x + 556, y + 144, theme.bg_surface, theme.accent);
            draw_text(hdc, font_small, x + 382, y + 120, x + 550, y + 138, theme.text_primary, "Open Full .NET UI");
            st.hits.push(HitZone { x1: x + 364, y1: y + 112, x2: x + 556, y2: y + 144, action: Action::OpenDotnetUi });

            round_box(hdc, x, y + 172, x + w, y + 320, theme.bg_card, theme.border);
            draw_text(hdc, font_small, x + 16, y + 184, x + w - 16, y + 204, theme.text_muted, "LIVE AGENT POLICIES (HOT-RELOADS INTO NOXAGENT IN 5s)");
            let toggles = [
                ("Auto Game Boost", st.agent_cfg.auto_boost_games, Action::ToggleAutoBoost),
                ("Bill2 CPU-Hog Guard", st.agent_cfg.cpu_hog_guard_enabled, Action::ToggleCpuHogGuard),
                ("Taskbar Speed Monitor", st.agent_cfg.show_taskbar_monitor, Action::ToggleTaskbarMonitor),
            ];
            for (idx, (lbl, on, act)) in toggles.into_iter().enumerate() {
                let by = y + 212 + (idx as i32) * 34;
                let border = if on { theme.good } else { theme.border };
                round_box(hdc, x + 16, by, x + 340, by + 28, theme.bg_surface, border);
                draw_text(
                    hdc,
                    font_small,
                    x + 28,
                    by + 6,
                    x + 332,
                    by + 24,
                    if on { theme.good } else { theme.text_muted },
                    &format!("{lbl}: {}", if on { "ON" } else { "OFF" }),
                );
                st.hits.push(HitZone { x1: x + 16, y1: by, x2: x + 340, y2: by + 28, action: act });
            }
        }
        NavTab::SwapGuard => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "SWAPGUARD & MEMORY RECLAIM");
            round_box(hdc, x, y + 38, x + w, y + 220, theme.bg_card, theme.border);
            draw_text(
                hdc,
                font_mono,
                x + 16,
                y + 54,
                x + w - 16,
                y + 82,
                theme.good,
                &format!("Physical RAM: {:.1} / {:.1} GB ({}%)", st.poller.snap.ram_used_gb, st.poller.snap.ram_total_gb, st.poller.snap.ram_pct),
            );
            draw_text(
                hdc,
                font_mono,
                x + 16,
                y + 88,
                x + w - 16,
                y + 116,
                theme.warn,
                &format!("Total Commit: {}%   |   Pagefile / Swap: {}%", st.poller.snap.commit_pct, st.poller.snap.swap_pct),
            );

            round_box(hdc, x + 16, y + 132, x + 260, y + 166, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 30, y + 141, x + 250, y + 160, 0x00FFFFFF, "Trim Background RAM Now");
            st.hits.push(HitZone { x1: x + 16, y1: y + 132, x2: x + 260, y2: y + 166, action: Action::TrimRamNow });

            let auto_on = st.agent_cfg.auto_ram_trim_enabled;
            round_box(
                hdc,
                x + 276,
                y + 132,
                x + 560,
                y + 166,
                theme.bg_surface,
                if auto_on { theme.good } else { theme.border },
            );
            draw_text(
                hdc,
                font_small,
                x + 290,
                y + 141,
                x + 550,
                y + 160,
                if auto_on { theme.good } else { theme.text_primary },
                &format!(
                    "Auto-RAM Trim (>= {}%): {}",
                    st.agent_cfg.auto_ram_trim_threshold_pct,
                    if auto_on { "ON" } else { "OFF" }
                ),
            );
            st.hits.push(HitZone { x1: x + 276, y1: y + 132, x2: x + 560, y2: y + 166, action: Action::ToggleAutoRamTrim });
            draw_text(hdc, font_small, x + 16, y + 184, x + w - 16, y + 206, theme.text_muted, "Critical OS, anti-cheat, and active game processes are always skipped.");
        }
        NavTab::OsdHotkeys => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "NATIVE RUST OSD & GLOBAL HOTKEYS");
            round_box(hdc, x, y + 38, x + w, y + 250, theme.bg_card, theme.border);

            round_box(hdc, x + 16, y + 56, x + 250, y + 90, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 30, y + 65, x + 244, y + 84, 0x00FFFFFF, "Launch Native Rust OSD");
            st.hits.push(HitZone { x1: x + 16, y1: y + 56, x2: x + 250, y2: y + 90, action: Action::LaunchNativeOsd });

            round_box(hdc, x + 266, y + 56, x + 500, y + 90, theme.bg_surface, theme.accent);
            draw_text(hdc, font_small, x + 284, y + 65, x + 492, y + 84, theme.text_primary, "Pin Foreground Window");
            st.hits.push(HitZone { x1: x + 266, y1: y + 56, x2: x + 500, y2: y + 90, action: Action::PinForegroundWindow });

            draw_text(hdc, font_small, x + 16, y + 112, x + w - 16, y + 132, theme.text_muted, "NOXAGENT GLOBAL HOTKEYS (ACTIVE WHILE RUNNING IN TRAY):");
            draw_text(hdc, font_mono, x + 16, y + 140, x + w - 16, y + 168, theme.good, "Ctrl + Shift + O   Toggle Native Click-Through OSD");
            draw_text(hdc, font_mono, x + 16, y + 172, x + w - 16, y + 200, theme.accent, "Ctrl + Shift + M   Open NOX Toolkit UI");
            draw_text(hdc, font_mono, x + 16, y + 204, x + w - 16, y + 232, theme.warn, "Ctrl + Shift + P   Pin / Unpin Foreground Window");
        }
        NavTab::Cpu => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "CPU PERFORMANCE & POWER PLAN");
            round_box(hdc, x, y + 38, x + w, y + 170, theme.bg_card, theme.border);
            draw_text(hdc, font_mono, x + 16, y + 58, x + w - 16, y + 86, theme.accent, &format!("Live CPU Usage: {}%", st.poller.snap.cpu_pct));
            draw_text(hdc, font_body, x + 16, y + 96, x + w - 16, y + 150, theme.text_primary, &st.power_plan_summary);
        }
        NavTab::Gpu => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "GPU TUNING & SAFETY STATUS");
            round_box(hdc, x, y + 38, x + w, y + 210, theme.bg_card, theme.border);
            draw_text(hdc, font_body, x + 16, y + 54, x + w - 16, y + 78, theme.text_primary, &st.poller.snap.gpu_name);
            draw_text(hdc, font_mono, x + 16, y + 86, x + w - 16, y + 114, theme.warn, &format!("Temp: {}   Load: {}", st.poller.snap.gpu_temp, st.poller.snap.gpu_util));
            draw_text(hdc, font_mono, x + 16, y + 118, x + w - 16, y + 146, theme.good, &format!("VRAM: {}   Power: {}", st.poller.snap.gpu_vram, st.poller.snap.gpu_power));
            draw_text(hdc, font_small, x + 16, y + 166, x + w - 16, y + 196, theme.text_muted, "Hardware Safety: Strict undervolt-only cap (<= 975 mV); overvolting blocked.");
        }
        NavTab::Screens => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "SCREENS — BRIGHTNESS & DISPLAY STUDIO GAMMA");
            round_box(hdc, x, y + 38, x + w, y + 150, theme.bg_card, theme.border);
            draw_text(hdc, font_body, x + 16, y + 54, x + w - 16, y + 78, theme.text_muted, "Quick Internal Display Brightness Presets (WMI):");
            let presets = [("Night 25%", 25), ("Work 55%", 55), ("Game 85%", 85), ("Max 100%", 100)];
            for (i, (lbl, pct)) in presets.iter().enumerate() {
                let bx = x + 16 + (i as i32) * 130;
                round_box(hdc, bx, y + 92, bx + 116, y + 126, theme.bg_surface, theme.accent);
                draw_text(hdc, font_small, bx + 18, y + 101, bx + 110, y + 120, theme.text_primary, lbl);
                st.hits.push(HitZone { x1: bx, y1: y + 92, x2: bx + 116, y2: y + 126, action: Action::SetBrightness(*pct) });
            }

            round_box(hdc, x, y + 166, x + w, y + 286, theme.bg_card, theme.border);
            draw_text(hdc, font_body, x + 16, y + 182, x + w - 16, y + 206, theme.text_muted, "Display Studio Hardware Gamma Ramp Presets (SetDeviceGammaRamp):");
            let gamma_presets = [
                ("Neutral", GammaPreset::Neutral),
                ("Night Warm", GammaPreset::NightWarm),
                ("OLED Contrast", GammaPreset::OledContrast),
            ];
            for (i, (lbl, preset)) in gamma_presets.into_iter().enumerate() {
                let bx = x + 16 + (i as i32) * 168;
                round_box(hdc, bx, y + 220, bx + 152, y + 256, theme.bg_surface, theme.good);
                draw_text(hdc, font_small, bx + 18, y + 229, bx + 146, y + 248, theme.text_primary, lbl);
                st.hits.push(HitZone { x1: bx, y1: y + 220, x2: bx + 152, y2: y + 256, action: Action::ApplyGamma(preset) });
            }
        }
        NavTab::PcCare => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "PC CARE — MEMORY, BATTERY & SSD SMART HEALTH");
            round_box(hdc, x, y + 38, x + w, y + 160, theme.bg_card, theme.border);
            draw_text(hdc, font_mono, x + 16, y + 58, x + w - 16, y + 86, theme.good, &format!("Physical RAM: {:.1} / {:.1} GB ({}%)", st.poller.snap.ram_used_gb, st.poller.snap.ram_total_gb, st.poller.snap.ram_pct));
            draw_text(hdc, font_mono, x + 16, y + 96, x + w - 16, y + 124, theme.warn, &format!("Pagefile / Swap Usage: {}%", st.poller.snap.swap_pct));

            round_box(hdc, x, y + 176, x + w, y + 390, theme.bg_card, theme.border);
            round_box(hdc, x + 16, y + 192, x + 186, y + 226, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 40, y + 201, x + 178, y + 220, 0x00FFFFFF, "Refresh Health");
            st.hits.push(HitZone { x1: x + 16, y1: y + 192, x2: x + 186, y2: y + 226, action: Action::RefreshHealth });
            draw_text(hdc, font_small, x + 16, y + 242, x + w - 16, y + 380, theme.text_primary, &st.health_summary);
        }
        NavTab::Security => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "OFFLINE AV & YARA SECURITY SCANNER");
            round_box(hdc, x, y + 38, x + w, y + 360, theme.bg_card, theme.border);

            round_box(hdc, x + 16, y + 56, x + 256, y + 90, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 30, y + 65, x + 248, y + 84, 0x00FFFFFF, "Quick Scan Startup & Temp");
            st.hits.push(HitZone { x1: x + 16, y1: y + 56, x2: x + 256, y2: y + 90, action: Action::QuickScanSecurity });

            round_box(hdc, x + 272, y + 56, x + 472, y + 90, theme.bg_surface, theme.good);
            draw_text(hdc, font_small, x + 294, y + 65, x + 464, y + 84, theme.text_primary, "Scan NOX Binaries");
            st.hits.push(HitZone { x1: x + 272, y1: y + 56, x2: x + 472, y2: y + 90, action: Action::ScanSelfBinaries });

            draw_text(hdc, font_small, x + 16, y + 110, x + w - 16, y + 346, theme.text_primary, &st.scan_summary);
        }
        NavTab::Updates => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "UPDATES — WINGET & NOX RELEASES");
            round_box(hdc, x, y + 38, x + w, y + 220, theme.bg_card, theme.border);
            round_box(hdc, x + 16, y + 54, x + 196, y + 86, theme.accent, theme.accent);
            draw_text(hdc, font_small, x + 32, y + 62, x + 190, y + 82, 0x00FFFFFF, "Scan Winget Updates");
            st.hits.push(HitZone { x1: x + 16, y1: y + 54, x2: x + 196, y2: y + 86, action: Action::ScanWinget });

            round_box(hdc, x + 210, y + 54, x + 410, y + 86, theme.bg_surface, theme.border);
            draw_text(hdc, font_small, x + 226, y + 62, x + 404, y + 82, theme.text_primary, "Open GitHub Releases");
            st.hits.push(HitZone { x1: x + 210, y1: y + 54, x2: x + 410, y2: y + 86, action: Action::OpenReleases });

            draw_text(hdc, font_small, x + 16, y + 104, x + w - 16, y + 210, theme.text_muted, &st.winget_summary);
        }
        NavTab::Themes => {
            draw_text(hdc, font_title, x, y, x + w, y + 26, theme.accent, "THEME STUDIO — CLICK ANY THEME TO APPLY LIVE");
            let mut ty = y + 40;
            for t in THEMES {
                let active = st.theme_id == t.id;
                round_box(hdc, x, ty, x + w, ty + 54, theme.bg_card, if active { t.accent } else { theme.border });
                round_box(hdc, x + 14, ty + 16, x + 36, ty + 38, t.accent, t.accent);
                draw_text(hdc, font_body, x + 48, ty + 8, x + w - 110, ty + 30, theme.text_primary, t.name);
                draw_text(hdc, font_small, x + 48, ty + 30, x + w - 110, ty + 48, theme.text_muted, t.tagline);
                draw_text(hdc, font_small, x + w - 90, ty + 18, x + w - 14, ty + 38, if active { t.accent } else { theme.text_muted }, if active { "ACTIVE" } else { "APPLY" });
                st.hits.push(HitZone { x1: x, y1: ty, x2: x + w, y2: ty + 54, action: Action::SelectTheme(t.id) });
                ty += 64;
            }
        }
    }
}

#[cfg(windows)]
fn make_font(height: i32, weight: i32, face: &str) -> windows_sys::Win32::Graphics::Gdi::HFONT {
    use windows_sys::Win32::Graphics::Gdi::CreateFontW;
    let w = to_wide(face);
    unsafe { CreateFontW(-height, 0, 0, 0, weight, 0, 0, 0, 0, 0, 0, 5, 0, w.as_ptr()) }
}

#[cfg(windows)]
fn fill_rect(hdc: windows_sys::Win32::Graphics::Gdi::HDC, x1: i32, y1: i32, x2: i32, y2: i32, color: u32) {
    use windows_sys::Win32::Foundation::RECT;
    use windows_sys::Win32::Graphics::Gdi::{CreateSolidBrush, DeleteObject, FillRect};
    let rc = RECT { left: x1, top: y1, right: x2, bottom: y2 };
    unsafe {
        let br = CreateSolidBrush(color);
        FillRect(hdc, &rc, br);
        DeleteObject(br);
    }
}

#[cfg(windows)]
fn round_box(hdc: windows_sys::Win32::Graphics::Gdi::HDC, x1: i32, y1: i32, x2: i32, y2: i32, fill: u32, stroke: u32) {
    use windows_sys::Win32::Graphics::Gdi::{CreatePen, CreateSolidBrush, DeleteObject, RoundRect, SelectObject, PS_SOLID};
    unsafe {
        let br = CreateSolidBrush(fill);
        let pen = CreatePen(PS_SOLID, 1, stroke);
        let old_b = SelectObject(hdc, br);
        let old_p = SelectObject(hdc, pen);
        RoundRect(hdc, x1, y1, x2, y2, 12, 12);
        SelectObject(hdc, old_b);
        SelectObject(hdc, old_p);
        DeleteObject(br);
        DeleteObject(pen);
    }
}

#[cfg(windows)]
fn draw_text(
    hdc: windows_sys::Win32::Graphics::Gdi::HDC,
    font: windows_sys::Win32::Graphics::Gdi::HFONT,
    x1: i32,
    y1: i32,
    x2: i32,
    y2: i32,
    color: u32,
    text: &str,
) {
    use windows_sys::Win32::Foundation::RECT;
    use windows_sys::Win32::Graphics::Gdi::{DrawTextW, SelectObject, SetBkMode, SetTextColor, DT_LEFT, DT_WORDBREAK, TRANSPARENT};
    let mut rc = RECT { left: x1, top: y1, right: x2, bottom: y2 };
    let w = to_wide(text);
    unsafe {
        let old_f = SelectObject(hdc, font);
        SetBkMode(hdc, TRANSPARENT as i32);
        SetTextColor(hdc, color);
        DrawTextW(hdc, w.as_ptr(), (w.len().saturating_sub(1)) as i32, &mut rc, DT_LEFT | DT_WORDBREAK);
        SelectObject(hdc, old_f);
    }
}
