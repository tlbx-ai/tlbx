using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Common.Logging;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// Loopback-only (127.0.0.1 ephemeral port) WebSocket transport for Link v3.
/// Enables direct same-machine browser-to-host tunnels without NAT/ICE/TURN or any
/// OS firewall rules while keeping full Link v3 mutual authentication and AES-256-GCM E2EE.
/// </summary>
internal sealed class ConnectV3LocalLoopbackListener : IAsyncDisposable
{
    private const int MaxUpgradeHeaderBytes = 4096;
    private const int MaxConcurrentPendingUpgrades = 16;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly string _expectedOrigin;
    private readonly Func<string, string, string, WebSocket, CancellationToken, Task> _onAccepted;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed in DisposeAsync after accept loop finishes.")]
    private readonly CancellationTokenSource _lifetime;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed in DisposeAsync after accept loop finishes.")]
    private readonly SemaphoreSlim _upgradeGate = new(MaxConcurrentPendingUpgrades, MaxConcurrentPendingUpgrades);
    private readonly Task _acceptLoop;
    private int _disposed;

    public int Port { get; }

    private ConnectV3LocalLoopbackListener(
        TcpListener listener,
        int port,
        string expectedOrigin,
        Func<string, string, string, WebSocket, CancellationToken, Task> onAccepted,
        CancellationToken ct)
    {
        _listener = listener;
        Port = port;
        _expectedOrigin = expectedOrigin;
        _onAccepted = onAccepted;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _acceptLoop = AcceptLoopAsync();
    }

    public static ConnectV3LocalLoopbackListener? TryStart(
        string serverUrl,
        Func<string, string, string, WebSocket, CancellationToken, Task> onAccepted,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
            return null;
        var expectedOrigin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start(MaxConcurrentPendingUpgrades);
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return new ConnectV3LocalLoopbackListener(listener, port, expectedOrigin, onAccepted, ct);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            Log.Warn(() => $"[Link] Could not start loopback listener: {ex.Message}");
            listener.Dispose();
            return null;
        }
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
                _ = HandleClientAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Expected during shutdown.
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "NetworkStream/WebSocket ownership transfers cleanly or is disposed in catch/finally.")]
    [SuppressMessage("Usage", "IDISP007:Don't dispose injected", Justification = "AcceptLoopAsync transfers ownership of the accepted TcpClient to HandleClientAsync.")]
    private async Task HandleClientAsync(TcpClient client)
    {
        var acquired = false;
        NetworkStream? stream = null;
        WebSocket? ws = null;
        try
        {
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
            {
                client.Dispose();
                return;
            }
            if (!await _upgradeGate.WaitAsync(TimeSpan.FromSeconds(2), _lifetime.Token).ConfigureAwait(false))
            {
                client.Dispose();
                return;
            }
            acquired = true;
            client.NoDelay = true;
            stream = client.GetStream();

            using var upgradeTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            upgradeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var headerText = await ReadHttpHeaderAsync(stream, upgradeTimeout.Token).ConfigureAwait(false);
            if (headerText is null)
            {
                await WriteRejectAsync(stream, 400, "Bad Request", upgradeTimeout.Token).ConfigureAwait(false);
                return;
            }

            if (!TryParseUpgradeRequest(headerText, _expectedOrigin, out var scopeId, out var peerNodeId, out var connectionId, out var wsKey))
            {
                await WriteRejectAsync(stream, 403, "Forbidden", upgradeTimeout.Token).ConfigureAwait(false);
                return;
            }

            var acceptKey = ComputeWebSocketAccept(wsKey);
            var responseBytes = Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n");
            await stream.WriteAsync(responseBytes, upgradeTimeout.Token).ConfigureAwait(false);
            await stream.FlushAsync(upgradeTimeout.Token).ConfigureAwait(false);

            ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(15),
            });

            _upgradeGate.Release();
            acquired = false;

            await _onAccepted(scopeId, peerNodeId, connectionId, ws, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or WebSocketException)
        {
            // Normal disconnect or refused probe.
        }
        finally
        {
            if (acquired) _upgradeGate.Release();
            ws?.Dispose();
            stream?.Dispose();
            client.Dispose();
        }
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxUpgradeHeaderBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0) return null;
            total += read;
            var span = buffer.AsSpan(0, total);
            var endIdx = span.IndexOf("\r\n\r\n"u8);
            if (endIdx >= 0)
                return Encoding.ASCII.GetString(buffer, 0, endIdx);
        }
        return null;
    }

    private static async Task WriteRejectAsync(NetworkStream stream, int code, string reason, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"HTTP/1.1 {code} {reason}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"));
        try { await stream.WriteAsync(bytes, ct).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static bool TryParseUpgradeRequest(
        string headerText,
        string expectedOrigin,
        out string scopeId,
        out string peerNodeId,
        out string connectionId,
        out string wsKey)
    {
        scopeId = "";
        peerNodeId = "";
        connectionId = "";
        wsKey = "";

        var lines = headerText.Split("\r\n");
        if (lines.Length < 2) return false;

        var requestParts = lines[0].Split(' ');
        if (requestParts.Length != 3 || !string.Equals(requestParts[0], "GET", StringComparison.Ordinal))
            return false;

        var target = requestParts[1];
        var qIdx = target.IndexOf('?', StringComparison.Ordinal);
        if (qIdx < 0) return false;
        var path = target[..qIdx];
        if (!string.Equals(path, "/ws/connect-v3-local", StringComparison.Ordinal))
            return false;

        string? origin = null;
        string? upgrade = null;
        string? key = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            var val = lines[i][(colon + 1)..].Trim();
            if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = val.TrimEnd('/');
            else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) upgrade = val;
            else if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = val;
        }

        if (!string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(key) || key.Length > 64) return false;
        if (!string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase)) return false;

        var query = target[(qIdx + 1)..];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq]);
            var v = Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (k == "scopeId") scopeId = v;
            else if (k == "nodeId") peerNodeId = v;
            else if (k == "connectionId") connectionId = v;
        }

        if (scopeId.Length is < 8 or > 128 || peerNodeId.Length is < 8 or > 128 || connectionId.Length is < 16 or > 128)
            return false;

        wsKey = key;
        return true;
    }

    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "RFC 6455 Section 4.2.2 mandates SHA-1 for Sec-WebSocket-Accept handshake derivation.")]
    private static string ComputeWebSocketAccept(string key)
    {
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid));
        return Convert.ToBase64String(hash);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { _listener.Stop(); } catch (Exception) { }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
        _listener.Dispose();
        _upgradeGate.Dispose();
        _lifetime.Dispose();
    }
}

/// <summary>Thread-safe binary WebSocket frame transport matching ConnectWebRtcTransport's contract.</summary>
internal sealed class ConnectLoopbackTransport(WebSocket socket) : IAsyncDisposable
{
    private const int MaxFrameBytes = 128 * 1024;
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "Disposed in DisposeAsync.")]
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private int _disposed;

    public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (socket.State != WebSocketState.Open)
                throw new IOException("Loopback WebSocket is closed.");
            await socket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task ReceiveLoopAsync(Func<ReadOnlyMemory<byte>, Task> onFrame, CancellationToken ct)
    {
        var buffer = new byte[MaxFrameBytes];
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var offset = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (offset >= buffer.Length)
                    throw new InvalidDataException("Loopback Connect frame exceeds maximum size.");
                result = await socket.ReceiveAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                offset += result.Count;
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Binary && offset > 0)
            {
                var copy = new byte[offset];
                buffer.AsSpan(0, offset).CopyTo(copy);
                await onFrame(copy).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
        _sendGate.Dispose();
    }
}
