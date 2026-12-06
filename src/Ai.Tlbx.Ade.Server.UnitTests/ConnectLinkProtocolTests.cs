using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

/// <summary>Link protocol v2 vectors from connect.tlbx.ai docs/protocol-v2-vectors.json (browser reference implementation).</summary>
public sealed class ConnectLinkProtocolTests
{
    private const string Origin = "https://lnk.tlbx.ai";
    private const string DeviceId = "00112233445566778899aabbccddeeff";
    private const string RootKeyHex = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
    private const string RootKeyText = "tlbx-k2-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQ";
    private const string VaultToken = "Tj4CFU74zMdQdtlVcI2ecRESuIjfwPtW_q83AMlCrfE";
    private const string RecordIvHex = "a0a1a2a3a4a5a6a7a8a9aaab";
    private const string RecordPlaintext = "{\"name\":\"Test PC\"}";
    private const string Record = "oKGio6SlpqeoqaqrLwNKbbO_9ISPCoF2NWzrUz-vSjGjdhd3JUnSWkxAp0YfUg";
    private const string Transcript = "eyJraW5kIjoidGxieC1saW5rLXBlZXIiLCJ2ZXJzaW9uIjoyLCJjb25uZWN0aW9uSWQiOiJjb25uLTAxMjM0NTY3ODlhYmNkZWYiLCJkZXZpY2VJZCI6IjAwMTEyMjMzNDQ1NTY2Nzc4ODk5YWFiYmNjZGRlZWZmIiwibm9uY2UiOiJRRUZDUTBSRlJrZElTVXBMVEUxT1QxQlJVbE5VVlZaWFdGbGFXMXhkWGw4IiwiZXhwaXJlc0F0IjoxOTAwMDAwMDAwLCJicm93c2VyRmluZ2VycHJpbnQiOiJhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhIiwiaG9zdEZpbmdlcnByaW50IjoiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYiJ9";
    private const string BrowserNonceHex = "202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f";
    private const string HostProof = "F6M9pVWRMjGaCCkMdr2FWtbeJellPeb_qdeeiTCmIWY";
    private const string BrowserProof = "Ycarppx4L9-ZDcMGcqUFddf9LnuRyPUpd22pifjNY3Y";
    private const string ClientToHostHex = "3993623126bcf2401377ead6e1d047a1d89f7e17f36f703c7d81afe221603678";
    private const string HostToClientHex = "ed25ac5efce5bfd8c9d3fe501843b77edef428352412e44f327f155b44829603";
    private const string BulkHex = "78812fb5cee135f7a732f5d5902d5ff4c313f4de86cdfa029e4194e4d7e9bf2a";
    private static readonly byte[] Plaintext0 = Encoding.UTF8.GetBytes("hello");
    private static readonly byte[] Plaintext1 = Encoding.UTF8.GetBytes("world!");

    private static byte[] Root => Convert.FromHexString(RootKeyHex);
    private static byte[] Psk => ConnectLinkCrypto.TunnelKey(Root, Origin, DeviceId);

    [Fact]
    public void RootKeyTextVaultTokenAndRecordMatchReferenceVectors()
    {
        Assert.Equal(RootKeyText, ConnectLinkCrypto.FormatRootKey(Root));
        Assert.Equal(Root, ConnectLinkCrypto.ParseRootKey(RootKeyText));
        Assert.Equal(Origin, ConnectLinkCrypto.Origin("https://LNK.tlbx.ai:443/"));
        Assert.Equal(VaultToken, ConnectLinkCrypto.VaultToken(Root, Origin));
        var recordKey = ConnectLinkCrypto.RecordKey(Root, Origin, DeviceId);
        Assert.Equal(Record, ConnectLinkCrypto.EncryptRecord(recordKey, Origin, DeviceId, "Test PC", Convert.FromHexString(RecordIvHex)));

        var sealedRecord = ConnectLinkCrypto.Decode(Record);
        var plaintext = new byte[sealedRecord.Length - 12 - 16];
        using var aes = new AesGcm(recordKey, 16);
        aes.Decrypt(sealedRecord.AsSpan(0, 12), sealedRecord.AsSpan(12, plaintext.Length), sealedRecord.AsSpan(12 + plaintext.Length), plaintext,
            Encoding.UTF8.GetBytes($"tlbx-link/v2/record|{Origin}|{DeviceId}"));
        Assert.Equal(RecordPlaintext, Encoding.UTF8.GetString(plaintext));

        var random = ConnectLinkCrypto.EncryptRecord(recordKey, Origin, DeviceId, "Test PC");
        Assert.NotEqual(Record, random, StringComparer.Ordinal);
        Assert.Equal(sealedRecord.Length, ConnectLinkCrypto.Decode(random).Length);
    }

    [Fact]
    public void ProofsAndChannelKeysMatchReferenceVectors()
    {
        var transcript = ConnectLinkCrypto.Decode(Transcript);
        var nonce = Convert.FromHexString(BrowserNonceHex);
        Assert.Equal(HostProof, ConnectLinkCrypto.Encode(ConnectLinkCrypto.HostProof(Psk, transcript)));
        Assert.Equal(BrowserProof, ConnectLinkCrypto.Encode(ConnectLinkCrypto.BrowserProof(Psk, transcript, nonce)));
        var (clientToHost, hostToClient, bulk) = ConnectLinkCrypto.ChannelKeys(Psk, transcript, nonce);
        Assert.Equal(ClientToHostHex, Convert.ToHexStringLower(clientToHost));
        Assert.Equal(HostToClientHex, Convert.ToHexStringLower(hostToClient));
        Assert.Equal(BulkHex, Convert.ToHexStringLower(bulk));
    }

    [Theory]
    [InlineData(ClientToHostHex, "qR1OTmAebSmCwYsZfYi6LoluIfHW", "Vd4Qa4u2CHzvGlDylG6zaf_FhoGUGg")]
    [InlineData(HostToClientHex, "K-njac3GVnDfsXKrCLGldw_6250I", "5tPBIuinKCcE-JaQzvB23F8q50AR7w")]
    [InlineData(BulkHex, "5tniJt3rUVJXV7X90Dot2rIeZrC7", null)]
    public void FrameCiphersMatchReferenceVectorsWithPerKeyCounters(string keyHex, string first, string? second)
    {
        using var seal = new ConnectFrameCipher(Convert.FromHexString(keyHex));
        using var open = new ConnectFrameCipher(Convert.FromHexString(keyHex));
        Assert.Equal(first, ConnectLinkCrypto.Encode(seal.Seal(Plaintext0)));
        Assert.Equal(Plaintext0, open.Open(ConnectLinkCrypto.Decode(first)));
        if (second is null) return;
        Assert.Equal(second, ConnectLinkCrypto.Encode(seal.Seal(Plaintext1)));
        Assert.Equal(Plaintext1, open.Open(ConnectLinkCrypto.Decode(second)));
    }

    [Fact]
    public void FrameCipherRejectsTamperingReorderingAndReplay()
    {
        var key = Convert.FromHexString(ClientToHostHex);
        var tampered = ConnectLinkCrypto.Decode("qR1OTmAebSmCwYsZfYi6LoluIfHW");
        tampered[0] ^= 1;
        using (var open = new ConnectFrameCipher(key)) Assert.Throws<InvalidDataException>(() => open.Open(tampered));
        using (var open = new ConnectFrameCipher(key)) Assert.Throws<InvalidDataException>(() => open.Open(ConnectLinkCrypto.Decode("Vd4Qa4u2CHzvGlDylG6zaf_FhoGUGg")));
        using (var open = new ConnectFrameCipher(key))
        {
            var first = ConnectLinkCrypto.Decode("qR1OTmAebSmCwYsZfYi6LoluIfHW");
            open.Open(first);
            Assert.Throws<InvalidDataException>(() => open.Open(first));
        }
        using (var open = new ConnectFrameCipher(Convert.FromHexString(HostToClientHex)))
            Assert.Throws<InvalidDataException>(() => open.Open(ConnectLinkCrypto.Decode("qR1OTmAebSmCwYsZfYi6LoluIfHW")));
    }

    [Theory]
    [InlineData("tlbx-k2-aaaqe-ayeau-daoca-jbifq-ydiob-4ibce-qtcqk-rmfyy-denbw-ha5dy-pslkq")]
    [InlineData("TLBX-K2-AAAQEAYEAUDAOCAJBIFQYDIOB4IBCEQTCQKRMFYYDENBWHA5DYPSLKQ")]
    [InlineData("  tlbx-k2- AAAQE AYEAU\tDAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQ \r\n")]
    [InlineData("tlbx-k2-AAAQE--AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSL-KQ")]
    public void RootKeyParsingIgnoresCaseWhitespaceAndDashes(string text) =>
        Assert.Equal(Root, ConnectLinkCrypto.ParseRootKey(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tlbx-k1-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQ")]
    [InlineData("AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQ")]
    [InlineData("tlbx-k2-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKA")]
    [InlineData("tlbx-k2-BAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQ")]
    [InlineData("tlbx-k2-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLK")]
    [InlineData("tlbx-k2-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLKQA")]
    [InlineData("tlbx-k2-AAAQE-AYEAU-DAOCA-JBIFQ-YDIOB-4IBCE-QTCQK-RMFYY-DENBW-HA5DY-PSLK1")]
    public void RootKeyParsingRejectsWrongPrefixLengthCharactersAndChecksum(string? text) =>
        Assert.Throws<InvalidDataException>(() => ConnectLinkCrypto.ParseRootKey(text));

    [Fact]
    public void GeneratedRootKeysRoundTripThroughTheirTextForm()
    {
        var root = RandomNumberGenerator.GetBytes(32);
        var text = ConnectLinkCrypto.FormatRootKey(root);
        Assert.Matches("^tlbx-k2-([A-Z2-7]{5}-){10}[A-Z2-7]{5}$", text);
        Assert.Equal(root, ConnectLinkCrypto.ParseRootKey(text.ToLowerInvariant()));
    }

    [Fact]
    public void HostHandshakeInteroperatesWithIndependentBrowserComputation()
    {
        var psk = Psk;
        using var peer = new ConnectPeerAuthentication(new ConnectDeviceConfiguration(Origin, "Test PC", DeviceId, new string('a', 64), ConnectLinkCrypto.Encode(psk)), "conn-0123456789abcdef");
        peer.SetOffer(ConnectKeySecurityTests.Sdp('a')); peer.SetAnswer(ConnectKeySecurityTests.Sdp('b'));
        // Before authentication only the plaintext challenge may leave and the bulk channel is closed.
        Assert.Equal(Plaintext0, peer.SealOutgoing(Plaintext0).ToArray());
        Assert.Throws<InvalidOperationException>(() => peer.SealBulk(Plaintext0));
        var challenge = peer.CreateChallenge();
        var transcript = ConnectLinkCrypto.Decode(challenge.Data!);
        Assert.True(CryptographicOperations.FixedTimeEquals(ConnectLinkCrypto.HostProof(psk, transcript), ConnectLinkCrypto.Decode(challenge.Signature!)));
        var nonce = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(Plaintext0, peer.OpenIncoming(Plaintext0).ToArray());
        peer.AcceptProof(ConnectKeySecurityTests.Prove(psk, challenge.Data!, nonce));
        Assert.True(peer.Authenticated);

        var (clientToHost, hostToClient, bulk) = ConnectLinkCrypto.ChannelKeys(psk, transcript, nonce);
        using var browserSend = new ConnectFrameCipher(clientToHost);
        using var browserReceive = new ConnectFrameCipher(hostToClient);
        using var browserBulk = new ConnectFrameCipher(bulk);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(Plaintext0, browserReceive.Open(peer.SealOutgoing(Plaintext0).Span));
            Assert.Equal(Plaintext1, peer.OpenIncoming(browserSend.Seal(Plaintext1)).ToArray());
            Assert.Equal(Plaintext1, browserBulk.Open(peer.SealBulk(Plaintext1).Span));
        }
        var forged = browserSend.Seal(Plaintext0); forged[^1] ^= 0x80;
        Assert.Throws<InvalidDataException>(() => peer.OpenIncoming(forged));
    }
}
