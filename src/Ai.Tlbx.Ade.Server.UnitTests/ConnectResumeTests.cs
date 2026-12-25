using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ConnectResumeTests
{
    private const string Browser = "browser-node";

    [Fact]
    public async Task LostResponseIsReplayedAndRepeatedPostRunsOnce()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This managed host fixture uses the Windows settings/DPAPI build.");
        await using var host = new Host();
        var first = host.Connect();
        await first.HandshakeAsync("");
        var token = first.Single("authOk").Resume!;
        Assert.Equal(64, token.Length);

        // The transport disappears while the local request is running.
        await first.SendAsync(Post(sequence: 1));
        await host.Requested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        first.Lost = true;
        await first.Tunnel.CloseLinkAsync();
        host.Release();

        var second = host.Connect();
        await second.HandshakeAsync(token, acknowledged: 0);
        var authOk = second.Single("authOk");
        Assert.True(authOk.Resumed);
        Assert.Equal(1, authOk.Ack);
        await second.SendAsync(Post(sequence: 1));
        await second.WaitForAsync("http-result");

        Assert.Equal(1, host.Requests);
        var result = second.Single("http-result");
        Assert.Equal((200, 1L), (result.Status, result.Seq));
        Assert.DoesNotContain(first.Received, message => message.Type == "http-result");
        await host.Registry.EndAsync(token);
    }

    [Fact]
    public async Task AcknowledgedResponseIsNotReplayed()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This managed host fixture uses the Windows settings/DPAPI build.");
        await using var host = new Host();
        host.Release();
        var first = host.Connect();
        await first.HandshakeAsync("");
        var token = first.Single("authOk").Resume!;
        await first.SendAsync(Post(sequence: 1));
        await first.WaitForAsync("http-result");
        await first.Tunnel.CloseLinkAsync();

        var second = host.Connect();
        await second.HandshakeAsync(token, acknowledged: 1);
        await second.SendAsync(Post(sequence: 2, id: "next"));
        await second.WaitForAsync("http-result");
        Assert.Equal("next", second.Single("http-result").Id);
        await host.Registry.EndAsync(token);
    }

    [Fact]
    public async Task ForeignPeerExpiredAndEndedSessionsStartOver()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This managed host fixture uses the Windows settings/DPAPI build.");
        await using var host = new Host();
        var first = host.Connect();
        await first.HandshakeAsync("");
        var token = first.Single("authOk").Resume!;

        var foreign = host.Connect("other-node");
        await foreign.HandshakeAsync(token);
        Assert.Null(foreign.Single("authOk").Resumed);
        Assert.NotEqual(token, foreign.Single("authOk").Resume, StringComparer.Ordinal);

        await first.SendAsync(new ConnectEnvelope { Type = "session-end" });
        var afterEnd = host.Connect();
        await afterEnd.HandshakeAsync(token);
        Assert.Null(afterEnd.Single("authOk").Resumed);

        // Revoking a device ends its detached sessions at once.
        var detached = afterEnd.Single("authOk").Resume!;
        await afterEnd.Tunnel.CloseLinkAsync();
        await host.Registry.EndPeersAsync(peer => peer == Browser);
        Assert.Null(host.Registry.Claim(Browser, detached));
        await host.Registry.EndPeersAsync(_ => true);
    }

    [Fact]
    public async Task LegacyBrowserReceivesNoSequenceNumbers()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("This managed host fixture uses the Windows settings/DPAPI build.");
        await using var host = new Host();
        host.Release();
        var client = host.Connect();
        await client.HandshakeAsync(null);
        Assert.Null(client.Single("authOk").Resume);
        await client.SendAsync(Post(sequence: null));
        await client.WaitForAsync("http-result");
        Assert.Null(client.Single("http-result").Seq);
    }

    private static ConnectEnvelope Post(long? sequence, string id = "post") =>
        new() { Type = "http", Id = id, Method = "POST", Path = "/api/version", Seq = sequence };

    private sealed class Host : HttpMessageHandler, IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("tlbx-connect-resume-").FullName;
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Client> _clients = [];
        private readonly AuthService _auth;
        private readonly HttpClient _http;
        private int _requests;

        [SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient", Justification = "The fixture owns one client with a blocking handler.")]
        public Host()
        {
            var settings = new SettingsService(_directory);
            _auth = new AuthService(settings, new ApiKeyService(settings));
            _http = new HttpClient(this, disposeHandler: false);
        }

        public ConnectResumeRegistry Registry { get; } = new();
        public int Requests => Volatile.Read(ref _requests);
        public Task Requested => _requested.Task;
        public void Release() => _released.TrySetResult();

        public Client Connect(string peer = Browser)
        {
            var client = new Client();
            client.Tunnel = new ConnectTunnel(new ServerBindingInfo(2100, "127.0.0.1"), new BrowserPreviewOriginService(2100),
                new BrowserPreviewRegistry(), ConnectProtocolTests.SignedInPeer(_auth), _http, client.ReceiveAsync, client.Pair.Responder,
                TestContext.Current.CancellationToken,
                claimResumable: token => Registry.Claim(peer, token),
                registerResumable: tunnel => Registry.Register(peer, tunnel),
                onDetached: Registry.Detached,
                onEnded: token => _ = Registry.EndAsync(token));
            _clients.Add(client);
            return client;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            _requested.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients)
            {
                await client.Tunnel.DisposeAsync();
                client.Pair.Dispose();
            }
            _http.Dispose();
            Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class Client
    {
        private readonly ConnectFrames _receive = new();
        private readonly ConnectFrames _send = new();
        private readonly List<ConnectEnvelope> _received = [];

        public ConnectV3ProtocolTests.PeerPair Pair { get; } = new(authenticated: false);
        public ConnectTunnel Tunnel { get; set; } = null!;
        public bool Lost { get; set; }
        public ConnectEnvelope[] Received { get { lock (_received) return [.. _received]; } }

        public ConnectEnvelope Single(string type) => Assert.Single(Received, message => message.Type == type);

        public Task ReceiveAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            if (Lost) throw new IOException("Transport lost.");
            lock (_received)
            {
                if (_receive.ReceiveFrame(frame.Span) is not { } completed) return Task.CompletedTask;
                var json = completed.Version == ConnectFrames.BinaryEnvelopeVersion
                    ? ConnectFrames.UnpackBinaryEnvelope(completed.Payload).Item1 : completed.Payload;
                _received.Add(JsonSerializer.Deserialize(json.Span, ConnectJsonContext.Default.ConnectEnvelope)!);
            }
            return Task.CompletedTask;
        }

        public async Task HandshakeAsync(string? resume, long? acknowledged = null)
        {
            await Tunnel.BeginAuthenticationAsync();
            var proof = Pair.Initiator.VerifyChallengeAndCreateProof(Received[0]);
            proof.BinaryFrames = true;
            proof.Resume = resume;
            proof.Ack = acknowledged;
            await SendAsync(proof);
        }

        public async Task SendAsync(ConnectEnvelope message)
        {
            foreach (var frame in _send.Encode(JsonSerializer.SerializeToUtf8Bytes(message, ConnectJsonContext.Default.ConnectEnvelope)))
                await Tunnel.ReceiveFrameAsync(frame);
        }

        public async Task WaitForAsync(string type)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Received.All(message => message.Type != type))
            {
                if (DateTime.UtcNow > deadline) Assert.Fail($"No {type}; received {string.Join(", ", Received.Select(message => message.Type))}.");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
    }
}
