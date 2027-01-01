using System.Globalization;
using System.Security.Cryptography;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Secrets;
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
                Height = h,
                ApprovedSecret = state.LastApprovedSecretName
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
        string? peerNodeId = null;
        if (!string.IsNullOrWhiteSpace(peer))
        {
            if (linkService is null)
                throw new InvalidOperationException("tlbx Link is not available for peer connections.");
            peerName = peer;
            var scopePeers = linkService.GetScopeBoxPeers().Peers;
            var matchedPeer = scopePeers.FirstOrDefault(p =>
                string.Equals(p.NodeId, peer, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, peer, StringComparison.OrdinalIgnoreCase));
            if (matchedPeer is not null)
            {
                peerName = matchedPeer.Name;
                peerNodeId = matchedPeer.NodeId;
            }
        }

        var (suggestedSecretName, availableSecrets) = DiscoverRemoteVaultSecrets(
            protocol, peerName, peerNodeId, host, request.SecretName);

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
            PeerNodeId = peerNodeId,
            SuggestedUsername = string.IsNullOrWhiteSpace(request.Username) ? null : request.Username.Trim(),
            SuggestedDomain = string.IsNullOrWhiteSpace(request.Domain) ? null : request.Domain.Trim(),
            SuggestedSecretName = suggestedSecretName,
            AvailableSecrets = availableSecrets.Length > 0 ? availableSecrets : null,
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
            var approvedSecret = state.LastApprovedSecretName;
            var secretHint = !string.IsNullOrWhiteSpace(approvedSecret)
                ? $" Vault secret '{approvedSecret}' is authorized for this session (use secret://{approvedSecret}/password in computer_do/computer_batch to unlock or authenticate without exposing plaintext)."
                : string.Empty;
            return new ComputerRemoteResponse
            {
                Connected = state.RemoteBackend is not null,
                ApprovalState = state.ApprovalState,
                Protocol = target.Protocol,
                Target = target.DisplayTarget,
                DesktopName = deskName,
                Width = w,
                Height = h,
                ApprovedSecret = approvedSecret,
                Message = string.Create(CultureInfo.InvariantCulture,
                    $"Connected to {target.Protocol.ToUpperInvariant()} desktop {target.DisplayTarget} ({w}x{h}). All computer_capture, computer_see, computer_ocr, computer_do, computer_batch, and computer_clipboard calls on this session now target this remote desktop.{secretHint}")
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

        if (!string.IsNullOrWhiteSpace(request.ApproveSecretName))
        {
            return ResolvePendingSecretApproval(sessionId, request.ApproveSecretName.Trim(), request.Approved);
        }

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

        var requestedSecretName = string.IsNullOrWhiteSpace(request.SecretName) ? null : request.SecretName.Trim();

        if (string.Equals(remoteTarget.Protocol, "vnc", StringComparison.Ordinal))
        {
            var creds = requestedSecretName is not null
                ? ResolveVaultRemoteCredentials(requestedSecretName)
                : request.RemoteCredentials;

            var vncBackend = await VncComputerUseBackend.ConnectAsync(
                remoteTarget, creds, linkService, ct).ConfigureAwait(false);
            vncBackend.OnDisconnected += reason => HandleRemoteBackendDisconnected(sessionId, vncBackend, reason);

            string? authorizedSecret = requestedSecretName;
            if (requestedSecretName is null && request.SaveToVault && creds is not null && !string.IsNullOrEmpty(creds.Password))
            {
                authorizedSecret = TrySaveRemoteCredentialsToVault(remoteTarget, creds);
            }

            TaskCompletionSource<bool>? waiter;
            IComputerUseBackend? prior = null;
            lock (state.Sync)
            {
                prior = state.RemoteBackend;
                state.RemoteBackend = vncBackend;
                state.RemoteBridgeToken = null;
                state.ApprovalState = "approved";
                state.RequestText = null;
                if (authorizedSecret is not null)
                {
                    state.ApprovedSecrets.Add(authorizedSecret);
                    state.LastApprovedSecretName = authorizedSecret;
                }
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
                if (requestedSecretName is not null)
                {
                    state.ApprovedSecrets.Add(requestedSecretName);
                    state.LastApprovedSecretName = requestedSecretName;
                }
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

    private (string? Suggested, string[] Available) DiscoverRemoteVaultSecrets(
        string protocol,
        string? peerName,
        string? peerNodeId,
        string? host,
        string? requestedSecretName)
    {
        if (_secretVault is null) return (null, []);
        VaultInfo[] allEntries;
        try
        {
            allEntries = _secretVault.List();
        }
        catch
        {
            return (null, []);
        }

        var prefix = protocol.ToUpperInvariant();
        var exactAccount = !string.IsNullOrWhiteSpace(peerNodeId)
            ? $"{prefix}/{peerNodeId}/account"
            : !string.IsNullOrWhiteSpace(host) ? $"{prefix}/{host}/account" : null;
        var exactPassword = !string.IsNullOrWhiteSpace(peerNodeId)
            ? $"{prefix}/{peerNodeId}/password"
            : !string.IsNullOrWhiteSpace(host) ? $"{prefix}/{host}/password" : null;
        var requested = string.IsNullOrWhiteSpace(requestedSecretName) ? null : requestedSecretName.Trim();
        var targetToken = !string.IsNullOrWhiteSpace(peerName) ? peerName : host;

        var ranked = new List<(string Name, int Score)>();
        foreach (var entry in allEntries)
        {
            if (!HasNonBinaryPasswordField(entry)) continue;

            var score = 10;
            if (requested is not null && string.Equals(entry.Name, requested, StringComparison.Ordinal))
            {
                score = 100;
            }
            else if (exactAccount is not null && string.Equals(entry.Name, exactAccount, StringComparison.Ordinal))
            {
                score = 90;
            }
            else if (exactPassword is not null && string.Equals(entry.Name, exactPassword, StringComparison.Ordinal))
            {
                score = 85;
            }
            else
            {
                var mentionsTarget = !string.IsNullOrWhiteSpace(targetToken) &&
                    (entry.Name.Contains(targetToken, StringComparison.OrdinalIgnoreCase) ||
                     entry.Description.Contains(targetToken, StringComparison.OrdinalIgnoreCase));
                var hasProtocolTag = entry.Tags.Any(t => string.Equals(t, protocol, StringComparison.OrdinalIgnoreCase));
                if (mentionsTarget && hasProtocolTag) score = 75;
                else if (mentionsTarget) score = 60;
                else if (hasProtocolTag) score = 30;
            }

            ranked.Add((entry.Name, score));
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        var available = ranked.Take(25).Select(static r => r.Name).ToArray();
        var suggested = ranked.Count > 0 && ranked[0].Score >= 60 ? ranked[0].Name : null;
        return (suggested, available);
    }

    private static bool HasNonBinaryPasswordField(VaultInfo entry)
    {
        var pwField = entry.Fields.FirstOrDefault(f => string.Equals(f, "password", StringComparison.OrdinalIgnoreCase));
        if (pwField is null) return false;
        return !entry.BinaryFields.Contains(pwField, StringComparer.Ordinal);
    }

    private ComputerRemoteCredentials ResolveVaultRemoteCredentials(string secretName)
    {
        if (_secretVault is null)
            throw new InvalidOperationException("tlbx Secret Vault is not available on this host.");

        VaultEntry entry;
        try
        {
            entry = _secretVault.Get(secretName);
        }
        catch (KeyNotFoundException)
        {
            throw new ArgumentException($"Vault secret '{secretName}' was not found.");
        }

        var passwordKey = entry.Fields.Keys.FirstOrDefault(k => string.Equals(k, "password", StringComparison.OrdinalIgnoreCase));
        if (passwordKey is null || entry.BinaryFields.Contains(passwordKey, StringComparer.Ordinal))
            throw new ArgumentException($"Vault secret '{secretName}' does not contain a text 'password' field.");

        var userKey = entry.Fields.Keys.FirstOrDefault(k =>
            (string.Equals(k, "username", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "user", StringComparison.OrdinalIgnoreCase)) &&
            !entry.BinaryFields.Contains(k, StringComparer.Ordinal));
        var domainKey = entry.Fields.Keys.FirstOrDefault(k =>
            string.Equals(k, "domain", StringComparison.OrdinalIgnoreCase) &&
            !entry.BinaryFields.Contains(k, StringComparer.Ordinal));

        return new ComputerRemoteCredentials
        {
            Username = userKey is not null && !string.IsNullOrWhiteSpace(entry.Fields[userKey]) ? entry.Fields[userKey].Trim() : null,
            Password = entry.Fields[passwordKey],
            Domain = domainKey is not null && !string.IsNullOrWhiteSpace(entry.Fields[domainKey]) ? entry.Fields[domainKey].Trim() : null
        };
    }

    private string? TrySaveRemoteCredentialsToVault(ComputerRemoteTarget target, ComputerRemoteCredentials creds)
    {
        if (_secretVault is null || string.IsNullOrEmpty(creds.Password)) return null;
        var prefix = target.Protocol.ToUpperInvariant();
        var scopeKey = !string.IsNullOrWhiteSpace(target.PeerNodeId)
            ? target.PeerNodeId
            : !string.IsNullOrWhiteSpace(target.Host) ? target.Host : null;
        if (string.IsNullOrWhiteSpace(scopeKey)) return null;

        var hasUser = !string.IsNullOrWhiteSpace(creds.Username);
        var name = $"{prefix}/{scopeKey}/{(hasUser ? "account" : "password")}";
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["password"] = creds.Password };
        if (hasUser) fields["username"] = creds.Username!.Trim();
        if (!string.IsNullOrWhiteSpace(creds.Domain)) fields["domain"] = creds.Domain.Trim();

        try
        {
            var exists = _secretVault.List().Any(e => string.Equals(e.Name, name, StringComparison.Ordinal));
            var entry = new VaultEntry
            {
                Name = name,
                Description = target.PeerName ?? target.Host ?? string.Empty,
                Tags = [target.Protocol],
                Fields = fields,
                BinaryFields = []
            };
            _secretVault.Set(entry, exists ? name : null);
            return name;
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryParseSecretRef(string? secretRef, out string entryName, out string fieldName)
    {
        entryName = string.Empty;
        fieldName = string.Empty;
        const string prefix = "secret://";
        if (string.IsNullOrWhiteSpace(secretRef) || !secretRef.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        var remainder = secretRef[prefix.Length..];
        var lastSlash = remainder.LastIndexOf("/", StringComparison.Ordinal);
        if (lastSlash <= 0 || lastSlash >= remainder.Length - 1) return false;

        try
        {
            var rawName = Uri.UnescapeDataString(remainder[..lastSlash]);
            var rawField = Uri.UnescapeDataString(remainder[(lastSlash + 1)..]);
            if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrWhiteSpace(rawField)) return false;
            if (rawName.Any(char.IsControl) || rawField.Any(char.IsControl)) return false;
            entryName = rawName;
            fieldName = rawField;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private (string EntryName, string FieldName, string Value) ResolveSecretInputValue(string? secretRef)
    {
        if (!TryParseSecretRef(secretRef, out var entryName, out var fieldName))
            throw new ArgumentException("Invalid secretRef. Expected secret://<name>/<field>.");
        if (_secretVault is null)
            throw new InvalidOperationException("tlbx Secret Vault is not available on this host.");

        VaultEntry entry;
        try
        {
            entry = _secretVault.Get(entryName);
        }
        catch (KeyNotFoundException)
        {
            throw new ArgumentException($"Vault secret '{entryName}' was not found.");
        }

        if (!entry.Fields.TryGetValue(fieldName, out var value))
            throw new ArgumentException($"Vault secret '{entryName}' does not contain field '{fieldName}'.");
        if (entry.BinaryFields.Contains(fieldName, StringComparer.Ordinal))
            throw new ArgumentException($"Vault field '{entryName}/{fieldName}' is binary and cannot be typed.");
        if (value.AsSpan().Contains('\0'))
            throw new ArgumentException($"Vault field '{entryName}/{fieldName}' contains invalid control characters.");

        return (entryName, fieldName, value);
    }

    private async Task EnsureBatchSecretsAuthorizedAsync(
        string? sessionId,
        SessionComputerState state,
        List<ComputerActionStep> actions,
        string? reason,
        bool requireApproval,
        CancellationToken ct)
    {
        List<(string EntryName, string FieldName)> needed = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in actions)
        {
            if (!string.Equals(step.Action?.Trim(), "secret_input", StringComparison.OrdinalIgnoreCase))
                continue;
            // Validate existence & non-binary before prompting the user.
            var (entryName, fieldName, _) = ResolveSecretInputValue(step.SecretRef);
            if (seen.Add(entryName)) needed.Add((entryName, fieldName));
        }

        if (needed.Count == 0 || !requireApproval) return;

        var effectiveId = string.IsNullOrWhiteSpace(sessionId) ? "__operator__" : sessionId.Trim();
        foreach (var (entryName, fieldName) in needed)
        {
            TaskCompletionSource<bool>? waiter = null;
            int? preferredMonitor;
            bool protectSensitive;
            string currentApproval;
            lock (state.Sync)
            {
                if (state.ApprovedSecrets.Contains(entryName)) continue;
                currentApproval = state.ApprovalState;
                preferredMonitor = state.PreferredMonitorIndex;
                protectSensitive = state.ProtectSensitiveWindows;
                if (_approvalWaitTimeout <= TimeSpan.Zero)
                {
                    throw new ComputerUseAccessException(
                        "TLBX_COMPUTER_SECRET_APPROVAL_REQUIRED",
                        $"Typing vault secret '{entryName}/{fieldName}' requires explicit user approval in the tlbx sidebar (session {effectiveId}).");
                }
                state.PendingSecretRequest = new ComputerPendingSecretRequest
                {
                    SecretName = entryName,
                    Field = fieldName,
                    Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 240)]
                };
                state.SecretApprovalWaiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                state.LastAction = $"Awaiting secret approval ({entryName}/{fieldName})";
                state.UpdatedAt = DateTimeOffset.UtcNow;
                waiter = state.SecretApprovalWaiter;
            }

            BroadcastState(effectiveId, currentApproval, isExecuting: false,
                lastAction: $"Awaiting secret approval ({entryName}/{fieldName})",
                preferredMonitor, protectSensitive);

            var timeout = _approvalWaitTimeout < TimeSpan.FromMinutes(3) ? TimeSpan.FromMinutes(3) : _approvalWaitTimeout;
            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(timeout);
                var approved = await waiter.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
                if (!approved || !IsGlobalEnabled)
                {
                    throw new ComputerUseAccessException(
                        "TLBX_COMPUTER_SECRET_DENIED",
                        $"User declined typing vault secret '{entryName}/{fieldName}' for session {effectiveId}.");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lock (state.Sync)
                {
                    if (state.PendingSecretRequest is { } pending && string.Equals(pending.SecretName, entryName, StringComparison.Ordinal))
                    {
                        state.PendingSecretRequest = null;
                        state.SecretApprovalWaiter = null;
                    }
                }
                BroadcastState(effectiveId, state.ApprovalState, isExecuting: false,
                    lastAction: "Secret approval timed out", preferredMonitor, protectSensitive);
                throw new ComputerUseAccessException(
                    "TLBX_COMPUTER_SECRET_APPROVAL_REQUIRED",
                    $"Timed out waiting for user approval to type vault secret '{entryName}/{fieldName}' in session {effectiveId}.");
            }
        }
    }

    private ComputerSessionStateMessage ResolvePendingSecretApproval(string sessionId, string secretName, bool approved)
    {
        if (!_sessions.TryGetValue(sessionId, out var state))
            throw new ArgumentException($"Session '{sessionId}' has no active Computer Use state.");

        TaskCompletionSource<bool>? waiter;
        string approvalState;
        int? preferredMonitor;
        bool protectSensitive;
        string lastAction;
        lock (state.Sync)
        {
            var pending = state.PendingSecretRequest;
            if (pending is null || !string.Equals(pending.SecretName, secretName, StringComparison.Ordinal))
                throw new InvalidOperationException($"No pending secret approval matches '{secretName}'.");

            if (approved)
            {
                state.ApprovedSecrets.Add(secretName);
                state.LastApprovedSecretName = secretName;
                lastAction = $"Secret authorized ({secretName})";
            }
            else
            {
                lastAction = $"Secret declined ({secretName})";
            }

            state.PendingSecretRequest = null;
            waiter = state.SecretApprovalWaiter;
            state.SecretApprovalWaiter = null;
            state.LastAction = lastAction;
            state.UpdatedAt = DateTimeOffset.UtcNow;
            approvalState = state.ApprovalState;
            preferredMonitor = state.PreferredMonitorIndex;
            protectSensitive = state.ProtectSensitiveWindows;
        }

        waiter?.TrySetResult(approved);
        return BroadcastState(sessionId, approvalState, isExecuting: false, lastAction, preferredMonitor, protectSensitive);
    }
}
