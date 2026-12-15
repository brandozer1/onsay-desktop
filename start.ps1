# start.ps1 - builds and starts Onsay for Windows. Run it with: .\start.ps1
# -Local talks to the API on this computer (http://localhost:3000) instead of api.onsay.dev.
# A running Onsay is closed first, since it holds files the build replaces.
param([switch]$Local)

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { Write-Host "The .NET SDK is not installed. See README.md."; exit 1 }

Get-Process Onsay -ErrorAction SilentlyContinue | Stop-Process -Force
# Set on every run, so a -Local run earlier in this terminal never leaves the next one pointed at this computer.
if ($Local) { $env:ONSAY_API = "http://localhost:3000" } else { Remove-Item Env:ONSAY_API -ErrorAction SilentlyContinue }
Set-Location $PSScriptRoot
& $dotnet run
