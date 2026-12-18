using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using Ai.Tlbx.Ade.Server.Services.Connect;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

internal static class DesktopSocket
{
    private const int MaxPeerMessageBytes = 4 * 1024 * 1024;

    internal static async Task HandleAsync(HttpContext context, AuthService auth, ConnectV3Service? link)
    {
        var identity = auth.AuthenticateRequestWithContext(context.Request);
        if (identity.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = 401;
            return;
        }

        var protocol = context.Request.Query["protocol"].ToString();
        var peerId = context.Request.Query["peer"].ToString();
        var rdp = protocol == "rdp";
        var viewport = rdp ? null : VncViewport.Parse(context.Request.Query);
        var supportedLocally = rdp
            ? OperatingSystem.IsWindows()
            : OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
        if ((!rdp && protocol != "vnc") || (peerId.Length == 0 && !supportedLocally))
        {
            context.Response.StatusCode = 400;
            return;
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("DesktopSocket");
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lease = auth.TrackWebSocketAuthentication(identity, socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var ct = lifetime.Token;
        var status = WebSocketCloseStatus.NormalClosure;
        var closeReason = "Desktop disconnected";
        try
        {
            if (peerId.Length != 0)
            {
                if (link is null) throw new InvalidOperationException("tlbx Link is not available.");
                await using var peer = await link.OpenPeerWebSocketAsync(peerId,
                    "/ws/desktop?protocol=" + protocol + viewport?.Query, null, ct);
                await DuplexAsync(lifetime, FromPeerAsync(peer, socket, ct), ToPeerAsync(socket, peer, ct));
            }
            else
            {
                using var client = new TcpClient { NoDelay = true };
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setup.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, rdp ? 3389 : 5900, setup.Token);
                }
                catch (SocketException ex)
                {
                    if (rdp) await DesktopRdp.TrySendErrorAsync(socket, 1, ex.ErrorCode, setup.Token);
                    throw;
                }
                using Stream stream = rdp
                    ? await DesktopRdp.OpenAsync(client.GetStream(), socket, setup.Token)
                    : client.GetStream();
                using var scaled = OperatingSystem.IsMacOS() && viewport is { } view
                    ? await MacVncSession.TryStartAsync(stream, socket, view, ct)
                    : null;
                if (scaled is not null)
                    await DuplexAsync(lifetime, scaled.FromServerAsync(ct), scaled.ToServerAsync(ct));
                else
                    await DuplexAsync(lifetime, FromStreamAsync(stream, socket, ct), ToStreamAsync(socket, stream, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (EndOfStreamException) when (socket.State == WebSocketState.CloseReceived) { }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or AuthenticationException
            or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException
            or System.Formats.Asn1.AsnContentException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            status = WebSocketCloseStatus.InternalServerError;
            closeReason = DescribeSafeError(ex, rdp, peerId.Length != 0);
            logger?.LogWarning(ex, "Desktop {Protocol} session failed (peer={HasPeer}): {Reason}",
                rdp ? "rdp" : "vnc", peerId.Length != 0, closeReason);
        }
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseOutputAsync(status, closeReason, timeout.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }
    }

    private static string DescribeSafeError(Exception ex, bool rdp, bool remotePeer) => ex switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
            rdp ? "RDP port 3389 refused (enable Remote Desktop on this PC)" : "VNC port 5900 refused",
        SocketException =>
            rdp ? "Could not reach local RDP port 3389" : "Could not reach local VNC port 5900",
        AuthenticationException =>
            "RDP TLS handshake failed (local listener certificate rejected)",
        TimeoutException or OperationCanceledException =>
            remotePeer ? "Remote peer desktop connection timed out" : "Local desktop handshake timed out",
        InvalidDataException ide when !string.IsNullOrWhiteSpace(ide.Message) && ide.Message.Length <= 110 =>
            ide.Message,
        InvalidOperationException ioe when remotePeer && !string.IsNullOrWhiteSpace(ioe.Message) && ioe.Message.Length <= 110 =>
            ioe.Message,
        _ => "Desktop disconnected"
    };

    private static async Task DuplexAsync(CancellationTokenSource lifetime, Task read, Task write)
    {
        await Task.WhenAny(read, write);
        await lifetime.CancelAsync();
        await Task.WhenAll(read, write);
    }

    private static async Task FromPeerAsync(ConnectOutgoingWebSocket peer, WebSocket socket, CancellationToken ct)
    {
        await foreach (var message in peer.Incoming.ReadAllAsync(ct))
        {
            await socket.SendAsync(message.Payload, WebSocketMessageType.Binary, true, ct);
            await peer.AcknowledgeAsync(ct);
        }
    }

    private static async Task ToPeerAsync(WebSocket socket, ConnectOutgoingWebSocket peer, CancellationToken ct)
    {
        while (true)
        {
            var payload = await ReadMessageAsync(socket, MaxPeerMessageBytes, ct);
            if (payload.Length == 0) return;
            await peer.SendAsync(payload, true, ct);
        }
    }

    internal static async Task<byte[]> ReadMessageAsync(WebSocket socket, int maxBytes, CancellationToken ct)
    {
        var chunk = new byte[Math.Min(32768, maxBytes)];
        using var stream = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(chunk.AsMemory(), ct);
            if (part.MessageType != WebSocketMessageType.Binary) return [];
            if (stream.Length + part.Count > maxBytes)
                throw new InvalidDataException("Desktop frame exceeded size limit.");
            if (part.Count > 0) stream.Write(chunk, 0, part.Count);
            if (part.EndOfMessage) return stream.ToArray();
        }
    }

    private static async Task FromStreamAsync(Stream stream, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[ConnectWebSocketRelay.DesktopChunkSize];
        while (await stream.ReadAsync(buffer, ct) is var count && count > 0)
            await socket.SendAsync(buffer.AsMemory(0, count), WebSocketMessageType.Binary, true, ct);
    }

    private static async Task ToStreamAsync(WebSocket socket, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[32768];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (part.MessageType != WebSocketMessageType.Binary) return;
            await stream.WriteAsync(buffer.AsMemory(0, part.Count), ct);
        }
    }
}
