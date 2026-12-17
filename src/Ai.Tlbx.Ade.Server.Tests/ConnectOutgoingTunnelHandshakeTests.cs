using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Xunit;

namespace Ai.Tlbx.Ade.Server.Tests;

public sealed class ConnectOutgoingTunnelHandshakeTests
{
    [Theory]
    [InlineData(503, "{\"sessions\":[]}")]
    [InlineData(206, "{\"sessions\":[]}")]
    [InlineData(200, "")]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"sessions\":null}")]
    [InlineData(200, "{\"sessions\":[{}]}")]
    [InlineData(200, "{\"sessions\":[{\"id\":\"r0000000\"}]}")]
    public void IncompletePeerResponseCannotConfirmSessionClosure(int status, string body)
    {
        var response = new ConnectOutgoingHttpResult(status, new(StringComparer.OrdinalIgnoreCase), Encoding.UTF8.GetBytes(body));
        Assert.Null(ConnectV3PeerSessionService.ReadSessionSnapshot(response));
    }

    [Fact]
    public void ExplicitEmptyPeerListConfirmsClosure()
    {
        var live = new ConnectOutgoingHttpResult(200, new(StringComparer.OrdinalIgnoreCase), "{\"sessions\":[{\"id\":\"1234abcd\"}]}"u8.ToArray());
        var closed = live with { Body = "{\"sessions\":[]}"u8.ToArray() };
        Assert.Equal("1234abcd", Assert.Single(ConnectV3PeerSessionService.ReadSessionSnapshot(live)!).Id);
        Assert.Empty(ConnectV3PeerSessionService.ReadSessionSnapshot(closed)!);
    }

    [Fact]
    public async Task OutgoingTunnel_SendsPlaintextAuthProof_AndCompletesEncryptedHttpRoundtrip()
    {
        using var initKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var respKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var initPub = ConnectV3Crypto.ExportUncompressed(initKey);
        var respPub = ConnectV3Crypto.ExportUncompressed(respKey);
        var scopePqPsk = RandomNumberGenerator.GetBytes(32);

        const string scopeId = "scope-test";
        const string connId = "conn-test-1";
        const string initNode = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string respNode = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var offerSdp = "v=0\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("aa", 32)) + "\n";
        var answerSdp = "v=0\na=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("bb", 32)) + "\n";

        using var initAuth = new ConnectV3PeerAuthentication(scopeId, connId, initNode, respNode, respPub, scopePqPsk, initKey, isInitiator: true);
        using var respAuth = new ConnectV3PeerAuthentication(scopeId, connId, respNode, initNode, initPub, scopePqPsk, respKey, isInitiator: false);
        initAuth.SetOffer(offerSdp);
        initAuth.SetAnswer(answerSdp);
        respAuth.SetOffer(offerSdp);
        respAuth.SetAnswer(answerSdp);

        var respFrames = new ConnectFrames();
        var loginTransitions = new List<bool?>();
        var closeCode = 1001;
        ConnectOutgoingTunnel? outgoing = null;
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/json" };

        async Task DeliverToResponderAsync(ReadOnlyMemory<byte> wireFrame, CancellationToken ct)
        {
            var plain = respAuth.OpenIncoming(wireFrame);
            var completed = respFrames.ReceiveFrame(plain.Span);
            if (completed is null) return;

            var env = JsonSerializer.Deserialize(completed.Value.Payload, ConnectJsonContext.Default.ConnectEnvelope)!;
            if (env.Type == "authProof")
            {
                respAuth.AcceptProof(env);
                var okBytes = JsonSerializer.SerializeToUtf8Bytes(new ConnectEnvelope { Type = "authOk" }, ConnectJsonContext.Default.ConnectEnvelope);
                using var okSender = new ConnectFrameSender(
                    async (f, _) => await outgoing!.ReceiveFrameAsync(initAuth.OpenIncoming(respAuth.SealOutgoing(f))),
                    ct);
                await okSender.SendAsync(okBytes, ct);
            }
            else if (env.Type == "ws-open")
            {
                var response = JsonSerializer.SerializeToUtf8Bytes(
                    new ConnectEnvelope { Type = "ws-close", Id = env.Id, Code = closeCode },
                    ConnectJsonContext.Default.ConnectEnvelope);
                using var sender = new ConnectFrameSender(
                    async (f, _) => await outgoing!.ReceiveFrameAsync(initAuth.OpenIncoming(respAuth.SealOutgoing(f))), ct);
                await sender.SendAsync(response, ct);
            }
            else if (env.Type == "http")
            {
                Assert.True(respAuth.Authenticated);
                var body = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"ok\":true}"));
                var resBytes = JsonSerializer.SerializeToUtf8Bytes(new ConnectEnvelope
                {
                    Type = "http-result",
                    Id = env.Id,
                    Status = 200,
                    Headers = responseHeaders,
                    Body = body
                }, ConnectJsonContext.Default.ConnectEnvelope);
                using var resSender = new ConnectFrameSender(
                    async (f, _) => await outgoing!.ReceiveFrameAsync(initAuth.OpenIncoming(respAuth.SealOutgoing(f))),
                    ct);
                await resSender.SendAsync(resBytes, ct);
            }
        }

        await using var tunnel = new ConnectOutgoingTunnel(
            send: async (frame, ct) => await DeliverToResponderAsync(initAuth.SealOutgoing(frame), ct),
            sendPlaintext: async (frame, ct) => await DeliverToResponderAsync(frame, ct),
            peer: initAuth,
            ct: CancellationToken.None,
            onLoginChanged: () => loginTransitions.Add(outgoing!.RequiresLogin));
        outgoing = tunnel;

        // Responder sends plaintext authChallenge
        var challenge = respAuth.CreateChallenge();
        var challengeBytes = JsonSerializer.SerializeToUtf8Bytes(challenge, ConnectJsonContext.Default.ConnectEnvelope);
        using var challengeSender = new ConnectFrameSender(
            async (f, _) => await tunnel.ReceiveFrameAsync(initAuth.OpenIncoming(respAuth.SealOutgoing(f))),
            CancellationToken.None);
        await challengeSender.SendAsync(challengeBytes, CancellationToken.None);

        await tunnel.WaitForAuthenticatedAsync(CancellationToken.None);
        Assert.True(tunnel.IsAuthenticated);

        var httpRes = await tunnel.SendHttpAsync("GET", "/api/sessions?localOnly=true", null, null, CancellationToken.None);
        Assert.Null(tunnel.RequiresLogin);
        responseHeaders[AuthService.AuthRequiredHeaderName] = "true";
        await tunnel.SendHttpAsync("POST", "/api/auth/login", null, null, CancellationToken.None);
        Assert.True(tunnel.RequiresLogin);
        responseHeaders[AuthService.AuthRequiredHeaderName] = "false";
        await tunnel.SendHttpAsync("GET", "/api/sessions?localOnly=true", null, null, CancellationToken.None);
        Assert.False(tunnel.RequiresLogin);
        await Assert.ThrowsAsync<IOException>(() => tunnel.OpenWebSocketAsync("/ws/mux", null, CancellationToken.None));
        Assert.False(tunnel.RequiresLogin);
        closeCode = 4401;
        await Assert.ThrowsAsync<IOException>(() => tunnel.OpenWebSocketAsync("/ws/mux", null, CancellationToken.None));
        Assert.True(tunnel.RequiresLogin);
        Assert.Equal(new bool?[] { true, false, true }, loginTransitions);
        Assert.Equal(200, httpRes.Status);
        Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(httpRes.Body));
    }
}
