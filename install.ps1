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
    [switch]$Uninstall,
    [string]$ReplayFile
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$BuildsOrigin = 'https://builds.tlbx.ai'
$Arch = if ([Environment]::Is64BitOperatingSystem) { 'win-x64' } else { 'win-x86' }
$AssetName = "mt-$Arch.zip"

$script:LogFilePath = $null

function Write-InstallLog {
    param(
        [string]$Message,
        [string]$Color = 'Gray'
    )
    if ($script:LogFilePath) {
        try {
            Add-Content -LiteralPath $script:LogFilePath -Value $Message -Encoding UTF8 -ErrorAction SilentlyContinue
        } catch {
        }
    } else {
        Write-Host $Message -ForegroundColor $Color
    }
}

function Invoke-LoggedNative {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [string]$StdinLine = $null
    )
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        if ($null -ne $StdinLine) {
            $StdinLine | & $FilePath @Arguments 2>&1 | ForEach-Object { Write-InstallLog ([string]$_) }
        } else {
            & $FilePath @Arguments 2>&1 | ForEach-Object { Write-InstallLog ([string]$_) }
        }
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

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
    $candidates = @($SettingsDir)
    if ($SettingsDir -ieq (Join-Path $env:ProgramData 'tlbx')) {
        $candidates += (Join-Path $env:ProgramData 'MidTerm')
    } elseif ($SettingsDir -ieq (Join-Path $HOME '.tlbx')) {
        $candidates += (Join-Path $HOME '.midterm')
    }
    foreach ($dir in $candidates) {
        $settingsPath = Join-Path $dir 'settings.json'
        if (-not (Test-Path -LiteralPath $settingsPath)) { continue }
        try {
            $json = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
            if (-not [string]::IsNullOrWhiteSpace([string]$json.passwordHash)) {
                return $true
            }
        } catch {
        }
    }
    return $false
}

function Read-PlainPassword {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        $sec1 = Read-Host 'New password (min 8 chars)' -AsSecureString
        $sec2 = Read-Host 'Confirm password' -AsSecureString
        $b1 = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec1)
        $b2 = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec2)
        try {
            $p1 = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($b1)
            $p2 = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($b2)
        } finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($b1)
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($b2)
        }
        if ([string]::IsNullOrEmpty($p1) -or $p1.Length -lt 8) {
            Write-Host '  Password must be at least 8 characters.' -ForegroundColor Red
            continue
        }
        if ($p1 -cne $p2) {
            Write-Host '  Passwords do not match. Try again.' -ForegroundColor Red
            continue
        }
        return $p1
    }
    throw 'Password setup cancelled after 3 invalid attempts.'
}

function New-ElevationHandoffDir {
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $base = Join-Path ([IO.Path]::GetTempPath()) ("tlbx-elev-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $base -Force | Out-Null
    # Grant current user, Administrators, and SYSTEM full control so separate-account UAC can access it
    & icacls.exe $base /inheritance:r /grant:r "*$($userSid):(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" | Out-Null
    return $base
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

# Replay mode (hidden elevated child process spawned by UAC handoff)
$plainPassword = $null
$useSystemMode = $false
if (-not [string]::IsNullOrWhiteSpace($ReplayFile)) {
    if (-not (Test-Path -LiteralPath $ReplayFile -PathType Leaf)) {
        throw "Elevated replay file not found: $ReplayFile"
    }
    $replay = Get-Content -LiteralPath $ReplayFile -Raw -Encoding UTF8 | ConvertFrom-Json
    Remove-Item -LiteralPath $ReplayFile -Force -ErrorAction SilentlyContinue

    $script:LogFilePath = [string]$replay.logPath
    $Dev = [bool]$replay.dev
    $Port = [int]$replay.port
    $NoBrowser = $true
    $NonInteractive = $true
    $useSystemMode = $true
    $plainPassword = if ($replay.password) { [string]$replay.password } else { $null }
} else {
    $Channel = if ($Dev) { 'dev' } else { 'main' }
    Write-Host "tlbx installer ($Arch, channel: $Channel)" -ForegroundColor Cyan

    $isElevated = Test-IsElevated
    $interactive = (-not $NonInteractive) -and [Environment]::UserInteractive

    # 1. Choose install mode (System-wide Windows Service vs. Current User)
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

    # 3. Collect password BEFORE elevation so the elevated leg runs silently with zero second-window prompts
    $previewSettingsDir = if ($useSystemMode) { Join-Path $env:ProgramData 'tlbx' } else { Join-Path $HOME '.tlbx' }
    if ($interactive -and -not (Test-PasswordConfigured $previewSettingsDir)) {
        Write-Host ''
        Write-Host 'Configure your tlbx login password:' -ForegroundColor Cyan
        $plainPassword = Read-PlainPassword
    }

    # 4. If System-wide was chosen from a non-admin shell, hand off via hidden elevated child & stream log live
    if ($useSystemMode -and -not $isElevated) {
        Write-Host ''
        Write-Host 'Requesting Administrator privileges (UAC) for system-wide Windows Service installation...' -ForegroundColor Yellow

        $handoffDir = New-ElevationHandoffDir
        $elevatedScript = Join-Path $handoffDir 'tlbx-install-elevated.ps1'
        $replayPath = Join-Path $handoffDir 'tlbx-install-replay.json'
        $logPath = Join-Path $handoffDir 'install.log'
        New-Item -ItemType File -Path $logPath -Force | Out-Null

        $scriptBody = $MyInvocation.MyCommand.ScriptBlock.ToString()
        Set-Content -LiteralPath $elevatedScript -Value $scriptBody -Encoding UTF8
        @{
            dev      = [bool]$Dev
            port     = [int]$Port
            password = $plainPassword
            logPath  = $logPath
        } | ConvertTo-Json -Compress | Set-Content -LiteralPath $replayPath -Encoding UTF8

        $shellExe = (Get-Process -Id $PID).Path
        $argString = "-NoProfile -ExecutionPolicy Bypass -File `"$elevatedScript`" -ReplayFile `"$replayPath`""

        try {
            $child = Start-Process -FilePath $shellExe -ArgumentList $argString -Verb RunAs -WindowStyle Hidden -PassThru -ErrorAction Stop
            $linesShown = 0
            while (-not $child.HasExited) {
                Start-Sleep -Milliseconds 250
                if (Test-Path -LiteralPath $logPath) {
                    $allLines = @(Get-Content -LiteralPath $logPath -ErrorAction SilentlyContinue)
                    while ($linesShown -lt $allLines.Count) {
                        Write-Host $allLines[$linesShown]
                        $linesShown++
                    }
                }
            }
            $child.WaitForExit()
            if (Test-Path -LiteralPath $logPath) {
                $allLines = @(Get-Content -LiteralPath $logPath -ErrorAction SilentlyContinue)
                while ($linesShown -lt $allLines.Count) {
                    Write-Host $allLines[$linesShown]
                    $linesShown++
                }
            }
            if ($child.ExitCode -ne 0) {
                throw "Elevated installation failed with exit code $($child.ExitCode)."
            }
        } finally {
            Remove-Item -LiteralPath $handoffDir -Recurse -Force -ErrorAction SilentlyContinue
        }

        # Refresh PATH in the current PowerShell session and open browser in the user's desktop session
        $sysRoot = Join-Path $env:ProgramFiles 'tlbx'
        $pathEntries = ($env:PATH -split ';') | Where-Object { $_ }
        if (-not ($pathEntries | Where-Object { $_.TrimEnd('\') -ieq $sysRoot.TrimEnd('\') })) {
            $env:PATH = "$sysRoot;$env:PATH"
        }
        $installedTlbx = Join-Path $sysRoot 'tlbx.exe'
        if (-not $NoBrowser -and (Test-Path -LiteralPath $installedTlbx)) {
            & $installedTlbx open
        }
        return
    }
}

$Channel = if ($Dev) { 'dev' } else { 'main' }

try {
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
        Write-InstallLog "Downloading tlbx $tag ($AssetName)..."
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

        $setupExit = Invoke-LoggedNative -FilePath $supervisorExe -Arguments $setupArgs
        if ($setupExit -ne 0) {
            throw "tlbx setup failed with exit code $setupExit."
        }

        $targetInstallRoot = if ($useSystemMode) { Join-Path $env:ProgramFiles 'tlbx' } else { Join-Path $env:LOCALAPPDATA 'tlbx' }
        $targetSettingsDir = if ($useSystemMode) { Join-Path $env:ProgramData 'tlbx' } else { Join-Path $HOME '.tlbx' }
        $installedTlbx = Join-Path $targetInstallRoot 'tlbx.exe'

        if ($plainPassword -and (Test-Path -LiteralPath $installedTlbx) -and -not (Test-PasswordConfigured $targetSettingsDir)) {
            Write-InstallLog 'Applying configured login password...'
            $pwArgs = @('--set-password', '--settings-dir', $targetSettingsDir)
            if ($useSystemMode) { $pwArgs += '--service-mode' }
            $pwExit = Invoke-LoggedNative -FilePath $installedTlbx -Arguments $pwArgs -StdinLine $plainPassword
            if ($pwExit -ne 0) {
                throw "Failed to save password (exit code $pwExit)."
            }
            if ($useSystemMode) {
                try {
                    Restart-Service -Name 'tlbx' -ErrorAction SilentlyContinue
                    Write-InstallLog 'Restarted tlbx Windows service with configured password.'
                } catch {
                }
            }
        }

        # Refresh PATH in the current PowerShell session
        $pathEntries = ($env:PATH -split ';') | Where-Object { $_ }
        if (-not ($pathEntries | Where-Object { $_.TrimEnd('\') -ieq $targetInstallRoot.TrimEnd('\') })) {
            $env:PATH = "$targetInstallRoot;$env:PATH"
        }

        if (-not $NoBrowser -and (Test-Path -LiteralPath $installedTlbx)) {
            & $installedTlbx open
        }
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    Write-InstallLog "ERROR: $($_.Exception.Message)" 'Red'
    if ($script:LogFilePath) {
        exit 1
    }
    throw
}
