<#
.SYNOPSIS
    Updates WinGet and Homebrew package manifests from a published GitHub Release's SHA256SUMS.txt.
.EXAMPLE
    pwsh -File scripts/Update-PackageManifests.ps1 -Version 4.3.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Repo = "asser00/NOX-Toolkit"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$sumsUrl = "https://github.com/$Repo/releases/download/v$Version/SHA256SUMS.txt"

Write-Host "Fetching $sumsUrl ..."
$resp = Invoke-WebRequest -Uri $sumsUrl -UseBasicParsing
$rawSums = if ($resp.Content -is [byte[]]) {
    [System.Text.Encoding]::UTF8.GetString($resp.Content)
} else {
    [string]$resp.Content
}

$hashes = @{}
foreach ($line in ($rawSums -split "`r?`n")) {
    if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
        $hashes[$Matches[2].Trim()] = $Matches[1].Trim()
    }
}

$winExe = "NOXToolkit-Setup-win-x64.exe"
$macArm = "NOXToolkit-osx-arm64.dmg"
$macX64 = "NOXToolkit-osx-x64.dmg"

foreach ($required in @($winExe, $macArm, $macX64)) {
    if (-not $hashes.ContainsKey($required)) {
        throw "Missing '$required' in SHA256SUMS.txt for v$Version"
    }
}

$winShaUpper = $hashes[$winExe].ToUpperInvariant()
$macArmShaLower = $hashes[$macArm].ToLowerInvariant()
$macX64ShaLower = $hashes[$macX64].ToLowerInvariant()

$wingetPath = Join-Path $repoRoot "packaging/winget/NOXROV.NOXToolkit.yaml"
$wingetContent = @"
# Winget Package Manifest — NOX Toolkit v$Version
PackageIdentifier: NOXROV.NOXToolkit
PackageVersion: $Version
PackageLocale: en-US
Publisher: NOXROV (asser00)
PublisherUrl: https://github.com/$Repo
PackageName: NOX Toolkit
PackageUrl: https://github.com/$Repo
License: PolyForm-Strict-1.0.0
LicenseUrl: https://github.com/$Repo/blob/main/LICENSE
ShortDescription: Anti-cheat-safe OSD, Universal Game Booster, Network Forensics, SwapGuard, Native Rust NOXAgent & Modular PC Toolbox.
ReleaseNotesUrl: https://github.com/$Repo/releases/tag/v$Version
Tags:
  - gaming
  - osd
  - performance
  - network-monitor
  - system-utilities
  - rust
InstallerType: inno
UpgradeBehavior: install
Installers:
  - Architecture: x64
    InstallerUrl: https://github.com/$Repo/releases/download/v$Version/$winExe
    InstallerSha256: $winShaUpper
ManifestType: singleton
ManifestVersion: 1.6.0
"@ -replace "`r`n", "`n"

$brewPath = Join-Path $repoRoot "packaging/homebrew/nox-toolkit.rb"
$brewContent = @"
cask "nox-toolkit" do
  arch arm: "osx-arm64", intel: "osx-x64"

  version "$Version"
  sha256 arm:   "$macArmShaLower",
         intel: "$macX64ShaLower"

  url "https://github.com/$Repo/releases/download/v#{version}/NOXToolkit-#{arch}.dmg"
  name "NOX Toolkit"
  desc "Open-source performance monitor, network tracker, and modular PC toolbox"
  homepage "https://github.com/$Repo"

  app "NOX Toolkit.app"
end
"@ -replace "`r`n", "`n"

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($wingetPath, $wingetContent.TrimEnd("`n") + "`n", $utf8NoBom)
[System.IO.File]::WriteAllText($brewPath, $brewContent.TrimEnd("`n") + "`n", $utf8NoBom)

Write-Host "Updated $wingetPath (WinGet SHA256: $winShaUpper)"
Write-Host "Updated $brewPath (ARM64: $macArmShaLower | x64: $macX64ShaLower)"
