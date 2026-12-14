using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileProviders;

namespace Ai.Tlbx.Ade.Server.Services.StaticFiles;

internal static class StaticAssetCacheHeaders
{
    private static readonly Regex AssetVersionQueryRegex =
        new(@"\?v=[^""'\s>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ImmutableVersionParamRegex =
        new(@"(?:^|[?&])v=[a-f0-9]{8,64}(?:&|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex DevScriptUrlRegex =
        new(@"(?<prefix>\bsrc\s*=\s*[""'])/js/", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex DevStyleUrlRegex =
        new(@"(?<prefix>\bhref\s*=\s*[""'])/css/", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static string CreateETag(string requestPath, IFileInfo fileInfo)
    {
        var normalizedPath = requestPath.Replace('\\', '/').Trim();
        if (!normalizedPath.StartsWith("/", StringComparison.Ordinal))
        {
            normalizedPath = "/" + normalizedPath;
        }

        var material = string.Create(CultureInfo.InvariantCulture, $"{normalizedPath}|{fileInfo.Length}|{fileInfo.LastModified.ToUniversalTime().Ticks}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return $"\"{Convert.ToHexString(hash.AsSpan(0, 8))}\"";
    }

    public static bool IsFontAsset(string requestPath)
    {
        return requestPath.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase)
               || requestPath.EndsWith(".woff", StringComparison.OrdinalIgnoreCase)
               || requestPath.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase);
    }

    public static string CreateContentETag(string content)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return $"\"{Convert.ToHexString(hash.AsSpan(0, 8))}\"";
    }

    public static bool HasImmutableVersionQuery(string? queryString)
    {
        return !string.IsNullOrEmpty(queryString) && ImmutableVersionParamRegex.IsMatch(queryString);
    }

    public static string GetCacheControl(string requestPath, string? queryString = null)
    {
        if (!IsHtmlEntryPoint(requestPath) && HasImmutableVersionQuery(queryString))
        {
            return "public, max-age=31536000, immutable";
        }

        return IsEntryPointAsset(requestPath)
            ? "public, max-age=0, must-revalidate"
            : "public, max-age=86400";
    }

    public static bool IsHtmlEntryPoint(string requestPath)
    {
        return requestPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
    }

    public static string ResolveHtmlEntryPointPath(string requestPath)
    {
        return string.IsNullOrEmpty(requestPath) || requestPath == "/"
            ? "/index.html"
            : requestPath;
    }

    public static string StampHtmlAssetUrls(string html, string assetVersion)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(assetVersion))
        {
            return html;
        }

        return AssetVersionQueryRegex.Replace(html, $"?v={assetVersion}");
    }

    public static bool TryNormalizeLoopbackAssetOrigin(string? value, out string origin)
    {
        origin = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsLoopback
            || uri.Port < 1024
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    public static string RewriteDevAssetUrls(string html, string origin)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(origin))
        {
            return html;
        }

        var scriptsRewritten = DevScriptUrlRegex.Replace(html, $"${{prefix}}{origin}/js/");
        return DevStyleUrlRegex.Replace(scriptsRewritten, $"${{prefix}}{origin}/css/");
    }

    private static bool IsEntryPointAsset(string requestPath)
    {
        return requestPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
               || requestPath.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
               || requestPath.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
               || requestPath.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase);
    }
}
