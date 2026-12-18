using System.Formats.Asn1;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Services.WebSockets;

public sealed class DesktopRdpTests
{
    private static readonly byte[] SampleX224Request =
    [
        0x03, 0x00, 0x00, 0x13,
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x01, 0x00, 0x08, 0x00,
        0x0B, 0x00, 0x00, 0x00
    ];

    private static Asn1Tag Tag(int number) => new(TagClass.ContextSpecific, number, true);

    [Fact]
    public void ReadNegotiation_AcceptsOptionalTagsIncludingPreconnectionBlob()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Tag(0))) writer.WriteInteger(3390);
            using (writer.PushSequence(Tag(2))) writer.WriteCharacterString(UniversalTagNumber.UTF8String, "127.0.0.1:3389");
            using (writer.PushSequence(Tag(3))) writer.WriteCharacterString(UniversalTagNumber.UTF8String, "tlbx");
            using (writer.PushSequence(Tag(5))) writer.WriteCharacterString(UniversalTagNumber.UTF8String, "pcb");
            using (writer.PushSequence(Tag(6))) writer.WriteOctetString(SampleX224Request);
        }

        var packet = DesktopRdp.ReadNegotiation(writer.Encode());

        Assert.Equal(SampleX224Request, packet);
    }

    [Fact]
    public void WriteErrorResponse_EncodesValidRdCleanPathErrorPdu()
    {
        var bytes = DesktopRdp.WriteErrorResponse(errorCode: 1, wsaErrorCode: 10061);

        var reader = new AsnReader(bytes, AsnEncodingRules.DER);
        var root = reader.ReadSequence();
        Assert.Equal(3390, root.ReadSequence(Tag(0)).ReadInteger());
        var errSeq = root.ReadSequence(Tag(1)).ReadSequence();
        Assert.Equal(1, errSeq.ReadSequence(Tag(0)).ReadInteger());
        Assert.Equal(10061, errSeq.ReadSequence(Tag(2)).ReadInteger());
        errSeq.ThrowIfNotEmpty();
        root.ThrowIfNotEmpty();
        reader.ThrowIfNotEmpty();
    }

    [Fact]
    public void WriteResponse_EncodesConfirmCertificateAndServerAddr()
    {
        byte[] confirm = [0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0, 0, 0x12, 0x34, 0, 0x02, 0, 0x08, 0, 0x08, 0, 0, 0];
        byte[] cert = [0x30, 0x82, 0x01, 0x02];

        var bytes = DesktopRdp.WriteResponse(confirm, cert);

        var reader = new AsnReader(bytes, AsnEncodingRules.DER);
        var root = reader.ReadSequence();
        Assert.Equal(3390, root.ReadSequence(Tag(0)).ReadInteger());
        Assert.Equal(confirm, root.ReadSequence(Tag(6)).ReadOctetString());
        var chain = root.ReadSequence(Tag(7)).ReadSequence();
        Assert.Equal(cert, chain.ReadOctetString());
        Assert.Equal("127.0.0.1:3389", root.ReadSequence(Tag(9)).ReadCharacterString(UniversalTagNumber.UTF8String));
    }
}
