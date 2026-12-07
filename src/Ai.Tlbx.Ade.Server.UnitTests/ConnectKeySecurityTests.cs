using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ConnectKeySecurityTests
{
    internal const string Origin = "https://lnk.tlbx.ai";
    internal const string DeviceId = "00112233445566778899aabbccddeeff";

    internal static string Sdp(char digit) => "v=0\r\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat(new string(digit, 2), 32)) + "\r\n";

    internal static ConnectDeviceConfiguration Configuration(byte[] psk) =>
        new(Origin, "fixture", DeviceId, new string('a', 64), ConnectLinkCrypto.Encode(psk));

    /// <summary>The browser side of the v2 handshake, computed independently of the host's state.</summary>
    internal static ConnectEnvelope Prove(byte[] psk, string challengeData, byte[]? nonce = null)
    {
        nonce ??= RandomNumberGenerator.GetBytes(32);
        return new ConnectEnvelope
        {
            Type = "authProof",
            Nonce = ConnectLinkCrypto.Encode(nonce),
            Data = ConnectLinkCrypto.Encode(ConnectLinkCrypto.BrowserProof(psk, ConnectLinkCrypto.Decode(challengeData), nonce))
        };
    }

    internal static ConnectPeerAuthentication CreateAuthenticatedPeer()
    {
        var peer = CreateUnauthenticatedPeer(out var prove);
        peer.AcceptProof(prove(peer.CreateChallenge().Data!));
        return peer;
    }

    internal static ConnectPeerAuthentication CreateUnauthenticatedPeer(out Func<string, ConnectEnvelope> prove)
    {
        var psk = RandomNumberGenerator.GetBytes(32);
        var peer = new ConnectPeerAuthentication(Configuration(psk), "fixture-connection");
        peer.SetOffer(Sdp('a')); peer.SetAnswer(Sdp('b'));
        prove = challengeData => Prove(psk, challengeData);
        return peer;
    }

    [Fact]
    public void PeerChallengePinsBothFingerprintsAndAcceptsOnlyOneCorrectProof()
    {
        var psk = RandomNumberGenerator.GetBytes(32);
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000));
        using var peer = new ConnectPeerAuthentication(Configuration(psk), "connection-one", clock);
        peer.SetOffer(Sdp('a')); peer.SetAnswer(Sdp('b'));
        var challenge = peer.CreateChallenge();
        Assert.Equal("authChallenge", challenge.Type);
        var transcript = ConnectLinkCrypto.Decode(challenge.Data!);
        Assert.Equal(ConnectLinkCrypto.HostProof(psk, transcript), ConnectLinkCrypto.Decode(challenge.Signature!));
        using var document = JsonDocument.Parse(transcript);
        var payload = document.RootElement;
        Assert.Equal("tlbx-link-peer", payload.GetProperty("kind").GetString());
        Assert.Equal(2, payload.GetProperty("version").GetInt32());
        Assert.Equal("connection-one", payload.GetProperty("connectionId").GetString());
        Assert.Equal(DeviceId, payload.GetProperty("deviceId").GetString());
        Assert.Equal(32, ConnectLinkCrypto.Decode(payload.GetProperty("nonce").GetString()).Length);
        Assert.Equal(1_900_000_030, payload.GetProperty("expiresAt").GetInt64());
        Assert.Equal(new string('a', 64), payload.GetProperty("browserFingerprint").GetString());
        Assert.Equal(new string('b', 64), payload.GetProperty("hostFingerprint").GetString());

        var proof = Prove(psk, challenge.Data!);
        Assert.False(peer.Authenticated);
        peer.AcceptProof(proof);
        Assert.True(peer.Authenticated);
        Assert.Throws<InvalidDataException>(() => peer.AcceptProof(proof));

        // A proof for another transcript (different DTLS identity) is useless.
        using var other = new ConnectPeerAuthentication(Configuration(psk), "connection-two");
        other.SetOffer(Sdp('a')); other.SetAnswer(Sdp('c')); other.CreateChallenge();
        Assert.Throws<InvalidDataException>(() => other.AcceptProof(proof));
        Assert.False(other.Authenticated);
    }

    [Fact]
    public void ExpiredWrongNonceAndWrongKeyProofsAreRejectedAndConsumeTheChallenge()
    {
        var psk = RandomNumberGenerator.GetBytes(32);
        var clock = new FakeTimeProvider();
        using var expired = new ConnectPeerAuthentication(Configuration(psk), "connection", clock);
        expired.SetOffer(Sdp('a')); expired.SetAnswer(Sdp('b'));
        var proof = Prove(psk, expired.CreateChallenge().Data!);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Throws<InvalidDataException>(() => expired.AcceptProof(proof));
        Assert.False(expired.Authenticated);

        ConnectPeerAuthentication Fresh(out string data)
        {
            var peer = new ConnectPeerAuthentication(Configuration(psk), "connection");
            peer.SetOffer(Sdp('a')); peer.SetAnswer(Sdp('b'));
            data = peer.CreateChallenge().Data!;
            return peer;
        }

        using (var peer = Fresh(out var data))
        {
            var mismatched = Prove(psk, data, RandomNumberGenerator.GetBytes(32));
            mismatched.Nonce = ConnectLinkCrypto.Encode(RandomNumberGenerator.GetBytes(32));
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(mismatched));
            // The challenge is single use even after a failed attempt.
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(Prove(psk, data)));
            Assert.False(peer.Authenticated);
        }
        using (var peer = Fresh(out var data))
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(Prove(psk, data, RandomNumberGenerator.GetBytes(16))));
        using (var peer = Fresh(out var data))
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(Prove(RandomNumberGenerator.GetBytes(32), data)));
        using (var peer = Fresh(out var data))
        {
            var missingNonce = Prove(psk, data); missingNonce.Nonce = null;
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(missingNonce));
        }
        using (var peer = Fresh(out var data))
        {
            var wrongType = Prove(psk, data); wrongType.Type = "authChallenge";
            Assert.Throws<InvalidDataException>(() => peer.AcceptProof(wrongType));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a=fingerprint:sha-1 AA:BB\r\n")]
    [InlineData("a=fingerprint:sha-256 AA:BB\r\n")]
    public void MissingOrUnsupportedDtlsFingerprintIsRejected(string sdp) => Assert.Throws<InvalidDataException>(() => ConnectPeerAuthentication.Fingerprint(sdp));

    [Fact]
    public void ConflictingFingerprintsAndRepeatedOfferAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => ConnectPeerAuthentication.Fingerprint(Sdp('a') + Sdp('b')));
        using var peer = new ConnectPeerAuthentication(Configuration(RandomNumberGenerator.GetBytes(32)), "connection");
        peer.SetOffer(Sdp('a'));
        Assert.Throws<InvalidDataException>(() => peer.SetOffer(Sdp('b')));
    }

    [Theory]
    [InlineData("/api/connect/status")]
    [InlineData("/API/CONNECT/generate?x=1")]
    [InlineData("/%61pi/connect/unlock")]
    [InlineData("/%2561pi/connect/generate")]
    [InlineData("/connect.html")]
    [InlineData("/%63onnect.html")]
    [InlineData("/connect-setup.js")]
    public void BothTunnelSurfacesRejectSetupBeforeForwarding(string path)
    {
        Assert.Throws<ConnectLocalAccessException>(() => ConnectRequestPolicy.ResolvePath(new Uri("https://127.0.0.1:2100"), path));
        Assert.Throws<ConnectLocalAccessException>(() => ConnectRequestPolicy.ResolvePreviewPath(new Uri("https://127.0.0.1:2101"), path, "0123456789abcdefabcd"));
    }

    private static DefaultHttpContext LocalContext()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback; context.Connection.LocalIpAddress = IPAddress.Loopback; context.Connection.LocalPort = 2100;
        context.Request.Scheme = "https"; context.Request.Host = new HostString("localhost", 2100); context.Request.Method = "POST";
        context.Request.ContentType = "application/json"; context.Request.Headers.Origin = "https://localhost:2100"; context.Request.Headers["Sec-Fetch-Site"] = "same-origin";
        return context;
    }

    [Fact]
    public void SetupRequiresPhysicalLoopbackAndExactBrowserOrigin()
    {
        var context = LocalContext(); Assert.True(ConnectLocalAccessPolicy.Allows(context, false));
        Assert.False(ConnectLocalAccessPolicy.Allows(context, true));
        context.Connection.RemoteIpAddress = IPAddress.Parse("100.91.240.65"); Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
        context.Connection.RemoteIpAddress = IPAddress.Loopback; context.Connection.LocalIpAddress = IPAddress.Parse("192.168.1.2"); Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
        context.Connection.LocalIpAddress = IPAddress.Loopback; context.Request.Host = new HostString("evil.test", 2100); Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
        context.Request.Host = new HostString("localhost", 2100); context.Request.Headers.Origin = "https://evil.test"; Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
        context.Request.Headers.Remove("Origin"); Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("same-origin")]
    [InlineData("same-site")]
    [InlineData("cross-site")]
    public void SetupDocumentCanBeOpenedDirectlyOrFromAnExternalLink(string site)
    {
        var context = LocalContext();
        context.Request.Method = "GET"; context.Request.Path = "/connect.html";
        context.Request.Headers.Remove("Origin");
        context.Request.Headers["Sec-Fetch-Site"] = site;
        context.Request.Headers["Sec-Fetch-Mode"] = "navigate";
        context.Request.Headers["Sec-Fetch-Dest"] = "document";
        Assert.True(ConnectLocalAccessPolicy.Allows(context, false));
        Assert.False(ConnectLocalAccessPolicy.Allows(context, true));
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.3");
        Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
    }

    [Theory]
    [InlineData("GET", "/connect.html", "navigate", "iframe")]
    [InlineData("GET", "/connect.html", "cors", "empty")]
    [InlineData("GET", "/api/connect/status", "navigate", "document")]
    [InlineData("GET", "/connect-setup.js", "navigate", "document")]
    [InlineData("GET", "/connect-setup.html", "navigate", "document")]
    [InlineData("POST", "/api/connect/unlock", "navigate", "document")]
    [InlineData("POST", "/api/connect/generate", "navigate", "document")]
    [InlineData("POST", "/connect.html", "navigate", "document")]
    public void ExternalNavigationExceptionCannotReadApisEmbedOrMutate(string method, string path, string mode, string destination)
    {
        var context = LocalContext();
        context.Request.Method = method; context.Request.Path = path;
        context.Request.Headers.Remove("Origin");
        context.Request.Headers["Sec-Fetch-Site"] = "cross-site";
        context.Request.Headers["Sec-Fetch-Mode"] = mode;
        context.Request.Headers["Sec-Fetch-Dest"] = destination;
        Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
    }

    [Theory]
    [InlineData("Forwarded")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("X-Forwarded-Proto")]
    [InlineData("X-MidTerm-Internal-Proxy")]
    [InlineData("Via")]
    [InlineData("Authorization")]
    public void LocalProxyAndSpoofedForwardingHintsAreRejected(string header)
    {
        var context = LocalContext(); context.Request.Headers[header] = "1";
        Assert.False(ConnectLocalAccessPolicy.Allows(context, false));
    }

    [Fact]
    public void LocalUnlockRequiresFreshPasswordAndIsSessionBoundAndSingleUse()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Settings fixture uses the Windows secret-storage build.");
        var directory = Path.Combine(Path.GetTempPath(), "tlbx-connect-keys-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var settings = new SettingsService(directory); var auth = new AuthService(settings, new ApiKeyService(settings));
            var state = settings.Load(); state.PasswordHash = auth.HashPassword("fixture-long-password-only"); settings.Save(state);
            var context = LocalContext(); context.Request.Headers.Cookie = AuthService.SessionCookieName + "=" + auth.CreateSessionToken();
            var clock = new FakeTimeProvider();
            var gate = new ConnectProvisioningGate(settings, auth, clock);
            Assert.Equal(401, gate.Unlock(LocalContext(), "fixture-long-password-only", out _));
            Assert.Equal(401, gate.Unlock(context, null, out _)); Assert.Equal(401, gate.Unlock(context, "wrong", out _));
            Assert.Equal(200, gate.Unlock(context, "fixture-long-password-only", out var unlocked));
            var other = LocalContext(); other.Request.Headers.Cookie = AuthService.SessionCookieName + "=" + auth.CreateSessionToken();
            Assert.False(gate.Consume(other, unlocked!.UnlockToken)); Assert.False(gate.Consume(context, "wrong"));
            Assert.True(gate.Consume(context, unlocked.UnlockToken)); Assert.False(gate.Consume(context, unlocked.UnlockToken));
            Assert.Equal(200, gate.Unlock(context, "fixture-long-password-only", out var expiring));
            clock.Advance(TimeSpan.FromSeconds(121)); Assert.False(gate.Consume(context, expiring!.UnlockToken));
            for (var attempt = 0; attempt < 5; attempt++) Assert.Equal(401, gate.Unlock(context, "wrong", out _));
            Assert.Equal(429, gate.Unlock(context, "fixture-long-password-only", out _));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient", Justification = "The fixture owns one client with an isolated counting handler.")]
    public async Task TunnelRejectsHttpBeforeProofAndSmallAuthLimitBeforeAllocationThenDeniesSetupWith403()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Settings fixture uses the Windows secret-storage build.");
        var directory = Path.Combine(Path.GetTempPath(), "tlbx-connect-tunnel-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var settings = new SettingsService(directory); var auth = new AuthService(settings, new ApiKeyService(settings));
            var psk = RandomNumberGenerator.GetBytes(32);
            using var peer = new ConnectPeerAuthentication(Configuration(psk), "connection"); peer.SetOffer(Sdp('a')); peer.SetAnswer(Sdp('b'));
            // Browser side of the inner channel, composed like ConnectService's connection owner.
            ConnectFrameCipher? browserSend = null, browserReceive = null;
            var envelopes = new List<ConnectEnvelope>(); var receive = new ConnectFrames();
            using var envelopeSignal = new SemaphoreSlim(0);
            async Task<ConnectEnvelope> NextEnvelopeAsync()
            {
                Assert.True(await envelopeSignal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
                var nextEnvelope = Assert.Single(envelopes);
                envelopes.Clear();
                return nextEnvelope;
            }
            using var handler = new CountingHandler();
            using var http = new HttpClient(handler, disposeHandler: false);
            await using var tunnel = new ConnectTunnel(new ServerBindingInfo(2100, "127.0.0.1"), new BrowserPreviewOriginService(2100),
                new BrowserPreviewRegistry(), auth, http, (signal, _) =>
                {
                    var wire = peer.SealOutgoing(signal);
                    var bytes = receive.Receive(browserReceive is null ? wire.Span : browserReceive.Open(wire.Span));
                    if (bytes is not null)
                    {
                        envelopes.Add(JsonSerializer.Deserialize(bytes, ConnectJsonContext.Default.ConnectEnvelope)!);
                        envelopeSignal.Release();
                    }
                    return Task.CompletedTask;
                }, peer, TestContext.Current.CancellationToken);
            async Task DeliverAsync(byte[] frame) => await tunnel.ReceiveFrameAsync(peer.OpenIncoming(browserSend is null ? frame : browserSend.Seal(frame)));
            var frames = new ConnectFrames();
            var early = frames.Encode(JsonSerializer.SerializeToUtf8Bytes(new ConnectEnvelope { Type = "http", Id = "early", Path = "/api/version" }, ConnectJsonContext.Default.ConnectEnvelope)).Single();
            await Assert.ThrowsAsync<InvalidDataException>(() => DeliverAsync(early));
            var oversized = new byte[ConnectFrames.HeaderSize + 1]; oversized[0] = 1; BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(9), 32 * 1024 * 1024);
            await Assert.ThrowsAsync<InvalidDataException>(() => DeliverAsync(oversized));
            Assert.Equal(0, handler.RequestCount);
            await tunnel.BeginAuthenticationAsync();
            var challenge = await NextEnvelopeAsync(); Assert.Equal("authChallenge", challenge.Type);
            var nonce = RandomNumberGenerator.GetBytes(32);
            var proof = Prove(psk, challenge.Data!, nonce);
            var (clientToHost, hostToClient, _) = ConnectLinkCrypto.ChannelKeys(psk, ConnectLinkCrypto.Decode(challenge.Data!), nonce);
            using var browserSendCipher = new ConnectFrameCipher(clientToHost);
            using var browserReceiveCipher = new ConnectFrameCipher(hostToClient);
#pragma warning disable IDISP001 // Owned by using var browserReceiveCipher/browserSendCipher above.
            browserReceive = browserReceiveCipher;
            // The proof itself is plaintext; authOk is the first K_h2c message (counter 0).
            foreach (var frame in frames.Encode(JsonSerializer.SerializeToUtf8Bytes(proof, ConnectJsonContext.Default.ConnectEnvelope))) await DeliverAsync(frame);
            Assert.Equal("authOk", (await NextEnvelopeAsync()).Type);
            browserSend = browserSendCipher;
#pragma warning restore IDISP001
            var denied = new ConnectEnvelope { Type = "http", Id = "denied", Method = "POST", Path = "/api/connect/activate", Body = "bm90LWpzb24=" };
            foreach (var frame in frames.Encode(JsonSerializer.SerializeToUtf8Bytes(denied, ConnectJsonContext.Default.ConnectEnvelope))) await DeliverAsync(frame);
            Assert.Equal(403, (await NextEnvelopeAsync()).Status); Assert.Equal(0, handler.RequestCount);
            var allowed = new ConnectEnvelope { Type = "http", Id = "allowed", Method = "GET", Path = "/api/version" };
            foreach (var frame in frames.Encode(JsonSerializer.SerializeToUtf8Bytes(allowed, ConnectJsonContext.Default.ConnectEnvelope))) await DeliverAsync(frame);
            Assert.Equal(200, (await NextEnvelopeAsync()).Status); Assert.Equal(1, handler.RequestCount);
            Assert.True(auth.ValidateSessionToken(handler.SessionToken));
            var browserClientId = handler.BrowserClientId;
            Assert.True(Guid.TryParse(browserClientId, out _));
            var next = new ConnectEnvelope { Type = "http", Id = "allowed-next", Method = "GET", Path = "/api/version" };
            foreach (var frame in frames.Encode(JsonSerializer.SerializeToUtf8Bytes(next, ConnectJsonContext.Default.ConnectEnvelope))) await DeliverAsync(frame);
            Assert.Equal(200, (await NextEnvelopeAsync()).Status);
            Assert.Equal(2, handler.RequestCount);
            Assert.Equal(browserClientId, handler.BrowserClientId);
            Assert.True(auth.ValidateSessionToken(handler.SessionToken));
            // After authentication a plaintext (unsealed) frame fails authentication.
            var plaintext = frames.Encode(JsonSerializer.SerializeToUtf8Bytes(new ConnectEnvelope { Type = "ping", Id = "plain" }, ConnectJsonContext.Default.ConnectEnvelope)).Single();
            await Assert.ThrowsAsync<InvalidDataException>(() => tunnel.ReceiveFrameAsync(peer.OpenIncoming(plaintext)));
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? SessionToken { get; private set; }
        public string? BrowserClientId { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var context = new DefaultHttpContext();
            context.Request.Headers.Cookie = request.Headers.GetValues("Cookie").Single();
            SessionToken = context.Request.Cookies[AuthService.SessionCookieName];
            BrowserClientId = context.Request.Cookies["mt-client-id"];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        }
    }
}
