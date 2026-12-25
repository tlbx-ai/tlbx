<#
.SYNOPSIS
    Builds and installs the tlbx Android phone app, Wear OS companion/Tile/Complications app,
    and WFF Watch Face APK via ADB onto a connected Android phone and Pixel Watch.

.EXAMPLE
    .\scripts\install-pixel-watch.ps1
    .\scripts\install-pixel-watch.ps1 -WatchEndpoint 192.168.1.42:37891
    .\scripts\install-pixel-watch.ps1 -BuildOnly
#>
[CmdletBinding()]
param(
    [string]$WatchEndpoint = "",
    [string]$PhoneSerial = "",
    [string]$WatchSerial = "",
    [string]$ApkDir = "",
    [switch]$DebugBuild,
    [switch]$BuildOnly,
    [switch]$SkipPhone,
    [switch]$SkipWatch
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$androidDir = Join-Path $repoRoot "src\connectors\android"

if (-not $env:ANDROID_HOME) {
    foreach ($candidate in @(
        (Join-Path $env:LOCALAPPDATA "Android\Sdk"),
        "C:\Program Files (x86)\Android\android-sdk"
    )) {
        if (Test-Path (Join-Path $candidate "platforms\android-37.0")) {
            $env:ANDROID_HOME = $candidate
            break
        }
    }
}
if (-not $env:ANDROID_HOME) {
    throw "ANDROID_HOME not found (expected Android SDK with platforms\android-37.0)."
}

$adb = Join-Path $env:ANDROID_HOME "platform-tools\adb.exe"
if (-not (Test-Path $adb)) {
    $adb = (Get-Command adb -ErrorAction Stop).Source
}

if ($ApkDir) {
    $phoneApk = Join-Path $ApkDir "tlbx.apk"
    $wearApk = Join-Path $ApkDir "tlbx-wear.apk"
    $watchFaceApk = Join-Path $ApkDir "tlbx-watchface.apk"
} else {
    $variant = if ($DebugBuild) { "Debug" } else { "Release" }
    $variantLower = $variant.ToLowerInvariant()
    Write-Host "Building :app ($variant), :wear ($variant), and :watchface (DEX-free WFF Release)..." -ForegroundColor Cyan
    Push-Location $androidDir
    try {
        & .\gradlew.bat ":app:assemble$variant" ":wear:assemble$variant" ":watchface:assembleRelease" --no-daemon --console=plain
        if ($LASTEXITCODE -ne 0) {
            throw "Gradle build failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }

    $phoneApk = Join-Path $androidDir "app\build\outputs\apk\$variantLower\app-$variantLower.apk"
    $wearApk = Join-Path $androidDir "wear\build\outputs\apk\$variantLower\wear-$variantLower.apk"
    $watchFaceApk = Join-Path $androidDir "watchface\build\outputs\apk\release\watchface-release.apk"
}

foreach ($apk in @($phoneApk, $wearApk, $watchFaceApk)) {
    if (-not (Test-Path $apk)) {
        throw "Expected APK not found: $apk"
    }
}

Write-Host "APKs ready:" -ForegroundColor Green
Write-Host "  Phone:      $phoneApk"
Write-Host "  Wear App:   $wearApk"
Write-Host "  Watch Face: $watchFaceApk"

if ($BuildOnly) {
    return
}

if ($WatchEndpoint) {
    Write-Host "Connecting ADB to Pixel Watch at $WatchEndpoint..." -ForegroundColor Cyan
    & $adb connect $WatchEndpoint
}

$rawDevices = & $adb devices -l
$devices = @()
foreach ($line in $rawDevices) {
    if ($line -match '^(\S+)\s+device\s+(.*)$') {
        $serial = $Matches[1]
        $meta = $Matches[2]
        $chars = (& $adb -s $serial shell getprop ro.build.characteristics 2>$null).Trim()
        $isWatch = $chars -match 'watch'
        $devices += [pscustomobject]@{
            Serial = $serial
            Meta = $meta
            IsWatch = $isWatch
        }
    }
}

if (-not $PhoneSerial) {
    $PhoneSerial = ($devices | Where-Object { -not $_.IsWatch } | Select-Object -First 1).Serial
}
if (-not $WatchSerial) {
    $WatchSerial = ($devices | Where-Object { $_.IsWatch } | Select-Object -First 1).Serial
}

if (-not $SkipPhone) {
    if ($PhoneSerial) {
        Write-Host "Installing phone APK onto $PhoneSerial..." -ForegroundColor Cyan
        & $adb -s $PhoneSerial install -r $phoneApk
        if ($LASTEXITCODE -ne 0) { throw "Phone install failed." }
    } else {
        Write-Warning "No Android phone detected via adb. Connect your phone via USB or pass -PhoneSerial."
    }
}

if (-not $SkipWatch) {
    if ($WatchSerial) {
        Write-Host "Installing Wear OS app + Tile + Complications onto $WatchSerial..." -ForegroundColor Cyan
        & $adb -s $WatchSerial install -r $wearApk
        if ($LASTEXITCODE -ne 0) { throw "Wear app install failed." }

        Write-Host "Installing WFF Watch Face onto $WatchSerial..." -ForegroundColor Cyan
        & $adb -s $WatchSerial install -r $watchFaceApk
        if ($LASTEXITCODE -ne 0) { throw "Watch face install failed." }

        Write-Host "Done! Select 'tlbx Cockpit' in the Watch Face picker and add the 'tlbx Status' Tile." -ForegroundColor Green
    } else {
        Write-Warning "No Wear OS Pixel Watch detected via adb. Enable Wireless Debugging on the watch and run with -WatchEndpoint <ip:port>."
    }
}
