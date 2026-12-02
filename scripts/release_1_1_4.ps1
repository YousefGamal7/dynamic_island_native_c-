$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $PSScriptRoot
Set-Location $ProjectRoot

Write-Host "=== 1/4 Building DynamicNotch-Setup.exe (v1.1.4) ===" -ForegroundColor Cyan
& "$PSScriptRoot\build_installer.ps1"

Write-Host "=== 2/4 Committing & tagging 1.1.4 ===" -ForegroundColor Cyan
git add .
git commit -m "release: v1.1.4 - real NVIDIA GPU temp/load, zero-terminal Enable Live FPS, periodic auto-update pill"
git tag -f 1.1.4

Write-Host "=== 3/4 Pushing main & tag 1.1.4 to GitHub ===" -ForegroundColor Cyan
git push origin main
git push origin 1.1.4 --force

Write-Host "=== 4/4 Publishing GitHub Release 1.1.4 ===" -ForegroundColor Cyan
if (Get-Command gh -ErrorAction SilentlyContinue) {
    gh release create 1.1.4 dist\DynamicNotch-Setup.exe `
        --title "Dynamic Notch v1.1.4" `
        --notes "Real NVIDIA GPU temp & load via NVML, 1-click zero-terminal Enable Live FPS button, periodic auto-update notifications with Settings badge dot, and 1-click modern installer." `
        --latest
    Write-Host "Release 1.1.4 published!" -ForegroundColor Green
} else {
    Write-Host "GitHub CLI (gh) not installed — opening Release page & dist folder..." -ForegroundColor Yellow
    Start-Process "https://github.com/YousefGamal7/dynamic_island_native_c-/releases/new?tag=1.1.4"
    Start-Process explorer.exe "$ProjectRoot\dist"
}
