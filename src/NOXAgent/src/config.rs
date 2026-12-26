use serde::{Deserialize, Serialize};
use std::fs;
use std::path::{Path, PathBuf};

/// Decimal SI formatting (1 KB = 1,000 B, 1 MB = 1,000 KB, 1 GB = 1,000 MB)
/// Matches NOX Toolkit v2.5.0+ and ISP / Windows network conventions.
pub const SI_KB: f64 = 1_000.0;
pub const SI_MB: f64 = 1_000_000.0;
pub const SI_GB: f64 = 1_000_000_000.0;

pub fn format_bytes_si(bytes: u64) -> String {
    let b = bytes as f64;
    if b >= SI_GB {
        format!("{:.2} GB", b / SI_GB)
    } else if b >= SI_MB {
        format!("{:.1} MB", b / SI_MB)
    } else if b >= SI_KB {
        format!("{:.1} KB", b / SI_KB)
    } else {
        format!("{bytes} B")
    }
}

pub fn format_speed_si(bytes_per_sec: f64, use_bits: bool) -> String {
    let v = bytes_per_sec.max(0.0);
    if use_bits {
        let bps = v * 8.0;
        if bps >= SI_GB {
            format!("{:.2} Gbps", bps / SI_GB)
        } else if bps >= SI_MB {
            format!("{:.2} Mbps", bps / SI_MB)
        } else if bps >= SI_KB {
            format!("{:.1} Kbps", bps / SI_KB)
        } else {
            format!("{:.0} bps", bps)
        }
    } else if v >= SI_GB {
        format!("{:.2} GB/s", v / SI_GB)
    } else if v >= SI_MB {
        format!("{:.2} MB/s", v / SI_MB)
    } else if v >= SI_KB {
        format!("{:.1} KB/s", v / SI_KB)
    } else {
        format!("{:.0} B/s", v)
    }
}

pub fn config_dir() -> PathBuf {
    if let Ok(appdata) = std::env::var("APPDATA") {
        PathBuf::from(appdata).join("NOXtuner")
    } else {
        PathBuf::from(".noxtuner")
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AgentConfig {
    pub auto_boost_games: bool,
    pub show_taskbar_monitor: bool,
    pub show_taskbar_total_traffic: bool,
    pub taskbar_total_show_session: bool,
    pub hide_taskbar_while_gaming: bool,
    pub use_bits_per_second: bool,
    pub auto_ram_trim_enabled: bool,
    pub auto_ram_trim_threshold_pct: u32,
    pub cpu_hog_guard_enabled: bool,
    pub cpu_hog_threshold_pct: f64,
    pub cpu_hog_sustained_seconds: u32,
    pub thermal_guard_enabled: bool,
    pub thermal_guard_threshold_c: f64,
    pub daily_cap_alert_enabled: bool,
    pub daily_cap_gb: f64,
    pub custom_games: Vec<String>,
    pub protected_apps: Vec<String>,
}

impl Default for AgentConfig {
    fn default() -> Self {
        Self {
            auto_boost_games: true,
            show_taskbar_monitor: true,
            show_taskbar_total_traffic: true,
            taskbar_total_show_session: false,
            hide_taskbar_while_gaming: true,
            use_bits_per_second: false,
            auto_ram_trim_enabled: false,
            auto_ram_trim_threshold_pct: 85,
            cpu_hog_guard_enabled: false,
            cpu_hog_threshold_pct: 30.0,
            cpu_hog_sustained_seconds: 8,
            thermal_guard_enabled: false,
            thermal_guard_threshold_c: 88.0,
            daily_cap_alert_enabled: false,
            daily_cap_gb: 10.0,
            custom_games: Vec::new(),
            protected_apps: vec![
                "discord".to_string(),
                "obs64".to_string(),
                "obs".to_string(),
                "voicemeeter".to_string(),
            ],
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
#[serde(rename_all = "PascalCase", default)]
pub struct PersistedTrafficStats {
    pub today_date_key: String,
    pub today_download_bytes: u64,
    pub today_upload_bytes: u64,
    pub month_key: String,
    pub month_download_bytes: u64,
    pub month_upload_bytes: u64,
    pub all_time_download_bytes: u64,
    pub all_time_upload_bytes: u64,
    pub session_download_bytes: u64,
    pub session_upload_bytes: u64,
    pub peak_download_bytes_per_sec: f64,
    pub peak_upload_bytes_per_sec: f64,
    /// Preserves HourlyHistory, DailyHistory, MonthlyHistory, and any future fields written by NOXToolkit.exe
    #[serde(flatten)]
    pub extra: serde_json::Map<String, serde_json::Value>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct AgentStatusSnapshot {
    pub version: String,
    pub pid: u32,
    pub working_set_mb: f64,
    pub ram_used_pct: u32,
    pub commit_used_pct: u32,
    pub pagefile_used_pct: u32,
    pub down_bytes_per_sec: f64,
    pub up_bytes_per_sec: f64,
    pub today_total_bytes: u64,
    pub session_total_bytes: u64,
    pub active_game: Option<String>,
    pub throttled_hog_count: usize,
}

pub fn write_atomic_json<T: Serialize>(path: &Path, value: &T) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let json = serde_json::to_string_pretty(value)
        .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))?;
    let tmp = path.with_extension(format!("{}.tmp", std::process::id()));
    fs::write(&tmp, json)?;
    let res = fs::rename(&tmp, path).or_else(|_| {
        // Retry once after brief pause if NOXToolkit.exe was concurrently reading the file
        std::thread::sleep(std::time::Duration::from_millis(15));
        fs::rename(&tmp, path)
    });
    if res.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    res
}

pub fn load_json_or_default<T: for<'de> Deserialize<'de> + Default>(path: &Path) -> T {
    fs::read_to_string(path)
        .ok()
        .and_then(|s| serde_json::from_str(&s).ok())
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decimal_si_formatting_matches_1000_base() {
        assert_eq!(format_bytes_si(999), "999 B");
        assert_eq!(format_bytes_si(1_000), "1.0 KB");
        assert_eq!(format_bytes_si(1_000_000), "1.0 MB");
        assert_eq!(format_bytes_si(1_500_000_000), "1.50 GB");
        assert_eq!(format_speed_si(1_000_000.0, false), "1.00 MB/s");
        assert_eq!(format_speed_si(1_000_000.0, true), "8.00 Mbps");
    }

    #[test]
    fn atomic_json_roundtrip_works() {
        let dir = std::env::temp_dir().join(format!("nox_agent_test_{}", std::process::id()));
        let file = dir.join("agent_config.json");
        let mut cfg = AgentConfig::default();
        cfg.daily_cap_gb = 42.5;
        write_atomic_json(&file, &cfg).unwrap();
        let loaded: AgentConfig = load_json_or_default(&file);
        assert!((loaded.daily_cap_gb - 42.5).abs() < 0.001);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn persisted_traffic_stats_preserves_unknown_history_fields() {
        let raw = r#"{"TodayDownloadBytes":1000,"HourlyHistory":[{"HourKey":"2026-12-26 20","DownloadBytes":500}]}"#;
        let parsed: PersistedTrafficStats = serde_json::from_str(raw).unwrap();
        assert_eq!(parsed.today_download_bytes, 1000);
        assert!(parsed.extra.contains_key("HourlyHistory"));
        let reserialized = serde_json::to_string(&parsed).unwrap();
        assert!(reserialized.contains("HourlyHistory"));
        assert!(reserialized.contains("2026-12-26 20"));
    }
}
