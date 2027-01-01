using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

// IronRDP's RDCleanPath v1 uses explicit context tags. Local connections target 127.0.0.1:3389
// only; neither destination nor proxy credentials can redirect the TCP target.
internal static class DesktopRdp
{
    private const int Version = 3390;
    private const int GeneralErrorCode = 1;
    private const int NegotiationErrorCode = 3;
    private static Asn1Tag Tag(int number) => new(TagClass.ContextSpecific, number, true);

    internal static async Task<SslStream> OpenAsync(Stream network, WebSocket socket, CancellationToken ct)
    {
        var (type, request) = await WebSocketMessageReader.ReadAsync(socket, new byte[32768], 64 * 1024, ct);
        if (type != WebSocketMessageType.Binary || request.IsEmpty)
            throw new InvalidDataException("Empty RDCleanPath negotiation request.");

        var negotiation = ReadNegotiation(request);
        await network.WriteAsync(negotiation, ct);

        var header = new byte[4];
        await network.ReadExactlyAsync(header, ct);
        var size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (header[0] != 3 || header[1] != 0 || size is < 19 or > 260)
            throw new InvalidDataException("Invalid X.224 Connection Confirm from local RDP listener.");
        var confirm = new byte[size];
        header.CopyTo(confirm, 0);
        await network.ReadExactlyAsync(confirm.AsMemory(4), ct);
        if (confirm[5] != 0xd0)
            throw new InvalidDataException("Unexpected X.224 PDU type from local RDP listener.");

        if (confirm[11] == 3)
        {
            var failureCode = BinaryPrimitives.ReadUInt32LittleEndian(confirm.AsSpan(15));
            await TrySendErrorAsync(socket, NegotiationErrorCode, null, ct);
            throw new InvalidDataException($"Remote Desktop rejected negotiation (code {failureCode}).");
        }

        // Accept TLS (1), CredSSP/NLA (2), or CredSSP/NLA with Early User Auth (8).
        var selectedProtocol = BinaryPrimitives.ReadUInt32LittleEndian(confirm.AsSpan(15));
        if (confirm[11] != 2 || selectedProtocol is not (1 or 2 or 8))
        {
            await TrySendErrorAsync(socket, NegotiationErrorCode, null, ct);
            throw new InvalidDataException($"Remote Desktop selected unsupported security protocol ({selectedProtocol}).");
        }

        var tls = new SslStream(network, false, (_, certificate, _, errors) =>
            certificate is not null && (errors == SslPolicyErrors.None || IsLocalRdpCertificate(certificate)));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Environment.MachineName
            }, ct);
            var reply = WriteResponse(confirm, tls.RemoteCertificate!.GetRawCertData());
            await socket.SendAsync(reply, WebSocketMessageType.Binary, true, ct);
            return tls;
        }
        catch (AuthenticationException)
        {
            await TrySendErrorAsync(socket, GeneralErrorCode, null, ct);
            await tls.DisposeAsync();
            throw;
        }
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
    }

    internal static bool IsLocalRdpCertificate(X509Certificate certificate)
    {
        var raw = certificate.GetRawCertData();
        // Windows normally stores the self-signed RDP listener certificate in LocalMachine\Remote Desktop,
        // or a custom RDP certificate in LocalMachine\My.
        if (ContainsCertificateInStore("Remote Desktop", StoreLocation.LocalMachine, raw))
            return true;
        if (ContainsCertificateInStore(StoreName.My.ToString(), StoreLocation.LocalMachine, raw))
            return true;
        return false;
    }

    private static bool ContainsCertificateInStore(string storeName, StoreLocation location, byte[] rawCertData)
    {
        try
        {
            using var store = new X509Store(storeName, location);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var certificates = store.Certificates;
            try
            {
                var now = DateTime.Now;
                return certificates.Any(item =>
                    item.RawData.AsSpan().SequenceEqual(rawCertData)
                    && item.NotBefore <= now
                    && item.NotAfter >= now);
            }
            finally
            {
                foreach (var item in certificates) item.Dispose();
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static byte[] ReadNegotiation(ReadOnlyMemory<byte> data)
    {
        var reader = new AsnReader(data, AsnEncodingRules.DER);
        var fields = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        if (fields.ReadSequence(Tag(0)).ReadInteger() != Version)
            throw new InvalidDataException("Unsupported RDCleanPath version.");
        foreach (var tag in new[] { 2, 3, 4, 5 })
        {
            if (fields.HasData && fields.PeekTag() == Tag(tag)) fields.ReadEncodedValue();
        }
        var packet = fields.ReadSequence(Tag(6)).ReadOctetString();
        while (fields.HasData)
        {
            fields.ReadEncodedValue();
        }
        if (packet.Length is < 19 or > 260 || packet[0] != 3 || packet[1] != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)) != packet.Length ||
            packet[4] != packet.Length - 5 || packet[5] != 0xe0)
            throw new InvalidDataException("Invalid X.224 Connection Request payload.");
        return packet;
    }

    internal static byte[] WriteResponse(byte[] confirm, byte[] certificate, string serverAddress = "127.0.0.1:3389")
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger(Version);
            using (writer.PushSequence(Tag(6))) writer.WriteOctetString(confirm);
            using (writer.PushSequence(Tag(7)))
            using (writer.PushSequence()) writer.WriteOctetString(certificate);
            using (writer.PushSequence(Tag(9)))
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, serverAddress);
        }
        return writer.Encode();
    }

    internal static byte[] WriteErrorResponse(int errorCode, int? wsaErrorCode = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger(Version);
            using (writer.PushSequence(Tag(1)))
            using (writer.PushSequence())
            {
                using (writer.PushSequence(Tag(0))) writer.WriteInteger(errorCode);
                if (wsaErrorCode.HasValue)
                {
                    using (writer.PushSequence(Tag(2))) writer.WriteInteger(wsaErrorCode.Value);
                }
            }
        }
        return writer.Encode();
    }

    internal static async Task TrySendErrorAsync(WebSocket socket, int errorCode, int? wsaErrorCode, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return;
        try
        {
            var payload = WriteErrorResponse(errorCode, wsaErrorCode);
            await socket.SendAsync(payload, WebSocketMessageType.Binary, true, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            // Best-effort error PDU before closing socket.
        }
    }
}
