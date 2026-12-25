using System.IO.Compression;
using System.Buffers;
using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.WebPreview;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Startup;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

/// <summary>Routes authenticated peer traffic only to this installation, never an arbitrary destination.</summary>
internal sealed class ConnectTunnel : IAsyncDisposable
{
    private const int MaximumBody = 20 * 1024 * 1024;
    internal const int StreamThreshold = 256 * 1024;
    internal const int StreamChunkSize = 128 * 1024;
    private readonly Uri _origin;
    private readonly Uri? _previewOrigin;
    private readonly BrowserPreviewRegistry _previewRegistry;
    private readonly string _browserClientId = Guid.NewGuid().ToString("D");
    private readonly ConnectTunnelLink _link;
    private readonly Func<string, ConnectTunnel?>? _claimResumable;
    private readonly Func<ConnectTunnel, string>? _registerResumable;
    private readonly Action<string>? _onDetached;
    private readonly Action<string>? _onEnded;
    private readonly SemaphoreSlim _dispatchGate = new(1, 1);
    private ConnectResumableStream? _stream;
    private string? _resumeToken;
    private ConnectTunnel? _resumed;
    private readonly HttpClient _http;
    private readonly ConnectPeerSession _session;
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _requestSlots = new(16, 16);
    private readonly ConcurrentDictionary<string, ConnectWebSocketRelay> _sockets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requestCancels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConnectPreviewClient> _previews = new(StringComparer.Ordinal);
    private readonly Lock _previewGate = new();
    private readonly Lock _socketGate = new();
    private Action? _onSignedIn;
    private bool _binaryFrames;
    private bool _disposed;

    public ConnectTunnel(ServerBindingInfo binding, BrowserPreviewOriginService previewOrigin, BrowserPreviewRegistry previewRegistry,
        ConnectPeerSession session, HttpClient http,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> send, ConnectV3PeerAuthentication peer, CancellationToken ct,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task>? sendBulk = null, Func<bool>? bulkOpen = null,
        Action? onSignedIn = null, Func<string, ConnectTunnel?>? claimResumable = null,
        Func<ConnectTunnel, string>? registerResumable = null, Action<string>? onDetached = null, Action<string>? onEnded = null)
    {
        var host = binding.BindAddress is "0.0.0.0" or "*" or "+" ? "127.0.0.1"
            : binding.BindAddress == "::" ? "::1" : binding.BindAddress;
        _origin = new UriBuilder("https", host, binding.Port).Uri;
        _previewOrigin = previewOrigin.IsEnabled ? new UriBuilder("https", host, previewOrigin.PreviewPort).Uri : null;
        _previewRegistry = previewRegistry;
        _session = session;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _link = new ConnectTunnelLink(send, peer, sendBulk, bulkOpen, ct);
        _claimResumable = claimResumable;
        _registerResumable = registerResumable;
        _onDetached = onDetached;
        _onEnded = onEnded;
        _onSignedIn = onSignedIn;
        _http = http;
    }

    internal static HttpClientHandler CreateLoopbackHandler() => new()
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ServerCertificateCustomValidationCallback = static (_, cert, _, _) => IsOwnCertificate(cert)
        };

    private static bool IsOwnCertificate(X509Certificate? certificate)
    {
        var own = ServerSetup.LoadedCertificate;
        return own is not null && certificate is not null
            && own.RawData.AsSpan().SequenceEqual(certificate.GetRawCertData());
    }

    public Task BeginAuthenticationAsync() => SendDirectAsync(_link, _link.Peer.CreateChallenge(), _link.Lifetime);

    public async Task ReceiveFrameAsync(ReadOnlyMemory<byte> frame)
    {
        if (!_link.Peer.Authenticated && (frame.Length < ConnectFrames.HeaderSize || frame.Span[0] != ConnectFrames.JsonFrameVersion || BinaryPrimitives.ReadUInt32LittleEndian(frame.Span[9..]) > 4096))
            throw new InvalidDataException("Unauthenticated Connect frame exceeds the authentication limit.");
        var completed = _link.Frames.ReceiveFrame(frame.Span);
        if (completed is null) return;
        ConnectEnvelope message;
        ReadOnlyMemory<byte>? rawPayload = null;
        if (completed.Value.Version == ConnectFrames.BinaryEnvelopeVersion)
        {
            if (!_link.Peer.Authenticated)
                throw new InvalidDataException("Binary Connect frame received before authentication.");
            var (metadataUtf8, payload) = ConnectFrames.UnpackBinaryEnvelope(completed.Value.Payload);
            message = JsonSerializer.Deserialize(metadataUtf8.Span, ConnectJsonContext.Default.ConnectEnvelope)
                ?? throw new InvalidDataException("Empty Connect request.");
            rawPayload = payload;
        }
        else
        {
            message = JsonSerializer.Deserialize(completed.Value.Payload, ConnectJsonContext.Default.ConnectEnvelope)
                ?? throw new InvalidDataException("Empty Connect request.");
        }
        if (!_link.Peer.Authenticated)
        {
            _link.Peer.AcceptProof(message);
            await CompleteHandshakeAsync(message);
            return;
        }
        await (_resumed ?? this).ReceiveEnvelopeAsync(_link, message, rawPayload, completed.Value.Payload.Length);
    }

    private async Task CompleteHandshakeAsync(ConnectEnvelope proof)
    {
        _binaryFrames = proof.BinaryFrames == true;
        // An older browser omits the field. It keeps the plain, single-transport session.
        if (proof.Resume is null || !_binaryFrames || _registerResumable is null)
        {
            await SendDirectAsync(_link, AuthOk(), _link.Lifetime);
            return;
        }

        if (proof.Resume.Length == 64 && _claimResumable?.Invoke(proof.Resume) is { } resumed)
        {
            // Only a signed-in transport prepares the next standby worker.
            if (_session.GetToken() is not null) Interlocked.Exchange(ref _onSignedIn, null)?.Invoke();
            _resumed = resumed;
            await resumed.ResumeAsync(_link, proof.Ack ?? 0);
            return;
        }

        _stream = new ConnectResumableStream(_lifetime.Token);
        _resumeToken = _registerResumable(this);
        _stream.Attach(_link);
        var authOk = AuthOk();
        authOk.Resume = _resumeToken;
        await SendDirectAsync(_link, authOk, _link.Lifetime);
        await _stream.ReplayAsync(_link);
    }

    private ConnectEnvelope AuthOk() => new()
    {
        Type = "authOk",
        BodyEncoding = "gzip",
        BulkHttp = _link.HasBulk ? true : null,
        BinaryFrames = _binaryFrames ? true : null
    };

    private async Task ResumeAsync(ConnectTunnelLink link, long acknowledged)
    {
        var stream = _stream!;
        stream.Attach(link)?.Cancel();
        stream.Acknowledge(acknowledged);
        var authOk = AuthOk();
        authOk.Resume = _resumeToken;
        authOk.Resumed = true;
        authOk.Ack = stream.Received;
        await SendDirectAsync(link, authOk, link.Lifetime);
        // Replay can exceed the send window. Keep receiving, because the
        // acknowledgements which open that window use the same frame reader.
        _ = stream.ReplayAsync(link);
    }

    private async Task ReceiveEnvelopeAsync(ConnectTunnelLink link, ConnectEnvelope message, ReadOnlyMemory<byte>? rawPayload, int size)
    {
        if (message.Ack is { } acknowledged) _stream?.Acknowledge(acknowledged);
        if (message.Type == "ack") return;
        if (message.Type == "session-end")
        {
            if (_resumeToken is not null) _onEnded?.Invoke(_resumeToken);
            return;
        }
        if (string.IsNullOrEmpty(message.Id) || message.Id.Length > 100 || message.Id.Any(char.IsControl))
            throw new InvalidDataException("Invalid Connect request identifier.");
        if (message.Type == "ping")
        {
            await SendDirectAsync(link, new ConnectEnvelope { Type = "pong", Id = message.Id, Ack = _stream?.Received }, link.Lifetime);
            return;
        }
        if (_stream is null)
        {
            await DispatchEnvelopeAsync(message, rawPayload);
            return;
        }
        // During a transport change both readers can deliver. Accept and dispatch
        // as one step, so a local socket sees every message once and in order.
        long? acknowledge;
        await _dispatchGate.WaitAsync(_lifetime.Token);
        try
        {
            if (!_stream.Accept(message.Seq ?? 0, size, out acknowledge)) return;
            await DispatchEnvelopeAsync(message, rawPayload);
        }
        finally { _dispatchGate.Release(); }
        if (acknowledge is not null)
            await SendDirectAsync(link, new ConnectEnvelope { Type = "ack", Ack = acknowledge }, link.Lifetime);
    }

    private async Task DispatchEnvelopeAsync(ConnectEnvelope message, ReadOnlyMemory<byte>? rawPayload)
    {
        if (message.Type is "ws-data" or "ws-close" or "ws-ack")
        {
            await DispatchSocketAsync(message, rawPayload, _lifetime.Token);
            return;
        }
        if (message.Type == "http-cancel")
        {
            if (_requestCancels.TryGetValue(message.Id, out var requestCancel))
            {
                try { requestCancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            return;
        }
        if (message.Type is not ("http" or "ws-open"))
            throw new InvalidDataException("Unsupported Connect request type.");
        if (_requests.ContainsKey(message.Id)) throw new InvalidDataException("Duplicate Connect request identifier.");
        if (_requests.Count >= 128)
        {
            // A full resumable window opens only through this reader, so it must not wait here.
            var rejection = RejectBusyAsync(message);
            if (_stream is null) await rejection;
            return;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_requests.TryAdd(message.Id, completion.Task))
            throw new InvalidDataException("Duplicate Connect request identifier.");
        _ = CompleteRequestAsync(message, rawPayload, completion);
    }

    private async Task CompleteRequestAsync(ConnectEnvelope message, ReadOnlyMemory<byte>? rawPayload, TaskCompletionSource completion)
    {
        var entered = false;
        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _requestCancels.TryAdd(message.Id, requestCts);
        var streamStarted = false;
        try
        {
            await _requestSlots.WaitAsync(requestCts.Token);
            entered = true;
            // Authorize after queueing, before resolving a preview, opening a
            // socket or forwarding any protected request to the local listener.
            var token = _session.GetToken();
            if (token is not null) Interlocked.Exchange(ref _onSignedIn, null)?.Invoke();
            if (token is null && !ConnectRequestPolicy.IsLoginRequest(message))
            {
                await SendEnvelopeAsync(message.Type == "http"
                    ? new ConnectEnvelope
                    {
                        Type = "http-result", Id = message.Id, Status = 401,
                        Headers = new(StringComparer.OrdinalIgnoreCase)
                        {
                            [AuthService.AuthRequiredHeaderName] = "true", ["Cache-Control"] = "no-store"
                        }
                    }
                    : new ConnectEnvelope { Type = "ws-close", Id = message.Id, Code = 4401, Reason = "Authentication required." },
                    requestCts.Token);
                return;
            }
            if (message.Type == "http") streamStarted = await ForwardHttpAsync(message, rawPayload, token, requestCts.Token);
            else await OpenSocketAsync(message, token!, requestCts.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || requestCts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or WebSocketException or InvalidDataException or FormatException
            or ArgumentException or IOException or OperationCanceledException or ConnectLocalAccessException)
        {
            try
            {
                if (message.Type == "http" && streamStarted)
                {
                    await SendEnvelopeAsync(new ConnectEnvelope
                    {
                        Type = "http-error",
                        Id = message.Id,
                        Reason = PreviewProxyFailure.Describe(ex, message.Surface == "preview" && _previewOrigin is not null ? _previewOrigin : _origin, "Link tunnel to local tlbx listener")
                    }, _lifetime.Token);
                }
                else
                {
                    await SendEnvelopeAsync(message.Type == "http"
                        ? new ConnectEnvelope
                        {
                            Type = "http-result", Id = message.Id, Status = ex is ConnectLocalAccessException ? 403 : 502,
                            Headers = new(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "text/plain; charset=utf-8" },
                            Body = Convert.ToBase64String(Encoding.UTF8.GetBytes(PreviewProxyFailure.Describe(ex, message.Surface == "preview" && _previewOrigin is not null ? _previewOrigin : _origin, "Link tunnel to local tlbx listener")))
                        }
                        : new ConnectEnvelope { Type = "ws-close", Id = message.Id, Code = ex is ConnectLocalAccessException ? 1008 : 1011, Reason = "Local connection failed." },
                        _lifetime.Token);
                }
            }
            catch (Exception sendException) when (sendException is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally
        {
            _requestCancels.TryRemove(message.Id, out _);
            if (entered) _requestSlots.Release();
            _requests.TryRemove(message.Id, out _);
            completion.TrySetResult();
        }
    }

    private Task RejectBusyAsync(ConnectEnvelope message) => SendEnvelopeAsync(message.Type == "http"
        ? new ConnectEnvelope
        {
            Type = "http-result", Id = message.Id, Status = 429,
            Headers = new(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "text/plain; charset=utf-8", ["Retry-After"] = "1" },
            Body = Convert.ToBase64String(Encoding.UTF8.GetBytes("Too many pending requests. Try again shortly."))
        }
        : new ConnectEnvelope { Type = "ws-close", Id = message.Id, Code = 1008, Reason = "Too many pending requests." }, _lifetime.Token);

    private async Task<bool> ForwardHttpAsync(ConnectEnvelope message, ReadOnlyMemory<byte>? rawPayload, string? token, CancellationToken ct)
    {
        var (destination, preview) = ResolveDestination(message);
        var method = message.Method?.ToUpperInvariant() ?? "GET";
        if (method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS"))
            throw new InvalidDataException("Unsupported HTTP method.");
        // The workspace bridge registers the original frame URL. Serve the
        // normal login document in place so the first navigation stays bound.
        if (token is null && destination.AbsolutePath is "/" or "/index.html")
            destination = new Uri(_origin, "/login.html");
        using var request = new HttpRequestMessage(new HttpMethod(method), destination);
        if (rawPayload is { Length: > 0 } binaryBody)
        {
            if (binaryBody.Length > MaximumBody) throw new InvalidDataException("Connect request body is too large.");
            request.Content = new ByteArrayContent(binaryBody.ToArray());
        }
        else if (message.Body is not null)
        {
            var body = Convert.FromBase64String(message.Body);
            if (body.Length > MaximumBody) throw new InvalidDataException("Connect request body is too large.");
            request.Content = new ByteArrayContent(body);
        }
        if (message.Headers is not null)
        {
            if (message.Headers.Count > 64) throw new InvalidDataException("Too many Connect headers.");
            foreach (var (name, value) in message.Headers)
            {
                if (value.Length > 16384 || value.Any(c => c is '\r' or '\n'))
                    throw new InvalidDataException("Invalid Connect request header.");
                if (name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(AuthService.AuthRequiredHeaderName, StringComparison.OrdinalIgnoreCase)
                    || !(preview is null ? ConnectRequestPolicy.AllowHeader(name) : ConnectRequestPolicy.AllowPreviewHeader(name))) continue;
                if (!request.Headers.TryAddWithoutValidation(name, value) && request.Content is not null)
                    request.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }
        if (preview is null)
        {
            request.Headers.Add("Cookie", ConnectRequestPolicy.BuildNativeCookie(token, _browserClientId, destination, message.Headers));
            request.Headers.Add(AuthService.ExplicitSessionRefreshHeaderName, "1");
        }
        else
        {
            request.Headers.Add("Origin", _previewOrigin!.GetLeftPart(UriPartial.Authority));
            request.Headers.Referrer = new Uri(_previewOrigin, "/webpreview/" + message.PreviewRouteKey + "/");
        }
        using var response = await (preview?.Http ?? _http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (preview is null) _session.ObserveResponse(method, destination.AbsolutePath, token, response);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            if (header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                || (header.Key.Equals(AuthService.AuthRequiredHeaderName, StringComparison.OrdinalIgnoreCase)
                    && (preview is not null || response.StatusCode != HttpStatusCode.Unauthorized))
                || !ConnectRequestPolicy.AllowHeader(header.Key)) continue;
            headers[header.Key] = string.Join(", ", header.Value);
        }
        // An older host that grants access on pairing cannot offer a
        // meaningful sign-out. Mark only password-backed peer responses.
        if (preview is null && response.IsSuccessStatusCode
            && ((method == "POST" && destination.AbsolutePath is "/api/auth/login" or "/api/auth/logout")
                || message.Path is "/api/sessions?localOnly=true" or "/api/computer/snapshot" or "/api/elevated/snapshot"))
            headers[AuthService.AuthRequiredHeaderName] = _session.GetToken() is null ? "true" : "false";
        if (response.Headers.Location is { IsAbsoluteUri: true } location && location.Authority == destination.Authority)
            headers["Location"] = location.PathAndQuery;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var contentLength = response.Content.Headers.ContentLength;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        // Whole-body gzip waits for EOF. EventSource responses stay open until
        // the connection ends, so send each event under the session lease.
        var eventStream = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        if (eventStream && method != "HEAD" && contentLength is null && message.AcceptStream != true)
        {
            await SendEnvelopeAsync(new ConnectEnvelope
            {
                Type = "http-result", Id = message.Id, Status = StatusCodes.Status406NotAcceptable
            }, ct);
            return false;
        }
        // Content-agnostic streaming for any large or unbounded response when the peer supports streaming.
        // Never stream null-body status codes (204/205/304): browsers reject `new Response(stream, { status: 204 })`.
        // Decide streaming before whole-body gzip so large text/HTML documents (> StreamThreshold, e.g. local HTML
        // files with embedded assets) stream cleanly instead of hitting the 20 MB non-streaming buffer cap.
        var isNullBodyStatus = response.StatusCode is HttpStatusCode.NoContent
            or HttpStatusCode.ResetContent
            or HttpStatusCode.NotModified;
        var shouldStream = message.AcceptStream == true
            && !isNullBodyStatus
            && method != "HEAD"
            && (eventStream || contentLength is null || contentLength > StreamThreshold);
        var gzip = !shouldStream && !eventStream && !isNullBodyStatus
            && message.AcceptBodyEncoding == "gzip" && contentLength is not < 1024
            && (mediaType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true
                || mediaType is "application/javascript" or "application/json" or "application/xml" or "application/wasm" or "image/svg+xml");

        if (shouldStream)
        {
            if (contentLength is >= 0)
                headers["Content-Length"] = contentLength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Keep all frames of a single HTTP stream ordered on the same DataChannel.
            // Use the bulk DataChannel when open so large preview/file streams do not block interactive traffic.
            var useBulk = !eventStream;

            await SendEnvelopeAsync(new ConnectEnvelope
            {
                Type = "http-head", Id = message.Id, Status = (int)response.StatusCode, Headers = headers
            }, useBulk, ct);

            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var lease = token is null ? null : _session.TrackLifetime(token, () =>
            {
                try { streamCts.Cancel(); }
                catch (ObjectDisposedException) { }
            });
            var streamToken = streamCts.Token;
            var buffer = ArrayPool<byte>.Shared.Rent(StreamChunkSize);
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, StreamChunkSize), streamToken)) > 0)
                {
                    streamToken.ThrowIfCancellationRequested();
                    if (_binaryFrames)
                    {
                        await SendBinaryEnvelopeAsync(new ConnectEnvelope
                        {
                            Type = "http-chunk", Id = message.Id
                        }, buffer.AsMemory(0, read), useBulk, streamToken);
                    }
                    else
                    {
                        await SendEnvelopeAsync(new ConnectEnvelope
                        {
                            Type = "http-chunk", Id = message.Id, Body = Convert.ToBase64String(buffer, 0, read)
                        }, useBulk, streamToken);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
            {
                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                if (!_lifetime.IsCancellationRequested)
                {
                    try
                    {
                        await SendEnvelopeAsync(new ConnectEnvelope
                        {
                            Type = "http-error",
                            Id = message.Id,
                            Reason = streamToken.IsCancellationRequested && !ct.IsCancellationRequested
                                ? "Authentication required."
                                : PreviewProxyFailure.Describe(ex, message.Surface == "preview" && _previewOrigin is not null ? _previewOrigin : _origin, "Link tunnel stream to local tlbx listener")
                        }, useBulk, _lifetime.Token);
                    }
                    catch (Exception sendEx) when (sendEx is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }

            await SendEnvelopeAsync(new ConnectEnvelope { Type = "http-end", Id = message.Id }, useBulk, ct);
            return true;
        }

        var responseBytes = await ReadBoundedBytesAsync(source, MaximumBody, contentLength, gzip, ct);
        if (_binaryFrames)
        {
            await SendBinaryEnvelopeAsync(new ConnectEnvelope
            {
                Type = "http-result", Id = message.Id, Status = (int)response.StatusCode,
                Headers = headers, BodyEncoding = gzip ? "gzip" : null
            }, responseBytes, ct);
        }
        else
        {
            await SendEnvelopeAsync(new ConnectEnvelope
            {
                Type = "http-result", Id = message.Id, Status = (int)response.StatusCode,
                Headers = headers, Body = Convert.ToBase64String(responseBytes), BodyEncoding = gzip ? "gzip" : null
            }, ct);
        }
        return false;
    }

    private async Task OpenSocketAsync(ConnectEnvelope message, string token, CancellationToken ct)
    {
        var (destination, preview) = ResolveDestination(message);
        if (preview is not null && destination.AbsolutePath == "/ws/browser")
        {
            if (!ConnectRequestPolicy.AuthorizePreviewSocket(_previewRegistry, destination, message.PreviewRouteKey!))
                throw new InvalidDataException("The browser command channel requires this preview's credentials.");
        }
        var builder = new UriBuilder(destination) { Scheme = "wss" };
        var socket = new ClientWebSocket();
        var gzipSocket = string.Equals(message.AcceptBodyEncoding, "gzip", StringComparison.OrdinalIgnoreCase);
        var desktopFlowControl = message.DesktopFlowControl == true && preview is null
            && destination.AbsolutePath == "/ws/desktop";
        var macVnc = desktopFlowControl && OperatingSystem.IsMacOS() &&
            destination.Query.StartsWith("?protocol=vnc&viewWidth=", StringComparison.Ordinal);
        var desktopWindow = macVnc ? ConnectWebSocketRelay.MacVncWindow :
            desktopFlowControl ? ConnectWebSocketRelay.DesktopWindow : 0;
        var owner = new ConnectWebSocketRelay(socket, message.Id, SendEnvelopeAsync, MaximumBody,
            gzipOutbound: gzipSocket, sendBinary: _binaryFrames ? SendBinaryEnvelopeAsync : null,
            desktopWindow: desktopWindow, adaptiveGzip: macVnc);
        var registered = false;
        var started = false;
        try
        {
            socket.Options.RemoteCertificateValidationCallback = static (_, cert, _, _) => IsOwnCertificate(cert);
            if (preview is null) socket.Options.SetRequestHeader("Cookie", ConnectRequestPolicy.BuildNativeCookie(token, _browserClientId, destination, message.Headers));
            else
            {
                var cookie = preview.Cookies.GetCookieHeader(destination);
                if (!string.IsNullOrEmpty(cookie)) socket.Options.SetRequestHeader("Cookie", cookie);
                socket.Options.SetRequestHeader("Origin", _previewOrigin!.GetLeftPart(UriPartial.Authority));
                socket.Options.SetRequestHeader("Referer", new Uri(_previewOrigin, "/webpreview/" + message.PreviewRouteKey + "/").AbsoluteUri);
            }
            if (message.Protocols is not null)
            {
                if (message.Protocols.Length > 8) throw new InvalidDataException("Too many WebSocket protocols.");
                foreach (var protocol in message.Protocols) socket.Options.AddSubProtocol(protocol);
            }
            lock (_socketGate)
            {
                if (_sockets.Count >= 16) throw new InvalidDataException("Connect WebSocket limit exceeded.");
                registered = _sockets.TryAdd(message.Id, owner);
                if (!registered) throw new InvalidDataException("Duplicate Connect WebSocket identifier.");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(builder.Uri, timeout.Token);
            await SendEnvelopeAsync(new ConnectEnvelope
            {
                Type = "ws-opened", Id = message.Id, Protocol = socket.SubProtocol,
                DesktopFlowControl = desktopFlowControl ? true : null
            }, ct);
            owner.ReceiveTask = ReceiveSocketAsync(message.Id, owner, token);
            started = true;
        }
        finally
        {
            if (!started)
            {
                if (registered) _sockets.TryRemove(message.Id, out _);
                await owner.DisposeAsync();
            }
        }
    }

    private async Task ReceiveSocketAsync(string id, ConnectWebSocketRelay owner, string token)
    {
        try
        {
            // The preview listener uses its own capability. Also enforce UI
            // logout, password changes and expiry on every live Link socket.
            using var lease = _session.TrackLifetime(token, owner.ExpireAuthentication);
            await owner.ReceiveAsync(_lifetime.Token);
        }
        finally
        {
            _sockets.TryRemove(id, out _);
        }
    }

    internal (Uri Destination, ConnectPreviewClient? Preview) ResolveDestination(ConnectEnvelope message)
    {
        if (message.Surface is null or "main")
        {
            var method = string.Equals(message.Type, "http", StringComparison.Ordinal) ? message.Method : null;
            return (ConnectRequestPolicy.ResolvePath(_origin, message.Path, method), null);
        }
        if (message.Surface != "preview" || _previewOrigin is null)
            throw new InvalidDataException("Unsupported Connect surface.");
        var destination = ConnectRequestPolicy.ResolvePreviewPath(_previewOrigin, message.Path, message.PreviewRouteKey);
        lock (_previewGate)
        {
            if (!_previews.TryGetValue(message.PreviewRouteKey!, out var preview))
            {
                if (!_previewRegistry.HasActiveRoute(message.PreviewRouteKey!))
                    throw new InvalidDataException("The preview route is no longer registered.");
                foreach (var stale in _previews.Keys.Where(key => !_previewRegistry.HasActiveRoute(key)).ToArray())
                {
                    _previews[stale].Dispose();
                    _previews.Remove(stale);
                }
                if (_previews.Count >= 32) throw new InvalidDataException("Connect preview limit exceeded.");
                preview = new ConnectPreviewClient();
                _previews.Add(message.PreviewRouteKey!, preview);
            }
            return (destination, preview);
        }
    }

    private async Task DispatchSocketAsync(ConnectEnvelope message, ReadOnlyMemory<byte>? rawPayload, CancellationToken ct)
    {
        if (!_sockets.TryGetValue(message.Id, out var owner)) return;
        await owner.DispatchAsync(message, ct, rawPayload);
    }

    private Task SendEnvelopeAsync(ConnectEnvelope envelope, CancellationToken ct) =>
        SendEnvelopeAsync(envelope, forceBulk: false, ct);

    private Task SendEnvelopeAsync(ConnectEnvelope envelope, bool forceBulk, CancellationToken ct) =>
        SendAsync(envelope, null, forceBulk, ct);

    private Task SendBinaryEnvelopeAsync(ConnectEnvelope envelope, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
        SendBinaryEnvelopeAsync(envelope, payload, forceBulk: false, ct);

    private Task SendBinaryEnvelopeAsync(ConnectEnvelope envelope, ReadOnlyMemory<byte> payload, bool forceBulk, CancellationToken ct) =>
        SendAsync(envelope, payload, forceBulk, ct);

    private async Task SendAsync(ConnectEnvelope envelope, ReadOnlyMemory<byte>? payload, bool forceBulk, CancellationToken ct)
    {
        var version = payload is null ? ConnectFrames.JsonFrameVersion : ConnectFrames.BinaryEnvelopeVersion;
        var endOfStream = envelope.Type is "http-end" or "http-error" or "http-result";
        if (_stream is { } stream)
        {
            var size = (payload?.Length ?? 0) + (envelope.Body?.Length ?? 0) + (envelope.Data?.Length ?? 0);
            var bulk = forceBulk || (envelope.Type == "http-result" && size > ConnectFrameSender.InteractiveMessageSize);
            await stream.SendAsync(sequence =>
            {
                envelope.Seq = sequence;
                return Encode(envelope, payload);
            }, size, version, bulk, envelope.Id, endOfStream, ct);
            return;
        }
        var bytes = Encode(envelope, payload);
        var useBulk = forceBulk || (envelope.Type == "http-result" && bytes.Length > ConnectFrameSender.InteractiveMessageSize);
        await _link.SendAsync(bytes, version, useBulk, envelope.Id, endOfStream, ct);
    }

    private static byte[] Encode(ConnectEnvelope envelope, ReadOnlyMemory<byte>? payload)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(envelope, ConnectJsonContext.Default.ConnectEnvelope);
        return payload is { } raw ? ConnectFrames.PackBinaryEnvelope(metadata, raw.Span) : metadata;
    }

    // Handshake and liveness envelopes belong to one transport and are never replayed.
    private static Task SendDirectAsync(ConnectTunnelLink link, ConnectEnvelope envelope, CancellationToken ct) =>
        link.SendAsync(Encode(envelope, null), ConnectFrames.JsonFrameVersion, bulk: false, envelope.Id, endOfStream: false, ct);

    private static async Task<byte[]> ReadBoundedBytesAsync(Stream source, int limit, long? contentLength, bool gzip, CancellationToken ct)
    {
        if (contentLength > limit) throw new InvalidDataException("Connect response body is too large.");
        var capacity = contentLength is >= 0 ? checked((int)contentLength.Value) : 0;
        using var target = new MemoryStream(gzip ? Math.Min(capacity, 64 * 1024) : capacity);
        var buffer = ArrayPool<byte>.Shared.Rent(48 * 1024);
        try
        {
            var decodedLength = 0;
            // Bound the original bytes even when the compressed output is tiny.
            using (var compressor = gzip ? new GZipStream(target, CompressionLevel.Fastest, leaveOpen: true) : null)
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, 48 * 1024), ct)) > 0)
                {
                    if (decodedLength > limit - read) throw new InvalidDataException("Connect response body is too large.");
                    decodedLength += read;
                    if (compressor is null) target.Write(buffer, 0, read);
                    else compressor.Write(buffer, 0, read);
                }
            }
            return target.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    /// <summary>Ends this transport. A resumable session stays with its registry until it expires.</summary>
    public async ValueTask CloseLinkAsync()
    {
        _link.Cancel();
        var owner = _resumed ?? this;
        if (owner._stream is { } stream)
        {
            if (stream.Detach(_link)) owner._onDetached?.Invoke(owner._resumeToken!);
            if (ReferenceEquals(owner, this)) return;
        }
        await DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _link.Cancel();
        var sockets = _sockets.Values.ToArray();
        foreach (var owner in sockets) owner.Abort();
        await Task.WhenAll(_requests.Values);
        foreach (var owner in sockets) await owner.DisposeAsync();
        foreach (var preview in _previews.Values) preview.Dispose();
        _link.Dispose();
        _dispatchGate.Dispose();
        _requestSlots.Dispose();
        _lifetime.Dispose();
    }

}
