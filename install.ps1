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
    [string]$ReplayFile,
    [string]$LogFile
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Ensure TLS 1.2 (and 1.3 where available) on Windows PowerShell 5.1
try {
    $tlsProtocols = [Net.SecurityProtocolType]::Tls12
    if ([Enum]::IsDefined([Net.SecurityProtocolType], 'Tls13')) {
        $tlsProtocols = $tlsProtocols -bor [Net.SecurityProtocolType]::Tls13
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor $tlsProtocols
} catch {
}

$BuildsOrigin = 'https://builds.tlbx.ai'
$InstallerOrigin = 'https://get.tlbx.ai/install.ps1'
$Arch = if ([Environment]::Is64BitOperatingSystem) { 'win-x64' } else { 'win-x86' }
$AssetName = "mt-$Arch.zip"
$MinPasswordLength = 10
$MaxPasswordLength = 1024

$script:LogFilePath = if (-not [string]::IsNullOrWhiteSpace($LogFile)) { $LogFile } else { $null }
$script:LogWriter = $null
$script:CurrentStep = 'Initializing'
$script:TranscriptLines = [System.Collections.Generic.List[string]]::new()

function Format-Timestamp {
    return (Get-Date).ToString('HH:mm:ss')
}

function Format-ByteSize([long]$Bytes) {
    if ($Bytes -ge 1MB) { return ('{0:N1} MB' -f ($Bytes / 1MB)) }
    if ($Bytes -ge 1KB) { return ('{0:N0} KB' -f ($Bytes / 1KB)) }
    return "$Bytes B"
}

function Open-LogWriter([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return }
    Close-LogWriter
    $fs = [System.IO.FileStream]::new(
        $Path,
        [System.IO.FileMode]::Append,
        [System.IO.FileAccess]::Write,
        [System.IO.FileShare]::ReadWrite
    )
    $sw = [System.IO.StreamWriter]::new($fs, [System.Text.UTF8Encoding]::new($false))
    $sw.AutoFlush = $true
    $script:LogWriter = $sw
}

function Close-LogWriter {
    if ($null -ne $script:LogWriter) {
        try { $script:LogWriter.Dispose() } catch {}
        $script:LogWriter = $null
    }
}

function Render-StructuredLine([string]$Level, [string]$Message) {
    $color = switch ($Level) {
        'STEP' { 'Cyan' }
        'OK'   { 'Green' }
        'WARN' { 'Yellow' }
        'ERR'  { 'Red' }
        'OUT'  { 'DarkGray' }
        'HB'   { 'DarkYellow' }
        default { 'Gray' }
    }
    Write-Host $Message -ForegroundColor $color
    $script:TranscriptLines.Add($Message)
}

function Write-InstallLog {
    param(
        [string]$Message,
        [ValidateSet('INFO', 'STEP', 'OK', 'WARN', 'ERR', 'OUT', 'HB')]
        [string]$Level = 'INFO',
        [switch]$NoTimestamp
    )
    $line = if ($NoTimestamp) { $Message } else { "[$(Format-Timestamp)] $Message" }
    if ($script:LogFilePath) {
        try {
            if ($null -eq $script:LogWriter) {
                Open-LogWriter $script:LogFilePath
            }
            $script:LogWriter.WriteLine("$Level|$line")
        } catch {
        }
    } else {
        Render-StructuredLine -Level $Level -Message $line
    }
}

function Write-Step {
    param(
        [int]$Index,
        [int]$Total,
        [string]$Description
    )
    $script:CurrentStep = "[$Index/$Total] $Description"
    Write-InstallLog -Level 'STEP' -Message $script:CurrentStep
}

function Save-FailureTranscript {
    $diagPath = Join-Path ([IO.Path]::GetTempPath()) 'tlbx-install-last.log'
    try {
        [System.IO.File]::WriteAllLines($diagPath, $script:TranscriptLines, [System.Text.UTF8Encoding]::new($false))
        return $diagPath
    } catch {
        return $null
    }
}

function Invoke-LoggedNative {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [string]$StepLabel = 'Command',
        [string]$StdinLine = $null,
        [int]$TimeoutSec = 180
    )
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = ($null -ne $StdinLine)

    $quotedArgs = foreach ($arg in $Arguments) {
        if ($arg -match '[\s"]') {
            '"' + ($arg -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
        } else {
            $arg
        }
    }
    $psi.Arguments = ($quotedArgs -join ' ')

    $proc = [System.Diagnostics.Process]::new()
    $proc.StartInfo = $psi

    $queue = [System.Collections.Concurrent.ConcurrentQueue[string]]::new()
    $outTask = $null
    $errTask = $null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $lastOutputSec = 0.0
    $lastHeartbeatSec = 0.0

    try {
        if (-not $proc.Start()) {
            throw "Failed to start '$FilePath'."
        }

        if ($null -ne $StdinLine) {
            try {
                $proc.StandardInput.WriteLine($StdinLine)
                $proc.StandardInput.Flush()
            } finally {
                $proc.StandardInput.Close()
            }
        }

        $outTask = $proc.StandardOutput.ReadLineAsync()
        $errTask = $proc.StandardError.ReadLineAsync()

        while (-not $proc.HasExited -or $null -ne $outTask -or $null -ne $errTask) {
            $emitted = $false

            while ($null -ne $outTask -and $outTask.IsCompleted) {
                $line = $outTask.GetAwaiter().GetResult()
                if ($null -eq $line) {
                    $outTask = $null
                } else {
                    if (-not [string]::IsNullOrWhiteSpace($line)) {
                        Write-InstallLog -Level 'OUT' -Message "      | $line"
                        $emitted = $true
                    }
                    $outTask = $proc.StandardOutput.ReadLineAsync()
                }
            }

            while ($null -ne $errTask -and $errTask.IsCompleted) {
                $line = $errTask.GetAwaiter().GetResult()
                if ($null -eq $line) {
                    $errTask = $null
                } else {
                    if (-not [string]::IsNullOrWhiteSpace($line)) {
                        Write-InstallLog -Level 'OUT' -Message "      | $line"
                        $emitted = $true
                    }
                    $errTask = $proc.StandardError.ReadLineAsync()
                }
            }

            if ($emitted) {
                $lastOutputSec = $sw.Elapsed.TotalSeconds
                $lastHeartbeatSec = $lastOutputSec
            }

            if (-not $proc.HasExited) {
                $elapsed = $sw.Elapsed.TotalSeconds
                if ($elapsed -ge $TimeoutSec) {
                    try { $proc.Kill() } catch {}
                    throw "$StepLabel timed out after ${TimeoutSec}s."
                }
                if (($elapsed - $lastOutputSec) -ge 8 -and ($elapsed - $lastHeartbeatSec) -ge 8) {
                    Write-InstallLog -Level 'HB' -Message ("      ... still running: $StepLabel ({0:N0}s elapsed)" -f $elapsed)
                    $lastHeartbeatSec = $elapsed
                }
                Start-Sleep -Milliseconds 100
            } elseif ($null -ne $outTask -or $null -ne $errTask) {
                Start-Sleep -Milliseconds 25
            }
        }

        $proc.WaitForExit()
        return $proc.ExitCode
    } finally {
        $proc.Dispose()
    }
}

function Invoke-HttpGetString {
    param(
        [string]$Uri,
        [int]$TimeoutMs = 30000,
        [int]$MaxAttempts = 3
    )
    $lastError = $null
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            $req = [System.Net.HttpWebRequest]::Create($Uri)
            $req.Method = 'GET'
            $req.AllowAutoRedirect = $false
            $req.Timeout = $TimeoutMs
            $req.ReadWriteTimeout = $TimeoutMs
            $req.UserAgent = "tlbx-installer-windows/$Arch"
            $resp = [System.Net.HttpWebResponse]$req.GetResponse()
            try {
                if ([int]$resp.StatusCode -lt 200 -or [int]$resp.StatusCode -ge 300) {
                    throw "Unexpected HTTP $([int]$resp.StatusCode) from $Uri"
                }
                $sr = [System.IO.StreamReader]::new($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
                try {
                    return $sr.ReadToEnd()
                } finally {
                    $sr.Dispose()
                }
            } finally {
                $resp.Dispose()
            }
        } catch {
            $lastError = $_
            if ($attempt -lt $MaxAttempts) {
                Write-InstallLog -Level 'WARN' -Message "      Request failed (attempt $attempt/$MaxAttempts): $($_.Exception.Message). Retrying in 2s..."
                Start-Sleep -Seconds 2
            }
        }
    }
    throw "Failed to fetch $Uri after $MaxAttempts attempts: $($lastError.Exception.Message)"
}

function Invoke-HttpDownloadFile {
    param(
        [string]$Uri,
        [string]$DestinationPath,
        [long]$ExpectedBytes = 0,
        [int]$ConnectTimeoutMs = 30000,
        [int]$ReadTimeoutMs = 60000,
        [int]$MaxAttempts = 3
    )
    $lastError = $null
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        $partPath = "$DestinationPath.part"
        try {
            if (Test-Path -LiteralPath $partPath) {
                Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            }

            $req = [System.Net.HttpWebRequest]::Create($Uri)
            $req.Method = 'GET'
            $req.AllowAutoRedirect = $false
            $req.Timeout = $ConnectTimeoutMs
            $req.ReadWriteTimeout = $ReadTimeoutMs
            $req.UserAgent = "tlbx-installer-windows/$Arch"

            $resp = [System.Net.HttpWebResponse]$req.GetResponse()
            try {
                if ([int]$resp.StatusCode -lt 200 -or [int]$resp.StatusCode -ge 300) {
                    throw "Unexpected HTTP $([int]$resp.StatusCode) downloading $Uri"
                }
                $totalBytes = if ($resp.ContentLength -gt 0) { [long]$resp.ContentLength } else { $ExpectedBytes }
                $inStream = $resp.GetResponseStream()
                $outStream = [System.IO.File]::Create($partPath)
                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                $buffer = New-Object byte[] 65536
                [long]$downloaded = 0
                $lastReportSec = 0.0
                $lastPctBucket = -1

                try {
                    while (($read = $inStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        $outStream.Write($buffer, 0, $read)
                        $downloaded += $read
                        $elapsed = $sw.Elapsed.TotalSeconds
                        $pct = if ($totalBytes -gt 0) { [int][Math]::Floor(($downloaded * 100.0) / $totalBytes) } else { -1 }
                        $pctBucket = if ($pct -ge 0) { [int][Math]::Floor($pct / 10) } else { -1 }

                        if (($elapsed - $lastReportSec) -ge 2.0 -or ($pctBucket -gt $lastPctBucket -and $pctBucket -gt 0)) {
                            $speed = if ($elapsed -gt 0.1) { Format-ByteSize ([long]($downloaded / $elapsed)) } else { '...' }
                            if ($totalBytes -gt 0) {
                                Write-InstallLog -Level 'INFO' -Message ("      Download progress: {0}% ({1} / {2}, {3}/s)" -f $pct, (Format-ByteSize $downloaded), (Format-ByteSize $totalBytes), $speed)
                            } else {
                                Write-InstallLog -Level 'INFO' -Message ("      Download progress: {0} ({1}/s)" -f (Format-ByteSize $downloaded), $speed)
                            }
                            $lastReportSec = $elapsed
                            $lastPctBucket = $pctBucket
                        }
                    }
                    $outStream.Flush()
                } finally {
                    $outStream.Dispose()
                    $inStream.Dispose()
                }

                Move-Item -LiteralPath $partPath -Destination $DestinationPath -Force
                $elapsedTotal = [Math]::Max(0.1, $sw.Elapsed.TotalSeconds)
                Write-InstallLog -Level 'OK' -Message ("      Download complete ({0} in {1:N1}s, {2}/s)" -f (Format-ByteSize $downloaded), $elapsedTotal, (Format-ByteSize ([long]($downloaded / $elapsedTotal))))
                return
            } finally {
                $resp.Dispose()
            }
        } catch {
            $lastError = $_
            if (Test-Path -LiteralPath $partPath) {
                Remove-Item -LiteralPath $partPath -Force -ErrorAction SilentlyContinue
            }
            if ($attempt -lt $MaxAttempts) {
                Write-InstallLog -Level 'WARN' -Message "      Download interrupted (attempt $attempt/$MaxAttempts): $($_.Exception.Message). Retrying in 2s..."
                Start-Sleep -Seconds 2
            }
        }
    }
    throw "Download failed after $MaxAttempts attempts: $($lastError.Exception.Message)"
}

function Expand-ArchiveFast {
    param(
        [string]$ZipPath,
        [string]$DestinationPath
    )
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    if (Test-Path -LiteralPath $DestinationPath) {
        Remove-Item -LiteralPath $DestinationPath -Recurse -Force
    }
    New-Item -ItemType Directory -Path $DestinationPath -Force | Out-Null
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop
        [System.IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $DestinationPath)
    } catch {
        Write-InstallLog -Level 'WARN' -Message "      Fast unzip unavailable ($($_.Exception.Message)); falling back to Expand-Archive..."
        Expand-Archive -LiteralPath $ZipPath -DestinationPath $DestinationPath -Force
    }
    $fileCount = @(Get-ChildItem -LiteralPath $DestinationPath -Recurse -File -ErrorAction SilentlyContinue).Count
    Write-InstallLog -Level 'OK' -Message ("      Extracted {0} files in {1:N1}s" -f $fileCount, $sw.Elapsed.TotalSeconds)
}

function Restart-TlbxWindowsService {
    param(
        [string]$ServiceName = 'tlbx',
        [int]$TimeoutSec = 30
    )
    Write-InstallLog -Level 'INFO' -Message "      Restarting Windows service '$ServiceName' (timeout ${TimeoutSec}s)..."
    try {
        $svc = Get-Service -Name $ServiceName -ErrorAction Stop
        $timeout = [TimeSpan]::FromSeconds($TimeoutSec)
        if ($svc.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
            $svc.Stop()
            $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, $timeout)
        }
        $svc.Start()
        $svc.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, $timeout)
        Write-InstallLog -Level 'OK' -Message "      Windows service '$ServiceName' is Running."
    } catch {
        Write-InstallLog -Level 'WARN' -Message "      Service restart warning: $($_.Exception.Message)"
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
        $sec1 = Read-Host "New password (min $MinPasswordLength chars)" -AsSecureString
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
        if ([string]::IsNullOrEmpty($p1) -or $p1.Length -lt $MinPasswordLength -or $p1.Length -gt $MaxPasswordLength) {
            Write-Host "  Password must be between $MinPasswordLength and $MaxPasswordLength characters." -ForegroundColor Red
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

function Get-SelfScriptContent {
    if ($null -ne $MyInvocation.MyCommand -and $null -ne $MyInvocation.MyCommand.ScriptBlock) {
        $text = $MyInvocation.MyCommand.ScriptBlock.ToString()
        if (-not [string]::IsNullOrWhiteSpace($text)) { return $text }
    }
    if (-not [string]::IsNullOrWhiteSpace($PSCommandPath) -and (Test-Path -LiteralPath $PSCommandPath -PathType Leaf)) {
        return Get-Content -LiteralPath $PSCommandPath -Raw -Encoding UTF8
    }
    return Invoke-HttpGetString -Uri $InstallerOrigin -TimeoutMs 30000 -MaxAttempts 2
}

function New-ElevationHandoffDir {
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $base = Join-Path ([IO.Path]::GetTempPath()) ("tlbx-elev-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $base -Force | Out-Null
    # Grant current user, Administrators, and SYSTEM full control so separate-account UAC can access it
    & icacls.exe $base /inheritance:r /grant:r "*$($userSid):(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" | Out-Null
    return $base
}

function Read-StreamedLogLines {
    param(
        [System.IO.StreamReader]$Reader
    )
    $count = 0
    while ($null -ne ($raw = $Reader.ReadLine())) {
        if ($raw -match '^(INFO|STEP|OK|WARN|ERR|OUT|HB)\|(.*)$') {
            $lvl = $Matches[1]
            $msg = $Matches[2]
            if ($lvl -eq 'STEP') { $script:CurrentStep = $msg }
            Render-StructuredLine -Level $lvl -Message $msg
        } elseif (-not [string]::IsNullOrWhiteSpace($raw)) {
            Render-StructuredLine -Level 'INFO' -Message $raw
        }
        $count++
    }
    return $count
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
    try {
        if ($script:LogFilePath) {
            Open-LogWriter $script:LogFilePath
        }
        Write-InstallLog -Level 'INFO' -Message "Elevated installer worker started (PID $PID, PowerShell $($PSVersionTable.PSVersion))."
        if (-not (Test-Path -LiteralPath $ReplayFile -PathType Leaf)) {
            throw "Elevated replay file not found: $ReplayFile"
        }
        $replay = Get-Content -LiteralPath $ReplayFile -Raw -Encoding UTF8 | ConvertFrom-Json
        Remove-Item -LiteralPath $ReplayFile -Force -ErrorAction SilentlyContinue

        if (-not $script:LogFilePath -and $replay.logPath) {
            $script:LogFilePath = [string]$replay.logPath
            Open-LogWriter $script:LogFilePath
        }
        $Dev = [bool]$replay.dev
        $Port = [int]$replay.port
        $NoBrowser = $true
        $NonInteractive = $true
        $useSystemMode = $true
        $plainPassword = if ($replay.password) { [string]$replay.password } else { $null }
    } catch {
        Write-InstallLog -Level 'ERR' -Message "ERROR during elevated startup: $($_.Exception.Message)"
        Close-LogWriter
        exit 1
    }
} else {
    $Channel = if ($Dev) { 'dev' } else { 'main' }
    Write-InstallLog -Level 'STEP' -Message "tlbx Windows Installer ($Arch, channel: $Channel, PowerShell $($PSVersionTable.PSVersion))"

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

    $modeLabel = if ($useSystemMode) { 'System-wide Windows Service' } else { 'Current user' }
    Write-InstallLog -Level 'INFO' -Message "Selected: $modeLabel | Port: $Port | Channel: $Channel | Admin: $isElevated"

    # 4. If System-wide was chosen from a non-admin shell, hand off via hidden elevated child & stream output live
    if ($useSystemMode -and -not $isElevated) {
        Write-Host ''
        $script:CurrentStep = 'UAC elevation'
        Write-InstallLog -Level 'WARN' -Message '[UAC] Requesting Administrator privileges — approve the Windows UAC prompt (check taskbar if behind window)...'

        $handoffDir = New-ElevationHandoffDir
        $elevatedScript = Join-Path $handoffDir 'tlbx-install-elevated.ps1'
        $replayPath = Join-Path $handoffDir 'tlbx-install-replay.json'
        $logPath = Join-Path $handoffDir 'install.log'
        New-Item -ItemType File -Path $logPath -Force | Out-Null

        $scriptBody = Get-SelfScriptContent
        [System.IO.File]::WriteAllText($elevatedScript, $scriptBody, [System.Text.UTF8Encoding]::new($false))
        $replayJson = @{
            dev      = [bool]$Dev
            port     = [int]$Port
            password = $plainPassword
            logPath  = $logPath
        } | ConvertTo-Json -Compress
        [System.IO.File]::WriteAllText($replayPath, $replayJson, [System.Text.UTF8Encoding]::new($false))

        $shellExe = (Get-Process -Id $PID).Path
        $argString = "-NoProfile -ExecutionPolicy Bypass -File `"$elevatedScript`" -ReplayFile `"$replayPath`" -LogFile `"$logPath`""

        $readStream = $null
        $reader = $null
        try {
            try {
                $child = Start-Process -FilePath $shellExe -ArgumentList $argString -Verb RunAs -WindowStyle Hidden -PassThru -ErrorAction Stop
            } catch [System.ComponentModel.Win32Exception] {
                if ($_.Exception.NativeErrorCode -eq 1223) {
                    Write-InstallLog -Level 'WARN' -Message 'UAC elevation was cancelled by user.'
                    Write-InstallLog -Level 'INFO' -Message 'Tip: Re-run and choose [2] Current user only to install without Administrator privileges.'
                    return
                }
                throw
            }

            Write-InstallLog -Level 'OK' -Message "[UAC] Approved (elevated PID $($child.Id)). Streaming elevated installation into this console..."

            $readStream = [System.IO.FileStream]::new(
                $logPath,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::Read,
                [System.IO.FileShare]::ReadWrite
            )
            $reader = [System.IO.StreamReader]::new($readStream, [System.Text.Encoding]::UTF8)

            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            $lastActivitySec = 0.0
            $lastHeartbeatSec = 0.0
            $totalLines = 0

            while (-not $child.HasExited) {
                $n = Read-StreamedLogLines -Reader $reader
                if ($n -gt 0) {
                    $totalLines += $n
                    $lastActivitySec = $sw.Elapsed.TotalSeconds
                    $lastHeartbeatSec = $lastActivitySec
                } else {
                    $elapsed = $sw.Elapsed.TotalSeconds
                    if (($elapsed - $lastActivitySec) -ge 8 -and ($elapsed - $lastHeartbeatSec) -ge 8) {
                        if ($totalLines -eq 0) {
                            Write-InstallLog -Level 'HB' -Message ("      ... waiting for elevated PowerShell to start ({0:N0}s elapsed; antivirus may be scanning)..." -f $elapsed)
                        } else {
                            Write-InstallLog -Level 'HB' -Message ("      ... still running: $($script:CurrentStep) ({0:N0}s elapsed)" -f $elapsed)
                        }
                        $lastHeartbeatSec = $elapsed
                    }
                }
                Start-Sleep -Milliseconds 100
            }

            $child.WaitForExit()
            Start-Sleep -Milliseconds 150
            $null = Read-StreamedLogLines -Reader $reader

            if ($child.ExitCode -ne 0) {
                $diagLog = Save-FailureTranscript
                Write-InstallLog -Level 'ERR' -Message "Elevated installation failed during '$($script:CurrentStep)' (exit code $($child.ExitCode))."
                if ($diagLog) {
                    Write-InstallLog -Level 'WARN' -Message "Full installation log saved to: $diagLog"
                }
                throw "Elevated installation failed with exit code $($child.ExitCode)."
            }
        } finally {
            if ($null -ne $reader) { try { $reader.Dispose() } catch {} }
            if ($null -ne $readStream) { try { $readStream.Dispose() } catch {} }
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
            Write-InstallLog -Level 'STEP' -Message '[7/7] Opening tlbx in browser...'
            & $installedTlbx open
        }
        Write-InstallLog -Level 'OK' -Message "Installation complete! tlbx is ready on port $Port."
        return
    }
}

$Channel = if ($Dev) { 'dev' } else { 'main' }
$totalSteps = 7

try {
    $catalogUrl = "$BuildsOrigin/v1/channels/$Channel/releases.json"
    Write-Step -Index 1 -Total $totalSteps -Description "Checking release catalog ($Channel)..."
    $catalogRaw = Invoke-HttpGetString -Uri $catalogUrl -TimeoutMs 30000 -MaxAttempts 3
    $releases = $catalogRaw | ConvertFrom-Json
    $release = @($releases) | Where-Object {
        @($_.assets | Where-Object { $_.name -ceq $AssetName }).Count -eq 1
    } | Select-Object -First 1

    if (-not $release) {
        throw "No release found for $AssetName on channel '$Channel'."
    }

    $asset = @($release.assets | Where-Object { $_.name -ceq $AssetName })[0]
    $tag = [string]$release.tag_name
    $expectedSha = ([string]$asset.digest) -replace '^sha256:', ''
    $assetSize = if ($asset.size) { [long]$asset.size } else { 0 }
    if ($expectedSha -notmatch '^[0-9a-fA-F]{64}$') {
        throw "Catalog entry for $tag is missing a valid SHA256 digest."
    }

    $sizeNote = if ($assetSize -gt 0) { ", $(Format-ByteSize $assetSize)" } else { '' }
    Write-InstallLog -Level 'OK' -Message "      Found tlbx $tag ($AssetName$sizeNote)"

    $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("tlbx-bootstrap-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
    try {
        $zipPath = Join-Path $tempDir $AssetName
        $extractDir = Join-Path $tempDir 'payload'

        Write-Step -Index 2 -Total $totalSteps -Description "Downloading tlbx $tag ($AssetName$sizeNote)..."
        Invoke-HttpDownloadFile -Uri ([string]$asset.browser_download_url) -DestinationPath $zipPath -ExpectedBytes $assetSize

        Write-Step -Index 3 -Total $totalSteps -Description 'Verifying SHA-256 checksum...'
        $actualSha = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
        if ($actualSha -ine $expectedSha) {
            throw "SHA256 verification failed for $AssetName (expected $expectedSha, got $actualSha)."
        }
        Write-InstallLog -Level 'OK' -Message "      SHA-256 verified ($($actualSha.Substring(0, 12).ToLowerInvariant())...)"

        Write-Step -Index 4 -Total $totalSteps -Description 'Extracting release archive...'
        Expand-ArchiveFast -ZipPath $zipPath -DestinationPath $extractDir
        $supervisorExe = Join-Path $extractDir 'tlbx.exe'
        if (-not (Test-Path -LiteralPath $supervisorExe)) {
            throw "Downloaded archive $AssetName does not contain tlbx.exe."
        }

        $modeDesc = if ($useSystemMode) { 'system service' } else { 'current user' }
        Write-Step -Index 5 -Total $totalSteps -Description "Running tlbx setup ($modeDesc, port $Port)..."
        $setupArgs = @('setup', '--from-dir', $extractDir, '--port', "$Port", '--no-browser')
        if ($useSystemMode) { $setupArgs += '--system' } else { $setupArgs += '--user' }

        $setupSw = [System.Diagnostics.Stopwatch]::StartNew()
        $setupExit = Invoke-LoggedNative -FilePath $supervisorExe -Arguments $setupArgs -StepLabel 'tlbx setup' -TimeoutSec 180
        if ($setupExit -ne 0) {
            throw "tlbx setup failed with exit code $setupExit."
        }
        Write-InstallLog -Level 'OK' -Message ("      tlbx setup completed in {0:N1}s." -f $setupSw.Elapsed.TotalSeconds)

        $targetInstallRoot = if ($useSystemMode) { Join-Path $env:ProgramFiles 'tlbx' } else { Join-Path $env:LOCALAPPDATA 'tlbx' }
        $targetSettingsDir = if ($useSystemMode) { Join-Path $env:ProgramData 'tlbx' } else { Join-Path $HOME '.tlbx' }
        $installedTlbx = Join-Path $targetInstallRoot 'tlbx.exe'

        Write-Step -Index 6 -Total $totalSteps -Description 'Finalizing authentication and service state...'
        if ($plainPassword -and (Test-Path -LiteralPath $installedTlbx) -and -not (Test-PasswordConfigured $targetSettingsDir)) {
            Write-InstallLog -Level 'INFO' -Message '      Applying configured login password...'
            $pwArgs = @('--set-password', '--settings-dir', $targetSettingsDir)
            if ($useSystemMode) { $pwArgs += '--service-mode' }
            $pwExit = Invoke-LoggedNative -FilePath $installedTlbx -Arguments $pwArgs -StepLabel 'tlbx --set-password' -StdinLine $plainPassword -TimeoutSec 30
            if ($pwExit -ne 0) {
                throw "Failed to save password (exit code $pwExit)."
            }
            if ($useSystemMode) {
                Restart-TlbxWindowsService -ServiceName 'tlbx' -TimeoutSec 30
            }
        } else {
            Write-InstallLog -Level 'INFO' -Message '      Existing password configuration preserved.'
        }

        # Refresh PATH in the current PowerShell session
        $pathEntries = ($env:PATH -split ';') | Where-Object { $_ }
        if (-not ($pathEntries | Where-Object { $_.TrimEnd('\') -ieq $targetInstallRoot.TrimEnd('\') })) {
            $env:PATH = "$targetInstallRoot;$env:PATH"
        }

        if (-not $script:LogFilePath) {
            if (-not $NoBrowser -and (Test-Path -LiteralPath $installedTlbx)) {
                Write-Step -Index 7 -Total $totalSteps -Description 'Opening tlbx in browser...'
                & $installedTlbx open
            } else {
                Write-Step -Index 7 -Total $totalSteps -Description 'Installation finalized.'
            }
            Write-InstallLog -Level 'OK' -Message "Installation complete! tlbx $tag is ready on port $Port."
        } else {
            Write-InstallLog -Level 'OK' -Message "Elevated installation steps complete for tlbx $tag."
        }
    } finally {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} catch {
    Write-InstallLog -Level 'ERR' -Message "ERROR during '$($script:CurrentStep)': $($_.Exception.Message)"
    if ($script:LogFilePath) {
        Close-LogWriter
        exit 1
    }
    $diagLog = Save-FailureTranscript
    if ($diagLog) {
        Write-InstallLog -Level 'WARN' -Message "Full installation log saved to: $diagLog"
    }
    throw
} finally {
    Close-LogWriter
}
