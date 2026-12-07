# tlbx Windows Installer Bootstrapper
# Usage: irm https://get.tlbx.ai/install.ps1 | iex
# Dev:   & ([scriptblock]::Create((irm https://get.tlbx.ai/install.ps1))) -Dev

param(
    [switch]$Dev,
    [int]$Port = 0,
    [switch]$SystemMode,
    [switch]$UserMode,
    [switch]$NoBrowser,
    [switch]$NonInteractive,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$BuildsOrigin = 'https://builds.tlbx.ai'
$Arch = if ([Environment]::Is64BitOperatingSystem) { 'win-x64' } else { 'win-x86' }
$AssetName = "mt-$Arch.zip"
$Channel = if ($Dev) { 'dev' } else { 'main' }

function Test-IsElevated {
    try {
        $id = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [Security.Principal.WindowsPrincipal]::new($id)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function Test-PasswordConfigured([string]$SettingsDir) {
    $settingsPath = Join-Path $SettingsDir 'settings.json'
    if (-not (Test-Path -LiteralPath $settingsPath)) { return $false }
    try {
        $json = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
        return -not [string]::IsNullOrWhiteSpace([string]$json.passwordHash)
    } catch {
        return $false
    }
}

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

$isElevated = Test-IsElevated
$interactive = (-not $NonInteractive) -and [Environment]::UserInteractive

# 1. Choose install mode (System-wide Windows Service vs. Current User)
$useSystemMode = $false
if ($SystemMode) {
    $useSystemMode = $true
} elseif ($UserMode) {
    $useSystemMode = $false
} elseif ($interactive) {
    Write-Host ''
    Write-Host 'Install mode:' -ForegroundColor White
    Write-Host '  [1] System-wide Windows Service (recommended, starts on boot, requires Admin/UAC)'
    Write-Host '  [2] Current user only (no Admin required)'
    $choice = (Read-Host 'Choose [1/2] (default: 1)').Trim()
    $useSystemMode = ($choice -ne '2')
} else {
    $useSystemMode = $isElevated
}

# 2. Ask for port if not explicitly provided
if ($Port -le 0) {
    if ($interactive) {
        $portInput = (Read-Host 'Port (default: 2000)').Trim()
        if ([string]::IsNullOrWhiteSpace($portInput)) {
            $Port = 2000
        } elseif (($portInput -match '^\d+$') -and ([int]$portInput -ge 1) -and ([int]$portInput -le 65535)) {
            $Port = [int]$portInput
        } else {
            throw "Invalid port '$portInput'. Expected a number between 1 and 65535."
        }
    } else {
        $Port = 2000
    }
}

# 3. Elevate via UAC if system-wide Windows Service was chosen from a non-admin shell
if ($useSystemMode -and -not $isElevated) {
    Write-Host 'Requesting Administrator privileges (UAC) for system-wide Windows Service installation...' -ForegroundColor Yellow
    $elevatedScript = Join-Path ([IO.Path]::GetTempPath()) ("tlbx-install-elevated-" + [Guid]::NewGuid().ToString('N') + ".ps1")
    $scriptBody = $MyInvocation.MyCommand.ScriptBlock.ToString()
    Set-Content -LiteralPath $elevatedScript -Value $scriptBody -Encoding UTF8

    $shellExe = (Get-Process -Id $PID).Path
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $elevatedScript, '-SystemMode', '-Port', "$Port")
    if ($Dev) { $argList += '-Dev' }
    if ($NoBrowser) { $argList += '-NoBrowser' }
    if ($NonInteractive) { $argList += '-NonInteractive' }

    try {
        $proc = Start-Process -FilePath $shellExe -ArgumentList $argList -Verb RunAs -PassThru -Wait
        if ($proc.ExitCode -ne 0) {
            throw "Elevated installation exited with code $($proc.ExitCode)."
        }
    } finally {
        Remove-Item -LiteralPath $elevatedScript -Force -ErrorAction SilentlyContinue
    }
    return
}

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

    $setupArgs = @('setup', '--from-dir', $extractDir, '--port', "$Port", '--no-browser')
    if ($useSystemMode) { $setupArgs += '--system' } else { $setupArgs += '--user' }

    & $supervisorExe @setupArgs
    if ($LASTEXITCODE -ne 0) {
        throw "tlbx setup failed with exit code $LASTEXITCODE."
    }

    $targetInstallRoot = if ($useSystemMode) { Join-Path $env:ProgramFiles 'tlbx' } else { Join-Path $env:LOCALAPPDATA 'tlbx' }
    $targetSettingsDir = if ($useSystemMode) { Join-Path $env:ProgramData 'tlbx' } else { Join-Path $HOME '.tlbx' }
    $installedTlbx = Join-Path $targetInstallRoot 'tlbx.exe'

    # Refresh PATH in the current PowerShell session so `tlbx` works immediately without reopening the terminal
    $pathEntries = ($env:PATH -split ';') | Where-Object { $_ }
    if (-not ($pathEntries | Where-Object { $_.TrimEnd('\') -ieq $targetInstallRoot.TrimEnd('\') })) {
        $env:PATH = "$targetInstallRoot;$env:PATH"
    }

    # 4. Set login password interactively if not already configured
    if ($interactive -and (Test-Path -LiteralPath $installedTlbx) -and -not (Test-PasswordConfigured $targetSettingsDir)) {
        Write-Host ''
        Write-Host 'Configure your tlbx login password:' -ForegroundColor Cyan
        & $installedTlbx --set-password --settings-dir $targetSettingsDir
        if ($LASTEXITCODE -eq 0 -and $useSystemMode) {
            try {
                Restart-Service -Name 'tlbx' -ErrorAction SilentlyContinue
            } catch {
                # Service will pick up password on next start
            }
        }
    }

    if (-not $NoBrowser -and (Test-Path -LiteralPath $installedTlbx)) {
        & $installedTlbx open
    }
}
finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
