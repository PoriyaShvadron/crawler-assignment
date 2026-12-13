using AngleSharp.Html.Parser;
using Crawler.Domain.Urls;
using Crawler.Infrastructure.Persistence;

namespace Crawler.Worker.Crawling;

/// <summary>
/// Extracts the distinct outgoing http(s) links of a page, in document order.
/// Relative links resolve against &lt;base href&gt; when present, otherwise against the page's final URL.
/// mailto:, tel:, javascript: and same-page "#anchor" links are ignored; fragments are dropped.
/// </summary>
public static class HtmlLinkExtractor
{
    private static readonly HtmlParser Parser = new();

    public static IReadOnlyList<OutgoingLink> Extract(string html, Uri pageUri, string startHost)
    {
        using var document = Parser.ParseDocument(html);
        var baseUri = ResolveBase(document.QuerySelector("base[href]")?.GetAttribute("href"), pageUri);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var links = new List<OutgoingLink>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            if (UrlNormalizer.TryNormalize(baseUri, anchor.GetAttribute("href"), out var url) && seen.Add(url))
            {
                links.Add(new OutgoingLink(url, DomainLinkRatio.IsInternal(url, startHost)));
            }
        }
        return links;
    }

    private static Uri ResolveBase(string? baseHref, Uri pageUri) =>
        !string.IsNullOrWhiteSpace(baseHref) && Uri.TryCreate(pageUri, baseHref.Trim(), out var resolved)
            && (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps)
            ? resolved
            : pageUri;
}
