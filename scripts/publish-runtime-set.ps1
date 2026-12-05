#!/usr/bin/env pwsh

param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$Rid,

    [string]$Configuration = "Release",
    [switch]$RebuildHosts
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
. "$PSScriptRoot/runtime-reuse.ps1"
$version = Get-Content (Join-Path $RepoRoot 'src/version.json') -Raw | ConvertFrom-Json
$sdkVersion = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the .NET SDK version.' }
$fingerprint = Get-RuntimeInputFingerprint $RepoRoot $Rid $Configuration $version.pty $sdkVersion
$hostsReused = -not $RebuildHosts -and (Restore-ReleasedHostRuntimes $RepoRoot $Rid $Configuration $version $fingerprint)
$metadataDir = Join-Path $RepoRoot ".artifacts/runtime-inputs/$Rid"
New-Item -ItemType Directory -Force $metadataDir | Out-Null
@{ schema = 1; fingerprint = $fingerprint; rid = $Rid; pty = $version.pty; sdk = $sdkVersion } |
    ConvertTo-Json | Set-Content (Join-Path $metadataDir 'runtime-inputs.json')
if ($env:GITHUB_ENV) { "TLBX_HOSTS_REUSED=$($hostsReused.ToString().ToLowerInvariant())" | Add-Content $env:GITHUB_ENV }
$logRoot = Join-Path $RepoRoot (".artifacts/runtime-publish/$Rid/" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $logRoot | Out-Null

$projects = @(
    @{
        Name = "tlbx"
        Path = "src/Ai.Tlbx.MidTerm.Supervisor/Ai.Tlbx.MidTerm.Supervisor.csproj"
        ExtraArgs = @("-p:IsPublishing=true", "-p:ContinuousIntegrationBuild=true")
    },
    @{
        Name = "tlbx-server"
        Path = "src/Ai.Tlbx.MidTerm/Ai.Tlbx.MidTerm.csproj"
        ExtraArgs = @("-p:IsPublishing=true", "-p:SkipFrontendBuild=true", "-p:ContinuousIntegrationBuild=true")
    },
    @{
        Name = "tlbx-pty"
        Path = "src/Ai.Tlbx.MidTerm.TtyHost/Ai.Tlbx.MidTerm.TtyHost.csproj"
        ExtraArgs = @(
            "-f", $(if ($Rid.StartsWith("win-", [System.StringComparison]::OrdinalIgnoreCase)) { "net11.0-windows10.0.19041.0" } else { "net11.0" }),
            "-p:IsPublishing=true",
            "-p:ContinuousIntegrationBuild=true"
        )
    },
    @{
        Name = "tlbx-agent"
        Path = "src/Ai.Tlbx.MidTerm.AgentHost/Ai.Tlbx.MidTerm.AgentHost.csproj"
        ExtraArgs = @("-p:IsPublishing=true", "-p:ContinuousIntegrationBuild=true")
    },
    @{
        Name = "tlbx-tmux"
        Path = "src/Ai.Tlbx.MidTerm.TmuxShim/Ai.Tlbx.MidTerm.TmuxShim.csproj"
        ExtraArgs = @("-p:IsPublishing=true", "-p:ContinuousIntegrationBuild=true")
    }
)

if (-not $Rid.StartsWith("win-", [System.StringComparison]::OrdinalIgnoreCase)) {
    $projects = @($projects | Where-Object { $_.Name -ne "tlbx-tmux" })
}

$processes = @()
if ($hostsReused) { $projects = @($projects | Where-Object { $_.Name -in @('tlbx', 'tlbx-server') }) }
Push-Location $RepoRoot
try {
    # One solution restore deduplicates Common and evaluates the complete locked
    # production graph once, without restoring unrelated test projects.
    $restoreSolution = Join-Path $logRoot 'runtime-set.slnx'
    $xml = [Xml.XmlWriter]::Create($restoreSolution)
    try {
        $xml.WriteStartElement('Solution')
        foreach ($project in $projects) {
            $xml.WriteStartElement('Project')
            $path = [IO.Path]::GetRelativePath($logRoot, (Join-Path $RepoRoot $project.Path))
            $xml.WriteAttributeString('Path', $path)
            $xml.WriteEndElement()
        }
        $xml.WriteEndElement()
    } finally { $xml.Dispose() }
    & dotnet restore $restoreSolution --locked-mode --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'Locked production runtime restore failed.' }

    & dotnet build "src/Ai.Tlbx.MidTerm.Common/Ai.Tlbx.MidTerm.Common.csproj" `
        -c $Configuration `
        -r $Rid `
        --no-restore `
        --verbosity minimal `
        -p:ContinuousIntegrationBuild=true
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for Ai.Tlbx.MidTerm.Common"
    }

    foreach ($project in $projects) {
        $stdoutPath = Join-Path $logRoot "$($project.Name).stdout.log"
        $stderrPath = Join-Path $logRoot "$($project.Name).stderr.log"
        $argumentList = @(
            "publish",
            $project.Path,
            "-c", $Configuration,
            "-r", $Rid,
            "--verbosity", "minimal",
            "--no-restore",
            "-p:BuildProjectReferences=false",
            "-clp:PerformanceSummary"
        ) + $project.ExtraArgs
        # Limit competing code-generation threads in the smaller Windows hosts.
        # Runtime code optimization and the large mt compiler stay unchanged.
        if ($Rid.StartsWith('win-') -and $project.Name -in @('tlbx', 'tlbx-pty', 'tlbx-agent')) {
            $argumentList += '-p:IlcSingleThreaded=true'
        }

        $startInfo = @{
            FilePath = "dotnet"
            ArgumentList = $argumentList
            WorkingDirectory = $RepoRoot
            RedirectStandardOutput = $stdoutPath
            RedirectStandardError = $stderrPath
            PassThru = $true
        }
        if ($IsWindows) {
            $startInfo.WindowStyle = "Hidden"
        }

        $process = Start-Process @startInfo

        $processes += @{
            Name = $project.Name
            StartedAt = [DateTime]::UtcNow
            Process = $process
            StdoutPath = $stdoutPath
            StderrPath = $stderrPath
        }
    }

    foreach ($entry in $processes) {
        $null = $entry.Process.WaitForExit()
        $seconds = [Math]::Round(($entry.Process.ExitTime.ToUniversalTime() - $entry.StartedAt).TotalSeconds, 1)
        Write-Host "$($entry.Name): ${seconds}s, exit=$($entry.Process.ExitCode); logs=$logRoot"
    }

    $failed = $processes | Where-Object { $_.Process.ExitCode -ne 0 }
    if ($failed.Count -gt 0) {
        foreach ($entry in $processes) {
            Write-Host ""
            Write-Host "=== $($entry.Name) stdout ===" -ForegroundColor Yellow
            if (Test-Path $entry.StdoutPath) {
                Get-Content $entry.StdoutPath
            }
            Write-Host ""
            Write-Host "=== $($entry.Name) stderr ===" -ForegroundColor Yellow
            if (Test-Path $entry.StderrPath) {
                Get-Content $entry.StderrPath
            }
        }

        $failedNames = ($failed | ForEach-Object { $_.Name }) -join ", "
        throw "Parallel dotnet publish failed for: $failedNames"
    }

    if ($Rid -in @("win-x64", "win-x86")) {
        $mthostPublishDir = Join-Path $RepoRoot "src/Ai.Tlbx.MidTerm.TtyHost/bin/$Configuration/net11.0-windows10.0.19041.0/$Rid/publish"
        $requiredConptyFiles = @("conpty.dll", "x64/OpenConsole.exe", "arm64/OpenConsole.exe")
        if ($Rid -eq "win-x86") {
            $requiredConptyFiles += "x86/OpenConsole.exe"
        }
        foreach ($relativePath in $requiredConptyFiles) {
            $path = Join-Path $mthostPublishDir $relativePath
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
                throw "Published $Rid mthost runtime is missing $relativePath"
            }
        }
    }
}
finally {
    Pop-Location
    Write-Host "Publish diagnostics retained: $logRoot"
}
