using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Audit;

/// <summary>
/// Structured, GDPR/Betriebsrat-safe accountability event.
/// Contains metadata only (who, when, what action, policy decision) — never raw terminal keystrokes.
/// </summary>
public sealed class AuditEvent
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string EventId { get; init; } = Guid.NewGuid().ToString("N")[..16];
    public string Category { get; init; } = "";
    public string Action { get; init; } = "";
    public string Outcome { get; init; } = "allow"; // allow | deny | error
    public string Actor { get; init; } = "local";
    public string? SourceIp { get; init; }
    public string? PolicyKey { get; init; }
    public string? Target { get; init; }
    public string? Detail { get; init; }
    public string MachineName { get; init; } = Environment.MachineName;
    public string? OrganizationName { get; init; }
    public string? ServerVersion { get; init; }
}

public sealed class AuditRecentResponse
{
    public bool Enabled { get; init; }
    public bool LogTerminalInput { get; init; }
    public string? AuditDirectory { get; init; }
    public List<AuditEvent> Events { get; init; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AuditEvent))]
[JsonSerializable(typeof(List<AuditEvent>))]
[JsonSerializable(typeof(AuditRecentResponse))]
public sealed partial class AuditJsonContext : JsonSerializerContext;
