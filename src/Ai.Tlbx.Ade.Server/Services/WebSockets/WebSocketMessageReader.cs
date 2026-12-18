using System.Net.WebSockets;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

internal static class WebSocketMessageReader
{
    // The returned slice is borrowed until the next receive. Even one WebSocket
    // frame can arrive in several reads, so fill the caller's buffer in place.
    internal static async ValueTask<(WebSocketMessageType Type, ReadOnlyMemory<byte> Payload)> ReadAsync(
        WebSocket socket, Memory<byte> buffer, int limit, CancellationToken ct)
    {
        var used = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer[used..], ct);
            if (part.MessageType == WebSocketMessageType.Close) return (part.MessageType, default);
            if (part.Count > limit - used) throw new InvalidDataException("WebSocket message exceeded size limit.");
            used += part.Count;
            if (part.EndOfMessage) return (part.MessageType, buffer[..used]);
            if (used < buffer.Length) continue;

            // A final empty fragment is valid even at the exact limit. Don't
            // retain an oversized clipboard message for the connection lifetime.
            var larger = GC.AllocateUninitializedArray<byte>(Math.Min(used * 2, limit + 1));
            buffer.Span.CopyTo(larger);
            buffer = larger;
        }
    }
}
