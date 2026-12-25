using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Ai.Tlbx.Ade.Server.Services.Mcp;

/// <summary>The native local MCP adapter; no shell, provider flags or global configuration writes.</summary>
internal static class TlbxMcpStdioCommand
{
    internal const string StartupErrorFileName = "startup-error.txt";

    internal static int Run(string[] args)
    {
        var startupErrorPath = TryGetStartupErrorPath(args);
        TryDeleteStartupError(startupErrorPath);
        try
        {
            if (args is ["bootstrap"]) return TlbxMcpInstallation.Run("generic");
            if (args is ["install", var client]) return TlbxMcpInstallation.Run(client);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            return RunAsync(args, input, output, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            var diagnostic = FormatStartupError(error);
            TryWriteStartupError(startupErrorPath, diagnostic);
            Console.Error.WriteLine(diagnostic);
            return 1;
        }
    }

    internal static string? TryGetStartupErrorPath(string[] args)
    {
        for (var index = 0; index + 1 < args.Length; index++)
        {
            if (args[index] != "--credentials-file") continue;
            var credentialsPath = args[index + 1];
            if (!string.IsNullOrWhiteSpace(credentialsPath) && Path.IsPathFullyQualified(credentialsPath))
            {
                var directory = Path.GetDirectoryName(credentialsPath);
                if (!string.IsNullOrEmpty(directory)) return Path.Combine(directory, StartupErrorFileName);
            }
            break;
        }
        return null;
    }

    internal static string FormatStartupError(Exception error)
    {
        var message = error.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var summary = message.StartsWith("TLBX_MCP_", StringComparison.Ordinal)
            ? message
            : $"{error.GetType().Name}: {message}";
        if (error.InnerException is { } inner && !string.IsNullOrWhiteSpace(inner.Message))
        {
            var innerMessage = inner.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (!summary.Contains(innerMessage, StringComparison.Ordinal))
            {
                summary += $" ({inner.GetType().Name}: {innerMessage})";
            }
        }
        return summary.Length > 500 ? summary[..500] : summary;
    }

    private static void TryDeleteStartupError(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.Delete(path); }
        catch { /* best effort */ }
    }

    private static void TryWriteStartupError(string? path, string diagnostic)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.WriteAllText(path, diagnostic, new UTF8Encoding(false)); }
        catch { /* best effort */ }
    }

    // Each connection owns its cookie authority and optional TLS pin; sharing a global
    // client would mix credentials and trust across independent MCP runtimes.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "IDISP014:Use a single instance of HttpClient", Justification = "Connection-specific cookies, certificate authority and identity handlers require isolated clients.")]
    internal static async Task<int> RunAsync(string[] args, Stream input, Stream output, CancellationToken cancellationToken)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("mt mcp bootstrap  (vendor-neutral JSON descriptor; register it with your client's native MCP command)");
            Console.WriteLine("mt mcp install codex|claude  (project-scoped setup for a terminal agent)");
            Console.WriteLine("mt mcp --stdio [--url https://localhost:PORT] [--operator] [--certificate-sha256 HEX] [--credentials-file PRIVATE_JSON]");
            Console.WriteLine("Authentication: private credential file or inherited MT_API_KEY/MT_TOKEN; MT_SESSION_ID is never identity evidence.");
            Console.WriteLine("Shared backends require trusted per-runtime credentials delivered through a private file.");
            return 0;
        }
        var options = McpStdioOptions.Parse(args);
        var cookies = new CookieContainer();
        var credentials = new McpStdioCredentials(options, cookies);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var freshness = new McpStdioFreshness(Startup.CliCommands.GetVersion());
        using var context = options.OperatorMode ? null : new McpStdioRuntimeContext(
            () =>
            {
                var client = new HttpClient(CreateHttpHandler(options, cookies), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
                credentials.Configure(client);
                return client;
            },
            credentials,
            options);
        await using var upstreamSession = new McpStdioUpstreamSession(cookies, credentials, options, context, freshness);
        McpClient initialUpstream;
        try
        {
            if (context is not null) await context.EnsureAsync(force: true, lifetime.Token).ConfigureAwait(false);
            initialUpstream = await upstreamSession.ConnectAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (ExplainPinMismatch(options, error) is var explained && !ReferenceEquals(explained, error))
        {
            throw explained;
        }
        var services = new ServiceCollection();
        services.AddLogging();
        var proxy = services.AddMcpServer(server =>
        {
            server.ServerInfo = new() { Name = "TLBX native MCP adapter", Version = Startup.CliCommands.GetVersion() };
            server.ServerInstructions = initialUpstream.ServerInstructions;
        }).WithStreamServerTransport(input, output);
        ConfigureForwarding(
            proxy,
            initialUpstream,
            upstreamSession.GetClientAsync,
            upstreamSession.ReconnectAsync,
            context,
            freshness);
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<McpServer>();
        freshness.Attach(server);
        var renewal = RenewWhileAliveAsync(context, upstreamSession, lifetime.Token);
        try { await server.RunAsync(lifetime.Token).ConfigureAwait(false); }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }
        return 0;
    }

    internal static void ConfigureForwarding(IMcpServerBuilder builder, McpClient upstream, McpStdioRuntimeContext? context = null,
        McpStdioFreshness? freshness = null) =>
        ConfigureForwarding(builder, upstream, _ => ValueTask.FromResult(upstream), null, context, freshness);

    internal static void ConfigureForwarding(
        IMcpServerBuilder builder,
        McpClient initialUpstream,
        Func<CancellationToken, ValueTask<McpClient>> getUpstream,
        Func<McpClient, CancellationToken, ValueTask<McpClient>>? reconnectUpstream,
        McpStdioRuntimeContext? context = null,
        McpStdioFreshness? freshness = null)
    {
        freshness ??= new McpStdioFreshness(Startup.CliCommands.GetVersion());
        freshness.Initialize(initialUpstream.ServerInfo?.Version ?? "unknown");
        // Forward one protocol request with its original parameters and metadata.
        // Preserve cursors and opaque URIs instead of flattening/prefetching lists.
        builder.Services.Configure<McpServerOptions>(options => options.Capabilities = new ServerCapabilities
        {
            Tools = initialUpstream.ServerCapabilities.Tools is null ? null : new ToolsCapability { ListChanged = true },
            Resources = initialUpstream.ServerCapabilities.Resources is null ? null : new ResourcesCapability(),
            Prompts = initialUpstream.ServerCapabilities.Prompts is null ? null : new PromptsCapability(),
            Completions = initialUpstream.ServerCapabilities.Completions
        });
        if (initialUpstream.ServerCapabilities.Tools is not null)
            builder.WithListToolsHandler(async (request, ct) =>
                {
                    freshness.Attach(request.Server);
                    var result = await ExecuteWithReconnectAsync(
                        getUpstream, reconnectUpstream, retryAfterReconnect: true,
                        (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.ListToolsResult, token),
                        ct).ConfigureAwait(false);
                    var isTwoTier = result.Tools.Any(tool => tool.Name == TlbxMcpDiscoverTool.ToolName);
                    if (isTwoTier)
                    {
                        result.Tools = result.Tools.Select(tool => tool.Name == "update_apply" ? TlbxMcpUpdateWorkflow.ProtocolTool : tool).ToList();
                        return result;
                    }
                    result.Tools = result.Tools.Where(tool => tool.Name is not ("process_run_isolated" or TlbxMcpProcessWaitTool.ToolName or TlbxMcpFileCallTool.ToolName or TlbxMcpArtifactSaveTool.ToolName or TlbxMcpOutputFileTool.ToolName)).ToList();
                    result.Tools = result.Tools.Select(tool => tool.Name == "update_apply" ? TlbxMcpUpdateWorkflow.ProtocolTool : tool).ToList();
                    if (request.Params?.Cursor is null)
                    {
                        result.Tools.Add(TlbxMcpIsolatedProcessTool.ProtocolTool);
                        result.Tools.Add(TlbxMcpProcessWaitTool.Definition);
                        result.Tools.Add(TlbxMcpFileCallTool.Definition);
                        result.Tools.Add(TlbxMcpArtifactSaveTool.Definition);
                        result.Tools.Add(TlbxMcpOutputFileTool.Definition);
                    }
                    return result;
                })
                .WithCallToolHandler(async (request, ct) =>
                {
                    freshness.Attach(request.Server);
                    try
                    {
                        var callParams = request.Params;
                        var isToolCallWrapper = callParams?.Name == TlbxMcpCallTool.ToolName;
                        var effectiveParams = callParams;
                        var unwrappedLocal = false;
                        if (isToolCallWrapper && TryUnwrapNativeSubtool(callParams!, out var unwrapped, out var unwrapError))
                        {
                            if (unwrapError is not null) return unwrapError;
                            effectiveParams = unwrapped;
                            unwrappedLocal = true;
                        }
                        var native = context is null ? null : await context.ResolveNativeCallAsync(request.JsonRpcRequest, effectiveParams?.Name == "context_repair", ct).ConfigureAwait(false);
                        using var scope = context?.EnterNativeScope(native);
                        if (effectiveParams?.Name == "process_run_isolated")
                            return await TlbxMcpIsolatedProcessTool.InvokeLocalAsync(effectiveParams, ct).ConfigureAwait(false);
                        if (effectiveParams?.Name == TlbxMcpProcessWaitTool.ToolName)
                            return await TlbxMcpProcessWaitTool.InvokeLocalAsync(effectiveParams, ct).ConfigureAwait(false);
                        if (effectiveParams?.Name is "secrets_exec" or "secrets_import" or TlbxMcpFileCallTool.ToolName or TlbxMcpArtifactSaveTool.ToolName or TlbxMcpOutputFileTool.ToolName)
                            return await ExecuteWithReconnectAsync(
                                getUpstream, reconnectUpstream, retryAfterReconnect: false,
                                (upstream, token) => TlbxMcpNativeWorkflow.InvokeNativeStepAsync(upstream, effectiveParams, token),
                                ct).ConfigureAwait(false);
                        if (effectiveParams?.Name == "context_repair" && context is not null)
                            await context.EnsureAsync(force: true, ct).ConfigureAwait(false);
                        if (effectiveParams?.Name == "workflow_run")
                        {
                            if (TlbxMcpNativeWorkflow.RequiresCallerLocalExecution(effectiveParams))
                                return await ExecuteWithReconnectAsync(
                                    getUpstream, reconnectUpstream, retryAfterReconnect: false,
                                    (upstream, token) => TlbxMcpNativeWorkflow.InvokeAsync(effectiveParams, upstream, token),
                                    ct).ConfigureAwait(false);
                            return await ExecuteWithReconnectAsync(
                                getUpstream, reconnectUpstream, retryAfterReconnect: false,
                                (upstream, token) => unwrappedLocal
                                    ? TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, "workflow_run", effectiveParams.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal), token)
                                    : ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.CallToolResult, token),
                                ct).ConfigureAwait(false);
                        }
                        if (effectiveParams?.Name == "update_apply")
                            return await TlbxMcpUpdateWorkflow.InvokeAsync(effectiveParams,
                                (name, arguments, token) => ExecuteWithReconnectAsync(
                                    getUpstream, reconnectUpstream, retryAfterReconnect: IsReadOnlyToolForReconnect(name),
                                    (upstream, innerToken) => TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, name, arguments, innerToken),
                                    token),
                                ct).ConfigureAwait(false);
                        if (effectiveParams?.Name == TlbxMcpDiscoverTool.ToolName)
                        {
                            var discovered = await ExecuteWithReconnectAsync(
                                getUpstream, reconnectUpstream, retryAfterReconnect: true,
                                (upstream, token) => unwrappedLocal
                                    ? TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, TlbxMcpDiscoverTool.ToolName, effectiveParams.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal), token)
                                    : ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.CallToolResult, token),
                                ct).ConfigureAwait(false);
                            return PatchDiscoveredNativeSchemas(discovered);
                        }
                        var retrySafe = IsReadOnlyToolForReconnect(effectiveParams?.Name);
                        var result = await ExecuteWithReconnectAsync(
                            getUpstream, reconnectUpstream, retryAfterReconnect: retrySafe,
                            (upstream, token) => unwrappedLocal
                                ? TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, effectiveParams!.Name, effectiveParams.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal), token)
                                : ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.CallToolResult, token),
                            ct).ConfigureAwait(false);
                        return effectiveParams?.Name is "context_get" or "context_repair"
                            ? freshness.DescribeContext(result) : result;
                    }
                    catch (InvalidOperationException error) when (
                        error.Message.StartsWith("TLBX_MCP_", StringComparison.Ordinal) ||
                        error.Message.StartsWith("TLBX_CONTEXT_", StringComparison.Ordinal))
                    {
                        // Preserve our actionable, controlled identity errors.
                        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = error.Message }] };
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested &&
                        error is HttpRequestException or IOException or McpException or TimeoutException or TaskCanceledException)
                    {
                        return new CallToolResult
                        {
                            IsError = true,
                            Content = [new TextContentBlock { Text = "TLBX_MCP_TRANSPORT_ERROR: " + error.Message }]
                        };
                    }
                });
        if (initialUpstream.ServerCapabilities.Resources is not null)
        {
            builder.WithListResourcesHandler(async (request, ct) => await WithNativeScopeAsync(context, request.JsonRpcRequest,
                    () => ExecuteWithReconnectAsync(getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.ListResourcesResult, token), ct), ct).ConfigureAwait(false))
                .WithListResourceTemplatesHandler(async (request, ct) => await ExecuteWithReconnectAsync(
                    getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.ListResourceTemplatesResult, token), ct).ConfigureAwait(false))
                .WithReadResourceHandler(async (request, ct) => await WithNativeScopeAsync(context, request.JsonRpcRequest,
                    () => ExecuteWithReconnectAsync(getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.ReadResourceResult, token), ct), ct).ConfigureAwait(false));
        }
        if (initialUpstream.ServerCapabilities.Prompts is not null)
            builder.WithListPromptsHandler(async (request, ct) => await ExecuteWithReconnectAsync(
                    getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.ListPromptsResult, token), ct).ConfigureAwait(false))
                .WithGetPromptHandler(async (request, ct) => await WithNativeScopeAsync(context, request.JsonRpcRequest,
                    () => ExecuteWithReconnectAsync(getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.GetPromptResult, token), ct), ct).ConfigureAwait(false));
        if (initialUpstream.ServerCapabilities.Completions is not null)
            builder.WithCompleteHandler(async (request, ct) => await WithNativeScopeAsync(context, request.JsonRpcRequest,
                () => ExecuteWithReconnectAsync(getUpstream, reconnectUpstream, true, (upstream, token) => ForwardAsync(upstream, request.JsonRpcRequest, McpClientJsonContext.Default.CompleteResult, token), ct), ct).ConfigureAwait(false));
    }

    internal static bool IsReadOnlyToolForReconnect(string? name) => name is
        "context_get" or "context_repair" or TlbxMcpDiscoverTool.ToolName or
        "sessions_list" or "session_state" or "session_activity" or "sessions_attention" or
        "repos_list" or "background_list" or
        "agent_history" or "agent_session_status" or "agent_sessions_list" or "agent_capabilities" or "agent_usage" or
        "bench_read" or "status_list" or "work_list" or "checkpoints_list" or "control_plane_get" or "control_events" or
        "artifacts_list" or "artifact_read" or
        "browser_status" or "browser_url" or "browser_previews" or
        "android_devices" or "android_ui_tree" or "android_logcat" or
        "terminal_tail" or "terminal_buffer" or "update_status";

    internal static bool IsReconnectableUpstreamFailure(Exception error, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (error is ObjectDisposedException or HttpRequestException or IOException or McpException or TimeoutException or TaskCanceledException)
            return true;
        if (error is InvalidOperationException invalid)
        {
            if (invalid.Message.StartsWith("TLBX_MCP_CONTEXT_UNAVAILABLE", StringComparison.Ordinal) ||
                invalid.Message.StartsWith("TLBX_MCP_CONTEXT_REVOKED", StringComparison.Ordinal))
                return true;
            if (!invalid.Message.StartsWith("TLBX_MCP_", StringComparison.Ordinal) &&
                !invalid.Message.StartsWith("TLBX_CONTEXT_", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static async ValueTask<T> ExecuteWithReconnectAsync<T>(
        Func<CancellationToken, ValueTask<McpClient>> getUpstream,
        Func<McpClient, CancellationToken, ValueTask<McpClient>>? reconnectUpstream,
        bool retryAfterReconnect,
        Func<McpClient, CancellationToken, ValueTask<T>> operation,
        CancellationToken ct)
    {
        var client = await getUpstream(ct).ConfigureAwait(false);
        try
        {
            return await operation(client, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (reconnectUpstream is not null && IsReconnectableUpstreamFailure(error, ct))
        {
            Console.Error.WriteLine("TLBX_MCP_RECONNECT: Upstream failure (" + error.GetType().Name + "): " + error.Message);
            var reconnected = await reconnectUpstream(client, ct).ConfigureAwait(false);
            if (retryAfterReconnect || error is ObjectDisposedException)
            {
                return await operation(reconnected, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException(
                "TLBX_MCP_RECONNECTED: Upstream tlbx MCP connection was re-established after a server restart. Inspect outcome before retrying this mutation.");
        }
    }

    internal static async ValueTask<TResult> ForwardAsync<TResult>(McpClient upstream, JsonRpcRequest incoming, JsonTypeInfo<TResult> resultType, CancellationToken ct)
    {
        var id = "tlbx-proxy-" + Guid.NewGuid().ToString("N");
        try
        {
            var response = await upstream.SendRequestAsync(new JsonRpcRequest { Id = new RequestId(id), Method = incoming.Method,
                Params = incoming.Params?.DeepClone() }, ct).ConfigureAwait(false);
            return response.Result is { } result ? result.Deserialize(resultType)!
                : throw new InvalidOperationException("TLBX_MCP_PROTOCOL: Empty upstream response.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("TLBX_MCP_REQUEST_CANCELLED: " + incoming.Method + " upstream=" + id);
            // The SDK's token callback sends cancellation fire-and-forget. Await
            // the actual notification while the connection is alive so a native
            // cancellation does not strand the upstream operation.
            try
            {
                using var delivery = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await upstream.SendMessageAsync(new JsonRpcNotification { Method = NotificationMethods.CancelledNotification,
                    Params = new JsonObject { ["requestId"] = id } }, delivery.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or InvalidOperationException or McpException or OperationCanceledException)
            { Console.Error.WriteLine("TLBX_MCP_CANCEL: Upstream cancellation notification could not be delivered."); }
            throw;
        }
    }

    private static readonly Dictionary<string, Tool> NativeToolOverrides = new(StringComparer.Ordinal)
    {
        ["process_run_isolated"] = TlbxMcpIsolatedProcessTool.ProtocolTool,
        [TlbxMcpProcessWaitTool.ToolName] = TlbxMcpProcessWaitTool.Definition,
        [TlbxMcpFileCallTool.ToolName] = TlbxMcpFileCallTool.Definition,
        [TlbxMcpArtifactSaveTool.ToolName] = TlbxMcpArtifactSaveTool.Definition,
        [TlbxMcpOutputFileTool.ToolName] = TlbxMcpOutputFileTool.Definition,
        ["update_apply"] = TlbxMcpUpdateWorkflow.ProtocolTool
    };

    private static bool TryUnwrapNativeSubtool(CallToolRequestParams wrapper, out CallToolRequestParams? unwrapped, out CallToolResult? error)
    {
        unwrapped = null;
        error = null;
        var args = wrapper.Arguments;
        if (args is null || !args.TryGetValue("tool", out var toolVal) || toolVal.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(toolVal.GetString()))
            return false;
        var name = toolVal.GetString()!.Trim();
        if (name is not ("secrets_exec" or "secrets_import" or "process_run_isolated" or TlbxMcpProcessWaitTool.ToolName or TlbxMcpFileCallTool.ToolName
            or TlbxMcpArtifactSaveTool.ToolName or TlbxMcpOutputFileTool.ToolName or "update_apply"
            or "workflow_run" or "context_get" or "context_repair" or TlbxMcpDiscoverTool.ToolName))
            return false;
        if (args.Keys.Any(key => key is not ("tool" or "arguments")))
        {
            error = McpApiResult.Error("TLBX_MCP_INVALID_ARGUMENT", "Unknown argument. Allowed: tool, arguments.");
            return true;
        }
        var inner = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (args.TryGetValue("arguments", out var rawArgs) && rawArgs.ValueKind != JsonValueKind.Null)
        {
            if (rawArgs.ValueKind != JsonValueKind.Object)
            {
                error = McpApiResult.Error("TLBX_MCP_INVALID_ARGUMENT", "arguments must be a JSON object.");
                return true;
            }
            using var properties = rawArgs.EnumerateObject();
            foreach (var property in properties)
            {
                inner[property.Name] = property.Value.Clone();
            }
        }
        unwrapped = new CallToolRequestParams { Name = name, Arguments = inner };
        return true;
    }

    private static CallToolResult PatchDiscoveredNativeSchemas(CallToolResult result)
    {
        if (result.IsError == true || result.StructuredContent is not { ValueKind: JsonValueKind.Object } structured)
            return result;
        if (JsonNode.Parse(structured.GetRawText()) is not JsonObject root || root["tools"] is not JsonArray toolsArray)
            return result;
        var changed = false;
        foreach (var node in toolsArray)
        {
            if (node is not JsonObject entry || entry["name"]?.GetValue<string>() is not { } name
                || !NativeToolOverrides.TryGetValue(name, out var nativeTool))
                continue;
            entry["description"] = nativeTool.Description ?? "";
            if (entry.ContainsKey("inputSchema"))
            {
                entry["inputSchema"] = JsonNode.Parse(nativeTool.InputSchema.GetRawText());
            }
            changed = true;
        }
        return changed ? McpApiResult.Structured(root) : result;
    }

    private static async ValueTask<T> WithNativeScopeAsync<T>(McpStdioRuntimeContext? context, JsonRpcRequest request, Func<ValueTask<T>> operation, CancellationToken ct)
    {
        var native = context is null ? null : await context.ResolveNativeCallAsync(request, false, ct).ConfigureAwait(false);
        using var scope = context?.EnterNativeScope(native);
        return await operation().ConfigureAwait(false);
    }

    private static async Task RenewWhileAliveAsync(McpStdioRuntimeContext? context, McpStdioUpstreamSession upstreamSession, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            var lastTick = DateTimeOffset.UtcNow;
            var ticksSinceRenew = 0;
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var now = DateTimeOffset.UtcNow;
                var wallGap = now - lastTick;
                lastTick = now;
                ticksSinceRenew++;

                // Detect machine sleep/standby/hibernate resume (> 90s gap on a 60s timer).
                var wokeFromSleep = wallGap > TimeSpan.FromSeconds(90);
                if (!wokeFromSleep && ticksSinceRenew < 4)
                {
                    continue;
                }
                ticksSinceRenew = 0;

                try
                {
                    if (wokeFromSleep)
                    {
                        context?.ResetHttpClient();
                        await upstreamSession.ReconnectCurrentAsync(ct).ConfigureAwait(false);
                    }
                    else if (context is not null)
                    {
                        await context.EnsureAsync(force: true, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is HttpRequestException or InvalidOperationException or IOException or McpException or TaskCanceledException or TimeoutException)
                {
                    // Retry only identity/connection maintenance on a later tick/request.
                    // Application requests are never replayed automatically.
                    Console.Error.WriteLine("TLBX_MCP_CONTEXT_RENEWAL: " + error.Message);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal static HttpClientHandler CreateHttpHandler(McpStdioOptions options, CookieContainer cookies)
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            UseProxy = !McpStdioOptions.IsLoopbackOrigin(options.Origin)
        };
        if (options.CertificateSha256 is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (ValidatePinnedCertificate(certificate, errors, options.CertificateSha256))
                {
                    options.ClearPinMismatch();
                    return true;
                }
                if (certificate is not null) options.RecordPinMismatch(certificate);
                return false;
            };
        }
        return handler;
    }

    internal static bool IsPinMismatchFailure(McpStdioOptions options, Exception error) =>
        options.PinMismatchIssuer is not null && FindInChain<System.Security.Authentication.AuthenticationException>(error);

    /// <summary>Names the foreign certificate behind a TLS pin failure; antivirus HTTPS scanning commonly re-signs loopback traffic.</summary>
    internal static Exception ExplainPinMismatch(McpStdioOptions options, Exception error)
    {
        if (options.PinMismatchIssuer is not { } issuer ||
            !FindInChain<System.Security.Authentication.AuthenticationException>(error))
        {
            return error;
        }
        var authority = options.Origin.GetLeftPart(UriPartial.Authority);
        string remediation;
        if (McpStdioOptions.IsLoopbackOrigin(options.Origin))
        {
            var port = options.Origin.Port.ToString(CultureInfo.InvariantCulture);
            var exclusion = options.Origin.Host.Equals("127.0.0.1", StringComparison.Ordinal)
                ? $"https://127.0.0.1:{port}/*"
                : $"https://127.0.0.1:{port}/* (and {authority}/*)";
            remediation = $"Antivirus HTTPS scanning or a proxy is likely intercepting loopback traffic: exclude {exclusion} from HTTPS scanning, or stop the other process serving this port.";
        }
        else
        {
            remediation = "A TLS-inspecting proxy or another service may be intercepting traffic to this endpoint.";
        }
        return new InvalidOperationException(
            $"TLBX_MCP_TLS_INTERCEPTED: {authority} presented a certificate issued by '{issuer}' instead of the pinned tlbx certificate. {remediation}",
            error);
    }

    private static bool FindInChain<T>(Exception? error) where T : Exception
    {
        for (; error is not null; error = error.InnerException)
            if (error is T) return true;
        return false;
    }

    internal static bool ValidatePinnedCertificate(X509Certificate2? certificate, SslPolicyErrors errors, string fingerprint) =>
        certificate is not null && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0 &&
        string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), fingerprint, StringComparison.OrdinalIgnoreCase);
}

internal sealed class McpStdioOptions
{
    internal required Uri Origin { get; init; }
    internal required string BaseUrl { get; init; }
    internal string? ApiKey { get; init; }
    internal string? CookieSeed { get; init; }
    internal string? BootstrapToken { get; init; }
    internal string? CertificateSha256 { get; init; }
    internal bool OperatorMode { get; init; }
    internal string? CacheDirectory { get; init; }
    internal string? CredentialsFile { get; init; }

    private string? _pinMismatchIssuer;
    internal string? PinMismatchIssuer => Volatile.Read(ref _pinMismatchIssuer);
    internal void RecordPinMismatch(X509Certificate2 certificate)
    {
        var simpleName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: true);
        var issuer = string.IsNullOrWhiteSpace(simpleName) ? certificate.Issuer : simpleName;
        Volatile.Write(ref _pinMismatchIssuer, string.IsNullOrWhiteSpace(issuer) ? "unknown issuer" : issuer);
    }
    internal void ClearPinMismatch() => Volatile.Write(ref _pinMismatchIssuer, null);

    internal static McpStdioOptions Parse(string[] args)
    {
        var files = args.Select((value, index) => (value, index)).Where(item => item.value == "--credentials-file").ToArray();
        if (files.Length > 1 || (files.Length == 1 && files[0].index + 1 >= args.Length))
            throw new ArgumentException("TLBX_MCP_CREDENTIALS: Supply one complete --credentials-file argument.");
        var values = files.Length == 1 ? ReadCredentialsFile(args[files[0].index + 1]) : null;
        string? Value(string name) => values is null ? Environment.GetEnvironmentVariable(name) : values.GetValueOrDefault(name);
        var url = Value("MT_BASE_URL")
            ?? "https://localhost:" + (Environment.GetEnvironmentVariable("MT_PORT") ?? "2000");
        var fingerprint = Value("TLBX_MCP_CERT_SHA256");
        var stdio = false;
        var operatorMode = false;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--credentials-file" when index + 1 < args.Length: index++; break;
                case "--stdio": stdio = true; break;
                case "--operator": operatorMode = true; break;
                case "--url" when index + 1 < args.Length: url = args[++index]; break;
                case "--certificate-sha256" when index + 1 < args.Length: fingerprint = args[++index]; break;
                default: throw new ArgumentException("TLBX_MCP_USAGE: Unknown or incomplete argument. Use mt mcp --help.");
            }
        }
        if (!stdio) throw new ArgumentException("TLBX_MCP_USAGE: Select --stdio.");
        var origin = ValidateOrigin(url, operatorMode);
        if (fingerprint is not null)
        {
            fingerprint = fingerprint.Replace(":", "", StringComparison.Ordinal);
            if (fingerprint.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit))
                throw new ArgumentException("TLBX_MCP_CERTIFICATE: Expected a SHA256 certificate fingerprint.");
        }
        if (values is null && Value("TLBX_MCP_BOOTSTRAP")?.StartsWith("TLBXMCP-LAUNCH1.", StringComparison.Ordinal) == true)
            throw new ArgumentException("TLBX_MCP_CREDENTIALS: Runtime launch authority must be supplied through a private credential file.");
        var key = Value("MT_API_KEY");
        var cookie = Value("MT_TOKEN");
        if (string.IsNullOrWhiteSpace(key) && string.IsNullOrWhiteSpace(cookie))
            throw new ArgumentException("TLBX_MCP_AUTH_REQUIRED: Inherit MT_API_KEY or MT_TOKEN from the owning tlbx environment.");
        return new McpStdioOptions
        {
            Origin = origin, BaseUrl = url.TrimEnd('/'), ApiKey = key, CookieSeed = cookie, OperatorMode = operatorMode,
            BootstrapToken = Value("TLBX_MCP_BOOTSTRAP"), CertificateSha256 = fingerprint,
            CacheDirectory = Value("TLBX_CLI_AUTH_CACHE_DIR"),
            CredentialsFile = files.Length == 1 ? args[files[0].index + 1] : null
        };
    }

    internal static bool IsLoopbackOrigin(Uri origin) =>
        origin.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(origin.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    internal static Uri ValidateOrigin(string url, bool operatorMode = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
            (!operatorMode && origin.AbsolutePath != "/") ||
            (!operatorMode && !IsLoopbackOrigin(origin)))
            throw new ArgumentException("TLBX_MCP_ORIGIN: Use HTTPS without userinfo or query. Automatic runtime binding requires direct loopback without a path; remote or proxy-prefixed owner calls require explicit --operator and explicit targets.");
        return new Uri(origin.AbsoluteUri.TrimEnd('/') + "/");
    }

    internal Uri Endpoint(string path) => new(Origin, path.TrimStart('/'));

    internal static Dictionary<string, string> ReadCredentialsFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new ArgumentException("TLBX_MCP_CREDENTIALS: Expected an absolute regular private credential file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 65536) throw new ArgumentException("TLBX_MCP_CREDENTIALS: Credential file is too large.");
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new InvalidOperationException("TLBX_MCP_CREDENTIALS: Cannot identify current user.");
            var security = stream.GetAccessControl();
            var permitted = new HashSet<string>(StringComparer.Ordinal) { owner.Value, "S-1-5-18", "S-1-5-32-544" };
            var unsafeAccess = security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier fileOwner || !permitted.Contains(fileOwner.Value);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                unsafeAccess |= rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData | FileSystemRights.AppendData |
                        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.Delete)) != 0 &&
                    !permitted.Contains(rule.IdentityReference.Value);
            if (unsafeAccess)
                throw new UnauthorizedAccessException("TLBX_MCP_CREDENTIALS: Credential file must be accessible only by its owner, SYSTEM or administrators.");
        }
        else if ((File.GetUnixFileMode(stream.SafeFileHandle) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                     UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new UnauthorizedAccessException("TLBX_MCP_CREDENTIALS: Credential file must have owner-only permissions.");
        var values = JsonSerializer.Deserialize(stream, McpClientJsonContext.Default.DictionaryStringString)
            ?? throw new ArgumentException("TLBX_MCP_CREDENTIALS: Empty credential file.");
        string[] allowed = ["MT_BASE_URL", "MT_TOKEN", "MT_API_KEY", "TLBX_MCP_CERT_SHA256", "TLBX_MCP_BOOTSTRAP", "TLBX_CLI_AUTH_CACHE_DIR"];
        if (!values.ContainsKey("MT_BASE_URL") || values.Any(pair => !allowed.Contains(pair.Key, StringComparer.Ordinal) || pair.Value is null || pair.Value.Any(char.IsControl)))
            throw new ArgumentException("TLBX_MCP_CREDENTIALS: Unexpected or malformed credential fields.");
        return values;
    }
}

internal sealed class McpStdioRuntimeContext : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<HttpClient>? _httpFactory;
    private readonly HttpClient? _injectedHttp;
    private HttpClient? _ownedHttp;
    private readonly McpStdioCredentials _credentials;
    private readonly McpStdioOptions _options;
    private McpContextResponse? _binding;
    private bool _bootstrapUsed;
    private readonly AsyncLocal<McpNativeCallBinding?> _nativeScope = new();
    internal McpNativeCallBinding? CurrentNativeScope => _nativeScope.Value;

    private HttpClient ActiveHttp => _ownedHttp ?? _injectedHttp!;

    private bool HasReusableLaunchCapability =>
        _credentials.BootstrapToken?.StartsWith("TLBXMCP-LAUNCH1.", StringComparison.Ordinal) == true;

    internal McpStdioRuntimeContext(HttpClient http, McpStdioCredentials credentials, McpStdioOptions options)
    { _injectedHttp = http; _credentials = credentials; _options = options; }

    internal McpStdioRuntimeContext(Func<HttpClient> httpFactory, McpStdioCredentials credentials, McpStdioOptions options)
    { _httpFactory = httpFactory; _ownedHttp = httpFactory(); _credentials = credentials; _options = options; }

    public void Dispose()
    {
        _gate.Dispose();
        Interlocked.Exchange(ref _ownedHttp, null)?.Dispose();
    }

    internal void ResetHttpClient()
    {
        if (_httpFactory is null) return;
        var next = _httpFactory();
        Interlocked.Exchange(ref _ownedHttp, next)?.Dispose();
    }

    internal async Task<string> EnsureAsync(bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _credentials.ThrowIfRejected();
            if (!force && _binding is { } binding && binding.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1)) return binding.ContextToken;

            var reusableBootstrap = HasReusableLaunchCapability || !_bootstrapUsed ? _credentials.BootstrapToken : null;
            var request = new McpContextRequest
            {
                ProcessId = Environment.ProcessId,
                ContextToken = _binding?.ContextToken,
                BootstrapToken = _binding is null ? reusableBootstrap : null
            };

            using var response = await SendPreflightAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode && _binding is not null && response.StatusCode == HttpStatusCode.Conflict)
            {
                // After a server restart, crash, or host re-attach, the previous signed ContextToken
                // may be rejected by Renew(). Fall back to a fresh Bind() using the reusable launch
                // capability (TLBXMCP-LAUNCH1) or direct process ancestry verification.
                var rebindRequest = new McpContextRequest
                {
                    ProcessId = Environment.ProcessId,
                    ContextToken = null,
                    BootstrapToken = HasReusableLaunchCapability ? _credentials.BootstrapToken : null
                };
                using var fallbackResponse = await SendPreflightAsync(rebindRequest, ct).ConfigureAwait(false);
                if (fallbackResponse.IsSuccessStatusCode)
                {
                    return await CommitBindingAsync(fallbackResponse, isFallbackRebind: true, ct).ConfigureAwait(false);
                }
            }

            return await CommitBindingAsync(response, isFallbackRebind: false, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<string> CommitBindingAsync(HttpResponseMessage response, bool isFallbackRebind, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("TLBX_MCP_CONTEXT_UNAVAILABLE: Identity preflight returned HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ". No application request was executed.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var next = await JsonSerializer.DeserializeAsync(stream, McpClientJsonContext.Default.McpContextResponse, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("TLBX_MCP_CONTEXT_UNAVAILABLE: Empty identity response.");
        if (string.IsNullOrWhiteSpace(next.ContextToken) || next.Mode is not ("runtime" or "discovery") ||
            (_binding is not null && next.Mode != _binding.Mode) ||
            (_binding is not null && !isFallbackRebind && next.SessionId != _binding.SessionId))
            throw new InvalidOperationException("TLBX_MCP_CONTEXT_CHANGED: The server changed this connection's calling scope; restart the MCP connection.");
        if (!HasReusableLaunchCapability) _bootstrapUsed = true;
        _binding = next;
        return next.ContextToken;
    }

    internal static string CallerCodexHome(string? configuredHome) => string.IsNullOrWhiteSpace(configuredHome)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex") : configuredHome;

    internal async Task<McpNativeCallBinding?> ResolveNativeCallAsync(JsonRpcRequest request, bool fresh, CancellationToken ct)
    {
        await EnsureAsync(force: false, ct).ConfigureAwait(false);
        if (_binding?.Mode != "discovery") return null;
        var meta = request.Params?["_meta"] as JsonObject;
        if (meta?["threadId"] is not JsonValue value || !value.TryGetValue<string>(out var thread) || !Guid.TryParseExact(thread, "D", out _))
            throw new InvalidOperationException("TLBX_MCP_NATIVE_THREAD_REQUIRED: This shared-backend request has no verified native thread metadata. No operation was dispatched.");
        var scoped = await ResolveThreadProofAsync(thread, null, fresh, ct).ConfigureAwait(false);
        return new McpNativeCallBinding(thread, scoped.SessionId!, scoped.ContextToken);
    }

    internal async Task<string> RefreshNativeScopeAsync(McpNativeCallBinding native, CancellationToken ct)
    {
        // Each operation in a long workflow obtains a fresh proof for precisely
        // the original native thread and checks the original target session.
        await EnsureAsync(force: true, ct).ConfigureAwait(false);
        var refreshed = await ResolveThreadProofAsync(native.ThreadId, native.SessionId, false, ct).ConfigureAwait(false);
        return refreshed.ContextToken;
    }

    private async Task<McpContextResponse> ResolveThreadProofAsync(string thread, string? expectedSessionId, bool fresh, CancellationToken ct)
    {
        if (_binding?.Mode != "discovery") throw new InvalidOperationException("TLBX_MCP_CONTEXT_CHANGED: Shared backend calling mode changed.");
        var proof = new McpContextRequest { ProcessId = Environment.ProcessId, ContextToken = _binding.ContextToken,
            NativeThreadId = thread, ExpectedSessionId = expectedSessionId,
            CodexHome = CallerCodexHome(Environment.GetEnvironmentVariable("CODEX_HOME")), Fresh = fresh };
        using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(proof, McpClientJsonContext.Default.McpContextRequest));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await ActiveHttp.PostAsync(_options.Endpoint(TlbxMcpClientContextService.ContextPath), body, ct).ConfigureAwait(false);
        _credentials.Observe(response);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("TLBX_MCP_THREAD_UNVERIFIED: " + await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var scoped = await JsonSerializer.DeserializeAsync(stream, McpClientJsonContext.Default.McpContextResponse, ct).ConfigureAwait(false);
        if (scoped?.Mode != "cli-thread" || string.IsNullOrWhiteSpace(scoped.SessionId) || string.IsNullOrWhiteSpace(scoped.ContextToken) ||
            (expectedSessionId is not null && scoped.SessionId != expectedSessionId))
            throw new InvalidOperationException("TLBX_MCP_THREAD_UNVERIFIED: Canonical thread proof changed its session.");
        return scoped;
    }

    internal IDisposable EnterNativeScope(McpNativeCallBinding? value)
    {
        var previous = _nativeScope.Value;
        _nativeScope.Value = value;
        return new NativeScope(() => _nativeScope.Value = previous);
    }
    private sealed class NativeScope(Action restore) : IDisposable { public void Dispose() => restore(); }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Correctness", "IDISP017:Prefer using", Justification = "Successful/final response ownership transfers to the caller; only discarded retry responses are disposed here.")]
    private async Task<HttpResponseMessage> SendPreflightAsync(McpContextRequest request, CancellationToken ct)
    {
        var response = await SendPreflightCoreAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode || !_credentials.TryUseRenewedFile()) return response;
        response.Dispose();
        if (request.BootstrapToken is not null) request.BootstrapToken = _credentials.BootstrapToken;
        return await SendPreflightCoreAsync(request, ct).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Correctness", "IDISP017:Prefer using", Justification = "Successful/final response ownership transfers to the caller; only discarded retry responses are disposed here.")]
    private async Task<HttpResponseMessage> SendPreflightCoreAsync(McpContextRequest request, CancellationToken ct)
    {
        // Only renew/rebind an already established identity. No application request has
        // been dispatched, and renewal cannot change the canonical runtime mode.
        int[] delaysMs = [300, 700, 1200, 2000, 3000, 4000, 5000];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, McpClientJsonContext.Default.McpContextRequest));
                body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                var response = await ActiveHttp.PostAsync(_options.Endpoint(TlbxMcpClientContextService.ContextPath), body, ct).ConfigureAwait(false);
                _credentials.Observe(response);
                var transient = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict
                    or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
                var maxAttempts = response.StatusCode == HttpStatusCode.Conflict && request.ContextToken is not null ? 1 : delaysMs.Length;
                if (_binding is null || attempt >= maxAttempts || !transient) return response;
                response.Dispose();
            }
            catch (Exception error) when (!ct.IsCancellationRequested && _binding is not null && attempt < delaysMs.Length &&
                !TlbxMcpStdioCommand.IsPinMismatchFailure(_options, error) &&
                error is HttpRequestException or IOException or TaskCanceledException or TimeoutException)
            {
                // Flush potentially half-open pooled sockets after standby/restart.
                ResetHttpClient();
            }
            await Task.Delay(delaysMs[attempt], ct).ConfigureAwait(false);
            _credentials.ThrowIfRejected();
        }
    }
}

/// <summary>
/// Manages the upstream StreamableHttp MCP client and transparently reconnects with a fresh
/// HttpClient/HttpClientHandler and backoff when tlbx-server restarts, crashes, or the machine wakes from standby.
/// </summary>
internal sealed class McpStdioUpstreamSession(
    CookieContainer cookies,
    McpStdioCredentials credentials,
    McpStdioOptions options,
    McpStdioRuntimeContext? context,
    McpStdioFreshness freshness) : IAsyncDisposable
{
    private static readonly int[] ReconnectDelaysMs = [250, 500, 1000, 1500, 2000, 3000, 4000, 5000, 5000];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HttpClient? _http;
    private HttpClientTransport? _transport;
    private McpClient? _client;
    private IAsyncDisposable? _notifications;

    internal async ValueTask<McpClient> ConnectAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null) return _client;
            return await CreateClientLockedAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal ValueTask<McpClient> GetClientAsync(CancellationToken ct)
    {
        var current = Volatile.Read(ref _client);
        return current is not null ? ValueTask.FromResult(current) : ConnectAsync(ct);
    }

    internal async ValueTask ReconnectCurrentAsync(CancellationToken ct)
    {
        var current = Volatile.Read(ref _client);
        if (current is not null)
        {
            await ReconnectAsync(current, ct).ConfigureAwait(false);
        }
    }

    internal async ValueTask<McpClient> ReconnectAsync(McpClient failedClient, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null && !ReferenceEquals(_client, failedClient))
            {
                return _client;
            }
            await DisposeCurrentLockedAsync().ConfigureAwait(false);
            context?.ResetHttpClient();
            Exception? lastError = null;
            for (var attempt = 0; attempt <= ReconnectDelaysMs.Length; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(ReconnectDelaysMs[attempt - 1], ct).ConfigureAwait(false);
                }
                credentials.ThrowIfRejected();
                try
                {
                    if (context is not null)
                    {
                        await context.EnsureAsync(force: true, ct).ConfigureAwait(false);
                    }
                    return await CreateClientLockedAsync(ct).ConfigureAwait(false);
                }
                catch (Exception error) when (!ct.IsCancellationRequested && TlbxMcpStdioCommand.IsPinMismatchFailure(options, error))
                {
                    throw TlbxMcpStdioCommand.ExplainPinMismatch(options, error);
                }
                catch (Exception error) when (!ct.IsCancellationRequested && TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(error, ct))
                {
                    lastError = error;
                    context?.ResetHttpClient();
                }
            }
            throw new InvalidOperationException(
                "TLBX_MCP_RECONNECT_FAILED: Could not reconnect to tlbx MCP server after restart/standby: " + (lastError?.Message ?? "unknown error"),
                lastError);
        }
        finally { _gate.Release(); }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "IDISP014:Use a single instance of HttpClient", Justification = "Fresh HttpClient per reconnect discards half-open sockets after standby/server restarts.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Handler ownership transfers to HttpClient(disposeHandler: true), disposed in DisposeCurrentLockedAsync or catch.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP003:Dispose previous before re-assigning", Justification = "DisposeCurrentLockedAsync clears previous instance before CreateClientLockedAsync is called.")]
    private async Task<McpClient> CreateClientLockedAsync(CancellationToken ct)
    {
        var innerHandler = TlbxMcpStdioCommand.CreateHttpHandler(options, cookies);
        var contextHandler = new McpStdioContextHandler(context, credentials, options.OperatorMode, freshness)
        {
            InnerHandler = innerHandler
        };
        var http = new HttpClient(contextHandler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        credentials.Configure(http);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = options.Endpoint(TlbxMcpEndpoints.Path),
            TransportMode = HttpTransportMode.StreamableHttp,
            MaxReconnectionAttempts = 0
        }, http, ownsHttpClient: false);
        try
        {
            var client = await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
            var notifications = freshness.RelayNotifications(client);
            _http = http;
            _transport = transport;
            _notifications = notifications;
            Volatile.Write(ref _client, client);
            return client;
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            http.Dispose();
            throw;
        }
    }

    private async Task DisposeCurrentLockedAsync()
    {
        var notifications = _notifications;
        var client = _client;
        var transport = _transport;
        var http = _http;
        _notifications = null;
        Volatile.Write(ref _client, null);
        _transport = null;
        _http = null;
        if (notifications is not null)
        {
            try { await notifications.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }
        if (client is not null)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }
        if (transport is not null)
        {
            try { await transport.DisposeAsync().ConfigureAwait(false); } catch { /* best effort */ }
        }
        http?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeCurrentLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}

internal sealed class McpStdioContextHandler(McpStdioRuntimeContext? context, McpStdioCredentials credentials, bool operatorMode = false,
    McpStdioFreshness? freshness = null) : DelegatingHandler
{
    internal const string OperatorHeader = "X-Tlbx-Mcp-Operator";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        credentials.ThrowIfRejected();
        request.Headers.Remove(TlbxMcpClientContextService.RuntimeHeader);
        request.Headers.Remove(OperatorHeader);
        request.Headers.Remove(SessionCliContextService.LeaseHeader);
        if (context?.CurrentNativeScope is { } native)
            request.Headers.Add(SessionCliContextService.LeaseHeader, await context.RefreshNativeScopeAsync(native, cancellationToken).ConfigureAwait(false));
        else if (operatorMode) request.Headers.Add(OperatorHeader, "explicit");
        else
        {
            var token = await (context ?? throw new InvalidOperationException("TLBX_MCP_CONTEXT_REQUIRED: No verified runtime context was configured."))
                .EnsureAsync(force: true, cancellationToken).ConfigureAwait(false);
            request.Headers.Add(TlbxMcpClientContextService.RuntimeHeader, token);
        }
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        credentials.Observe(response);
        if (freshness is not null) await freshness.ObserveAsync(response, cancellationToken).ConfigureAwait(false);
        // Deliberately no retry after dispatch: an operation can have succeeded
        // even when its response was lost or authentication subsequently changed.
        return response;
    }
}

/// <summary>Shares the private, exact-server/exact-seed curl cookie cache with the maintained CLI.</summary>
internal sealed class McpStdioCredentials
{
    private readonly Lock _gate = new();
    private readonly McpStdioOptions _options;
    private readonly CookieContainer _cookies;
    private string? _cache;
    private string? _seed;
    private bool _rejected;

    internal string? BootstrapToken { get; private set; }

    internal McpStdioCredentials(McpStdioOptions options, CookieContainer cookies)
    {
        _options = options; _cookies = cookies; BootstrapToken = options.BootstrapToken;
        if (!string.IsNullOrWhiteSpace(options.ApiKey)) return;
        UseSeed(options.CookieSeed);
    }

    private void UseSeed(string? seed)
    {
        var directory = _options.CacheDirectory ?? (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tlbx", "cli-auth")
            : Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state"), "tlbx", "cli-auth"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_options.BaseUrl + "\nmm-session=" + seed)));
        var cache = Path.Combine(directory, key + ".cookies");
        var cached = File.Exists(cache) ? ReadCookieRecord(File.ReadAllLines(cache), _options.Origin) : null;
        var cookie = File.Exists(cache) ? cached?.Value : seed;
        if (string.IsNullOrWhiteSpace(cookie)) throw new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: The shared CLI credential cache is empty or expired. Sign in again; the rejected seed will not be replayed.");
        if (cookie.Any(c => char.IsControl(c) || c is ';' or ',' or '"' or '\\'))
            throw new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: The session credential is malformed.");
        foreach (Cookie previous in _cookies.GetCookies(_options.Origin)) previous.Expired = true;
        _cookies.Add(_options.Origin, new Cookie(AuthService.SessionCookieName, cookie, cached?.Path ?? "/") { Secure = true, HttpOnly = true });
        _cache = cache;
        _seed = seed;
    }

    internal void Configure(HttpClient http)
    {
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            if (_options.ApiKey.Any(char.IsControl)) throw new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: The API credential is malformed.");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }
    }

    internal void ThrowIfRejected()
    {
        lock (_gate)
            if (_rejected && !TryUseRenewedFile())
                throw new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: tlbx no longer accepts this sign-in, for example after a password change. Renew the MCP setup (Repair in tlbx System Health or .tlbx/install-mcp); this connection then continues without a restart. No application request will be retried.");
    }

    /// <summary>
    /// A rejected credential is never replayed. Only a different one, written to the same
    /// private file for the same server since then, may take its place.
    /// </summary>
    internal bool TryUseRenewedFile()
    {
        lock (_gate)
        {
            if (!_rejected || _options.CredentialsFile is null) return false;
            try
            {
                var values = McpStdioOptions.ReadCredentialsFile(_options.CredentialsFile);
                var seed = values.GetValueOrDefault("MT_TOKEN");
                if (string.IsNullOrWhiteSpace(seed) || seed == _seed || values["MT_BASE_URL"].TrimEnd('/') != _options.BaseUrl) return false;
                UseSeed(seed);
                BootstrapToken = values.GetValueOrDefault("TLBX_MCP_BOOTSTRAP");
                _rejected = false;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException)
            {
                return false;
            }
        }
    }

    internal void Observe(HttpResponseMessage response)
    {
        lock (_gate)
        {
            if (response.Headers.TryGetValues(AuthService.AuthRequiredHeaderName, out var required) && required.Any(v => v.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                _rejected = true;
                if (_cache is not null) TryWriteCache("");
                return;
            }
            if (_rejected || _cache is null || !response.Headers.TryGetValues("Set-Cookie", out var values) ||
                !values.Any(v => v.StartsWith(AuthService.SessionCookieName + "=", StringComparison.OrdinalIgnoreCase))) return;
            var cookie = _cookies.GetCookies(_options.Origin)[AuthService.SessionCookieName];
            if (cookie is null) return;
            var expiry = cookie.Expires == DateTime.MinValue ? "0" : new DateTimeOffset(cookie.Expires.ToUniversalTime()).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            TryWriteCache("# Netscape HTTP Cookie File\n#HttpOnly_" + _options.Origin.Host + "\tFALSE\t" + cookie.Path + "\tTRUE\t" + expiry + "\t" + cookie.Name + "\t" + cookie.Value + "\n");
        }
    }

    private void TryWriteCache(string value)
    {
        try { WriteCache(value); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The application request may already have succeeded. Losing a cache
            // update must never turn that into a reason to repeat the operation.
            Console.Error.WriteLine("TLBX_MCP_AUTH_CACHE: Cookie state could not be saved; sign in again if needed. Do not replay an application request.");
        }
    }

    private void WriteCache(string value)
    {
        var temporary = _cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, value, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, _cache!, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static string? ReadCookie(IEnumerable<string> lines, Uri origin) => ReadCookieRecord(lines, origin)?.Value;

    private static Cookie? ReadCookieRecord(IEnumerable<string> lines, Uri origin)
    {
        Cookie? result = null;
        foreach (var raw in lines)
        {
            var line = raw.StartsWith("#HttpOnly_", StringComparison.Ordinal) ? raw[10..] : raw;
            if (line.StartsWith('#', StringComparison.Ordinal)) continue;
            var parts = line.Split('\t');
            if (parts.Length != 7 || parts[5] != AuthService.SessionCookieName || !CookiePathMatches(origin.AbsolutePath, parts[2]) ||
                !parts[0].TrimStart('.').Equals(origin.Host, StringComparison.OrdinalIgnoreCase) ||
                !long.TryParse(parts[4], CultureInfo.InvariantCulture, out var expiry) ||
                (expiry != 0 && expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())) continue;
            if (result is null || parts[2].Length >= result.Path.Length) result = new Cookie(parts[5], parts[6], parts[2]);
        }
        return result;
    }

    private static bool CookiePathMatches(string requestPath, string cookiePath) => cookiePath.StartsWith('/', StringComparison.Ordinal) &&
        (requestPath == cookiePath || (requestPath.StartsWith(cookiePath, StringComparison.Ordinal) &&
            (cookiePath.EndsWith('/', StringComparison.Ordinal) || requestPath.Length > cookiePath.Length && requestPath[cookiePath.Length] == '/')));
}


internal sealed record McpNativeCallBinding(string ThreadId, string SessionId, string ContextToken);
