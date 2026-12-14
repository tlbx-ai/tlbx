using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Ai.Tlbx.Ade.Server.Services.Mcp;

/// <summary>Caller-local routing over the same workflow engine; preview lifecycles remain owned by the server.</summary>
internal static class TlbxMcpNativeWorkflow
{
    internal static async ValueTask<CallToolResult> InvokeAsync(CallToolRequestParams parameters, McpClient upstream, CancellationToken cancellationToken)
    {
        // Select the execution site before any step runs. Never fall back or
        // replay if forwarding fails: mutations may already have completed.
        if (!RequiresCallerLocalExecution(parameters))
            return await CallUpstreamAsync(upstream, "workflow_run", parameters.Arguments
                ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
        var tools = new Dictionary<string, Tool>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await TlbxMcpStdioCommand.ForwardAsync(upstream, new JsonRpcRequest
            {
                Id = new RequestId(0), Method = "tools/list", Params = cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }
            }, McpClientJsonContext.Default.ListToolsResult, cancellationToken).ConfigureAwait(false);
            foreach (var tool in page.Tools) tools[tool.Name] = tool;
            cursor = page.NextCursor;
            if (cursor is not null && (!cursors.Add(cursor) || cursors.Count > 128))
                return McpApiResult.Error("TLBX_MCP_WORKFLOW_DISCOVERY", "Upstream tool discovery did not terminate; no workflow step was executed.");
        } while (cursor is not null);
        if (tools.ContainsKey(TlbxMcpDiscoverTool.ToolName))
        {
            var discovered = await CallUpstreamAsync(upstream, TlbxMcpDiscoverTool.ToolName,
                Arguments(new JsonObject { ["includeSchemas"] = true }), cancellationToken).ConfigureAwait(false);
            if (discovered.IsError != true
                && discovered.StructuredContent is { ValueKind: JsonValueKind.Object } payload
                && payload.TryGetProperty("tools", out var subtools)
                && subtools.ValueKind == JsonValueKind.Array)
            {
                for (var index = 0; index < subtools.GetArrayLength(); index++)
                {
                    var entry = subtools[index];
                    if (entry.ValueKind != JsonValueKind.Object
                        || !entry.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String
                        || nameProp.GetString() is not { Length: > 0 } subName
                        || !entry.TryGetProperty("inputSchema", out var schemaProp) || schemaProp.ValueKind != JsonValueKind.Object)
                        continue;
                    tools[subName] = new Tool
                    {
                        Name = subName,
                        Description = entry.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
                            ? descProp.GetString() : null,
                        InputSchema = schemaProp.Clone()
                    };
                }
            }
        }
        tools[TlbxMcpIsolatedProcessTool.ProtocolTool.Name] = TlbxMcpIsolatedProcessTool.ProtocolTool;
        tools[TlbxMcpProcessWaitTool.ToolName] = TlbxMcpProcessWaitTool.Definition;
        tools[TlbxMcpFileCallTool.ToolName] = TlbxMcpFileCallTool.Definition;
        tools[TlbxMcpArtifactSaveTool.ToolName] = TlbxMcpArtifactSaveTool.Definition;
        tools[TlbxMcpOutputFileTool.ToolName] = TlbxMcpOutputFileTool.Definition;
        if (tools.ContainsKey("update_apply")) tools["update_apply"] = TlbxMcpUpdateWorkflow.ProtocolTool;
        var executor = new TlbxMcpWorkflowExecutor(tools.Values);
        var inheritedScope = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in new[] { "targetSessionId", "previewName" })
            if (parameters.Arguments?.TryGetValue(field, out var value) == true) inheritedScope[field] = value;
        ValueTask<CallToolResult> Invoke(string name, IDictionary<string, JsonElement> arguments, CancellationToken ct)
            => InvokeNativeStepAsync(upstream, new CallToolRequestParams { Name = name, Arguments = arguments }, ct, inheritedScope, tools);

        async Task<bool> WithPreview(string? target, string? name, string url,
            Func<TlbxMcpWorkflowExecutor.PreviewScope, CancellationToken, Task<bool>> body, CancellationToken ct)
        {
            if (!tools.ContainsKey("browser_scope_open") || !tools.ContainsKey("browser_scope_close"))
                throw new InvalidOperationException("This server does not support actor-bound ephemeral preview scopes; no preview was opened.");
            var values = new JsonObject { ["url"] = url };
            if (target is not null) values["targetSessionId"] = target;
            if (name is not null) values["previewName"] = name;
            var opened = await CallUpstreamAsync(upstream, "browser_scope_open", Arguments(values), ct).ConfigureAwait(false);
            if (opened.IsError == true) throw new InvalidOperationException("Ephemeral preview open failed: " + Detail(opened));
            var data = opened.StructuredContent ?? throw new InvalidOperationException("Preview scope response is missing its lease metadata.");
            var token = data.GetProperty("scopeToken").GetString() ?? throw new InvalidOperationException("Preview scope response is missing its token.");
            var session = data.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("Preview scope response is missing its target.");
            var preview = data.GetProperty("previewName").GetString() ?? throw new InvalidOperationException("Preview scope response is missing its preview identity.");
            var completed = false;
            var result = false;
            Exception? cleanupFailure = null;
            var previousScope = inheritedScope;
            inheritedScope = Arguments(new JsonObject { ["targetSessionId"] = session, ["previewName"] = preview });
            try { result = await body(new(session, preview), ct).ConfigureAwait(false); completed = true; }
            finally
            {
                inheritedScope = previousScope;
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                try
                {
                    var closed = await CallUpstreamAsync(upstream, "browser_scope_close", Arguments(new JsonObject { ["scopeToken"] = token }), cleanup.Token).ConfigureAwait(false);
                    if (closed.IsError == true)
                    {
                        if (completed) cleanupFailure = new InvalidOperationException(Detail(closed));
                        else Console.Error.WriteLine("TLBX_MCP_PREVIEW_CLEANUP: " + Detail(closed));
                    }
                }
                catch (Exception ex) when (!completed)
                {
                    Console.Error.WriteLine("TLBX_MCP_PREVIEW_CLEANUP: " + ex.Message);
                }
                catch (Exception ex) { cleanupFailure = ex; }
            }
            if (cleanupFailure is not null)
                throw new InvalidOperationException("Workflow steps completed but preview cleanup failed. Do not replay completed steps.", cleanupFailure);
            return result;
        }
        return await executor.ExecuteAsync(parameters, Invoke, WithPreview, cancellationToken).ConfigureAwait(false);
    }

    internal static bool RequiresCallerLocalExecution(CallToolRequestParams parameters)
    {
        if (parameters.Arguments is not { } arguments || !arguments.TryGetValue("steps", out var steps)
            || steps.ValueKind != JsonValueKind.Array)
            return true; // Let the local validator reject an unclassified shape before dispatch.
        for (var stepIndex = 0; stepIndex < steps.GetArrayLength(); stepIndex++)
        {
            var step = steps[stepIndex];
            if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("parallel", out var parallel))
            {
                if (parallel.ValueKind != JsonValueKind.Array) return true;
                for (var childIndex = 0; childIndex < parallel.GetArrayLength(); childIndex++) if (Local(parallel[childIndex])) return true;
            }
            else if (Local(step)) return true;
        }
        return false;

        static bool Local(JsonElement step)
        {
            string? name = null;
            if (step.ValueKind == JsonValueKind.String) name = step.GetString();
            else if (step.ValueKind == JsonValueKind.Array && step.GetArrayLength() is 1 or 2
                && step[0].ValueKind == JsonValueKind.String) name = step[0].GetString();
            else if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("tool", out var tool)
                && tool.ValueKind == JsonValueKind.String) name = tool.GetString();
            return name is null or "secrets_exec" or "secrets_import" or "process_run_isolated" or TlbxMcpProcessWaitTool.ToolName
                or TlbxMcpFileCallTool.ToolName or TlbxMcpArtifactSaveTool.ToolName or TlbxMcpOutputFileTool.ToolName
                or "update_apply" or "workflow_run";
        }
    }

    private static Dictionary<string, JsonElement> Arguments(JsonObject value)
    {
        var json = JsonSerializer.SerializeToElement(value, McpJsonContext.Default.JsonObject);
        using var properties = json.EnumerateObject();
        return properties.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
    }

    internal static ValueTask<CallToolResult> CallUpstreamAsync(McpClient upstream, string name,
        IDictionary<string, JsonElement> arguments, CancellationToken ct)
        => TlbxMcpStdioCommand.ForwardAsync(upstream, new JsonRpcRequest
        {
            Id = new RequestId(0), Method = "tools/call",
            Params = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = new JsonObject(arguments.Select(pair => KeyValuePair.Create(pair.Key, JsonNode.Parse(JsonMarshal.GetRawUtf8Value(pair.Value)))))
            }
        }, McpClientJsonContext.Default.CallToolResult, ct);

    internal static ValueTask<CallToolResult> InvokeNativeStepAsync(McpClient upstream, CallToolRequestParams call, CancellationToken ct,
        IReadOnlyDictionary<string, JsonElement>? inheritedScope = null, IReadOnlyDictionary<string, Tool>? catalog = null)
    {
        if (inheritedScope is { Count: > 0 } && catalog?.TryGetValue(call.Name, out var tool) == true &&
            tool.InputSchema.TryGetProperty("properties", out var properties))
        {
            var values = call.Arguments is null ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(call.Arguments, StringComparer.Ordinal);
            var browserScoped = properties.TryGetProperty("previewName", out _);
            foreach (var field in new[] { "targetSessionId", "previewName" })
                if (properties.TryGetProperty(field, out _) && inheritedScope.TryGetValue(field, out var scope))
                {
                    if (values.TryGetValue(field, out var explicitValue))
                    {
                        if (browserScoped && (explicitValue.ValueKind != JsonValueKind.String || scope.ValueKind != JsonValueKind.String ||
                            !string.Equals(explicitValue.GetString(), scope.GetString(), StringComparison.Ordinal)))
                            throw new ArgumentException("Wrapped browser call conflicts with workflow " + field + ".");
                    }
                    else values[field] = scope;
                }
            call = new CallToolRequestParams { Name = call.Name, Arguments = values };
        }
        if (call.Name is "secrets_exec" or "secrets_import") return TlbxMcpVaultTools.InvokeLocalAsync(upstream, call, ct);
        if (call.Name == "process_run_isolated") return InvokeProcessAsync(upstream, call, inheritedScope, ct);
        if (call.Name == TlbxMcpProcessWaitTool.ToolName) return TlbxMcpProcessWaitTool.InvokeLocalAsync(call, ct);
        if (call.Name == TlbxMcpFileCallTool.ToolName) return TlbxMcpFileCallTool.InvokeLocalAsync(call,
            (name, values, token) => InvokeNativeStepAsync(upstream, new CallToolRequestParams { Name = name, Arguments = values }, token, inheritedScope, catalog), ct);
        if (call.Name == TlbxMcpArtifactSaveTool.ToolName) return TlbxMcpArtifactSaveTool.InvokeLocalAsync(call,
            (name, values, token) => CallUpstreamAsync(upstream, name, values, token), ct);
        if (call.Name == TlbxMcpOutputFileTool.ToolName) return TlbxMcpOutputFileTool.InvokeLocalAsync(call,
            (name, values, token) => InvokeNativeStepAsync(upstream, new CallToolRequestParams { Name = name, Arguments = values }, token, inheritedScope, catalog), ct);
        if (call.Name == "update_apply") return TlbxMcpUpdateWorkflow.InvokeAsync(call,
            (name, values, token) => CallUpstreamAsync(upstream, name, values, token), ct);
        return CallUpstreamAsync(upstream, call.Name, call.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal), ct);
    }

    private static async ValueTask<CallToolResult> InvokeProcessAsync(McpClient upstream, CallToolRequestParams call,
        IReadOnlyDictionary<string, JsonElement>? scope, CancellationToken ct)
    {
        if (scope is null) return await TlbxMcpIsolatedProcessTool.InvokeLocalAsync(call, ct).ConfigureAwait(false);
        var preview = scope.TryGetValue("previewName", out var named) ? named.GetString()! : "default";
        var exported = await CallUpstreamAsync(upstream, "context_export", Arguments(new JsonObject
            { ["previewName"] = preview, ["format"] = "json" }), ct).ConfigureAwait(false);
        if (exported.IsError == true) return exported; // No callback was launched.
        if (exported.StructuredContent is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("baseUrl", out var baseUrl) || baseUrl.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(baseUrl.GetString(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return McpApiResult.Error("TLBX_MCP_WORKFLOW_CONTEXT", "Verified context export is missing its base URL. No process was launched.");
        var session = scope.TryGetValue("targetSessionId", out var target) ? target.GetString()
            : data.TryGetProperty("sessionId", out var self) && self.ValueKind == JsonValueKind.String ? self.GetString() : null;
        return await TlbxMcpIsolatedProcessTool.InvokeLocalAsync(call, ct, new IsolatedRunContext
        {
            BaseUrl = baseUrl.GetString()!, SessionId = session, PreviewName = preview
        }).ConfigureAwait(false);
    }

    private static string Detail(CallToolResult result) => result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "No diagnostic was returned.";
}
