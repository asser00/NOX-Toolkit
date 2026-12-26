# Builds, tests, and packages NOX Toolkit as a Single-File self-contained Windows x64 executable.
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

Write-Host "==> Building NOX Toolkit (Release x64)..." -ForegroundColor Cyan
dotnet build NOXtuner.sln -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }

Write-Host "==> Running unit tests..." -ForegroundColor Cyan
dotnet test NOXtuner.sln -c Release --no-build
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }

$outDir = Join-Path $repoRoot "publish\NOXToolkit-SingleFile"
Write-Host "==> Publishing Single-File Portable EXE to $outDir..." -ForegroundColor Cyan
dotnet publish src\NOXtuner.App\NOXtuner.App.csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    --no-restore `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw "Single-file publish failed ($LASTEXITCODE)" }

$exe = Join-Path $outDir "NOXToolkit.exe"
$sizeMb = [Math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "==> Done! Single-file executable ready: $exe ($sizeMb MB)" -ForegroundColor Green
