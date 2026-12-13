using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Git;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.WebSockets;
namespace Ai.Tlbx.Ade.Server.Services.Git;

public sealed class GitWebSocketHandler
{
    private static readonly TimeSpan RemoteRefreshInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RemoteFetchTimeout = TimeSpan.FromSeconds(10);

    private readonly GitWatcherService _gitWatcher;
    private readonly SettingsService _settingsService;
    private readonly AuthService _authService;
    private readonly ShutdownService _shutdownService;
    private readonly SessionGitMetadataService _gitMetadata;
    private readonly ConnectV3Service? _connectV3;
    private readonly ConnectV3PeerSessionService? _peerSessions;

    public GitWebSocketHandler(
        GitWatcherService gitWatcher,
        SettingsService settingsService,
        AuthService authService,
        ShutdownService shutdownService,
        SessionGitMetadataService gitMetadata,
        ConnectV3Service? connectV3 = null,
        ConnectV3PeerSessionService? peerSessions = null)
    {
        _gitWatcher = gitWatcher;
        _settingsService = settingsService;
        _authService = authService;
        _shutdownService = shutdownService;
        _gitMetadata = gitMetadata;
        _connectV3 = connectV3;
        _peerSessions = peerSessions;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var authentication = _authService.AuthenticateRequestWithContext(context.Request);
        if (authentication.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = 401;
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            DangerousEnableCompression = true
        });
        using var authLease = _authService.TrackWebSocketAuthentication(authentication, ws);
        var sendLock = new SemaphoreSlim(1, 1);
        var subscribedSessions = new HashSet<string>(StringComparer.Ordinal);
        var subscribedRemoteSessions = new HashSet<string>(StringComparer.Ordinal);
        var remoteFingerprints = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var shutdownToken = _shutdownService.Token;
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
        var connectionToken = connectionCts.Token;

        async Task SendMessageAsync(GitWsMessage message)
        {
            if (ws.State != WebSocketState.Open) return;

            await sendLock.WaitAsync(shutdownToken);
            try
            {
                if (ws.State != WebSocketState.Open) return;

                var bytes = JsonSerializer.SerializeToUtf8Bytes(message, GitJsonContext.Default.GitWsMessage);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, shutdownToken);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[GitWS] SendMessageAsync failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                sendLock.Release();
            }
        }

        void OnStatusChanged(string repoRoot, GitStatusResponse status)
        {
            List<string>? matchingSessions = null;
            lock (subscribedSessions)
            {
                foreach (var sessionId in subscribedSessions)
                {
                    if (_gitWatcher.SessionHasRepo(sessionId, repoRoot))
                    {
                        matchingSessions ??= [];
                        matchingSessions.Add(sessionId);
                    }
                }
            }

            if (matchingSessions is null || matchingSessions.Count == 0)
            {
                return;
            }

            _ = SendMessageAsync(new GitWsMessage
            {
                Type = "status",
                SessionId = matchingSessions[0],
                SessionIds = matchingSessions.ToArray(),
                Status = status.ToSummary()
            });
        }

        void OnReposChanged(string sessionId)
        {
            lock (subscribedSessions)
            {
                if (!subscribedSessions.Contains(sessionId))
                {
                    return;
                }
            }

            _ = SendMessageAsync(new GitWsMessage
            {
                Type = "repos",
                SessionId = sessionId,
                Repos = SummarizeRepoBindings(_gitWatcher.GetRepoBindings(sessionId))
            });
        }

        _gitWatcher.OnStatusChanged += OnStatusChanged;
        _gitWatcher.OnReposChanged += OnReposChanged;
        var remoteRefreshTask = RunRemoteRefreshLoopAsync(
            subscribedSessions,
            subscribedRemoteSessions,
            remoteFingerprints,
            SendMessageAsync,
            connectionToken);

        try
        {
            var buffer = new byte[4096];
            using var messageBuffer = new MemoryStream();

            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                try
                {
                    var result = await ws.ReceiveAsync(buffer, shutdownToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        messageBuffer.Write(buffer.AsSpan(0, result.Count));

                        if (result.EndOfMessage)
                        {
                            var json = messageBuffer.GetBuffer().AsMemory(0, checked((int)messageBuffer.Length));
                            await HandleClientMessageAsync(
                                json,
                                subscribedSessions,
                                subscribedRemoteSessions,
                                remoteFingerprints,
                                SendMessageAsync,
                                connectionToken);
                            messageBuffer.SetLength(0);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }
        finally
        {
            await connectionCts.CancelAsync().ConfigureAwait(false);
            try { await remoteRefreshTask.ConfigureAwait(false); } catch { }

            _gitWatcher.OnStatusChanged -= OnStatusChanged;
            _gitWatcher.OnReposChanged -= OnReposChanged;

            lock (subscribedSessions)
            {
                foreach (var sid in subscribedSessions)
                {
                    _gitWatcher.Unsubscribe(sid);
                }
                subscribedSessions.Clear();
                subscribedRemoteSessions.Clear();
            }

            sendLock.Dispose();

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    var closeCode = shutdownToken.IsCancellationRequested
                        ? (WebSocketCloseStatus)MuxProtocol.CloseServerShutdown
                        : WebSocketCloseStatus.NormalClosure;
                    var closeMessage = shutdownToken.IsCancellationRequested
                        ? "Server shutting down"
                        : null;
                    await ws.CloseAsync(closeCode, closeMessage, cts.Token);
                }
                catch
                {
                }
            }
        }
    }

    private async Task HandleClientMessageAsync(
        ReadOnlyMemory<byte> json,
        HashSet<string> subscribedSessions,
        HashSet<string> subscribedRemoteSessions,
        ConcurrentDictionary<string, string> remoteFingerprints,
        Func<GitWsMessage, Task> sendMessage,
        CancellationToken connectionToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
            var sessionId = root.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;

            if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(sessionId)) return;

            switch (type)
            {
                case "subscribe":
                    if (ConnectV3PeerSessionService.IsPeerAliasId(sessionId))
                    {
                        lock (subscribedSessions)
                        {
                            subscribedRemoteSessions.Add(sessionId);
                        }
                        _ = PushRemoteSessionReposAsync(
                            sessionId,
                            remoteFingerprints,
                            sendMessage,
                            forceSend: true,
                            connectionToken);
                        break;
                    }

                    bool isNew;
                    lock (subscribedSessions)
                    {
                        isNew = subscribedSessions.Add(sessionId);
                    }

                    var metadata = await _gitMetadata.GetAsync(sessionId, _shutdownService.Token);

                    await sendMessage(new GitWsMessage
                    {
                        Type = "repos",
                        SessionId = sessionId,
                        Repos = metadata.IsSuccess ? SummarizeRepoBindings(metadata.Repos) : []
                    });

                    if (isNew)
                    {
                        _gitWatcher.Subscribe(sessionId);
                    }

                    foreach (var repo in metadata.IsSuccess ? metadata.Repos : [])
                    {
                        _ = _gitWatcher.RefreshStatusAsync(repo.RepoRoot);
                    }
                    break;

                case "unsubscribe":
                    if (ConnectV3PeerSessionService.IsPeerAliasId(sessionId))
                    {
                        lock (subscribedSessions)
                        {
                            subscribedRemoteSessions.Remove(sessionId);
                        }
                        remoteFingerprints.TryRemove(sessionId, out _);
                        break;
                    }

                    bool wasPresent;
                    lock (subscribedSessions)
                    {
                        wasPresent = subscribedSessions.Remove(sessionId);
                    }
                    if (wasPresent)
                    {
                        _gitWatcher.Unsubscribe(sessionId);
                    }
                    break;
            }
        }
        catch (JsonException ex)
        {
            Log.Verbose(() => $"[GitWS] Failed to parse client message: {ex.Message}");
        }
    }

    private async Task RunRemoteRefreshLoopAsync(
        HashSet<string> syncRoot,
        HashSet<string> subscribedRemoteSessions,
        ConcurrentDictionary<string, string> remoteFingerprints,
        Func<GitWsMessage, Task> sendMessage,
        CancellationToken ct)
    {
        if (_connectV3 is null || _peerSessions is null) return;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(RemoteRefreshInterval, ct).ConfigureAwait(false);

                string[] snapshot;
                lock (syncRoot)
                {
                    if (subscribedRemoteSessions.Count == 0) continue;
                    snapshot = [.. subscribedRemoteSessions];
                }

                var tasks = snapshot.Select(sid =>
                    PushRemoteSessionReposAsync(sid, remoteFingerprints, sendMessage, forceSend: false, ct));
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PushRemoteSessionReposAsync(
        string aliasSessionId,
        ConcurrentDictionary<string, string> remoteFingerprints,
        Func<GitWsMessage, Task> sendMessage,
        bool forceSend,
        CancellationToken ct)
    {
        if (_connectV3 is null || _peerSessions is null) return;
        if (!_peerSessions.TryResolveAlias(aliasSessionId, out var route)) return;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RemoteFetchTimeout);

        try
        {
            var path = $"/api/git/repos?sessionId={Uri.EscapeDataString(route.RemoteSessionId)}&details=false";
            var (res, _, _, _) = await _connectV3.SendPeerHttpRawAsync(
                route.PeerNodeId,
                "GET",
                path,
                null,
                null,
                timeoutCts.Token).ConfigureAwait(false);

            if (res.Status < 200 || res.Status >= 300 || res.Body.Length == 0)
            {
                return;
            }

            var list = JsonSerializer.Deserialize(res.Body, GitJsonContext.Default.GitRepoListResponse);
            if (list?.Repos is null) return;

            var summarized = SummarizeRepoBindings(list.Repos);
            var fp = BuildReposFingerprint(summarized);
            var previous = remoteFingerprints.GetValueOrDefault(aliasSessionId);
            if (!forceSend && string.Equals(previous, fp, StringComparison.Ordinal))
            {
                return;
            }
            remoteFingerprints[aliasSessionId] = fp;

            await sendMessage(new GitWsMessage
            {
                Type = "repos",
                SessionId = aliasSessionId,
                Repos = summarized
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Verbose(() => $"[GitWS] Remote repos fetch failed for {aliasSessionId}: {ex.Message}");
        }
    }

    private static string BuildReposFingerprint(GitRepoBinding[] repos)
    {
        if (repos.Length == 0) return string.Empty;
        return string.Join('|', repos.Select(static r => string.Create(
            CultureInfo.InvariantCulture,
            $"{r.RepoRoot}:{r.Label}:{r.Role}:{r.IsPrimary}:{r.Status?.Branch}:{r.Status?.TotalAdditions}:{r.Status?.TotalDeletions}:{r.Status?.Ahead}:{r.Status?.Behind}")));
    }

    private static GitRepoBinding[] SummarizeRepoBindings(GitRepoBinding[] bindings)
    {
        if (bindings.Length == 0) return bindings;
        var summarized = new GitRepoBinding[bindings.Length];
        for (var i = 0; i < bindings.Length; i++)
        {
            var binding = bindings[i];
            summarized[i] = new GitRepoBinding
            {
                RepoRoot = binding.RepoRoot,
                Label = binding.Label,
                Role = binding.Role,
                Source = binding.Source,
                IsPrimary = binding.IsPrimary,
                Status = binding.Status?.ToSummary()
            };
        }
        return summarized;
    }
}
