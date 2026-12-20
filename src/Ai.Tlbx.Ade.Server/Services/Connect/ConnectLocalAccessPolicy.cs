using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ai.Tlbx.Ade.Server.Services.Browser;

namespace Ai.Tlbx.Ade.Server.Services.Connect;

internal static class ConnectLocalAccessPolicy
{
    internal static bool IsSetupPath(string path, string? method = null) =>
        !(HttpMethods.IsGet(method ?? "") && path.Equals("/api/connect/v3/diagnostics", StringComparison.OrdinalIgnoreCase))
        && !path.Equals("/api/connect/v3/peers", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/connect/v3/peers/", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/connect/v3/peer-proxy/", StringComparison.OrdinalIgnoreCase)
        && (path.Equals("/connect.html", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/connect-setup.", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/connect", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/connect/", StringComparison.OrdinalIgnoreCase));

    internal static bool Allows(HttpContext context, bool previewRequest)
    {
        var request = context.Request;
        if (previewRequest || !request.IsHttps
            || context.Connection.RemoteIpAddress is not { } rawRemote
            || context.Connection.LocalIpAddress is not { } rawLocal
            || (request.Host.Port ?? 443) != context.Connection.LocalPort)
            return false;

        var remote = NormalizeIp(rawRemote);
        var local = NormalizeIp(rawLocal);
        var isLoopback = IPAddress.IsLoopback(remote) && IPAddress.IsLoopback(local);
        var isSameLan = !isLoopback && IsSameLanSegment(remote, local);
        if (!isLoopback && !isSameLan) return false;

        var host = request.Host.Host;
        if (!IsAllowedHost(host, local, isLoopback)) return false;

        foreach (var header in request.Headers.Keys)
            if (header.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || header.Equals("Via", StringComparison.OrdinalIgnoreCase)
                || header.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase) || header.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || header.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || header.Equals("X-MidTerm-Internal-Proxy", StringComparison.OrdinalIgnoreCase)) return false;
        if (!request.Headers.TryGetValue("Sec-Fetch-Site", out var site)) return false;
        if (site.ToString() is not ("same-origin" or "none")
            && !(site.ToString() is "same-site" or "cross-site" && IsSetupNavigation(request))) return false;
        var origin = request.Headers.Origin;
        if (origin.Count > 1 || (origin.Count == 1 && !origin.ToString().Equals($"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))) return false;
        return HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
            || (origin.Count == 1 && request.HasJsonContentType());
    }

    private static IPAddress NormalizeIp(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsAllowedHost(string host, IPAddress local, bool isLoopback)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return isLoopback;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var parsed))
        {
            var normalized = NormalizeIp(parsed);
            return isLoopback ? IPAddress.IsLoopback(normalized) : normalized.Equals(local);
        }
        if (isLoopback) return false;
        return host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSameLanSegment(IPAddress remote, IPAddress local)
    {
        if (remote.AddressFamily != local.AddressFamily) return false;

        if (remote.AddressFamily == AddressFamily.InterNetwork)
        {
            var r = remote.GetAddressBytes();
            var l = local.GetAddressBytes();
            if (!IsPrivateOrLinkLocalIPv4(r) || !IsPrivateOrLinkLocalIPv4(l)) return false;
            var mask = FindInterfaceIPv4Mask(local) ?? new byte[] { 255, 255, 255, 0 };
            for (var i = 0; i < 4; i++)
            {
                if ((r[i] & mask[i]) != (l[i] & mask[i])) return false;
            }
            return true;
        }

        if (remote.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var r = remote.GetAddressBytes();
            var l = local.GetAddressBytes();
            var bothLinkLocal = remote.IsIPv6LinkLocal && local.IsIPv6LinkLocal;
            var bothUla = (r[0] & 0xfe) == 0xfc && (l[0] & 0xfe) == 0xfc;
            if (!bothLinkLocal && !bothUla) return false;
            return r.AsSpan(0, 8).SequenceEqual(l.AsSpan(0, 8));
        }

        return false;
    }

    private static bool IsPrivateOrLinkLocalIPv4(byte[] b) =>
        b[0] == 10
        || (b[0] == 172 && b[1] is >= 16 and <= 31)
        || (b[0] == 192 && b[1] == 168)
        || (b[0] == 169 && b[1] == 254);

    private static byte[]? FindInterfaceIPv4Mask(IPAddress local)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork
                        && unicast.Address.Equals(local)
                        && unicast.IPv4Mask is { } mask)
                    {
                        var bytes = mask.GetAddressBytes();
                        if (bytes.Length == 4 && bytes.Any(x => x != 0)) return bytes;
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Fall back to /24 private-range check.
        }
        return null;
    }

    // External links may open the locked document; API calls and embedded frames get no exception.
    private static bool IsSetupNavigation(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && request.Path.Equals("/connect.html", StringComparison.OrdinalIgnoreCase)
        && request.Headers["Sec-Fetch-Mode"].ToString() == "navigate"
        && request.Headers["Sec-Fetch-Dest"].ToString() == "document";

    internal static void Configure(WebApplication app, BrowserPreviewOriginService previewOrigin)
    {
        app.Use(async (context, next) =>
        {
            if (IsSetupPath(context.Request.Path.Value ?? "", context.Request.Method))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.Pragma = "no-cache";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["X-Frame-Options"] = "DENY";
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["Referrer-Policy"] = "no-referrer";
                    context.Response.Headers["X-Frame-Options"] = "DENY";
                    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
                    return Task.CompletedTask;
                });
                if (!Allows(context, previewRequest: false))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    if (context.Request.Path.Equals("/connect.html", StringComparison.OrdinalIgnoreCase)
                        && HttpMethods.IsGet(context.Request.Method))
                    {
                        context.Response.ContentType = "text/plain; charset=utf-8";
                        await context.Response.WriteAsync(
                            "tlbx Link setup requires a direct HTTPS connection from localhost or the same local network (LAN) segment.\n\n"
                            + $"Open https://localhost:{previewOrigin.MainPort.ToString(CultureInfo.InvariantCulture)}/connect.html on this computer or from another device on the same LAN.\n"
                            + "Sign in to tlbx there, then enter the installation password to configure Link.", context.RequestAborted);
                    }
                    else
                    {
                        context.Response.ContentType = "application/problem+json; charset=utf-8";
                        await context.Response.WriteAsync(
                            """{"status":403,"title":"Local or same-LAN access required","detail":"Link setup requires a direct HTTPS connection from localhost or the same local network (LAN) segment."}""",
                            context.RequestAborted);
                    }
                    return;
                }
            }
            await next();
        });
    }
}
