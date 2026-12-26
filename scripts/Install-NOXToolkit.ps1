<#
.SYNOPSIS
    1-Click Installer / Updater / Uninstaller for NOX Toolkit (Windows 10/11 x64).
.EXAMPLE
    irm https://raw.githubusercontent.com/asser00/NOX-Toolkit/main/scripts/Install-NOXToolkit.ps1 | iex
.EXAMPLE
    .\scripts\Install-NOXToolkit.ps1 -Uninstall
#>
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "NOXToolkit"),
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$Repo = "asser00/NOX-Toolkit"
$DesktopShortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "NOX Toolkit.lnk"
$StartMenuShortcut = Join-Path ([Environment]::GetFolderPath("Programs")) "NOX Toolkit.lnk"

if ($Uninstall) {
    Write-Host "Uninstalling NOX Toolkit..." -ForegroundColor Yellow
    Get-Process -Name "NOXToolkit" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
    Remove-Item -Force -ErrorAction SilentlyContinue $DesktopShortcut, $StartMenuShortcut
    if (Test-Path $InstallDir) { Remove-Item -Recurse -Force $InstallDir }
    Write-Host "NOX Toolkit uninstalled cleanly." -ForegroundColor Green
    exit 0
}

Write-Host "=== NOX Toolkit — Windows 1-Click Installer ===" -ForegroundColor Cyan

# Stop any running instance so files can be updated cleanly
$running = Get-Process -Name "NOXToolkit" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running NOXToolkit instance..." -ForegroundColor Yellow
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 600
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

# 1. If run from a local repo with a compiled Release build, copy it directly; otherwise download latest GitHub Release
$localRelease = if ($PSScriptRoot) { Join-Path $PSScriptRoot "..\src\NOXtuner.App\bin\x64\Release\net10.0-windows" } else { "" }
if ($localRelease -and (Test-Path (Join-Path $localRelease "NOXToolkit.exe"))) {
    Write-Host "Installing from local Release build..." -ForegroundColor Gray
    Copy-Item -Path (Join-Path $localRelease "*") -Destination $InstallDir -Recurse -Force
} else {
    Write-Host "Fetching latest release from github.com/$Repo ..." -ForegroundColor Gray
    $apiUrl = "https://api.github.com/repos/$Repo/releases/latest"
    $headers = @{ "User-Agent" = "NOXToolkit-Installer" }
    $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers
    $asset = $release.assets | Where-Object { $_.name -like "*Windows-Flagship-win-x64.zip" } | Select-Object -First 1
    if (-not $asset) {
        $asset = $release.assets | Where-Object { $_.name -like "*win-x64.zip" } | Select-Object -First 1
    }
    if (-not $asset) {
        throw "Could not find a Windows x64 zip asset on the latest GitHub Release ($($release.tag_name))."
    }

    $zipPath = Join-Path $env:TEMP "NOXToolkit-latest.zip"
    Write-Host "Downloading $($asset.name) ($($release.tag_name))..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -UseBasicParsing
    Expand-Archive -Path $zipPath -DestinationPath $InstallDir -Force
    Remove-Item -Force -ErrorAction SilentlyContinue $zipPath
}

$exePath = Join-Path $InstallDir "NOXToolkit.exe"
if (-not (Test-Path $exePath)) {
    throw "Installation failed: $exePath was not found."
}

# Create Desktop & Start Menu shortcuts
$shell = New-Object -ComObject WScript.Shell
foreach ($lnkPath in @($DesktopShortcut, $StartMenuShortcut)) {
    $sc = $shell.CreateShortcut($lnkPath)
    $sc.TargetPath = $exePath
    $sc.WorkingDirectory = $InstallDir
    $sc.IconLocation = "$exePath,0"
    $sc.Description = "NOX Toolkit — Performance, Display, Network & PC Care Suite"
    $sc.Save()
}

Write-Host ""
Write-Host "Installed NOX Toolkit cleanly to: $InstallDir" -ForegroundColor Green
Write-Host "Created Desktop & Start Menu shortcuts." -ForegroundColor Green
Write-Host "Launching NOX Toolkit..." -ForegroundColor Cyan
Start-Process -FilePath $exePath
