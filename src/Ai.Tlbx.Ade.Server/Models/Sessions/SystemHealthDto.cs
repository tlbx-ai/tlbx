namespace Ai.Tlbx.Ade.Server.Models.Sessions;

public sealed class SystemHealthReportDto
{
    public string OverallStatus { get; set; } = "healthy";
    public string TlbxVersion { get; set; } = string.Empty;
    public string TlbxLauncherPath { get; set; } = string.Empty;
    public bool TlbxUpdateAvailable { get; set; }
    public string? TlbxLatestVersion { get; set; }
    public string? Workspace { get; set; }
    public DateTimeOffset CheckedAtUtc { get; set; }
    public List<HarnessHealthDto> Harnesses { get; set; } = [];
}

public sealed class HarnessHealthDto
{
    public string Profile { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public bool Installed { get; set; }
    public string? ExecutablePath { get; set; }
    public string[] OtherExecutablePaths { get; set; } = [];
    public string? InstalledVersion { get; set; }
    public string? LatestVersion { get; set; }
    public bool UpdateAvailable { get; set; }
    public string? UpdateCommand { get; set; }
    public string? DependencyIssue { get; set; }
    public HarnessMcpWiringDto Mcp { get; set; } = new();
}

public sealed class HarnessMcpWiringDto
{
    public string Status { get; set; } = "auto";
    public string Detail { get; set; } = string.Empty;
    public string? ConfigPath { get; set; }
    public string? CommandPath { get; set; }
    public bool CanRepair { get; set; }
}

public sealed class SystemHealthRepairRequestDto
{
    public string Profile { get; set; } = string.Empty;
    public string? Workspace { get; set; }
}

public sealed class SystemHealthRepairResponseDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? ConfigPath { get; set; }
    public string? BackupPath { get; set; }
    public SystemHealthReportDto? Report { get; set; }
}

public sealed class SystemHealthUpdateRequestDto
{
    public string Profile { get; set; } = string.Empty;
    public string? Workspace { get; set; }
}

public sealed class SystemHealthUpdateResponseDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Command { get; set; }
    public string? Output { get; set; }
    public string? BeforeVersion { get; set; }
    public string? AfterVersion { get; set; }
    public string? ExecutablePath { get; set; }
    public bool VersionUnchanged { get; set; }
    public SystemHealthReportDto? Report { get; set; }
}
