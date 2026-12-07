#!/usr/bin/env pwsh

param(
    [string]$Configuration = "Release",
    [switch]$WarnAsError,
    [ValidateSet('server', 'all')][string]$Suite = 'all'
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$dotnetHostPath = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source

$projects = @(
    @{
        Name = "Ai.Tlbx.Ade.Server.Tests"
        Path = "src/Ai.Tlbx.Ade.Server.Tests/Ai.Tlbx.Ade.Server.Tests.csproj"
        ExtraArgs = @("-p:SkipFrontendBuild=true", "-p:ContinuousIntegrationBuild=true")
    },
    @{
        Name = "Ai.Tlbx.Ade.Server.UnitTests"
        Path = "src/Ai.Tlbx.Ade.Server.UnitTests/Ai.Tlbx.Ade.Server.UnitTests.csproj"
        ExtraArgs = @("-p:SkipFrontendBuild=true", "-p:ContinuousIntegrationBuild=true")
    },
    @{
        Name = "Ai.Tlbx.Ade.AgentHost.UnitTests"
        Path = "src/Ai.Tlbx.Ade.AgentHost.UnitTests/Ai.Tlbx.Ade.AgentHost.UnitTests.csproj"
        ExtraArgs = @("-p:ContinuousIntegrationBuild=true")
    }
)

if ($Suite -eq 'server') {
    $projects = @($projects | Where-Object Name -ne 'Ai.Tlbx.Ade.AgentHost.UnitTests')
}

Push-Location $RepoRoot
try {
    foreach ($project in $projects) {
        Write-Host ""
        Write-Host "Running .NET tests: $($project.Name)" -ForegroundColor Cyan
        $args = @(
            "test",
            "--project",
            $project.Path,
            "-c", $Configuration,
            "--no-logo",
            "-v", "minimal",
            "--environment", "DOTNET_HOST_PATH=$dotnetHostPath"
        ) + $project.ExtraArgs

        if ($WarnAsError) {
            $args += "-p:TreatWarningsAsErrors=true"
        }

        & dotnet @args
        if ($LASTEXITCODE -ne 0) {
            throw ".NET test suite failed for $($project.Name)"
        }
    }
}
finally {
    Pop-Location
}
