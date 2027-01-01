using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.AgentHost.UnitTests;

public sealed class AcpRuntimeConformanceTests
{
    private static string ResolveNodeExecutable()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var names = OperatingSystem.IsWindows() ? new[] { "node.exe", "node.cmd" } : new[] { "node" };
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new InvalidOperationException("Node.js executable not found on PATH for Fake ACP conformance tests.");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied before timeout.");
            }
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task V2CoreConformanceCoversInitializeVersionAuthPlansCancelAndContentBlocks()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-c2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-v2.mjs");
        var logPath = Path.Combine(tempDir, "rpc-log.jsonl");
        var sampleFile = Path.Combine(tempDir, "notes.txt");
        await File.WriteAllTextAsync(sampleFile, "hello attachment", Encoding.UTF8, ct);

        var fakeServerJs = """
import readline from 'node:readline';
import fs from 'node:fs';

const logPath = process.argv[2];
const mode = process.argv[3] || 'agent-auth';
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function log(obj) {
  fs.appendFileSync(logPath, JSON.stringify(obj) + '\n');
}

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  log(msg);
  if (msg.method === 'initialize') {
    const authMethods = mode === 'terminal-auth'
      ? [{ type: 'terminal', methodId: 'term-login', name: 'CLI Login' }]
      : [{ type: 'agent', methodId: 'oauth', name: 'OAuth Login' }];
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 2,
        info: { name: 'fake-acp-v2', version: '2.0.0' },
        capabilities: {
          session: {
            prompt: { image: {}, audio: {}, embeddedContext: {} },
            mcp: { stdio: {} }
          }
        },
        authMethods
      }
    });
  } else if (msg.method === 'auth/login') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  } else if (msg.method === 'auth/logout') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-v2-1', configOptions: [] } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'replay_complete' } } });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'user-msg-1' } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'state_update', state: 'running' } } });
    // Markdown plan + custom other plan + removal
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'plan_update', plan: { type: 'markdown', planId: 'plan-md', path: 'PLAN.md', content: '# Step 1\nDo work' } } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'plan_update', plan: { type: '_vendor_graph', planId: 'plan-other', nodes: ['a', 'b'] } } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'plan_removed', planId: 'plan-md' } } });
    // Rich content blocks
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-v2-1',
        update: {
          sessionUpdate: 'agent_message',
          messageId: 'asst-1',
          content: [
            { type: 'text', text: 'Intro' },
            { type: 'image', data: 'AA==', mimeType: 'image/png', uri: 'file:///img.png' },
            { type: 'audio', data: 'AA==', mimeType: 'audio/wav' },
            { type: 'resource_link', name: 'spec.md', uri: 'file:///spec.md' },
            { type: 'resource', resource: { uri: 'file:///inline.txt', text: 'embedded-body' } },
            { type: 'skill', name: 'deploy-helper' }
          ]
        }
      }
    });
    // Cancellable tool call & terminal
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-v2-1',
        update: {
          sessionUpdate: 'tool_call_update',
          toolCallId: 'tc-1',
          title: 'Long tool',
          kind: 'other',
          status: 'in_progress',
          capabilities: { cancel: {} }
        }
      }
    });
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-v2-1',
        update: {
          sessionUpdate: 'terminal_update',
          terminalId: 'term-1',
          command: 'sleep 30',
          capabilities: { cancel: {} }
        }
      }
    });
    // Open permission request then cancel via $/cancel_request
    send({
      jsonrpc: '2.0',
      id: 'perm-rpc-99',
      method: 'session/request_permission',
      params: {
        sessionId: 'ses-v2-1',
        toolCall: { toolCallId: 'tc-1', title: 'Run check' },
        options: [{ optionId: 'allow-1', name: 'Allow', kind: 'allow_once' }]
      }
    });
    setTimeout(() => {
      send({ jsonrpc: '2.0', method: '$/cancel_request', params: { requestId: 'perm-rpc-99' } });
    }, 100);
  } else if (msg.method === 'tool_call/cancel') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'tool_call_update', toolCallId: msg.params.toolCallId, status: 'cancelled' } } });
  } else if (msg.method === 'terminal/cancel') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'terminal_update', terminalId: msg.params.terminalId, exitStatus: { exitCode: 130, signal: 'SIGINT' } } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-v2-1', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'end_turn' } } });
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            await using var runtime = new AcpAppServerControlAgentRuntime(
                "fake-v2",
                "Fake ACP v2",
                [scriptPath, logPath, "agent-auth"],
                events.Enqueue);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-attach",
                SessionId = "s-v2",
                Type = "runtime.attach",
                AttachRuntime = new AppServerControlAttachRuntimeRequest
                {
                    SessionId = "s-v2",
                    Provider = "fake-v2",
                    RuntimeKind = "acp-v1",
                    WorkingDirectory = tempDir,
                    ExecutablePath = node,
                    ExecutableArguments = [scriptPath, logPath, "agent-auth"],
                    AuthenticationMethodId = "oauth"
                }
            }, CancellationToken.None);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-turn",
                SessionId = "s-v2",
                Type = "turn.start",
                StartTurn = new AppServerControlTurnRequest
                {
                    Text = "Run conformance check",
                    Attachments = [new AppServerControlAttachmentReference { Kind = "file", Path = sampleFile, MimeType = "text/plain", DisplayName = "notes.txt" }]
                }
            }, CancellationToken.None);

            // Wait until $/cancel_request resolves the open permission request
            await WaitUntilAsync(() => events.Any(e => e.Type == "request.resolved" && e.RequestResolved?.Decision == "cancel"), ct);

            // Cancel tool call & terminal via ACP v2 RPCs
            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-tc-cancel",
                SessionId = "s-v2",
                Type = "tool.cancel",
                CancelTarget = new AppServerControlCancelTargetRequest { TargetId = "tc-1" }
            }, ct);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-term-cancel",
                SessionId = "s-v2",
                Type = "terminal.cancel",
                CancelTarget = new AppServerControlCancelTargetRequest { TargetId = "term-1" }
            }, ct);

            await WaitUntilAsync(() => events.Any(e => e.Type == "turn.completed" && e.TurnCompleted?.State == "completed"), ct);

            // Logout via auth/logout
            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-logout",
                SessionId = "s-v2",
                Type = "auth.logout"
            }, ct);

            // Assert rich content blocks were rendered (not dropped)
            var assistantText = string.Join("\n", events.Where(e => e.ContentDelta?.StreamKind == "assistant_text").Select(e => e.ContentDelta!.Delta));
            Assert.Contains("Intro", assistantText, StringComparison.Ordinal);
            Assert.Contains("[image: image/png (file:///img.png)]", assistantText, StringComparison.Ordinal);
            Assert.Contains("[audio: audio/wav]", assistantText, StringComparison.Ordinal);
            Assert.Contains("[spec.md](file:///spec.md)", assistantText, StringComparison.Ordinal);
            Assert.Contains("embedded-body", assistantText, StringComparison.Ordinal);
            Assert.Contains("[skill: deploy-helper]", assistantText, StringComparison.Ordinal);

            // Assert markdown plan, other plan, and plan_removed were handled
            Assert.Contains(events, e => e.ItemId == "acp:plan:plan-md" && e.Item?.Title == "Plan (PLAN.md)" && e.Item.Detail!.Contains("# Step 1", StringComparison.Ordinal));
            Assert.Contains(events, e => e.ItemId == "acp:plan:plan-other" && e.Item?.Title == "Plan (_vendor_graph)" && e.Item.Detail!.Contains("nodes", StringComparison.Ordinal));
            Assert.Contains(events, e => e.ItemId == "acp:plan:plan-md" && e.Item?.Status == "cancelled");

            // Assert wire RPC log: real version (not "dev"), auth/login, resource_link outbound, tool_call/cancel, terminal/cancel, auth/logout
            var rpcLines = (await File.ReadAllLinesAsync(logPath, ct)).Select(l => JsonDocument.Parse(l)).ToList();
            try
            {
                var init = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "initialize").RootElement;
                var sentVersion = init.GetProperty("params").GetProperty("info").GetProperty("version").GetString();
                Assert.False(string.IsNullOrWhiteSpace(sentVersion));
                Assert.NotEqual("dev", sentVersion, StringComparer.Ordinal);
                foreach (var key in new[] { "capabilities", "clientCapabilities" })
                    Assert.False(init.GetProperty("params").GetProperty(key).TryGetProperty("_meta", out _));
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "auth/login");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "tool_call/cancel");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "terminal/cancel");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "auth/logout");

                var prompt = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/prompt").RootElement;
                Assert.Contains("\"type\":\"resource_link\"", prompt.GetProperty("params").GetProperty("prompt").GetRawText(), StringComparison.Ordinal);
            }
            finally
            {
                foreach (var doc in rpcLines) doc.Dispose();
            }

            // Assert terminal auth method is refused cleanly instead of sent to auth/login
            await using var termAuthRuntime = new AcpAppServerControlAgentRuntime(
                "fake-v2",
                "Fake ACP v2",
                [scriptPath, logPath, "terminal-auth"],
                _ => { });

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => termAuthRuntime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "cmd-attach-term",
                SessionId = "s-v2-term",
                Type = "runtime.attach",
                AttachRuntime = new AppServerControlAttachRuntimeRequest
                {
                    SessionId = "s-v2-term",
                    Provider = "fake-v2",
                    RuntimeKind = "acp-v1",
                    WorkingDirectory = tempDir,
                    ExecutablePath = node,
                    ExecutableArguments = [scriptPath, logPath, "terminal-auth"],
                    AuthenticationMethodId = "term-login"
                }
            }, CancellationToken.None));
            Assert.Contains("interactive terminal method", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V2Campaign3LifecycleDiscoveryAndElicitationsWorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-c3-" + Guid.NewGuid().ToString("N"));
        var extraDir = Path.Combine(tempDir, "extra-workspace");
        Directory.CreateDirectory(extraDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-c3.mjs");
        var logPath = Path.Combine(tempDir, "rpc-log.jsonl");

        var fakeServerJs = """
import readline from 'node:readline';
import fs from 'node:fs';

const logPath = process.argv[2];
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function log(obj) {
  fs.appendFileSync(logPath, JSON.stringify(obj) + '\n');
}

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  log(msg);
  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 2,
        info: { name: 'fake-acp-c3', version: '2.0.0' },
        capabilities: {
          session: {
            prompt: {},
            mcp: { stdio: {}, http: {} },
            delete: {},
            additionalDirectories: {},
            systemPrompt: { append: {}, override: {} }
          }
        }
      }
    });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-c3-main', configOptions: [] } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c3-main', update: { sessionUpdate: 'session_info_update', title: 'Renamed C3 Session', updatedAt: '2026-11-26T19:00:00Z' } } });
  } else if (msg.method === 'session/list') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        sessions: [
          { sessionId: 'ses-c3-main', cwd: msg.params.cwd || '/tmp', title: 'Renamed C3 Session', updatedAt: '2026-11-26T19:00:00Z', additionalDirectories: ['/extra'] }
        ],
        nextCursor: 'cursor-page-2'
      }
    });
  } else if (msg.method === 'session/delete') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  } else if (msg.method === 'session/close') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'user-c3-1' } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c3-main', update: { sessionUpdate: 'state_update', state: 'requires_action' } } });
    send({
      jsonrpc: '2.0',
      id: 'elicit-form-1',
      method: 'elicitation/create',
      params: {
        sessionId: 'ses-c3-main',
        mode: 'form',
        message: 'Provide release settings',
        requestedSchema: {
          type: 'object',
          properties: {
            env: { type: 'string', title: 'Environment', enum: ['dev', 'prod'] },
            dryRun: { type: 'boolean', title: 'Dry Run' },
            retries: { type: 'integer', title: 'Retries' }
          },
          required: ['env']
        }
      }
    });
  } else if (msg.id === 'elicit-form-1') {
    send({
      jsonrpc: '2.0',
      id: 'elicit-url-2',
      method: 'elicitation/create',
      params: {
        sessionId: 'ses-c3-main',
        mode: 'url',
        elicitationId: 'url-auth-77',
        url: 'https://example.invalid/device-login',
        message: 'Complete device login'
      }
    });
  } else if (msg.id === 'elicit-url-2') {
    send({ jsonrpc: '2.0', method: 'elicitation/complete', params: { elicitationId: 'url-auth-77' } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c3-main', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'end_turn' } } });
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            await using (var runtime = new AcpAppServerControlAgentRuntime(
                "fake-c3",
                "Fake ACP C3",
                [scriptPath, logPath],
                events.Enqueue))
            {
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-attach",
                    SessionId = "s-c3",
                    Type = "runtime.attach",
                    AttachRuntime = new AppServerControlAttachRuntimeRequest
                    {
                        SessionId = "s-c3",
                        Provider = "fake-c3",
                        RuntimeKind = "acp-v1",
                        WorkingDirectory = tempDir,
                        ExecutablePath = node,
                        ExecutableArguments = [scriptPath, logPath],
                        AdditionalDirectories = [extraDir],
                        SystemPromptMode = "append",
                        SystemPromptText = "Always stay concise.",
                        AdditionalMcpHttpServers =
                        [
                            new AppServerControlHttpMcpServer
                            {
                                Name = "docs",
                                Url = "https://mcp.example.invalid/sse",
                                Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["Authorization"] = "Bearer token" }
                            }
                        ]
                    }
                }, ct);

                // session/list with cwd filter & cursor
                var listOutcome = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-list",
                    SessionId = "s-c3",
                    Type = "session.list",
                    ListSessions = new AppServerControlSessionListRequest { Cwd = tempDir }
                }, ct);
                Assert.NotNull(listOutcome.Result.SessionList);
                Assert.Single(listOutcome.Result.SessionList!.Sessions);
                Assert.Equal("Renamed C3 Session", listOutcome.Result.SessionList.Sessions[0].Title);
                Assert.Equal("cursor-page-2", listOutcome.Result.SessionList.NextCursor);

                // session/delete
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-delete",
                    SessionId = "s-c3",
                    Type = "session.delete",
                    SessionTarget = new AppServerControlSessionTargetRequest { ProviderSessionId = "ses-old-1" }
                }, ct);

                // Trigger form elicitation -> respond -> trigger url elicitation -> respond -> elicitation/complete
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-turn",
                    SessionId = "s-c3",
                    Type = "turn.start",
                    StartTurn = new AppServerControlTurnRequest { Text = "Deploy" }
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.UserInputRequested is not null && e.Raw?.Method == "elicitation/create"), ct);
                var formReq = events.First(e => e.UserInputRequested is not null && e.Raw?.Method == "elicitation/create");
                Assert.Equal(3, formReq.UserInputRequested!.Questions.Count);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-form-answer",
                    SessionId = "s-c3",
                    Type = "user-input.resolve",
                    ResolveUserInput = new AppServerControlUserInputResolutionCommand
                    {
                        RequestId = formReq.RequestId!,
                        Answers =
                        [
                            new AppServerControlAnsweredQuestion { QuestionId = "env", Answers = ["prod"] },
                            new AppServerControlAnsweredQuestion { QuestionId = "dryRun", Answers = ["true"] },
                            new AppServerControlAnsweredQuestion { QuestionId = "retries", Answers = ["3"] }
                        ]
                    }
                }, ct);

                await WaitUntilAsync(() => events.Count(e => e.UserInputRequested is not null && e.Raw?.Method == "elicitation/create") == 2, ct);
                var urlReq = events.Last(e => e.UserInputRequested is not null && e.Raw?.Method == "elicitation/create");
                Assert.Contains("https://example.invalid/device-login", urlReq.UserInputRequested!.Questions[0].Question, StringComparison.Ordinal);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c3-url-answer",
                    SessionId = "s-c3",
                    Type = "user-input.resolve",
                    ResolveUserInput = new AppServerControlUserInputResolutionCommand
                    {
                        RequestId = urlReq.RequestId!,
                        Answers = [new AppServerControlAnsweredQuestion { QuestionId = "url_action", Answers = ["accept"] }]
                    }
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.Type == "turn.completed" && e.TurnCompleted?.State == "completed"), ct);
                Assert.Contains(events, e => e.Raw?.Method == "session_info_update");
                Assert.Contains(events, e => e.Raw?.Method == "elicitation/complete");
            }

            // DisposeAsync above must have sent session/close cleanly before killing the process!
            var rpcLines = (await File.ReadAllLinesAsync(logPath, ct)).Select(l => JsonDocument.Parse(l)).ToList();
            try
            {
                var init = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "initialize").RootElement;
                Assert.Contains("\"elicitation\"", init.GetProperty("params").GetProperty("capabilities").GetRawText(), StringComparison.Ordinal);

                var sessionNew = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/new").RootElement;
                var newParamsRaw = sessionNew.GetProperty("params").GetRawText();
                Assert.Contains("\"additionalDirectories\"", newParamsRaw, StringComparison.Ordinal);
                Assert.Contains("\"systemPrompt\"", newParamsRaw, StringComparison.Ordinal);
                Assert.Contains("\"type\":\"http\"", newParamsRaw, StringComparison.Ordinal);

                var formReply = rpcLines.First(d => d.RootElement.TryGetProperty("id", out var id) && id.GetString() == "elicit-form-1").RootElement;
                Assert.Equal("accept", formReply.GetProperty("result").GetProperty("action").GetString());
                Assert.Equal("prod", formReply.GetProperty("result").GetProperty("content").GetProperty("env").GetString());
                Assert.True(formReply.GetProperty("result").GetProperty("content").GetProperty("dryRun").GetBoolean());
                Assert.Equal(3, formReply.GetProperty("result").GetProperty("content").GetProperty("retries").GetInt32());

                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/list");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/delete");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/close");
            }
            finally
            {
                foreach (var doc in rpcLines) doc.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V2Campaign4SubagentsSessionMessagesAndCancelPropagationWorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-c4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-c4.mjs");
        var logPath = Path.Combine(tempDir, "rpc-log.jsonl");

        var fakeServerJs = """
import readline from 'node:readline';
import fs from 'node:fs';

const logPath = process.argv[2];
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function log(obj) {
  fs.appendFileSync(logPath, JSON.stringify(obj) + '\n');
}

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  log(msg);
  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 2,
        info: { name: 'fake-acp-c4', version: '2.0.0' },
        capabilities: { session: { prompt: {} } }
      }
    });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-parent', configOptions: [] } });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'u-p-1' } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-parent', update: { sessionUpdate: 'state_update', state: 'running' } } });
    // Announce subagent with cancel capability
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-parent',
        update: {
          sessionUpdate: 'subagent_update',
          sessionId: 'ses-child-1',
          title: 'Security Auditor',
          description: 'Checks auth flows',
          capabilities: { cancel: {} },
          state: { state: 'running' }
        }
      }
    });
    // Tool call referencing the child session
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-parent',
        update: {
          sessionUpdate: 'tool_call_update',
          toolCallId: 'tc-sub-1',
          title: 'Spawn Auditor',
          kind: 'agent',
          status: 'in_progress',
          content: [{ type: 'session', sessionId: 'ses-child-1' }]
        }
      }
    });
    // Child session sends streaming update automatically without separate subscribe
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-child-1',
        update: {
          sessionUpdate: 'agent_message_chunk',
          messageId: 'c-msg-1',
          content: { type: 'text', text: 'Auditing OAuth token refresh...' }
        }
      }
    });
    // Inter-session message + streamed chunk
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-parent',
        update: {
          sessionUpdate: 'session_message',
          messageId: 'sm-1',
          senderSessionId: 'ses-child-1',
          recipientSessionId: 'ses-parent',
          content: [{ type: 'text', text: 'Found 0 critical issues.' }]
        }
      }
    });
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId: 'ses-parent',
        update: {
          sessionUpdate: 'session_message_chunk',
          messageId: 'sm-1',
          content: { type: 'text', text: ' Verified PKCE.' }
        }
      }
    });
  } else if (msg.method === 'session/cancel' && msg.params.sessionId === 'ses-child-1') {
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-child-1', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'cancelled' } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-parent', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'cancelled' } } });
  } else if (msg.method === 'session/close') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            var history = new Ai.Tlbx.Ade.Server.Services.Sessions.SessionAppServerControlHistoryService();
            await using (var runtime = new AcpAppServerControlAgentRuntime(
                "fake-c4",
                "Fake ACP C4",
                [scriptPath, logPath],
                e => { history.Append(e); events.Enqueue(e); }))
            {
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c4-attach",
                    SessionId = "s-c4",
                    Type = "runtime.attach",
                    AttachRuntime = new AppServerControlAttachRuntimeRequest
                    {
                        SessionId = "s-c4",
                        Provider = "fake-c4",
                        RuntimeKind = "acp-v1",
                        WorkingDirectory = tempDir,
                        ExecutablePath = node,
                        ExecutableArguments = [scriptPath, logPath]
                    }
                }, ct);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c4-turn",
                    SessionId = "s-c4",
                    Type = "turn.start",
                    StartTurn = new AppServerControlTurnRequest { Text = "Run security audit" }
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.ItemId == "acp:session-msg:ses-parent:sm-1" && e.Item?.Detail?.Contains("Verified PKCE.", StringComparison.Ordinal) == true), ct);

                // Interrupt parent turn -> must propagate session/cancel to cancellable active child subagent!
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c4-interrupt",
                    SessionId = "s-c4",
                    Type = "turn.interrupt",
                    InterruptTurn = new AppServerControlInterruptRequest()
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.ItemId == "acp:subagent:ses-child-1" && e.Item?.Status == "cancelled"), ct);

                // Verify structured visibility in history snapshot (child output, session reference tool content, session message)
                var snapshot = history.GetSnapshot("s-c4")!;
                Assert.Contains(snapshot.History, h => h.ItemId == "acp:subagent:ses-child-1" && h.ToolPresentation?.Evidence?.Contains("Auditing OAuth token refresh", StringComparison.Ordinal) == true);
                Assert.Contains(snapshot.History, h => h.ItemId == "tc-sub-1" && h.ToolPresentation?.Evidence?.Contains("[subagent session: ses-child-1]", StringComparison.Ordinal) == true);
                Assert.Contains(snapshot.History, h => h.ItemId == "acp:session-msg:ses-parent:sm-1" && h.ToolPresentation?.Evidence?.Contains("Found 0 critical issues. Verified PKCE.", StringComparison.Ordinal) == true);
            }

            var rpcLines = (await File.ReadAllLinesAsync(logPath, ct)).Select(l => JsonDocument.Parse(l)).ToList();
            try
            {
                Assert.Contains(rpcLines, d =>
                    d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/cancel" &&
                    d.RootElement.GetProperty("params").GetProperty("sessionId").GetString() == "ses-child-1");
            }
            finally
            {
                foreach (var doc in rpcLines) doc.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V2Campaign5UnstableFeaturesWorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-c5-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-c5.mjs");
        var logPath = Path.Combine(tempDir, "rpc-log.jsonl");

        var fakeServerJs = """
import readline from 'node:readline';
import fs from 'node:fs';

const logPath = process.argv[2];
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
let speedVal = 'normal';

function air(suggestions, sessionId = 'ses-c5-root') {
  send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId,
    update: { sessionUpdate: 'session_info_update', _meta: { promptSuggestions: { suggestions } } } } });
}

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function log(obj) {
  fs.appendFileSync(logPath, JSON.stringify(obj) + '\n');
}

function configOptions() {
  return [
    {
      id: 'speed',
      name: 'Speed',
      category: 'speed',
      type: 'select',
      currentValue: speedVal,
      options: [{ value: 'normal', name: 'Normal' }, { value: 'fast', name: 'Fast' }]
    }
  ];
}

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  log(msg);
  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 2,
        info: { name: 'fake-acp-c5', version: '2.0.0' },
        capabilities: {
          auth: { status: {} },
          providers: {},
          session: {
            prompt: {},
            mcp: { stdio: {}, http: {}, acp: {} },
            fork: {},
            archive: {},
            status: {},
            options: {},
            title: {}
          }
        }
      }
    });
  } else if (msg.method === 'session/new') {
    air([{ text: ' ' }, { text: 'x'.repeat(4097) }, { text: ' Review changes ' }, { text: 'Other' }]);
    air([{ text: 'Foreign' }], 'another-session');
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-c5-root', configOptions: configOptions() } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c5-root', update: { sessionUpdate: 'cursor_update', cursorId: 'cur-42', capabilities: { fork: {} } } } });
    send({ jsonrpc: '2.0', method: 'auth/status_update', params: { state: 'authenticated', accounts: [{ id: 'acc-1', label: 'user@example.com' }] } });
    send({ jsonrpc: '2.0', id: 'mcp-in-1', method: 'mcp/message', params: { serverId: 'client-srv', requestId: 'req-1', method: 'tools/list', sessionId: 'ses-c5-root', toolCallId: 'tc-9' } });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'message-c5' } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c5-root', update: { sessionUpdate: 'state_update', state: 'running' } } });
    air([{ text: 'Late from previous turn' }]);
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c5-root', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'end_turn' } } });
    air([{ text: 'Check the diff' }]);
    air([]);
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-c5-root', update: { sessionUpdate: 'prompt_suggestions_update', suggestions: [{ prompt: [{ type: 'text', text: 'Run tests' }] }, { prompt: [{ type: 'text', text: 'Review diff' }] }] } } });
    air([{ text: 'Stale AIR suggestion' }]);
    air([]);
  } else if (msg.method === 'session/set_config_option') {
    speedVal = msg.params.value;
    send({ jsonrpc: '2.0', id: msg.id, result: { configOptions: configOptions() } });
  } else if (msg.method === 'session/fork') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-c5-fork-1', configOptions: configOptions(), availableCommands: [] } });
  } else if (msg.method === 'session/set_title' || msg.method === 'session/archive' || msg.method === 'session/unarchive' || msg.method === 'session/close') {
    send({ jsonrpc: '2.0', id: msg.id, result: {} });
  } else if (msg.method === 'session/status') {
    send({ jsonrpc: '2.0', id: msg.id, result: { status: 'active', state: { state: 'idle' } } });
  } else if (msg.method === 'session/options') {
    send({ jsonrpc: '2.0', id: msg.id, result: { configOptions: configOptions(), availableCommands: [] } });
  } else if (msg.method === 'auth/status') {
    send({ jsonrpc: '2.0', id: msg.id, result: { state: 'authenticated', accounts: [{ id: 'acc-1' }] } });
  } else if (msg.method === 'providers/list') {
    send({ jsonrpc: '2.0', id: msg.id, result: { providers: [{ providerId: 'openai', enabled: true }] } });
  } else if (msg.method === 'providers/set' || msg.method === 'providers/disable') {
    send({ jsonrpc: '2.0', id: msg.id, result: { ok: true } });
  } else if (msg.method === 'mcp/message') {
    send({ jsonrpc: '2.0', id: msg.id, result: { result: { tools: [] } } });
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            await using (var runtime = new AcpAppServerControlAgentRuntime(
                "fake-c5",
                "Fake ACP C5",
                [scriptPath, logPath],
                events.Enqueue))
            {
                var attach = new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c5-attach",
                    SessionId = "s-c5",
                    Type = "runtime.attach",
                    AttachRuntime = new AppServerControlAttachRuntimeRequest
                    {
                        SessionId = "s-c5",
                        Provider = "fake-c5",
                        RuntimeKind = "acp-v1",
                        WorkingDirectory = tempDir,
                        ExecutablePath = node,
                        ExecutableArguments = [scriptPath, logPath],
                        JetBrainsAir = true
                    }
                };
                await runtime.ExecuteAsync(attach, ct);

                await WaitUntilAsync(() => events.Any(e => e.Raw?.Method == "cursor_update") && events.Any(e => e.Raw?.Method == "mcp/message"), ct);

                Assert.Contains(events, e => e.AgentMetadataUpdated?.PromptSuggestion == "Review changes" && !e.IsReplay);
                // Changing the preference must not disconnect or renegotiate a live process.
                attach.CommandId = "c5-reattach";
                attach.AttachRuntime.JetBrainsAir = false;
                await runtime.ExecuteAsync(attach, ct);
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c5-turn",
                    SessionId = "s-c5",
                    Type = "turn.start",
                    StartTurn = new AppServerControlTurnRequest { Text = "Review changes" }
                }, ct);
                await WaitUntilAsync(() => events.Any(e => e.AgentMetadataUpdated?.PromptSuggestion == "Run tests"), ct);

                // Configure fastMode -> ACP speed config option
                var cfgOutcome = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c5-speed",
                    SessionId = "s-c5",
                    Type = "runtime.configure",
                    Configure = new AppServerControlConfigureRequest
                    {
                        ExpectedThreadId = "ses-c5-root",
                        Settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["fastMode"] = JsonElement.Parse("\"on\"")
                        }
                    }
                }, ct);
                Assert.Equal("applied", cfgOutcome.Result.Configured!.Status);
                Assert.Equal("on", cfgOutcome.Result.Configured.EffectiveSettings["fastMode"].GetString());

                Assert.Equal(new[] { "Review changes", "Check the diff", string.Empty, "Run tests" },
                    events.Select(e => e.AgentMetadataUpdated?.PromptSuggestion).OfType<string>(), StringComparer.Ordinal);
                Assert.DoesNotContain(events, e => e.Raw?.Method == "session_info_update" && e.Type == "agent.state");

                // Fork using captured cursor_update cursorId + initial configOptions
                var forkOutcome = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c5-fork",
                    SessionId = "s-c5",
                    Type = "session.fork",
                    ForkSession = new AppServerControlSessionForkRequest
                    {
                        ConfigOptions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["speed"] = JsonElement.Parse("\"fast\"")
                        }
                    }
                }, ct);
                Assert.Equal("ses-c5-fork-1", forkOutcome.Result.ForkedSession!.SessionId);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-title", SessionId = "s-c5", Type = "session.set_title", SessionTitle = new() { Title = "Forked Plan" } }, ct);
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-arch", SessionId = "s-c5", Type = "session.archive", SessionTarget = new() { ProviderSessionId = "ses-c5-fork-1" } }, ct);
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-unarch", SessionId = "s-c5", Type = "session.unarchive", SessionTarget = new() { ProviderSessionId = "ses-c5-fork-1" } }, ct);

                var statusRes = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-status", SessionId = "s-c5", Type = "session.status", SessionTarget = new() { ProviderSessionId = "ses-c5-root" } }, ct);
                Assert.Equal("active", statusRes.Result.RawPayload!.Value.GetProperty("status").GetString());

                var optsRes = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-opts", SessionId = "s-c5", Type = "session.options" }, ct);
                Assert.True(optsRes.Result.RawPayload!.Value.TryGetProperty("configOptions", out _));

                var authRes = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-auth", SessionId = "s-c5", Type = "auth.status" }, ct);
                Assert.Equal("authenticated", authRes.Result.RawPayload!.Value.GetProperty("state").GetString());

                var provList = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-plist", SessionId = "s-c5", Type = "providers.list" }, ct);
                Assert.Equal(1, provList.Result.RawPayload!.Value.GetProperty("providers").GetArrayLength());

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-pset", SessionId = "s-c5", Type = "providers.set", ProviderConfig = new() { ProviderId = "openai", ApiType = "openai", BaseUrl = "https://api.example.invalid/v1" } }, ct);
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope { CommandId = "c5-pdis", SessionId = "s-c5", Type = "providers.disable", ProviderConfig = new() { ProviderId = "openai" } }, ct);

                var mcpOut = await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "c5-mcp",
                    SessionId = "s-c5",
                    Type = "mcp.message",
                    McpMessage = new() { ServerId = "srv-1", RequestId = "m-1", Method = "tools/list", ProviderSessionId = "ses-c5-root", ToolCallId = "tc-1" }
                }, ct);
                Assert.True(mcpOut.Result.RawPayload!.Value.TryGetProperty("result", out _));
            }

            var rpcLines = (await File.ReadAllLinesAsync(logPath, ct)).Select(l => JsonDocument.Parse(l)).ToList();
            try
            {
                var initialize = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "initialize").RootElement.GetProperty("params");
                foreach (var key in new[] { "capabilities", "clientCapabilities" })
                {
                    var caps = initialize.GetProperty(key);
                    Assert.Equal(JsonValueKind.Object, caps.GetProperty("session").GetProperty("promptSuggestions").ValueKind);
                    var air = caps.GetProperty("_meta").GetProperty("jetbrains").GetProperty("air");
                    Assert.Equal(1, air.GetProperty("version").GetInt32());
                    Assert.Equal(0, air.GetProperty("capabilities").GetArrayLength());
                }
                foreach (var key in new[] { "info", "clientInfo" })
                    Assert.Equal("tlbx", initialize.GetProperty(key).GetProperty("name").GetString());
                var forkRpc = rpcLines.First(d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/fork").RootElement;
                Assert.Equal("cur-42", forkRpc.GetProperty("params").GetProperty("cursorId").GetString());
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("id", out var id) && id.GetString() == "mcp-in-1");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "providers/set");
                Assert.Contains(rpcLines, d => d.RootElement.TryGetProperty("method", out var m) && m.GetString() == "providers/disable");
            }
            finally
            {
                foreach (var doc in rpcLines) doc.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task V1AssistantSegmentsPreserveChronologicalOrderAroundToolCalls()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-seg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-seg.mjs");

        var fakeServerJs = """
import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
function send(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  if (msg.method === 'initialize') {
    send({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1, agentInfo: { name: 'Fake Antigravity', version: '1.0.0' }, agentCapabilities: {} } });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-seg-1' } });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Step 1 progress' } } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'tool_call', toolCallId: 'tc-edit-1', kind: 'edit', title: 'File /Q:/repos/tlbx-1/a.ts', status: 'in_progress' } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-edit-1', status: 'completed' } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Step 2 progress' } } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'tool_call', toolCallId: 'tc-cmd-2', kind: 'execute', title: 'dotnet build', status: 'in_progress' } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-cmd-2', status: 'completed' } } });
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-seg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Final completion summary' } } } });
    send({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } });
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            var history = new SessionAppServerControlHistoryService();
            await using var runtime = new AcpAppServerControlAgentRuntime(
                "antigravity",
                "Fake Antigravity",
                [scriptPath],
                evt =>
                {
                    events.Enqueue(evt);
                    history.Append(evt);
                });

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "seg-attach",
                SessionId = "s-seg",
                Type = "runtime.attach",
                AttachRuntime = new AppServerControlAttachRuntimeRequest
                {
                    SessionId = "s-seg",
                    Provider = "antigravity",
                    RuntimeKind = "acp-v1",
                    WorkingDirectory = tempDir,
                    ExecutablePath = node,
                    ExecutableArguments = [scriptPath]
                }
            }, ct);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "seg-turn",
                SessionId = "s-seg",
                Type = "turn.start",
                StartTurn = new AppServerControlTurnRequest { Text = "Do multi-step work" }
            }, ct);

            await WaitUntilAsync(() => events.Any(e => e.Type == "turn.completed" && e.TurnCompleted?.State == "completed"), ct);

            var window = history.GetSnapshot("s-seg");
            Assert.NotNull(window);
            var ordered = window!.History.OrderBy(static item => item.Order).ToList();
            var idxStep1 = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Step 1 progress", StringComparison.Ordinal));
            var idxEdit1 = ordered.FindIndex(static item => item.Kind == "tool" && item.ItemId == "tc-edit-1");
            var idxStep2 = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Step 2 progress", StringComparison.Ordinal));
            var idxCmd2 = ordered.FindIndex(static item => item.Kind == "tool" && item.ItemId == "tc-cmd-2");
            var idxFinal = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Final completion summary", StringComparison.Ordinal));

            Assert.True(idxStep1 >= 0);
            Assert.True(idxEdit1 > idxStep1);
            Assert.True(idxStep2 > idxEdit1);
            Assert.True(idxCmd2 > idxStep2);
            Assert.True(idxFinal > idxCmd2);
            Assert.Equal("completed", ordered[idxStep1].Status);
            Assert.Equal("completed", ordered[idxStep2].Status);
            Assert.Equal("completed", ordered[idxFinal].Status);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AntigravityActiveTurnDoesNotHijackIntermediateNarrationIntoStaleBackgroundReply()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-bg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-bg.mjs");

        var fakeServerJs = """
import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
function send(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }
let promptCount = 0;

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  if (msg.method === 'initialize') {
    send({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1, agentInfo: { name: 'Fake Antigravity', version: '1.0.0' }, agentCapabilities: {} } });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-bg-1' } });
  } else if (msg.method === 'session/prompt') {
    promptCount += 1;
    if (promptCount === 1) {
      send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Turn 1 answer' } } } });
      send({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } });
      setTimeout(() => {
        send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Background note after turn 1' } } } });
      }, 25);
    } else {
      send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Turn 2 intermediate narration' } } } });
      send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'tool_call', toolCallId: 'tc-turn2', kind: 'execute', title: 'git status', status: 'in_progress' } } });
      send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'tool_call_update', toolCallId: 'tc-turn2', status: 'completed' } } });
      send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-bg-1', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'Turn 2 final summary' } } } });
      send({ jsonrpc: '2.0', id: msg.id, result: { stopReason: 'end_turn' } });
    }
  }
});
""";

        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            var history = new SessionAppServerControlHistoryService();
            await using var runtime = new AcpAppServerControlAgentRuntime(
                "antigravity",
                "Fake Antigravity",
                [scriptPath],
                evt =>
                {
                    events.Enqueue(evt);
                    history.Append(evt);
                });

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "bg-attach",
                SessionId = "s-bg",
                Type = "runtime.attach",
                AttachRuntime = new AppServerControlAttachRuntimeRequest
                {
                    SessionId = "s-bg",
                    Provider = "antigravity",
                    RuntimeKind = "acp-v1",
                    WorkingDirectory = tempDir,
                    ExecutablePath = node,
                    ExecutableArguments = [scriptPath]
                }
            }, ct);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "bg-turn-1",
                SessionId = "s-bg",
                Type = "turn.start",
                StartTurn = new AppServerControlTurnRequest { Text = "First turn" }
            }, ct);

            await WaitUntilAsync(() => events.Any(e => e.Type == "turn.completed"), ct);
            await WaitUntilAsync(() =>
                history.GetSnapshot("s-bg")?.History.Any(h => h.Kind == "assistant" && h.Body.Contains("Background note after turn 1", StringComparison.Ordinal)) == true, ct);

            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "bg-turn-2",
                SessionId = "s-bg",
                Type = "turn.start",
                StartTurn = new AppServerControlTurnRequest { Text = "Second turn" }
            }, ct);

            await WaitUntilAsync(() => events.Count(e => e.Type == "turn.completed") >= 2, ct);

            var window = history.GetSnapshot("s-bg");
            Assert.NotNull(window);
            var ordered = window!.History.OrderBy(static item => item.Order).ToList();
            var idxTurn1 = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Turn 1 answer", StringComparison.Ordinal));
            var idxBg = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Background note after turn 1", StringComparison.Ordinal));
            var idxMid2 = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Turn 2 intermediate narration", StringComparison.Ordinal));
            var idxTool2 = ordered.FindIndex(static item => item.Kind == "tool" && item.ItemId == "tc-turn2");
            var idxFinal2 = ordered.FindIndex(static item => item.Kind == "assistant" && item.Body.Contains("Turn 2 final summary", StringComparison.Ordinal));

            Assert.True(idxTurn1 >= 0);
            Assert.True(idxBg > idxTurn1);
            Assert.DoesNotContain("Turn 2 intermediate narration", ordered[idxBg].Body, StringComparison.Ordinal);
            Assert.Equal("completed", ordered[idxBg].Status);
            Assert.True(idxMid2 > idxBg);
            Assert.True(idxTool2 > idxMid2);
            Assert.True(idxFinal2 > idxTool2);
            Assert.Equal(ordered[idxTool2].TurnId, ordered[idxMid2].TurnId);
            Assert.NotEqual(ordered[idxBg].TurnId, ordered[idxMid2].TurnId, StringComparer.Ordinal);
            Assert.Equal("completed", ordered[idxMid2].Status);
            Assert.Equal("completed", ordered[idxFinal2].Status);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AcpElicitationPairsOtherFieldsAndReadsArrayItemOptions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-acp-elicit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-acp-elicit.mjs");
        var logPath = Path.Combine(tempDir, "rpc.jsonl");

        var fakeServerJs = """
import readline from 'node:readline';
import fs from 'node:fs';

const logPath = process.argv[2];
const send = (obj) => process.stdout.write(JSON.stringify(obj) + '\n');
const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });

rl.on('line', (line) => {
  if (!line.trim()) return;
  fs.appendFileSync(logPath, line + '\n');
  const msg = JSON.parse(line);
  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 1,
        agentInfo: { name: 'antigravity-fake', version: '2.0.0' },
        agentCapabilities: { loadSession: true }
      }
    });
  } else if (msg.method === 'session/new') {
    send({ jsonrpc: '2.0', id: msg.id, result: { sessionId: 'ses-elicit-1' } });
  } else if (msg.method === 'session/prompt') {
    send({ jsonrpc: '2.0', id: msg.id, result: { messageId: 'user-e-1' } });
    send({
      jsonrpc: '2.0',
      id: 'elicit-ask-1',
      method: 'elicitation/create',
      params: {
        sessionId: 'ses-elicit-1',
        mode: 'form',
        message: 'The agent has 3 questions.',
        requestedSchema: {
          type: 'object',
          properties: {
            q1: {
              type: 'string',
              title: 'Platform scope?',
              oneOf: [
                { const: '1', title: 'Windows-first' },
                { const: '2', title: 'All OS' }
              ]
            },
            q1_other: {
              type: 'string',
              title: 'Other',
              description: 'Optional free-form answer to: Platform scope?'
            },
            q2: {
              type: 'array',
              title: 'Enabled backends?',
              items: {
                type: 'string',
                oneOf: [
                  { const: 'a', title: 'Win32' },
                  { const: 'b', title: 'UIA' }
                ]
              }
            },
            q2_other: {
              type: 'string',
              title: 'Other',
              description: 'Optional free-form answer to: Enabled backends?'
            },
            q3: {
              type: 'string',
              title: 'Extra notes'
            }
          }
        }
      }
    });
  } else if (msg.id === 'elicit-ask-1') {
    send({ jsonrpc: '2.0', method: 'session/update', params: { sessionId: 'ses-elicit-1', update: { sessionUpdate: 'state_update', state: 'idle', stopReason: 'end_turn' } } });
  }
});
""";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = cts.Token;
        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);
        var node = ResolveNodeExecutable();
        try
        {
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            await using (var runtime = new AcpAppServerControlAgentRuntime(
                "antigravity",
                "Antigravity",
                [scriptPath, logPath],
                events.Enqueue))
            {
                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "e-attach",
                    SessionId = "s-elicit",
                    Type = "runtime.attach",
                    AttachRuntime = new AppServerControlAttachRuntimeRequest
                    {
                        SessionId = "s-elicit",
                        Provider = "antigravity",
                        RuntimeKind = "acp-v1",
                        WorkingDirectory = tempDir,
                        ExecutablePath = node,
                        ExecutableArguments = [scriptPath, logPath]
                    }
                }, ct);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "e-turn",
                    SessionId = "s-elicit",
                    Type = "turn.start",
                    StartTurn = new AppServerControlTurnRequest { Text = "Ask me" }
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.UserInputRequested is not null), ct);
                var req = events.First(e => e.UserInputRequested is not null);
                var qs = req.UserInputRequested!.Questions;

                Assert.Equal(3, qs.Count);
                Assert.Equal("q1", qs[0].Id);
                Assert.Equal("Platform scope?", qs[0].Question);
                Assert.True(qs[0].AllowCustomAnswer);
                Assert.True(qs[0].Optional);
                Assert.Equal(2, qs[0].Options.Count);

                Assert.Equal("q2", qs[1].Id);
                Assert.Equal("Enabled backends?", qs[1].Question);
                Assert.True(qs[1].MultiSelect);
                Assert.True(qs[1].AllowCustomAnswer);
                Assert.Equal(2, qs[1].Options.Count);
                Assert.Equal("a", qs[1].Options[0].Value);
                Assert.Equal("Win32", qs[1].Options[0].Label);

                Assert.Equal("q3", qs[2].Id);
                Assert.True(qs[2].Optional);
                Assert.True(qs[2].AllowCustomAnswer);

                await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
                {
                    CommandId = "e-resolve",
                    SessionId = "s-elicit",
                    Type = "user-input.resolve",
                    ResolveUserInput = new AppServerControlUserInputResolutionCommand
                    {
                        RequestId = req.RequestId!,
                        Answers =
                        [
                            new AppServerControlAnsweredQuestion { QuestionId = "q1", Answers = ["1"] },
                            new AppServerControlAnsweredQuestion { QuestionId = "q2", Answers = ["a", "Custom backend"] }
                        ]
                    }
                }, ct);

                await WaitUntilAsync(() => events.Any(e => e.Type == "turn.completed"), ct);
            }

            var rpcLines = (await File.ReadAllLinesAsync(logPath, ct)).Select(l => JsonDocument.Parse(l)).ToList();
            try
            {
                var reply = rpcLines.First(d => d.RootElement.TryGetProperty("id", out var id) && id.GetString() == "elicit-ask-1").RootElement;
                var result = reply.GetProperty("result");
                Assert.Equal("accept", result.GetProperty("action").GetString());
                var content = result.GetProperty("content");
                Assert.Equal("1", content.GetProperty("q1").GetString());
                Assert.False(content.TryGetProperty("q1_other", out _));
                Assert.Equal(JsonValueKind.Array, content.GetProperty("q2").ValueKind);
                Assert.Equal("a", content.GetProperty("q2")[0].GetString());
                Assert.Equal("Custom backend", content.GetProperty("q2_other").GetString());
                Assert.False(content.TryGetProperty("q3", out _));
            }
            finally
            {
                foreach (var d in rpcLines) d.Dispose();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GrokAcpModelsUpdateAndModelChangedExposeGrok5AndPerModelReasoningEfforts()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "tlbx-grok-acp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var scriptPath = Path.Combine(tempDir, "fake-grok-acp.mjs");
        var fakeServerJs = """
import readline from 'node:readline';

const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
function send(obj) { process.stdout.write(JSON.stringify(obj) + '\n'); }

const grok5Efforts = [
  { id: 'xhigh', value: 'xhigh', label: 'Extra High', description: 'Maximum reasoning', default: false },
  { id: 'high', value: 'high', label: 'High', description: 'Thorough reasoning', default: true },
  { id: 'low', value: 'low', label: 'Low', description: 'Fastest', default: false }
];

let currentModel = 'grok-4.7';
let currentEffort = 'high';

rl.on('line', (line) => {
  if (!line.trim()) return;
  const msg = JSON.parse(line);
  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 1,
        agentCapabilities: { loadSession: true, sessionCapabilities: { list: {}, resume: {}, close: {} } },
        _meta: {
          agentVersion: '1.0.124',
          modelState: {
            currentModelId: 'grok-4.7',
            availableModels: [
              { modelId: 'grok-4.7', name: 'Grok 4.7', description: 'Current flagship', _meta: { reasoningEfforts: grok5Efforts } }
            ]
          }
        }
      }
    });
  } else if (msg.method === 'session/new') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        sessionId: 'grok-ses-1',
        configOptions: [
          { id: 'model', name: 'Model', category: 'model', type: 'select', currentValue: currentModel, options: [{ value: 'grok-4.7', name: 'Grok 4.7' }] },
          { id: 'reasoning_effort', name: 'Reasoning Effort', category: 'thought_level', type: 'select', currentValue: currentEffort, options: [{ value: 'xhigh', name: 'Extra High' }, { value: 'high', name: 'High' }, { value: 'low', name: 'Low' }] }
        ]
      }
    });
    // Async model refresh introducing Grok 5
    send({
      jsonrpc: '2.0',
      method: '_x.ai/models/update',
      params: {
        currentModelId: 'grok-4.7',
        availableModels: [
          { modelId: 'grok-5', name: 'Grok 5', description: 'Next-gen frontier model', _meta: { reasoningEfforts: grok5Efforts } },
          { modelId: 'grok-4.7', name: 'Grok 4.7', description: 'Current flagship', _meta: { reasoningEfforts: grok5Efforts } }
        ]
      }
    });
  } else if (msg.method === 'session/set_config_option') {
    if (msg.params.configId === 'model') currentModel = msg.params.value;
    if (msg.params.configId === 'reasoning_effort') currentEffort = msg.params.value;
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        configOptions: [
          { id: 'model', name: 'Model', category: 'model', type: 'select', currentValue: currentModel, options: [{ value: 'grok-5', name: 'Grok 5' }, { value: 'grok-4.7', name: 'Grok 4.7' }] },
          { id: 'reasoning_effort', name: 'Reasoning Effort', category: 'thought_level', type: 'select', currentValue: currentEffort, options: [{ value: 'xhigh', name: 'Extra High' }, { value: 'high', name: 'High' }, { value: 'low', name: 'Low' }] }
        ]
      }
    });
    send({
      jsonrpc: '2.0',
      method: '_x.ai/session_notification',
      params: {
        sessionId: 'grok-ses-1',
        update: { sessionUpdate: 'model_changed', model_id: currentModel, reasoning_effort: 'xhigh' }
      }
    });
  }
});
""";
        await File.WriteAllTextAsync(scriptPath, fakeServerJs, Encoding.UTF8, ct);

        try
        {
            var node = ResolveNodeExecutable();
            var events = new ConcurrentQueue<AppServerControlProviderEvent>();
            await using var runtime = new AcpAppServerControlAgentRuntime("grok", "Grok Build", [scriptPath], events.Enqueue);
            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "g-attach",
                SessionId = "s-grok",
                Type = "runtime.attach",
                AttachRuntime = new AppServerControlAttachRuntimeRequest
                {
                    SessionId = "s-grok",
                    Provider = "grok",
                    RuntimeKind = "acp-v1",
                    WorkingDirectory = tempDir,
                    ExecutablePath = node,
                    ExecutableArguments = [scriptPath]
                }
            }, ct);

            // Wait for async _x.ai/models/update to expose grok-5 with description + per-model reasoningEfforts
            await WaitUntilAsync(() => events.Any(e =>
                e.Type == "quick-settings.updated" &&
                e.QuickSettingsUpdated?.ModelOptions?.Any(m => m.Value == "grok-5") == true), ct);

            var updateEvent = events.Last(e =>
                e.Type == "quick-settings.updated" &&
                e.QuickSettingsUpdated?.ModelOptions?.Any(m => m.Value == "grok-5") == true);
            var grok5 = Assert.Single(updateEvent.QuickSettingsUpdated!.ModelOptions!, m => m.Value == "grok-5");
            Assert.Equal("Grok 5", grok5.Label);
            Assert.Equal("Next-gen frontier model", grok5.Description);
            Assert.NotNull(grok5.EffortOptions);
            Assert.Contains(grok5.EffortOptions!, o => o.Value == "xhigh");

            // Switching to grok-5 must succeed and model_changed notification must sync effort to xhigh
            await runtime.ExecuteAsync(new AppServerControlHostCommandEnvelope
            {
                CommandId = "g-cfg",
                SessionId = "s-grok",
                Type = "runtime.configure",
                Configure = new AppServerControlConfigureRequest
                {
                    ExpectedThreadId = "grok-ses-1",
                    Settings = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["model"] = JsonSerializer.SerializeToElement("grok-5")
                    }
                }
            }, ct);

            try
            {
                await WaitUntilAsync(() => events.Any(e =>
                    e.Type == "quick-settings.updated" &&
                    e.QuickSettingsUpdated?.Model == "grok-5" &&
                    e.QuickSettingsUpdated?.Effort == "xhigh"), ct, TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException)
            {
                var afterLog = string.Join(" | ", events.Select(e => $"{e.Type}:m={e.QuickSettingsUpdated?.Model},e={e.QuickSettingsUpdated?.Effort}"));
                Assert.Fail($"Expected grok-5 + xhigh. Events: {afterLog}");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
