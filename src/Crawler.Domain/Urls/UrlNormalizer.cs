using System.Diagnostics.CodeAnalysis;

namespace Crawler.Domain.Urls;

/// <summary>
/// Turns an href found on a page into a canonical absolute http(s) URL used as the de-duplication key.
/// Rules: resolve against the base URL, drop the fragment, lower-case scheme and host,
/// drop default ports, empty path becomes "/". Query string and path case are preserved.
/// URLs longer than <see cref="MaxLength"/> are rejected.
/// </summary>
public static class UrlNormalizer
{
    /// <summary>
    /// Normalized URLs are index keys (the de-duplication key of pages, the primary key of edges), and PostgreSQL
    /// refuses b-tree entries above roughly 2.7 KB. A normalized URL is ASCII, so this many characters always fit.
    /// </summary>
    public const int MaxLength = 2000;

    public static bool TryNormalize(Uri baseUri, string? href, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(href)) return false;

        href = href.Trim();
        if (href.StartsWith('#')) return false; // same-page anchor, not an outgoing link

        if (!Uri.TryCreate(baseUri, href, out var resolved)) return false;
        return TryNormalize(resolved, out normalized);
    }

    public static bool TryNormalize(string? absoluteUrl, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        return Uri.TryCreate(absoluteUrl?.Trim(), UriKind.Absolute, out var uri) && TryNormalize(uri, out normalized);
    }

    public static bool TryNormalize(Uri uri, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (!uri.IsAbsoluteUri || !IsHttp(uri) || string.IsNullOrEmpty(uri.Host)) return false;

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty
        };
        if (uri.IsDefaultPort) builder.Port = -1;
        if (string.IsNullOrEmpty(builder.Path)) builder.Path = "/";

        var url = builder.Uri.AbsoluteUri;
        if (url.Length > MaxLength) return false;

        normalized = url;
        return true;
    }

    private static bool IsHttp(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}
