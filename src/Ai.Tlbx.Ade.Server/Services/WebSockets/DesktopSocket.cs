using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using Ai.Tlbx.Ade.Server.Services.Connect;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

internal static class DesktopSocket
{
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
        if ((!rdp && protocol != "vnc") || (peerId.Length == 0 &&
            !(rdp ? OperatingSystem.IsWindows() : OperatingSystem.IsLinux())))
        {
            context.Response.StatusCode = 400;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lease = auth.TrackWebSocketAuthentication(identity, socket);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var ct = lifetime.Token;
        var status = WebSocketCloseStatus.NormalClosure;
        try
        {
            if (peerId.Length != 0)
            {
                if (link is null) throw new InvalidOperationException();
                await using var peer = await link.OpenPeerWebSocketAsync(peerId,
                    "/ws/desktop?protocol=" + protocol, null, ct);
                await DuplexAsync(lifetime, FromPeerAsync(peer, socket, ct), ToPeerAsync(socket, peer, ct));
            }
            else
            {
                using var client = new TcpClient { NoDelay = true };
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setup.CancelAfter(TimeSpan.FromSeconds(20));
                await client.ConnectAsync(IPAddress.Loopback, rdp ? 3389 : 5900, setup.Token);
                using Stream stream = rdp
                    ? await DesktopRdp.OpenAsync(client.GetStream(), socket, setup.Token)
                    : client.GetStream();
                await DuplexAsync(lifetime, FromStreamAsync(stream, socket, ct), ToStreamAsync(socket, stream, ct));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or AuthenticationException
            or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException
            or System.Formats.Asn1.AsnContentException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            status = WebSocketCloseStatus.InternalServerError;
        }
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseOutputAsync(status, "Desktop disconnected", timeout.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }
    }

    private static async Task DuplexAsync(CancellationTokenSource lifetime, Task read, Task write)
    {
        await Task.WhenAny(read, write);
        await lifetime.CancelAsync();
        await Task.WhenAll(read, write);
    }

    private static async Task FromPeerAsync(ConnectOutgoingWebSocket peer, WebSocket socket, CancellationToken ct)
    {
        await foreach (var message in peer.Incoming.ReadAllAsync(ct))
            await socket.SendAsync(message.Payload, WebSocketMessageType.Binary, true, ct);
    }

    private static async Task ToPeerAsync(WebSocket socket, ConnectOutgoingWebSocket peer, CancellationToken ct)
    {
        var buffer = new byte[65536];
        while (true)
        {
            var count = await ReadMessageAsync(socket, buffer, ct);
            if (count == 0) return;
            await peer.SendAsync(buffer.AsMemory(0, count), true, ct);
        }
    }

    internal static async Task<int> ReadMessageAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (part.MessageType != WebSocketMessageType.Binary) return 0;
            length += part.Count;
            if (part.EndOfMessage) return length;
        }
        throw new InvalidDataException();
    }

    private static async Task FromStreamAsync(Stream stream, WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[32768];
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
