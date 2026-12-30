using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ConnectV3ProtocolTests
{
    internal sealed class PeerPair : IDisposable
    {
        private readonly ECDsa _initiatorKey;
        private readonly ECDsa _responderKey;
        public ConnectV3PeerAuthentication Initiator { get; }
        public ConnectV3PeerAuthentication Responder { get; }

        public PeerPair(bool authenticated)
        {
            const string origin = "https://lnk.tlbx.ai";
            var (_, scopePub) = ConnectV3Crypto.GenerateP256KeyPair();
            var scopeId = ConnectV3Crypto.ComputeScopeId(origin, scopePub);
            var (initPriv, initPub) = ConnectV3Crypto.GenerateP256KeyPair();
            var (respPriv, respPub) = ConnectV3Crypto.GenerateP256KeyPair();
            var initId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, initPub);
            var respId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, respPub);
            _initiatorKey = ConnectV3Crypto.ImportP256Private(initPriv, initPub);
            _responderKey = ConnectV3Crypto.ImportP256Private(respPriv, respPub);
            var offerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AA", 32)) + "\r\n";
            var answerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("BB", 32)) + "\r\n";
            var metaKey = RandomNumberGenerator.GetBytes(32);
            var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, origin, scopeId);
            Responder = new ConnectV3PeerAuthentication(scopeId, "conn-test", respId, initId, initPub, scopePqPsk, _responderKey, isInitiator: false);
            Initiator = new ConnectV3PeerAuthentication(scopeId, "conn-test", initId, respId, respPub, scopePqPsk, _initiatorKey, isInitiator: true);
            Responder.SetOffer(offerSdp);
            Responder.SetAnswer(answerSdp);
            Initiator.SetOffer(offerSdp);
            Initiator.SetAnswer(answerSdp);
            if (authenticated)
                Responder.AcceptProof(Initiator.VerifyChallengeAndCreateProof(Responder.CreateChallenge()));
        }

        public void Dispose()
        {
            Initiator.Dispose();
            Responder.Dispose();
            _initiatorKey.Dispose();
            _responderKey.Dispose();
        }
    }

    [Fact]
    public void MutualEcdsaEcdhHandshakeAndFrameEncryptionRoundTrip()
    {
        const string origin = "https://lnk.tlbx.ai";
        var (_, scopePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var scopeId = ConnectV3Crypto.ComputeScopeId(origin, scopePub);

        var (initPriv, initPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var (respPriv, respPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var initId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, initPub);
        var respId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, respPub);

        using var initKey = ConnectV3Crypto.ImportP256Private(initPriv, initPub);
        using var respKey = ConnectV3Crypto.ImportP256Private(respPriv, respPub);

        var offerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AA", 32)) + "\r\n";
        var answerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("BB", 32)) + "\r\n";

        var metaKey = RandomNumberGenerator.GetBytes(32);
        var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, origin, scopeId);
        using var responder = new ConnectV3PeerAuthentication(scopeId, "conn-1", respId, initId, initPub, scopePqPsk, respKey, isInitiator: false);
        using var initiator = new ConnectV3PeerAuthentication(scopeId, "conn-1", initId, respId, respPub, scopePqPsk, initKey, isInitiator: true);

        responder.SetOffer(offerSdp);
        responder.SetAnswer(answerSdp);
        initiator.SetOffer(offerSdp);
        initiator.SetAnswer(answerSdp);

        var challenge = responder.CreateChallenge();
        var proof = initiator.VerifyChallengeAndCreateProof(challenge);
        responder.AcceptProof(proof);

        Assert.True(initiator.Authenticated);
        Assert.True(responder.Authenticated);

        // Initiator -> Responder encrypted frame
        var c2hPlain = Encoding.UTF8.GetBytes("hello-responder");
        var c2hSealed = initiator.SealOutgoing(c2hPlain);
        var c2hOpened = responder.OpenIncoming(c2hSealed);
        Assert.Equal(c2hPlain, c2hOpened.ToArray());

        // Responder -> Initiator encrypted frame
        var h2cPlain = Encoding.UTF8.GetBytes("hello-initiator");
        var h2cSealed = responder.SealOutgoing(h2cPlain);
        var h2cOpened = initiator.OpenIncoming(h2cSealed);
        Assert.Equal(h2cPlain, h2cOpened.ToArray());

        // Responder -> Initiator bulk channel
        var bulkPlain = Encoding.UTF8.GetBytes("bulk-terminal-stream");
        var bulkSealed = responder.SealBulk(bulkPlain);
        var bulkOpened = initiator.OpenBulk(bulkSealed);
        Assert.Equal(bulkPlain, bulkOpened.ToArray());

        var expectedKem = ConnectV3Crypto.IsMlKem1024Supported ? "ML-KEM-1024+P-256" : "P-256";
        Assert.Equal(expectedKem, initiator.NegotiatedKem);
        Assert.Equal(expectedKem, responder.NegotiatedKem);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void BestMatchHandshakeFallsBackCleanlyToClassicP256WhenEitherPeerLacksMlKem(
        bool responderMlKem, bool initiatorMlKem)
    {
        const string origin = "https://lnk.tlbx.ai";
        var (_, scopePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var scopeId = ConnectV3Crypto.ComputeScopeId(origin, scopePub);
        var (initPriv, initPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var (respPriv, respPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var initId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, initPub);
        var respId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, respPub);
        using var initKey = ConnectV3Crypto.ImportP256Private(initPriv, initPub);
        using var respKey = ConnectV3Crypto.ImportP256Private(respPriv, respPub);
        var offerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("AA", 32)) + "\r\n";
        var answerSdp = "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("BB", 32)) + "\r\n";
        var scopePqPsk = ConnectV3Crypto.DeriveScopePqPsk(RandomNumberGenerator.GetBytes(32), origin, scopeId);

        using var responder = new ConnectV3PeerAuthentication(scopeId, "conn-fb", respId, initId, initPub, scopePqPsk, respKey, isInitiator: false, allowMlKem: responderMlKem);
        using var initiator = new ConnectV3PeerAuthentication(scopeId, "conn-fb", initId, respId, respPub, scopePqPsk, initKey, isInitiator: true, allowMlKem: initiatorMlKem);
        responder.SetOffer(offerSdp);
        responder.SetAnswer(answerSdp);
        initiator.SetOffer(offerSdp);
        initiator.SetAnswer(answerSdp);

        var proof = initiator.VerifyChallengeAndCreateProof(responder.CreateChallenge());
        responder.AcceptProof(proof);

        Assert.Equal("P-256", initiator.NegotiatedKem);
        Assert.Equal("P-256", responder.NegotiatedKem);

        var msg = Encoding.UTF8.GetBytes("classic-fallback-ok");
        Assert.Equal(msg, responder.OpenIncoming(initiator.SealOutgoing(msg)).ToArray());
    }

    [Fact]
    public void TwoStepCertificateChainAndRevocationVerifyCryptographically()
    {
        const string origin = "https://lnk.tlbx.ai";
        var (adminPriv, adminPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var (invitePriv, invitePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var (_, nodePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var scopeId = ConnectV3Crypto.ComputeScopeId(origin, adminPub);
        var nodeId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, nodePub);
        var inviteId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var adminKey = ConnectV3Crypto.ImportP256Private(adminPriv, adminPub);
        using var inviteKey = ConnectV3Crypto.ImportP256Private(invitePriv, invitePub);

        var grantBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ConnectV3InviteGrant(3, origin, scopeId, inviteId, ConnectLinkCrypto.Encode(invitePub), "box", now + 600),
            ConnectV3JsonContext.Default.ConnectV3InviteGrant);
        var grantSig = ConnectV3Crypto.SignDomain(adminKey, "tlbx-link/v3/invite|", grantBytes);

        var nodePubB64 = ConnectLinkCrypto.Encode(nodePub);
        var joinBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ConnectV3JoinProof(3, origin, scopeId, inviteId, nodeId, nodePubB64, "box", now),
            ConnectV3JsonContext.Default.ConnectV3JoinProof);
        var joinSig = ConnectV3Crypto.SignDomain(inviteKey, "tlbx-link/v3/join|", joinBytes);

        Assert.True(ConnectV3Crypto.VerifyPeerCertificateChain(
            origin, scopeId, adminPub, nodeId, "box", nodePubB64,
            ConnectLinkCrypto.Encode(grantBytes), ConnectLinkCrypto.Encode(grantSig),
            ConnectLinkCrypto.Encode(joinBytes), ConnectLinkCrypto.Encode(joinSig)));

        // Tampering with kind must fail verification
        Assert.False(ConnectV3Crypto.VerifyPeerCertificateChain(
            origin, scopeId, adminPub, nodeId, "browser", nodePubB64,
            ConnectLinkCrypto.Encode(grantBytes), ConnectLinkCrypto.Encode(grantSig),
            ConnectLinkCrypto.Encode(joinBytes), ConnectLinkCrypto.Encode(joinSig)));

        // Signed revocation verifies and exposes revoked node IDs
        var revBytes = JsonSerializer.SerializeToUtf8Bytes(
            new ConnectV3RevocationState(3, origin, scopeId, 1, [nodeId], now),
            ConnectV3JsonContext.Default.ConnectV3RevocationState);
        var revSig = ConnectV3Crypto.SignDomain(adminKey, "tlbx-link/v3/revocation|", revBytes);
        var verified = ConnectV3Crypto.VerifyRevocationState(
            origin, scopeId, adminPub, ConnectLinkCrypto.Encode(revBytes), ConnectLinkCrypto.Encode(revSig));
        Assert.NotNull(verified);
        Assert.Equal(1, verified!.Epoch);
        Assert.Contains(nodeId, verified.RevokedNodeIds, StringComparer.Ordinal);
    }

    [Fact]
    public async Task LocalLoopbackListener_EnforcesOriginAndCompletesMutualE2eeHandshake()
    {
        const string origin = "https://lnk.tlbx.ai";
        var (_, scopePub) = ConnectV3Crypto.GenerateP256KeyPair();
        var scopeId = ConnectV3Crypto.ComputeScopeId(origin, scopePub);
        var (initPriv, initPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var (respPriv, respPub) = ConnectV3Crypto.GenerateP256KeyPair();
        var initId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, initPub);
        var respId = ConnectV3Crypto.ComputeNodeId(origin, scopeId, respPub);
        var metaKey = RandomNumberGenerator.GetBytes(32);
        var psk = ConnectV3Crypto.DeriveScopePqPsk(metaKey, origin, scopeId);
        var connId = Guid.NewGuid().ToString("D");

        using var initKey = ConnectV3Crypto.ImportP256Private(initPriv, initPub);
        using var respKey = ConnectV3Crypto.ImportP256Private(respPriv, respPub);
        using var initAuth = new ConnectV3PeerAuthentication(scopeId, connId, initId, respId, respPub, psk, initKey, isInitiator: true);
        using var respAuth = new ConnectV3PeerAuthentication(scopeId, connId, respId, initId, initPub, psk, respKey, isInitiator: false);
        initAuth.SetLoopbackTransport();
        respAuth.SetLoopbackTransport();

        var receivedPlaintext = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var listener = ConnectV3LocalLoopbackListener.TryStart(
            origin,
            async (acceptedScope, acceptedPeer, acceptedConn, serverWs, ct) =>
            {
                Assert.Equal(scopeId, acceptedScope);
                Assert.Equal(initId, acceptedPeer);
                Assert.Equal(connId, acceptedConn);
                await using var transport = new ConnectLoopbackTransport(serverWs);
                var serverFrames = new ConnectFrames();
                var challenge = respAuth.CreateChallenge();
                var challengeJson = JsonSerializer.SerializeToUtf8Bytes(challenge, ConnectJsonContext.Default.ConnectEnvelope);
                await transport.SendAsync(serverFrames.Encode(challengeJson).Single(), ct);
                await transport.ReceiveLoopAsync(frame =>
                {
                    var plain = respAuth.OpenIncoming(frame);
                    if (!respAuth.Authenticated)
                    {
                        var assembled = serverFrames.ReceiveFrame(plain.Span);
                        Assert.NotNull(assembled);
                        var proof = JsonSerializer.Deserialize(assembled.Value.Payload, ConnectJsonContext.Default.ConnectEnvelope)!;
                        respAuth.AcceptProof(proof);
                    }
                    else
                    {
                        receivedPlaintext.TrySetResult(Encoding.UTF8.GetString(plain.Span));
                    }
                    return Task.CompletedTask;
                }, ct);
            },
            CancellationToken.None);

        Assert.NotNull(listener);
        Assert.InRange(listener!.Port, 1024, 65535);

        var wsUri = new Uri(string.Create(
            CultureInfo.InvariantCulture,
            $"ws://127.0.0.1:{listener.Port}/ws/connect-v3-local?scopeId={scopeId}&nodeId={initId}&connectionId={connId}"));
        var ct = TestContext.Current.CancellationToken;

        // Untrusted origin must be rejected before WebSocket upgrade.
        using (var badWs = new ClientWebSocket())
        {
            badWs.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAsync<WebSocketException>(() => badWs.ConnectAsync(wsUri, ct));
        }

        // Trusted Link origin upgrades cleanly and completes mutual E2EE authentication + encrypted frame transfer.
        using var clientWs = new ClientWebSocket();
        clientWs.Options.SetRequestHeader("Origin", origin);
        await clientWs.ConnectAsync(wsUri, ct);

        var clientFrames = new ConnectFrames();
        var buf = new byte[16384];
        var res = await clientWs.ReceiveAsync(buf, ct);
        var challengeFrame = clientFrames.ReceiveFrame(buf.AsSpan(0, res.Count));
        Assert.NotNull(challengeFrame);
        var challengeEnv = JsonSerializer.Deserialize(challengeFrame.Value.Payload, ConnectJsonContext.Default.ConnectEnvelope)!;
        var proofEnv = initAuth.VerifyChallengeAndCreateProof(challengeEnv);
        var proofFrame = clientFrames.Encode(JsonSerializer.SerializeToUtf8Bytes(proofEnv, ConnectJsonContext.Default.ConnectEnvelope)).Single();
        await clientWs.SendAsync(proofFrame, WebSocketMessageType.Binary, true, ct);

        var sealedMsg = initAuth.SealOutgoing(Encoding.UTF8.GetBytes("hello-loopback-e2ee"));
        await clientWs.SendAsync(sealedMsg, WebSocketMessageType.Binary, true, ct);

        var decrypted = await receivedPlaintext.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("hello-loopback-e2ee", decrypted);
        Assert.True(respAuth.Authenticated);
    }

    [Fact]
    public void AdmissionGateEvictsStaleUnauthenticatedHandshakeForSamePeerInsteadOfLeakingSlots()
    {
        var gate = new ConnectV3IncomingAdmissionGate(
            maxTotalTunnels: 16,
            maxTunnelsPerPeer: 3,
            maxUnauthenticatedPerPeer: 1,
            maxStartsPerPeerInWindow: 8,
            rateLimitWindow: TimeSpan.FromSeconds(10));
        var now = DateTimeOffset.UtcNow;

        Assert.True(gate.TryReserve("peer-a", "conn-1", now, out var evict1, out _));
        Assert.Empty(evict1);
        Assert.Equal(1, gate.ReservedCount);

        // Same peer reconnects before conn-1 finishes auth: conn-1 must be evicted immediately.
        Assert.True(gate.TryReserve("peer-a", "conn-2", now.AddMilliseconds(200), out var evict2, out _));
        Assert.Equal(["conn-1"], evict2);
        Assert.Equal(1, gate.ReservedCount);

        // Even after several rapid retries, peer-a still holds at most 1 unauthenticated slot.
        Assert.True(gate.TryReserve("peer-a", "conn-3", now.AddMilliseconds(400), out var evict3, out _));
        Assert.Equal(["conn-2"], evict3);
        Assert.Equal(1, gate.ReservedCount);
    }

    [Fact]
    public void AdmissionGatePerPeerCapProtectsGlobalSlotsForOtherPeers()
    {
        var gate = new ConnectV3IncomingAdmissionGate(
            maxTotalTunnels: 6,
            maxTunnelsPerPeer: 3,
            maxUnauthenticatedPerPeer: 1,
            maxStartsPerPeerInWindow: 20);
        var now = DateTimeOffset.UtcNow;

        for (var i = 1; i <= 3; i++)
        {
            var connId = string.Create(CultureInfo.InvariantCulture, $"a-{i}");
            Assert.True(gate.TryReserve("peer-a", connId, now.AddMilliseconds(i * 10), out var evict, out _));
            Assert.Empty(evict);
            gate.MarkAuthenticated(connId);
        }

        // 4th tunnel from peer-a is rejected so peer-b can still connect.
        Assert.False(gate.TryReserve("peer-a", "a-4", now.AddMilliseconds(40), out _, out var reason));
        Assert.Equal("peer-limit", reason);
        Assert.Equal(3, gate.ReservedCount);

        Assert.True(gate.TryReserve("peer-b", "b-1", now.AddMilliseconds(50), out _, out _));
        Assert.Equal(4, gate.ReservedCount);
    }

    [Fact]
    public void AdmissionGateRateLimitsReconnectStormAndRecoversAfterWindow()
    {
        var gate = new ConnectV3IncomingAdmissionGate(
            maxTotalTunnels: 16,
            maxTunnelsPerPeer: 3,
            maxUnauthenticatedPerPeer: 1,
            maxStartsPerPeerInWindow: 4,
            rateLimitWindow: TimeSpan.FromSeconds(10));
        var t0 = new DateTimeOffset(2026, 12, 30, 3, 46, 10, TimeSpan.Zero);

        for (var i = 1; i <= 4; i++)
        {
            Assert.True(gate.TryReserve("peer-a", string.Create(CultureInfo.InvariantCulture, $"c-{i}"), t0.AddMilliseconds(i * 100), out _, out _));
        }

        Assert.False(gate.TryReserve("peer-a", "c-5", t0.AddSeconds(1), out _, out var reason));
        Assert.Equal("peer-rate-limited", reason);

        // Another peer is unaffected by peer-a's storm.
        Assert.True(gate.TryReserve("peer-b", "b-1", t0.AddSeconds(1), out _, out _));

        // After the 10-second sliding window passes, peer-a can connect again.
        Assert.True(gate.TryReserve("peer-a", "c-6", t0.AddSeconds(11), out var evicted, out _));
        Assert.Equal(["c-4"], evicted);
    }

    [Fact]
    public void AdmissionGateTracksUnauthenticatedConnectionsSeparatelyFromAuthenticatedOnes()
    {
        var gate = new ConnectV3IncomingAdmissionGate();
        var now = DateTimeOffset.UtcNow;

        Assert.True(gate.TryReserve("peer-a", "live-1", now, out _, out _));
        gate.MarkAuthenticated("live-1");
        Assert.True(gate.TryReserve("peer-b", "pending-1", now.AddMilliseconds(10), out _, out _));

        Assert.Equal(["pending-1"], gate.GetUnauthenticatedConnectionIds());

        gate.Release("pending-1");
        Assert.Empty(gate.GetUnauthenticatedConnectionIds());
        Assert.Equal(1, gate.ReservedCount);
    }
}
