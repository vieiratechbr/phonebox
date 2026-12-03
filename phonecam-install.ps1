# Installs this fork's PhoneBox agent (with the phone camera as a webcam) over an existing PhoneBox install.
#   irm https://raw.githubusercontent.com/vieiratechbr/phonebox/main/phonecam-install.ps1 | iex
# Run it in a normal (non-admin) PowerShell window; Windows asks once for admin rights to register the camera.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue' # Windows PowerShell 5.1 downloads many times slower with the progress bar
$repo = 'vieiratechbr/phonebox'
$base = "https://github.com/$repo/releases/download/phonecam-latest"
$app = Join-Path $env:LOCALAPPDATA 'PhoneBox\app'

if (-not (Test-Path (Join-Path $app 'PhoneBoxAgent.exe'))) {
    throw "PhoneBox is not installed in $app. Install it first: irm https://raw.githubusercontent.com/ersinkoc/phonebox/main/setup.ps1 | iex"
}

$started = $false
$tmp = Join-Path $env:TEMP "phonecam-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    Write-Host 'Downloading the agent with the camera...'
    $zip = Join-Path $tmp 'PhoneBoxCam-win-x64.zip'
    Invoke-WebRequest "$base/PhoneBoxCam-win-x64.zip" -OutFile $zip -UseBasicParsing
    # to a file: Windows PowerShell 5.1 hands a download's .Content back as bytes, not text
    $shaFile = Join-Path $tmp 'PhoneBoxCam-win-x64.zip.sha256'
    Invoke-WebRequest "$base/PhoneBoxCam-win-x64.zip.sha256" -OutFile $shaFile -UseBasicParsing
    $expected = ([IO.File]::ReadAllText($shaFile)).Trim().ToLower()
    $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
    if ($expected -ne $actual) { throw "The download is damaged (SHA-256 differs). Try again." }
    Expand-Archive $zip -DestinationPath (Join-Path $tmp 'files')
    Get-ChildItem (Join-Path $tmp 'files') -Recurse | Unblock-File

    Write-Host 'Stopping PhoneBox...'
    Get-Process PhoneBoxAgent -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 2
    $dll = Join-Path $app 'softcam.dll'
    $hadCamera = Test-Path $dll
    # a registered softcam.dll may be in use by an open camera app: then it is moved aside instead
    if ($hadCamera) {
        try { Remove-Item $dll -Force } catch { Move-Item $dll "$dll.old-$([DateTime]::Now.Ticks)" -Force }
    }
    Copy-Item (Join-Path $tmp 'files\*') $app -Recurse -Force

    # Windows' Frame Server (a service) loads the camera source, so it must live where services can read it: Program Files.
    # One elevated step: copy and register the Windows 11 camera, and unregister the older DirectShow one (softcam) so
    # apps do not list two "PhoneBox Camera" entries. softcam.dll stays next to the agent for "backend": "softcam".
    Write-Host 'Registering "PhoneBox Camera" (Windows asks for admin rights once)...'
    $source = Join-Path $app 'PhoneBoxCamSource.dll'
    $elevated = @"
`$ErrorActionPreference = 'Stop'
`$dir = Join-Path `$env:ProgramFiles 'PhoneBox Camera'
New-Item -ItemType Directory -Force `$dir | Out-Null
# an update: the Frame Server may still hold the old source; it starts again by itself when an app opens a camera
Stop-Service FrameServerMonitor, FrameServer -Force -ErrorAction SilentlyContinue
Copy-Item -LiteralPath '$source' -Destination (Join-Path `$dir 'PhoneBoxCamSource.dll') -Force
`$p = Start-Process regsvr32.exe -ArgumentList '/s', ('"' + (Join-Path `$dir 'PhoneBoxCamSource.dll') + '"') -Wait -PassThru
if (`$p.ExitCode -ne 0) { exit 10 }
if (Test-Path -LiteralPath '$dll') { Start-Process regsvr32.exe -ArgumentList '/u', '/s', ('"' + '$dll' + '"') -Wait | Out-Null }
exit 0
"@
    if (-not (Test-Path $source)) {
        # this build has no Windows 11 camera: register the DirectShow one (OBS, Zoom, browsers) instead
        $elevated = "`$p = Start-Process regsvr32.exe -ArgumentList '/s', '`"$dll`"' -Wait -PassThru; exit `$p.ExitCode"
    }
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($elevated))
    $p = Start-Process powershell.exe -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded -Verb RunAs -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Registering the camera failed (exit code $($p.ExitCode))." }

    $haveFfmpeg = (Get-Command ffmpeg -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\ffmpeg.exe'))
    if (-not $haveFfmpeg) {
        Write-Host 'Installing ffmpeg (decodes the video from the phone)...'
        winget install --id Gyan.FFmpeg -e --accept-source-agreements --accept-package-agreements
    }

    # the phone app with the Twitch widgets. When its signature differs from the installed app's (the original app, or a
    # build signed with another key) Android needs an uninstall first; the agent pairs the phone again by itself.
    $adb = (Get-Command adb -ErrorAction SilentlyContinue).Source
    if (-not $adb) { $adb = @((Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\adb.exe'), (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe')) | Where-Object { Test-Path $_ } | Select-Object -First 1 }
    if ($adb) { try {
        Write-Host 'Updating the app on the phone...'
        $apk = Join-Path $tmp 'PhoneBoxFork.apk'
        Invoke-WebRequest "$base/PhoneBoxFork.apk" -OutFile $apk -UseBasicParsing
        $apkSha = Join-Path $tmp 'PhoneBoxFork.apk.sha256'
        Invoke-WebRequest "$base/PhoneBoxFork.apk.sha256" -OutFile $apkSha -UseBasicParsing
        if (([IO.File]::ReadAllText($apkSha)).Trim().ToLower() -ne (Get-FileHash $apk -Algorithm SHA256).Hash.ToLower()) { throw 'The phone app download is damaged. Try again.' }
        $devices = (& $adb devices 2>$null) -match "`tdevice$"
        if (-not $devices) {
            Write-Host 'No phone on USB with USB debugging: the phone app was not updated (run this again with the phone plugged in).' -ForegroundColor Yellow
        } else {
            # Windows PowerShell 5.1 turns a native program's stderr into errors, which 'Stop' would make fatal
            $ErrorActionPreference = 'Continue'
            $out = (& $adb install -r $apk 2>&1) -join "`n"
            if ($out -match 'INSTALL_FAILED_UPDATE_INCOMPATIBLE|signatures do not match') {
                Write-Host 'Replacing the original PhoneBox app (different signature)...'
                & $adb uninstall net.oxog.phonebox.deskpanel 2>&1 | Out-Null
                $out = (& $adb install $apk 2>&1) -join "`n"
            }
            # a new Android on an old kernel (this S20 FE: Android 17 on 4.19) cannot take a streamed install; a pushed one works
            if ($out -notmatch 'Success') { $out = (& $adb install -r --no-streaming $apk 2>&1) -join "`n" }
            if ($out -notmatch 'Success') { Write-Host "The phone app was not installed: $out" -ForegroundColor Yellow }
            else { & $adb shell am start -n net.oxog.phonebox.deskpanel/.MainActivity 2>&1 | Out-Null; Write-Host 'Phone app updated.' }
            $ErrorActionPreference = 'Stop'
        }
    } catch {
        # the phone app is extra: the computer side is installed, so carry on and start the agent
        $ErrorActionPreference = 'Stop'
        Write-Host "The phone app was not updated ($($_.Exception.Message)). Run this again later." -ForegroundColor Yellow
    } } else {
        Write-Host 'adb not found: the phone app was not updated.' -ForegroundColor Yellow
    }

    $started = $true
    Write-Host 'Starting PhoneBox...'
    Start-Process (Join-Path $app 'PhoneBoxAgent.exe')
    Write-Host ''
    Write-Host 'Done. Camera: pick "PhoneBox Camera" in any app. Twitch: Settings > General > Twitch > Conectar Twitch, then add the page "Live (Twitch)".' -ForegroundColor Green
    Write-Host 'The phone camera turns on only while an app is watching. Status: http://127.0.0.1:8765/api/phone-cam'
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    # stopped above: never leave the agent off after a failure
    if (-not $started -and -not (Get-Process PhoneBoxAgent -ErrorAction SilentlyContinue)) {
        Start-Process (Join-Path $app 'PhoneBoxAgent.exe') -ErrorAction SilentlyContinue
    }
}
