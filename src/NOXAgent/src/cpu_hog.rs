use crate::game_boost::{is_protected_process, set_process_priority};
use std::collections::{HashMap, HashSet};
use std::time::Instant;

const PRIORITY_BELOW_NORMAL: u32 = 0x0000_4000;

/// Native Rust Bill2-style opt-in Auto CPU-Hog Guard.
/// Tracks sustained per-PID CPU usage and throttles runaway background hogs while
/// protecting the foreground window, active games, critical OS services, and anti-cheat.
pub struct CpuHogGuard {
    prev_cpu_100ns: HashMap<u32, (u64, Instant)>,
    sustained_since: HashMap<u32, Instant>,
    throttled_orig_prio: HashMap<u32, u32>,
}

impl CpuHogGuard {
    pub fn new() -> Self {
        Self {
            prev_cpu_100ns: HashMap::new(),
            sustained_since: HashMap::new(),
            throttled_orig_prio: HashMap::new(),
        }
    }

    pub fn throttled_count(&self) -> usize {
        self.throttled_orig_prio.len()
    }

    pub fn tick(
        &mut self,
        enabled: bool,
        threshold_pct: f64,
        sustained_secs: u32,
        active_game_pid: Option<u32>,
        protected_apps: &[String],
    ) {
        if !enabled {
            if !self.throttled_orig_prio.is_empty() {
                self.restore_all();
            }
            return;
        }

        let fg_pid = foreground_pid();
        let self_pid = std::process::id();
        let logical_cores = std::thread::available_parallelism()
            .map(|n| n.get() as f64)
            .unwrap_or(4.0)
            .max(1.0);
        let now = Instant::now();

        let procs = crate::game_boost::enumerate_processes();
        let active_pids: HashSet<u32> = procs.iter().map(|p| p.pid).collect();

        // Prune exited PIDs every tick so 24/7 uptime never leaks memory or collides on PID reuse
        self.prev_cpu_100ns.retain(|pid, _| active_pids.contains(pid));
        self.sustained_since.retain(|pid, _| active_pids.contains(pid));
        self.throttled_orig_prio.retain(|pid, _| active_pids.contains(pid));

        for p in &procs {
            if p.pid <= 4
                || p.pid == self_pid
                || p.pid == fg_pid
                || Some(p.pid) == active_game_pid
                || is_protected_process(&p.name, protected_apps)
            {
                continue;
            }

            let Some(cpu_100ns) = read_process_cpu_100ns(p.pid) else {
                continue;
            };

            if let Some((prev_time, prev_at)) = self.prev_cpu_100ns.insert(p.pid, (cpu_100ns, now)) {
                let wall_100ns = now.duration_since(prev_at).as_secs_f64() * 10_000_000.0;
                if wall_100ns > 1_000_000.0 && cpu_100ns >= prev_time {
                    let pct = ((cpu_100ns - prev_time) as f64 / (wall_100ns * logical_cores)) * 100.0;
                    if pct >= threshold_pct {
                        let first = *self.sustained_since.entry(p.pid).or_insert(now);
                        if now.duration_since(first).as_secs() >= sustained_secs as u64
                            && !self.throttled_orig_prio.contains_key(&p.pid)
                        {
                            if let Some(orig) = set_process_priority(p.pid, PRIORITY_BELOW_NORMAL) {
                                self.throttled_orig_prio.insert(p.pid, orig);
                            }
                        }
                    } else {
                        self.sustained_since.remove(&p.pid);
                        if let Some(orig) = self.throttled_orig_prio.remove(&p.pid) {
                            let _ = set_process_priority(p.pid, orig);
                        }
                    }
                }
            }
        }
    }

    pub fn restore_all(&mut self) {
        for (pid, orig) in self.throttled_orig_prio.drain() {
            let _ = set_process_priority(pid, orig);
        }
        self.sustained_since.clear();
    }
}

impl Drop for CpuHogGuard {
    fn drop(&mut self) {
        self.restore_all();
    }
}

#[cfg(windows)]
fn foreground_pid() -> u32 {
    use windows_sys::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId};
    unsafe {
        let hwnd = GetForegroundWindow();
        if hwnd.is_null() {
            return 0;
        }
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut pid);
        pid
    }
}

#[cfg(windows)]
fn read_process_cpu_100ns(pid: u32) -> Option<u64> {
    use std::mem::zeroed;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME};
    use windows_sys::Win32::System::Threading::{
        GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
    };

    unsafe {
        let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if h.is_null() {
            return None;
        }
        let mut c: FILETIME = zeroed();
        let mut e: FILETIME = zeroed();
        let mut k: FILETIME = zeroed();
        let mut u: FILETIME = zeroed();
        let ok = GetProcessTimes(h, &mut c, &mut e, &mut k, &mut u) != 0;
        CloseHandle(h);
        if !ok {
            return None;
        }
        let kt = ((k.dwHighDateTime as u64) << 32) | (k.dwLowDateTime as u64);
        let ut = ((u.dwHighDateTime as u64) << 32) | (u.dwLowDateTime as u64);
        Some(kt.saturating_add(ut))
    }
}

#[cfg(not(windows))]
fn foreground_pid() -> u32 {
    0
}

#[cfg(not(windows))]
fn read_process_cpu_100ns(_pid: u32) -> Option<u64> {
    None
}
