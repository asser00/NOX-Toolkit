use crate::config::{format_bytes_si, format_speed_si, AgentStatusSnapshot};

/// Formats the ultra-light native OSD lines from an AgentStatusSnapshot.
pub fn format_osd_lines(snap: &AgentStatusSnapshot, use_bits: bool) -> [String; 3] {
    let line1 = format!(
        "NOX OSD | RAM {}% | Commit {}% | Swap {}%",
        snap.ram_used_pct, snap.commit_used_pct, snap.pagefile_used_pct
    );
    let line2 = format!(
        "NET ↓ {} | ↑ {} | Today {}",
        format_speed_si(snap.down_bytes_per_sec, use_bits),
        format_speed_si(snap.up_bytes_per_sec, use_bits),
        format_bytes_si(snap.today_total_bytes)
    );
    let line3 = match &snap.active_game {
        Some(g) => format!("BOOST: {} | Hogs: {} | NOX {:.1} MB", g, snap.throttled_hog_count, snap.working_set_mb),
        None => format!("BOOST: Watching | Hogs: {} | NOX {:.1} MB", snap.throttled_hog_count, snap.working_set_mb),
    };
    [line1, line2, line3]
}

#[cfg(windows)]
pub fn run_native_osd_window(
    status_path: std::path::PathBuf,
    use_bits: bool,
    exit_event: windows_sys::Win32::Foundation::HANDLE,
) {
    use std::ffi::OsStr;
    use std::mem::zeroed;
    use std::os::windows::ffi::OsStrExt;
    use std::sync::{Mutex, OnceLock};
    use windows_sys::Win32::Foundation::{HWND, LPARAM, LRESULT, RECT, WAIT_OBJECT_0, WPARAM};
    use windows_sys::Win32::Graphics::Gdi::{
        BeginPaint, CreateFontW, CreateSolidBrush, DeleteObject, DrawTextW, EndPaint, FillRect,
        InvalidateRect, SelectObject, SetBkMode, SetTextColor, DT_LEFT, DT_NOCLIP, DT_SINGLELINE,
        FW_SEMIBOLD, PAINTSTRUCT, TRANSPARENT,
    };
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DispatchMessageW, KillTimer, PeekMessageW,
        PostQuitMessage, RegisterClassW, SetLayeredWindowAttributes, SetTimer, ShowWindow,
        TranslateMessage, CS_HREDRAW, CS_VREDRAW, HWND_TOPMOST, LWA_ALPHA, MSG, PM_REMOVE,
        SW_SHOWNOACTIVATE, WM_CLOSE, WM_DESTROY, WM_PAINT, WM_TIMER, WNDCLASSW, WS_EX_LAYERED,
        WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_EX_TRANSPARENT, WS_POPUP,
    };

    static OSD_LINES: OnceLock<Mutex<[String; 3]>> = OnceLock::new();
    let lines_lock = OSD_LINES.get_or_init(|| {
        Mutex::new([
            "NOX Native OSD — Initializing...".to_string(),
            "Zero-Injection Anti-Cheat Safe".to_string(),
            String::new(),
        ])
    });

    fn to_wide(s: &str) -> Vec<u16> {
        OsStr::new(s).encode_wide().chain(std::iter::once(0)).collect()
    }

    unsafe extern "system" fn wnd_proc(hwnd: HWND, msg: u32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
        match msg {
            WM_PAINT => {
                let mut ps: PAINTSTRUCT = zeroed();
                let hdc = BeginPaint(hwnd, &mut ps);
                let bg = CreateSolidBrush(0x0015110F); // #0F1115 dark background (BGR)
                FillRect(hdc, &ps.rcPaint, bg);
                DeleteObject(bg as _);

                SetBkMode(hdc, TRANSPARENT as i32);
                let font_name = to_wide("Consolas");
                let font = CreateFontW(
                    16, 0, 0, 0, FW_SEMIBOLD as i32, 0, 0, 0, 0, 0, 0, 5, 0, font_name.as_ptr(),
                );
                let old_font = SelectObject(hdc, font as _);

                let colors: [u32; 3] = [0x002B6BFF, 0x00F8BD38, 0x0099D334]; // Orange, Cyan, Green (BGR)
                if let Some(lock) = OSD_LINES.get() {
                    if let Ok(lines) = lock.lock() {
                        for (i, line) in lines.iter().enumerate() {
                            SetTextColor(hdc, colors[i]);
                            let mut rc = RECT {
                                left: 10,
                                top: 8 + (i as i32 * 20),
                                right: 470,
                                bottom: 28 + (i as i32 * 20),
                            };
                            let mut w: Vec<u16> = line.encode_utf16().collect();
                            DrawTextW(hdc, w.as_mut_ptr(), w.len() as i32, &mut rc, DT_LEFT | DT_SINGLELINE | DT_NOCLIP);
                        }
                    }
                }

                SelectObject(hdc, old_font);
                DeleteObject(font as _);
                EndPaint(hwnd, &ps);
                0
            }
            WM_CLOSE | WM_DESTROY => {
                PostQuitMessage(0);
                0
            }
            _ => DefWindowProcW(hwnd, msg, wparam, lparam),
        }
    }

    let class_name = to_wide("NOXAgentNativeOsdClass");
    let title = to_wide("NOX Native OSD");

    unsafe {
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

        let ex_style = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        let hwnd = CreateWindowExW(
            ex_style,
            class_name.as_ptr(),
            title.as_ptr(),
            WS_POPUP,
            16,
            16,
            460,
            74,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null(),
        );
        if hwnd.is_null() {
            return;
        }

        SetLayeredWindowAttributes(hwnd, 0, 215, LWA_ALPHA);
        let _ = windows_sys::Win32::UI::WindowsAndMessaging::SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            16,
            16,
            460,
            74,
            0,
        );
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetTimer(hwnd, 1, 500, None);

        let mut fallback_net = crate::network::NetworkTracker::new(
            status_path.parent().map(|p| p.to_path_buf()).unwrap_or_else(crate::config::config_dir),
        );
        let mut msg: MSG = zeroed();
        loop {
            if !exit_event.is_null() && WaitForSingleObject(exit_event, 0) == WAIT_OBJECT_0 {
                break;
            }
            while PeekMessageW(&mut msg, std::ptr::null_mut(), 0, 0, PM_REMOVE) != 0 {
                if msg.message == WM_TIMER {
                    let fresh_snap = std::fs::metadata(&status_path)
                        .and_then(|m| m.modified())
                        .ok()
                        .and_then(|t| t.elapsed().ok())
                        .filter(|age| age.as_secs() <= 5)
                        .and_then(|_| std::fs::read_to_string(&status_path).ok())
                        .and_then(|raw| serde_json::from_str::<AgentStatusSnapshot>(&raw).ok());

                    let snap = fresh_snap.unwrap_or_else(|| {
                        let sample = fallback_net.poll();
                        let mem = crate::memory::read_memory_telemetry();
                        AgentStatusSnapshot {
                            version: env!("CARGO_PKG_VERSION").to_string(),
                            pid: std::process::id(),
                            working_set_mb: (crate::memory::self_working_set_mb() * 100.0).round() / 100.0,
                            ram_used_pct: mem.ram_used_pct,
                            commit_used_pct: mem.commit_used_pct,
                            pagefile_used_pct: mem.pagefile_used_pct,
                            down_bytes_per_sec: sample.down_bytes_per_sec,
                            up_bytes_per_sec: sample.up_bytes_per_sec,
                            today_total_bytes: fallback_net.stats.today_download_bytes + fallback_net.stats.today_upload_bytes,
                            session_total_bytes: fallback_net.stats.session_download_bytes + fallback_net.stats.session_upload_bytes,
                            active_game: None,
                            throttled_hog_count: 0,
                        }
                    });

                    if let Ok(mut guard) = lines_lock.lock() {
                        *guard = format_osd_lines(&snap, use_bits);
                    }
                    InvalidateRect(hwnd, std::ptr::null(), 0);
                }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
                if msg.message == windows_sys::Win32::UI::WindowsAndMessaging::WM_QUIT {
                    KillTimer(hwnd, 1);
                    return;
                }
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }

        KillTimer(hwnd, 1);
        windows_sys::Win32::UI::WindowsAndMessaging::DestroyWindow(hwnd);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_native_osd_lines_cleanly() {
        let snap = AgentStatusSnapshot {
            version: "3.2.0".to_string(),
            pid: 1234,
            working_set_mb: 5.8,
            ram_used_pct: 54,
            commit_used_pct: 48,
            pagefile_used_pct: 3,
            down_bytes_per_sec: 2_500_000.0,
            up_bytes_per_sec: 125_000.0,
            today_total_bytes: 1_250_000_000,
            session_total_bytes: 500_000_000,
            active_game: Some("cs2.exe".to_string()),
            throttled_hog_count: 2,
        };
        let lines = format_osd_lines(&snap, false);
        assert!(lines[0].contains("RAM 54%"));
        assert!(lines[1].contains("2.50 MB/s"));
        assert!(lines[1].contains("1.25 GB"));
        assert!(lines[2].contains("BOOST: cs2.exe"));
    }
}
