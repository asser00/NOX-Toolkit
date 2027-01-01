use std::collections::{HashMap, HashSet};
use std::net::IpAddr;
use std::path::{Path, PathBuf};
use std::process::Command;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TcpConnectionRow {
    pub local: String,
    pub remote: String,
    pub state: String,
    pub pid: u32,
    pub process: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GammaPreset {
    Neutral,
    NightWarm,
    OledContrast,
}

#[derive(Clone, Debug)]
pub struct ScanResult {
    pub path: String,
    pub verdict: String,
    pub sha256: String,
    pub entropy: f64,
    pub hits: Vec<String>,
}

pub fn extract_ip_from_endpoint(endpoint: &str) -> Option<String> {
    let trimmed = endpoint.trim();
    if trimmed.is_empty() || trimmed == "*:*" {
        return None;
    }

    let candidate = if let Some(rest) = trimmed.strip_prefix('[') {
        rest.split(']').next()?.trim()
    } else if let Some((host, _port)) = trimmed.rsplit_once(':') {
        // Avoid splitting unbracketed IPv6 without port unless it parses cleanly.
        if host.contains(':') && trimmed.parse::<IpAddr>().is_ok() {
            trimmed
        } else {
            host
        }
    } else {
        trimmed
    };

    candidate.parse::<IpAddr>().ok().map(|ip| ip.to_string())
}

pub fn validate_block_ip(ip: &str) -> Option<String> {
    let parsed = ip.trim().parse::<IpAddr>().ok()?;
    if parsed.is_loopback() || parsed.is_unspecified() || parsed.is_multicast() {
        return None;
    }
    Some(parsed.to_string())
}

fn is_internal_or_loopback(ip_str: &str) -> bool {
    let Ok(ip) = ip_str.parse::<IpAddr>() else {
        return true;
    };
    ip.is_loopback() || ip.is_unspecified() || ip.is_multicast()
}

pub fn parse_netstat_tcp(output: &str, pid_names: &HashMap<u32, String>) -> Vec<TcpConnectionRow> {
    let mut external = Vec::new();
    let mut local_only = Vec::new();

    for raw in output.lines() {
        let line = raw.trim();
        if !line.starts_with("TCP") && !line.starts_with("tcp") {
            continue;
        }
        let parts: Vec<&str> = line.split_whitespace().collect();
        if parts.len() < 5 {
            continue;
        }

        let local = parts[1].to_string();
        let remote = parts[2].to_string();
        let state = parts[3].to_string();
        if !state.eq_ignore_ascii_case("ESTABLISHED") {
            continue;
        }
        let Ok(pid) = parts[4].parse::<u32>() else {
            continue;
        };
        let process = pid_names
            .get(&pid)
            .cloned()
            .unwrap_or_else(|| format!("PID {pid}"));

        let is_ext = extract_ip_from_endpoint(&remote)
            .map(|ip| !is_internal_or_loopback(&ip))
            .unwrap_or(false);

        let row = TcpConnectionRow {
            local,
            remote,
            state,
            pid,
            process,
        };
        if is_ext {
            external.push(row);
        } else {
            local_only.push(row);
        }
    }

    external.extend(local_only);
    external
}

#[cfg(windows)]
fn build_pid_name_map() -> HashMap<u32, String> {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };

    let mut map = HashMap::new();
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if snap.is_null() || snap == -1isize as _ {
            return map;
        }
        let mut pe: PROCESSENTRY32W = std::mem::zeroed();
        pe.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        if Process32FirstW(snap, &mut pe) != 0 {
            loop {
                let len = pe
                    .szExeFile
                    .iter()
                    .position(|&c| c == 0)
                    .unwrap_or(pe.szExeFile.len());
                let name = String::from_utf16_lossy(&pe.szExeFile[..len]);
                if !name.is_empty() {
                    map.insert(pe.th32ProcessID, name);
                }
                if Process32NextW(snap, &mut pe) == 0 {
                    break;
                }
            }
        }
        CloseHandle(snap);
    }
    map
}

#[cfg(not(windows))]
fn build_pid_name_map() -> HashMap<u32, String> {
    HashMap::new()
}

pub fn list_active_tcp_connections(limit: usize) -> Vec<TcpConnectionRow> {
    let pid_names = build_pid_name_map();
    let Ok(out) = Command::new("netstat").args(["-ano", "-p", "TCP"]).output() else {
        return Vec::new();
    };
    let stdout = String::from_utf8_lossy(&out.stdout);
    let mut rows = parse_netstat_tcp(&stdout, &pid_names);
    rows.truncate(limit);
    rows
}

pub fn block_remote_ip(ip: &str) -> String {
    let Some(safe_ip) = validate_block_ip(ip) else {
        return format!("Rejected invalid or loopback IP: {ip}");
    };
    let rule_arg = format!("name=NOX_RustBlock_{safe_ip}");
    let remote_arg = format!("remoteip={safe_ip}");
    match Command::new("netsh")
        .args([
            "advfirewall",
            "firewall",
            "add",
            "rule",
            &rule_arg,
            "dir=out",
            "action=block",
            &remote_arg,
        ])
        .output()
    {
        Ok(o) if o.status.success() => format!("Firewall blocked outbound IP {safe_ip}."),
        Ok(o) => {
            let err = String::from_utf8_lossy(&o.stderr);
            let out = String::from_utf8_lossy(&o.stdout);
            format!(
                "Firewall block failed (run as Admin): {} {}",
                out.trim(),
                err.trim()
            )
        }
        Err(e) => format!("Failed to invoke netsh: {e}"),
    }
}

pub fn clear_nox_firewall_blocks() -> String {
    match Command::new("powershell")
        .args([
            "-NoProfile",
            "-Command",
            "Remove-NetFirewallRule -DisplayName 'NOX_RustBlock_*' -ErrorAction SilentlyContinue",
        ])
        .output()
    {
        Ok(o) if o.status.success() => "Cleared NOX_RustBlock_* firewall rules.".to_string(),
        Ok(o) => format!(
            "Clear firewall rules error: {}",
            String::from_utf8_lossy(&o.stderr).trim()
        ),
        Err(e) => format!("Failed to invoke PowerShell: {e}"),
    }
}

pub fn build_gamma_ramp(preset: GammaPreset) -> [[u16; 256]; 3] {
    let mut ramp = [[0u16; 256]; 3];
    for i in 0..256 {
        let t = i as f64 / 255.0;
        let (r, g, b) = match preset {
            GammaPreset::Neutral => (t, t, t),
            GammaPreset::NightWarm => (t, t * 0.92, t * 0.72),
            GammaPreset::OledContrast => {
                // Keep strictly monotonic via 65/35 linear + smoothstep blend so GDI SetDeviceGammaRamp accepts it.
                let smooth = 3.0 * t * t - 2.0 * t * t * t;
                let s = (0.65 * t + 0.35 * smooth).clamp(0.0, 1.0);
                (s, s, s)
            }
        };
        ramp[0][i] = (r.clamp(0.0, 1.0) * 65535.0).round() as u16;
        ramp[1][i] = (g.clamp(0.0, 1.0) * 65535.0).round() as u16;
        ramp[2][i] = (b.clamp(0.0, 1.0) * 65535.0).round() as u16;
    }
    ramp
}

#[cfg(windows)]
pub fn apply_gamma_preset(preset: GammaPreset) -> String {
    use windows_sys::Win32::Graphics::Gdi::{GetDC, ReleaseDC};
    use windows_sys::Win32::UI::ColorSystem::SetDeviceGammaRamp;

    let ramp = build_gamma_ramp(preset);
    let label = match preset {
        GammaPreset::Neutral => "Neutral (Standard)",
        GammaPreset::NightWarm => "Night Warm (Low Blue Light)",
        GammaPreset::OledContrast => "OLED Contrast (Deep Blacks)",
    };

    unsafe {
        let hdc = GetDC(std::ptr::null_mut());
        if hdc.is_null() {
            return "Failed to acquire desktop DC for gamma ramp.".to_string();
        }
        let ok = SetDeviceGammaRamp(hdc, ramp.as_ptr() as *const _);
        ReleaseDC(std::ptr::null_mut(), hdc);
        if ok != 0 {
            format!("Applied display gamma preset: {label}")
        } else {
            format!("Driver rejected gamma ramp for {label} (ICC/HDR lock may be active).")
        }
    }
}

#[cfg(not(windows))]
pub fn apply_gamma_preset(_preset: GammaPreset) -> String {
    "Gamma ramp requires Windows.".to_string()
}

pub fn query_hardware_health() -> String {
    let script = r#"
$bat = Get-CimInstance Win32_Battery -ErrorAction SilentlyContinue | Select-Object -First 1;
if ($bat) { "Battery: $($bat.EstimatedChargeRemaining)% | Status $($bat.BatteryStatus) | Health $($bat.Status)" } else { "Battery: AC Desktop / Not Present" };
Get-PhysicalDisk -ErrorAction SilentlyContinue | ForEach-Object {
  $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue;
  $temp = if ($r -and $r.Temperature) { "$($r.Temperature) C" } else { "n/a" };
  $wear = if ($r -and $null -ne $r.Wear) { "$($r.Wear)%" } else { "n/a" };
  "Disk: $($_.FriendlyName) | $($_.MediaType) | $($_.HealthStatus) | Temp $temp | Wear $wear"
}
"#;
    match Command::new("powershell")
        .args(["-NoProfile", "-Command", script])
        .output()
    {
        Ok(o) => {
            let text = String::from_utf8_lossy(&o.stdout).trim().to_string();
            if text.is_empty() {
                "No battery or SMART storage counters returned.".to_string()
            } else {
                text
            }
        }
        Err(e) => format!("Hardware health query failed: {e}"),
    }
}

pub fn sha256_hex(data: &[u8]) -> String {
    const K: [u32; 64] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4,
        0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe,
        0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f,
        0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7,
        0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc,
        0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b,
        0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116,
        0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7,
        0xc67178f2,
    ];
    let mut h: [u32; 8] = [
        0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab,
        0x5be0cd19,
    ];

    let bit_len = (data.len() as u64).wrapping_mul(8);
    let mut msg = Vec::with_capacity(data.len() + 72);
    msg.extend_from_slice(data);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_be_bytes());

    for chunk in msg.chunks_exact(64) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                chunk[i * 4],
                chunk[i * 4 + 1],
                chunk[i * 4 + 2],
                chunk[i * 4 + 3],
            ]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16]
                .wrapping_add(s0)
                .wrapping_add(w[i - 7])
                .wrapping_add(s1);
        }

        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut hh] = h;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let temp1 = hh
                .wrapping_add(s1)
                .wrapping_add(ch)
                .wrapping_add(K[i])
                .wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let temp2 = s0.wrapping_add(maj);

            hh = g;
            g = f;
            f = e;
            e = d.wrapping_add(temp1);
            d = c;
            c = b;
            b = a;
            a = temp1.wrapping_add(temp2);
        }

        h[0] = h[0].wrapping_add(a);
        h[1] = h[1].wrapping_add(b);
        h[2] = h[2].wrapping_add(c);
        h[3] = h[3].wrapping_add(d);
        h[4] = h[4].wrapping_add(e);
        h[5] = h[5].wrapping_add(f);
        h[6] = h[6].wrapping_add(g);
        h[7] = h[7].wrapping_add(hh);
    }

    let mut hex = String::with_capacity(64);
    for word in h {
        hex.push_str(&format!("{word:08x}"));
    }
    hex
}

pub fn shannon_entropy(data: &[u8]) -> f64 {
    if data.is_empty() {
        return 0.0;
    }
    let mut counts = [0u64; 256];
    for &b in data {
        counts[b as usize] += 1;
    }
    let len = data.len() as f64;
    let mut ent = 0.0;
    for &c in &counts {
        if c > 0 {
            let p = c as f64 / len;
            ent -= p * p.log2();
        }
    }
    ent
}

fn contains_ascii_ci(haystack: &[u8], needle: &[u8]) -> bool {
    if needle.is_empty() || haystack.len() < needle.len() {
        return false;
    }
    haystack
        .windows(needle.len())
        .any(|w| w.eq_ignore_ascii_case(needle))
}

pub fn scan_bytes_offline(
    name: &str,
    data: &[u8],
    known_bad_hashes: &HashSet<String>,
    extra_patterns: &[(String, String)],
) -> ScanResult {
    let sha256 = sha256_hex(data);
    let entropy = shannon_entropy(data);
    let mut hits = Vec::new();
    let mut malicious = false;

    if known_bad_hashes.contains(&sha256) {
        hits.push("Offline Hash DB Match".to_string());
        malicious = true;
    }

    const EICAR: &[u8] = b"X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";
    if contains_ascii_ci(data, EICAR) {
        hits.push("EICAR Test Signature".to_string());
        malicious = true;
    }
    if contains_ascii_ci(data, b"vssadmin") && contains_ascii_ci(data, b"delete shadows") {
        hits.push("Shadow-Copy Wipe Behavior".to_string());
        malicious = true;
    }
    if contains_ascii_ci(data, b"powershell")
        && (contains_ascii_ci(data, b"-enc") || contains_ascii_ci(data, b"downloadstring"))
    {
        hits.push("Obfuscated PowerShell Cradle".to_string());
    }
    if contains_ascii_ci(data, b"VirtualAllocEx")
        && contains_ascii_ci(data, b"WriteProcessMemory")
        && contains_ascii_ci(data, b"CreateRemoteThread")
    {
        hits.push("Remote Process Injection Triad".to_string());
    }

    for (rule_name, pat) in extra_patterns {
        if pat.len() >= 6 && contains_ascii_ci(data, pat.as_bytes()) {
            hits.push(format!("YARA:{rule_name}"));
            malicious = true;
        }
    }

    if data.starts_with(b"MZ") && entropy > 7.2 {
        hits.push(format!("High-Entropy Packed PE ({entropy:.2})"));
    }

    let verdict = if malicious {
        "MALICIOUS".to_string()
    } else if !hits.is_empty() {
        "SUSPICIOUS".to_string()
    } else {
        "CLEAN".to_string()
    };

    ScanResult {
        path: name.to_string(),
        verdict,
        sha256,
        entropy,
        hits,
    }
}

fn load_security_packs() -> (HashSet<String>, Vec<(String, String)>) {
    let mut hashes = HashSet::new();
    let mut patterns = Vec::new();
    let Ok(local) = std::env::var("LOCALAPPDATA") else {
        return (hashes, patterns);
    };
    let dir = PathBuf::from(local).join("NOXtuner").join("security_packs");
    let Ok(entries) = std::fs::read_dir(dir) else {
        return (hashes, patterns);
    };

    for entry in entries.flatten() {
        let p = entry.path();
        let Some(ext) = p.extension().and_then(|s| s.to_str()) else {
            continue;
        };
        if ext.eq_ignore_ascii_case("txt") {
            if let Ok(txt) = std::fs::read_to_string(&p) {
                for line in txt.lines() {
                    let h = line.trim().to_ascii_lowercase();
                    if h.len() == 64 && h.chars().all(|c| c.is_ascii_hexdigit()) {
                        hashes.insert(h);
                    }
                }
            }
        } else if ext.eq_ignore_ascii_case("yar") || ext.eq_ignore_ascii_case("yara") {
            let rule_label = p
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("LocalRule")
                .to_string();
            if let Ok(yar) = std::fs::read_to_string(&p) {
                for line in yar.lines() {
                    if let Some((_, rhs)) = line.split_once('=') {
                        let rhs = rhs.trim();
                        if rhs.starts_with('"') {
                            if let Some(end) = rhs[1..].find('"') {
                                let pat = &rhs[1..1 + end];
                                if pat.len() >= 6 {
                                    patterns.push((rule_label.clone(), pat.to_string()));
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    (hashes, patterns)
}

fn scan_file_capped(
    path: &Path,
    hashes: &HashSet<String>,
    patterns: &[(String, String)],
) -> Option<ScanResult> {
    let meta = std::fs::metadata(path).ok()?;
    if !meta.is_file() || meta.len() == 0 || meta.len() > 10 * 1024 * 1024 {
        return None;
    }
    let bytes = std::fs::read(path).ok()?;
    let label = path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("unknown");
    Some(scan_bytes_offline(label, &bytes, hashes, patterns))
}

pub fn quick_scan_startup_and_temp() -> String {
    let (hashes, patterns) = load_security_packs();
    let mut dirs = Vec::new();
    if let Ok(appdata) = std::env::var("APPDATA") {
        dirs.push(
            PathBuf::from(appdata)
                .join("Microsoft")
                .join("Windows")
                .join("Start Menu")
                .join("Programs")
                .join("Startup"),
        );
    }
    if let Ok(tmp) = std::env::var("TEMP") {
        dirs.push(PathBuf::from(tmp));
    }

    let exts = ["exe", "dll", "bat", "ps1", "vbs", "cmd"];
    let mut scanned = 0usize;
    let mut flagged = Vec::new();

    for d in dirs {
        let Ok(entries) = std::fs::read_dir(&d) else {
            continue;
        };
        for entry in entries.flatten() {
            if scanned >= 25 {
                break;
            }
            let p = entry.path();
            let Some(ext) = p.extension().and_then(|s| s.to_str()) else {
                continue;
            };
            if !exts.iter().any(|e| e.eq_ignore_ascii_case(ext)) {
                continue;
            }
            if let Some(res) = scan_file_capped(&p, &hashes, &patterns) {
                scanned += 1;
                if res.verdict != "CLEAN" {
                    flagged.push(format!(
                        "[{}] {} (ent {:.2}) -> {}",
                        res.verdict,
                        res.path,
                        res.entropy,
                        res.hits.join(", ")
                    ));
                }
            }
        }
    }

    if flagged.is_empty() {
        format!(
            "Quick Scan CLEAN: {scanned} Startup/Temp targets checked (DB: {} hashes, {} YARA patterns).",
            hashes.len(),
            patterns.len()
        )
    } else {
        format!(
            "Scanned {scanned} targets — {} flagged:\n{}",
            flagged.len(),
            flagged.join("\n")
        )
    }
}

pub fn scan_nox_binaries_self_test() -> String {
    let (hashes, patterns) = load_security_packs();
    let Ok(exe) = std::env::current_exe() else {
        return "Could not locate current executable directory.".to_string();
    };
    let Some(dir) = exe.parent() else {
        return "Could not resolve binary folder.".to_string();
    };

    let mut lines = Vec::new();
    for bin in ["NOXAgent.exe", "NOXToolkitRust.exe"] {
        let p = dir.join(bin);
        if let Some(res) = scan_file_capped(&p, &hashes, &patterns) {
            let short_hash = &res.sha256[..16];
            lines.push(format!(
                "{}: {} | sha256:{}.. | ent {:.2}",
                res.path, res.verdict, short_hash, res.entropy
            ));
        } else {
            lines.push(format!("{bin}: not present beside UI binary"));
        }
    }
    lines.join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sha256_matches_rfc_vector() {
        assert_eq!(
            sha256_hex(b"abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
    }

    #[test]
    fn shannon_entropy_distinguishes_constant_vs_varied_bytes() {
        let zeros = vec![0u8; 256];
        let varied: Vec<u8> = (0..=255).collect();
        assert!(shannon_entropy(&zeros) < 0.01);
        assert!(shannon_entropy(&varied) > 7.99);
    }

    #[test]
    fn offline_scanner_flags_eicar_and_clears_benign_text() {
        let hashes = HashSet::new();
        let eicar = b"X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";
        let bad = scan_bytes_offline("eicar.com", eicar, &hashes, &[]);
        assert_eq!(bad.verdict, "MALICIOUS");
        assert!(!bad.hits.is_empty());

        let good = scan_bytes_offline("readme.txt", b"NOX Toolkit clean text", &hashes, &[]);
        assert_eq!(good.verdict, "CLEAN");
        assert!(good.hits.is_empty());
    }

    #[test]
    fn parse_netstat_tcp_extracts_established_external_rows() {
        let sample = "\
Active Connections\n\
  Proto  Local Address          Foreign Address        State           PID\n\
  TCP    0.0.0.0:135            0.0.0.0:0              LISTENING       1120\n\
  TCP    127.0.0.1:5000         127.0.0.1:5001         ESTABLISHED     999\n\
  TCP    192.168.1.10:55210     140.82.112.4:443       ESTABLISHED     4242\n";
        let mut names = HashMap::new();
        names.insert(4242, "firefox.exe".to_string());
        let rows = parse_netstat_tcp(sample, &names);
        assert_eq!(rows.len(), 2);
        assert_eq!(rows[0].process, "firefox.exe");
        assert_eq!(rows[0].remote, "140.82.112.4:443");
        assert_eq!(extract_ip_from_endpoint(&rows[0].remote).as_deref(), Some("140.82.112.4"));
    }

    #[test]
    fn validate_block_ip_rejects_injection_and_accepts_valid_ip() {
        assert_eq!(
            validate_block_ip(" 140.82.112.4 ").as_deref(),
            Some("140.82.112.4")
        );
        assert_eq!(validate_block_ip("127.0.0.1"), None);
        assert_eq!(validate_block_ip("1.2.3.4 & calc"), None);
    }
}
