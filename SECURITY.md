# Security Policy

## Supported Versions

Security fixes and patches are provided for the latest release of **NOX Toolkit** on the `main` branch:

| Version | Supported |
| --- | --- |
| Latest (`v2.x`) | :white_check_mark: Yes |
| Older (`< v2.0`) | :x: No — please upgrade to the latest release |

---

## Reporting a Vulnerability

Because NOX Toolkit runs with **Administrator privileges** on Windows (for ETW telemetry, Windows Firewall rules, power plans, SwapGuard, and hardware tuning), we take security vulnerabilities seriously.

**Please do NOT report security vulnerabilities through public GitHub issues.**

Instead, please report them privately using one of the following channels:

1. **GitHub Private Vulnerability Reporting (Preferred)**:
   - Go to the repository's **Security** tab → **Advisories** → **[Report a vulnerability](https://github.com/asser00/NOX-Toolkit/security/advisories/new)**.
2. **Direct Maintainer Contact**:
   - If private vulnerability reporting is unavailable, contact `@asser00` through GitHub to arrange a private disclosure channel.

### What to Include
- A clear description of the vulnerability and potential impact
- Affected component/edition (`NOXtuner.App`, `NOXtuner.Core`, `NOXtuner.Desktop`, updater, installer, etc.)
- Step-by-step reproduction instructions or proof-of-concept
- Affected OS version and NOX Toolkit version
- Any suggested mitigation or fix (optional)

### What to Expect
- **Acknowledgement**: Within **72 hours** of your report
- **Triage & Fix Timeline**: We will confirm severity, work on a patch, and coordinate disclosure before publishing a fix or advisory.
- **Credit**: Reporters who follow responsible disclosure will be credited in the release notes/advisory (unless you prefer to remain anonymous).

---

## Security & Privacy Architecture Notes

- **No Telemetry / No Cloud Uploads**: All monitoring, PE/DLL static scanning, and Windows Defender scans run locally. Optional online hash lookups only query SHA-256 hashes (never upload user files).
- **Verified Updates**: The built-in GitHub Releases updater verifies **SHA-256 checksums** before launching downloaded installers or patches.
- **Zero Game DLL Injection**: Frame-rate and network monitoring use OS-native ETW and Win32 APIs (`GetIfTable2`, `SetTcpEntry`, `WinVerifyTrust`) without injecting into third-party processes.
- **Privilege Scope**: Administrative elevation is requested strictly for system-level features (ETW sessions, Firewall rules, Windows Services, Job Objects, and hardware sensor/tuning APIs).
