using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;

namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

// IronRDP's RDCleanPath v1 uses explicit context tags. Only ordinary local NLA sessions
// are supported. Neither destination nor proxy credentials can change the TCP target.
internal static class DesktopRdp
{
    private const int Version = 3390;
    private static Asn1Tag Tag(int number) => new(TagClass.ContextSpecific, number, true);

    internal static async Task<SslStream> OpenAsync(Stream network, WebSocket socket, CancellationToken ct)
    {
        var request = new byte[8192];
        var length = await DesktopSocket.ReadMessageAsync(socket, request, ct);
        var negotiation = ReadNegotiation(request.AsMemory(0, length));
        await network.WriteAsync(negotiation, ct);

        var header = new byte[4];
        await network.ReadExactlyAsync(header, ct);
        var size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
        if (header[0] != 3 || header[1] != 0 || size is < 19 or > 260) throw new InvalidDataException();
        var confirm = new byte[size];
        header.CopyTo(confirm, 0);
        await network.ReadExactlyAsync(confirm.AsMemory(4), ct);
        if (confirm[5] != 0xd0 || confirm[11] != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(confirm.AsSpan(15)) is not (2 or 8))
            throw new InvalidDataException("Remote Desktop requires NLA.");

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
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
    }

    private static bool IsLocalRdpCertificate(X509Certificate certificate)
    {
        // Windows normally generates a self-signed certificate for this listener.
        using var store = new X509Store("Remote Desktop", StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificates = store.Certificates;
        try
        {
            return certificates.Any(item => item.RawData.AsSpan().SequenceEqual(certificate.GetRawCertData())
                && item.NotBefore <= DateTime.Now && item.NotAfter >= DateTime.Now);
        }
        finally
        {
            foreach (var item in certificates) item.Dispose();
        }
    }

    private static byte[] ReadNegotiation(ReadOnlyMemory<byte> data)
    {
        var reader = new AsnReader(data, AsnEncodingRules.DER);
        var fields = reader.ReadSequence();
        reader.ThrowIfNotEmpty();
        if (fields.ReadSequence(Tag(0)).ReadInteger() != Version) throw new InvalidDataException();
        foreach (var tag in new[] { 2, 3, 4 })
        {
            if (fields.HasData && fields.PeekTag() == Tag(tag)) fields.ReadEncodedValue();
        }
        var packet = fields.ReadSequence(Tag(6)).ReadOctetString();
        fields.ThrowIfNotEmpty();
        if (packet.Length is < 19 or > 260 || packet[0] != 3 || packet[1] != 0 ||
            BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2)) != packet.Length ||
            packet[4] != packet.Length - 5 || packet[5] != 0xe0)
            throw new InvalidDataException();
        return packet;
    }

    private static byte[] WriteResponse(byte[] confirm, byte[] certificate)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger(Version);
            using (writer.PushSequence(Tag(6))) writer.WriteOctetString(confirm);
            using (writer.PushSequence(Tag(7)))
            using (writer.PushSequence()) writer.WriteOctetString(certificate);
            using (writer.PushSequence(Tag(9)))
                writer.WriteCharacterString(UniversalTagNumber.UTF8String, "127.0.0.1:3389");
        }
        return writer.Encode();
    }
}
