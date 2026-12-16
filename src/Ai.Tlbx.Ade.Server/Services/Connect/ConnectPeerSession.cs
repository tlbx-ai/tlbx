using Microsoft.Net.Http.Headers;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// The device proof opens a transport, not a tlbx session. Keep the password-backed
/// cookie on this host, shared only by reconnects of the same verified scope peer.
/// </summary>
internal sealed class ConnectPeerSession(AuthService auth)
{
    private readonly Lock _gate = new();
    private string? _token;
    private bool _revoked;

    public string? GetToken()
    {
        lock (_gate)
        {
            if (!auth.ValidateSessionToken(_token)) _token = null;
            return _token;
        }
    }

    // Only the pinned local listener can set credentials. A preview, arbitrary
    // proxied response or delayed refresh must never sign in a peer.
    public void ObserveResponse(string method, string path, string? sentToken, HttpResponseMessage response)
    {
        if (method != "POST" || !response.IsSuccessStatusCode) return;
        if (path == "/api/auth/logout")
        {
            lock (_gate)
            {
                if (_token == sentToken) _token = null;
            }
            return;
        }
        if (path is not ("/api/auth/login" or "/api/auth/change-password" or "/api/auth/refresh")
            || !response.Headers.TryGetValues(HeaderNames.SetCookie, out var cookies)) return;

        foreach (var header in cookies.Reverse())
        {
            if (!SetCookieHeaderValue.TryParse(header, out var cookie)
                || cookie.Name.Value != AuthService.SessionCookieName || cookie.Value.Value is not { } value) continue;
            var token = Uri.UnescapeDataString(value);
            lock (_gate)
            {
                if (_revoked || !auth.TryValidateSessionToken(token, out _, out var id)) return;
                if (path == "/api/auth/refresh" &&
                    (_token != sentToken || !auth.TryValidateSessionToken(sentToken, out _, out var oldId) || id != oldId))
                    return;

                if (path != "/api/auth/refresh" && _token != token)
                    auth.RevokeSessionToken(_token);
                _token = token;
            }
            return;
        }
    }

    public IDisposable TrackLifetime(string token, Action onExpired) =>
        auth.TrackSessionLifetime(token, onExpired);

    public void Revoke()
    {
        lock (_gate)
        {
            _revoked = true;
            auth.RevokeSessionToken(_token);
            _token = null;
        }
    }
}
