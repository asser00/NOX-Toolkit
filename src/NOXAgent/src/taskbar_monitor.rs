use crate::config::{format_bytes_si, format_speed_si};
use crate::tray_and_hotkeys::AgentLiveState;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

/// Computes the (x, y) screen origin for the Taskbar Network Monitor widget,
/// placing it immediately to the left of `TrayNotifyWnd` inside `Shell_TrayWnd`
/// while clamping safely inside the taskbar bounds.
pub fn compute_taskbar_anchor_rect(
    taskbar_rect: (i32, i32, i32, i32),
    tray_rect: (i32, i32, i32, i32),
    width: i32,
    height: i32,
) -> (i32, i32) {
    let (tb_left, tb_top, tb_right, tb_bottom) = taskbar_rect;
    let tray_left = tray_rect.0;
    let min_x = tb_left + 4;
    let max_x = (tb_right - width - 4).max(min_x);
    let desired_x = tray_left - width - 6;
    let x = desired_x.clamp(min_x, max_x);

    let tb_height = (tb_bottom - tb_top).max(height);
    let y = tb_top + (tb_height - height) / 2;
    (x, y)
}

#[cfg(windows)]
mod win {
    use super::*;
    use crate::ipc;
    use std::mem::zeroed;
    use std::sync::OnceLock;
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, POINT, RECT, WPARAM};
    use windows_sys::Win32::Graphics::Gdi::{
        BeginPaint, CreateFontW, CreateSolidBrush, DeleteObject, DrawTextW, EndPaint, FillRect,
        InvalidateRect, SelectObject, SetBkMode, SetTextColor, DT_LEFT, DT_NOCLIP, DT_SINGLELINE,
        FW_SEMIBOLD, PAINTSTRUCT, TRANSPARENT,
    };
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        AppendMenuW, CreatePopupMenu, CreateWindowExW, DefWindowProcW, DestroyMenu,
        DispatchMessageW, FindWindowExW, FindWindowW, GetCursorPos, GetMessageW, GetWindowRect,
        KillTimer, PostQuitMessage, RegisterClassW, SetForegroundWindow, SetLayeredWindowAttributes,
        SetTimer, SetWindowPos, ShowWindow, TrackPopupMenu, TranslateMessage, CS_HREDRAW,
        CS_VREDRAW, HWND_TOPMOST, LWA_ALPHA, MF_STRING, MSG, SWP_HIDEWINDOW, SWP_NOACTIVATE,
        SWP_SHOWWINDOW, SW_HIDE, TPM_BOTTOMALIGN, TPM_LEFTALIGN, TPM_RIGHTBUTTON, WM_COMMAND,
        WM_DESTROY, WM_LBUTTONUP, WM_PAINT, WM_RBUTTONUP, WM_TIMER, WNDCLASSW, WS_EX_LAYERED,
        WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
    };

    const TIMER_REFRESH_ID: usize = 1;
    const CMD_TOGGLE_BITS: usize = 2001;
    const CMD_OPEN_UI: usize = 2002;
    const CMD_HIDE_BAR: usize = 2003;

    struct TaskbarCtx {
        state: Arc<Mutex<AgentLiveState>>,
        exit_flag: Arc<AtomicBool>,
    }

    static TASKBAR_CTX: OnceLock<TaskbarCtx> = OnceLock::new();

    fn to_wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn current_dimensions(st: &AgentLiveState) -> (i32, i32) {
        if st.show_taskbar_total_traffic {
            (218, 38)
        } else {
            (136, 38)
        }
    }

    fn query_taskbar_position(width: i32, height: i32) -> Option<(i32, i32)> {
        unsafe {
            let tb_cls = to_wide("Shell_TrayWnd");
            let tb = FindWindowW(tb_cls.as_ptr(), std::ptr::null());
            if tb.is_null() {
                return None;
            }
            let mut tb_rc: RECT = zeroed();
            if GetWindowRect(tb, &mut tb_rc) == 0 {
                return None;
            }

            let tray_cls = to_wide("TrayNotifyWnd");
            let tray = FindWindowExW(tb, std::ptr::null_mut(), tray_cls.as_ptr(), std::ptr::null());
            let mut tray_rc: RECT = tb_rc;
            if !tray.is_null() {
                let _ = GetWindowRect(tray, &mut tray_rc);
            }

            Some(compute_taskbar_anchor_rect(
                (tb_rc.left, tb_rc.top, tb_rc.right, tb_rc.bottom),
                (tray_rc.left, tray_rc.top, tray_rc.right, tray_rc.bottom),
                width,
                height,
            ))
        }
    }

    unsafe fn paint(hwnd: HWND) {
        let mut ps: PAINTSTRUCT = zeroed();
        let hdc = BeginPaint(hwnd, &mut ps);
        let bg = CreateSolidBrush(0x0015110F); // #0F1115 (BGR)
        FillRect(hdc, &ps.rcPaint, bg);
        DeleteObject(bg as _);

        let snap = TASKBAR_CTX
            .get()
            .and_then(|c| c.state.lock().ok().map(|s| s.clone()))
            .unwrap_or_default();

        SetBkMode(hdc, TRANSPARENT as i32);
        let font_name = to_wide("Consolas");
        let font = CreateFontW(
            13,
            0,
            0,
            0,
            FW_SEMIBOLD as i32,
            0,
            0,
            0,
            0,
            0,
            0,
            5,
            0,
            font_name.as_ptr(),
        );
        let old_font = SelectObject(hdc, font as _);

        let up_txt = format!("↑ {}", format_speed_si(snap.up_bytes_per_sec, snap.use_bits_per_second));
        let dn_txt = format!("↓ {}", format_speed_si(snap.down_bytes_per_sec, snap.use_bits_per_second));

        SetTextColor(hdc, 0x00F8BD38); // Cyan BGR
        let mut rc_up = RECT {
            left: 8,
            top: 3,
            right: 132,
            bottom: 19,
        };
        let mut w_up: Vec<u16> = up_txt.encode_utf16().collect();
        DrawTextW(hdc, w_up.as_mut_ptr(), w_up.len() as i32, &mut rc_up, DT_LEFT | DT_SINGLELINE | DT_NOCLIP);

        SetTextColor(hdc, 0x0099D334); // Green BGR
        let mut rc_dn = RECT {
            left: 8,
            top: 19,
            right: 132,
            bottom: 35,
        };
        let mut w_dn: Vec<u16> = dn_txt.encode_utf16().collect();
        DrawTextW(hdc, w_dn.as_mut_ptr(), w_dn.len() as i32, &mut rc_dn, DT_LEFT | DT_SINGLELINE | DT_NOCLIP);

        if snap.show_taskbar_total_traffic {
            SetTextColor(hdc, 0x00B0A39C); // Muted gray BGR
            let lbl = if snap.taskbar_total_show_session { "SES" } else { "DAY" };
            let bytes = if snap.taskbar_total_show_session {
                snap.session_total_bytes
            } else {
                snap.today_total_bytes
            };
            let mut rc_lbl = RECT {
                left: 138,
                top: 3,
                right: 214,
                bottom: 19,
            };
            let mut w_lbl: Vec<u16> = lbl.encode_utf16().collect();
            DrawTextW(hdc, w_lbl.as_mut_ptr(), w_lbl.len() as i32, &mut rc_lbl, DT_LEFT | DT_SINGLELINE | DT_NOCLIP);

            let mut rc_tot = RECT {
                left: 138,
                top: 19,
                right: 214,
                bottom: 35,
            };
            let tot_txt = format_bytes_si(bytes);
            let mut w_tot: Vec<u16> = tot_txt.encode_utf16().collect();
            DrawTextW(hdc, w_tot.as_mut_ptr(), w_tot.len() as i32, &mut rc_tot, DT_LEFT | DT_SINGLELINE | DT_NOCLIP);
        }

        SelectObject(hdc, old_font);
        DeleteObject(font as _);
        EndPaint(hwnd, &ps);
    }

    unsafe fn show_menu(hwnd: HWND) {
        let menu = CreatePopupMenu();
        if menu.is_null() {
            return;
        }
        let items = [
            (CMD_TOGGLE_BITS, "Switch MB/s <-> Mbps"),
            (CMD_OPEN_UI, "Open NOX Toolkit UI"),
            (CMD_HIDE_BAR, "Hide Taskbar Monitor"),
        ];
        for (id, label) in items {
            let w = to_wide(label);
            AppendMenuW(menu, MF_STRING, id, w.as_ptr());
        }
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

    unsafe extern "system" fn wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        match msg {
            WM_TIMER => {
                let Some(ctx) = TASKBAR_CTX.get() else {
                    return 0;
                };
                if ctx.exit_flag.load(Ordering::Relaxed) {
                    PostQuitMessage(0);
                    return 0;
                }
                let snap = ctx.state.lock().map(|s| s.clone()).unwrap_or_default();
                let should_show = snap.show_taskbar_monitor
                    && !snap.taskbar_user_hidden
                    && !(snap.hide_taskbar_while_gaming && snap.active_game.is_some());

                if !should_show {
                    ShowWindow(hwnd, SW_HIDE);
                    return 0;
                }

                let (w, h) = current_dimensions(&snap);
                if let Some((x, y)) = query_taskbar_position(w, h) {
                    SetWindowPos(
                        hwnd,
                        HWND_TOPMOST,
                        x,
                        y,
                        w,
                        h,
                        SWP_NOACTIVATE | SWP_SHOWWINDOW,
                    );
                } else {
                    SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, w, h, SWP_NOACTIVATE | SWP_HIDEWINDOW);
                }
                InvalidateRect(hwnd, std::ptr::null(), 0);
                0
            }
            WM_LBUTTONUP => {
                let _ = ipc::launch_on_demand_ui(None);
                0
            }
            WM_RBUTTONUP => {
                show_menu(hwnd);
                0
            }
            WM_COMMAND => {
                let cmd = wparam & 0xFFFF;
                match cmd {
                    CMD_TOGGLE_BITS => {
                        if let Some(ctx) = TASKBAR_CTX.get() {
                            if let Ok(mut st) = ctx.state.lock() {
                                st.use_bits_per_second = !st.use_bits_per_second;
                            }
                        }
                        InvalidateRect(hwnd, std::ptr::null(), 0);
                    }
                    CMD_OPEN_UI => {
                        let _ = ipc::launch_on_demand_ui(None);
                    }
                    CMD_HIDE_BAR => {
                        if let Some(ctx) = TASKBAR_CTX.get() {
                            if let Ok(mut st) = ctx.state.lock() {
                                st.taskbar_user_hidden = true;
                            }
                        }
                        ShowWindow(hwnd, SW_HIDE);
                    }
                    _ => {}
                }
                0
            }
            WM_PAINT => {
                paint(hwnd);
                0
            }
            WM_DESTROY => {
                KillTimer(hwnd, TIMER_REFRESH_ID);
                PostQuitMessage(0);
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }

    pub fn spawn(
        state: Arc<Mutex<AgentLiveState>>,
        exit_flag: Arc<AtomicBool>,
    ) -> std::thread::JoinHandle<()> {
        let _ = TASKBAR_CTX.set(TaskbarCtx { state, exit_flag });
        std::thread::spawn(move || unsafe {
            let class_name = to_wide("NOXAgentTaskbarNetWindow");
            let title = to_wide("NOX Taskbar Speed");
            let wc = WNDCLASSW {
                style: CS_HREDRAW | CS_VREDRAW,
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
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED,
                class_name.as_ptr(),
                title.as_ptr(),
                WS_POPUP,
                0,
                0,
                148,
                38,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null(),
            );
            if hwnd.is_null() {
                return;
            }
            SetLayeredWindowAttributes(hwnd, 0, 232, LWA_ALPHA);
            SetTimer(hwnd, TIMER_REFRESH_ID, 1000, None);

            let mut msg: MSG = zeroed();
            while GetMessageW(&mut msg, std::ptr::null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        })
    }
}

#[cfg(windows)]
pub fn spawn_taskbar_monitor(
    state: Arc<Mutex<AgentLiveState>>,
    exit_flag: Arc<AtomicBool>,
) -> std::thread::JoinHandle<()> {
    win::spawn(state, exit_flag)
}

#[cfg(not(windows))]
pub fn spawn_taskbar_monitor(
    _state: Arc<Mutex<AgentLiveState>>,
    _exit_flag: Arc<AtomicBool>,
) -> std::thread::JoinHandle<()> {
    std::thread::spawn(|| {})
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn taskbar_anchor_places_left_of_tray_and_clamps_bounds() {
        // 1920x1080 taskbar (top=1032, bottom=1080), tray at [1680..1920]
        let (x, y) = compute_taskbar_anchor_rect((0, 1032, 1920, 1080), (1680, 1032, 1920, 1080), 218, 38);
        assert_eq!(x, 1680 - 218 - 6);
        assert_eq!(y, 1032 + (48 - 38) / 2);

        // Clamps to left edge if tray_left is very small
        let (cx, _) = compute_taskbar_anchor_rect((0, 1032, 1920, 1080), (50, 1032, 1920, 1080), 218, 38);
        assert_eq!(cx, 4);
    }
}
