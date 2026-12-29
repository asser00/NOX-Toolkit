# Contributing to NOX Toolkit

Thank you for your interest in contributing to **NOX Toolkit**! Whether you're reporting a bug, suggesting a feature, improving documentation, or submitting a pull request, your help is welcome.

Please read our [Code of Conduct](CODE_OF_CONDUCT.md) before participating.

---

## Core Design & Safety Principles

Every contribution to NOX Toolkit must respect these non-negotiable engineering rules:

1. **Anti-Cheat Safe (Zero Game Injection)**: Never inject DLLs into games or hook game rendering APIs. All FPS/frame-time telemetry must remain ETW/OS-level only.
2. **Hardware Safety First**:
   - GPU voltage controls must remain **strictly undervolt-only** (hard-capped at `≤ 975 mV`; overvolting is strictly blocked).
   - Fan curves must preserve the safe minimum floor (`≥ 30%`), emergency thermal override (`100%` at `≥ 88°C`), and automatic restore to driver/EC Auto on exit.
3. **100% Reversible & Fail-Closed System Controls**:
   - Game Booster, SwapGuard, CPU Limiter, and Per-Process RAM Caps must always restore modified priorities, power plans, timers, services, and caps on exit (and recover cleanly on crash).
   - Never terminate, suspend, or throttle critical Windows OS, audio, GPU driver, or anti-cheat processes.
4. **Low Idle Overhead**: Background monitors must be opt-in or near-zero CPU/RAM when idle.

---

## Getting Started

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- **Windows 10/11 (x64)** for the Windows Flagship Edition (`NOXtuner.sln`)
- **Windows, macOS, or Linux** for the Cross-Platform Edition (`NOXtuner.CrossPlatform.sln`)

### Fork, Clone & Build

```powershell
git clone https://github.com/<your-username>/NOX-Toolkit.git
cd NOX-Toolkit
```

#### Windows Flagship Edition (WPF)
```powershell
dotnet build NOXtuner.sln -c Debug -p:Platform=x64
dotnet test tests/NOXtuner.Tests/NOXtuner.Tests.csproj -c Debug -p:Platform=x64 --no-build
```

#### Cross-Platform Edition (Avalonia UI)
```bash
dotnet build NOXtuner.CrossPlatform.sln -c Release
dotnet test tests/NOXtuner.CrossPlatform.Tests/NOXtuner.CrossPlatform.Tests.csproj -c Release --no-build
```

---

## Project Structure

- `src/NOXtuner.Core` — Windows telemetry, ETW FPS/Network, Game Booster, SwapGuard, CPU/GPU tuning, Display Studio, PC Care, Toolbox, and Auto-Updater services
- `src/NOXtuner.App` — Windows Flagship WPF UI (`NOXToolkit.exe`)
- `src/NOXtuner.CrossPlatform` — OS-native backends for Linux, macOS, and Windows
- `src/NOXtuner.Desktop` — Cross-platform Avalonia UI desktop app
- `tests/NOXtuner.Tests` — Windows unit & safety tests
- `tests/NOXtuner.CrossPlatform.Tests` — Cross-platform parity tests

---

## Submitting a Pull Request

1. **Create a feature/fix branch** from `main` (e.g., `fix/network-si-units` or `feat/cpu-thermal-guard`).
2. **Keep changes focused**: One bug fix or feature per PR makes reviews fast and clean.
3. **Add or update tests** for new logic, clamping rules, or bug fixes in `tests/`.
4. **Verify locally**: Ensure both build and test suites pass with zero errors before opening the PR.
5. **Fill out the Pull Request template** clearly explaining what changed, why, and how it was tested.

---

## Reporting Bugs & Requesting Features

- **Bugs**: Use the [Bug Report](https://github.com/asser00/NOX-Toolkit/issues/new?template=bug_report.yml) template and include your OS, NOX Toolkit version, affected tab, and reproduction steps.
- **Features**: Use the [Feature Request](https://github.com/asser00/NOX-Toolkit/issues/new?template=feature_request.yml) template.
- **Security vulnerabilities**: Do **not** open a public issue. Follow [SECURITY.md](SECURITY.md) instead.

---

## License

By contributing to NOX Toolkit, you agree that your contributions will be licensed under the [GNU General Public License v3.0](LICENSE).
