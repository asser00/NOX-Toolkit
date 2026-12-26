param(
    [switch]$List,
    [string]$Version
)

$ErrorActionPreference = "Continue"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $repoRoot
try {
    if ($List -or [string]::IsNullOrWhiteSpace($Version)) {
        Write-Host "==> Available NOX Toolkit Versions (Git Tags):" -ForegroundColor Cyan
        git tag -l --sort=-creatordate -n1
        if ($LASTEXITCODE -ne 0) { throw "git tag failed ($LASTEXITCODE)" }
        Write-Host ""
        Write-Host "Usage: .\scripts\Rollback-Version.ps1 -Version v2.2.4" -ForegroundColor DarkGray
        exit 0
    }

    $running = Get-Process -Name "NOXToolkit*","NOXtuner*" -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "Please close NOX Toolkit (system tray -> Exit) before rolling back and rebuilding." -ForegroundColor Yellow
        exit 1
    }

    $dirty = git status --porcelain
    if ($LASTEXITCODE -ne 0) { throw "git status failed ($LASTEXITCODE)" }
    if ($dirty) {
        Write-Host "Working tree has uncommitted changes. Commit or stash them before rolling back." -ForegroundColor Red
        exit 1
    }

    git show-ref --verify --quiet -- "refs/tags/$Version"
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Tag '$Version' not found. Run with -List to see available versions." -ForegroundColor Red
        exit 1
    }

    $branch = "rollback-$Version-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    Write-Host "==> Checking out '$Version' on new branch '$branch'..." -ForegroundColor Cyan
    git checkout -b $branch "refs/tags/$Version"
    if ($LASTEXITCODE -ne 0) { throw "git checkout failed ($LASTEXITCODE)" }

    Write-Host "==> Rebuilding Release x64..." -ForegroundColor Cyan
    dotnet build NOXtuner.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }

    Write-Host "==> Rolled back to $Version and rebuilt successfully!" -ForegroundColor Green
}
finally {
    Pop-Location
}
