param(
    [switch]$SelfContained = $false
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $ProjectRoot

Write-Host "1/4 Generating app_icon.ico from Obsidian Vinyl Notch logo..." -ForegroundColor Cyan
& "$PSScriptRoot\make_icon.ps1"

Write-Host "2/4 Stopping running DynamicIsland.exe (if any)..." -ForegroundColor Cyan
Get-Process -Name "DynamicIsland" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

Write-Host "3/4 Publishing Release win-x64 build..." -ForegroundColor Cyan
$scFlag = if ($SelfContained) { "true" } else { "false" }
dotnet publish -c Release -r win-x64 --self-contained $scFlag
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "4/4 Compiling Windows Setup installer with Inno Setup..." -ForegroundColor Cyan
$isccPaths = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccPaths | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    Write-Host ""
    Write-Host "Inno Setup 6 was not found!" -ForegroundColor Yellow
    Write-Host "Install it in one command:" -ForegroundColor White
    Write-Host "  winget install JRSoftware.InnoSetup" -ForegroundColor Green
    Write-Host "Then re-run: .\scripts\build_installer.ps1" -ForegroundColor White
    exit 1
}

& $iscc "$ProjectRoot\installer\DynamicIslandSetup.iss"

$webDlDir = Join-Path $ProjectRoot "website\downloads"
New-Item -ItemType Directory -Force -Path $webDlDir | Out-Null
Copy-Item -Path "$ProjectRoot\dist\DynamicNotch-Setup.exe" -Destination "$webDlDir\DynamicNotch-Setup.exe" -Force

Write-Host ""
Write-Host "Done! Installer ready in:" -ForegroundColor Green
Write-Host "  $ProjectRoot\dist\DynamicNotch-Setup.exe" -ForegroundColor White
Write-Host "  $webDlDir\DynamicNotch-Setup.exe (website direct download)" -ForegroundColor White
