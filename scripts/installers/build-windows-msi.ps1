#!/usr/bin/env pwsh
# Build a native Windows MSI installer (tlbx-setup-win-x64.msi / tlbx-setup-win-x86.msi) using WiX Toolset v5.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$PayloadDir,

    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'win-x86')]
    [string]$Rid,

    [Parameter(Mandatory = $true)]
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

# MSI Version requires strictly numeric major.minor.patch (strip -dev / prerelease suffix).
$numericVersion = ($Version.TrimStart('v') -split '-')[0]
if ($numericVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Invalid numeric MSI version derived from '$Version': '$numericVersion'"
}

$resolvedPayload = (Resolve-Path -LiteralPath $PayloadDir).Path
$iconPath = (Resolve-Path -LiteralPath (Join-Path $repoRoot 'src/Ai.Tlbx.Ade.Server/src/static/favicon/favicon.ico')).Path
$wxsPath = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'tlbx.wxs')).Path
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$outMsi = Join-Path (Resolve-Path -LiteralPath $OutputDir).Path "tlbx-setup-$Rid.msi"

# Resolve or install WiX v5 CLI into a runner-local tool directory.
$wixCmd = Get-Command wix -ErrorAction SilentlyContinue
$wixExe = if ($wixCmd) { $wixCmd.Source } else { $null }
if (-not $wixExe) {
    $toolDir = Join-Path ([IO.Path]::GetTempPath()) 'tlbx-wix-tool'
    $candidate = Join-Path $toolDir 'wix.exe'
    if (-not (Test-Path -LiteralPath $candidate)) {
        Write-Host "Installing WiX Toolset CLI into $toolDir..." -ForegroundColor Cyan
        New-Item -ItemType Directory -Path $toolDir -Force | Out-Null
        & dotnet tool install wix --version 5.0.2 --tool-path $toolDir
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to install WiX Toolset CLI."
        }
    }
    $wixExe = $candidate
}

$arch = if ($Rid -eq 'win-x86') { 'x86' } else { 'x64' }
Write-Host "Building $outMsi (version=$numericVersion, arch=$arch)..." -ForegroundColor Cyan
& $wixExe build $wxsPath `
    -arch $arch `
    -d "MsiVersion=$numericVersion" `
    -d "PayloadDir=$resolvedPayload" `
    -d "IconPath=$iconPath" `
    -o $outMsi

if ($LASTEXITCODE -ne 0) {
    throw "WiX MSI build failed for $Rid (exit code $LASTEXITCODE)."
}

if (-not (Test-Path -LiteralPath $outMsi)) {
    throw "Expected MSI output was not created: $outMsi"
}

Write-Host "Built Windows MSI installer: $outMsi" -ForegroundColor Green
