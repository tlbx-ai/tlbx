using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.Extensions.Time.Testing;
using Microsoft.AspNetCore.Http;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class AuthServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SettingsService _settingsService;
    private readonly FakeTimeProvider _timeProvider;
    private readonly ApiKeyService _apiKeyService;
    private readonly AuthService _authService;

    public AuthServiceTests()
    {
        // SettingsService creates WindowsSecretStorage (DPAPI) when WINDOWS is defined,
        // which fails at runtime on non-Windows platforms. Skip setup there.
        if (!OperatingSystem.IsWindows())
        {
            _tempDir = string.Empty;
            _settingsService = null!;
            _timeProvider = null!;
            _apiKeyService = null!;
            _authService = null!;
            return;
        }

        _tempDir = Path.Combine(Path.GetTempPath(), $"midterm_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _settingsService = new SettingsService(_tempDir);
        _timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _apiKeyService = new ApiKeyService(_settingsService, _timeProvider);
        _authService = new AuthService(_settingsService, _apiKeyService, _timeProvider);
    }

    private static bool IsWindows => OperatingSystem.IsWindows();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void LinkRestoresOnlyTheSignedInDeviceAndHonorsExpiryAndPasswordRotation()
    {
        if (!IsWindows) return;
        var session = ConnectProtocolTests.SignedInPeer(_authService);
        var other = new ConnectPeerSession(_authService);
        Assert.Null(other.GetToken());
        var token = session.GetToken();
        Assert.True(_authService.TryValidateSessionToken(token, out _, out var id));
        _timeProvider.Advance(TimeSpan.FromDays(7));
        using var refresh = ConnectProtocolTests.LoginResponse(_authService.RenewSessionToken(id));
        session.ObserveResponse("POST", "/api/auth/refresh", token, refresh);
        _timeProvider.Advance(TimeSpan.FromDays(2));
        Assert.False(_authService.ValidateSessionToken(token));
        Assert.NotNull(session.GetToken());
        _timeProvider.Advance(AuthService.SessionTokenValidity);
        Assert.Null(session.GetToken());

        session = ConnectProtocolTests.SignedInPeer(_authService);
        _authService.InvalidateAllSessions();
        Assert.Null(session.GetToken());
    }

    [Fact]
    public void LinkStreamsFollowSessionExpiryRevocationAndPasswordRotation()
    {
        if (!IsWindows) return;
        var first = ConnectProtocolTests.SignedInPeer(_authService);
        var second = ConnectProtocolTests.SignedInPeer(_authService);
        var firstClosed = 0;
        var secondClosed = 0;
        using var a = first.TrackLifetime(first.GetToken()!, () => firstClosed++);
        using var b = second.TrackLifetime(second.GetToken()!, () => secondClosed++);
        first.Revoke();
        Assert.Equal(1, firstClosed);
        Assert.Equal(0, secondClosed);
        _authService.InvalidateAllSessions();
        Assert.Equal(1, firstClosed);
        Assert.Equal(1, secondClosed);
        var third = ConnectProtocolTests.SignedInPeer(_authService);
        var expired = false;
        using var c = third.TrackLifetime(third.GetToken()!, () => expired = true);
        _timeProvider.Advance(AuthService.SessionTokenValidity + TimeSpan.FromSeconds(1));
        Assert.True(expired);
    }

    [Fact]
    public void LinkRejectsUnrelatedCookiesAndCannotRestoreAnInvalidatedLogin()
    {
        if (!IsWindows) return;
        var session = new ConnectPeerSession(_authService);
        using var response = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
        session.ObserveResponse("POST", "/api/sessions", null, response);
        session.ObserveResponse("POST", "/api/auth/refresh", null, response);
        Assert.Null(session.GetToken());
        response.StatusCode = System.Net.HttpStatusCode.Unauthorized;
        session.ObserveResponse("POST", "/api/auth/login", null, response);
        Assert.Null(session.GetToken());
        response.StatusCode = System.Net.HttpStatusCode.OK;
        session.ObserveResponse("POST", "/api/auth/login", null, response);
        var current = session.GetToken();
        Assert.True(_authService.TryValidateSessionToken(current, out _, out var id));
        using var refresh = ConnectProtocolTests.LoginResponse(_authService.RenewSessionToken(id));
        _authService.RevokeSessionToken(current);
        session.ObserveResponse("POST", "/api/auth/refresh", current, refresh);
        Assert.Null(session.GetToken());
        session.Revoke();
        using var lateLogin = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
        session.ObserveResponse("POST", "/api/auth/login", null, lateLogin);
        Assert.Null(session.GetToken());
    }

    [Fact]
    public void LinkPeerSessionPersistsAcrossRestartAndHonorsLogoutExpiryPasswordRotationAndRevocation()
    {
        if (!IsWindows) return;
        const string scopeId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string nodeId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string peerA = "cccccccccccccccccccccccccccccccc";
        const string peerB = "dddddddddddddddddddddddddddddddd";
        const string nodeToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        ConnectV3ScopeConfiguration MakeConfig(params string[] revoked) => new(
            "https://lnk.tlbx.ai", scopeId, "test", "pub", "meta",
            nodeId, "priv", "nodepub", nodeToken, "box", "off", 1, revoked);

        void StoreConfig(ConnectV3ScopeConfiguration cfg) =>
            _settingsService.SecretStorage.SetSecret(
                "connect.scope.v3",
                JsonSerializer.Serialize(cfg, ConnectV3JsonContext.Default.ConnectV3ScopeConfiguration));

        ConnectV3Service CreateService() => new(
            _settingsService,
            _authService,
            new ServerBindingInfo(2100, "127.0.0.1"),
            new BrowserPreviewOriginService(2100),
            new BrowserPreviewRegistry());

        var cfg = MakeConfig();
        StoreConfig(cfg);

        // 1. Login persists across service restart (simulated tlbx update) for signed-in peer only.
        string? tokenA;
        using (var first = CreateService())
        {
            var peerSession = first.GetPeerSession(cfg, peerA);
            using var login = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
            peerSession.ObserveResponse("POST", "/api/auth/login", null, login);
            tokenA = peerSession.GetToken();
            Assert.NotNull(tokenA);
        }

        using (var restarted = CreateService())
        {
            Assert.Equal(tokenA, restarted.GetPeerSession(cfg, peerA).GetToken());
            Assert.Null(restarted.GetPeerSession(cfg, peerB).GetToken());

            // 2. Logout clears persisted token so a subsequent restart requires login again.
            using var logout = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            restarted.GetPeerSession(cfg, peerA).ObserveResponse("POST", "/api/auth/logout", tokenA, logout);
            Assert.Null(restarted.GetPeerSession(cfg, peerA).GetToken());
            Assert.Null(_settingsService.SecretStorage.GetSecret(ConnectV3Service.PeerSessionsSecretKey));
        }

        using (var afterLogout = CreateService())
        {
            Assert.Null(afterLogout.GetPeerSession(cfg, peerA).GetToken());

            // 3. Password rotation invalidates persisted token on restart.
            using var login = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
            afterLogout.GetPeerSession(cfg, peerA).ObserveResponse("POST", "/api/auth/login", null, login);
            Assert.NotNull(_settingsService.SecretStorage.GetSecret(ConnectV3Service.PeerSessionsSecretKey));
        }

        _authService.InvalidateAllSessions();
        using (var afterPasswordChange = CreateService())
        {
            Assert.Null(afterPasswordChange.GetPeerSession(cfg, peerA).GetToken());
            Assert.Null(_settingsService.SecretStorage.GetSecret(ConnectV3Service.PeerSessionsSecretKey));

            // 4. Expiry invalidates persisted token on restart.
            using var login = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
            afterPasswordChange.GetPeerSession(cfg, peerA).ObserveResponse("POST", "/api/auth/login", null, login);
        }

        _timeProvider.Advance(AuthService.SessionTokenValidity + TimeSpan.FromSeconds(1));
        using (var afterExpiry = CreateService())
        {
            Assert.Null(afterExpiry.GetPeerSession(cfg, peerA).GetToken());
            Assert.Null(_settingsService.SecretStorage.GetSecret(ConnectV3Service.PeerSessionsSecretKey));

            // 5. Revoked peer is not restored after restart.
            using var login = ConnectProtocolTests.LoginResponse(_authService.CreateSessionToken());
            afterExpiry.GetPeerSession(cfg, peerA).ObserveResponse("POST", "/api/auth/login", null, login);
        }

        StoreConfig(MakeConfig(peerA));
        using (var afterRevocation = CreateService())
        {
            Assert.Throws<InvalidOperationException>(() => afterRevocation.GetPeerSession(MakeConfig(peerA), peerA));
            Assert.Null(_settingsService.SecretStorage.GetSecret(ConnectV3Service.PeerSessionsSecretKey));
        }
    }

    [Fact]
    public void PasswordOperations_AreBoundedAndReleaseTheirSlot()
    {
        if (!IsWindows) return;
        using (var first = _authService.TryBeginPasswordOperation())
        {
            Assert.NotNull(first);
            using var rejected = _authService.TryBeginPasswordOperation();
            Assert.Null(rejected);
        }
        using var next = _authService.TryBeginPasswordOperation();
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(9, false)]
    [InlineData(10, true)]
    [InlineData(14, true)]
    [InlineData(15, true)]
    [InlineData(1024, true)]
    [InlineData(1025, false)]
    public void NewPasswordPolicy_BoundsLength(int length, bool valid)
    {
        Assert.Equal(valid, AuthService.ValidateNewPassword(new string('a', length)) is null);
    }

    [Fact]
    public void PasswordHash_UsesCurrentWorkFactorAndIdentifiesLegacyHashes()
    {
        Assert.StartsWith("$PBKDF2$600000$", AuthService.HashPasswordStatic("passphrase for this test"), StringComparison.Ordinal);
        Assert.True(AuthService.NeedsPasswordHashUpgrade("$PBKDF2$100000$salt$hash"));
        Assert.False(AuthService.NeedsPasswordHashUpgrade("$PBKDF2$600000$salt$hash"));
    }

    [Fact]
    public void HashPassword_ProducesDifferentHashesForSamePassword()
    {
        if (!IsWindows) return;
        var password = "TestPassword";

        var hash1 = _authService.HashPassword(password);
        var hash2 = _authService.HashPassword(password);

        Assert.NotEqual(hash1, hash2, StringComparer.Ordinal);
    }

    [Fact]
    public void VerifyPassword_WrongPassword_ReturnsFalse()
    {
        if (!IsWindows) return;
        var hash = _authService.HashPassword("CorrectPassword");

        var result = _authService.VerifyPassword("WrongPassword", hash);

        Assert.False(result);
    }

    [Fact]
    public void VerifyPassword_CorruptedHash_ReturnsFalse()
    {
        if (!IsWindows) return;
        var corruptedHash = "$PBKDF2$100000$invalidbase64$alsonotvalid";

        var result = _authService.VerifyPassword("AnyPassword", corruptedHash);

        Assert.False(result);
    }

    [Fact]
    public void VerifyPassword_MalformedHash_ReturnsFalse()
    {
        if (!IsWindows) return;
        var malformedHash = "notavalidhash";

        var result = _authService.VerifyPassword("AnyPassword", malformedHash);

        Assert.False(result);
    }

    [Fact]
    public void RateLimit_LoginSequence_AccumulatesFailuresAcrossChecks()
    {
        if (!IsWindows) return;
        const string ip = "192.0.2.10";
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Assert.False(_authService.IsRateLimited(ip));
            _authService.RecordFailedAttempt(ip);
        }
        Assert.True(_authService.IsRateLimited(ip));
        _timeProvider.Advance(TimeSpan.FromSeconds(31));
        Assert.False(_authService.IsRateLimited(ip));
        _authService.RecordFailedAttempt(ip);
        Assert.True(_authService.IsRateLimited(ip));
    }

    [Fact]
    public void RateLimit_InactiveFailures_ExpireAfterObservationWindow()
    {
        if (!IsWindows) return;
        const string ip = "192.0.2.11";
        _authService.RecordFailedAttempt(ip);
        _timeProvider.Advance(TimeSpan.FromMinutes(16));
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.False(_authService.IsRateLimited(ip));
            _authService.RecordFailedAttempt(ip);
        }
        Assert.False(_authService.IsRateLimited(ip));
    }

    [Fact]
    public void RateLimit_TenFailures_5MinuteLockout()
    {
        if (!IsWindows) return;
        var ip = "192.168.1.3";

        for (var i = 0; i < 10; i++)
        {
            _authService.RecordFailedAttempt(ip);
        }

        Assert.True(_authService.IsRateLimited(ip));

        var remaining = _authService.GetRemainingLockout(ip);
        Assert.NotNull(remaining);
        Assert.True(remaining.Value.TotalMinutes <= 5);
        Assert.True(remaining.Value.TotalMinutes > 0.5);
    }

    [Fact]
    public void RateLimit_ResetAttempts_ClearsLockout()
    {
        if (!IsWindows) return;
        var ip = "192.168.1.4";

        for (var i = 0; i < 5; i++)
        {
            _authService.RecordFailedAttempt(ip);
        }
        Assert.True(_authService.IsRateLimited(ip));

        _authService.ResetAttempts(ip);

        Assert.False(_authService.IsRateLimited(ip));
        Assert.Null(_authService.GetRemainingLockout(ip));
    }

    [Fact]
    public void RateLimit_5MinLockoutExpires_AfterTime()
    {
        if (!IsWindows) return;
        var ip = "192.168.1.6";

        for (var i = 0; i < 10; i++)
        {
            _authService.RecordFailedAttempt(ip);
        }
        Assert.True(_authService.IsRateLimited(ip));

        _timeProvider.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));

        Assert.False(_authService.IsRateLimited(ip));
    }

    [Fact]
    public void SessionToken_InvalidAfterEightDays()
    {
        if (!IsWindows) return;
        var token = _authService.CreateSessionToken();

        _timeProvider.Advance(TimeSpan.FromDays(8) + TimeSpan.FromMinutes(1));

        Assert.False(_authService.ValidateSessionToken(token));
    }

    [Fact]
    public void SessionToken_TamperedSignature_Invalid()
    {
        if (!IsWindows) return;
        var token = _authService.CreateSessionToken();
        var parts = token.Split(':');
        var tamperedToken = $"{parts[0]}:{parts[1]}:tampered_signature";

        Assert.False(_authService.ValidateSessionToken(tamperedToken));
    }

    [Fact]
    public void SessionToken_TamperedTimestamp_Invalid()
    {
        if (!IsWindows) return;
        var token = _authService.CreateSessionToken();
        var parts = token.Split(':');
        var tamperedToken = $"9999999999:{parts[1]}:{parts[2]}";

        Assert.False(_authService.ValidateSessionToken(tamperedToken));
    }

    [Fact]
    public void SessionToken_MalformedToken_Invalid()
    {
        if (!IsWindows) return;
        Assert.False(_authService.ValidateSessionToken("notavalidtoken"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuthenticateRequest_MissingPassword_NeverGrantsOpenAccess(bool enabled)
    {
        if (!IsWindows) return;
        var settings = _settingsService.Load();
        settings.AuthenticationEnabled = enabled;
        settings.PasswordHash = null;
        _settingsService.Save(settings);
        var context = new DefaultHttpContext();
        Assert.Equal(RequestAuthMethod.None, _authService.AuthenticateRequest(context.Request));
        context.Request.Headers.Cookie = $"{AuthService.SessionCookieName}={_authService.CreateSessionToken()}";
        Assert.Equal(RequestAuthMethod.None, _authService.AuthenticateRequest(context.Request));
    }

    [Fact]
    public void AuthenticateRequest_DisabledFlag_CannotBypassPassword()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var settings = _settingsService.Load();
        settings.AuthenticationEnabled = false;
        _settingsService.Save(settings);
        Assert.Equal(RequestAuthMethod.None, _authService.AuthenticateRequest(new DefaultHttpContext().Request));
    }

    [Fact]
    public void AuthenticateRequest_BearerApiKey_ReturnsApiKey()
    {
        if (!IsWindows) return;

        var settings = _settingsService.Load();
        settings.AuthenticationEnabled = true;
        settings.PasswordHash = AuthService.HashPasswordStatic("Secret123");
        _settingsService.Save(settings);

        var created = _apiKeyService.CreateApiKey("Primary Agent");
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {created.Token}";

        var result = _authService.AuthenticateRequest(context.Request);

        Assert.Equal(RequestAuthMethod.ApiKey, result);
    }

    [Fact]
    public void AuthenticateRequest_XApiKeyHeader_ReturnsApiKey()
    {
        if (!IsWindows) return;

        var settings = _settingsService.Load();
        settings.AuthenticationEnabled = true;
        settings.PasswordHash = AuthService.HashPasswordStatic("Secret123");
        _settingsService.Save(settings);

        var created = _apiKeyService.CreateApiKey("Secondary Agent");
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = created.Token;

        var result = _authService.AuthenticateRequest(context.Request);

        Assert.Equal(RequestAuthMethod.ApiKey, result);
    }

    [Fact]
    public void AuthenticateRequestWithContext_SessionCookie_ExposesEightDayLease()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var token = _authService.CreateSessionToken();
        var context = CreateCookieContext(token);

        var result = _authService.AuthenticateRequestWithContext(context.Request);

        Assert.Equal(RequestAuthMethod.SessionCookie, result.Method);
        Assert.NotNull(result.SessionTokenId);
        Assert.NotNull(result.ExpiresAtUtc);
        Assert.InRange(
            (result.ExpiresAtUtc.Value - _timeProvider.GetUtcNow()).TotalSeconds,
            AuthService.SessionTokenValidity.TotalSeconds - 1,
            AuthService.SessionTokenValidity.TotalSeconds);
    }

    [Fact]
    public void LegacySessionToken_RenewsIntoStableSessionIdentity()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        _ = _authService.CreateSessionToken();
        var settings = _settingsService.Load();
        var timestamp = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        using var hmac = new HMACSHA256(Convert.FromBase64String(settings.SessionSecret!));
        var signature = Convert.ToBase64String(hmac.ComputeHash(
            Encoding.UTF8.GetBytes(timestamp.ToString(CultureInfo.InvariantCulture))));
        var legacyToken = string.Create(CultureInfo.InvariantCulture, $"{timestamp}:{signature}");

        var legacyAuthentication = _authService.AuthenticateRequestWithContext(
            CreateCookieContext(legacyToken).Request);
        var renewedToken = _authService.RenewSessionToken(legacyAuthentication.SessionTokenId!);
        var renewedAuthentication = _authService.AuthenticateRequestWithContext(
            CreateCookieContext(renewedToken).Request);

        Assert.Equal(RequestAuthMethod.SessionCookie, legacyAuthentication.Method);
        Assert.Equal(legacyAuthentication.SessionTokenId, renewedAuthentication.SessionTokenId);
        Assert.Equal(3, renewedToken.Split(':').Length);
    }

    [Fact]
    public void SessionRenewal_ExtendsExistingWebSocketLease()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var token = _authService.CreateSessionToken();
        var authentication = _authService.AuthenticateRequestWithContext(CreateCookieContext(token).Request);
        using var webSocket = new RecordingWebSocket();
        using var lease = _authService.TrackWebSocketAuthentication(authentication, webSocket);

        _timeProvider.Advance(TimeSpan.FromDays(7));
        _ = _authService.RenewSessionToken(authentication.SessionTokenId!);
        _timeProvider.Advance(TimeSpan.FromDays(2));

        Assert.Equal(WebSocketState.Open, webSocket.State);
    }

    [Fact]
    public void RenewedSessionToken_RevokesEntireSessionLineage()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var originalToken = _authService.CreateSessionToken();
        var authentication = _authService.AuthenticateRequestWithContext(CreateCookieContext(originalToken).Request);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        var renewedToken = _authService.RenewSessionToken(authentication.SessionTokenId!);
        using var webSocket = new RecordingWebSocket();
        using var lease = _authService.TrackWebSocketAuthentication(authentication, webSocket);

        _authService.RevokeSessionToken(renewedToken);

        Assert.False(_authService.ValidateSessionToken(originalToken));
        Assert.False(_authService.ValidateSessionToken(renewedToken));
        Assert.Equal((WebSocketCloseStatus)4401, webSocket.CloseStatus);
    }

    [Fact]
    public void RevokeSessionToken_InvalidatesTokenAndClosesItsWebSocketLease()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var token = _authService.CreateSessionToken();
        var authentication = _authService.AuthenticateRequestWithContext(CreateCookieContext(token).Request);
        using var webSocket = new RecordingWebSocket();
        using var lease = _authService.TrackWebSocketAuthentication(authentication, webSocket);

        _authService.RevokeSessionToken(token);

        Assert.False(_authService.ValidateSessionToken(token));
        Assert.Equal((WebSocketCloseStatus)4401, webSocket.CloseStatus);
        Assert.Equal("Authentication revoked", webSocket.CloseStatusDescription);
    }

    [Fact]
    public void WebSocketLease_ClosesAtTokenExpiry()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var token = _authService.CreateSessionToken();
        var authentication = _authService.AuthenticateRequestWithContext(CreateCookieContext(token).Request);
        using var webSocket = new RecordingWebSocket();
        using var lease = _authService.TrackWebSocketAuthentication(authentication, webSocket);

        _timeProvider.Advance(AuthService.SessionTokenValidity + TimeSpan.FromSeconds(1));

        Assert.Equal((WebSocketCloseStatus)4401, webSocket.CloseStatus);
        Assert.Equal("Authentication expired", webSocket.CloseStatusDescription);
    }

    [Fact]
    public void InvalidateAllSessions_ClosesExistingSessionWebSocketLease()
    {
        if (!IsWindows) return;
        EnableAuthentication();
        var token = _authService.CreateSessionToken();
        var authentication = _authService.AuthenticateRequestWithContext(CreateCookieContext(token).Request);
        using var webSocket = new RecordingWebSocket();
        using var lease = _authService.TrackWebSocketAuthentication(authentication, webSocket);

        _authService.InvalidateAllSessions();

        Assert.False(_authService.ValidateSessionToken(token));
        Assert.Equal((WebSocketCloseStatus)4401, webSocket.CloseStatus);
        Assert.Equal("Authentication invalidated", webSocket.CloseStatusDescription);
    }

    private void EnableAuthentication()
    {
        var settings = _settingsService.Load();
        settings.AuthenticationEnabled = true;
        settings.PasswordHash = AuthService.HashPasswordStatic("Secret123");
        _settingsService.Save(settings);
    }

    private static DefaultHttpContext CreateCookieContext(string token)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Cookie = $"{AuthService.SessionCookieName}={token}";
        return context;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ApiKeyRevocation_ClosesItsSocketIncludingHandshakeRace(bool revokeBeforeTracking)
    {
        if (!IsWindows) return;
        var settings = _settingsService.Load();
        settings.PasswordHash = "configured";
        _settingsService.Save(settings);
        var key = _apiKeyService.CreateApiKey("socket");
        var otherKey = _apiKeyService.CreateApiKey("other");
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = $"Bearer {key.Token}";
        var authentication = _authService.AuthenticateRequestWithContext(context.Request);
        Assert.Equal(key.ApiKey.Id, authentication.ApiKeyId);
        using var socket = new RecordingWebSocket();
        if (revokeBeforeTracking) _apiKeyService.DeleteApiKey(key.ApiKey.Id);
        using var lease = _authService.TrackWebSocketAuthentication(authentication, socket);
        if (!revokeBeforeTracking)
        {
            _apiKeyService.DeleteApiKey(otherKey.ApiKey.Id);
            Assert.Equal(WebSocketState.Open, socket.State);
            _apiKeyService.DeleteApiKey(key.ApiKey.Id);
        }
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;

        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
