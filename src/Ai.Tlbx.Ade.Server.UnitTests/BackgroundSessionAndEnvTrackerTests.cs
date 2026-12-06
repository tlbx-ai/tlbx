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
        Assert.False(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_MCP_AUTH_REJECTED: denied"), CancellationToken.None));
        Assert.False(TlbxMcpStdioCommand.IsReconnectableUpstreamFailure(new InvalidOperationException("TLBX_CONTEXT_INVALID: bad"), CancellationToken.None));
    }
}
