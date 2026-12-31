use crate::config::format_speed_si;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

#[derive(Debug, Clone)]
pub struct AgentLiveState {
    pub down_bytes_per_sec: f64,
    pub up_bytes_per_sec: f64,
    pub ram_used_pct: u32,
    pub today_total_bytes: u64,
    pub session_total_bytes: u64,
    pub use_bits_per_second: bool,
    pub show_taskbar_monitor: bool,
    pub show_taskbar_total_traffic: bool,
    pub taskbar_total_show_session: bool,
    pub hide_taskbar_while_gaming: bool,
    pub taskbar_user_hidden: bool,
    pub active_game: Option<String>,
    pub active_game_pid: Option<u32>,
    pub protected_apps: Vec<String>,
}

impl Default for AgentLiveState {
    fn default() -> Self {
        Self {
            down_bytes_per_sec: 0.0,
            up_bytes_per_sec: 0.0,
            ram_used_pct: 0,
            today_total_bytes: 0,
            session_total_bytes: 0,
            use_bits_per_second: false,
            show_taskbar_monitor: true,
            show_taskbar_total_traffic: true,
            taskbar_total_show_session: false,
            hide_taskbar_while_gaming: true,
            taskbar_user_hidden: false,
            active_game: None,
            active_game_pid: None,
            protected_apps: Vec::new(),
        }
    }
}

pub fn format_tray_tooltip(down_bps: f64, up_bps: f64, ram_pct: u32, use_bits: bool) -> String {
    let tip = format!(
        "NOXAgent v{} | ↓ {} ↑ {} | RAM {}%",
        env!("CARGO_PKG_VERSION"),
        format_speed_si(down_bps, use_bits),
        format_speed_si(up_bps, use_bits),
        ram_pct
    );
    if tip.chars().count() > 127 {
        tip.chars().take(127).collect()
    } else {
        tip
    }
}

#[cfg(windows)]
mod win {
    use super::*;
    use crate::{ipc, memory};
    use std::mem::{size_of, zeroed};
    use std::path::PathBuf;
    use std::process::{Child, Command};
    use std::sync::OnceLock;
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, WPARAM};
    use windows_sys::Win32::System::Threading::SetEvent;
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
        RegisterHotKey, UnregisterHotKey, MOD_CONTROL, MOD_SHIFT,
    };
    use windows_sys::Win32::UI::Shell::{
        Shell_NotifyIconW, NIF_ICON, NIF_MESSAGE, NIF_TIP, NIM_ADD, NIM_DELETE, NIM_MODIFY,
        NOTIFYICONDATAW,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu,
        DispatchMessageW, GetCursorPos, GetMessageW, KillTimer, LoadIconW, PostQuitMessage,
        RegisterClassW, SetForegroundWindow, SetTimer, TrackPopupMenu, TranslateMessage,
        IDI_APPLICATION, MF_SEPARATOR, MF_STRING, MSG, TPM_BOTTOMALIGN, TPM_LEFTALIGN,
        TPM_RIGHTBUTTON, WM_COMMAND, WM_DESTROY, WM_LBUTTONDBLCLK, WM_RBUTTONUP, WM_TIMER,
        WM_USER, WNDCLASSW, WS_POPUP,
    };

    const WM_TRAY_ICON: u32 = WM_USER + 101;
    const TRAY_ICON_ID: u32 = 1;
    const TIMER_TOOLTIP_ID: usize = 1;

    const HK_TOGGLE_OSD: i32 = 1;
    const HK_OPEN_UI: i32 = 2;
    const HK_PIN_WINDOW: i32 = 3;

    const CMD_OPEN_DOTNET_UI: usize = 1001;
    const CMD_OPEN_RUST_UI: usize = 1002;
    const CMD_TOGGLE_OSD: usize = 1003;
    const CMD_TOGGLE_TASKBAR: usize = 1004;
    const CMD_TRIM_RAM: usize = 1005;
    const CMD_EXIT: usize = 1006;

    struct TrayContext {
        state: Arc<Mutex<AgentLiveState>>,
        exit_flag: Arc<AtomicBool>,
        exit_event_raw: usize,
    }

    static TRAY_CTX: OnceLock<TrayContext> = OnceLock::new();
    static OSD_CHILD: OnceLock<Mutex<Option<Child>>> = OnceLock::new();

    fn to_wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn launch_rust_ui_or_dotnet() {
        let exe_dir = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(PathBuf::from))
            .unwrap_or_else(|| PathBuf::from("."));
        let rust_ui = exe_dir.join("NOXToolkitRust.exe");
        if rust_ui.exists() {
            let _ = Command::new(&rust_ui).spawn();
        } else {
            let _ = ipc::launch_on_demand_ui(None);
        }
    }

    fn open_preferred_ui() {
        if !ipc::launch_on_demand_ui(None) {
            launch_rust_ui_or_dotnet();
        }
    }

    fn toggle_native_osd() {
        let lock = OSD_CHILD.get_or_init(|| Mutex::new(None));
        if let Ok(mut guard) = lock.lock() {
            if let Some(ref mut child) = *guard {
                if let Ok(None) = child.try_wait() {
                    let _ = child.kill();
                    let _ = child.wait();
                    *guard = None;
                    return;
                }
            }
            if let Ok(exe) = std::env::current_exe() {
                if let Ok(child) = Command::new(exe).arg("--osd").spawn() {
                    *guard = Some(child);
                }
            }
        }
    }

    pub fn kill_osd_child() {
        if let Some(lock) = OSD_CHILD.get() {
            if let Ok(mut guard) = lock.lock() {
                if let Some(ref mut child) = *guard {
                    if let Ok(None) = child.try_wait() {
                        let _ = child.kill();
                        let _ = child.wait();
                    }
                }
                *guard = None;
            }
        }
    }

    unsafe fn build_notify_icon_data(hwnd: HWND, tip: &str) -> NOTIFYICONDATAW {
        let mut nid: NOTIFYICONDATAW = zeroed();
        nid.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
        nid.hWnd = hwnd;
        nid.uID = TRAY_ICON_ID;
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        nid.uCallbackMessage = WM_TRAY_ICON;
        nid.hIcon = LoadIconW(std::ptr::null_mut(), IDI_APPLICATION);
        let wide: Vec<u16> = tip.encode_utf16().take(127).collect();
        let copy_len = wide.len().min(127);
        nid.szTip[..copy_len].copy_from_slice(&wide[..copy_len]);
        nid.szTip[copy_len] = 0;
        nid
    }

    unsafe fn show_context_menu(hwnd: HWND) {
        let menu = CreatePopupMenu();
        if menu.is_null() {
            return;
        }
        let items = [
            (CMD_OPEN_DOTNET_UI, "Open NOX Toolkit UI"),
            (CMD_OPEN_RUST_UI, "Open Native Rust UI"),
            (CMD_TOGGLE_OSD, "Toggle Native OSD (Ctrl+Shift+O)"),
            (CMD_TOGGLE_TASKBAR, "Toggle Taskbar Speed Monitor"),
            (CMD_TRIM_RAM, "Trim Background RAM Now"),
        ];
        for (id, label) in items {
            let w = to_wide(label);
            AppendMenuW(menu, MF_STRING, id, w.as_ptr());
        }
        AppendMenuW(menu, MF_SEPARATOR, 0, std::ptr::null());
        let exit_w = to_wide("Exit NOXAgent");
        AppendMenuW(menu, MF_STRING, CMD_EXIT, exit_w.as_ptr());

        let mut pt: POINT = zeroed();
        GetCursorPos(&mut pt);
        SetForegroundWindow(hwnd);
        TrackPopupMenu(
            menu,
            TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_RIGHTBUTTON,
            pt.x,
            pt.y,
            0,
            hwnd,
            std::ptr::null(),
        );
        DestroyMenu(menu);
    }

    fn request_exit() {
        if let Some(ctx) = TRAY_CTX.get() {
            ctx.exit_flag.store(true, Ordering::SeqCst);
            if ctx.exit_event_raw != 0 {
                unsafe {
                    SetEvent(ctx.exit_event_raw as windows_sys::Win32::Foundation::HANDLE);
                }
            }
        }
    }

    unsafe extern "system" fn wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        match msg {
            WM_TIMER => {
                if let Some(ctx) = TRAY_CTX.get() {
                    if ctx.exit_flag.load(Ordering::Relaxed) {
                        PostQuitMessage(0);
                        return 0;
                    }
                    if let Ok(st) = ctx.state.lock() {
                        let tip = format_tray_tooltip(
                            st.down_bytes_per_sec,
                            st.up_bytes_per_sec,
                            st.ram_used_pct,
                            st.use_bits_per_second,
                        );
                        let nid = build_notify_icon_data(hwnd, &tip);
                        Shell_NotifyIconW(NIM_MODIFY, &nid);
                    }
                }
                0
            }
            WM_TRAY_ICON => {
                let ev = (lparam & 0xFFFF) as u32;
                if ev == WM_LBUTTONDBLCLK {
                    open_preferred_ui();
                } else if ev == WM_RBUTTONUP {
                    show_context_menu(hwnd);
                }
                0
            }
            WM_COMMAND => {
                let cmd = wparam & 0xFFFF;
                match cmd {
                    CMD_OPEN_DOTNET_UI => open_preferred_ui(),
                    CMD_OPEN_RUST_UI => launch_rust_ui_or_dotnet(),
                    CMD_TOGGLE_OSD => toggle_native_osd(),
                    CMD_TOGGLE_TASKBAR => {
                        if let Some(ctx) = TRAY_CTX.get() {
                            if let Ok(mut st) = ctx.state.lock() {
                                st.taskbar_user_hidden = !st.taskbar_user_hidden;
                            }
                        }
                    }
                    CMD_TRIM_RAM => {
                        if let Some(ctx) = TRAY_CTX.get() {
                            if let Ok(st) = ctx.state.lock() {
                                let _ = memory::trim_background_working_sets(
                                    st.active_game_pid,
                                    &st.protected_apps,
                                );
                            }
                        }
                    }
                    CMD_EXIT => {
                        request_exit();
                        PostQuitMessage(0);
                    }
                    _ => {}
                }
                0
            }
            windows_sys::Win32::UI::WindowsAndMessaging::WM_HOTKEY => {
                match wparam as i32 {
                    HK_TOGGLE_OSD => toggle_native_osd(),
                    HK_OPEN_UI => open_preferred_ui(),
                    HK_PIN_WINDOW => {
                        let _ = ipc::toggle_foreground_always_on_top();
                    }
                    _ => {}
                }
                0
            }
            WM_DESTROY => {
                KillTimer(hwnd, TIMER_TOOLTIP_ID);
                let _ = UnregisterHotKey(hwnd, HK_TOGGLE_OSD);
                let _ = UnregisterHotKey(hwnd, HK_OPEN_UI);
                let _ = UnregisterHotKey(hwnd, HK_PIN_WINDOW);
                let mut nid: NOTIFYICONDATAW = zeroed();
                nid.cbSize = size_of::<NOTIFYICONDATAW>() as u32;
                nid.hWnd = hwnd;
                nid.uID = TRAY_ICON_ID;
                Shell_NotifyIconW(NIM_DELETE, &nid);
                kill_osd_child();
                PostQuitMessage(0);
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }

    pub fn spawn(
        state: Arc<Mutex<AgentLiveState>>,
        exit_flag: Arc<AtomicBool>,
        exit_event_raw: usize,
    ) -> std::thread::JoinHandle<()> {
        let _ = TRAY_CTX.set(TrayContext {
            state,
            exit_flag,
            exit_event_raw,
        });

        std::thread::spawn(move || unsafe {
            let class_name = to_wide("NOXAgentTrayHostWindow");
            let title = to_wide("NOXAgentTrayHost");
            let wc = WNDCLASSW {
                style: 0,
                lpfnWndProc: Some(wnd_proc),
                cbClsExtra: 0,
                cbWndExtra: 0,
                hInstance: std::ptr::null_mut(),
                hIcon: std::ptr::null_mut(),
                hCursor: std::ptr::null_mut(),
                hbrBackground: std::ptr::null_mut(),
                lpszMenuName: std::ptr::null(),
                lpszClassName: class_name.as_ptr(),
            };
            RegisterClassW(&wc);

            let hwnd = CreateWindowExW(
                0,
                class_name.as_ptr(),
                title.as_ptr(),
                WS_POPUP,
                0,
                0,
                0,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null(),
            );
            if hwnd.is_null() {
                return;
            }

            let tip = format_tray_tooltip(0.0, 0.0, 0, false);
            let nid = build_notify_icon_data(hwnd, &tip);
            Shell_NotifyIconW(NIM_ADD, &nid);

            let _ = RegisterHotKey(hwnd, HK_TOGGLE_OSD, MOD_CONTROL | MOD_SHIFT, 0x4F); // O
            let _ = RegisterHotKey(hwnd, HK_OPEN_UI, MOD_CONTROL | MOD_SHIFT, 0x4D); // M
            let _ = RegisterHotKey(hwnd, HK_PIN_WINDOW, MOD_CONTROL | MOD_SHIFT, 0x50); // P

            SetTimer(hwnd, TIMER_TOOLTIP_ID, 2000, None);

            let mut msg: MSG = zeroed();
            while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        })
    }
}

#[cfg(windows)]
pub fn spawn_tray_and_hotkeys(
    state: Arc<Mutex<AgentLiveState>>,
    exit_flag: Arc<AtomicBool>,
    exit_event_raw: usize,
) -> std::thread::JoinHandle<()> {
    win::spawn(state, exit_flag, exit_event_raw)
}

#[cfg(windows)]
pub fn cleanup_osd_child() {
    win::kill_osd_child();
}

#[cfg(not(windows))]
pub fn spawn_tray_and_hotkeys(
    _state: Arc<Mutex<AgentLiveState>>,
    _exit_flag: Arc<AtomicBool>,
    _exit_event_raw: usize,
) -> std::thread::JoinHandle<()> {
    std::thread::spawn(|| {})
}

#[cfg(not(windows))]
pub fn cleanup_osd_child() {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tray_tooltip_formats_decimal_si_and_fits_limit() {
        let tip = format_tray_tooltip(2_500_000.0, 500_000.0, 62, false);
        assert!(tip.contains("NOXAgent v"));
        assert!(tip.contains("2.50 MB/s"));
        assert!(tip.contains("500.0 KB/s"));
        assert!(tip.contains("RAM 62%"));
        assert!(tip.chars().count() <= 127);
    }
}
