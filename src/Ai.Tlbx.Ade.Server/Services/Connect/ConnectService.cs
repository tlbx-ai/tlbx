using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Common.Logging;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>Opt-in outbound device registration and peer rendezvous. Signaling never carries workstation data.</summary>
public sealed class ConnectService : BackgroundService
{
    private const string SecretKey = "connect.keys.v2";
    private static readonly string[] RetiredSecretKeys = ["connect.keys.v1", "connect.device.v1"];
    // All eight permitted peers may send their 128 pre-offer candidates while
    // one native peer initializes, plus connect/offer/close control messages.
    internal const int MaximumPendingSignals = 8 * (128 + 3);
    private readonly SettingsService _settings;
    private readonly AuthService _auth;
    private readonly ServerBindingInfo _binding;
    private readonly BrowserPreviewOriginService _previewOrigin;
    private readonly BrowserPreviewRegistry _previewRegistry;
    private readonly HttpClientHandler _registrationHandler = new() { AllowAutoRedirect = false };
    private readonly HttpClientHandler _loopbackHandler = ConnectTunnel.CreateLoopbackHandler();
    private readonly HttpClient _registrationHttp;
    private readonly HttpClient _loopbackHttp;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly SemaphoreSlim _provisionGate = new(1, 1);
    private readonly SemaphoreSlim _signalWriter = new(1, 1);
    private readonly ConcurrentDictionary<string, ConnectionOwner> _connections = new(StringComparer.Ordinal);
    private ConnectDeviceConfiguration? _configuration;
    // ExecuteAsync owns and disposes each generation source. Control endpoints only request cancellation.
    private Action? _cancelGeneration;
    private TaskCompletionSource? _generationCompletion;
    private bool _online;
    private bool _revoked;
    private string? _lastError;
    private long _signalingConnectedAt;

    [SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient",
        Justification = "This service is a process singleton. Its two lifetime clients isolate public TLS validation from pinned local requests.")]
    public ConnectService(SettingsService settings, AuthService auth, ServerBindingInfo binding,
        BrowserPreviewOriginService previewOrigin, BrowserPreviewRegistry previewRegistry)
    {
        _settings = settings;
        _auth = auth;
        _binding = binding;
        _previewOrigin = previewOrigin;
        _previewRegistry = previewRegistry;
        _registrationHttp = new HttpClient(_registrationHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
        _loopbackHttp = new HttpClient(_loopbackHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) };
        // Link v1 (file-based ECDSA provisioning) was retired without migration.
        foreach (var retired in RetiredSecretKeys)
            if (settings.SecretStorage.GetSecret(retired) is not null) settings.SecretStorage.DeleteSecret(retired);
        var stored = settings.SecretStorage.GetSecret(SecretKey);
        if (stored is null) return;
        try
        {
            var configuration = JsonSerializer.Deserialize(stored, ConnectJsonContext.Default.ConnectDeviceConfiguration);
            if (configuration is null || !ConnectLinkCrypto.IsDeviceId(configuration.DeviceId)
                || !ConnectLinkCrypto.IsHostToken(configuration.HostToken)
                || ConnectLinkCrypto.Origin(configuration.ServerUrl) != configuration.ServerUrl)
                throw new InvalidDataException();
            var psk = ConnectLinkCrypto.Decode(configuration.Psk, 64);
            var valid = psk.Length == ConnectLinkCrypto.KeySize;
            CryptographicOperations.ZeroMemory(psk);
            if (!valid) throw new InvalidDataException();
            _configuration = configuration;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            _lastError = "The saved Link configuration is invalid. Set up Link again locally.";
        }
    }

    public ConnectStatus GetStatus()
    {
        lock (_gate)
        {
            return new ConnectStatus(_configuration is not null, _online, _configuration?.ServerUrl,
                _configuration?.Name, _configuration?.DeviceId, _lastError, _connections.Count, Environment.MachineName);
        }
    }

    /// <summary>A fresh Link key for the local setup page only. The host never persists it.</summary>
    public ConnectGenerateResponse GenerateKey()
    {
        RequireLocalPassword();
        var root = RandomNumberGenerator.GetBytes(ConnectLinkCrypto.KeySize);
        try { return new ConnectGenerateResponse(ConnectLinkCrypto.FormatRootKey(root)); }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    /// <summary>Registers this computer under the vault of the given Link key, then keeps only derived per-computer secrets.</summary>
    public async Task ActivateAsync(ConnectActivateRequest request, CancellationToken ct)
    {
        RequireLocalPassword();
        var origin = ConnectLinkCrypto.Origin(request.ServerUrl);
        var name = string.IsNullOrWhiteSpace(request.Name) ? Environment.MachineName : request.Name.Trim();
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl)) throw new ArgumentException("Use a computer name of 1-100 characters.");
        byte[] root;
        try { root = ConnectLinkCrypto.ParseRootKey(request.Key); }
        catch (InvalidDataException ex) { throw new ConnectActivationException(ex.Message, StatusCodes.Status400BadRequest); }
        byte[]? psk = null;
        byte[]? recordKey = null;
        try
        {
            var deviceId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var hostToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var vaultToken = ConnectLinkCrypto.VaultToken(root, origin);
            psk = ConnectLinkCrypto.TunnelKey(root, origin, deviceId);
            recordKey = ConnectLinkCrypto.RecordKey(root, origin, deviceId);
            var record = ConnectLinkCrypto.EncryptRecord(recordKey, origin, deviceId, name);
            CryptographicOperations.ZeroMemory(root);
            CryptographicOperations.ZeroMemory(recordKey);
            var configuration = new ConnectDeviceConfiguration(origin, name, deviceId, hostToken, ConnectLinkCrypto.Encode(psk));
            await _provisionGate.WaitAsync(ct);
            try
            {
                await RegisterAsync(new Uri(new Uri(origin), "/api/v2/devices"),
                    new ConnectDeviceRegistration(vaultToken, deviceId, hostToken, record), ct);
                var previousRemoved = await DisableCurrentAsync();
                lock (_gate)
                {
                    _settings.SecretStorage.SetSecret(SecretKey, JsonSerializer.Serialize(configuration, ConnectJsonContext.Default.ConnectDeviceConfiguration));
                    _configuration = configuration;
                    _revoked = false;
                    _lastError = previousRemoved ? null
                        : "Link is set up. Remove the previous offline entry for this computer in Link if it remains.";
                }
                Wake();
            }
            finally { _provisionGate.Release(); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(root);
            if (psk is not null) CryptographicOperations.ZeroMemory(psk);
            if (recordKey is not null) CryptographicOperations.ZeroMemory(recordKey);
        }
    }

    private async Task RegisterAsync(Uri endpoint, ConnectDeviceRegistration registration, CancellationToken ct)
    {
        try
        {
            using var response = await _registrationHttp.PostAsJsonAsync(endpoint, registration,
                ConnectJsonContext.Default.ConnectDeviceRegistration, ct);
            if (response.StatusCode == HttpStatusCode.Conflict)
                throw new ConnectActivationException("This computer ID is registered to another Link key.", StatusCodes.Status409Conflict);
            if (!response.IsSuccessStatusCode)
                throw new ConnectActivationException(string.Create(CultureInfo.InvariantCulture, $"The Link server rejected the registration ({(int)response.StatusCode}). Nothing was saved."), StatusCodes.Status502BadGateway);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ConnectActivationException("The Link server is not reachable. Nothing was saved.", StatusCodes.Status502BadGateway);
        }
    }

    private void RequireLocalPassword()
    {
        if (string.IsNullOrEmpty(_settings.Load().PasswordHash))
            throw new InvalidOperationException("Set a local tlbx password before enabling Link.");
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        await _provisionGate.WaitAsync(ct);
        try
        {
            var cloudRemoved = await DisableCurrentAsync();
            lock (_gate)
            {
                _lastError = cloudRemoved ? "Link was removed from this computer."
                    : "Link is disabled locally. Remove this computer's offline entry in Link if it remains.";
                _revoked = false;
            }
        }
        finally { _provisionGate.Release(); }
        Wake();
    }

    private async Task<bool> DisableCurrentAsync()
    {
        ConnectDeviceConfiguration? previous;
        Task? finished;
        lock (_gate)
        {
            previous = _configuration;
            _configuration = null;
            _online = false;
            finished = _generationCompletion?.Task;
            _cancelGeneration?.Invoke();
        }
        // A cancelled generation cannot create a replacement tunnel after this
        // completes. Local disable is independent of cloud availability.
        if (finished is not null) await finished;
        foreach (var id in _connections.Keys) await CloseConnectionAsync(id);
        _settings.SecretStorage.DeleteSecret(SecretKey);
        if (previous is null) return true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(previous.ServerUrl), "/api/keys/revoke"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", previous.HostToken);
        try
        {
            using var response = await _registrationHttp.SendAsync(request, deadline.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retryMilliseconds = 250;
        while (!stoppingToken.IsCancellationRequested)
        {
            ConnectDeviceConfiguration? configuration;
            bool revoked;
            using var generation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _cancelGeneration = generation.Cancel;
                _generationCompletion = completion;
                configuration = _configuration;
                revoked = _revoked;
            }
            try
            {
                var retryDelay = TimeSpan.Zero;
                _signalingConnectedAt = 0;
                try
                {
                    if (configuration is not null && !revoked)
                        await RunSignalingAsync(configuration, generation.Token);
                    else await _changed.WaitAsync(generation.Token);
                }
                catch (OperationCanceledException) when (generation.IsCancellationRequested) { }
                // Link is optional; a managed failure must not stop the HTTP host.
                catch (Exception ex)
                {
                    // A brief accept/close loop is not a healthy connection. Keep
                    // its backoff, but recover quickly after an established link.
                    if (_signalingConnectedAt != 0 && Stopwatch.GetElapsedTime(_signalingConnectedAt) >= TimeSpan.FromSeconds(10))
                        retryMilliseconds = 250;
                    retryDelay = TimeSpan.FromMilliseconds(retryMilliseconds);
                    retryMilliseconds = Math.Min(retryMilliseconds * 2, 5000);
                    lock (_gate) _lastError = "Link is temporarily unavailable. Retrying automatically.";
                    Log.Error(() => $"[Link] Signaling failed ({ex.GetType().Name}); retrying automatically.");
                }
                finally
                {
                    lock (_gate) _online = false;
                    foreach (var id in _connections.Keys) await CloseConnectionAsync(id);
                }

                // Peers are already closed. Keep this generation cancellable so
                // disabling/replacing keys interrupts even the retry backoff.
                if (retryDelay > TimeSpan.Zero)
                {
                    try { await Task.Delay(retryDelay, generation.Token); }
                    catch (OperationCanceledException) when (generation.IsCancellationRequested) { }
                }
            }
            finally
            {
                lock (_gate) _cancelGeneration = null;
                completion.TrySetResult();
            }
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "This method owns the linked signaling source in its using scope. The receive pump only cancels it and is awaited before disposal.")]
    private async Task RunSignalingAsync(ConnectDeviceConfiguration configuration, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", $"Bearer {configuration.HostToken}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        var origin = new Uri(configuration.ServerUrl);
        var uri = new UriBuilder(new Uri(origin, "/ws/device")) { Scheme = origin.Scheme == "https" ? "wss" : "ws" }.Uri;
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.ConnectAsync(uri, connectTimeout.Token);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            lock (_gate) { _revoked = true; _lastError = "Link no longer accepts this computer. Set up Link again locally on this computer."; }
            return;
        }
        _signalingConnectedAt = Stopwatch.GetTimestamp();
        lock (_gate) { _online = true; _lastError = null; }
        using var signaling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var signalingToken = signaling.Token;
        var signals = Channel.CreateBounded<ConnectSignal>(new BoundedChannelOptions(MaximumPendingSignals)
        {
            SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false
        });
        var receiver = ReceiveSignalsAsync(socket, signals.Writer, signaling);
        try
        {
            await foreach (var message in signals.Reader.ReadAllAsync(signalingToken))
            {
                var id = message.ConnectionId;
                if (string.IsNullOrEmpty(id) || id.Length > 100 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    throw new InvalidDataException("Invalid Connect connection identifier.");
                switch (message.Type)
                {
                    case "connect":
                        if (_connections.Count >= 8 || _connections.ContainsKey(id))
                            throw new InvalidDataException("Connect peer limit exceeded.");
                        var owner = new ConnectionOwner(_binding, _previewOrigin, _previewRegistry, _auth, _loopbackHttp, configuration, id, signalingToken);
                        if (!_connections.TryAdd(id, owner)) { await using (owner.ConfigureAwait(false)) { } break; }
                        try
                        {
                            await owner.StartAsync(_settings.SettingsDirectory, message,
                                async transportMessage =>
                                {
                                    if (transportMessage.Type == "answer") owner.Peer.SetAnswer(transportMessage.Sdp ?? "");
                                    transportMessage.ConnectionId = id;
                                    await SendSignalAsync(socket, transportMessage, signalingToken);
                                }, () => { _ = CloseFailedTransportAsync(socket, id, signalingToken); });
                            owner.EnforceAuthenticationDeadline(() => CloseFailedTransportAsync(socket, id, signalingToken, "authentication-timeout"));
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
                        {
                            Log.Error(() => $"[Link] Peer transport startup failed ({ex.GetType().Name}).");
                            await CloseFailedTransportAsync(socket, id, signalingToken);
                        }
                        break;
                    case "offer":
                    case "candidate":
                        if (_connections.TryGetValue(id, out var connection))
                        {
                            if (message.Type == "offer") connection.Peer.SetOffer(message.Sdp ?? "");
                            message.ConnectionId = null;
                            try { await connection.ApplySignalAsync(message, signalingToken); }
                            catch (Exception ex) when (!signalingToken.IsCancellationRequested && (ex is IOException or InvalidOperationException or OperationCanceledException))
                            {
                                await CloseFailedTransportAsync(socket, id, signalingToken);
                            }
                        }
                        break;
                    case "close":
                        await CloseConnectionAsync(id);
                        break;
                    default: throw new InvalidDataException("Unsupported Connect signaling message.");
                }
            }
            ct.ThrowIfCancellationRequested();
            throw new IOException("Link signaling connection closed.");
        }
        finally
        {
            signaling.Cancel();
            socket.Abort();
            await receiver;
        }
    }

    // Only this pump reads the WebSocket. Native peer initialization may wait on
    // DNS/ICE, but PONGs still have to be consumed before their liveness deadline.
    internal static async Task ReceiveSignalsAsync(WebSocket socket, ChannelWriter<ConnectSignal> writer,
        CancellationTokenSource lifetime)
    {
        Exception? failure = null;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var message = await ReceiveSignalAsync(socket, lifetime.Token);
                if (message is null) throw new IOException("Link signaling connection closed.");
                if (!writer.TryWrite(message)) throw new IOException("Link signaling queue limit exceeded.");
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally
        {
            writer.TryComplete(failure);
            lifetime.Cancel();
        }
    }

    private async Task CloseConnectionAsync(string id)
    {
        try
        {
            if (!_connections.TryRemove(id, out var owner)) return;
            await using (owner.ConfigureAwait(false)) { }
        }
        catch (Exception ex)
        {
            Log.Error(() => $"[Link] Peer cleanup failed ({ex.GetType().Name}); HTTP host remains running.");
        }
    }

    private async Task SendSignalAsync(ClientWebSocket socket, ConnectSignal message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ConnectJsonContext.Default.ConnectSignal);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await _signalWriter.WaitAsync(deadline.Token);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, deadline.Token); }
        finally { _signalWriter.Release(); }
    }

    private async Task CloseFailedTransportAsync(ClientWebSocket socket, string id, CancellationToken ct, string state = "failed")
    {
        if (ct.IsCancellationRequested) { await CloseConnectionAsync(id); return; }
        Log.Error(() => $"[Link] Peer transport ended ({state}).");
        await CloseConnectionAsync(id);
        try { await SendSignalAsync(socket, new ConnectSignal { Type = "state", ConnectionId = id, State = state }, ct); }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private static async Task<ConnectSignal?> ReceiveSignalAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text || message.Length > 160 * 1024 - result.Count)
                throw new InvalidDataException("Invalid Connect signaling frame.");
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonSerializer.Deserialize(message.GetBuffer().AsSpan(0, checked((int)message.Length)),
            ConnectJsonContext.Default.ConnectSignal) ?? throw new InvalidDataException("Empty Connect signaling message.");
    }

    private void Wake()
    {
        try { _changed.Release(); }
        catch (SemaphoreFullException) { /* A pending wake already covers the latest state. */ }
    }

    public override void Dispose()
    {
        base.Dispose();
        _changed.Dispose();
        _provisionGate.Dispose();
        _signalWriter.Dispose();
        _registrationHttp.Dispose();
        _loopbackHttp.Dispose();
        _registrationHandler.Dispose();
        _loopbackHandler.Dispose();
    }

    private sealed class ConnectionOwner : IAsyncDisposable
    {
        private ConnectWebRtcTransport? _transport;
        private readonly CancellationTokenSource _lifetime;
        private Task? _authenticationDeadline;
        public ConnectTunnel Tunnel { get; }
        public ConnectPeerAuthentication Peer { get; }

        public ConnectionOwner(ServerBindingInfo binding, BrowserPreviewOriginService previewOrigin, BrowserPreviewRegistry previewRegistry,
            AuthService auth, HttpClient http, ConnectDeviceConfiguration configuration, string connectionId, CancellationToken ct)
        {
            Peer = new ConnectPeerAuthentication(configuration, connectionId);
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Tunnel = new ConnectTunnel(binding, previewOrigin, previewRegistry, auth, http, SendFrameAsync, Peer, _lifetime.Token,
                SendBulkFrameAsync, () => _transport?.BulkOpen == true);
        }

        // The transport reader awaits each frame before reading the next, so
        // the K_c2h counter follows wire order. Frames after the accepted proof
        // are decrypted; an authentication failure throws and fails the peer.
        public async Task StartAsync(string settingsDirectory, ConnectSignal connect,
            Func<ConnectSignal, Task> onMessage, Action onFailure) =>
            _transport = await ConnectWebRtcTransport.CreateAsync(settingsDirectory, connect, onMessage,
                frame => Tunnel.ReceiveFrameAsync(Peer.OpenIncoming(frame)), Tunnel.BeginAuthenticationAsync, onFailure, _lifetime.Token);

        public Task ApplySignalAsync(ConnectSignal message, CancellationToken ct) =>
            (_transport ?? throw new InvalidOperationException("Connect transport is not ready.")).ApplySignalAsync(message, ct);

        // ConnectFrameSender calls these under its frame gate (main) and bulk
        // gate (one bulk fragment in flight), so sealing order is wire order.
        private Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
            (_transport ?? throw new InvalidOperationException("Connect transport is not ready.")).SendAsync(Peer.SealOutgoing(frame), ct);

        private Task SendBulkFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct) =>
            (_transport ?? throw new InvalidOperationException("Connect transport is not ready.")).SendBulkAsync(Peer.SealBulk(frame), ct);

        public void EnforceAuthenticationDeadline(Func<Task> close) => _authenticationDeadline = EnforceAsync(close);

        private async Task EnforceAsync(Func<Task> close)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(40), _lifetime.Token);
                if (!Peer.Authenticated) _ = close();
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            if (_authenticationDeadline is not null) await _authenticationDeadline;
            await Tunnel.DisposeAsync();
            if (_transport is not null) await _transport.DisposeAsync();
            Peer.Dispose();
            _lifetime.Dispose();
        }
    }
}
