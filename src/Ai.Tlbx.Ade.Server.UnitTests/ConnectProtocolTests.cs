using Microsoft.Extensions.Time.Testing;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ConnectProtocolTests
{
    internal static ConnectPeerSession SignedInPeer(AuthService auth)
    {
        var session = new ConnectPeerSession(auth);
        using var response = LoginResponse(auth.CreateSessionToken());
        session.ObserveResponse("POST", "/api/auth/login", null, response);
        Assert.NotNull(session.GetToken());
        return session;
    }

    internal static HttpResponseMessage LoginResponse(string token)
    {
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        response.Headers.Add("Set-Cookie", $"{AuthService.SessionCookieName}={Uri.EscapeDataString(token)}; path=/; secure; httponly");
        return response;
    }

    [Theory]
    [InlineData("http", "POST", "/api/auth/login", null, true)]
    [InlineData("http", "GET", "/login.html", "main", true)]
    [InlineData("http", "GET", "/js/terminal.min.js?v=fixture", null, true)]
    [InlineData("http", "GET", "/api/bootstrap/login", null, true)]
    [InlineData("http", "GET", "/api/bootstrap", null, false)]
    [InlineData("http", "GET", "/shared", null, false)]
    [InlineData("http", "GET", "/trust.html", null, false)]
    [InlineData("http", "GET", "/api/certificate/info", null, false)]
    [InlineData("http", "GET", "/sw.js", null, false)]
    [InlineData("http", "POST", "/api/auth/refresh", null, false)]
    [InlineData("http", "POST", "/api/auth/change-password", null, false)]
    [InlineData("http", "GET", "/", "preview", false)]
    [InlineData("http", "POST", "/api/auth/login", "preview", false)]
    [InlineData("http", "GET", "/api/connect/v3/peers", null, false)]
    [InlineData("ws-open", "GET", "/", null, false)]
    public void OnlyLoginResourcesAreAvailableWithJustTheDeviceProof(
        string type, string method, string path, string? surface, bool expected)
    {
        Assert.Equal(expected, ConnectRequestPolicy.IsLoginRequest(new ConnectEnvelope
        {
            Type = type, Method = method, Path = path, Surface = surface
        }));
    }

    [Fact]
    public void CookieFreePeerKeepsOneBrowserAcrossStateMuxAndHttpInput()
    {
        const string clientId = "ae34f137-9fe1-439c-b985-7d46077fe644";
        const string fallback = "25fb48fe-a263-4d14-b384-f287d6600a83";
        var origin = new Uri("https://127.0.0.1:2100/");
        var identities = new List<string>();
        foreach (var path in new[] { "/ws/state", "/ws/mux", "/api/sessions/fixture/input" })
        {
            var socket = path.StartsWith("/ws/", StringComparison.Ordinal);
            var destination = new Uri(origin, path + (socket ? $"?tabId=tab-a&clientId={clientId}" : ""));
            var headers = socket ? null : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-midterm-client-id"] = clientId,
                [BrowserIdentity.TabIdHeader] = "tab-a"
            };
            var context = new DefaultHttpContext();
            context.Request.Headers.Cookie = ConnectRequestPolicy.BuildNativeCookie("host-owned-token", fallback, destination, headers);
            context.Request.QueryString = new QueryString(destination.Query);
            if (!socket) context.Request.Headers[BrowserIdentity.TabIdHeader] = "tab-a";
            identities.Add(socket ? BrowserIdentity.BuildFromRequest(context.Request) : BrowserIdentity.TryBuildFromBrowserRequest(context.Request)!);
            Assert.Equal("host-owned-token", context.Request.Cookies[AuthService.SessionCookieName]);
        }
        Assert.All(identities, identity => Assert.Equal($"{clientId}:tab-a", identity));
        Assert.True(BrowserIdentity.AreSameBrowser(identities[0], $"{clientId}:tab-b"));
        Assert.False(BrowserIdentity.AreSameBrowser(identities[0], $"{fallback}:tab-a"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-uuid")]
    [InlineData("ae34f137-9fe1-439c-b985-7d46077fe644; mt-session=peer-token")]
    public void PeerIdentityCannotSupplyACookieOrReplaceHostAuthentication(string? identity)
    {
        const string fallback = "25fb48fe-a263-4d14-b384-f287d6600a83";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cookie"] = "mt-session=peer-token", ["X-MidTerm-Client-Id"] = identity ?? "" };
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = ConnectRequestPolicy.BuildNativeCookie("host-owned-token", fallback, new Uri("https://127.0.0.1:2100/api/version"), headers);
        Assert.Equal("host-owned-token", context.Request.Cookies[AuthService.SessionCookieName]);
        Assert.Equal(fallback, context.Request.Cookies["mt-client-id"]);
        Assert.False(ConnectRequestPolicy.AllowHeader("Cookie"));
    }

    [Fact]
    public void ManagedInteropStructuresMatchThePinnedCAbi()
    {
        Assert.Equal(IntPtr.Size == 8 ? 56 : 40, Marshal.SizeOf<ConnectNativeApi.Configuration>());
        Assert.Equal(12, Marshal.SizeOf<ConnectNativeApi.Reliability>());
        Assert.Equal(IntPtr.Size, Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.IceServersCount)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 16 : 8,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.ProxyServer)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 32 : 16,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.CertificateType)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 40 : 24,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.EnableIceTcp)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 44 : 28,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.PortRangeBegin)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 48 : 32,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.Mtu)).ToInt32());
        Assert.Equal(IntPtr.Size == 8 ? 52 : 36,
            Marshal.OffsetOf<ConnectNativeApi.Configuration>(nameof(ConnectNativeApi.Configuration.MaximumMessageSize)).ToInt32());
    }

    [Fact]
    public void FramesRoundTripPayloadLargerThanDataChannelMessage()
    {
        var payload = new byte[180000];
        Random.Shared.NextBytes(payload);
        var sender = new ConnectFrames();
        var receiver = new ConnectFrames();
        byte[]? result = null;
        foreach (var frame in sender.Encode(payload))
        {
            Assert.InRange(frame.Length, ConnectFrames.HeaderSize + 1, ConnectFrames.HeaderSize + ConnectFrames.ChunkSize);
            result = receiver.Receive(frame);
        }
        Assert.Equal(payload, result);
    }

    [Fact]
    public void ActiveBinaryUploadCanProgressPastThirtySecondsWithoutLosingItsAssembly()
    {
        var time = new FakeTimeProvider();
        var receiver = new ConnectFrames(time);
        var payload = new byte[100_000];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 256);
        var frames = new ConnectFrames().Encode(payload).ToArray();
        Assert.Equal(3, frames.Length);
        Assert.Null(receiver.Receive(frames[0]));
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Null(receiver.Receive(frames[1]));
        // 100,000 binary bytes over 40 seconds, progressing every 20 seconds.
        // The inactivity gap is below 30 seconds even though total age is not.
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(payload, receiver.Receive(frames[2]));
    }

    [Fact]
    public void IncompleteBinaryUploadStillExpiresAfterThirtySecondsWithoutProgress()
    {
        var time = new FakeTimeProvider();
        var receiver = new ConnectFrames(time);
        var frames = new ConnectFrames().Encode(new byte[100_000]).ToArray();
        Assert.Null(receiver.Receive(frames[0]));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Throws<InvalidDataException>(() => receiver.Receive(frames[1]));
    }

    [Fact]
    public void FrameRejectsAnAllocationBeyondTheProtocolLimit()
    {
        var frame = new byte[14];
        frame[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(9), (uint)ConnectFrames.MaximumMessageSize + 1);
        Assert.Throws<InvalidDataException>(() => new ConnectFrames().Receive(frame));
    }

    [Fact]
    public void FramesRejectDuplicateAndOutOfOrderChunks()
    {
        var frames = new ConnectFrames().Encode(new byte[100000]).ToArray();
        var receiver = new ConnectFrames();
        Assert.Null(receiver.Receive(frames[0]));
        Assert.Throws<InvalidDataException>(() => receiver.Receive(frames[0]));
        Assert.Throws<InvalidDataException>(() => new ConnectFrames().Receive(frames[1]));
    }

    [Theory]
    [InlineData("https://evil.example/api/settings")]
    [InlineData("//evil.example/api/settings")]
    [InlineData("/\\evil.example/")]
    [InlineData("/%2f%2fevil.example/")]
    [InlineData("/a/../api/connect/pair")]
    [InlineData("/%252e%252e/api/connect/pair")]
    [InlineData("/x%0d%0aInjected")]
    [InlineData("/webpreview/0123456789abcdefabcd/")]
    [InlineData("/%77ebpreview/0123456789abcdefabcd/")]
    public void TunnelRejectsAuthorityEscapesTraversalAndRemoteConfiguration(string path)
    {
        Assert.Throws<InvalidDataException>(() => ConnectRequestPolicy.ResolvePath(new Uri("https://127.0.0.1:2100/"), path));
    }

    [Fact]
    public void TunnelPreservesLocalApiQueryAndNeverChangesDestination()
    {
        var uri = ConnectRequestPolicy.ResolvePath(new Uri("https://127.0.0.1:2100/"), "/api/files/list?path=C%3A%5CUsers");
        Assert.Equal("127.0.0.1", uri.Host);
        Assert.Equal(2100, uri.Port);
        Assert.Equal("/api/files/list", uri.AbsolutePath);
        Assert.Equal("?path=C%3A%5CUsers", uri.Query);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("X-Api-Key")]
    [InlineData("COOKIE")]
    [InlineData("Host")]
    [InlineData("Origin")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Sec-Fetch-Site")]
    [InlineData("X-Forwarded-Host")]
    [InlineData("X\r\nInjected")]
    public void PeerCannotProvideCredentialsOriginOrHopHeaders(string header) =>
        Assert.False(ConnectRequestPolicy.AllowHeader(header));

    [Theory]
    [InlineData("http://lnk.tlbx.ai")]
    [InlineData("https://user:password@lnk.tlbx.ai")]
    [InlineData("https://lnk.tlbx.ai/another/path")]
    [InlineData("https://lnk.tlbx.ai/?token=secret")]
    public void PairingRejectsInsecureOrAmbiguousOrigins(string origin) =>
        Assert.Throws<ArgumentException>(() => ConnectRequestPolicy.NormalizeServerUrl(origin));

    [Fact]
    public void PairingAllowsExplicitLocalDevelopmentOrigin() =>
        Assert.Equal("http://127.0.0.1:5215/", ConnectRequestPolicy.NormalizeServerUrl("http://127.0.0.1:5215").AbsoluteUri);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("https://connect.tlbx.ai")]
    public void NewPairingDefaultsAndUpgradesObsoleteOriginToLinkOrigin(string? origin) =>
        Assert.Equal("https://lnk.tlbx.ai/", ConnectRequestPolicy.NormalizeServerUrl(origin).AbsoluteUri);

    [Theory]
    [InlineData("https://lnk.tlbx.ai")]
    [InlineData("https://link.example.test:8443")]
    public void PairingPreservesExplicitConfiguredOrigins(string origin) =>
        Assert.Equal(origin + "/", ConnectRequestPolicy.NormalizeServerUrl(origin).AbsoluteUri);

    [Theory]
    [InlineData("/api/settings", "/webpreview/0123456789abcdefabcd/api/settings")]
    [InlineData("/ws/mux", "/webpreview/0123456789abcdefabcd/ws/mux")]
    [InlineData("/index.html", "/webpreview/0123456789abcdefabcd/index.html")]
    [InlineData("/webpreview/0123456789abcdefabcd/api/data", "/webpreview/0123456789abcdefabcd/api/data")]
    public void PreviewRootRequestsAlwaysRemainOnScopedNativePreviewPort(string path, string expected)
    {
        var destination = ConnectRequestPolicy.ResolvePreviewPath(new Uri("https://127.0.0.1:2101/"), path, "0123456789abcdefabcd");
        Assert.Equal(2101, destination.Port);
        Assert.Equal(expected, destination.AbsolutePath);
    }

    [Theory]
    [InlineData("/webpreview/11111111111111111111/api/data")]
    [InlineData("//evil.example/webpreview/0123456789abcdefabcd/")]
    [InlineData("/webpreview/0123456789abcdefabcd/../../api/settings")]
    [InlineData("/webpreview/%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31%31/")]
    public void PreviewCannotEscapeItsBoundRoute(string path) =>
        Assert.Throws<InvalidDataException>(() => ConnectRequestPolicy.ResolvePreviewPath(
            new Uri("https://127.0.0.1:2101/"), path, "0123456789abcdefabcd"));

    [Fact]
    public void NativePreviewCommandSocketRequiresRegistryTokenForTheBoundRoute()
    {
        var registry = new BrowserPreviewRegistry();
        var client = registry.Create("session", "default", "0123456789abcdefabcd");
        var correct = new Uri($"https://127.0.0.1:2101/ws/browser?previewId={client.PreviewId}&token={client.PreviewToken}");
        Assert.True(ConnectRequestPolicy.AuthorizePreviewSocket(registry, correct, "0123456789abcdefabcd"));
        Assert.False(ConnectRequestPolicy.AuthorizePreviewSocket(registry, correct, "11111111111111111111"));
        Assert.False(ConnectRequestPolicy.AuthorizePreviewSocket(registry,
            new Uri(correct.AbsoluteUri + "&routeKey=11111111111111111111"), "0123456789abcdefabcd"));
        Assert.False(ConnectRequestPolicy.AuthorizePreviewSocket(registry,
            new Uri("https://127.0.0.1:2101/ws/browser?previewId=wrong&token=wrong"), "0123456789abcdefabcd"));
    }

    [Fact]
    public void PreviewCookieJarsCannotShareCredentialsWithOtherPreviewRoutes()
    {
        using var first = new ConnectPreviewClient();
        using var second = new ConnectPreviewClient();
        var origin = new Uri("https://127.0.0.1:2101/");
        first.Cookies.SetCookies(origin, "mt-preview-example=preview-id:preview-token; Secure; HttpOnly; Path=/");
        Assert.Contains("mt-preview-example=", first.Cookies.GetCookieHeader(origin), StringComparison.Ordinal);
        Assert.Empty(second.Cookies.GetCookieHeader(origin));
        Assert.DoesNotContain(AuthService.SessionCookieName + "=", first.Cookies.GetCookieHeader(origin), StringComparison.Ordinal);
    }

    [Fact]
    public void PreviewPreservesUpstreamBearerAuthWithoutAcceptingBrowserCookiesOrInternalProxyHeaders()
    {
        Assert.False(ConnectRequestPolicy.AllowHeader("Authorization"));
        Assert.True(ConnectRequestPolicy.AllowPreviewHeader("Authorization"));
        Assert.False(ConnectRequestPolicy.AllowPreviewHeader("Cookie"));
        Assert.False(ConnectRequestPolicy.AllowPreviewHeader("Host"));
        Assert.False(ConnectRequestPolicy.AllowPreviewHeader("X-MidTerm-Internal-Proxy"));
    }
}
