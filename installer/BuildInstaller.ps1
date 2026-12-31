param(
    [string]$RootDir = (Split-Path $PSScriptRoot -Parent),
    [string]$OutputExe = ""
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($OutputExe)) {
    $OutputExe = Join-Path $RootDir "WindowsTV_Setup.exe"
}

$installerDir = Join-Path $RootDir "installer"
$stubExe = Join-Path $installerDir "WindowsTV_Setup_stub.exe"
$payloadZip = Join-Path $installerDir "payload.zip"
$stagingDir = Join-Path $installerDir "_staging"

$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$uacImage = Join-Path $installerDir "uac_reference.png"
$iconPath = Join-Path $RootDir "windowstv.ico"
$resourceArgs = @()
if (Test-Path $uacImage) {
    $resourceArgs += "/resource:$uacImage,uac_reference.png"
}
if (Test-Path $iconPath) {
    $resourceArgs += "/win32icon:$iconPath"
}
& $csc /nologo /target:winexe /win32manifest:"$installerDir\installer.manifest" `
    $resourceArgs `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    /out:"$stubExe" "$installerDir\InstallerApp.cs"
if ($LASTEXITCODE -ne 0) { throw "csc.exe failed" }

if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
New-Item -ItemType Directory -Path $stagingDir | Out-Null

$excludeDirs = @(
    'source', 'android-remote', 'jdk-17', 'ShellSwapper', 'setuppc',
    'backup', 'installer', 'tvkkv4.1.exe.WebView2', 'tvkk.WebView2Data', 'install-0'
)
$excludeNames = @(
    'recent.json', 'programs_cache.json', 'firebase_account.json', 'forgot_password_attempts.json',
    'zoom_settings_dark.txt', 'zoom_settings_light.txt', 'zoom_settings.txt',
    'WindowsTV_Setup.exe', 'WindowsTV_Setup_stub.exe',
    'PrayasTV_Setup.exe', 'PrayasTV_Setup_stub.exe', 'payload.zip'
)
$excludeExts = @('.log', '.pdb', '.bak', '.xml')

Get-ChildItem $RootDir | ForEach-Object {
    if ($_.PSIsContainer) {
        if ($excludeDirs -notcontains $_.Name) {
            Copy-Item $_.FullName -Destination (Join-Path $stagingDir $_.Name) -Recurse -Force
        }
    } else {
        if ($excludeNames -notcontains $_.Name -and $excludeExts -notcontains $_.Extension) {
            Copy-Item $_.FullName -Destination (Join-Path $stagingDir $_.Name) -Force
        }
    }
}

# Remove dev subfolders inside wifi if present
$wifiSource = Join-Path $stagingDir "wifi\source"
if (Test-Path $wifiSource) { Remove-Item $wifiSource -Recurse -Force }

# Bundle offline prerequisite installers (.NET Desktop Runtime & WebView2 Runtime)
$prereqsSrc = Join-Path $installerDir "prereqs"
if (Test-Path $prereqsSrc) {
    $prereqsDst = Join-Path $stagingDir "_prereqs"
    New-Item -ItemType Directory -Path $prereqsDst -Force | Out-Null
    Copy-Item (Join-Path $prereqsSrc "*.exe") -Destination $prereqsDst -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stagingDir, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$outStream = [System.IO.File]::Create($OutputExe)
try {
    $stubBytes = [System.IO.File]::ReadAllBytes($stubExe)
    $outStream.Write($stubBytes, 0, $stubBytes.Length)

    $payloadStart = [int64]$outStream.Position
    $zipStream = [System.IO.File]::OpenRead($payloadZip)
    try {
        $zipStream.CopyTo($outStream)
    } finally {
        $zipStream.Dispose()
    }

    $offsetBytes = [BitConverter]::GetBytes($payloadStart)
    $magicBytes = [System.Text.Encoding]::ASCII.GetBytes("PTVSETUP")
    $outStream.Write($offsetBytes, 0, 8)
    $outStream.Write($magicBytes, 0, 8)
} finally {
    $outStream.Dispose()
}

Remove-Item $stagingDir -Recurse -Force
Remove-Item $payloadZip -Force
Remove-Item $stubExe -Force

Get-Item $OutputExe | Select-Object FullName, Length, LastWriteTime
