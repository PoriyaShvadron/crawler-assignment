namespace Crawler.Domain.Urls;

public readonly record struct LinkRatio(int TotalLinks, int InternalLinks)
{
    /// <summary>internal / total, or 0 when the page has no outgoing links.</summary>
    public decimal Value => TotalLinks == 0 ? 0m : Math.Round((decimal)InternalLinks / TotalLinks, 4);
}

/// <summary>
/// Domain Link Ratio = (# outgoing links within the starting domain) / (total # outgoing links).
/// The starting domain is the host of the job's input URL. A leading "www." is ignored on both
/// sides so that example.com and www.example.com count as the same site; other subdomains are external.
/// </summary>
public static class DomainLinkRatio
{
    public static LinkRatio Calculate(IReadOnlyCollection<string> normalizedLinks, string startHost)
    {
        var internalLinks = normalizedLinks.Count(link => IsInternal(link, startHost));
        return new LinkRatio(normalizedLinks.Count, internalLinks);
    }

    public static bool IsInternal(string absoluteUrl, string startHost) =>
        Uri.TryCreate(absoluteUrl, UriKind.Absolute, out var uri) && SameSite(uri.Host, startHost);

    public static bool SameSite(string host, string startHost) =>
        string.Equals(StripWww(host), StripWww(startHost), StringComparison.OrdinalIgnoreCase);

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
}
