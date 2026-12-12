using System.Buffers;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Share;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Server.Services.Sessions;
namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

public sealed class MuxWebSocketHandler
{
    private const int ReplayFrameChunkBytes = 32 * 1024;
    private const int QuickResumeShellBurstBytes = 192 * 1024;
    private const int QuickResumeInteractiveBurstBytes = 64 * 1024;
    private const int QuickResumeFallbackMaxBytes = 512 * 1024;
    private const int ReplayRowsMinimum = 10;
    private const int ReplayRowsMaximum = 500;
    private const int ReplayRowsOverscan = 12;
    private const int ReplayBytesPerCell = 24;
    private const int ReplayBytesPadding = 32 * 1024;
    private const int ReplayBytesMinimum = 32 * 1024;
    private const int ReplayBytesMaximum = 256 * 1024;
    private readonly TtyHostSessionManager _sessionManager;
    private readonly TtyHostMuxConnectionManager _muxManager;
    private readonly SettingsService _settingsService;
    private readonly AuthService _authService;
    private readonly ShareGrantService _shareGrantService;
    private readonly ShutdownService _shutdownService;
    private readonly TerminalSizeControlService _sizeControl;
    private readonly Services.Connect.ConnectV3Service? _connectV3;
    private readonly Services.Connect.ConnectV3PeerSessionService? _peerSessions;

    public MuxWebSocketHandler(
        TtyHostSessionManager sessionManager,
        TtyHostMuxConnectionManager muxManager,
        SettingsService settingsService,
        AuthService authService,
        ShareGrantService shareGrantService,
        ShutdownService shutdownService,
        TerminalSizeControlService sizeControl,
        Services.Connect.ConnectV3Service? connectV3 = null,
        Services.Connect.ConnectV3PeerSessionService? peerSessions = null)
    {
        _sessionManager = sessionManager;
        _muxManager = muxManager;
        _settingsService = settingsService;
        _authService = authService;
        _shareGrantService = shareGrantService;
        _shutdownService = shutdownService;
        _sizeControl = sizeControl;
        _connectV3 = connectV3;
        _peerSessions = peerSessions;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        var shareAccess = RequestAccessContext.GetShareAccess(context);
        var isShareConnection = string.Equals(path, "/ws/share/mux", StringComparison.Ordinal);
        var authentication = new RequestAuthentication(RequestAuthMethod.None);

        if (isShareConnection)
        {
            if (shareAccess is null || shareAccess.IsExpired(DateTime.UtcNow))
            {
                context.Response.StatusCode = 401;
                return;
            }
        }
        else
        {
            authentication = _authService.AuthenticateRequestWithContext(context.Request);
            if (authentication.Method == RequestAuthMethod.None)
            {
                context.Response.StatusCode = 401;
                return;
            }
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            DangerousEnableCompression = true
        });
        using var authLease = isShareConnection
            ? null
            : _authService.TrackWebSocketAuthentication(authentication, ws);
        var clientId = Guid.NewGuid().ToString("N");
        Timer? expiryTimer = null;
        Action<string>? revokeHandler = null;

        var client = _muxManager.AddClient(clientId, ws, shareAccess?.SessionId);
        var initialPrioritySessionId = ResolveInitialPrioritySessionId(context, shareAccess);
        var initialVisibleSessionIds = ResolveInitialVisibleSessionIds(context, shareAccess);
        var initialBackgroundSessionIds = ResolveInitialBackgroundSessionIds(context, shareAccess);
        var initialReplayRows = ResolveInitialReplayRows(context);
        var initialResumeCursors = ResolveInitialResumeCursors(context, shareAccess);
        Task? deferredReplayTask = null;
        using var deferredReplayCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownService.Token);

        try
        {
            if (shareAccess is not null)
            {
                revokeHandler = grantId =>
                {
                    if (string.Equals(grantId, shareAccess.GrantId, StringComparison.Ordinal))
                    {
                        try
                        {
                            ws.Abort();
                        }
                        catch
                        {
                        }
                    }
                };
                _shareGrantService.OnGrantRevoked += revokeHandler;

                var delay = shareAccess.ExpiresAtUtc - DateTime.UtcNow;
                if (delay <= TimeSpan.Zero)
                {
                    ws.Abort();
                    return;
                }

                expiryTimer = new Timer(_ =>
                {
                    try
                    {
                        ws.Abort();
                    }
                    catch
                    {
                    }
                }, null, delay, Timeout.InfiniteTimeSpan);
            }

            if (initialPrioritySessionId is not null)
            {
                client.SetActiveSession(initialPrioritySessionId);
            }
            client.SetVisibleSessions(initialVisibleSessionIds);
            client.SetBackgroundSessions(initialBackgroundSessionIds);

            client.SuspendFlush();
            await SendInitFrameAsync(client, clientId);
            var quickResumeEnabled = client.ShouldUseQuickResume();
            if (initialPrioritySessionId is null)
            {
                await SendInitialBuffersAsync(
                    client,
                    shareAccess?.SessionId,
                    prioritySessionId: initialPrioritySessionId,
                    replayMode: InitialReplayMode.All,
                    quickResumeEnabled,
                    initialReplayRows,
                    initialResumeCursors,
                    deferredReplayCts.Token);
            }
            else
            {
                await SendInitialBuffersAsync(
                    client,
                    shareAccess?.SessionId,
                    initialPrioritySessionId,
                    InitialReplayMode.PriorityOnly,
                    quickResumeEnabled,
                    initialReplayRows,
                    initialResumeCursors,
                    deferredReplayCts.Token);
            }
            await client.TrySendAsync(MuxProtocol.CreateSyncCompleteFrame());
            client.ResumeFlush();
            if (initialPrioritySessionId is not null)
            {
                deferredReplayTask = SendInitialBuffersAsync(
                    client,
                    shareAccess?.SessionId,
                    initialPrioritySessionId,
                    InitialReplayMode.NonPriorityOnly,
                    quickResumeEnabled,
                    initialReplayRows,
                    initialResumeCursors,
                    deferredReplayCts.Token);
            }
            await ProcessMessagesAsync(ws, clientId, client, shareAccess,
                BrowserIdentity.BuildFromRequest(context.Request), BrowserIdentity.GetDeviceLabel(context.Request));
        }
        finally
        {
            deferredReplayCts.Cancel();
            if (deferredReplayTask is not null)
            {
                try
                {
                    await deferredReplayTask;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Log.Warn(() => $"[MuxHandler] Deferred replay ended with error: {ex.Message}");
                }
            }
            if (revokeHandler is not null)
            {
                _shareGrantService.OnGrantRevoked -= revokeHandler;
            }
            expiryTimer?.Dispose();
            await _muxManager.RemoveClientAsync(clientId);
            await CloseWebSocketAsync(ws);
        }
    }

    private async Task SendInitFrameAsync(MuxClient client, string clientId)
    {
        // Init frame format: [0xFF][clientId:8][protocolVersion:2][fullClientId:32]
        var initFrame = new byte[MuxProtocol.HeaderSize + 2 + 32];
        initFrame[0] = 0xFF;
        Encoding.ASCII.GetBytes(clientId.AsSpan(0, 8), initFrame.AsSpan(1, 8));
        BitConverter.TryWriteBytes(initFrame.AsSpan(MuxProtocol.HeaderSize, 2), MuxProtocol.ProtocolVersion);
        Encoding.UTF8.GetBytes(clientId, initFrame.AsSpan(MuxProtocol.HeaderSize + 2));
        await client.TrySendAsync(initFrame);
    }

    private enum InitialReplayMode
    {
        All,
        PriorityOnly,
        NonPriorityOnly
    }

    private static string? ResolveInitialPrioritySessionId(HttpContext context, ShareAccessContext? shareAccess)
    {
        if (shareAccess is not null)
        {
            return shareAccess.SessionId;
        }

        var sessionId = context.Request.Query["activeSessionId"].ToString();
        return string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
    }

    private static HashSet<string> ResolveInitialVisibleSessionIds(HttpContext context, ShareAccessContext? shareAccess)
    {
        return ResolveInitialSessionIds(context, shareAccess, "visibleSessionIds");
    }

    private static HashSet<string> ResolveInitialBackgroundSessionIds(HttpContext context, ShareAccessContext? shareAccess)
    {
        return shareAccess is null
            ? ResolveInitialSessionIds(context, null, "backgroundSessionIds")
            : new HashSet<string>(StringComparer.Ordinal);
    }

    private static HashSet<string> ResolveInitialSessionIds(
        HttpContext context,
        ShareAccessContext? shareAccess,
        string queryName)
    {
        var sessionIds = new HashSet<string>(StringComparer.Ordinal);
        if (shareAccess is not null)
        {
            sessionIds.Add(shareAccess.SessionId);
            return sessionIds;
        }

        var raw = context.Request.Query[queryName].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return sessionIds;
        }

        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                sessionIds.Add(token);
            }
        }

        return sessionIds;
    }

    private static int? ResolveInitialReplayRows(HttpContext context)
    {
        var raw = context.Request.Query["replayRows"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows > 0
            ? rows
            : null;
    }

    private static Dictionary<string, ulong> ResolveInitialResumeCursors(
        HttpContext context,
        ShareAccessContext? shareAccess)
    {
        var cursors = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var raw = context.Request.Query["resumeCursors"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return cursors;
        }

        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = token.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0 || separator >= token.Length - 1)
            {
                continue;
            }

            var sessionId = token[..separator];
            if (shareAccess is not null &&
                !string.Equals(sessionId, shareAccess.SessionId, StringComparison.Ordinal))
            {
                continue;
            }

            var value = token[(separator + 1)..];
            if (ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cursor))
            {
                cursors[sessionId] = cursor;
            }
        }

        return cursors;
    }

    private IEnumerable<SessionInfo> GetInitialReplaySessions(
        string? allowedSessionId,
        string? prioritySessionId,
        InitialReplayMode replayMode)
    {
        var sessions = _sessionManager.GetAllSessions();
        var deferredSessions = new List<SessionInfo>();
        SessionInfo? prioritySession = null;

        foreach (var sessionInfo in sessions)
        {
            if (allowedSessionId is not null &&
                !string.Equals(sessionInfo.Id, allowedSessionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (prioritySessionId is not null &&
                string.Equals(sessionInfo.Id, prioritySessionId, StringComparison.Ordinal))
            {
                prioritySession = sessionInfo;
                continue;
            }

            if (replayMode != InitialReplayMode.PriorityOnly)
            {
                deferredSessions.Add(sessionInfo);
            }
        }

        if (prioritySession is not null && replayMode != InitialReplayMode.NonPriorityOnly)
        {
            yield return prioritySession;
        }

        foreach (var sessionInfo in deferredSessions)
        {
            yield return sessionInfo;
        }
    }

    private async Task SendInitialBuffersAsync(
        MuxClient client,
        string? allowedSessionId,
        string? prioritySessionId,
        InitialReplayMode replayMode,
        bool quickResumeEnabled,
        int? replayRows,
        IReadOnlyDictionary<string, ulong> resumeCursors,
        CancellationToken ct)
    {
        foreach (var sessionInfo in GetInitialReplaySessions(allowedSessionId, prioritySessionId, replayMode))
        {
            if (!client.ShouldDeliverSession(sessionInfo.Id))
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            try
            {
                var sinceSequence = resumeCursors.TryGetValue(sessionInfo.Id, out var cursor)
                    ? cursor
                    : (ulong?)null;
                if (!await RecoverSessionAsync(
                        client,
                        sessionInfo,
                        ResolveReplayMaxBytes(sessionInfo, replayRows, quickResumeEnabled, sinceSequence),
                        TerminalReplayReason.ReconnectTailReplay,
                        sinceSequence,
                        forceTerminalReset: false,
                        ct: ct))
                {
                    Log.Verbose(() => $"[MuxHandler] Initial recovery for {sessionInfo.Id} was coalesced or unavailable");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Error(() => $"[MuxHandler] Failed to get buffer for {sessionInfo.Id}: {ex.Message}");
            }
        }
    }

    private static bool RequiresReconcile(ulong? sinceSequence, TtyHostBufferSnapshot snapshot)
    {
        return sinceSequence is ulong cursor && snapshot.SequenceStart != cursor;
    }

    private async Task<bool> SendSnapshotAsync(
        MuxClient client,
        string sessionId,
        int cols,
        int rows,
        TtyHostBufferSnapshot snapshot,
        CancellationToken ct)
    {
        for (var offset = 0; offset < snapshot.Data.Length; offset += ReplayFrameChunkBytes)
        {
            ct.ThrowIfCancellationRequested();

            var length = Math.Min(ReplayFrameChunkBytes, snapshot.Data.Length - offset);
            var chunk = snapshot.Data.AsSpan(offset, length);
            var sequenceEndExclusive = snapshot.SequenceStart + (ulong)offset + (ulong)length;

            var useCompression = length > MuxProtocol.CompressionThreshold;
            var maxFrameSize = useCompression
                ? MuxProtocol.GetMaxCompressedOutputFrameSize(length)
                : MuxProtocol.OutputHeaderSize + length;

            var frameBuffer = ArrayPool<byte>.Shared.Rent(maxFrameSize);
            try
            {
                var frameLength = useCompression
                    ? MuxProtocol.WriteCompressedOutputFrameInto(sessionId, sequenceEndExclusive, cols, rows, chunk, frameBuffer)
                    : MuxProtocol.WriteOutputFrameInto(sessionId, sequenceEndExclusive, cols, rows, chunk, frameBuffer);

                if (!await client.TrySendAsync(frameBuffer, frameLength, MuxWritePriority.Recovery))
                {
                    return false;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frameBuffer);
            }

            if (offset + length < snapshot.Data.Length)
            {
                await Task.Yield();
            }
        }

        return true;
    }

    private Task<bool> RecoverSessionAsync(
        MuxClient client,
        SessionInfo session,
        int? maxBytes,
        TerminalReplayReason reason,
        ulong? sinceSequence,
        bool forceTerminalReset,
        CancellationToken ct)
    {
        return client.ExecuteRecoveryAsync(
            session.Id,
            async (generation, recoveryCt) =>
            {
                var snapshot = await _sessionManager.GetBufferAsync(
                    session.Id,
                    maxBytes,
                    reason,
                    sinceSequence,
                    recoveryCt).ConfigureAwait(false);
                if (snapshot is null)
                {
                    return new MuxClient.RecoveryResult(false, 0, 0, false);
                }

                if (RequiresScreenRedraw(sinceSequence, snapshot)
                    || (sinceSequence is null && maxBytes is > 0 && snapshot.SequenceStart > 0
                        && !IsLikelyLineBasedShell(session)))
                {
                    Log.Verbose(() => $"[MuxHandler] Refreshing truncated screen replay for {session.Id}");
                    var redrawRequested = false;
                    try
                    {
                        redrawRequested = await _sessionManager.RedrawSessionAsync(
                            session.Id, recoveryCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (recoveryCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Warn(() => $"[MuxHandler] Screen redraw failed for {session.Id}: {ex.Message}");
                    }

                    var boundedRedrawReady = maxBytes is > 0 && redrawRequested
                        && await HasCompleteRedrawAsync(session.Id, snapshot, reason, recoveryCt).ConfigureAwait(false);

                    // Keep the pre-pulse snapshot so the complete repaint follows through
                    // MuxClient's ordered live lane. Recapturing a capped tail could cut
                    // the start of a large image or repaint. A resize acknowledgement alone
                    // is insufficient: require a fresh complete synchronized full redraw.
                    // Bound QuickResume fallbacks to 512 KiB instead of replaying the full
                    // 8 MiB ring on every reconnect; explicit full replays still pass null.
                    if (!boundedRedrawReady)
                    {
                        var fallbackMaxBytes = maxBytes is > 0 && reason != TerminalReplayReason.BufferRefreshTailReplay
                            ? Math.Max(maxBytes.Value, QuickResumeFallbackMaxBytes)
                            : (int?)null;
                        var fullSnapshot = await _sessionManager.GetBufferAsync(
                            session.Id,
                            maxBytes: fallbackMaxBytes,
                            reason: reason,
                            sinceSequence: null,
                            ct: recoveryCt).ConfigureAwait(false);
                        if (fullSnapshot is not null)
                        {
                            snapshot = fullSnapshot;
                        }
                    }
                }

                var sourceSequenceEndExclusive = snapshot.SequenceStart + (ulong)snapshot.Data.Length;
                var resetTerminal = forceTerminalReset
                    || sinceSequence is null
                    || RequiresReconcile(sinceSequence, snapshot);
                var beginFrame = MuxProtocol.CreateRecoveryBeginFrame(
                    session.Id,
                    generation,
                    resetTerminal,
                    reason,
                    snapshot.SequenceStart,
                    sourceSequenceEndExclusive,
                    snapshot.TerminalState.AlternateScreenMode,
                    snapshot.TerminalState.InputModes);
                if (!await client.TrySendAsync(beginFrame, MuxWritePriority.Control).ConfigureAwait(false))
                {
                    return new MuxClient.RecoveryResult(false, 0, 0, resetTerminal);
                }

                if (snapshot.Data.Length > 0
                    && !await SendSnapshotAsync(
                        client,
                        session.Id,
                        session.Cols,
                        session.Rows,
                        snapshot,
                        recoveryCt).ConfigureAwait(false))
                {
                    return new MuxClient.RecoveryResult(false, 0, 0, resetTerminal);
                }

                var endFrame = MuxProtocol.CreateRecoveryEndFrame(
                    session.Id,
                    generation,
                    sourceSequenceEndExclusive,
                    snapshot.Data.Length);
                if (!await client.TrySendAsync(endFrame, MuxWritePriority.Control).ConfigureAwait(false))
                {
                    return new MuxClient.RecoveryResult(false, 0, 0, resetTerminal);
                }

                return new MuxClient.RecoveryResult(
                    true,
                    sourceSequenceEndExclusive,
                    snapshot.Data.Length,
                    resetTerminal);
            },
            ct);
    }

    private async Task<bool> HasCompleteRedrawAsync(
        string sessionId,
        TtyHostBufferSnapshot beforeRedraw,
        TerminalReplayReason reason,
        CancellationToken ct)
    {
        const int probeMaxBytes = 512 * 1024;
        var afterSequence = beforeRedraw.SequenceStart + (ulong)beforeRedraw.Data.Length;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            var probe = await _sessionManager.GetBufferAsync(
                sessionId, maxBytes: probeMaxBytes, reason: reason, ct: ct).ConfigureAwait(false);
            if (probe is null || probe.SequenceStart > afterSequence)
            {
                return false;
            }

            if (TerminalRedrawDetector.ContainsCompleteRedraw(probe.Data, probe.SequenceStart, afterSequence))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool RequiresScreenRedraw(
        ulong? sinceSequence,
        TtyHostBufferSnapshot snapshot)
    {
        // Synchronized inline TUIs (including Codex's animated composer) use the
        // normal screen. Their retained frames can contain only cell differences,
        // just like alternate-screen TUIs. Parser-safe bytes are not a full screen.
        if (!snapshot.TerminalState.AlternateScreenActive
            && snapshot.Data.AsSpan().IndexOf("\x1b[?2026h"u8) < 0)
        {
            return false;
        }

        // A full replay beginning after sequence zero has already lost the TUI's
        // initial frame. A cursor replay whose requested start differs from the
        // returned start was capped or aged out and has the same semantic hole.
        return sinceSequence is null
            ? snapshot.SequenceStart > 0
            : RequiresReconcile(sinceSequence, snapshot);
    }

    private async Task ProcessMessagesAsync(
        WebSocket ws,
        string clientId,
        MuxClient client,
        ShareAccessContext? shareAccess, string browserId, string? browserLabel)
    {
        var receiveBuffer = new byte[MuxProtocol.MaxFrameSize];
        var shutdownToken = _shutdownService.Token;
        await using var inbound = new MuxInboundDispatcher(ex =>
        {
            Log.Warn(() => $"[MuxHandler] Input lane failed: {ex.Message}");
            ws.Abort();
        }, shutdownToken);
        await using var remoteBridge = _connectV3 is not null && _peerSessions is not null
            ? new RemoteMuxBridge(_connectV3, _peerSessions, client, shutdownToken)
            : null;

        try
        {
            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                MuxReceiveMessage result;
                try
                {
                    result = await ReceiveMuxMessageAsync(ws, receiveBuffer, shutdownToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (WebSocketException)
                {
                    break;
                }

                if (result.TooLarge)
                {
                    try
                    {
                        await ws.CloseOutputAsync(
                            WebSocketCloseStatus.MessageTooBig,
                            $"Mux frame exceeds {MuxProtocol.MaxFrameSize} bytes",
                            shutdownToken);
                    }
                    catch (WebSocketException)
                    {
                    }
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary && result.Count >= MuxProtocol.HeaderSize)
                {
                    var data = new ReadOnlyMemory<byte>(receiveBuffer, 0, result.Count);
                    if (!MuxProtocol.TryParseFrame(data.Span, out var type, out var sessionId, out _) ||
                        (shareAccess is not null && !string.Equals(sessionId, shareAccess.SessionId, StringComparison.Ordinal)))
                        continue;

                    if (remoteBridge is not null && _peerSessions!.TryResolveAlias(sessionId, out var remoteRoute))
                    {
                        if (MuxProtocol.IsInput(type))
                        {
                            if (shareAccess is not null && !ShareGrantService.CanWrite(shareAccess)) continue;
                            client.SetActiveSession(sessionId);
                            if (type == MuxProtocol.TypeUserInput && shareAccess is null && data.Length > MuxProtocol.HeaderSize)
                            {
                                await _sizeControl.RecordInputAsync(sessionId, browserId, browserLabel, shutdownToken);
                            }
                        }
                        var ownedRemote = data.ToArray();
                        await inbound.EnqueueAsync($"remote:{remoteRoute.PeerNodeId}:{sessionId}",
                            ct => remoteBridge.ForwardFrameAsync(remoteRoute, ownedRemote, ct), ownedRemote.Length);
                        continue;
                    }

                    if (MuxProtocol.IsInput(type) || type is MuxProtocol.TypeInputTraceMarker or MuxProtocol.TypePing)
                    {
                        // The receive buffer is reused immediately. Each admitted
                        // lane owns its bytes until the IPC operation has completed.
                        if (MuxProtocol.IsInput(type))
                        {
                            if (shareAccess is not null && !ShareGrantService.CanWrite(shareAccess)) continue;
                            client.SetActiveSession(sessionId);
                        }
                        var owned = data.ToArray();
                        await inbound.EnqueueAsync($"input:{sessionId}",
                            ct => ProcessFrameAsync(owned, client, shareAccess, browserId, browserLabel, inbound, ct), owned.Length);
                    }
                    else
                    {
                        await ProcessFrameAsync(data, client, shareAccess, browserId, browserLabel, inbound, shutdownToken);
                    }
                }

            }
        }
        finally
        {
            try { await inbound.CompleteAsync(shutdownToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { }
            catch (TimeoutException)
            {
                Log.Warn(() => $"[MuxHandler] {clientId}: input/recovery work did not drain within the close deadline");
            }
        }
    }

    internal static async ValueTask<MuxReceiveMessage> ReceiveMuxMessageAsync(
        WebSocket ws,
        byte[] receiveBuffer,
        CancellationToken ct)
    {
        var totalBytes = 0;
        WebSocketMessageType? messageType = null;

        while (true)
        {
            if (totalBytes == receiveBuffer.Length)
            {
                return new MuxReceiveMessage(
                    messageType ?? WebSocketMessageType.Binary,
                    totalBytes,
                    TooLarge: true);
            }

            var result = await ws.ReceiveAsync(
                new ArraySegment<byte>(receiveBuffer, totalBytes, receiveBuffer.Length - totalBytes),
                ct);
            messageType ??= result.MessageType;
            if (result.MessageType != messageType)
            {
                throw new WebSocketException(WebSocketError.HeaderError);
            }

            totalBytes += result.Count;
            if (result.EndOfMessage || result.MessageType == WebSocketMessageType.Close)
            {
                return new MuxReceiveMessage(result.MessageType, totalBytes, TooLarge: false);
            }
        }
    }

    internal readonly record struct MuxReceiveMessage(
        WebSocketMessageType MessageType,
        int Count,
        bool TooLarge);

    private async Task ProcessFrameAsync(
        ReadOnlyMemory<byte> data,
        MuxClient client,
        ShareAccessContext? shareAccess,
        string browserId, string? browserLabel,
        MuxInboundDispatcher inbound,
        CancellationToken ct)
    {
        if (!MuxProtocol.TryParseFrame(data.Span, out var type, out var sessionId, out var payload))
        {
            return;
        }

        if (shareAccess is not null &&
            !string.Equals(sessionId, shareAccess.SessionId, StringComparison.Ordinal))
        {
            return;
        }

        switch (type)
        {
            case MuxProtocol.TypeUserInput:
            case MuxProtocol.TypeBufferedUserInput:
            case MuxProtocol.TypeTerminalInput:
                if (shareAccess is not null && !ShareGrantService.CanWrite(shareAccess))
                {
                    return;
                }
                var payloadMemory = data.Slice(MuxProtocol.HeaderSize);
                if (payloadMemory.Length < 20)
                {
                    Log.Verbose(() => $"[WS-INPUT] {sessionId}: {BitConverter.ToString(payloadMemory.ToArray())}");
                }
                if (type == MuxProtocol.TypeUserInput && shareAccess is null && !payloadMemory.IsEmpty
                    && _sessionManager.GetSession(sessionId) is not null)
                {
                    await _sizeControl.RecordInputAsync(sessionId, browserId, browserLabel, ct);
                }
                await _muxManager.HandleInputAsync(client.Id, sessionId, payloadMemory,
                    userInput: MuxProtocol.IsUserInput(type), ct);
                break;

            case MuxProtocol.TypeResize:
                // Browser terminal dimensions are authorized and acknowledged through the
                // state channel. Mux clients intentionally cannot bypass size ownership.
                break;

            case MuxProtocol.TypeBufferRequest:
                var bufferRequest = MuxProtocol.ParseBufferRequestOptions(payload);
                await inbound.EnqueueAsync($"recovery:{sessionId}", recoveryCt => SendBufferForSessionAsync(
                    client, sessionId, bufferRequest.QuickResume, bufferRequest.ReplayRows,
                    bufferRequest.SinceSequence, recoveryCt), mergePriority: bufferRequest.QuickResume ? 0 : 1);
                break;

            case MuxProtocol.TypeActiveSessionHint:
                client.SetActiveSession(sessionId);
                await inbound.EnqueueAsync($"recovery:{sessionId}", recoveryCt => RecoverPausedSessionAsync(client, sessionId, recoveryCt), mergePriority: -1);
                break;

            case MuxProtocol.TypeVisibleSessionsHint:
                client.SetVisibleSessions(MuxProtocol.ParseVisibleSessionsHintPayload(payload));
                foreach (var pausedSession in client.GetVisiblePausedSessions().ToArray())
                {
                    var pausedId = pausedSession.Key;
                    await inbound.EnqueueAsync($"recovery:{pausedId}", recoveryCt => RecoverPausedSessionAsync(client, pausedId, recoveryCt), mergePriority: -1);
                }
                break;

            case MuxProtocol.TypeBackgroundSessionsHint:
                client.SetBackgroundSessions(MuxProtocol.ParseBackgroundSessionsHintPayload(payload));
                foreach (var pausedSession in client.GetBackgroundPausedSessions().ToArray())
                {
                    var pausedId = pausedSession.Key;
                    await inbound.EnqueueAsync($"recovery:{pausedId}", recoveryCt => RecoverPausedSessionAsync(client, pausedId, recoveryCt), mergePriority: -1);
                }
                break;

            case MuxProtocol.TypeInputTraceMarker:
                if (MuxProtocol.TryParseInputTraceMarker(payload, out var traceId))
                {
                    _muxManager.BeginInputTrace(client.Id, sessionId, traceId);
                }
                break;

            case MuxProtocol.TypePing:
                await HandlePingAsync(sessionId, data.Slice(MuxProtocol.HeaderSize), client);
                break;

            default:
                Log.Warn(() => $"[Mux] Unknown frame type 0x{type:X2} from {client.Id}");
                break;
        }
    }

    private async Task HandlePingAsync(string sessionId, ReadOnlyMemory<byte> payload, MuxClient client)
    {
        if (payload.Length < 1) return;

        var span = payload.Span;
        var mode = span[0];
        var pingData = payload.Length > 1 ? payload.Slice(1).ToArray() : Array.Empty<byte>();

        if (mode == 0)
        {
            // Server echo: respond with pong + diagnostics (flush delay + server input→output RTT)
            var flushDelay = (ushort)Math.Clamp(client.GetFlushDelay(sessionId), 0, 65535);
            var serverRtt = (ushort)Math.Clamp(_muxManager.GetServerRtt(sessionId), 0, 65535);
            var pong = new byte[MuxProtocol.HeaderSize + 1 + pingData.Length + 4];
            pong[0] = MuxProtocol.TypePong;
            MuxProtocol.WriteSessionId(pong.AsSpan(1, 8), sessionId);
            pong[MuxProtocol.HeaderSize] = 0; // mode = server
            if (pingData.Length > 0)
            {
                pingData.CopyTo(pong.AsSpan(MuxProtocol.HeaderSize + 1));
            }
            // Append diagnostics as uint16 LE: [flushDelay:2][serverRtt:2]
            var diagOffset = MuxProtocol.HeaderSize + 1 + pingData.Length;
            pong[diagOffset] = (byte)(flushDelay & 0xFF);
            pong[diagOffset + 1] = (byte)((flushDelay >> 8) & 0xFF);
            pong[diagOffset + 2] = (byte)(serverRtt & 0xFF);
            pong[diagOffset + 3] = (byte)((serverRtt >> 8) & 0xFF);
            await client.TrySendAsync(pong);
        }
        else if (mode == 1)
        {
            // MTHost echo: forward to mthost via IPC
            await _muxManager.HandlePingAsync(sessionId, pingData, client);
        }
    }

    private async Task SendBufferForSessionAsync(
        MuxClient client,
        string sessionId,
        bool quickResumeRequested,
        int? replayRows,
        ulong? sinceSequence,
        CancellationToken ct)
    {
        try
        {
            var session = _sessionManager.GetSession(sessionId);
            if (session is null)
            {
                Log.Warn(() => $"[MuxHandler] BufferRequest for unknown session: {sessionId}");
                return;
            }

            var cursorDeltaRequested = sinceSequence.HasValue;
            var quickResume = quickResumeRequested && (client.ShouldUseQuickResume() || cursorDeltaRequested);
            await RecoverSessionAsync(
                client,
                session,
                ResolveReplayMaxBytes(session, replayRows, quickResume, sinceSequence),
                quickResume ? TerminalReplayReason.QuickResumeTailReplay : TerminalReplayReason.BufferRefreshTailReplay,
                sinceSequence,
                forceTerminalReset: !quickResume,
                ct: ct);
        }
        catch (Exception ex)
        {
            Log.Error(() => $"[MuxHandler] BufferRequest failed for {sessionId}: {ex.Message}");
        }
    }

    private async Task RecoverPausedSessionAsync(MuxClient client, string sessionId, CancellationToken ct)
    {
        if (!client.TryGetPausedSession(sessionId, out var paused))
        {
            return;
        }

        await SendBufferForSessionAsync(
            client,
            sessionId,
            quickResumeRequested: true,
            replayRows: null,
            sinceSequence: paused.ResumeSequence,
            ct: ct);
    }

    private int? ResolveReplayMaxBytes(SessionInfo session, int? replayRows, bool quickResume, ulong? sinceSequence)
    {
        var configuredScrollbackBytes = Math.Clamp(
            _settingsService.Load().ScrollbackBytes,
            MidTermSettings.MinScrollbackBytes,
            MidTermSettings.MaxScrollbackBytes);

        return ResolveReplayMaxBytes(session, replayRows, quickResume, configuredScrollbackBytes, sinceSequence);
    }

    internal static int? ResolveReplayMaxBytes(
        SessionInfo session,
        int? replayRows,
        bool quickResume,
        int configuredScrollbackBytes,
        ulong? sinceSequence = null)
    {
        // A resume cursor refers to a screen the browser already has. Return all
        // retained changes (still bounded by the host ring), rather than creating
        // artificial data loss by capping an otherwise contiguous delta to a viewport.
        if (sinceSequence.HasValue)
        {
            return null;
        }

        configuredScrollbackBytes = Math.Clamp(
            configuredScrollbackBytes,
            MidTermSettings.MinScrollbackBytes,
            MidTermSettings.MaxScrollbackBytes);

        if (quickResume && replayRows is > 0)
        {
            return Math.Min(configuredScrollbackBytes, ResolveViewportReplayBytes(session, replayRows.Value));
        }

        return quickResume ? ResolveQuickResumeBurstBytes(session, configuredScrollbackBytes) : null;
    }

    private static int ResolveQuickResumeBurstBytes(SessionInfo session, int configuredScrollbackBytes)
    {
        var burstBytes = IsLikelyLineBasedShell(session)
            ? QuickResumeShellBurstBytes
            : QuickResumeInteractiveBurstBytes;

        return Math.Min(configuredScrollbackBytes, burstBytes);
    }

    internal static int ResolveViewportReplayBytes(SessionInfo session, int replayRows)
    {
        var cols = Math.Clamp(session.Cols > 0 ? session.Cols : 80, 40, 300);
        var rows = Math.Clamp(replayRows, ReplayRowsMinimum, ReplayRowsMaximum) + ReplayRowsOverscan;
        var estimatedBytes = ((long)cols * rows * ReplayBytesPerCell) + ReplayBytesPadding;
        return (int)Math.Clamp(estimatedBytes, ReplayBytesMinimum, ReplayBytesMaximum);
    }

    private static bool IsLikelyLineBasedShell(SessionInfo session)
    {
        var shellIdentity = NormalizeExecutableIdentity(session.ShellType);
        var foregroundIdentity = NormalizeExecutableIdentity(session.ForegroundName);

        if (string.IsNullOrEmpty(foregroundIdentity))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(shellIdentity) &&
            string.Equals(shellIdentity, foregroundIdentity, StringComparison.Ordinal))
        {
            return true;
        }

        return foregroundIdentity is "pwsh" or "powershell" or "cmd" or "bash" or "zsh" or "sh" or "fish" or "nu";
    }

    private static string NormalizeExecutableIdentity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var candidate = value.Trim().Replace('\\', '/');
        var basename = candidate.Split('/').LastOrDefault() ?? candidate;
        var token = basename.Split(' ', '\t').FirstOrDefault() ?? basename;
        return token.EndsWith(".exe", true, CultureInfo.InvariantCulture)
            ? token[..^4].ToLowerInvariant()
            : token.ToLowerInvariant();
    }

    private async Task CloseWebSocketAsync(WebSocket ws)
    {
        if (ws.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var closeCode = _shutdownService.Token.IsCancellationRequested
                    ? (WebSocketCloseStatus)MuxProtocol.CloseServerShutdown
                    : WebSocketCloseStatus.NormalClosure;
                var closeMessage = _shutdownService.Token.IsCancellationRequested
                    ? "Server shutting down"
                    : null;
                await ws.CloseAsync(closeCode, closeMessage, cts.Token);
            }
            catch
            {
            }
        }
    }

    private sealed class RemoteMuxBridge : IAsyncDisposable
    {
        private readonly Services.Connect.ConnectV3Service _connectV3;
        private readonly Services.Connect.ConnectV3PeerSessionService _peerSessions;
        private readonly MuxClient _client;
        private readonly CancellationToken _ct;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<string, Services.Connect.ConnectOutgoingWebSocket> _sockets = new(StringComparer.Ordinal);
        private readonly List<Task> _readers = [];

        public RemoteMuxBridge(
            Services.Connect.ConnectV3Service connectV3,
            Services.Connect.ConnectV3PeerSessionService peerSessions,
            MuxClient client,
            CancellationToken ct)
        {
            _connectV3 = connectV3;
            _peerSessions = peerSessions;
            _client = client;
            _ct = ct;
        }

        public async Task ForwardFrameAsync(Services.Connect.PeerSessionRoute route, byte[] frame, CancellationToken ct)
        {
            if (frame.Length < MuxProtocol.HeaderSize) return;
            try
            {
                var remoteWs = await GetOrOpenAsync(route.PeerNodeId, ct).ConfigureAwait(false);
                var remoteIdBytes = Encoding.ASCII.GetBytes(route.RemoteSessionId);
                if (remoteIdBytes.Length >= 8)
                {
                    Array.Copy(remoteIdBytes, 0, frame, 1, 8);
                }
                await remoteWs.SendAsync(frame, isBinary: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Verbose(() => $"[MuxHandler] Remote forward to '{route.PeerName}' failed: {ex.Message}");
            }
        }

        private async Task<Services.Connect.ConnectOutgoingWebSocket> GetOrOpenAsync(string peerNodeId, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_sockets.TryGetValue(peerNodeId, out var existing) && !existing.IsClosed)
                {
                    return existing;
                }

                var opened = await _connectV3.OpenPeerWebSocketAsync(peerNodeId, "/ws/mux", null, ct).ConfigureAwait(false);
                _sockets[peerNodeId] = opened;

                var reader = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var msg in opened.Incoming.ReadAllAsync(_ct).ConfigureAwait(false))
                        {
                            if (!msg.IsBinary || msg.Payload.Length < MuxProtocol.HeaderSize) continue;
                            var frameType = msg.Payload[0];
                            if (frameType is 0xFF or MuxProtocol.TypeSyncComplete or MuxProtocol.TypeResync) continue;

                            if (!MuxProtocol.TryParseFrame(msg.Payload, out _, out var remoteSid, out _)) continue;
                            if (!_peerSessions.TryGetAlias(peerNodeId, remoteSid, out var aliasId)) continue;

                            var aliasBytes = Encoding.ASCII.GetBytes(aliasId);
                            if (aliasBytes.Length >= 8)
                            {
                                Array.Copy(aliasBytes, 0, msg.Payload, 1, 8);
                            }
                            await _client.TrySendAsync(msg.Payload).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Log.Verbose(() => $"[MuxHandler] Remote mux reader ended for peer {peerNodeId}: {ex.Message}");
                    }
                }, CancellationToken.None);
                _readers.Add(reader);
                return opened;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var ws in _sockets.Values)
                {
                    await ws.DisposeAsync().ConfigureAwait(false);
                }
                _sockets.Clear();
            }
            finally
            {
                _gate.Release();
            }

            if (_readers.Count > 0)
            {
                try { await Task.WhenAll(_readers).ConfigureAwait(false); } catch { }
            }
            _gate.Dispose();
        }
    }
}
