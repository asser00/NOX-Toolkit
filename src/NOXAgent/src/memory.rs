#[derive(Debug, Clone, Copy, Default)]
pub struct MemoryTelemetry {
    pub ram_total_bytes: u64,
    pub ram_avail_bytes: u64,
    pub ram_used_pct: u32,
    pub commit_total_bytes: u64,
    pub commit_used_bytes: u64,
    pub commit_used_pct: u32,
    pub pagefile_total_bytes: u64,
    pub pagefile_used_bytes: u64,
    pub pagefile_used_pct: u32,
}

#[cfg(windows)]
pub fn read_memory_telemetry() -> MemoryTelemetry {
    use std::mem::{size_of, zeroed};
    use windows_sys::Win32::System::ProcessStatus::{EnumPageFilesW, ENUM_PAGE_FILE_INFORMATION};
    use windows_sys::Win32::System::SystemInformation::{
        GetSystemInfo, GlobalMemoryStatusEx, MEMORYSTATUSEX, SYSTEM_INFO,
    };

    let mut out = MemoryTelemetry::default();

    unsafe {
        let mut mem: MEMORYSTATUSEX = zeroed();
        mem.dwLength = size_of::<MEMORYSTATUSEX>() as u32;
        if GlobalMemoryStatusEx(&mut mem) != 0 {
            out.ram_total_bytes = mem.ullTotalPhys;
            out.ram_avail_bytes = mem.ullAvailPhys;
            out.ram_used_pct = mem.dwMemoryLoad;
            out.commit_total_bytes = mem.ullTotalPageFile;
            out.commit_used_bytes = mem.ullTotalPageFile.saturating_sub(mem.ullAvailPageFile);
            if out.commit_total_bytes > 0 {
                out.commit_used_pct = ((out.commit_used_bytes as f64 / out.commit_total_bytes as f64) * 100.0).round() as u32;
            }
        }

        let mut sys_info: SYSTEM_INFO = zeroed();
        GetSystemInfo(&mut sys_info);
        let page_size = (sys_info.dwPageSize as u64).max(4096);

        #[derive(Default)]
        struct PagefileAcc {
            page_size: u64,
            total: u64,
            used: u64,
        }

        unsafe extern "system" fn enum_cb(
            ctx: *mut core::ffi::c_void,
            info: *mut ENUM_PAGE_FILE_INFORMATION,
            _name: windows_sys::core::PCWSTR,
        ) -> windows_sys::Win32::Foundation::BOOL {
            if !ctx.is_null() && !info.is_null() {
                let acc = &mut *(ctx as *mut PagefileAcc);
                acc.total = acc.total.saturating_add(((*info).TotalSize as u64).saturating_mul(acc.page_size));
                acc.used = acc.used.saturating_add(((*info).TotalInUse as u64).saturating_mul(acc.page_size));
            }
            1
        }

        let mut acc = PagefileAcc {
            page_size,
            total: 0,
            used: 0,
        };
        EnumPageFilesW(Some(enum_cb), (&mut acc as *mut PagefileAcc).cast());
        out.pagefile_total_bytes = acc.total;
        out.pagefile_used_bytes = acc.used;
        if acc.total > 0 {
            out.pagefile_used_pct = ((acc.used as f64 / acc.total as f64) * 100.0).round() as u32;
        }
    }

    out
}

#[cfg(windows)]
pub fn self_working_set_mb() -> f64 {
    use std::mem::{size_of, zeroed};
    use windows_sys::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
    use windows_sys::Win32::System::Threading::GetCurrentProcess;

    unsafe {
        let mut pmc: PROCESS_MEMORY_COUNTERS = zeroed();
        pmc.cb = size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        if GetProcessMemoryInfo(GetCurrentProcess(), &mut pmc, pmc.cb) != 0 {
            return pmc.WorkingSetSize as f64 / (1024.0 * 1024.0);
        }
    }
    0.0
}

#[cfg(windows)]
pub fn trim_self_working_set() {
    use windows_sys::Win32::System::ProcessStatus::EmptyWorkingSet;
    use windows_sys::Win32::System::Threading::GetCurrentProcess;

    unsafe {
        let _ = EmptyWorkingSet(GetCurrentProcess());
    }
}

const CRITICAL_OR_PROTECTED_EXES: &[&str] = &[
    "system",
    "idle",
    "registry",
    "smss",
    "csrss",
    "wininit",
    "services",
    "lsass",
    "dwm",
    "audiodg",
    "fontdrvhost",
    "noxagent",
    "noxtoolkit",
    "noxtoolkitrust",
];

pub fn is_critical_or_protected_process(exe_name_lower: &str, protected_apps: &[String]) -> bool {
    let trimmed = exe_name_lower.trim().to_ascii_lowercase();
    let stem = trimmed.strip_suffix(".exe").unwrap_or(&trimmed);
    if stem.is_empty() || CRITICAL_OR_PROTECTED_EXES.contains(&stem) {
        return true;
    }
    protected_apps.iter().any(|p| {
        let pl = p.trim().to_ascii_lowercase();
        let ps = pl.strip_suffix(".exe").unwrap_or(&pl);
        !ps.is_empty() && ps == stem
    })
}

#[cfg(windows)]
pub fn trim_background_working_sets(active_game_pid: Option<u32>, protected_apps: &[String]) -> usize {
    use std::mem::{size_of, zeroed};
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::ProcessStatus::EmptyWorkingSet;
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SET_QUOTA,
    };

    let self_pid = std::process::id();
    let mut trimmed = 0usize;

    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snap == INVALID_HANDLE_VALUE || snap.is_null() {
            return 0;
        }

        let mut pe: PROCESSENTRY32W = zeroed();
        pe.dwSize = size_of::<PROCESSENTRY32W>() as u32;

        if Process32FirstW(snap, &mut pe) != 0 {
            loop {
                let pid = pe.th32ProcessID;
                if pid > 4 && pid != self_pid && Some(pid) != active_game_pid {
                    let len = pe.szExeFile.iter().position(|&c| c == 0).unwrap_or(pe.szExeFile.len());
                    let exe_lower = String::from_utf16_lossy(&pe.szExeFile[..len]).to_ascii_lowercase();
                    if !is_critical_or_protected_process(&exe_lower, protected_apps) {
                        let h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
                        if !h.is_null() {
                            if EmptyWorkingSet(h) != 0 {
                                trimmed += 1;
                            }
                            CloseHandle(h);
                        }
                    }
                }
                if Process32NextW(snap, &mut pe) == 0 {
                    break;
                }
            }
        }
        CloseHandle(snap);
    }

    trimmed
}

#[cfg(not(windows))]
pub fn trim_background_working_sets(_active_game_pid: Option<u32>, _protected_apps: &[String]) -> usize {
    0
}

#[cfg(not(windows))]
pub fn read_memory_telemetry() -> MemoryTelemetry {
    MemoryTelemetry::default()
}

#[cfg(not(windows))]
pub fn self_working_set_mb() -> f64 {
    0.0
}

#[cfg(not(windows))]
pub fn trim_self_working_set() {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_real_system_memory_and_self_footprint() {
        let mem = read_memory_telemetry();
        assert!(mem.ram_total_bytes > 0);
        assert!(mem.ram_used_pct <= 100);
        let ws = self_working_set_mb();
        assert!(ws > 0.0 && ws < 100.0, "Expected tiny native Rust footprint, got {ws} MB");
    }

    #[test]
    fn protects_critical_and_user_processes() {
        let user = vec!["discord".to_string(), "obs64.exe".to_string()];
        assert!(is_critical_or_protected_process("system", &user));
        assert!(is_critical_or_protected_process("lsass.exe", &user));
        assert!(is_critical_or_protected_process("noxagent.exe", &user));
        assert!(is_critical_or_protected_process("noxtoolkit.exe", &user));
        assert!(is_critical_or_protected_process("noxtoolkitrust.exe", &user));
        assert!(is_critical_or_protected_process("discord.exe", &user));
        assert!(is_critical_or_protected_process("obs64.exe", &user));
        assert!(!is_critical_or_protected_process("chrome.exe", &user));
    }
}
