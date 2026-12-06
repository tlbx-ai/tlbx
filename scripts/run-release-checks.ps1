#!/usr/bin/env pwsh
# Release validation never dispatches unit, integration or behavioral test suites.
# Run run-release-tests.ps1 explicitly, or use Tests (on demand), for those.
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()]
    [ValidateSet('assets','frontend','server','runtime','installers','dependencies','build','all')]
    [string[]]$TestCategories,
    [switch]$FrontendInstalled,
    [string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/build-storage.ps1"
Initialize-TlbxBuildStorage (Split-Path $PSScriptRoot -Parent)
. "$PSScriptRoot/release-test-clusters.ps1"
$categories = @(Resolve-ReleaseTestClusters -TestCategories $TestCategories)
$previousNuGetAudit = $env:NuGetAudit
$env:NuGetAudit = 'false'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    Write-Host "Release checks (no test suites): $($categories -join ', ')" -ForegroundColor Cyan
    if ($categories -contains 'frontend' -or $categories -contains 'assets') {
        Push-Location src/Ai.Tlbx.Ade.Server
        try {
            if (-not $FrontendInstalled) {
                & npm ci --include=dev --prefer-offline --no-audit --no-fund
                if ($LASTEXITCODE) { throw 'Frontend install failed.' }
                $FrontendInstalled = $true
            }
            & npm run typecheck
            if ($LASTEXITCODE) { throw 'Frontend typecheck failed.' }
            & npm run lint
            if ($LASTEXITCODE) { throw 'Frontend lint failed.' }
        } finally { Pop-Location }
    }
    if ($categories -contains 'runtime' -or $categories -contains 'build') {
        & "$PSScriptRoot/run-runtime-build-verification.ps1" -Configuration $Configuration -WarnAsError
    } elseif ($categories -contains 'server') {
        & dotnet build src/Ai.Tlbx.Ade.Server/Ai.Tlbx.Ade.Server.csproj -c $Configuration --nologo -warnaserror -p:SkipFrontendBuild=true -p:ContinuousIntegrationBuild=true
        if ($LASTEXITCODE) { throw 'Server build failed.' }
    }
    if ($categories -contains 'dependencies') {
        Write-Host 'Dependency vulnerability scans and fresh SBOMs run in Tests (on demand). Locked restore and package integrity remain part of builds.'
    }
    # Installer behavior is exercised on demand. Actual release packages retain
    # their mandatory signed manifests, hashes, SBOMs and Native AOT publication.
} finally { Pop-Location; $env:NuGetAudit = $previousNuGetAudit }
$global:LASTEXITCODE = 0
