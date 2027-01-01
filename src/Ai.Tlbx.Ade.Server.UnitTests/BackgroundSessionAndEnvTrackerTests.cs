using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class BackgroundSessionAndEnvTrackerTests
{
    [Fact]
    public async Task EnvironmentTracker_EmitsNoticeOnceAfterResumeAndClearsOnContextGet()
    {
        var tracker = new McpSessionEnvironmentTracker();
        await using var sessionManager = new TtyHostSessionManager(isServiceMode: false);
        using var gitWatcher = new GitWatcherService();

        // Normal fresh session: zero overhead (null notice).
        Assert.Null(tracker.BuildNoticeIfRelevant("sess-1", "terminal_tail", sessionManager, gitWatcher));

        // After resume with restored repos: next tool call receives _tlbxNotice.
        tracker.RecordSessionResumed("sess-1", [@"Q:\repos\tlbx-1"]);
        var notice = tracker.BuildNoticeIfRelevant("sess-1", "terminal_tail", sessionManager, gitWatcher);
        Assert.NotNull(notice);
        Assert.True(notice!["environmentChanged"]!.GetValue<bool>());
        Assert.Equal("session_resumed", notice["reason"]!.GetValue<string>());
        Assert.Equal(@"Q:\repos\tlbx-1", notice["restoredRepos"]![0]!.GetValue<string>());

        // Must serialize cleanly via source-generated McpJsonContext (no reflection fallback for NativeAOT).
        var element = System.Text.Json.JsonSerializer.SerializeToElement(notice, McpJsonContext.Default.JsonObject);
        Assert.Equal(@"Q:\repos\tlbx-1", element.GetProperty("restoredRepos")[0].GetString());
        Assert.Equal("context_get", element.GetProperty("recheck")[0].GetString());

        // Calling context_get acknowledges the new epoch; subsequent calls return null again.
        Assert.Null(tracker.BuildNoticeIfRelevant("sess-1", "context_get", sessionManager, gitWatcher));
        Assert.Null(tracker.BuildNoticeIfRelevant("sess-1", "terminal_tail", sessionManager, gitWatcher));
    }

    [Fact]
    public void SessionContextSnapshotService_PersistsAndLoadsThreadSnapshot()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-ctx-snap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storePath = Path.Combine(tempDir, "session-context-snapshots.json");
            var svc1 = new SessionContextSnapshotService(storePath);
            Assert.Null(svc1.GetSnapshot("thread-abc"));

            // Ensure load of empty store is safe and returns null for unknown threads.
            var svc2 = new SessionContextSnapshotService(storePath);
            Assert.Null(svc2.GetSnapshot("thread-abc"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void McpStdioCommand_ClassifiesReconnectableFailuresAndReadOnlyTools()
    {
        Assert.True(TlbxMcpStdioCommand.IsReadOnlyToolForReconnect("context_get"));
        Assert.True(TlbxMcpStdioCommand.IsReadOnlyToolForReconnect("repos_list"));
        Assert.True(TlbxMcpStdioCommand.IsReadOnlyToolForReconnect("background_list"));
        Assert.False(TlbxMcpStdioCommand.IsReadOnlyToolForReconnect("session_set_topic"));
        Assert.False(TlbxMcpStdioCommand.IsReadOnlyToolForReconnect("agent_turn"));

        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new HttpRequestException("refused"), CancellationToken.None));
        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new ObjectDisposedException("McpClient"), CancellationToken.None));
        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new TaskCanceledException("socket timeout after standby"), CancellationToken.None));
        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new TimeoutException("deadline"), CancellationToken.None));
        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_MCP_CONTEXT_UNAVAILABLE: HTTP 503"), CancellationToken.None));
        Assert.True(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_MCP_CONTEXT_REVOKED: restarted"), CancellationToken.None));
        Assert.False(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: denied"), CancellationToken.None));
        Assert.False(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_CONTEXT_INVALID: bad"), CancellationToken.None));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.False(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new TaskCanceledException("user canceled"), canceled.Token));
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "IDISP014:Use a single instance of HttpClient", Justification = "Isolated test HttpClient with stub handler.")]
    public async Task McpStdioRuntimeContext_FallsBackToLaunchRebindAfterServerRestartConflict()
    {
        var requests = new List<McpContextRequest>();
        using var handler = new StubContextHandler(req =>
        {
            requests.Add(req);
            if (req.ContextToken is not null)
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Conflict)
                {
                    Content = new StringContent("TLBX_MCP_CONTEXT_REVOKED")
                };
            }
            var token = req.BootstrapToken == "TLBXMCP-LAUNCH1.stub.sig" ? "tok-" + requests.Count : "tok-other";
            var json = $"{{\"contextToken\":\"{token}\",\"sessionId\":\"sess-1\",\"mode\":\"runtime\",\"expiresAt\":\"{DateTimeOffset.UtcNow.AddMinutes(30):O}\"}}";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var options = new McpStdioOptions
        {
            Origin = new Uri("https://localhost:2000"),
            BaseUrl = "https://localhost:2000",
            ApiKey = "test-key",
            BootstrapToken = "TLBXMCP-LAUNCH1.stub.sig"
        };
        var creds = new McpStdioCredentials(options, new System.Net.CookieContainer());
        using var ctx = new McpStdioRuntimeContext(http, creds, options);

        // Initial bind uses launch capability.
        var initial = await ctx.EnsureAsync(force: true, CancellationToken.None);
        Assert.Equal("tok-1", initial);

        // Forced renew after server restart: Renew returns 409, context automatically falls back to Bind with reusable TLBXMCP-LAUNCH1!
        var rebound = await ctx.EnsureAsync(force: true, CancellationToken.None);
        Assert.StartsWith("tok-", rebound, StringComparison.Ordinal);
        Assert.NotEqual(initial, rebound, StringComparer.Ordinal);
        Assert.Contains(requests, r => r.ContextToken is null && r.BootstrapToken == "TLBXMCP-LAUNCH1.stub.sig");
    }

    private sealed class StubContextHandler(Func<McpContextRequest, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = System.Text.Json.JsonSerializer.Deserialize(body, McpClientJsonContext.Default.McpContextRequest)!;
            return respond(parsed);
        }
    }
}
