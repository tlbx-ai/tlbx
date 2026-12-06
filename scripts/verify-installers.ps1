[CmdletBinding()]
param(
    [switch]$LiveRelease
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

$powerShellScripts = @("install.ps1", "uninstall.ps1", "install-multi.ps1")
foreach ($relativePath in $powerShellScripts) {
    $tokens = $null
    $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $repoRoot $relativePath),
        [ref]$tokens,
        [ref]$errors) | Out-Null
    if ($errors.Count -gt 0) {
        throw "$relativePath has PowerShell parser errors: $($errors.Message -join '; ')"
    }
}

$installPs1 = Get-Content (Join-Path $repoRoot "install.ps1") -Raw
if ($installPs1 -notmatch 'https://builds\.tlbx\.ai' -or $installPs1 -notmatch 'tlbx\.exe') {
    throw "install.ps1 bootstrapper is missing builds.tlbx.ai or tlbx.exe handoff."
}

$wxsPath = Join-Path $repoRoot "scripts/installers/tlbx.wxs"
if (-not (Test-Path -LiteralPath $wxsPath)) {
    throw "Windows WiX MSI definition missing: $wxsPath"
}
$wxsContent = Get-Content -LiteralPath $wxsPath -Raw
if ($wxsContent -notmatch '<Package\b' -or $wxsContent -notmatch 'tlbx\.exe') {
    throw "Windows WiX MSI definition is invalid."
}

$msiScript = Join-Path $repoRoot "scripts/installers/build-windows-msi.ps1"
$tokens = $null; $errors = $null
[System.Management.Automation.Language.Parser]::ParseFile($msiScript, [ref]$tokens, [ref]$errors) | Out-Null
if ($errors.Count -gt 0) {
    throw "build-windows-msi.ps1 has PowerShell parser errors: $($errors.Message -join '; ')"
}

$swiftApp = Join-Path $repoRoot "scripts/installers/TlbxMenuBarApp.swift"
if (-not (Test-Path -LiteralPath $swiftApp)) {
    throw "macOS Menu Bar starter source missing: $swiftApp"
}

$bash = Get-Command bash -ErrorAction SilentlyContinue
if ($bash) {
    Push-Location $repoRoot
    try {
        foreach ($relativePath in @("install.sh", "uninstall.sh", "install-multi.sh", "scripts/installers/build-macos-pkg.sh", "scripts/installers/build-macos-dmg.sh")) {
            & $bash.Source -n "./$relativePath"
            if ($LASTEXITCODE -ne 0) { throw "$relativePath failed bash -n." }
        }
    }
    finally {
        Pop-Location
    }
}

Write-Host "Installer bootstrapper and native installer verification passed." -ForegroundColor Green
