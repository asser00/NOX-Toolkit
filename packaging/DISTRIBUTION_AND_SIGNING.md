# Distribution & Code Signing Guide — NOX Toolkit

After pushing a `vX.Y.Z` release tag and letting GitHub Actions publish the release assets + `SHA256SUMS.txt`, refresh both manifests automatically:

```powershell
pwsh -File scripts/Update-PackageManifests.ps1 -Version 4.3.0
```

---

## 1. Windows Package Manager (`microsoft/winget-pkgs`)

1. Install **wingetcreate**:
   ```powershell
   winget install Microsoft.WingetCreate
   ```
2. Validate the generated manifest locally:
   ```powershell
   winget validate --manifest packaging/winget/NOXROV.NOXToolkit.yaml
   ```
3. Submit a PR to `microsoft/winget-pkgs` (first submission or version update):
   ```powershell
   wingetcreate submit --token <YOUR_GITHUB_PAT> packaging/winget/NOXROV.NOXToolkit.yaml
   ```
   Once merged, anyone on Windows 10/11 can install via:
   ```powershell
   winget install NOXROV.NOXToolkit
   ```

---

## 2. macOS Homebrew Tap (`asser00/homebrew-tap`)

1. Create a public GitHub repository named **`asser00/homebrew-tap`** with a `Casks/` directory.
2. Copy `packaging/homebrew/nox-toolkit.rb` into `Casks/nox-toolkit.rb` and push to `main`:
   ```bash
   git clone https://github.com/asser00/homebrew-tap.git
   mkdir -p homebrew-tap/Casks
   cp packaging/homebrew/nox-toolkit.rb homebrew-tap/Casks/nox-toolkit.rb
   cd homebrew-tap
   git add Casks/nox-toolkit.rb
   git commit -m "nox-toolkit 4.3.0"
   git push origin main
   ```
3. Users on Apple Silicon and Intel Macs can then install with:
   ```bash
   brew install --cask asser00/tap/nox-toolkit
   ```

---

## 3. Windows Code Signing (Azure Trusted Signing / OV-EV Certificate)

Unsigned Windows installers trigger **Windows Defender SmartScreen** warnings until reputation builds or a trusted code-signing certificate is attached.

> [!NOTE]
> Starting after `v4.4.0`, NOX Toolkit moved to the source-available **PolyForm Strict 1.0.0** license (read, learn, and personal use only; no redistribution/publishing). Because SignPath Foundation's free tier requires an OSI-approved open-source license, sign future releases using **Microsoft Azure Trusted Signing** or an **OV / EV Code Signing Certificate** in GitHub Actions:

1. **Provision Signing Identity**: Set up an **Azure Trusted Signing** account (or upload your EV/OV `.pfx` certificate + password to GitHub Encrypted Secrets).
2. **Hook Into GitHub Actions (`.github/workflows/build-release.yml`)**:
   - Sign `NOXToolkit.exe`, `NOXAgent.exe`, `NOXToolkitRust.exe`, `NOXToolkit-Setup-win-x64.exe`, and `NOXToolkit-Patch-v*-win-x64.exe` before generating `SHA256SUMS.txt`.
   - Signed binaries clear Windows SmartScreen immediately and preserve exact SHA-256 verification for `AutoUpdateService`.
