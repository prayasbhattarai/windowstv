param(
    [string]$Version = "4.1.11",
    [string]$RootDir = (Split-Path $PSScriptRoot -Parent),
    [string]$PackId = "WindowsTV",
    [string]$PackTitle = "WindowsTV",
    [string]$OutputDir = "",
    [switch]$SelfContained = $false
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $RootDir "Releases"
}

$installerDir = Join-Path $RootDir "installer"
$sourceProj = Join-Path $RootDir "source\tvkk.csproj"
$publishDir = Join-Path $installerDir "_velopack_publish"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Path $publishDir | Out-Null
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

Write-Host "==> 1. Publishing WindowsTV v$Version..."
$pubArgs = @(
    "publish", $sourceProj,
    "-c", "Release",
    "-r", "win-x64",
    "-o", $publishDir,
    "-p:Version=$Version",
    "-p:OutputPath=$publishDir"
)
if ($SelfContained) {
    $pubArgs += @("--self-contained", "true")
} else {
    $pubArgs += @("--self-contained", "false")
}
dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "==> 2. Compiling UpdateSplash.exe..."
$csc = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$splashSrc = Join-Path $installerDir "UpdateSplash.cs"
$splashExe = Join-Path $publishDir "UpdateSplash.exe"
& $csc /nologo /target:winexe /out:"$splashExe" "$splashSrc"
if ($LASTEXITCODE -ne 0) { throw "UpdateSplash.exe compilation failed" }

Write-Host "==> 3. Copying companion runtime assets..."
$excludeDirs = @(
    'source', 'android-remote', 'jdk-17', 'ShellSwapper', 'setuppc',
    'backup', 'installer', 'tvkkv4.1.exe.WebView2', 'tvkk.WebView2Data',
    'install-0', 'Releases', 'runtimes', '.git'
)
$excludeNames = @(
    'recent.json', 'programs_cache.json', 'firebase_account.json', 'forgot_password_attempts.json',
    'zoom_settings_dark.txt', 'zoom_settings_light.txt', 'zoom_settings.txt',
    'WindowsTV_Setup.exe', 'WindowsTV_Setup_stub.exe',
    'PrayasTV_Setup.exe', 'PrayasTV_Setup_stub.exe',
    'payload.zip', 'tvkkv4.1.exe', 'tvkkv4.1.dll', 'tvkkv4.1.deps.json',
    'tvkkv4.1.runtimeconfig.json', 'tvkkv4.1.pdb',
    'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll',
    'Microsoft.Web.WebView2.Wpf.dll', 'WebView2Loader.dll',
    '.gitattributes', '.gitignore'
)
$excludeExts = @('.log', '.pdb', '.bak', '.xml')

Get-ChildItem $RootDir | ForEach-Object {
    if ($_.PSIsContainer) {
        if ($excludeDirs -notcontains $_.Name) {
            Copy-Item $_.FullName -Destination (Join-Path $publishDir $_.Name) -Recurse -Force
        }
    } else {
        if ($excludeNames -notcontains $_.Name -and $excludeExts -notcontains $_.Extension) {
            Copy-Item $_.FullName -Destination (Join-Path $publishDir $_.Name) -Force
        }
    }
}

# Remove dev source inside wifi if present
$wifiSource = Join-Path $publishDir "wifi\source"
if (Test-Path $wifiSource) { Remove-Item $wifiSource -Recurse -Force }

# Remove debug symbols from publish dir
Get-ChildItem $publishDir -Filter "*.pdb" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

# Confirm bundled Firebase Auth config is present (and personal session is excluded)
$bundledFbCfg = Join-Path $publishDir "firebase_config.json"
if (Test-Path $bundledFbCfg) {
    Write-Host "    [OK] Bundled firebase_config.json (zero-setup Google Sign-In enabled for users)"
} else {
    Write-Warning "firebase_config.json not found in $RootDir — end users will be prompted to configure Firebase Auth manually."
}
$leakedFbAcc = Join-Path $publishDir "firebase_account.json"
if (Test-Path $leakedFbAcc) { Remove-Item $leakedFbAcc -Force }

Write-Host "==> 4. Packing Velopack release v$Version..."
$vpkArgs = @(
    "pack",
    "--packId", $PackId,
    "--packVersion", $Version,
    "--packDir", $publishDir,
    "--mainExe", "tvkkv4.1.exe",
    "--packTitle", $PackTitle,
    "--runtime", "win-x64",
    "--outputDir", $OutputDir
)

# Attach app icon if available
$iconPath = Join-Path $RootDir "windowstv.ico"
if (-not (Test-Path $iconPath)) {
    $iconPath = Join-Path $RootDir "power buttons\power_23724.ico"
}
if (Test-Path $iconPath) {
    $vpkArgs += @("--icon", $iconPath)
}

vpk @vpkArgs
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed with exit code $LASTEXITCODE" }

# Clean up staging publish directory
Remove-Item $publishDir -Recurse -Force

Write-Host "==> Done! Velopack release artifacts in: $OutputDir"
Get-ChildItem $OutputDir | Select-Object Name, Length, LastWriteTime
