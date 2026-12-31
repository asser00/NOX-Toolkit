mod config;
mod cpu_hog;
mod game_boost;
mod ipc;
mod memory;
mod network;
mod osd;
mod taskbar_monitor;
mod tray_and_hotkeys;

use config::{
    config_dir, format_bytes_si, format_speed_si, load_json_or_default, write_atomic_json,
    AgentConfig, AgentStatusSnapshot,
};
use cpu_hog::CpuHogGuard;
use game_boost::GameBoostState;
use memory::{
    read_memory_telemetry, self_working_set_mb, trim_background_working_sets,
    trim_self_working_set,
};
use network::NetworkTracker;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tray_and_hotkeys::AgentLiveState;

const AGENT_VERSION: &str = env!("CARGO_PKG_VERSION");

fn main() {
    let args: Vec<String> = std::env::args().collect();

    if args.iter().any(|a| a == "--version") {
        println!("NOXAgent v{AGENT_VERSION}");
        return;
    }

    if args.iter().any(|a| a == "--exit") {
        if ipc::signal_existing_agent_exit() {
            println!("Signaled running NOXAgent to exit cleanly.");
        } else {
            println!("No running NOXAgent instance found.");
        }
        return;
    }

    if args.iter().any(|a| a == "--launch-ui") {
        if ipc::launch_on_demand_ui(None) {
            println!("Launched NOXToolkit UI.");
        } else {
            eprintln!("NOXToolkit.exe not found next to NOXAgent.exe.");
        }
        return;
    }

    if args.iter().any(|a| a == "--pin-window") {
        match ipc::toggle_foreground_always_on_top() {
            Some(true) => println!("Pinned foreground window Always-on-Top."),
            Some(false) => println!("Unpinned foreground window."),
            None => eprintln!("No foreground window available to pin."),
        }
        return;
    }

    let cfg_dir = config_dir();
    let cfg_path = cfg_dir.join("agent_config.json");
    let status_path = cfg_dir.join("agent_status.json");
    let mut cfg: AgentConfig = load_json_or_default(&cfg_path);

    if args.iter().any(|a| a == "--self-check") {
        run_self_check(&cfg_dir, &cfg);
        return;
    }

    if args.iter().any(|a| a == "--osd") {
        #[cfg(windows)]
        {
            let exit_ev = create_exit_event();
            osd::run_native_osd_window(status_path, cfg.use_bits_per_second, exit_ev);
            if !exit_ev.is_null() {
                unsafe { windows_sys::Win32::Foundation::CloseHandle(exit_ev); }
            }
        }
        return;
    }

    // 24/7 Ultra-Light Background Loop (~4-8 MB RAM, 0% CLR overhead)
    #[cfg(windows)]
    let Some(_instance_mutex) = ipc::acquire_single_instance_mutex() else {
        eprintln!("NOXAgent is already running.");
        return;
    };

    let no_tray = args.iter().any(|a| a == "--no-tray");
    let mut net = NetworkTracker::new(cfg_dir.clone());
    let mut booster = GameBoostState::new();
    let mut hog_guard = CpuHogGuard::new();
    let mut tick_count: u64 = 0;
    let mut last_ram_trim_at: Option<Instant> = None;

    #[cfg(windows)]
    let exit_event = create_exit_event();
    #[cfg(windows)]
    let exit_event_raw = exit_event as usize;
    #[cfg(not(windows))]
    let exit_event_raw = 0usize;

    let exit_flag = Arc::new(AtomicBool::new(false));
    let live_state = Arc::new(Mutex::new(AgentLiveState {
        use_bits_per_second: cfg.use_bits_per_second,
        show_taskbar_monitor: cfg.show_taskbar_monitor,
        show_taskbar_total_traffic: cfg.show_taskbar_total_traffic,
        taskbar_total_show_session: cfg.taskbar_total_show_session,
        hide_taskbar_while_gaming: cfg.hide_taskbar_while_gaming,
        protected_apps: cfg.protected_apps.clone(),
        ..Default::default()
    }));

    let tray_handle = if !no_tray {
        Some(tray_and_hotkeys::spawn_tray_and_hotkeys(
            Arc::clone(&live_state),
            Arc::clone(&exit_flag),
            exit_event_raw,
        ))
    } else {
        None
    };

    let taskbar_handle = if !no_tray {
        Some(taskbar_monitor::spawn_taskbar_monitor(
            Arc::clone(&live_state),
            Arc::clone(&exit_flag),
        ))
    } else {
        None
    };

    trim_self_working_set();

    loop {
        if exit_flag.load(Ordering::Relaxed) {
            break;
        }
        #[cfg(windows)]
        if is_exit_signaled(exit_event) {
            break;
        }

        // Hot-reload agent_config.json every 5 seconds so UI changes apply without restarting NOXAgent
        if tick_count > 0 && tick_count % 5 == 0 && cfg_path.exists() {
            cfg = load_json_or_default(&cfg_path);
        }
        tick_count = tick_count.wrapping_add(1);

        let sample = net.poll();
        let mem = read_memory_telemetry();
        booster.tick(cfg.auto_boost_games, &cfg.custom_games, &cfg.protected_apps);
        hog_guard.tick(
            cfg.cpu_hog_guard_enabled,
            cfg.cpu_hog_threshold_pct,
            cfg.cpu_hog_sustained_seconds,
            booster.active_game_pid,
            &cfg.protected_apps,
        );

        if cfg.auto_ram_trim_enabled && mem.ram_used_pct >= cfg.auto_ram_trim_threshold_pct {
            let cooldown_ok = last_ram_trim_at
                .map(|t| t.elapsed() >= Duration::from_secs(60))
                .unwrap_or(true);
            if cooldown_ok {
                let _ = trim_background_working_sets(booster.active_game_pid, &cfg.protected_apps);
                last_ram_trim_at = Some(Instant::now());
            }
        }

        let today_total = net.stats.today_download_bytes + net.stats.today_upload_bytes;
        let session_total = net.stats.session_download_bytes + net.stats.session_upload_bytes;

        if let Ok(mut st) = live_state.lock() {
            st.down_bytes_per_sec = sample.down_bytes_per_sec;
            st.up_bytes_per_sec = sample.up_bytes_per_sec;
            st.ram_used_pct = mem.ram_used_pct;
            st.today_total_bytes = today_total;
            st.session_total_bytes = session_total;
            st.show_taskbar_monitor = cfg.show_taskbar_monitor;
            st.show_taskbar_total_traffic = cfg.show_taskbar_total_traffic;
            st.taskbar_total_show_session = cfg.taskbar_total_show_session;
            st.hide_taskbar_while_gaming = cfg.hide_taskbar_while_gaming;
            st.active_game = booster.active_game_name.clone();
            st.active_game_pid = booster.active_game_pid;
            st.protected_apps = cfg.protected_apps.clone();
        }

        let snap = AgentStatusSnapshot {
            version: AGENT_VERSION.to_string(),
            pid: std::process::id(),
            working_set_mb: (self_working_set_mb() * 100.0).round() / 100.0,
            ram_used_pct: mem.ram_used_pct,
            commit_used_pct: mem.commit_used_pct,
            pagefile_used_pct: mem.pagefile_used_pct,
            down_bytes_per_sec: sample.down_bytes_per_sec,
            up_bytes_per_sec: sample.up_bytes_per_sec,
            today_total_bytes: today_total,
            session_total_bytes: session_total,
            active_game: booster.active_game_name.clone(),
            throttled_hog_count: hog_guard.throttled_count(),
        };
        let _ = write_atomic_json(&status_path, &snap);

        std::thread::sleep(Duration::from_secs(1));
    }

    exit_flag.store(true, Ordering::SeqCst);
    tray_and_hotkeys::cleanup_osd_child();
    if let Some(h) = tray_handle {
        let _ = h.join();
    }
    if let Some(h) = taskbar_handle {
        let _ = h.join();
    }

    net.save();
    booster.restore_all();
    hog_guard.restore_all();

    #[cfg(windows)]
    if !exit_event.is_null() {
        unsafe {
            windows_sys::Win32::Foundation::CloseHandle(exit_event);
        }
    }
}

fn run_self_check(cfg_dir: &std::path::Path, cfg: &AgentConfig) {
    let mut net = NetworkTracker::new(cfg_dir.to_path_buf());
    let _ = net.poll();
    std::thread::sleep(Duration::from_millis(250));
    let sample = net.poll();
    let mem = read_memory_telemetry();
    let ws = self_working_set_mb();

    println!("NOXAgent v{AGENT_VERSION} Self-Check OK");
    println!("  Self Working Set : {ws:.2} MB");
    println!(
        "  System Memory    : RAM {}% | Commit {}% | Pagefile {}%",
        mem.ram_used_pct, mem.commit_used_pct, mem.pagefile_used_pct
    );
    println!(
        "  Live Network     : Down {} | Up {} | Today {}",
        format_speed_si(sample.down_bytes_per_sec, cfg.use_bits_per_second),
        format_speed_si(sample.up_bytes_per_sec, cfg.use_bits_per_second),
        format_bytes_si(net.stats.today_download_bytes + net.stats.today_upload_bytes)
    );
}

#[cfg(windows)]
fn create_exit_event() -> windows_sys::Win32::Foundation::HANDLE {
    use windows_sys::Win32::System::Threading::CreateEventW;
    let wide: Vec<u16> = ipc::EXIT_EVENT_NAME.encode_utf16().collect();
    unsafe { CreateEventW(std::ptr::null(), 1, 0, wide.as_ptr()) }
}

#[cfg(windows)]
fn is_exit_signaled(h: windows_sys::Win32::Foundation::HANDLE) -> bool {
    use windows_sys::Win32::Foundation::WAIT_OBJECT_0;
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    if h.is_null() {
        return false;
    }
    unsafe { WaitForSingleObject(h, 0) == WAIT_OBJECT_0 }
}
