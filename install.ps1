# Windows PowerShell 5.1 / PowerShell 7
# irm https://get.tlbx.ai/install.ps1 | iex
# & ([scriptblock]::Create((irm https://get.tlbx.ai/install.ps1))) -Dev
param(
    [switch]$Dev, [int]$Port, [switch]$SystemMode, [switch]$UserMode,
    [switch]$NoBrowser, [switch]$NonInteractive, [switch]$Uninstall,
    [SecureString]$Password, [string]$LogFile,
    # Opt-in Corporate Mode (default OFF): writes OS-enforced enterprise policy to HKLM\SOFTWARE\Policies\tlbx
    [switch]$CorporateMode,
    [ValidateSet('airgapped','workstation-ai','selfhosted-link','agentic-lab','break-glass')]
    [string]$CorporateProfile = 'workstation-ai',
    [string]$OrganizationName = '',
    [string]$LinkServerUrl = '',
    [string]$OidcIssuerUrl = '',
    [string]$OidcClientId = '',
    # Internal parameters for the elevated worker. No password or replay file on disk.
    [string]$PasswordHash, [object]$WorkerStream
)

# Limit preferences, helper functions and transient secrets to this invocation, including iex.
& {
param($PortSpecified)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($ExecutionContext.SessionState.LanguageMode -ne 'FullLanguage') {
    throw 'tlbx setup requires FullLanguage PowerShell. Ask your administrator for an approved installer.'
}
$state = @{ Step = 'Initializing'; Finished = $false; Lines = [Collections.Generic.List[string]]::new() }
$BuildsOrigin = 'https://builds.tlbx.ai'
$Channel = if ($Dev) { 'dev' } else { 'main' }
$Arch = if ([Environment]::Is64BitOperatingSystem) { 'win-x64' } else { 'win-x86' }
$AssetName = "mt-$Arch.zip"
$utf8 = [Text.UTF8Encoding]::new($false)
$totalSteps = 9

function Format-ByteSize([long]$Bytes) {
    if ($Bytes -ge 1MB) { return ('{0:N1} MB' -f ($Bytes / 1MB)) }
    if ($Bytes -ge 1KB) { return ('{0:N0} KB' -f ($Bytes / 1KB)) }
    return "$Bytes B"
}

function Render-StructuredLine([string]$Level, [string]$Message) {
    if ($Level -eq 'STEP') { $state.Step = $Message -replace '^\[\d\d:\d\d:\d\d\] ', '' }
    if ($WorkerStream) { $WorkerStream.WriteLine("$Level|$Message"); return }
    $color = switch ($Level) {
        STEP { 'Cyan' }
        OK { 'Green' }
        WARN { 'Yellow' }
        ERR { 'Red' }
        HB { 'DarkYellow' }
        default { 'Gray' }
    }
    $state.Lines.Add($Message)
    Write-Host $Message -ForegroundColor $color
    if ($LogFile) {
        try { [IO.File]::AppendAllText($LogFile, "$Message`r`n", $utf8) }
        catch { Write-Warning "Cannot append to log '$LogFile': $($_.Exception.Message)" }
    }
}

function Write-InstallLog([string]$Message, [string]$Level = 'INFO') {
    Render-StructuredLine $Level "[$(Get-Date -Format HH:mm:ss)] $Message"
}

function Write-Step([int]$Index, [string]$Description) {
    Write-InstallLog "[$Index/$totalSteps] $Description" STEP
}

function Save-FailureTranscript {
    $name = "tlbx-install-$(Get-Date -Format yyyyMMdd-HHmmss)-$PID.log"
    foreach ($base in @($env:TEMP, [Environment]::GetFolderPath('LocalApplicationData'), $HOME)) {
        if (-not $base) { continue }
        try {
            $path = [IO.Path]::Combine($base, $name)
            [IO.File]::WriteAllLines($path, $state.Lines, $utf8)
            return $path
        } catch {}
    }
}

function New-WorkDirectory {
    foreach ($base in @($env:TEMP, [Environment]::GetFolderPath('LocalApplicationData'))) {
        if (-not $base -or $base -notmatch '^[A-Za-z]:\\') { continue }
        try {
            $dir = [IO.Path]::Combine($base, 'tlbx-' + [Guid]::NewGuid().ToString('N'))
            [IO.Directory]::CreateDirectory($dir) | Out-Null
            return $dir
        } catch { Write-InstallLog "Cannot use '$base': $($_.Exception.Message)" WARN }
    }
    throw 'Set TEMP to a writable local folder with free space.'
}

function Invoke-FileOperation([scriptblock]$Action) {
    for ($i = 1; ; $i++) {
        try { & $Action; return }
        catch {
            $cause = $_.Exception.GetBaseException()
            if ($i -ge 5 -or $cause -is [IO.InvalidDataException] -or
                ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -in @(193, 216, 577, 1260))) { throw }
            Write-InstallLog "File unavailable (attempt $i/5). Waiting for scans or locks: $($_.Exception.Message)" WARN
            Start-Sleep -Seconds $i
        }
    }
}

function Invoke-LoggedNative {
    param([string]$FilePath, [string[]]$Arguments, [string]$StepLabel = 'Command',
          [string]$StdinLine, [int]$TimeoutSec = 300)
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $FilePath
    $psi.WorkingDirectory = [IO.Path]::GetDirectoryName($FilePath)
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $quoted = foreach ($arg in $Arguments) {
        '"' + ($arg -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
    }
    $psi.Arguments = $quoted -join ' '
    $proc = [Diagnostics.Process]::new()
    $proc.StartInfo = $psi
    $started = $false
    try {
        Invoke-FileOperation { if (-not $proc.Start()) { throw "Cannot start $FilePath" } }
        $started = $true
        $streams = @($proc.StandardOutput, $proc.StandardError)
        $reads = @($streams[0].ReadLineAsync(), $streams[1].ReadLineAsync())
        if ($PSBoundParameters.ContainsKey('StdinLine')) {
            $bytes = $utf8.GetBytes("$StdinLine`n")
            $proc.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
        }
        $proc.StandardInput.Close()
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $last = 0
        $exited = $null
        while ($true) {
            $active = $false
            for ($i = 0; $i -lt 2; $i++) {
                if ($null -eq $reads[$i] -or -not $reads[$i].IsCompleted) { continue }
                $line = $reads[$i].GetAwaiter().GetResult()
                if ($null -eq $line) { $reads[$i] = $null; continue }
                $active = $true
                if ($line) {
                    Write-InstallLog "  | $line" OUT
                    $last = $sw.Elapsed.TotalSeconds
                }
                $reads[$i] = $streams[$i].ReadLineAsync()
            }
            $elapsed = $sw.Elapsed.TotalSeconds
            if ($proc.HasExited) {
                # A detached user supervisor may still own both inherited handles.
                if ($null -eq $exited) { $exited = $elapsed }
                if ((!$reads[0] -and !$reads[1]) -or (!$active -and $elapsed - $exited -gt 1)) { break }
            }
            if ($elapsed -ge $TimeoutSec) { throw "$StepLabel timed out after $TimeoutSec seconds." }
            if ($elapsed - $last -ge 8) {
                Write-InstallLog "$($state.Step) - $StepLabel still running ($([int]$elapsed)s)" HB
                $last = $elapsed
            }
            if (!$active) { Start-Sleep -Milliseconds 60 }
        }
        return $proc.ExitCode
    } finally {
        if ($started -and !$proc.HasExited) { try { $proc.Kill() } catch {} }
        $proc.Dispose()
    }
}

function Wait-Transfer($Task, [int]$TimeoutSec) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $next = 8
    while (!$Task.IsCompleted) {
        if ($timer.Elapsed.TotalSeconds -ge $TimeoutSec) { throw "Network stalled for $TimeoutSec seconds." }
        if ($timer.Elapsed.TotalSeconds -ge $next) {
            Write-InstallLog "$($state.Step) - waiting for network ($next s)" HB
            $next += 8
        }
        $null = ([IAsyncResult]$Task).AsyncWaitHandle.WaitOne(200)
    }
    return $Task.GetAwaiter().GetResult()
}

function Invoke-Download([string]$Uri, [string]$Destination, [long]$Size = 0) {
    $part = "$Destination.part"
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        $resp = $null
        $output = $null
        $req = [Net.HttpWebRequest]::Create($Uri)
        $req.AllowAutoRedirect = $false
        $req.UserAgent = "tlbx-installer/$Arch"
        $req.Timeout = 30000
        $req.ReadWriteTimeout = 60000
        if ($PSVersionTable.PSVersion.Major -eq 5) {
            $req.Proxy = [Net.WebRequest]::GetSystemWebProxy()
            $req.Proxy.Credentials = [Net.CredentialCache]::DefaultNetworkCredentials
        }
        try {
            $resp = Wait-Transfer $req.GetResponseAsync() 30
            if ([int]$resp.StatusCode -ne 200 -or $resp.ContentType -match 'text/html') {
                throw "Unexpected HTTP $([int]$resp.StatusCode) ($($resp.ContentType)). Check redirects and captive portal."
            }
            if ($Size -and $resp.ContentLength -gt 0 -and $resp.ContentLength -ne $Size) { throw 'Incorrect Content-Length.' }
            $limit = if ($Size) { $Size } else { 32MB }
            $inputStream = $resp.GetResponseStream()
            $output = [IO.File]::Create($part)
            $buffer = [byte[]]::new(131072)
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $last = 0
            while (($n = Wait-Transfer ($inputStream.ReadAsync($buffer, 0, $buffer.Length)) 60) -gt 0) {
                if ($sw.Elapsed.TotalMinutes -gt 15 -or $output.Length + $n -gt $limit) { throw 'Download exceeded time or size limit.' }
                $output.Write($buffer, 0, $n)
                if ($sw.Elapsed.TotalSeconds - $last -ge 2) {
                    Write-InstallLog "Received $(Format-ByteSize $output.Length) of $(Format-ByteSize $resp.ContentLength)"
                    $last = $sw.Elapsed.TotalSeconds
                }
            }
            if (!$output.Length -or ($Size -and $output.Length -ne $Size) -or
                ($resp.ContentLength -ge 0 -and $output.Length -ne $resp.ContentLength)) { throw 'Incomplete download.' }
            Write-InstallLog "Received $(Format-ByteSize $output.Length)" OK
            $output.Dispose()
            Invoke-FileOperation { [IO.File]::Move($part, $Destination) }
            return
        } catch {
            if ($attempt -eq 3) { throw }
            Write-InstallLog "Download attempt $attempt/3 failed: $($_.Exception.GetBaseException().Message). Retrying..." WARN
            Start-Sleep -Seconds 2
        } finally {
            $req.Abort()
            if ($output) { $output.Dispose() }
            if ($resp) { $resp.Dispose() }
            [IO.File]::Delete($part)
        }
    }
}

function Test-IsElevated {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    try { return ([Security.Principal.WindowsPrincipal]::new($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
    finally { $id.Dispose() }
}

function Test-PasswordConfigured([string[]]$Directories) {
    foreach ($dir in $Directories) {
        $file = [IO.Path]::Combine($dir, 'secrets.bin')
        if (!(Test-Path -LiteralPath $file)) { continue }
        try {
            $data = [IO.File]::ReadAllText($file) | ConvertFrom-Json
            if (!$data -or $data -isnot [pscustomobject]) { throw 'Invalid secret store.' }
            $key = $data.PSObject.Properties['midterm.password_hash']
            if ($key -and $key.Value) { return $true }
            # Migration never replaces an existing store with a legacy one.
            if ($dir -eq $Directories[0]) { return $false }
            throw 'Legacy store has no password. Back it up before migration.'
        } catch { throw "Cannot inspect '$file'. Check permissions or restore your secret store before reinstalling." }
    }
    return $false
}

function Get-PasswordHash([SecureString]$Secret, [SecureString]$Confirm) {
    if (!$Secret -or $Secret.Length -lt 10 -or $Secret.Length -gt 1024) { throw 'Use 10 to 1024 characters.' }
    $marshal = [Runtime.InteropServices.Marshal]
    $first = $marshal::SecureStringToBSTR($Secret)
    try {
        $plain = $marshal::PtrToStringBSTR($first)
        if ($PSBoundParameters.ContainsKey('Confirm')) {
            if ($null -eq $Confirm) { throw 'Input cancelled.' }
            $second = $marshal::SecureStringToBSTR($Confirm)
            try {
                if (![string]::Equals($plain, $marshal::PtrToStringBSTR($second), [StringComparison]::Ordinal)) { throw 'Passwords do not match.' }
            } finally { $marshal::ZeroFreeBSTR($second) }
        }
        $kdf = [Security.Cryptography.Rfc2898DeriveBytes]::new($plain, 32, 600000, [Security.Cryptography.HashAlgorithmName]::SHA256)
        try { return '$PBKDF2$600000$' + [Convert]::ToBase64String($kdf.Salt) + '$' + [Convert]::ToBase64String($kdf.GetBytes(32)) }
        finally { $kdf.Dispose() }
    } finally { $marshal::ZeroFreeBSTR($first) }
}

function Read-LoginHash {
    for ($i = 1; $i -le 3; $i++) {
        $first = Read-Host 'New login password (10-1024 characters)' -AsSecureString
        if ($null -eq $first) { throw 'Password input cancelled.' }
        $second = Read-Host 'Confirm password' -AsSecureString
        if ($null -eq $second) { throw 'Password input cancelled.' }
        try { return Get-PasswordHash $first $second }
        catch { Write-InstallLog $_.Exception.Message WARN }
        finally { $first.Dispose(); $second.Dispose() }
    }
    throw 'Password setup cancelled after 3 attempts.'
}

function Get-SelfScriptContent {
    # Function MyInvocation points to this helper. Walk its AST to the file/iex root.
    $ast = (${function:Get-SelfScriptContent}).Ast
    while ($null -ne $ast.Parent) { $ast = $ast.Parent }
    return $ast.Extent.Text
}

function New-WorkerPipe($Name) {
    $acl = [IO.Pipes.PipeSecurity]::new()
    foreach ($sid in @('S-1-5-32-544', 'S-1-5-18')) {
        $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid), 'ReadWrite', 'Allow'))
    }
    if ($PSVersionTable.PSVersion.Major -ge 7) {
        return [IO.Pipes.NamedPipeServerStreamAcl]::Create($Name, 'InOut', 1, 'Byte', 'Asynchronous', 65536, 65536, $acl)
    }
    return [IO.Pipes.NamedPipeServerStream]::new($Name, 'InOut', 1, 'Byte', 'Asynchronous', 65536, 65536, $acl)
}

function Invoke-ElevatedSetup {
    $name = 'tlbx-' + [Guid]::NewGuid().ToString('N')
    $packet = @{
        body = Get-SelfScriptContent
        dev = [bool]$Dev
        port = $Port
        hash = $PasswordHash
        corp = [bool]$CorporateMode
        corpProfile = $CorporateProfile
        orgName = $OrganizationName
        linkUrl = $LinkServerUrl
        oidcIssuer = $OidcIssuerUrl
        oidcClient = $OidcClientId
    } | ConvertTo-Json -Compress
    $bytes = $utf8.GetBytes($packet)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [Convert]::ToBase64String($sha.ComputeHash($bytes)) } finally { $sha.Dispose() }
    # Bind the payload to this UAC request. Never run a mutable script from the caller's TEMP.
    $bootstrap = @'
$ErrorActionPreference = 'Stop'
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'PIPE_NAME', 'InOut', 'None', 'Identification')
try {
    $pipe.Connect(30000)
    $utf8 = [Text.UTF8Encoding]::new($false)
    $writer = [IO.StreamWriter]::new($pipe, $utf8)
    $writer.AutoFlush = $true
    $reader = [IO.StreamReader]::new($pipe, $utf8)
    $bytes = [Convert]::FromBase64String($reader.ReadLine())
    if ([Convert]::ToBase64String([Security.Cryptography.SHA256]::Create().ComputeHash($bytes)) -cne 'PACKET_HASH') {
        throw 'Elevation payload verification failed.'
    }
    $p = $utf8.GetString($bytes) | ConvertFrom-Json
    & ([scriptblock]::Create($p.body)) -Dev:$p.dev -Port $p.port -SystemMode -NonInteractive -NoBrowser -CorporateMode:$p.corp -CorporateProfile $p.corpProfile -OrganizationName $p.orgName -LinkServerUrl $p.linkUrl -OidcIssuerUrl $p.oidcIssuer -OidcClientId $p.oidcClient -PasswordHash $p.hash -WorkerStream $writer *>&1 |
        ForEach-Object { $writer.WriteLine("OUT|[$(Get-Date -Format HH:mm:ss)] $_") }
    $writer.WriteLine('DONE|ok')
} catch {
    if ($writer) { $writer.WriteLine("ERR|[$(Get-Date -Format HH:mm:ss)] $($_.Exception.Message)") }
    exit 1
} finally { $pipe.Dispose() }
'@
    $bootstrap = $bootstrap.Replace('PIPE_NAME', $name).Replace('PACKET_HASH', $digest)
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($bootstrap))
    $system = if ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) { 'Sysnative' } else { 'System32' }
    $shell = "$env:SystemRoot\$system\WindowsPowerShell\v1.0\powershell.exe"
    $pipe = New-WorkerPipe $name
    $child = $null
    try {
        $connect = $pipe.WaitForConnectionAsync()
        try {
            $child = Start-Process -FilePath $shell -WorkingDirectory $env:SystemRoot -ArgumentList "-NoProfile -NonInteractive -EncodedCommand $encoded" -Verb RunAs -WindowStyle Hidden -PassThru
        } catch {
            $cause = $_.Exception.GetBaseException()
            if ($cause -is [ComponentModel.Win32Exception] -and $cause.NativeErrorCode -eq 1223) {
                throw 'UAC cancelled (1223). Run again with -UserMode to install without administrator rights.'
            }
            throw "Cannot elevate. Check UAC policy or use -UserMode. $($cause.Message)"
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $last = 0
        while (!$connect.IsCompleted) {
            if ($child.HasExited -or $timer.Elapsed.TotalSeconds -gt 60) { throw 'Elevated PowerShell did not connect. Check application control and PowerShell policy.' }
            if ($timer.Elapsed.TotalSeconds - $last -gt 8) {
                Write-InstallLog "$($state.Step) - waiting for elevated PowerShell..." HB
                $last = $timer.Elapsed.TotalSeconds
            }
            Start-Sleep -Milliseconds 100
        }
        $null = $connect.GetAwaiter().GetResult()
        $send = $utf8.GetBytes([Convert]::ToBase64String($bytes) + "`n")
        if (!$pipe.WriteAsync($send, 0, $send.Length).Wait(30000)) { throw 'Timed out sending setup options.' }
        $reader = [IO.StreamReader]::new($pipe, $utf8)
        $done = $false
        while ($true) {
            $read = $reader.ReadLineAsync()
            while (!$read.IsCompleted) {
                if ($timer.Elapsed.TotalSeconds - $last -ge 8) {
                    Write-InstallLog "$($state.Step) - elevated setup still running ($([int]$timer.Elapsed.TotalSeconds)s)" HB
                    $last = $timer.Elapsed.TotalSeconds
                }
                if ($timer.Elapsed.TotalMinutes -gt 60) { throw 'Elevated setup timed out. Check service status before retrying.' }
                Start-Sleep -Milliseconds 100
            }
            $raw = $read.GetAwaiter().GetResult()
            if ($null -eq $raw) { break }
            $last = $timer.Elapsed.TotalSeconds
            if ($raw -eq 'DONE|ok') { $done = $true; continue }
            if ($raw -match '^([A-Z]+)\|(.*)$') { Render-StructuredLine $Matches[1] $Matches[2] }
            else { Render-StructuredLine OUT $raw }
        }
        if (!$child.WaitForExit(10000) -or $child.ExitCode -ne 0 -or !$done) { throw 'Elevated setup failed or the output stream was interrupted.' }
    } finally {
        $pipe.Dispose()
        if ($child) { $child.Dispose() }
    }
}

function Get-LocalEndpoint {
    # Only loopback uses the self-signed certificate. Never follow a redirect or use a proxy.
    foreach ($scheme in @('https','http')) {
        try {
            $request = New-Object -ComObject WinHttp.WinHttpRequest.5.1
            $request.SetProxy(1)
            $request.SetTimeouts(1500, 1500, 1500, 1500)
            $request.Open('GET', "${scheme}://127.0.0.1:$Port/api/version", $false)
            $request.Option(6) = $false
            if ($scheme -eq 'https') { $request.Option(4) = 0x3300 }
            $request.Send()
            if ($request.Status -in @(401,503) -and $request.GetResponseHeader('X-MidTerm-Auth-Required') -eq 'true') {
                return @{ Scheme = $scheme; Password = $request.Status -eq 401 }
            }
        } catch { continue }
    }
}

function Test-InstallPort {
    $listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    if (!($listeners | Where-Object { $_.Port -eq $Port })) { return }
    if (!(Get-LocalEndpoint)) { throw "Port $Port is occupied by another application. Stop it or use -Port with a free port." }
    Write-InstallLog "An existing tlbx/MidTerm instance is listening on port $Port." WARN
    if (![IO.File]::Exists("$root\tlbx.exe") -and !(Test-Path -LiteralPath $settings[1])) {
        throw 'Check the existing installation scope or choose another -Port.'
    }
}

function Assert-SignedPackage([string]$Directory, [string]$Version) {
    # Manifest v2, using the release key in scripts/publish-builds.ps1. Windows
    # PowerShell's CNG API expects an ECS3 public blob and fixed-width r || s.
    $spki = [Convert]::FromBase64String('MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAE9txOtWhrtgO7q8Hlpe7tzv8ARMHaLYpO1JFm9psIc6LyBMLgwgz0GXfL+kU7iDVK0GyE6q2nsz7AEhKfwfbQY7d+k/WKPDEvV6OzYIYStxW4v2mAKNY1XHyuOntapcb/')
    $blob = [byte[]](@(69,67,83,51,48,0,0,0) + $spki[-96..-1])
    $manifest = [IO.File]::ReadAllText("$Directory\version.json") | ConvertFrom-Json
    $payload = [Convert]::FromBase64String($manifest.signedPayload)
    $der = [Convert]::FromBase64String($manifest.metadataSignature)
    if ($der.Length -gt 104 -or $der[0] -ne 48 -or $der[1] -ne $der.Length - 2) { throw 'Malformed signature.' }
    $signature = [byte[]]::new(96)
    $cursor = 2
    foreach ($end in @(48,96)) {
        $length = $der[$cursor + 1]
        if ($der[$cursor] -ne 2 -or $length -lt 1 -or $length -gt 49) { throw 'Invalid signature integer.' }
        $cursor += 2
        if ($length -eq 49 -and $der[$cursor] -ne 0) { throw 'Oversized signature integer.' }
        $cursor += $length
        $count = [Math]::Min(48, [int]$length)
        [Array]::Copy($der, $cursor - $count, $signature, $end - $count, $count)
    }
    if ($cursor -ne $der.Length) { throw 'Unexpected signature length.' }
    $key = [Security.Cryptography.CngKey]::Import($blob, [Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
    $verifier = [Security.Cryptography.ECDsaCng]::new($key)
    try {
        $verifier.HashAlgorithm = [Security.Cryptography.CngAlgorithm]::Sha256
        if (!$verifier.VerifyData($payload, $signature)) { throw 'Release signature verification failed.' }
    } finally { $verifier.Dispose(); $key.Dispose() }
    $signed = $utf8.GetString($payload) | ConvertFrom-Json
    $track = if ($Dev) { 'dev' } else { 'stable' }
    if ($signed.signatureVersion -ne 2 -or $signed.web -cne $Version -or $signed.platform -cne $Arch -or $signed.channel -cne $track) {
        throw 'Signed version, platform or channel does not match the catalog.'
    }
    foreach ($file in [IO.Directory]::GetFiles($Directory, '*.exe')) {
        $name = [IO.Path]::GetFileName($file)
        $hash = Invoke-FileOperation { (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash }
        if ($hash -ine $signed.checksums.$name) { throw "Signed checksum mismatch for $name." }
    }
    Write-InstallLog 'Release signature and executable checksums verified.' OK
}

function Install-Package {
    Write-Step 3 "Checking release catalog ($Channel, $Arch)..."
    $temp = New-WorkDirectory
    try {
        $catalog = Join-Path $temp 'releases.json'
        Invoke-Download "$BuildsOrigin/v1/channels/$Channel/releases.json" $catalog
        $json = [IO.File]::ReadAllText($catalog)
        if ($json -notmatch '^\s*\[') { throw 'Expected a JSON catalog. Check proxy, filtering or captive portal.' }
        $releases = $json | ConvertFrom-Json
        $release = $releases | Where-Object {
            @($_.assets | Where-Object { $_.name -ceq $AssetName }).Count -eq 1
        } | Select-Object -First 1
        if (!$release) { throw "No $AssetName build is available for $Channel." }
        $asset = @($release.assets | Where-Object { $_.name -ceq $AssetName })[0]
        $tag = [string]$release.tag_name
        $expected = ([string]$asset.digest) -replace '^sha256:', ''
        $size = [long]$asset.size
        if ($tag -cnotmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9.-]+)?\z' -or
            $expected -notmatch '^[a-f0-9]{64}\z' -or $size -le 0 -or $size -gt 1GB) { throw 'Invalid release metadata.' }
        $version = $tag.Substring(1)
        $url = "$BuildsOrigin/$Channel/$version/$Arch/$AssetName"
        if ($asset.browser_download_url -cne $url) { throw 'Unexpected release URL. Check proxy or catalog integrity.' }
        Write-Step 4 "Downloading tlbx $tag ($(Format-ByteSize $size))..."
        $zip = Join-Path $temp $AssetName
        Invoke-Download $url $zip $size
        Write-Step 5 'Verifying SHA-256...'
        $actual = Invoke-FileOperation { (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash }
        if ($actual -ine $expected) { throw 'SHA-256 mismatch. Discarding the download. Check proxy or security filtering.' }

        Write-Step 6 'Extracting and checking runtime binaries...'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = Invoke-FileOperation { [IO.Compression.ZipFile]::OpenRead($zip) }
        try {
            $allowed = @('version.json','runtime-inputs.json','SHA256SUMS.txt','THIRD-PARTY-LICENSES.txt',
                'tlbx.exe','tlbx-server.exe','tlbx-agent.exe','tlbx-pty.exe','tlbx-tmux.exe','conpty.dll',
                'mt.exe','mthost.exe','mtagenthost.exe','mttmux.exe','x64/','x86/','arm64/',
                'x64/OpenConsole.exe','x86/OpenConsole.exe','arm64/OpenConsole.exe')
            $expanded = 0L
            foreach ($entry in $archive.Entries) {
                $expanded += $entry.Length
                if ($entry.FullName -cnotin $allowed -or $expanded -gt 2GB) { throw 'Unexpected archive path or expanded size.' }
            }
        } finally { $archive.Dispose() }
        $dir = Join-Path $temp 'payload'
        Invoke-FileOperation {
            if ([IO.Directory]::Exists($dir)) { [IO.Directory]::Delete($dir, $true) }
            [IO.Compression.ZipFile]::ExtractToDirectory($zip, $dir)
            foreach ($exe in @('tlbx', 'tlbx-server', 'tlbx-pty', 'tlbx-agent', 'tlbx-tmux')) {
                if (![IO.File]::Exists("$dir\$exe.exe")) { throw "Missing $exe.exe. Check quarantine." }
            }
        }
        Assert-SignedPackage $dir $version
        $server = "$dir\tlbx-server.exe"
        if ((Invoke-LoggedNative $server @('--version') 'Runtime probe' -TimeoutSec 30) -ne 0) { throw 'Runtime probe failed. Check OS version, architecture and application control.' }

        Write-Step 7 'Checking login credentials before startup...'
        if (!(Test-PasswordConfigured $settings)) {
            if (!$PasswordHash) { throw 'A new installation needs a password. Run interactively or supply -Password as a SecureString.' }
            $mode = if ($SystemMode) { '--service-mode' } else { '--user-mode' }
            $options = @('--write-secret','password_hash','--settings-dir',$settings[0],$mode)
            if ((Invoke-LoggedNative $server $options 'Saving password hash' $PasswordHash 45) -ne 0 -or
                !(Test-PasswordConfigured @($settings[0]))) { throw 'Password could not be saved. Check settings folder permissions.' }
        } else { Write-InstallLog 'Preserving existing password.' OK }

        if ($CorporateMode) {
            if (!$SystemMode) { throw 'Corporate Mode writes OS-protected policy to HKLM\SOFTWARE\Policies\tlbx and requires -SystemMode.' }
            Write-InstallLog "Applying OS-enforced Corporate Mode policy profile '$CorporateProfile'..." INFO
            $policyArgs = @('--write-corporate-policy', $CorporateProfile)
            if ($OrganizationName) { $policyArgs += @('--org', $OrganizationName) }
            if ($LinkServerUrl) { $policyArgs += @('--link-server', $LinkServerUrl) }
            if ($OidcIssuerUrl) { $policyArgs += @('--oidc-issuer', $OidcIssuerUrl) }
            if ($OidcClientId) { $policyArgs += @('--oidc-client-id', $OidcClientId) }
            $policyExit = Invoke-LoggedNative $server $policyArgs 'Writing corporate policy' -TimeoutSec 30
            if ($policyExit -ne 0) { throw "Failed to write corporate policy (exit code $policyExit)." }
        }

        Write-Step 8 "Running tlbx setup on port $Port..."
        $mode = if ($SystemMode) { '--system' } else { '--user' }
        $options = @('setup','--from-dir',$dir,'--port',"$Port",'--version',$version,'--no-browser',$mode)
        $code = Invoke-LoggedNative "$dir\tlbx.exe" $options 'tlbx setup'
        if ($code -ne 0) { throw "Setup exited with code $code. Check '$($settings[0])\setup.log' and service status." }
        if (![IO.File]::Exists("$root\tlbx.exe")) { throw "Missing installed supervisor in '$root'. Check antivirus quarantine." }
        if ($SystemMode -and (Get-Service -Name tlbx).Status -ne 'Running') { throw 'Service is not running. Check sc.exe query tlbx and Event Viewer.' }
    } finally {
        try { Invoke-FileOperation { [IO.Directory]::Delete($temp, $true) } }
        catch { Write-InstallLog "Could not remove temporary files in '$temp'." WARN }
    }
}

$previousTls = [Net.ServicePointManager]::SecurityProtocol
try {
    if (!$WorkerStream) { Write-Step 1 "Checking Windows, installation mode and port ($Arch, PowerShell $($PSVersionTable.PSVersion))..." }
    if ($PSVersionTable.PSVersion -lt [version]'5.1') { throw 'Use Windows PowerShell 5.1 or PowerShell 7.' }
    if ([Environment]::OSVersion.Version.Major -lt 10) { throw 'Use a supported Windows 10/11 or Windows Server system.' }
    if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') {
        Write-InstallLog 'Windows ARM64 requires x64 emulation. The runtime will be tested before setup.' WARN
    }
    if ($PSVersionTable.PSVersion.Major -eq 5) { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 }
    $admin = Test-IsElevated
    $interactive = !$NonInteractive -and [Environment]::UserInteractive -and ![Console]::IsInputRedirected -and
        !([Environment]::GetCommandLineArgs() -match '^-(NonI|NonInteractive)$')
    if ($SystemMode -and $UserMode) { throw 'Choose only one of -SystemMode and -UserMode.' }
    if ($PasswordHash -and (!$WorkerStream -or $PasswordHash -cnotmatch '^\$PBKDF2\$600000\$[A-Za-z0-9+/]{43}=\$[A-Za-z0-9+/]{43}=\z')) {
        throw 'Invalid internal password handoff. Use -Password with a SecureString.'
    }
    if ($WorkerStream -and !$admin) { throw 'UAC did not grant administrator rights.' }
    if (!$SystemMode -and !$UserMode) {
        if ($interactive -and !$Uninstall) {
            $choice = Read-Host '[1] System service (admin) or [2] current user (default 1)'
            if ($null -eq $choice -or $choice.Trim() -notin @('','1','2')) { throw 'Choose 1 or 2. Input cancelled or invalid.' }
            $SystemMode = $choice.Trim() -ne '2'
        } else { $SystemMode = $admin }
    }
    if ($SystemMode) {
        $base = if ($env:ProgramW6432) { $env:ProgramW6432 } else { [Environment]::GetFolderPath('ProgramFiles') }
        $data = [Environment]::GetFolderPath('CommonApplicationData')
        $settings = @("$data\tlbx", "$data\MidTerm")
    } else {
        $base = [Environment]::GetFolderPath('LocalApplicationData')
        $profileDir = [Environment]::GetFolderPath('UserProfile')
        $settings = @("$profileDir\.tlbx", "$profileDir\.midterm", "$([Environment]::GetFolderPath('ApplicationData'))\MidTerm")
    }
    if (!$base -or $settings[0] -match '^\\[^\\]') { throw 'Windows profile or application folders are unavailable.' }
    $root = Join-Path $base 'tlbx'
    if ($Uninstall) {
        if ([bool]$SystemMode -ne $admin) { throw 'Run system uninstall as administrator and user uninstall from a non-admin shell.' }
        if (![IO.File]::Exists("$root\tlbx.exe")) { throw "No tlbx installation found in '$root'. Check installation scope." }
        if ((Invoke-LoggedNative "$root\tlbx.exe" @('uninstall','--yes') 'Uninstall') -ne 0) { throw 'Uninstall failed.' }
        $state.Finished = $true
        return
    }
    if (!$PortSpecified) {
        $Port = 2000
        if ($interactive) {
            $answer = Read-Host 'Port (default 2000)'
            if ($null -eq $answer -or $answer.Trim() -notmatch '^[0-9]{0,5}$') { throw 'Enter a numeric port from 1 to 65535.' }
            if ($answer.Trim()) { $Port = [int]$answer.Trim() }
        }
    }
    if ($Port -lt 1 -or $Port -gt 65535) { throw 'Port must be from 1 to 65535.' }
    if ($CorporateMode -and $UserMode) { throw '-CorporateMode requires -SystemMode (administrator privileges).' }
    if ($CorporateMode -and !$SystemMode) { $SystemMode = $true }
    if ($interactive -and !$WorkerStream -and $SystemMode -and !$CorporateMode) {
        $corpAnswer = Read-Host 'Enable Corporate Mode (OS-enforced enterprise policy)? [y/N] (default N)'
        if ($corpAnswer -and $corpAnswer.Trim() -match '^(y|yes|j|ja)$') {
            $CorporateMode = $true
            $profAnswer = Read-Host 'Corporate profile [airgapped / workstation-ai / selfhosted-link / agentic-lab / break-glass] (default workstation-ai)'
            if ($profAnswer -and $profAnswer.Trim()) { $CorporateProfile = $profAnswer.Trim().ToLowerInvariant() }
            $orgAnswer = Read-Host 'Organization name (default Corporate IT)'
            if ($orgAnswer -and $orgAnswer.Trim()) { $OrganizationName = $orgAnswer.Trim() }
        }
    }
    if ($SystemMode -and !$admin -and (!$interactive -or $env:SSH_CONNECTION)) {
        throw 'Run from an elevated interactive shell or choose -UserMode. UAC cannot be completed here.'
    }
    if ($WorkerStream) {
        $state.Step = '[2/9] Checking elevated privileges'
    } else {
        Test-InstallPort
        Write-Step 2 "Checking credentials and privileges for '$root' (port $Port)..."
        try { $configured = Test-PasswordConfigured $settings }
        catch {
            if (!$SystemMode -or $admin) { throw }
            Write-InstallLog 'Cannot inspect service credentials as this user. The administrator will check them before setup.' WARN
            $configured = $true
        }
        if (!$configured) {
            if ($Password) { $PasswordHash = Get-PasswordHash $Password }
            elseif ($interactive) { $PasswordHash = Read-LoginHash }
            else { throw 'Fresh installation requires -Password (SecureString) or an interactive console.' }
        }
    }
    if ($SystemMode -and !$admin) {
        Write-InstallLog 'Approve the Windows UAC prompt. Setup output will continue here.' WARN
        Invoke-ElevatedSetup
    } else { Install-Package }
    if ($WorkerStream) { return }

    Write-Step 9 'Finishing installation...'
    if (($env:PATH -split ';') -notcontains $root) { $env:PATH = "$root;$env:PATH" }
    $endpoint = Get-LocalEndpoint
    if (!$endpoint) { throw "No tlbx response on port $Port. Check '$($settings[0])\setup.log' and service status." }
    if (!$endpoint.Password) { throw "Password unavailable. Run tlbx --set-password for '$($settings[0])' and restart tlbx." }
    $url = "$($endpoint.Scheme)://localhost:$Port"
    if (!$NoBrowser -and $interactive -and !$env:SSH_CONNECTION) {
        try { Start-Process -FilePath $url }
        catch { Write-InstallLog "Browser launch failed. Open $url manually." WARN }
    }
    Write-InstallLog "Installation complete. Open $url" OK
    $state.Finished = $true
} catch {
    $state.Finished = $true
    $hint = switch -Regex ($state.Step) {
        '^\[[34]/' { 'Check DNS, HTTPS proxy, trusted CA and access to builds.tlbx.ai.'; break }
        '^\[[56]/' { 'Check free space, antivirus quarantine, file locks and application control.'; break }
        '^\[8/' { 'Check port conflicts, service logs, disk space and Controlled Folder Access.'; break }
        default { 'Check the options, input and account permissions above.' }
    }
    Write-InstallLog "ERROR during $($state.Step) $($_.Exception.Message) $hint" ERR
    if (!$WorkerStream) {
        $saved = Save-FailureTranscript
        if ($saved) { Write-InstallLog "Failure log: $saved" WARN }
        else { Write-InstallLog 'No writable log location. Save this console output.' WARN }
    }
    throw
} finally {
    [Net.ServicePointManager]::SecurityProtocol = $previousTls
    if (!$WorkerStream -and !$state.Finished) {
        $state.Lines.Add("Interrupted during $($state.Step)")
        $saved = Save-FailureTranscript
        if ($saved) { [Console]::Error.WriteLine("Interrupted. Failure log: $saved") }
    }
}
} ($PSBoundParameters.ContainsKey('Port'))
