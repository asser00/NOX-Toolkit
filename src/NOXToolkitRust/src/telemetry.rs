use serde::{Deserialize, Serialize};
use std::path::PathBuf;
use std::process::Command;

#[derive(Clone, Default)]
pub struct TelemetrySnapshot {
    pub cpu_pct: u32,
    pub ram_used_gb: f64,
    pub ram_total_gb: f64,
    pub ram_pct: u32,
    pub commit_pct: u32,
    pub swap_pct: u32,
    pub down_bps: u64,
    pub up_bps: u64,
    pub gpu_name: String,
    pub gpu_temp: String,
    pub gpu_util: String,
    pub gpu_vram: String,
    pub gpu_power: String,
    pub agent_info: String,
    pub agent_running: bool,
    pub active_game: Option<String>,
    pub throttled_hogs: usize,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct AgentStatus {
    version: String,
    pid: u32,
    working_set_mb: f64,
    commit_used_pct: u32,
    pagefile_used_pct: u32,
    down_bytes_per_sec: f64,
    up_bytes_per_sec: f64,
    active_game: Option<String>,
    throttled_hog_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AgentConfigLite {
    pub auto_boost_games: bool,
    pub show_taskbar_monitor: bool,
    pub auto_ram_trim_enabled: bool,
    pub auto_ram_trim_threshold_pct: u32,
    pub cpu_hog_guard_enabled: bool,
    #[serde(flatten)]
    pub extra: serde_json::Map<String, serde_json::Value>,
}

impl Default for AgentConfigLite {
    fn default() -> Self {
        Self {
            auto_boost_games: true,
            show_taskbar_monitor: true,
            auto_ram_trim_enabled: false,
            auto_ram_trim_threshold_pct: 85,
            cpu_hog_guard_enabled: false,
            extra: serde_json::Map::new(),
        }
    }
}

pub struct TelemetryPoller {
    prev_idle: u64,
    prev_kernel: u64,
    prev_user: u64,
    prev_rx: u64,
    prev_tx: u64,
    pub snap: TelemetrySnapshot,
}

impl TelemetryPoller {
    pub fn new() -> Self {
        let mut p = Self {
            prev_idle: 0,
            prev_kernel: 0,
            prev_user: 0,
            prev_rx: 0,
            prev_tx: 0,
            snap: TelemetrySnapshot {
                gpu_name: "Detecting GPU...".to_string(),
                gpu_temp: "-- C".to_string(),
                gpu_util: "--%".to_string(),
                gpu_vram: "-- / -- MB".to_string(),
                gpu_power: "-- W".to_string(),
                agent_info: "NOXAgent: Stopped".to_string(),
                ..Default::default()
            },
        };
        p.poll_gpu();
        p.poll();
        p
    }

    pub fn poll(&mut self) {
        self.poll_cpu();
        self.poll_memory();
        self.poll_network();
        if let Some(a) = read_agent_status() {
            let alive = is_pid_alive(a.pid);
            self.snap.agent_running = alive;
            self.snap.agent_info = if alive {
                format!("NOXAgent v{} ({:.1} MB)", a.version, a.working_set_mb)
            } else {
                format!("NOXAgent v{} (Idle)", a.version)
            };
            self.snap.active_game = if alive { a.active_game } else { None };
            self.snap.throttled_hogs = if alive { a.throttled_hog_count } else { 0 };
            if self.snap.commit_pct == 0 && a.commit_used_pct > 0 {
                self.snap.commit_pct = a.commit_used_pct;
            }
            if self.snap.swap_pct == 0 && a.pagefile_used_pct > 0 {
                self.snap.swap_pct = a.pagefile_used_pct;
            }
            if self.snap.down_bps == 0 && a.down_bytes_per_sec > 0.0 {
                self.snap.down_bps = a.down_bytes_per_sec.round() as u64;
            }
            if self.snap.up_bps == 0 && a.up_bytes_per_sec > 0.0 {
                self.snap.up_bps = a.up_bytes_per_sec.round() as u64;
            }
        } else {
            self.snap.agent_running = false;
            self.snap.agent_info = "NOXAgent: Offline".to_string();
            self.snap.active_game = None;
            self.snap.throttled_hogs = 0;
        }
    }

    #[cfg(windows)]
    fn poll_cpu(&mut self) {
        use windows_sys::Win32::Foundation::FILETIME;
        use windows_sys::Win32::System::Threading::GetSystemTimes;
        let mut idle = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        let mut kernel = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        let mut user = FILETIME { dwLowDateTime: 0, dwHighDateTime: 0 };
        unsafe {
            if GetSystemTimes(&mut idle, &mut kernel, &mut user) == 0 {
                return;
            }
        }
        let i = ((idle.dwHighDateTime as u64) << 32) | (idle.dwLowDateTime as u64);
        let k = ((kernel.dwHighDateTime as u64) << 32) | (kernel.dwLowDateTime as u64);
        let u = ((user.dwHighDateTime as u64) << 32) | (user.dwLowDateTime as u64);

        if self.prev_kernel > 0 {
            let di = i.saturating_sub(self.prev_idle);
            let dt = k.saturating_sub(self.prev_kernel) + u.saturating_sub(self.prev_user);
            if dt > 0 {
                let busy = dt.saturating_sub(di);
                self.snap.cpu_pct = ((busy * 100) / dt).min(100) as u32;
            }
        }
        self.prev_idle = i;
        self.prev_kernel = k;
        self.prev_user = u;
    }

    #[cfg(not(windows))]
    fn poll_cpu(&mut self) {}

    #[cfg(windows)]
    fn poll_memory(&mut self) {
        use windows_sys::Win32::System::SystemInformation::{GlobalMemoryStatusEx, MEMORYSTATUSEX};
        let mut ms: MEMORYSTATUSEX = unsafe { std::mem::zeroed() };
        ms.dwLength = std::mem::size_of::<MEMORYSTATUSEX>() as u32;
        if unsafe { GlobalMemoryStatusEx(&mut ms) } != 0 {
            const GB: f64 = 1024.0 * 1024.0 * 1024.0;
            self.snap.ram_total_gb = ms.ullTotalPhys as f64 / GB;
            self.snap.ram_used_gb = ms.ullTotalPhys.saturating_sub(ms.ullAvailPhys) as f64 / GB;
            self.snap.ram_pct = ms.dwMemoryLoad;
            let commit_used = ms.ullTotalPageFile.saturating_sub(ms.ullAvailPageFile);
            self.snap.commit_pct = if ms.ullTotalPageFile > 0 {
                ((commit_used * 100) / ms.ullTotalPageFile).min(100) as u32
            } else {
                0
            };
            let pf_total = ms.ullTotalPageFile.saturating_sub(ms.ullTotalPhys);
            let pf_used = ms.ullTotalPageFile
                .saturating_sub(ms.ullAvailPageFile)
                .saturating_sub(ms.ullTotalPhys.saturating_sub(ms.ullAvailPhys));
            self.snap.swap_pct = if pf_total > 0 {
                ((pf_used * 100) / pf_total).min(100) as u32
            } else {
                0
            };
        }
    }

    #[cfg(not(windows))]
    fn poll_memory(&mut self) {}

    #[cfg(windows)]
    fn poll_network(&mut self) {
        use windows_sys::Win32::NetworkManagement::IpHelper::{
            FreeMibTable, GetIfTable2, MIB_IF_TABLE2,
        };
        use windows_sys::Win32::NetworkManagement::Ndis::IfOperStatusUp;
        let mut table: *mut MIB_IF_TABLE2 = std::ptr::null_mut();
        let rc = unsafe { GetIfTable2(&mut table) };
        if rc != 0 || table.is_null() {
            return;
        }
        let mut rx_total = 0u64;
        let mut tx_total = 0u64;
        unsafe {
            let count = (*table).NumEntries as usize;
            let rows = std::slice::from_raw_parts((*table).Table.as_ptr(), count);
            for row in rows {
                if row.OperStatus == IfOperStatusUp
                    && row.InterfaceAndOperStatusFlags._bitfield & 1 != 0
                    && row.Type != 24
                {
                    rx_total = rx_total.saturating_add(row.InOctets);
                    tx_total = tx_total.saturating_add(row.OutOctets);
                }
            }
            FreeMibTable(table as *const _);
        }
        if self.prev_rx > 0 {
            self.snap.down_bps = rx_total.saturating_sub(self.prev_rx);
            self.snap.up_bps = tx_total.saturating_sub(self.prev_tx);
        }
        self.prev_rx = rx_total;
        self.prev_tx = tx_total;
    }

    #[cfg(not(windows))]
    fn poll_network(&mut self) {}

    pub fn poll_gpu(&mut self) {
        let out = Command::new("nvidia-smi")
            .args([
                "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total,power.draw",
                "--format=csv,noheader,nounits",
            ])
            .output();
        if let Ok(o) = out {
            if o.status.success() {
                let s = String::from_utf8_lossy(&o.stdout);
                if let Some(line) = s.lines().next() {
                    let parts: Vec<&str> = line.split(',').map(|x| x.trim()).collect();
                    if parts.len() >= 6 {
                        self.snap.gpu_name = parts[0].to_string();
                        self.snap.gpu_temp = format!("{} C", parts[1]);
                        self.snap.gpu_util = format!("{}%", parts[2]);
                        self.snap.gpu_vram = format!("{} / {} MB", parts[3], parts[4]);
                        self.snap.gpu_power = format!("{} W", parts[5]);
                        return;
                    }
                }
            }
        }
        self.snap.gpu_name = "GPU Telemetry (Standard)".to_string();
    }
}

pub fn format_speed_si(bps: u64) -> String {
    let v = bps as f64;
    if v >= 1_000_000_000.0 {
        format!("{:.2} GB/s", v / 1_000_000_000.0)
    } else if v >= 1_000_000.0 {
        format!("{:.2} MB/s", v / 1_000_000.0)
    } else {
        format!("{:.1} KB/s", v / 1_000.0)
    }
}

pub fn config_dir() -> PathBuf {
    let base = std::env::var_os("APPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."));
    base.join("NOXtuner")
}

fn read_agent_status() -> Option<AgentStatus> {
    let raw = std::fs::read_to_string(config_dir().join("agent_status.json")).ok()?;
    serde_json::from_str(&raw).ok()
}

pub fn run_command_line(program: &str, args: &[&str]) -> String {
    match Command::new(program).args(args).output() {
        Ok(o) => {
            let s = String::from_utf8_lossy(&o.stdout).trim().to_string();
            if !s.is_empty() {
                s.lines().take(6).collect::<Vec<_>>().join(" | ")
            } else if o.status.success() {
                "Completed successfully.".to_string()
            } else {
                format!("Exit code: {}", o.status)
            }
        }
        Err(e) => format!("Error running {program}: {e}"),
    }
}

pub fn load_agent_config_from(path: &std::path::Path) -> AgentConfigLite {
    std::fs::read_to_string(path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

pub fn save_agent_config_to(path: &std::path::Path, cfg: &AgentConfigLite) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let json = serde_json::to_string_pretty(cfg)
        .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))?;
    let tmp = path.with_extension(format!("{}.tmp", std::process::id()));
    std::fs::write(&tmp, json)?;
    let res = std::fs::rename(&tmp, path).or_else(|_| {
        std::thread::sleep(std::time::Duration::from_millis(15));
        std::fs::rename(&tmp, path)
    });
    if res.is_err() {
        let _ = std::fs::remove_file(&tmp);
    }
    res
}

pub fn load_agent_config() -> AgentConfigLite {
    load_agent_config_from(&config_dir().join("agent_config.json"))
}

pub fn save_agent_config(cfg: &AgentConfigLite) -> std::io::Result<()> {
    save_agent_config_to(&config_dir().join("agent_config.json"), cfg)
}

pub fn launch_sibling_exe(exe_name: &str, args: &[&str]) -> bool {
    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(PathBuf::from))
        .unwrap_or_else(|| PathBuf::from("."));
    let candidate = exe_dir.join(exe_name);
    if candidate.exists() {
        return Command::new(candidate).args(args).spawn().is_ok();
    }
    false
}

#[cfg(windows)]
fn is_pid_alive(pid: u32) -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, STILL_ACTIVE};
    use windows_sys::Win32::System::Threading::{
        GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };
    if pid == 0 {
        return false;
    }
    unsafe {
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if h.is_null() {
            return false;
        }
        let mut code: u32 = 0;
        let ok = GetExitCodeProcess(h, &mut code) != 0 && code == STILL_ACTIVE as u32;
        CloseHandle(h);
        ok
    }
}

#[cfg(not(windows))]
fn is_pid_alive(_pid: u32) -> bool {
    false
}

#[cfg(windows)]
pub fn trim_background_ram_now() -> usize {
    use std::mem::{size_of, zeroed};
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::ProcessStatus::EmptyWorkingSet;
    use windows_sys::Win32::System::Threading::{
        OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SET_QUOTA,
    };

    const SKIP: &[&str] = &[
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
                if pid > 4 && pid != self_pid {
                    let len = pe.szExeFile.iter().position(|&c| c == 0).unwrap_or(pe.szExeFile.len());
                    let lower = String::from_utf16_lossy(&pe.szExeFile[..len]).to_ascii_lowercase();
                    let stem = lower.strip_suffix(".exe").unwrap_or(&lower);
                    if !SKIP.contains(&stem) {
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
pub fn trim_background_ram_now() -> usize {
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_decimal_si_speeds() {
        assert_eq!(format_speed_si(500), "0.5 KB/s");
        assert_eq!(format_speed_si(1_500_000), "1.50 MB/s");
        assert_eq!(format_speed_si(2_500_000_000), "2.50 GB/s");
    }

    #[test]
    fn agent_config_lite_roundtrip_preserves_unknown_keys() {
        let dir = std::env::temp_dir().join(format!("nox_rust_ui_test_{}", std::process::id()));
        let path = dir.join("agent_config.json");
        let _ = std::fs::create_dir_all(&dir);
        let raw = r#"{"AutoBoostGames":true,"DailyCapGb":25.0,"CustomGames":["cs2.exe"]}"#;
        std::fs::write(&path, raw).unwrap();

        let mut cfg = load_agent_config_from(&path);
        assert!(cfg.auto_boost_games);
        cfg.auto_ram_trim_enabled = true;
        save_agent_config_to(&path, &cfg).unwrap();

        let reread = std::fs::read_to_string(&path).unwrap();
        assert!(reread.contains("DailyCapGb"));
        assert!(reread.contains("CustomGames"));
        assert!(reread.contains("\"AutoRamTrimEnabled\": true"));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
