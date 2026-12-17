#!/usr/bin/env pwsh
param([string]$Base = $env:DIFF_BASE, [string]$Head = $env:DIFF_HEAD)
$ErrorActionPreference = 'Stop'
$android = $false
$ios = $false
if ($env:GITHUB_EVENT_NAME -in @('workflow_dispatch','schedule') -or [string]::IsNullOrEmpty($Base) -or $Base -match '^0+$') {
    $android = $ios = $true
} else {
    $files = @(& git diff --name-only $Base $Head --)
    if ($LASTEXITCODE -ne 0) { throw 'Could not determine mobile changes.' }
    foreach ($file in $files) {
        if ($file -like 'src/connectors/android/*' -or $file -in @(
            'scripts/audit-supply-chain.ps1','scripts/advisory-regression.ps1',
            'scripts/android-playstore.py','.github/workflows/android-release.yml'
        )) { $android = $true }
        if ($file -like 'src/connectors/ios/*' -or $file -in @(
            'scripts/ios-appstore.py','.github/workflows/ios-release.yml'
        )) { $ios = $true }
        if ($file -like 'src/connectors/shared-assets/*' -or $file -in @(
            'src/connectors/build-number','.github/workflows/mobile-verify.yml',
            'scripts/get-mobile-changes.ps1','scripts/mobile_store.py'
        )) {
            $android = $ios = $true
        }
    }
}
$lines = @("android=$($android.ToString().ToLowerInvariant())", "ios=$($ios.ToString().ToLowerInvariant())")
if ($env:GITHUB_OUTPUT) { $lines | Add-Content $env:GITHUB_OUTPUT }
$lines
