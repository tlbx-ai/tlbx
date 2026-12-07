# tlbx Windows Installer Bootstrapper
# Usage: irm https://get.tlbx.ai/install.ps1 | iex
# Dev:   & ([scriptblock]::Create((irm https://get.tlbx.ai/install.ps1))) -Dev

param(
    [switch]$Dev,
    [int]$Port = 2000,
    [switch]$UserMode,
    [switch]$NoBrowser,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$BuildsOrigin = 'https://builds.tlbx.ai'
$Arch = if ([Environment]::Is64BitOperatingSystem) { 'win-x64' } else { 'win-x86' }
$AssetName = "mt-$Arch.zip"
$Channel = if ($Dev) { 'dev' } else { 'main' }

if ($Uninstall) {
    $candidates = @(
        (Join-Path $env:ProgramFiles 'tlbx\tlbx.exe'),
        (Join-Path $env:LOCALAPPDATA 'tlbx\tlbx.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ }
    if (-not $candidates) {
        Write-Host 'tlbx is not installed.' -ForegroundColor Yellow
        return
    }
    & $candidates[0] uninstall --yes
    exit $LASTEXITCODE
}

Write-Host "tlbx installer ($Arch, channel: $Channel)" -ForegroundColor Cyan

$iwrBase = @{ UseBasicParsing = $true; TimeoutSec = 60 }
if ($PSVersionTable.PSVersion.Major -ge 6) { $iwrBase.Remove('UseBasicParsing') }

$catalogUrl = "$BuildsOrigin/v1/channels/$Channel/releases.json"
$releases = (Invoke-WebRequest @iwrBase -Uri $catalogUrl -MaximumRedirection 0).Content | ConvertFrom-Json
$release = @($releases) | Where-Object {
    @($_.assets | Where-Object { $_.name -ceq $AssetName }).Count -eq 1
} | Select-Object -First 1

if (-not $release) {
    throw "No release found for $AssetName on channel '$Channel'."
}

$asset = @($release.assets | Where-Object { $_.name -ceq $AssetName })[0]
$tag = [string]$release.tag_name
$expectedSha = ([string]$asset.digest) -replace '^sha256:', ''
if ($expectedSha -notmatch '^[0-9a-fA-F]{64}$') {
    throw "Catalog entry for $tag is missing a valid SHA256 digest."
}

$tempDir = Join-Path ([IO.Path]::GetTempPath()) ("tlbx-bootstrap-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
try {
    $zipPath = Join-Path $tempDir $AssetName
    $extractDir = Join-Path $tempDir 'payload'
    Write-Host "Downloading tlbx $tag ($AssetName)..." -ForegroundColor Gray
    Invoke-WebRequest @iwrBase -Uri ([string]$asset.browser_download_url) -OutFile $zipPath -MaximumRedirection 0 -TimeoutSec 300

    $actualSha = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    if ($actualSha -ine $expectedSha) {
        throw "SHA256 verification failed for $AssetName (expected $expectedSha, got $actualSha)."
    }

    Expand-Archive -LiteralPath $zipPath -DestinationPath $extractDir -Force
    $supervisorExe = Join-Path $extractDir 'tlbx.exe'
    if (-not (Test-Path -LiteralPath $supervisorExe)) {
        throw "Downloaded archive $AssetName does not contain tlbx.exe."
    }

    $setupArgs = @('setup', '--from-dir', $extractDir, '--port', "$Port")
    if ($UserMode) { $setupArgs += '--user' }
    if ($NoBrowser) { $setupArgs += '--no-browser' }

    & $supervisorExe @setupArgs
    if ($LASTEXITCODE -ne 0) {
        throw "tlbx setup failed with exit code $LASTEXITCODE."
    }
}
finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
