# Builds, tests, and packages NOX Toolkit as a Single-File self-contained Windows x64 executable.
$ErrorActionPreference = "Continue"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $repoRoot
try {
    Write-Host "==> Restoring & Building NOX Toolkit (Release x64)..." -ForegroundColor Cyan
    dotnet restore NOXtuner.sln -r win-x64
    if ($LASTEXITCODE -ne 0) { throw "Restore failed ($LASTEXITCODE)" }

    dotnet build NOXtuner.sln -c Release --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }

    Write-Host "==> Running unit tests..." -ForegroundColor Cyan
    dotnet test NOXtuner.sln -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)" }

    $outDir = Join-Path $repoRoot "publish\NOXToolkit-SingleFile"
    if (Test-Path -LiteralPath $outDir) {
        Remove-Item -LiteralPath $outDir -Recurse -Force -ErrorAction Stop
    }
    Write-Host "==> Publishing Single-File Portable EXE to $outDir..." -ForegroundColor Cyan
    dotnet publish src\NOXtuner.App\NOXtuner.App.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Single-file publish failed ($LASTEXITCODE)" }

    $exe = Join-Path $outDir "NOXToolkit.exe"
    $sizeMb = [Math]::Round((Get-Item -LiteralPath $exe -ErrorAction Stop).Length / 1MB, 1)
    Write-Host "==> Done! Single-file executable ready: $exe ($sizeMb MB)" -ForegroundColor Green
}
finally {
    Pop-Location
}
