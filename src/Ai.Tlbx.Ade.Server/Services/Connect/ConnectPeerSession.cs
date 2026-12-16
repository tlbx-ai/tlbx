using Microsoft.Net.Http.Headers;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>
/// The device proof opens a transport, not a tlbx session. Keep the password-backed
/// cookie on this host, shared only by reconnects of the same verified scope peer.
/// </summary>
internal sealed class ConnectPeerSession
{
    private readonly AuthService _auth;
    private readonly Action? _onChanged;
    private readonly Lock _gate = new();
    private string? _token;
    private bool _revoked;

    public ConnectPeerSession(AuthService auth, string? initialToken = null, Action? onChanged = null)
    {
        _auth = auth;
        _onChanged = onChanged;
        if (initialToken is not null && _auth.ValidateSessionToken(initialToken))
        {
            _token = initialToken;
        }
    }

    public string? GetToken()
    {
        var cleared = false;
        string? token;
        lock (_gate)
        {
            if (_token is not null && !_auth.ValidateSessionToken(_token))
            {
                _token = null;
                cleared = true;
            }
            token = _token;
        }
        if (cleared) _onChanged?.Invoke();
        return token;
    }

    internal string? ReadValidTokenForPersistence()
    {
        lock (_gate)
        {
            if (_revoked) return null;
            if (_token is not null && !_auth.ValidateSessionToken(_token)) _token = null;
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
            var cleared = false;
            lock (_gate)
            {
                if (_token is not null && _token == sentToken)
                {
                    _token = null;
                    cleared = true;
                }
            }
            if (cleared) _onChanged?.Invoke();
            return;
        }
        if (path is not ("/api/auth/login" or "/api/auth/change-password" or "/api/auth/refresh")
            || !response.Headers.TryGetValues(HeaderNames.SetCookie, out var cookies)) return;

        foreach (var header in cookies.Reverse())
        {
            if (!SetCookieHeaderValue.TryParse(header, out var cookie)
                || cookie.Name.Value != AuthService.SessionCookieName || cookie.Value.Value is not { } value) continue;
            var token = Uri.UnescapeDataString(value);
            var updated = false;
            lock (_gate)
            {
                if (_revoked || !_auth.TryValidateSessionToken(token, out _, out var id)) return;
                if (path == "/api/auth/refresh" &&
                    (_token != sentToken || !_auth.TryValidateSessionToken(sentToken, out _, out var oldId) || id != oldId))
                    return;

                if (path != "/api/auth/refresh" && _token != token)
                    _auth.RevokeSessionToken(_token);
                if (_token != token)
                {
                    _token = token;
                    updated = true;
                }
            }
            if (updated) _onChanged?.Invoke();
            return;
        }
    }

    public IDisposable TrackLifetime(string token, Action onExpired) =>
        _auth.TrackSessionLifetime(token, onExpired);

    public void Revoke()
    {
        lock (_gate)
        {
            _revoked = true;
            _auth.RevokeSessionToken(_token);
            _token = null;
        }
    }
}
