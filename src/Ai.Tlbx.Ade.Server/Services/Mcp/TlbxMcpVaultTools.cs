using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Ai.Tlbx.Ade.Server.Services.Mcp;

internal sealed class TlbxMcpVaultTools(Tool definition) : McpServerTool
{
    public override Tool ProtocolTool => definition;
    public override IReadOnlyList<object> Metadata => [];

    internal static IEnumerable<McpServerTool> CreateTools()
    {
        static JsonObject Text() => new() { ["type"] = "string" };
        static JsonObject Strings() => new() { ["type"] = "array", ["items"] = Text() };
        static JsonObject Map() => new() { ["type"] = "object", ["additionalProperties"] = Text() };
        static JsonObject Process() => new()
        {
            ["executable"] = Text(), ["arguments"] = Strings(), ["workingDirectory"] = Text(),
            ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 600 }
        };
        static Tool Define(string name, string description, JsonObject properties, JsonArray required) => new()
        {
            Name = "secrets_" + name, Description = description,
            InputSchema = JsonSerializer.SerializeToElement(new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = properties, ["required"] = required
            }, McpJsonContext.Default.JsonObject)
        };
        yield return new TlbxMcpVaultTools(Define("list", "List vault metadata and field names without values.", new(), new()));
        yield return new TlbxMcpVaultTools(Define("describe", "Describe one vault entry without values.",
            new() { ["name"] = Text() }, new("name")));
        yield return new TlbxMcpVaultTools(Define("get",
            "Reveal all fields in cleartext to the agent. Prefer secrets_exec for scripts without model exposure.",
            new() { ["name"] = Text() }, new("name")));
        yield return new TlbxMcpVaultTools(Define("delete", "Delete one named vault entry.",
            new() { ["name"] = Text() }, new("name")));
        yield return new TlbxMcpVaultTools(Define("set",
            "Create an entry or replace an entire entry by passing originalName. Values are visible to the agent. Binary fields contain Base64. For files or command output use secrets_import.",
            new()
            {
                ["originalName"] = Text(),
                ["entry"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("name", "fields"),
                    ["properties"] = new JsonObject
                    {
                        ["name"] = Text(), ["description"] = Text(), ["tags"] = Strings(),
                        ["fields"] = Map(), ["binaryFields"] = Strings()
                    }
                }
            }, new("entry")));
        var run = Process();
        run["env"] = Map();
        run["files"] = Map();
        run["stdin"] = Text();
        yield return new TlbxMcpClientLocalTool(Define("exec",
            "Native stdio only. Run executable with exact arguments as caller. Map env names to secret://name/field, files maps env names to references exposed as temporary file paths, stdin takes one reference. URL-escape each segment. Use trusted commands only. Exact value redaction is best effort. Nonzero exit stops workflows. Default timeout 60s.",
            run, new("executable")));
        var import = Process();
        import["path"] = Text();
        import["name"] = Text();
        import["field"] = Text();
        import["binary"] = new JsonObject { ["type"] = "boolean" };
        yield return new TlbxMcpClientLocalTool(Define("import",
            "Native stdio only. Create a new single-field secret from caller-local path OR executable stdout without returning the value. UTF-8 verbatim, binary=true for arbitrary bytes. 8 MiB limit.",
            import, new("name", "field")));
        var fieldSpec = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("key"),
            ["properties"] = new JsonObject
            {
                ["key"] = Text(),
                ["label"] = Text(),
                ["secret"] = new JsonObject { ["type"] = "boolean" },
                ["placeholder"] = Text(),
                ["required"] = new JsonObject { ["type"] = "boolean" }
            }
        };
        yield return new TlbxMcpVaultTools(Define("prompt",
            "Ask the user in the tlbx UI to securely enter credentials and save them directly into the encrypted Secret Vault without returning plaintext values to the agent. Defaults to username + password fields if fields is omitted. Use secrets_exec with the returned secret://<name>/<field> references for connection tests.",
            new()
            {
                ["name"] = Text(),
                ["purpose"] = Text(),
                ["description"] = Text(),
                ["tags"] = Strings(),
                ["fields"] = new JsonObject { ["type"] = "array", ["items"] = fieldSpec },
                ["overwrite"] = new JsonObject { ["type"] = "boolean" },
                ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["minimum"] = 15, ["maximum"] = 900 }
            }, new("name", "purpose")));
    }

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var services = request.Services!;
        var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (http is null || TlbxMcpEndpoints.Authorize(http, services.GetRequiredService<SessionCliContextService>()) is not null)
            return McpApiResult.Error("TLBX_MCP_CONTEXT_REQUIRED", "Verified vault access required.");
        try
        {
            var vault = services.GetRequiredService<SecretVault>();
            var args = request.Params?.Arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (args.Keys.Any(key => !definition.InputSchema.GetProperty("properties").TryGetProperty(key, out _)))
                throw new ArgumentException("Invalid vault arguments.");
            var name = args.TryGetValue("name", out var value) ? value.GetString() : null;
            var json = VaultJsonContext.Default;
            JsonObject response;
            switch (definition.Name)
            {
                case "secrets_list":
                    response = new() { ["entries"] = JsonSerializer.SerializeToNode(vault.List(), json.VaultInfoArray) };
                    break;
                case "secrets_describe":
                    var info = vault.List().FirstOrDefault(item => item.Name == name) ?? throw new KeyNotFoundException();
                    response = JsonSerializer.SerializeToNode(info, json.VaultInfo)!.AsObject();
                    break;
                case "secrets_get":
                    response = JsonSerializer.SerializeToNode(vault.Get(name ?? throw new ArgumentException("Invalid vault arguments.")), json.VaultEntry)!.AsObject();
                    break;
                case "secrets_set":
                    if (!args.TryGetValue("entry", out var entry)) throw new ArgumentException("Invalid vault arguments.");
                    vault.Set(entry.Deserialize(json.VaultEntry) ?? throw new ArgumentException("Invalid vault arguments."),
                        args.TryGetValue("originalName", out var original) ? original.GetString() : null);
                    response = new() { ["saved"] = true };
                    break;
                case "secrets_delete":
                    vault.Delete(name ?? throw new ArgumentException("Invalid vault arguments."));
                    response = new() { ["deleted"] = true };
                    break;
                case "secrets_prompt":
                {
                    var promptService = services.GetRequiredService<SecretPromptService>();
                    var promptReq = new SecretPromptRequest
                    {
                        Name = name ?? string.Empty,
                        Purpose = args.TryGetValue("purpose", out var purposeEl) ? purposeEl.GetString() ?? string.Empty : string.Empty,
                        Description = args.TryGetValue("description", out var descEl) ? descEl.GetString() : null,
                        Tags = args.TryGetValue("tags", out var tagsEl) ? tagsEl.Deserialize(json.StringArray) : null,
                        Fields = args.TryGetValue("fields", out var fieldsEl) ? fieldsEl.Deserialize(AppJsonContext.Default.ListSecretPromptFieldSpec) : null,
                        Overwrite = !args.TryGetValue("overwrite", out var ovEl) || ovEl.GetBoolean(),
                        TimeoutSeconds = args.TryGetValue("timeoutSeconds", out var toEl) ? toEl.GetInt32() : null
                    };
                    var sessionId = http.Items.TryGetValue(TlbxMcpEndpoints.SessionItem, out var mcpSessionObj)
                        && mcpSessionObj is string mcpSession && !string.IsNullOrWhiteSpace(mcpSession)
                        ? mcpSession
                        : http.Request.Headers["X-MidTerm-Session-Id"].FirstOrDefault();
                    string? sessionLabel = null;
                    if (!string.IsNullOrWhiteSpace(sessionId))
                    {
                        var session = services.GetService<TtyHostSessionManager>()?.GetSession(sessionId);
                        sessionLabel = !string.IsNullOrWhiteSpace(session?.Topic) ? session.Topic : session?.Name;
                    }
                    var promptResult = await promptService.RequestAsync(promptReq, sessionId, sessionLabel, cancellationToken).ConfigureAwait(false);
                    response = JsonSerializer.SerializeToNode(promptResult, AppJsonContext.Default.SecretPromptResult)!.AsObject();
                    break;
                }
                default: throw new ArgumentException("Invalid vault arguments.");
            }
            return McpApiResult.Structured(response);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure(ex);
        }
    }

    private static CallToolResult Failure(Exception ex) => McpApiResult.Error("TLBX_VAULT_ERROR", ex switch
    {
        KeyNotFoundException => "Vault entry or field not found.",
        TimeoutException => "Vault command timed out.",
        ArgumentException or JsonException or FormatException => "Invalid vault arguments or secret reference.",
        InvalidOperationException => "Check the entry name, conflicts, source command and vault availability.",
        _ => "Vault operation failed. Check access and storage. Verify state before retrying."
    });

    internal static async ValueTask<CallToolResult> InvokeLocalAsync(McpClient upstream, CallToolRequestParams call, CancellationToken ct)
    {
        try
        {
            var args = new JsonObject();
            if (call.Arguments is not null)
                foreach (var (key, value) in call.Arguments) args[key] = JsonNode.Parse(value.GetRawText());
            var cwd = Path.GetFullPath(args["workingDirectory"]?.GetValue<string>() ?? Environment.CurrentDirectory);
            async Task<VaultEntry> Resolve(string name, CancellationToken token)
            {
                var response = await TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, "secrets_get",
                    new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = JsonSerializer.SerializeToElement(name, VaultJsonContext.Default.String) }, token);
                if (response.IsError == true || response.StructuredContent is not { } entry) throw new KeyNotFoundException();
                return entry.Deserialize(VaultJsonContext.Default.VaultEntry) ?? throw new KeyNotFoundException();
            }

            if (call.Name == "secrets_exec")
            {
                if (args["stdin"] is null && args["files"]?.AsObject().Count is not > 0 && args["env"]?.AsObject().Count is not > 0)
                    throw new ArgumentException("Invalid vault arguments.");
                var result = await VaultProcess.RunAsync(Resolve, args, cwd, ct);
                return McpApiResult.Structured(result, result["exitCode"]!.GetValue<int>() != 0);
            }

            var name = args["name"]?.GetValue<string>();
            var field = args["field"]?.GetValue<string>();
            var binary = args["binary"]?.GetValue<bool>() ?? false;
            var path = args["path"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(field) || (path is null) == (args["executable"] is null))
                throw new ArgumentException("Invalid vault arguments.");
            byte[] data;
            if (path is null) data = await VaultProcess.CaptureAsync(args, cwd, ct);
            else
            {
                await using var input = File.OpenRead(Path.GetFullPath(path, cwd));
                if (input.Length > 8 * 1024 * 1024) throw new ArgumentException("Invalid vault arguments.");
                data = new byte[input.Length];
                await input.ReadExactlyAsync(data, ct);
            }
            var imported = new VaultEntry
            {
                Name = name, Fields = new(StringComparer.Ordinal) { [field] = binary ? Convert.ToBase64String(data) : new UTF8Encoding(false, true).GetString(data) },
                BinaryFields = binary ? [field] : []
            };
            return await TlbxMcpNativeWorkflow.CallUpstreamAsync(upstream, "secrets_set",
                new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["entry"] = JsonSerializer.SerializeToElement(imported, VaultJsonContext.Default.VaultEntry) }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Failure(ex); }
    }
}
