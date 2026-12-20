using System.Text.Json.Serialization;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

public sealed class SecretPromptFieldSpec
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("secret")]
    public bool Secret { get; set; } = true;

    [JsonPropertyName("placeholder")]
    public string? Placeholder { get; set; }

    [JsonPropertyName("required")]
    public bool Required { get; set; } = true;
}

public sealed class SecretPromptRequest
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("tags")]
    public string[]? Tags { get; set; }

    [JsonPropertyName("fields")]
    public List<SecretPromptFieldSpec>? Fields { get; set; }

    [JsonPropertyName("overwrite")]
    public bool Overwrite { get; set; } = true;

    [JsonPropertyName("timeoutSeconds")]
    public int? TimeoutSeconds { get; set; }
}

public sealed class SecretPromptItem
{
    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("sessionId")]
    public string SessionId { get; set; } = string.Empty;

    [JsonPropertyName("sessionLabel")]
    public string? SessionLabel { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("overwrite")]
    public bool Overwrite { get; set; } = true;

    [JsonPropertyName("fields")]
    public List<SecretPromptFieldSpec> Fields { get; set; } = [];

    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; set; } = 300;

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("originPeerName")]
    public string? OriginPeerName { get; set; }

    [JsonPropertyName("originPeerNodeId")]
    public string? OriginPeerNodeId { get; set; }
}

public sealed class SecretPromptSnapshotMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "secret-prompt-snapshot";

    [JsonPropertyName("items")]
    public List<SecretPromptItem> Items { get; set; } = [];
}

public sealed class SecretPromptStateMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "secret-prompt-state";

    [JsonPropertyName("action")]
    public string Action { get; set; } = "pending";

    [JsonPropertyName("requestId")]
    public string RequestId { get; set; } = string.Empty;

    [JsonPropertyName("item")]
    public SecretPromptItem? Item { get; set; }
}

public sealed class SecretPromptSubmitRequest
{
    [JsonPropertyName("values")]
    public Dictionary<string, string>? Values { get; set; }
}

public sealed class SecretPromptCancelRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class SecretPromptResult
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("fields")]
    public string[] Fields { get; set; } = [];

    [JsonPropertyName("references")]
    public Dictionary<string, string> References { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

public sealed class SecretPromptErrorResponse
{
    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; set; } = string.Empty;

    [JsonPropertyName("error")]
    public string Error { get; set; } = string.Empty;
}
