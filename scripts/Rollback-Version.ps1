param(
    [switch]$List,
    [string]$Version
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if ($List -or [string]::IsNullOrWhiteSpace($Version)) {
    Write-Host "==> Available NOX Toolkit Versions (Git Tags):" -ForegroundColor Cyan
    git tag -l --sort=-creatordate -n1
    Write-Host ""
    Write-Host "Usage: .\scripts\Rollback-Version.ps1 -Version v2.1.0" -ForegroundColor DarkGray
    exit 0
}

$running = Get-Process -Name "NOXToolkit*","NOXtuner*" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Please close NOX Toolkit (system tray -> Exit) before rolling back and rebuilding." -ForegroundColor Yellow
    exit 1
}

$dirty = git status --porcelain
if ($dirty) {
    Write-Host "Working tree has uncommitted changes. Commit or stash them before rolling back." -ForegroundColor Red
    exit 1
}

git rev-parse --verify --quiet "refs/tags/$Version" | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Tag '$Version' not found. Run with -List to see available versions." -ForegroundColor Red
    exit 1
}

$branch = "rollback-$Version-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
Write-Host "==> Checking out '$Version' on new branch '$branch'..." -ForegroundColor Cyan
git checkout -b $branch $Version
if ($LASTEXITCODE -ne 0) { throw "git checkout failed" }

Write-Host "==> Rebuilding Release x64..." -ForegroundColor Cyan
dotnet build NOXtuner.sln -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

Write-Host "==> Rolled back to $Version and rebuilt successfully!" -ForegroundColor Green
