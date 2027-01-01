using System.Globalization;
using System.Security.Cryptography;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Policy;
using System.Net.WebSockets;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

public sealed partial class ComputerUseService
{
    private static void DisposeRemoteBackend(IComputerUseBackend? backend)
    {
        if (backend is IDisposable disposable)
        {
#pragma warning disable IDISP007 // Remote backends are created and owned per-session by ComputerUseService
            disposable.Dispose();
#pragma warning restore IDISP007
        }
    }

    private IComputerUseBackend ResolveBackend(SessionComputerState? state)
    {
        if (state is null) return _backend;
        lock (state.Sync) return state.RemoteBackend ?? _backend;
    }

    internal async Task<ComputerRemoteResponse> HandleRemoteAsync(
        string? sessionId,
        ComputerRemoteRequest request,
        ConnectV3Service? linkService,
        EffectivePolicyService? policyService,
        CancellationToken ct)
    {
        var effectiveId = string.IsNullOrWhiteSpace(sessionId) ? "__operator__" : sessionId.Trim();
        var action = (request.Action ?? "connect").Trim().ToLowerInvariant();

        switch (action)
        {
            case "status":
                return BuildRemoteStatusResponse(effectiveId);

            case "disconnect":
                DisconnectRemoteSession(effectiveId, reason: "Remote desktop disconnected");
                return new ComputerRemoteResponse
                {
                    Connected = false,
                    ApprovalState = IsGlobalEnabled ? "unapproved" : "disabled",
                    Message = "Remote VNC/RDP Computer Use session disconnected."
                };

            case "connect":
                return await RequestRemoteConnectAsync(effectiveId, request, linkService, policyService, ct).ConfigureAwait(false);

            default:
                throw new ArgumentException($"Unsupported computer_remote action '{request.Action}'. Use 'connect', 'disconnect', or 'status'.");
        }
    }

    private ComputerRemoteResponse BuildRemoteStatusResponse(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
        {
            return new ComputerRemoteResponse
            {
                Connected = false,
                ApprovalState = IsGlobalEnabled ? "unapproved" : "disabled",
                Message = "No remote VNC/RDP desktop is connected for this session."
            };
        }

        lock (state.Sync)
        {
            var (w, h, deskName) = ReadRemoteDimensions(state.RemoteBackend);
            return new ComputerRemoteResponse
            {
                Connected = state.RemoteBackend is not null && string.Equals(state.ApprovalState, "approved", StringComparison.Ordinal),
                ApprovalState = IsGlobalEnabled ? state.ApprovalState : "disabled",
                Protocol = state.RemoteTarget?.Protocol,
                Target = state.RemoteTarget?.DisplayTarget,
                DesktopName = deskName,
                Width = w,
                Height = h
            };
        }
    }

    private async Task<ComputerRemoteResponse> RequestRemoteConnectAsync(
        string sessionId,
        ComputerRemoteRequest request,
        ConnectV3Service? linkService,
        EffectivePolicyService? policyService,
        CancellationToken ct)
    {
        if (!IsGlobalEnabled)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_DISABLED",
                "Computer Use is disabled globally. Enable it in tlbx Settings → Security & Remote first.");
        }

        var protocol = (request.Protocol ?? string.Empty).Trim().ToLowerInvariant();
        if (protocol is not ("vnc" or "rdp"))
            throw new ArgumentException("protocol must be 'vnc' or 'rdp'.");

        if (policyService is not null)
        {
            if (protocol == "rdp" && !policyService.Policy.Desktop.RdpEnabled)
                throw new ComputerUseAccessException("TLBX_POLICY_DENIED", "RDP sessions are disabled by organization policy.");
            if (protocol == "vnc" && !policyService.Policy.Desktop.VncEnabled)
                throw new ComputerUseAccessException("TLBX_POLICY_DENIED", "VNC sessions are disabled by organization policy.");
        }

        var host = request.Host?.Trim();
        var peer = request.Peer?.Trim();
        if (string.IsNullOrWhiteSpace(host) == string.IsNullOrWhiteSpace(peer))
            throw new ArgumentException("Specify either 'host' (direct IP/hostname) or 'peer' (tlbx Link peer), but not both.");

        if (!string.IsNullOrWhiteSpace(host))
        {
            if (host.Length > 253 || host.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\'))
                throw new ArgumentException("Invalid remote host name or IP address.");
        }

        var port = request.Port ?? (protocol == "rdp" ? 3389 : 5900);
        if (port is < 1 or > 65535)
            throw new ArgumentException("port must be between 1 and 65535.");

        string? peerName = null;
        if (!string.IsNullOrWhiteSpace(peer))
        {
            if (linkService is null)
                throw new InvalidOperationException("tlbx Link is not available for peer connections.");
            peerName = peer;
        }

        var width = Math.Clamp(request.Width ?? 1280, 800, 2560) & ~1;
        var height = Math.Clamp(request.Height ?? 800, 600, 1440);
        var displayTarget = !string.IsNullOrWhiteSpace(peer)
            ? $"peer:{peerName}"
            : string.Create(CultureInfo.InvariantCulture, $"{host}:{port}");

        var target = new ComputerRemoteTarget
        {
            Protocol = protocol,
            Host = string.IsNullOrWhiteSpace(host) ? null : host,
            Port = port,
            Peer = string.IsNullOrWhiteSpace(peer) ? null : peer,
            PeerName = peerName,
            SuggestedUsername = string.IsNullOrWhiteSpace(request.Username) ? null : request.Username.Trim(),
            SuggestedDomain = string.IsNullOrWhiteSpace(request.Domain) ? null : request.Domain.Trim(),
            Width = width,
            Height = height,
            DisplayTarget = displayTarget
        };

        var state = _sessions.GetOrAdd(sessionId, static _ => new SessionComputerState());
        IComputerUseBackend? priorBackend = null;
        TaskCompletionSource<bool> waiter;
        lock (state.Sync)
        {
            priorBackend = state.RemoteBackend;
            state.RemoteBackend = null;
            state.RemoteBridgeToken = null;
            state.ResetVision();
            state.RemoteTarget = target;
            state.ApprovalState = "pending";
            state.IsExecuting = false;
            state.LastAction = $"Awaiting {protocol.ToUpperInvariant()} approval & credentials";
            var purpose = request.Reason?.Trim();
            state.RequestText = string.IsNullOrEmpty(purpose)
                ? $"Connect via {protocol.ToUpperInvariant()} to {displayTarget}"
                : purpose[..Math.Min(purpose.Length, 320)];
            state.ApprovalWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.UpdatedAt = DateTimeOffset.UtcNow;
            waiter = state.ApprovalWaiter;
        }
        DisposeRemoteBackend(priorBackend);

        BroadcastState(sessionId, "pending", isExecuting: false,
            lastAction: $"Awaiting {protocol.ToUpperInvariant()} approval & credentials",
            preferredMonitorIndex: null, protectSensitiveWindows: true);

        if (_approvalWaitTimeout <= TimeSpan.Zero)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_APPROVAL_REQUIRED",
                $"Remote {protocol.ToUpperInvariant()} Computer Use requires explicit user approval and credentials in the tlbx sidebar (session {sessionId}).");
        }

        var timeout = _approvalWaitTimeout < TimeSpan.FromMinutes(3) ? TimeSpan.FromMinutes(3) : _approvalWaitTimeout;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(timeout);
            var approved = await waiter.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            if (!approved || !IsGlobalEnabled)
            {
                throw new ComputerUseAccessException(
                    "TLBX_COMPUTER_APPROVAL_DENIED",
                    $"Remote {protocol.ToUpperInvariant()} Computer Use approval was denied or cancelled by the user for session {sessionId}.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_APPROVAL_REQUIRED",
                $"Timed out waiting for user approval and credentials for remote {protocol.ToUpperInvariant()} session ({displayTarget}).");
        }

        lock (state.Sync)
        {
            var (w, h, deskName) = ReadRemoteDimensions(state.RemoteBackend);
            return new ComputerRemoteResponse
            {
                Connected = state.RemoteBackend is not null,
                ApprovalState = state.ApprovalState,
                Protocol = target.Protocol,
                Target = target.DisplayTarget,
                DesktopName = deskName,
                Width = w,
                Height = h,
                Message = string.Create(CultureInfo.InvariantCulture,
                    $"Connected to {target.Protocol.ToUpperInvariant()} desktop {target.DisplayTarget} ({w}x{h}). All computer_capture, computer_see, computer_ocr, computer_do, computer_batch, and computer_clipboard calls on this session now target this remote desktop.")
            };
        }
    }

    internal async Task<ComputerSessionStateMessage> SetSessionApprovalAsync(
        string sessionId,
        ComputerApprovalRequest request,
        ConnectV3Service? linkService,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("sessionId is required.");

        if (!request.Approved)
        {
            return SetSessionApproval(sessionId, approved: false, request.PreferredMonitorIndex, request.ProtectSensitiveWindows);
        }

        if (!IsGlobalEnabled)
        {
            throw new ComputerUseAccessException(
                "TLBX_COMPUTER_DISABLED",
                "Computer Use is disabled globally. Enable it in tlbx Settings → Security & Remote first.");
        }

        var state = _sessions.GetOrAdd(sessionId, static _ => new SessionComputerState());
        ComputerRemoteTarget? remoteTarget;
        lock (state.Sync)
        {
            remoteTarget = state.RemoteTarget;
        }

        if (remoteTarget is null)
        {
            return SetSessionApproval(sessionId, approved: true, request.PreferredMonitorIndex, request.ProtectSensitiveWindows);
        }

        if (string.Equals(remoteTarget.Protocol, "vnc", StringComparison.Ordinal))
        {
            var vncBackend = await VncComputerUseBackend.ConnectAsync(
                remoteTarget, request.RemoteCredentials, linkService, ct).ConfigureAwait(false);
            vncBackend.OnDisconnected += reason => HandleRemoteBackendDisconnected(sessionId, vncBackend, reason);

            TaskCompletionSource<bool>? waiter;
            IComputerUseBackend? prior = null;
            lock (state.Sync)
            {
                prior = state.RemoteBackend;
                state.RemoteBackend = vncBackend;
                state.RemoteBridgeToken = null;
                state.ApprovalState = "approved";
                state.RequestText = null;
                state.LastAction = $"VNC connected ({remoteTarget.DisplayTarget})";
                state.UpdatedAt = DateTimeOffset.UtcNow;
                waiter = state.ApprovalWaiter;
                state.ApprovalWaiter = null;
            }
            DisposeRemoteBackend(prior);
            waiter?.TrySetResult(true);

            return BroadcastState(sessionId, "approved", isExecuting: false,
                lastAction: $"VNC connected ({remoteTarget.DisplayTarget})",
                preferredMonitorIndex: null, protectSensitiveWindows: true);
        }

        if (string.Equals(remoteTarget.Protocol, "rdp", StringComparison.Ordinal))
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
            lock (state.Sync)
            {
                if (request.RemoteCredentials?.Width is >= 800 and <= 2560)
                    remoteTarget.Width = request.RemoteCredentials.Width.Value & ~1;
                if (request.RemoteCredentials?.Height is >= 600 and <= 1440)
                    remoteTarget.Height = request.RemoteCredentials.Height.Value;
                state.RemoteBridgeToken = token;
                state.LastAction = $"Connecting RDP ({remoteTarget.DisplayTarget})…";
                state.UpdatedAt = DateTimeOffset.UtcNow;
            }

            // Broadcast without token; return a separate response object carrying the one-time token ONLY in the HTTP response.
            var broadcast = BroadcastState(sessionId, "pending", isExecuting: false,
                lastAction: $"Connecting RDP ({remoteTarget.DisplayTarget})…",
                preferredMonitorIndex: null, protectSensitiveWindows: true);
            return new ComputerSessionStateMessage
            {
                GlobalEnabled = broadcast.GlobalEnabled,
                SessionId = broadcast.SessionId,
                ApprovalState = broadcast.ApprovalState,
                IsExecuting = broadcast.IsExecuting,
                LastAction = broadcast.LastAction,
                ActionCount = broadcast.ActionCount,
                RequestText = broadcast.RequestText,
                PreferredMonitorIndex = broadcast.PreferredMonitorIndex,
                ProtectSensitiveWindows = broadcast.ProtectSensitiveWindows,
                RemoteTarget = broadcast.RemoteTarget,
                RemoteConnected = broadcast.RemoteConnected,
                RemoteBridgeToken = token,
                UpdatedAt = broadcast.UpdatedAt
            };
        }

        throw new InvalidOperationException($"Unsupported remote protocol '{remoteTarget.Protocol}'.");
    }

    internal ComputerRemoteTarget? ValidateRdpBridgeToken(string sessionId, string token)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(token)) return null;
        if (!_sessions.TryGetValue(sessionId, out var state)) return null;
        lock (state.Sync)
        {
            if (state.RemoteTarget is null ||
                !string.Equals(state.RemoteTarget.Protocol, "rdp", StringComparison.Ordinal) ||
                string.IsNullOrEmpty(state.RemoteBridgeToken))
            {
                return null;
            }
            var expected = System.Text.Encoding.UTF8.GetBytes(state.RemoteBridgeToken);
            var actual = System.Text.Encoding.UTF8.GetBytes(token);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return null;
            return state.RemoteTarget;
        }
    }

    internal async Task HandleRdpBridgeWebSocketAsync(
        string sessionId,
        string token,
        WebSocket socket,
        CancellationToken ct)
    {
        var target = ValidateRdpBridgeToken(sessionId, token);
        if (target is null || !_sessions.TryGetValue(sessionId, out var state))
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Invalid RDP bridge token", ct).ConfigureAwait(false);
            return;
        }

        using var rdpBackend = new RdpComputerUseBackend(target, socket);
        rdpBackend.OnDisconnected += reason => HandleRemoteBackendDisconnected(sessionId, rdpBackend, reason);

        var receiveTask = rdpBackend.RunReceiveLoopAsync(ct);
        try
        {
            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readyCts.CancelAfter(TimeSpan.FromSeconds(45));
            var (w, h) = await rdpBackend.WaitReadyAsync(readyCts.Token).ConfigureAwait(false);

            TaskCompletionSource<bool>? waiter;
            IComputerUseBackend? prior = null;
            lock (state.Sync)
            {
                prior = state.RemoteBackend;
                state.RemoteBackend = rdpBackend;
                target.Width = w;
                target.Height = h;
                state.ApprovalState = "approved";
                state.RequestText = null;
                state.LastAction = $"RDP connected ({target.DisplayTarget})";
                state.UpdatedAt = DateTimeOffset.UtcNow;
                waiter = state.ApprovalWaiter;
                state.ApprovalWaiter = null;
            }
            DisposeRemoteBackend(prior);
            waiter?.TrySetResult(true);

            BroadcastState(sessionId, "approved", isExecuting: false,
                lastAction: $"RDP connected ({target.DisplayTarget})",
                preferredMonitorIndex: null, protectSensitiveWindows: true);

            await receiveTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Keep pending so the user can fix credentials and retry in the sidebar, unless already approved/revoked.
            lock (state.Sync)
            {
                if (ReferenceEquals(state.RemoteBackend, rdpBackend))
                    state.RemoteBackend = null;
            }
            rdpBackend.Dispose();
            try { await receiveTask.ConfigureAwait(false); } catch { }
        }
    }

    internal void DisconnectRemoteSession(string sessionId, string reason = "Remote desktop disconnected")
    {
        if (!_sessions.TryGetValue(sessionId, out var state)) return;
        CancelAndRevoke(sessionId, state, broadcast: true, reason: reason);
    }

    private void HandleRemoteBackendDisconnected(string sessionId, IComputerUseBackend disconnectedBackend, string reason)
    {
        if (!_sessions.TryGetValue(sessionId, out var state)) return;
        bool wasActive;
        lock (state.Sync)
        {
            wasActive = ReferenceEquals(state.RemoteBackend, disconnectedBackend);
        }
        if (wasActive)
        {
            CancelAndRevoke(sessionId, state, broadcast: true, reason: $"Remote disconnected: {reason}");
        }
    }

    private static (int Width, int Height, string? DesktopName) ReadRemoteDimensions(IComputerUseBackend? backend) => backend switch
    {
        VncComputerUseBackend vnc => (vnc.Width, vnc.Height, vnc.DesktopName),
        RdpComputerUseBackend rdp => (rdp.Width, rdp.Height, null),
        _ => (0, 0, null)
    };
}
