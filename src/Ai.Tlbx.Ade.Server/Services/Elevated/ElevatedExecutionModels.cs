namespace Ai.Tlbx.Ade.Server.Services.Elevated;

public sealed class ElevatedStatusResponse
{
    public bool GlobalEnabled { get; set; }
    public bool IsElevatedHost { get; set; }
    public bool Available { get; set; }
    public bool UsesSudo { get; set; }
    public bool SudoPasswordStored { get; set; }
    public string HostPrivilegeLabel { get; set; } = "user";
    public string Platform { get; set; } = "";
    public string? UnavailableReason { get; set; }
    public List<ElevatedRequestItem> ActiveRequests { get; set; } = [];
}

public sealed class ElevatedRunRequest
{
    public string? SessionId { get; set; }
    public string Purpose { get; set; } = "";
    public string? Executable { get; set; }
    public string[]? Args { get; set; }
    public string? ScriptPath { get; set; }
    public string? ScriptContent { get; set; }
    public string? Interpreter { get; set; }
    public string? WorkingDirectory { get; set; }
    public int? TimeoutSeconds { get; set; }
    public int? ApprovalTimeoutSeconds { get; set; }
    public string? Peer { get; set; }
}

public sealed class ElevatedRunResponse
{
    public string RequestId { get; set; } = "";
    public string Status { get; set; } = "";
    public int? ExitCode { get; set; }
    public string Stdout { get; set; } = "";
    public string Stderr { get; set; } = "";
    public bool OutputTruncated { get; set; }
    public long DurationMs { get; set; }
    public string? DenialReason { get; set; }
    public string? ScriptSha256 { get; set; }
    public string? HostLabel { get; set; }
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }
}

public sealed class ElevatedRequestItem
{
    public string RequestId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string? SessionLabel { get; set; }
    public string Purpose { get; set; } = "";
    public string State { get; set; } = "pending";
    public bool RequiresPassword { get; set; }
    public string HostPrivilegeLabel { get; set; } = "user";
    public string Platform { get; set; } = "";
    public string Executable { get; set; } = "";
    public string[] Args { get; set; } = [];
    public string? WorkingDirectory { get; set; }
    public bool HasScript { get; set; }
    public string? ScriptFileName { get; set; }
    public string? ScriptSha256 { get; set; }
    public int ScriptLineCount { get; set; }
    public int ScriptByteLength { get; set; }
    public int TimeoutSeconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public string? OriginPeerName { get; set; }
    public string? OriginPeerNodeId { get; set; }
    public string? OriginPeerPlatform { get; set; }
}

public sealed class ElevatedSnapshotMessage
{
    public string Type { get; set; } = "elevated-snapshot";
    public bool GlobalEnabled { get; set; }
    public bool IsElevatedHost { get; set; }
    public List<ElevatedRequestItem> Items { get; set; } = [];
}

public sealed class ElevatedStateMessage
{
    public string Type { get; set; } = "elevated-state";
    public bool GlobalEnabled { get; set; }
    public bool IsElevatedHost { get; set; }
    public string? RequestId { get; set; }
    public bool Removed { get; set; }
    public ElevatedRequestItem? Item { get; set; }
    public string? OriginPeerNodeId { get; set; }
}

public sealed class ElevatedApprovalRequest
{
    public string? SudoPassword { get; set; }
    public bool RememberSudoPassword { get; set; }
}

public sealed class ElevatedDecisionRequest
{
    public string? Reason { get; set; }
}

public sealed class ElevatedScriptResponse
{
    public string RequestId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Content { get; set; } = "";
    public int LineCount { get; set; }
    public int ByteLength { get; set; }
    public string Language { get; set; } = "text";
}

public sealed class ElevatedErrorResponse
{
    public string ErrorCode { get; set; } = "";
    public string Error { get; set; } = "";
}

public sealed class ElevatedAuditEntry
{
    public DateTimeOffset Timestamp { get; set; }
    public string RequestId { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string Executable { get; set; } = "";
    public string[] Args { get; set; } = [];
    public string? WorkingDirectory { get; set; }
    public string? ScriptFileName { get; set; }
    public string? ScriptSha256 { get; set; }
    public string Status { get; set; } = "";
    public int? ExitCode { get; set; }
    public long DurationMs { get; set; }
    public string? DenialReason { get; set; }
}
