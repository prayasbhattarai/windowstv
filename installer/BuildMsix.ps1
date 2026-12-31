param(
    [string]$Version = "4.1.8.0",
    [string]$RootDir = (Split-Path $PSScriptRoot -Parent),
    [string]$PackageName = "PrayasBhattarai.WindowsTV",
    [string]$Publisher = "CN=PrayasBhattarai",
    [string]$PublisherDisplayName = "Prayas Bhattarai",
    [string]$DisplayName = "WindowsTV",
    [string]$OutputMsix = ""
)

$ErrorActionPreference = "Stop"

# Ensure 4-part version for MSIX (e.g. 4.1.8 -> 4.1.8.0)
if ($Version -match '^\d+\.\d+\.\d+$') { $Version = "$Version.0" }

if ([string]::IsNullOrWhiteSpace($OutputMsix)) {
    $relDir = Join-Path $RootDir "Releases"
    New-Item -ItemType Directory -Path $relDir -Force | Out-Null
    $OutputMsix = Join-Path $relDir "WindowsTV_${Version}_x64.msix"
}

$makeAppx = Get-ChildItem "$env:LOCALAPPDATA\WindowsTV\msix_tools" -Filter "makeappx.exe" -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -like "*\x64\makeappx.exe" } |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $makeAppx) {
    $makeAppx = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Filter "makeappx.exe" -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -like "*\x64\makeappx.exe" } |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $makeAppx) { throw "makeappx.exe not found." }

$installerDir = Join-Path $RootDir "installer"
$sourceProj = Join-Path $RootDir "source\tvkk.csproj"
$stagingDir = Join-Path $installerDir "_msix_staging"

if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Path $stagingDir | Out-Null

Write-Host "==> 1. Publishing self-contained win-x64 build for MSIX..."
$pubArgs = @(
    "publish", $sourceProj,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-o", $stagingDir,
    "-p:OutputPath=$stagingDir"
)
dotnet @pubArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "==> 2. Copying companion runtime assets..."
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
    '.gitattributes', '.gitignore', 'PRIVACY_POLICY.md', 'README.md'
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

$wifiSource = Join-Path $stagingDir "wifi\source"
if (Test-Path $wifiSource) { Remove-Item $wifiSource -Recurse -Force }
Get-ChildItem $stagingDir -Filter "*.pdb" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "==> 3. Generating Store PNG logo assets..."
$assetsDir = Join-Path $stagingDir "Assets"
New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null

Add-Type -AssemblyName System.Drawing
$icoPath = Join-Path $RootDir "windowstv.ico"
$srcBmp = $null
if (Test-Path $icoPath) {
    $ico = New-Object System.Drawing.Icon($icoPath, 256, 256)
    $srcBmp = $ico.ToBitmap()
    $ico.Dispose()
} else {
    $srcBmp = New-Object System.Drawing.Bitmap(256, 256)
}

function Save-ScaledPng([System.Drawing.Bitmap]$src, [int]$w, [int]$h, [string]$outFile, [bool]$wideBg = $false) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    if ($wideBg) {
        $g.Clear([System.Drawing.Color]::FromArgb(255, 15, 23, 42))
        $iconSz = [int]($h * 0.72)
        $x = [int](($w - $iconSz) / 2)
        $y = [int](($h - $iconSz) / 2)
        $g.DrawImage($src, $x, $y, $iconSz, $iconSz)
    } else {
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.DrawImage($src, 0, 0, $w, $h)
    }
    $bmp.Save($outFile, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose()
    $bmp.Dispose()
}

Save-ScaledPng $srcBmp 50 50 (Join-Path $assetsDir "StoreLogo.png")
Save-ScaledPng $srcBmp 44 44 (Join-Path $assetsDir "Square44x44Logo.png")
Save-ScaledPng $srcBmp 150 150 (Join-Path $assetsDir "Square150x150Logo.png")
Save-ScaledPng $srcBmp 310 150 (Join-Path $assetsDir "Wide310x150Logo.png") $true
$srcBmp.Dispose()

Write-Host "==> 4. Writing AppxManifest.xml..."
$manifestXml = @"
<?xml version="1.0" encoding="utf-8"?>
<Package
  xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
  xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
  xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
  IgnorableNamespaces="uap rescap">

  <Identity
    Name="$PackageName"
    Publisher="$Publisher"
    Version="$Version"
    ProcessorArchitecture="x64" />

  <Properties>
    <DisplayName>$DisplayName</DisplayName>
    <PublisherDisplayName>$PublisherDisplayName</PublisherDisplayName>
    <Logo>Assets\StoreLogo.png</Logo>
  </Properties>

  <Dependencies>
    <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.22621.0" />
  </Dependencies>

  <Resources>
    <Resource Language="en-us" />
  </Resources>

  <Applications>
    <Application Id="WindowsTV" Executable="tvkkv4.1.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements
        DisplayName="$DisplayName"
        Description="WindowsTV fullscreen TV launcher, app hub, and local remote control host."
        BackgroundColor="transparent"
        Square150x150Logo="Assets\Square150x150Logo.png"
        Square44x44Logo="Assets\Square44x44Logo.png">
        <uap:DefaultTile Wide310x150Logo="Assets\Wide310x150Logo.png" />
      </uap:VisualElements>
    </Application>
  </Applications>

  <Capabilities>
    <Capability Name="internetClient" />
    <Capability Name="privateNetworkClientServer" />
    <rescap:Capability Name="runFullTrust" />
  </Capabilities>
</Package>
"@
[System.IO.File]::WriteAllText((Join-Path $stagingDir "AppxManifest.xml"), $manifestXml, [System.Text.UTF8Encoding]::new($false))

Write-Host "==> 5. Packing MSIX with makeappx.exe..."
if (Test-Path $OutputMsix) { Remove-Item $OutputMsix -Force }
& "$makeAppx" pack /o /d "$stagingDir" /p "$OutputMsix"
if ($LASTEXITCODE -ne 0) { throw "makeappx.exe failed with exit code $LASTEXITCODE" }

Remove-Item $stagingDir -Recurse -Force
Get-Item $OutputMsix | Select-Object FullName, Length, LastWriteTime
