# build.ps1 - builds Onsay for Windows for release, into publish\app. Run it with: .\build.ps1
# -Install then puts that build on this computer, asking Windows for admin once: in Program Files, with Onsay's service
# installed and running, him on the Start menu and the desktop, and opens him. A copy from before Onsay needed admin, in
# %LocalAppData%\Onsay, is removed.
# -Installer also makes publish\Onsay-Setup.exe from setup.iss, the one file other computers install from. Needs Inno
# Setup 6, from jrsoftware.org.
# -InstallFiles is the part of -Install that needs admin, which -Install runs itself.
param([switch]$Install, [switch]$Installer, [switch]$InstallFiles)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$installFolder = "$env:ProgramFiles\Onsay"

function Stop-Build($reason) { Write-Host "build.ps1 stopped: $reason"; exit 1 }

# ////////// INSTALLING, AS ADMIN //////////

if ($InstallFiles) {
    # The service, its abilities and a running Onsay hold the files being replaced.
    Stop-Service OnsayService -ErrorAction SilentlyContinue
    Get-Process Onsay -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    New-Item -ItemType Directory -Force $installFolder | Out-Null
    Copy-Item publish\app\* $installFolder -Recurse -Force
    & "$installFolder\OnsayService.exe" --install
    if ($LASTEXITCODE -ne 0) { Stop-Build "Onsay's service wasn't installed" }

    $shell = New-Object -ComObject WScript.Shell
    foreach ($shortcutFolder in [Environment]::GetFolderPath("CommonPrograms"), [Environment]::GetFolderPath("CommonDesktopDirectory")) {
        $shortcut = $shell.CreateShortcut("$shortcutFolder\Onsay.lnk")
        $shortcut.TargetPath = "$installFolder\Onsay.exe"
        $shortcut.WorkingDirectory = $installFolder
        $shortcut.Save()
    }
    exit 0
}

# ////////// TOOLS //////////

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet -or -not (& $dotnet --list-sdks)) { Stop-Build "The .NET SDK isn't installed. Get it from dotnet.microsoft.com" }
if ($Installer) {
    $innoCompiler = @($env:ISCC, "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
        Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $innoCompiler) { Stop-Build "Inno Setup 6 isn't installed. Get it from jrsoftware.org" }
}
$version = ([xml](Get-Content Onsay.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

# ////////// BUILDING //////////

# Built in a folder of its own, so a copy running from bin never holds a file the build replaces.
if (Test-Path publish) { Remove-Item publish -Recurse -Force }
& $dotnet publish -c Release "-p:OutDir=$PSScriptRoot/obj/release/" -o publish\app
if ($LASTEXITCODE -ne 0) { Stop-Build "The app didn't build" }
Get-ChildItem publish\app -Filter *.pdb -Recurse | Remove-Item
Write-Host "Built Onsay $version in publish\app."

# ////////// THE INSTALLER //////////

if ($Installer) {
    # The splash as a 24-bit BMP, the only kind of picture Inno Setup shows.
    Add-Type -AssemblyName System.Drawing
    $splashPng = [System.Drawing.Image]::FromFile("$PSScriptRoot\splash.png")
    $splashBmp = New-Object System.Drawing.Bitmap $splashPng.Width, $splashPng.Height, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $painter = [System.Drawing.Graphics]::FromImage($splashBmp)
    $painter.DrawImage($splashPng, 0, 0, $splashPng.Width, $splashPng.Height)
    $splashBmp.Save("$PSScriptRoot\obj\splash.bmp", [System.Drawing.Imaging.ImageFormat]::Bmp)
    $painter.Dispose(); $splashBmp.Dispose(); $splashPng.Dispose()

    & $innoCompiler "/DVersion=$version" "/DApp=$PSScriptRoot\publish\app" "/DSplash=$PSScriptRoot\obj\splash.bmp" "/O$PSScriptRoot\publish" setup.iss
    if ($LASTEXITCODE -ne 0) { Stop-Build "The installer wasn't made" }
    Write-Host "Made publish\Onsay-Setup.exe."
}

# ////////// INSTALLING HERE //////////

if ($Install) {
    Get-Process Onsay -ErrorAction SilentlyContinue | Stop-Process -Force
    $installing = Start-Process powershell -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"", "-InstallFiles"
    if ($installing.ExitCode -ne 0) { Stop-Build "Onsay wasn't installed. It needs Windows to let it run as admin" }

    # The copy from before Onsay needed admin goes, with its shortcuts, and starting with Windows opens the new one.
    $oldFolder = "$env:LOCALAPPDATA\Onsay"
    if (Test-Path "$oldFolder\Onsay.exe") { Remove-Item $oldFolder -Recurse -Force -ErrorAction SilentlyContinue }
    foreach ($shortcutFolder in [Environment]::GetFolderPath("Programs"), [Environment]::GetFolderPath("Desktop")) {
        Remove-Item "$shortcutFolder\Onsay.lnk" -ErrorAction SilentlyContinue
    }
    $runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
    if (Get-ItemProperty $runKey -Name Onsay -ErrorAction SilentlyContinue) { Set-ItemProperty $runKey -Name Onsay -Value "`"$installFolder\Onsay.exe`"" }

    Start-Process "$installFolder\Onsay.exe"
    Write-Host "Installed Onsay $version in $installFolder with its service running, and shortcuts in the Start menu and on the desktop."
}
