use std::path::PathBuf;
use std::process::Command;

pub const EXIT_EVENT_NAME: &str = "Local\\NOXAgent_RequestExit\0";
pub const MUTEX_NAME: &str = "Local\\NOXAgent_SingleInstance\0";

#[cfg(windows)]
pub fn acquire_single_instance_mutex() -> Option<windows_sys::Win32::Foundation::HANDLE> {
    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS};
    use windows_sys::Win32::System::Threading::CreateMutexW;

    let wide: Vec<u16> = MUTEX_NAME.encode_utf16().collect();
    unsafe {
        let h = CreateMutexW(std::ptr::null(), 0, wide.as_ptr());
        if h.is_null() {
            return None;
        }
        if GetLastError() == ERROR_ALREADY_EXISTS {
            CloseHandle(h);
            return None;
        }
        Some(h)
    }
}

#[cfg(windows)]
pub fn signal_existing_agent_exit() -> bool {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Threading::{OpenEventW, SetEvent, EVENT_MODIFY_STATE};

    let wide: Vec<u16> = EXIT_EVENT_NAME.encode_utf16().collect();
    unsafe {
        let h = OpenEventW(EVENT_MODIFY_STATE, 0, wide.as_ptr());
        if h.is_null() {
            return false;
        }
        let ok = SetEvent(h) != 0;
        CloseHandle(h);
        ok
    }
}

#[cfg(not(windows))]
pub fn signal_existing_agent_exit() -> bool {
    false
}

/// Launches the on-demand NOXToolkit.exe Settings/Dashboard UI located beside NOXAgent.exe.
pub fn launch_on_demand_ui(extra_arg: Option<&str>) -> bool {
    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(PathBuf::from))
        .unwrap_or_else(|| PathBuf::from("."));

    let ui_exe = exe_dir.join("NOXToolkit.exe");
    if !ui_exe.exists() {
        return false;
    }

    let mut cmd = Command::new(&ui_exe);
    if let Some(arg) = extra_arg {
        cmd.arg(arg);
    }
    cmd.spawn().is_ok()
}

/// Stage 6 Utility (Always-on-Top Window Pin): toggles HWND_TOPMOST on the current foreground window.
#[cfg(windows)]
pub fn toggle_foreground_always_on_top() -> Option<bool> {
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        GetForegroundWindow, GetWindowLongPtrW, SetWindowPos, GWL_EXSTYLE, HWND_NOTOPMOST,
        HWND_TOPMOST, SWP_NOMOVE, SWP_NOSIZE, WS_EX_TOPMOST,
    };

    unsafe {
        let hwnd = GetForegroundWindow();
        if hwnd.is_null() {
            return None;
        }
        let ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE) as u32;
        let is_topmost = (ex & WS_EX_TOPMOST) != 0;
        let target = if is_topmost { HWND_NOTOPMOST } else { HWND_TOPMOST };
        if SetWindowPos(hwnd, target, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE) != 0 {
            Some(!is_topmost)
        } else {
            None
        }
    }
}

#[cfg(not(windows))]
pub fn toggle_foreground_always_on_top() -> Option<bool> {
    None
}
