use std::collections::{HashMap, HashSet};

const CRITICAL_DENYLIST: &[&str] = &[
    "system",
    "idle",
    "registry",
    "smss",
    "csrss",
    "wininit",
    "services",
    "lsass",
    "svchost",
    "winlogon",
    "dwm",
    "explorer",
    "audiodg",
    "msmpeng",
    "securityhealthservice",
    "noxtoolkit",
    "noxagent",
    "easyanticheat",
    "easyanticheat_eos",
    "beservice",
    "vgtray",
    "vgc",
    "nvcontainer",
    "nvdisplay.container",
    "radeonsoftware",
];

const KNOWN_GAME_PATHS: &[&str] = &[
    "\\steamapps\\common\\",
    "\\epic games\\",
    "\\riot games\\",
    "\\xboxgames\\",
    "\\gog galaxy\\games\\",
    "\\ubisoft game launcher\\games\\",
    "\\ea games\\",
];

const KNOWN_GAME_EXES: &[&str] = &[
    "javaw",
    "minecraft.windows",
    "cs2",
    "valorant-win64-shipping",
    "fortniteclient-win64-shipping",
    "cyberpunk2077",
    "eldenring",
    "gta5",
    "rdr2",
    "r5apex",
    "overwatch",
    "rocketleague",
    "dota2",
    "league of legends",
];

#[derive(Debug, Clone)]
pub struct ProcessEntry {
    pub pid: u32,
    pub name: String,
    pub exe_path: String,
}

pub fn is_protected_process(name: &str, user_protected: &[String]) -> bool {
    let lower = name.trim_end_matches(".exe").to_ascii_lowercase();
    if CRITICAL_DENYLIST.contains(&lower.as_str()) {
        return true;
    }
    user_protected
        .iter()
        .any(|p| p.trim_end_matches(".exe").eq_ignore_ascii_case(&lower))
}

pub fn is_game_process(name: &str, exe_path: &str, custom_games: &[String]) -> bool {
    let lower_name = name.trim_end_matches(".exe").to_ascii_lowercase();
    if custom_games
        .iter()
        .any(|g| g.trim_end_matches(".exe").eq_ignore_ascii_case(&lower_name))
    {
        return true;
    }
    if KNOWN_GAME_EXES.contains(&lower_name.as_str()) {
        return true;
    }
    let lower_path = exe_path.to_ascii_lowercase();
    KNOWN_GAME_PATHS.iter().any(|marker| lower_path.contains(marker))
}

pub struct GameBoostState {
    pub active_game_pid: Option<u32>,
    pub active_game_name: Option<String>,
    /// Stores (original_priority_class, creation_time_100ns) to prevent PID-reuse priority corruption on restore
    saved_priorities: HashMap<u32, (u32, u64)>,
}

impl GameBoostState {
    pub fn new() -> Self {
        Self {
            active_game_pid: None,
            active_game_name: None,
            saved_priorities: HashMap::new(),
        }
    }

    pub fn tick(&mut self, enabled: bool, custom_games: &[String], protected_apps: &[String]) {
        if !enabled {
            if self.active_game_pid.is_some() {
                self.restore_all();
            }
            return;
        }

        let procs = enumerate_processes();
        let active_pids: HashSet<u32> = procs.iter().map(|p| p.pid).collect();

        if let Some(pid) = self.active_game_pid {
            if !active_pids.contains(&pid) {
                self.restore_all();
            } else {
                return;
            }
        }

        if let Some(game) = procs
            .iter()
            .find(|p| is_game_process(&p.name, &p.exe_path, custom_games))
        {
            self.engage(game, &procs, protected_apps);
        }
    }

    fn engage(&mut self, game: &ProcessEntry, procs: &[ProcessEntry], protected_apps: &[String]) {
        let self_pid = std::process::id();
        if let Some(saved) = set_process_priority_with_stamp(game.pid, PRIORITY_HIGH) {
            self.saved_priorities.insert(game.pid, saved);
        }

        for p in procs {
            if p.pid == game.pid || p.pid == self_pid || p.pid <= 4 {
                continue;
            }
            if is_protected_process(&p.name, protected_apps) {
                continue;
            }
            if p.exe_path.to_ascii_lowercase().starts_with("c:\\windows\\") {
                continue;
            }
            if let Some(saved) = set_process_priority_with_stamp(p.pid, PRIORITY_BELOW_NORMAL) {
                self.saved_priorities.insert(p.pid, saved);
            }
        }

        self.active_game_pid = Some(game.pid);
        self.active_game_name = Some(game.name.clone());
    }

    pub fn restore_all(&mut self) {
        for (pid, (orig_prio, expected_creation)) in self.saved_priorities.drain() {
            restore_process_priority_verified(pid, orig_prio, expected_creation);
        }
        self.active_game_pid = None;
        self.active_game_name = None;
    }
}

impl Drop for GameBoostState {
    fn drop(&mut self) {
        self.restore_all();
    }
}

const PRIORITY_HIGH: u32 = 0x0000_0080;
const PRIORITY_BELOW_NORMAL: u32 = 0x0000_4000;

#[cfg(windows)]
pub fn enumerate_processes() -> Vec<ProcessEntry> {
    use std::mem::{size_of, zeroed};
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    let mut out = Vec::new();
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snap == INVALID_HANDLE_VALUE || snap.is_null() {
            return out;
        }
        let mut entry: PROCESSENTRY32W = zeroed();
        entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;

        if Process32FirstW(snap, &mut entry) != 0 {
            loop {
                let len = entry
                    .szExeFile
                    .iter()
                    .position(|&c| c == 0)
                    .unwrap_or(entry.szExeFile.len());
                let name = String::from_utf16_lossy(&entry.szExeFile[..len]);
                let mut exe_path = String::new();

                let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, entry.th32ProcessID);
                if !h.is_null() {
                    let mut buf = [0u16; 512];
                    let mut sz = buf.len() as u32;
                    if QueryFullProcessImageNameW(h, 0, buf.as_mut_ptr(), &mut sz) != 0 {
                        exe_path = String::from_utf16_lossy(&buf[..sz as usize]);
                    }
                    CloseHandle(h);
                }

                out.push(ProcessEntry {
                    pid: entry.th32ProcessID,
                    name,
                    exe_path,
                });

                if Process32NextW(snap, &mut entry) == 0 {
                    break;
                }
            }
        }
        CloseHandle(snap);
    }
    out
}

#[cfg(windows)]
pub fn set_process_priority_with_stamp(pid: u32, priority_class: u32) -> Option<(u32, u64)> {
    use std::mem::zeroed;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME};
    use windows_sys::Win32::System::Threading::{
        GetPriorityClass, GetProcessTimes, OpenProcess, SetPriorityClass,
        PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SET_INFORMATION,
    };

    unsafe {
        let h = OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION,
            0,
            pid,
        );
        if h.is_null() {
            return None;
        }
        let mut c: FILETIME = zeroed();
        let mut e: FILETIME = zeroed();
        let mut k: FILETIME = zeroed();
        let mut u: FILETIME = zeroed();
        let stamp = if GetProcessTimes(h, &mut c, &mut e, &mut k, &mut u) != 0 {
            ((c.dwHighDateTime as u64) << 32) | (c.dwLowDateTime as u64)
        } else {
            0
        };
        let prev = GetPriorityClass(h);
        let ok = prev != 0 && SetPriorityClass(h, priority_class) != 0;
        CloseHandle(h);
        if ok { Some((prev, stamp)) } else { None }
    }
}

#[cfg(windows)]
fn restore_process_priority_verified(pid: u32, orig_prio: u32, expected_creation: u64) {
    use std::mem::zeroed;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME};
    use windows_sys::Win32::System::Threading::{
        GetProcessTimes, OpenProcess, SetPriorityClass, PROCESS_QUERY_LIMITED_INFORMATION,
        PROCESS_SET_INFORMATION,
    };

    unsafe {
        let h = OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION,
            0,
            pid,
        );
        if h.is_null() {
            return;
        }
        let mut c: FILETIME = zeroed();
        let mut e: FILETIME = zeroed();
        let mut k: FILETIME = zeroed();
        let mut u: FILETIME = zeroed();
        let matches = expected_creation == 0
            || (GetProcessTimes(h, &mut c, &mut e, &mut k, &mut u) != 0
                && (((c.dwHighDateTime as u64) << 32) | (c.dwLowDateTime as u64)) == expected_creation);
        if matches {
            let _ = SetPriorityClass(h, orig_prio);
        }
        CloseHandle(h);
    }
}

#[cfg(windows)]
pub fn set_process_priority(pid: u32, priority_class: u32) -> Option<u32> {
    set_process_priority_with_stamp(pid, priority_class).map(|(p, _)| p)
}

#[cfg(not(windows))]
pub fn enumerate_processes() -> Vec<ProcessEntry> {
    Vec::new()
}

#[cfg(not(windows))]
pub fn set_process_priority_with_stamp(_pid: u32, _priority_class: u32) -> Option<(u32, u64)> {
    None
}

#[cfg(not(windows))]
fn restore_process_priority_verified(_pid: u32, _orig_prio: u32, _expected_creation: u64) {}

#[cfg(not(windows))]
pub fn set_process_priority(_pid: u32, _priority_class: u32) -> Option<u32> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn critical_and_anticheat_processes_are_always_protected() {
        assert!(is_protected_process("csrss.exe", &[]));
        assert!(is_protected_process("EasyAntiCheat_EOS.exe", &[]));
        assert!(is_protected_process("vgc.exe", &[]));
        assert!(is_protected_process("NOXAgent.exe", &[]));
        assert!(is_protected_process("discord.exe", &["discord".to_string()]));
        assert!(!is_protected_process("notepad.exe", &[]));
    }

    #[test]
    fn detects_known_and_custom_game_paths() {
        assert!(is_game_process("cs2.exe", "D:\\Steam\\steamapps\\common\\CS2\\cs2.exe", &[]));
        assert!(is_game_process("mygame.exe", "E:\\Games\\mygame.exe", &["mygame".to_string()]));
        assert!(!is_game_process("chrome.exe", "C:\\Program Files\\Google\\Chrome\\chrome.exe", &[]));
    }
}
