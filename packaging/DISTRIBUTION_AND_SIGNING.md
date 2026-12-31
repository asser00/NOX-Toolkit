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

## 3. Free Open-Source Code Signing via SignPath Foundation

Unsigned Windows installers trigger **Windows Defender SmartScreen** warnings until reputation builds or an EV/trusted code-signing certificate is attached. Because **NOX Toolkit** is open-source under **GNU GPLv3**, it qualifies for free code signing through **SignPath Foundation** (`https://signpath.org/`):

1. **Apply**: Submit `https://github.com/asser00/NOX-Toolkit` (`GPL-3.0-or-later`) at https://about.signpath.io/product/open-source.
2. **Configure SignPath Project**:
   - Link the GitHub repo and define a Signing Policy approving `.github/workflows/build-release.yml` on `main` / `v*` tags.
   - Store `SIGNPATH_API_TOKEN` and `SIGNPATH_PROJECT_SLUG` in GitHub Repository Secrets.
3. **Hook Into GitHub Actions**:
   - Upload `NOXToolkit.exe`, `NOXAgent.exe`, `NOXToolkitRust.exe`, `NOXToolkit-Setup-win-x64.exe`, and `NOXToolkit-Patch-v*-win-x64.exe` as unsigned build artifacts.
   - Invoke `signpath/github-action-submit-signing-request@v1` before the `release` job generates `SHA256SUMS.txt`.
   - Signed binaries signed by a trusted CA clear SmartScreen immediately and preserve reproducible SHA-256 verification for `AutoUpdateService`.
