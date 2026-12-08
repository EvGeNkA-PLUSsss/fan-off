# сборка и публикация Fan Off
# Запуск:  pwsh -File build.ps1
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet publish -c Release -r win-x64 --self-contained false -o dist --nologo
    Write-Host "`nГотово: $PSScriptRoot\dist\FanOff.exe" -ForegroundColor Green
} finally {
    Pop-Location
}
