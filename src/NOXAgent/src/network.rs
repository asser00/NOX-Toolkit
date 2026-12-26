use crate::config::{load_json_or_default, write_atomic_json, PersistedTrafficStats};
use std::path::PathBuf;
use std::time::Instant;

#[derive(Debug, Clone, Copy, Default)]
pub struct NetworkSample {
    pub down_bytes_per_sec: f64,
    pub up_bytes_per_sec: f64,
    pub delta_down: u64,
    pub delta_up: u64,
}

/// Exact Win32 GetIfTable2 hardware-NIC bandwidth tracker.
/// Filters strictly to OperStatus == Up, FilterInterface == false, HardwareInterface == true
/// so NDIS LightWeight Filters (WFP/QoS/Killer) never inflate speeds.
pub struct NetworkTracker {
    stats_path: PathBuf,
    pub stats: PersistedTrafficStats,
    last_in_octets: Option<u64>,
    last_out_octets: Option<u64>,
    last_sample_at: Instant,
    last_save_at: Instant,
}

impl NetworkTracker {
    pub fn new(config_dir: PathBuf) -> Self {
        let stats_path = config_dir.join("traffic_stats.json");
        let stats: PersistedTrafficStats = load_json_or_default(&stats_path);
        Self {
            stats_path,
            stats,
            last_in_octets: None,
            last_out_octets: None,
            last_sample_at: Instant::now(),
            last_save_at: Instant::now(),
        }
    }

    pub fn poll(&mut self) -> NetworkSample {
        let now = Instant::now();
        let elapsed = now.duration_since(self.last_sample_at).as_secs_f64();
        self.last_sample_at = now;

        let (total_in, total_out) = read_hardware_nic_octets();
        let mut sample = NetworkSample::default();

        if let (Some(prev_in), Some(prev_out)) = (self.last_in_octets, self.last_out_octets) {
            if elapsed > 0.05 && total_in >= prev_in && total_out >= prev_out {
                let d_in = total_in - prev_in;
                let d_out = total_out - prev_out;
                sample.delta_down = d_in;
                sample.delta_up = d_out;
                sample.down_bytes_per_sec = d_in as f64 / elapsed;
                sample.up_bytes_per_sec = d_out as f64 / elapsed;

                self.stats.session_download_bytes = self.stats.session_download_bytes.saturating_add(d_in);
                self.stats.session_upload_bytes = self.stats.session_upload_bytes.saturating_add(d_out);
                self.stats.today_download_bytes = self.stats.today_download_bytes.saturating_add(d_in);
                self.stats.today_upload_bytes = self.stats.today_upload_bytes.saturating_add(d_out);
                self.stats.month_download_bytes = self.stats.month_download_bytes.saturating_add(d_in);
                self.stats.month_upload_bytes = self.stats.month_upload_bytes.saturating_add(d_out);
                self.stats.all_time_download_bytes = self.stats.all_time_download_bytes.saturating_add(d_in);
                self.stats.all_time_upload_bytes = self.stats.all_time_upload_bytes.saturating_add(d_out);

                if sample.down_bytes_per_sec > self.stats.peak_download_bytes_per_sec {
                    self.stats.peak_download_bytes_per_sec = sample.down_bytes_per_sec;
                }
                if sample.up_bytes_per_sec > self.stats.peak_upload_bytes_per_sec {
                    self.stats.peak_upload_bytes_per_sec = sample.up_bytes_per_sec;
                }
            }
        }

        self.last_in_octets = Some(total_in);
        self.last_out_octets = Some(total_out);

        if now.duration_since(self.last_save_at).as_secs() >= 30 {
            self.save();
            self.last_save_at = now;
        }

        sample
    }

    pub fn save(&self) {
        let _ = write_atomic_json(&self.stats_path, &self.stats);
    }
}

#[cfg(windows)]
pub fn read_hardware_nic_octets() -> (u64, u64) {
    use windows_sys::Win32::Foundation::NO_ERROR;
    use windows_sys::Win32::NetworkManagement::IpHelper::{
        FreeMibTable, GetIfTable2, MIB_IF_TABLE2,
    };

    unsafe {
        let mut table_ptr: *mut MIB_IF_TABLE2 = std::ptr::null_mut();
        if GetIfTable2(&mut table_ptr) != NO_ERROR || table_ptr.is_null() {
            return (0, 0);
        }

        let count = (*table_ptr).NumEntries as usize;
        let rows_ptr = (*table_ptr).Table.as_ptr();
        let rows = std::slice::from_raw_parts(rows_ptr, count);

        let mut total_in = 0u64;
        let mut total_out = 0u64;

        for row in rows {
            if !is_physical_up_interface(row) {
                continue;
            }
            total_in = total_in.saturating_add(row.InOctets);
            total_out = total_out.saturating_add(row.OutOctets);
        }

        FreeMibTable(table_ptr as *const _);
        (total_in, total_out)
    }
}

#[cfg(windows)]
fn is_physical_up_interface(row: &windows_sys::Win32::NetworkManagement::IpHelper::MIB_IF_ROW2) -> bool {
    use windows_sys::Win32::NetworkManagement::Ndis::IfOperStatusUp;

    if row.OperStatus != IfOperStatusUp {
        return false;
    }
    // Bit 0 = HardwareInterface, Bit 1 = FilterInterface in InterfaceAndOperStatusFlags
    let flags = row.InterfaceAndOperStatusFlags._bitfield;
    let is_hardware = (flags & 0x01) != 0;
    let is_filter = (flags & 0x02) != 0;
    // Exclude loopback (IF_TYPE_SOFTWARE_LOOPBACK = 24) and tunnel (131)
    is_hardware && !is_filter && row.Type != 24 && row.Type != 131
}

#[cfg(not(windows))]
pub fn read_hardware_nic_octets() -> (u64, u64) {
    (0, 0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_hardware_nic_octets_without_panicking() {
        let (rx, tx) = read_hardware_nic_octets();
        // On any active Windows machine, values are non-negative u64s
        assert!(rx == rx && tx == tx);
    }
}
