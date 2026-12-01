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
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($elevated))
    $p = Start-Process powershell.exe -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded -Verb RunAs -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Registering the camera failed (exit code $($p.ExitCode))." }

    $haveFfmpeg = (Get-Command ffmpeg -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Links\ffmpeg.exe'))
    if (-not $haveFfmpeg) {
        Write-Host 'Installing ffmpeg (decodes the video from the phone)...'
        winget install --id Gyan.FFmpeg -e --accept-source-agreements --accept-package-agreements
    }

    Write-Host 'Starting PhoneBox...'
    Start-Process (Join-Path $app 'PhoneBoxAgent.exe')
    Write-Host ''
    Write-Host 'Done. Pick "PhoneBox Camera" in any app: WhatsApp, Camera, OBS, Zoom, Meet...' -ForegroundColor Green
    Write-Host 'The phone camera turns on only while an app is watching. Status: http://127.0.0.1:8765/api/phone-cam'
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
