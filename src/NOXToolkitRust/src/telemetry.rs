use serde::Deserialize;
use std::path::PathBuf;
use std::process::Command;

#[derive(Clone, Default)]
pub struct TelemetrySnapshot {
    pub cpu_pct: u32,
    pub ram_used_gb: f64,
    pub ram_total_gb: f64,
    pub ram_pct: u32,
    pub swap_pct: u32,
    pub down_bps: u64,
    pub up_bps: u64,
    pub gpu_name: String,
    pub gpu_temp: String,
    pub gpu_util: String,
    pub gpu_vram: String,
    pub gpu_power: String,
    pub agent_info: String,
}

#[derive(Default, Deserialize)]
struct AgentStatus {
    #[serde(default)]
    version: String,
    #[serde(default)]
    working_set_mb: f64,
    #[serde(default)]
    down_bytes_per_sec: u64,
    #[serde(default)]
    up_bytes_per_sec: u64,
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
                agent_info: "Native Rust Engine".to_string(),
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
            self.snap.agent_info = format!("NOXAgent v{} ({:.1} MB)", a.version, a.working_set_mb);
            if self.snap.down_bps == 0 && a.down_bytes_per_sec > 0 {
                self.snap.down_bps = a.down_bytes_per_sec;
            }
            if self.snap.up_bps == 0 && a.up_bytes_per_sec > 0 {
                self.snap.up_bps = a.up_bytes_per_sec;
            }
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
