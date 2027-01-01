using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Server.Models.Git;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Audit;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Ai.Tlbx.Ade.Server.Services.Mcp;

/// <summary>Explicit schemas and dispatch avoid reflection-based serialization in Native AOT.</summary>
internal sealed class TlbxMcpTool : McpServerTool
{
    // Process identity, deliberately independent of version: same-version reinstalls restart too.
    internal static readonly string ServerInstanceId = Guid.NewGuid().ToString("N");
    private readonly Tool _tool;
    private TlbxMcpTool(string name, string description)
    {
        _tool = new Tool
        {
            Name = name,
            Description = description,
            InputSchema = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["type"] = "object",
                ["properties"] = name.StartsWith("context_", StringComparison.Ordinal) ? new JsonObject
                {
                    ["previewName"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128 },
                    ["format"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("json", "text", "bash", "pwsh") }
                } : new JsonObject
                {
                    ["details"] = new JsonObject { ["type"] = "boolean" },
                    ["includeRepos"] = new JsonObject { ["type"] = "boolean" }
                },
                ["additionalProperties"] = false
            }, McpJsonContext.Default.JsonObject),
            Annotations = new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false }
        };
    }

    public override Tool ProtocolTool => _tool;
    public override IReadOnlyList<object> Metadata => [];

    internal static IEnumerable<McpServerTool> CreateTools() =>
    [
        new TlbxMcpTool("context_get", "Get this request's verified tlbx session and server version. Never infer self from cwd or an inherited session ID."),
        new TlbxMcpTool("context_repair", "Revalidate the live process/runtime identity. Native stdio renews its credential before this check. Does not replay the failed operation; retry it explicitly after successful repair."),
        new TlbxMcpTool("context_export", "Export non-secret verified baseUrl/sessionId/previewName as structured JSON or bash/pwsh/text hints for a child shell. Exported session IDs are hints, never authentication or identity proof. Native child MCP connections need their own verified binding."),
        new TlbxMcpTool("sessions_list", "List live sessions compactly. details:true adds process/supervisor/CLI fields; includeRepos:true adds each session's watched repository bindings (repoRoot, role, isPrimary).")
    ];

    public override ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return InvokeCoreAsync(request, cancellationToken);
    }

    private async ValueTask<CallToolResult> InvokeCoreAsync(
        RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        var services = request.Services!;
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        // Revalidate at dispatch as well as HTTP ingress, including process/lease changes.
        if (http is null || TlbxMcpEndpoints.Authorize(http,
            services.GetRequiredService<SessionCliContextService>()) is not null)
            return Error("TLBX_MCP_CONTEXT_EXPIRED", "No tool was executed. Obtain a fresh verified context.");
        var arguments = request.Params?.Arguments;
        if (arguments is not null && arguments.Any(pair => _tool.Name == "sessions_list"
            ? pair.Key is not ("details" or "includeRepos") || pair.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            : pair.Key is not ("previewName" or "format")))
            return Error("TLBX_MCP_INVALID_ARGUMENT", "Unexpected argument; self is determined by the verified context.");
        var sessionId = http.Items[TlbxMcpEndpoints.SessionItem] as string;
        if (_tool.Name.StartsWith("context_", StringComparison.Ordinal))
        {
            var preview = "default";
            if (arguments?.TryGetValue("previewName", out var previewValue) == true)
            {
                if (previewValue.ValueKind != JsonValueKind.String || previewValue.GetString() is not { Length: > 0 and <= 128 } name)
                    return Error("TLBX_MCP_INVALID_ARGUMENT", "previewName must contain 1-128 characters.");
                preview = name;
            }
            var format = "json";
            if (arguments?.TryGetValue("format", out var formatValue) == true)
            {
                if (formatValue.ValueKind != JsonValueKind.String || formatValue.GetString() is not ("json" or "text" or "bash" or "pwsh"))
                    return Error("TLBX_MCP_INVALID_ARGUMENT", "format must be json, text, bash or pwsh.");
                format = formatValue.GetString()!;
            }
            var baseUrl = http.Request.Scheme + "://" + http.Request.Host + http.Request.PathBase;
            var result = new JsonObject { ["sessionId"] = sessionId,
                ["baseUrl"] = baseUrl, ["previewName"] = preview,
                ["serverVersion"] = Startup.CliCommands.GetVersion(),
                ["serverInstanceId"] = ServerInstanceId,
                ["bindingMode"] = http.Items[TlbxMcpEndpoints.CallerModeItem] as string,
                ["experimental"] = true };
            if (_tool.Name == "context_repair") result["repair"] = "verified";
            if (format != "json") result["export"] = ExportContext(baseUrl, sessionId, preview, format);
            return Structured(result);
        }
        if (_tool.Name == "sessions_list")
        {
            var includeDetails = arguments?.TryGetValue("details", out var details) == true && details.GetBoolean();
            var includeRepos = arguments?.TryGetValue("includeRepos", out var includeReposValue) == true && includeReposValue.GetBoolean();
            if (includeRepos)
            {
                var policy = services.GetService<EffectivePolicyService>();
                if (policy is { IsCorporateManaged: true })
                {
                    var decision = policy.EvaluateMcpTool("repos_list");
                    if (!decision.Allowed)
                    {
                        services.GetService<AuditLogService>()?.Record(
                            "mcp", "mcp.tool.deny", "deny", actor: "mcp", policyKey: decision.PolicyKey, target: "sessions_list(includeRepos)", detail: decision.Reason);
                        return Error("TLBX_POLICY_DENIED", decision.Reason);
                    }
                }
            }

            var sessions = SessionApiEndpoints.GetSessionListDto(
                services.GetRequiredService<TtyHostSessionManager>(),
                services.GetRequiredService<SessionSupervisorService>(),
                services.GetRequiredService<SessionAppServerControlRuntimeService>());
            var data = JsonSerializer.SerializeToElement(sessions, AppJsonContext.Default.SessionListDto);
            Dictionary<string, GitRepoBinding[]>? sessionRepos = includeRepos
                ? await ResolveSessionReposAsync(services, sessions, cancellationToken).ConfigureAwait(false)
                : null;
            if (includeDetails && !includeRepos) return Structured(data);

            var payload = JsonNode.Parse(data.GetRawText())!.AsObject();
            foreach (var session in ((JsonArray)payload["sessions"]!).OfType<JsonObject>())
            {
                if (!includeDetails)
                {
                    foreach (var field in session.Select(p => p.Key).ToArray())
                        if (field is not ("id" or "name" or "topic" or "currentDirectory" or "isRunning" or "shellType" or "foregroundName" or "surface" or "agentControlled" or "appServerControlOnly" or "supervisor"))
                            session.Remove(field);
                    if (session["supervisor"] is JsonObject supervisor)
                        foreach (var field in supervisor.Select(p => p.Key).ToArray())
                            if (field is not ("state" or "profile" or "needsAttention" or "attentionReason")) supervisor.Remove(field);
                    foreach (var field in session.Where(p => p.Value is null).Select(p => p.Key).ToArray()) session.Remove(field);
                }

                if (sessionRepos is not null)
                {
                    var id = session["id"]?.GetValue<string>() ?? "";
                    var bindings = sessionRepos.TryGetValue(id, out var found) ? found : [];
                    session["repos"] = BuildRepoBindingsArray(bindings, includeDetails);
                }
            }
            return Structured(payload);
        }

        return Error("TLBX_MCP_UNKNOWN_TOOL", "Unknown context operation.");
    }

    private static async ValueTask<Dictionary<string, GitRepoBinding[]>> ResolveSessionReposAsync(
        IServiceProvider services,
        SessionListDto sessions,
        CancellationToken cancellationToken)
    {
        var gitMetadata = services.GetService<SessionGitMetadataService>();
        if (gitMetadata is not null)
        {
            return await gitMetadata.GetBindingsForSessionsAsync(sessions.Sessions, cancellationToken).ConfigureAwait(false);
        }

        var gitWatcher = services.GetService<GitWatcherService>();
        var map = new Dictionary<string, GitRepoBinding[]>(sessions.Sessions.Count, StringComparer.Ordinal);
        foreach (var session in sessions.Sessions)
        {
            map[session.Id] = gitWatcher?.GetRepoBindings(session.Id) ?? [];
        }

        return map;
    }

    private static JsonArray BuildRepoBindingsArray(GitRepoBinding[] bindings, bool includeDetails)
    {
        var repos = new JsonArray();
        foreach (var binding in bindings)
        {
            var item = new JsonObject
            {
                ["repoRoot"] = binding.RepoRoot,
                ["role"] = binding.Role,
                ["isPrimary"] = binding.IsPrimary
            };
            if (includeDetails)
            {
                if (!string.IsNullOrEmpty(binding.Label)) item["label"] = binding.Label;
                if (!string.IsNullOrEmpty(binding.Source)) item["source"] = binding.Source;
            }
            repos.Add((JsonNode)item);
        }
        return repos;
    }

    internal static string ExportContext(string baseUrl, string? sessionId, string preview, string format)
    {
        static string Bash(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        static string Pwsh(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return format switch
        {
            "bash" => "export MT_BASE_URL=" + Bash(baseUrl) + "; export MT_SESSION_ID=" + Bash(sessionId ?? "") + "; export MT_PREVIEW_NAME=" + Bash(preview),
            "pwsh" => "$env:MT_BASE_URL=" + Pwsh(baseUrl) + "; $env:MT_SESSION_ID=" + Pwsh(sessionId ?? "") + "; $env:MT_PREVIEW_NAME=" + Pwsh(preview),
            "text" => "baseUrl=" + baseUrl + "\nsessionId=" + sessionId + "\npreviewName=" + preview,
            _ => throw new ArgumentException("Unsupported context export format.", nameof(format))
        };
    }

    internal static CallToolResult Screenshot(string? dataUrl)
    {
        const string prefix = "data:image/png;base64,";
        if (dataUrl is null || !dataUrl.StartsWith(prefix, StringComparison.Ordinal) || dataUrl.Length > 16_000_000)
            return Error("TLBX_MCP_INVALID_IMAGE", "Expected a bounded PNG data URL from the browser.");
        try
        {
            var bytes = Convert.FromBase64String(dataUrl[prefix.Length..]);
            if (!bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                return Error("TLBX_MCP_INVALID_IMAGE", "Browser result is not a PNG.");
            return new CallToolResult { Content = [ImageContentBlock.FromBytes(bytes, "image/png")] };
        }
        catch (FormatException) { return Error("TLBX_MCP_INVALID_IMAGE", "Browser returned invalid base64."); }
    }

    private static CallToolResult Structured(JsonObject value) => Structured(JsonSerializer.SerializeToElement(value, McpJsonContext.Default.JsonObject));
    private static CallToolResult Structured(JsonElement value) => new()
    {
        StructuredContent = value,
        Content = [new TextContentBlock { Text = value.GetRawText() }]
    };
    private static CallToolResult Error(string code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = code + ": " + message }]
    };
}

[JsonSerializable(typeof(JsonObject))]
internal sealed partial class McpJsonContext : JsonSerializerContext;
