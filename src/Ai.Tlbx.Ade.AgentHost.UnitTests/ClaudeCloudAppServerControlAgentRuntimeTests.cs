using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;
using Xunit;

namespace Ai.Tlbx.Ade.AgentHost.UnitTests;

public sealed class ClaudeCloudAppServerControlAgentRuntimeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _profileDir;
    private readonly string _workDir;

    public ClaudeCloudAppServerControlAgentRuntimeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "tlbx-claude-cloud-tests-" + Guid.NewGuid().ToString("N"));
        _profileDir = Path.Combine(_tempDir, "profile");
        _workDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(Path.Combine(_profileDir, ".claude"));
        Directory.CreateDirectory(Path.Combine(_workDir, ".git"));

        var expiresAt = DateTimeOffset.UtcNow.AddHours(4).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        File.WriteAllText(
            Path.Combine(_profileDir, ".claude", ".credentials.json"),
            $$"""
            {
              "claudeAiOauth": {
                "accessToken": "sk-ant-oat01-test-token",
                "refreshToken": "sk-ant-ort01-test-refresh",
                "expiresAt": {{expiresAt}},
                "organizationUuid": "org-uuid-123"
              }
            }
            """);

        File.WriteAllText(
            Path.Combine(_workDir, ".git", "config"),
            """
            [core]
                bare = false
            [remote "origin"]
                url = git@github.com:tlbx-ai/tlbx.git
            """);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    [Fact]
    public async Task IntentionalAttachDelaysSessionCreationUntilFirstPromptAndStreamsFollowUps()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeClaudeCloudTransport();
        var events = new ConcurrentQueue<AppServerControlProviderEvent>();

        await using var runtime = new ClaudeCloudAppServerControlAgentRuntime(
            events.Enqueue,
            transport,
            TimeSpan.FromMilliseconds(20));

        // 1. Intentional attach must NOT create a remote Claude Cloud session yet.
        var attachOutcome = await runtime.ExecuteAsync(CreateAttachCommand(), ct);
        Assert.Equal("accepted", attachOutcome.Result.Status);
        Assert.Equal(0, transport.CreateSessionRequests.Count);
        Assert.Contains(events, e => e.Type == "thread.ready" && string.IsNullOrEmpty(e.ThreadState?.ProviderThreadId));

        // 2. First prompt materializes the remote session with env + git repo source.
        transport.EnqueueEventsSnapshot(
            """
            {
              "data": [
                {
                  "uuid": "ev-user-1",
                  "type": "user",
                  "message": { "role": "user", "content": "Inspect the repo" }
                },
                {
                  "uuid": "ev-asst-1",
                  "type": "assistant",
                  "message": {
                    "role": "assistant",
                    "content": [
                      { "type": "thinking", "thinking": "Checking repository files" },
                      { "type": "tool_use", "id": "tu-1", "name": "Bash", "input": { "command": "git status" } },
                      { "type": "text", "text": "FIRST_CLOUD_REPLY" }
                    ]
                  }
                },
                {
                  "uuid": "ev-tool-1",
                  "type": "user",
                  "message": {
                    "role": "user",
                    "content": [
                      { "type": "tool_result", "tool_use_id": "tu-1", "content": "On branch dev" }
                    ]
                  }
                },
                {
                  "uuid": "ev-result-1",
                  "type": "result",
                  "subtype": "success",
                  "is_error": false,
                  "result": "FIRST_CLOUD_REPLY"
                }
              ]
            }
            """);

        var firstTurn = await runtime.ExecuteAsync(CreateTurnStartCommand("Inspect the repo"), ct);
        Assert.Equal("accepted", firstTurn.Result.Status);
        Assert.Single(transport.CreateSessionRequests);
        Assert.Equal("env_default_cloud", transport.LastCreateEnvironmentId);
        Assert.Equal("https://github.com/tlbx-ai/tlbx", transport.LastCreateGitUrl);

        await WaitUntilAsync(
            () => events.Any(e => e.Type == "turn.completed" && e.TurnId == firstTurn.Result.Accepted!.TurnId),
            ct);

        Assert.Contains(events, e => e.Type == "thread.ready" && e.ThreadState?.ProviderThreadId == "session_cloud_001");
        Assert.Contains(events, e => e.Type == "item.completed" && e.Item?.ItemType == "agent_message" && e.Item.Detail == "FIRST_CLOUD_REPLY");
        Assert.Contains(events, e => e.Type == "item.started" && e.Item?.ItemType == "tool_call" && e.ItemId == "tu-1");
        Assert.Contains(events, e => e.Type == "item.completed" && e.Item?.ItemType == "tool_call" && e.ItemId == "tu-1");

        // 3. Follow-up prompt posts to /v1/sessions/{id}/events without recreating the session.
        transport.EnqueueEventsSnapshot(
            """
            {
              "data": [
                {
                  "uuid": "ev-user-1",
                  "type": "user",
                  "message": { "role": "user", "content": "Inspect the repo" }
                },
                {
                  "uuid": "ev-asst-1",
                  "type": "assistant",
                  "message": {
                    "role": "assistant",
                    "content": [
                      { "type": "text", "text": "FIRST_CLOUD_REPLY" }
                    ]
                  }
                },
                {
                  "uuid": "ev-result-1",
                  "type": "result",
                  "subtype": "success",
                  "is_error": false
                },
                {
                  "uuid": "ev-user-2",
                  "type": "user",
                  "message": { "role": "user", "content": "Now summarize" }
                },
                {
                  "uuid": "ev-asst-2",
                  "type": "assistant",
                  "message": {
                    "role": "assistant",
                    "content": [
                      { "type": "text", "text": "FOLLOWUP_CLOUD_REPLY" }
                    ]
                  }
                },
                {
                  "uuid": "ev-result-2",
                  "type": "result",
                  "subtype": "success",
                  "is_error": false
                }
              ]
            }
            """);

        var secondTurn = await runtime.ExecuteAsync(CreateTurnStartCommand("Now summarize"), ct);
        Assert.Equal("accepted", secondTurn.Result.Status);
        Assert.Single(transport.CreateSessionRequests);
        Assert.Single(transport.PostedEventPayloads);

        await WaitUntilAsync(
            () => events.Any(e => e.Type == "turn.completed" && e.TurnId == secondTurn.Result.Accepted!.TurnId),
            ct);

        Assert.Contains(events, e => e.Type == "item.completed" && e.Item?.ItemType == "agent_message" && e.Item.Detail == "FOLLOWUP_CLOUD_REPLY");
    }

    [Fact]
    public async Task ResumeThreadIdReplaysExistingCloudHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeClaudeCloudTransport();
        transport.EnqueueEventsSnapshot(
            """
            {
              "data": [
                {
                  "uuid": "ev-r-1",
                  "type": "user",
                  "message": { "role": "user", "content": "Hello from earlier" }
                },
                {
                  "uuid": "ev-r-2",
                  "type": "assistant",
                  "message": {
                    "role": "assistant",
                    "content": [
                      { "type": "text", "text": "REPLAYED_ANSWER" }
                    ]
                  }
                },
                {
                  "uuid": "ev-r-3",
                  "type": "result",
                  "subtype": "success",
                  "is_error": false
                }
              ]
            }
            """);

        var events = new ConcurrentQueue<AppServerControlProviderEvent>();
        await using var runtime = new ClaudeCloudAppServerControlAgentRuntime(
            events.Enqueue,
            transport,
            TimeSpan.FromMilliseconds(20));

        var attachOutcome = await runtime.ExecuteAsync(
            CreateAttachCommand(resumeThreadId: "session_existing_99", envOverride: "env_override_1"),
            ct);
        Assert.Equal("accepted", attachOutcome.Result.Status);
        Assert.Equal(0, transport.CreateSessionRequests.Count);
        Assert.Contains(events, e => e.Type == "thread.ready" && e.ThreadState?.ProviderThreadId == "session_existing_99");
        Assert.Contains(events, e => e.Type == "item.completed" && e.Item?.ItemType == "agent_message" && e.Item.Detail == "REPLAYED_ANSWER");
    }

    [Fact]
    public async Task InterruptPostsControlRequestAndMarksTurnInterrupted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var transport = new FakeClaudeCloudTransport();
        transport.DefaultEventsJson = """{"data":[{"uuid":"ev-init","type":"env_manager_log","data":{"message":"Booting container"}}]}""";

        var events = new ConcurrentQueue<AppServerControlProviderEvent>();
        await using var runtime = new ClaudeCloudAppServerControlAgentRuntime(
            events.Enqueue,
            transport,
            TimeSpan.FromMilliseconds(20));

        await runtime.ExecuteAsync(CreateAttachCommand(), ct);
        var started = await runtime.ExecuteAsync(CreateTurnStartCommand("Long running work"), ct);
        Assert.Equal("accepted", started.Result.Status);

        var interrupted = await runtime.ExecuteAsync(
            new AppServerControlHostCommandEnvelope
            {
                CommandId = Guid.NewGuid().ToString("N"),
                SessionId = "sess-cloud-1",
                Type = "turn.interrupt"
            },
            ct);
        Assert.Equal("accepted", interrupted.Result.Status);

        Assert.Contains(transport.PostedEventPayloads, body => body.Contains("\"control_request\"", StringComparison.Ordinal));
        Assert.Contains(
            events,
            e => e.Type == "turn.completed" &&
                 e.TurnId == started.Result.Accepted!.TurnId &&
                 e.TurnCompleted?.State == "interrupted");
    }

    private AppServerControlHostCommandEnvelope CreateAttachCommand(
        string? resumeThreadId = null,
        string? envOverride = null)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            env["TLBX_CLOUD_ENVIRONMENT_ID"] = envOverride;
        }

        return new AppServerControlHostCommandEnvelope
        {
            CommandId = Guid.NewGuid().ToString("N"),
            SessionId = "sess-cloud-1",
            Type = "runtime.attach",
            AttachRuntime = new AppServerControlAttachRuntimeRequest
            {
                SessionId = "sess-cloud-1",
                Provider = "claude-cloud",
                RuntimeKind = "claude-cloud",
                WorkingDirectory = _workDir,
                UserProfileDirectory = _profileDir,
                ResumeThreadId = resumeThreadId,
                EnvironmentVariables = env
            }
        };
    }

    private static AppServerControlHostCommandEnvelope CreateTurnStartCommand(string text)
    {
        return new AppServerControlHostCommandEnvelope
        {
            CommandId = Guid.NewGuid().ToString("N"),
            SessionId = "sess-cloud-1",
            Type = "turn.start",
            StartTurn = new AppServerControlTurnRequest { Text = text }
        };
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(15, ct).ConfigureAwait(false);
        }

        Assert.Fail("Timed out waiting for expected Claude Cloud runtime event.");
    }

    private sealed class FakeClaudeCloudTransport : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _eventSnapshots = new();
        public List<string> CreateSessionRequests { get; } = [];
        public List<string> PostedEventPayloads { get; } = [];
        public string? LastCreateEnvironmentId { get; private set; }
        public string? LastCreateGitUrl { get; private set; }
        public string DefaultEventsJson { get; set; } = """{"data":[]}""";

        public void EnqueueEventsSnapshot(string json) => _eventSnapshots.Enqueue(json);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;

            if (request.Method == HttpMethod.Get && path == "/v1/environment_providers")
            {
                return JsonResponse(
                    """
                    {
                      "environments": [
                        {
                          "kind": "anthropic_cloud",
                          "environment_id": "env_default_cloud",
                          "name": "Default",
                          "state": "active"
                        }
                      ]
                    }
                    """);
            }

            if (request.Method == HttpMethod.Post && path == "/v1/sessions")
            {
                CreateSessionRequests.Add(body);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("environment_id", out var envEl))
                {
                    LastCreateEnvironmentId = envEl.GetString();
                }

                if (doc.RootElement.TryGetProperty("session_context", out var ctx) &&
                    ctx.TryGetProperty("sources", out var sources) &&
                    sources.ValueKind == JsonValueKind.Array)
                {
                    using var enumerator = sources.EnumerateArray();
                    if (enumerator.MoveNext() && enumerator.Current.TryGetProperty("url", out var urlEl))
                    {
                        LastCreateGitUrl = urlEl.GetString();
                    }
                }

                return JsonResponse(
                    """
                    {
                      "id": "session_cloud_001",
                      "title": "Test Cloud Session",
                      "session_status": "pending",
                      "environment_id": "env_default_cloud"
                    }
                    """);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/events", StringComparison.Ordinal))
            {
                var snapshot = _eventSnapshots.TryDequeue(out var queued) ? queued : DefaultEventsJson;
                return JsonResponse(snapshot);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/events", StringComparison.Ordinal))
            {
                PostedEventPayloads.Add(body);
                return JsonResponse("""{"ok":true}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse(string json)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
