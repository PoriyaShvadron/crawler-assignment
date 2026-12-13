using Crawler.Domain.Urls;
using Crawler.Worker.Crawling;

namespace Crawler.Tests.Unit;

public class DomainLinkRatioTests
{
    private const string StartHost = "example.com";

    [Fact]
    public void Zero_links_gives_ratio_zero()
    {
        var ratio = DomainLinkRatio.Calculate([], StartHost);
        Assert.Equal(0, ratio.TotalLinks);
        Assert.Equal(0m, ratio.Value);
    }

    [Fact]
    public void Mixed_links_give_internal_over_total()
    {
        var ratio = DomainLinkRatio.Calculate(
            ["https://example.com/a", "https://example.com/b", "https://other.org/", "https://another.net/x"], StartHost);

        Assert.Equal(4, ratio.TotalLinks);
        Assert.Equal(2, ratio.InternalLinks);
        Assert.Equal(0.5m, ratio.Value);
    }

    [Fact]
    public void All_internal_gives_one_and_all_external_gives_zero()
    {
        Assert.Equal(1m, DomainLinkRatio.Calculate(["https://example.com/a", "http://example.com/b"], StartHost).Value);
        Assert.Equal(0m, DomainLinkRatio.Calculate(["https://other.org/a"], StartHost).Value);
    }

    [Fact]
    public void Ratio_is_rounded_to_four_decimals()
    {
        var ratio = DomainLinkRatio.Calculate(["https://example.com/a", "https://x.org/", "https://y.org/"], StartHost);
        Assert.Equal(0.3333m, ratio.Value);
    }

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("https://EXAMPLE.com/a", true)]
    [InlineData("https://www.example.com/a", true)]   // www. is treated as the same site
    [InlineData("http://example.com:8080/a", true)]   // host only; scheme and port do not matter
    [InlineData("https://blog.example.com/a", false)] // other subdomains are external
    [InlineData("https://notexample.com/a", false)]
    [InlineData("https://example.com.evil.org/a", false)]
    public void Internal_means_same_host_as_the_start_url(string url, bool expected)
    {
        Assert.Equal(expected, DomainLinkRatio.IsInternal(url, StartHost));
    }

    [Fact]
    public void Extractor_counts_distinct_http_links_only()
    {
        const string html = """
            <html><body>
              <a href="/a">a</a>
              <a href="/a#again">same page, different fragment</a>
              <a href="b.html">relative</a>
              <a href="https://other.org/">external</a>
              <a href="mailto:x@example.com">mail</a>
              <a href="tel:123">tel</a>
              <a href="javascript:void(0)">js</a>
              <a href="#top">anchor</a>
              <a>no href</a>
            </body></html>
            """;

        var links = HtmlLinkExtractor.Extract(html, new Uri("https://example.com/dir/page.html"), StartHost);

        Assert.Equal(
            ["https://example.com/a", "https://example.com/dir/b.html", "https://other.org/"],
            links.Select(l => l.Url));
        Assert.Equal(2, links.Count(l => l.IsInternal));
    }

    [Fact]
    public void Extractor_honours_base_href()
    {
        const string html = """<html><head><base href="/elsewhere/"></head><body><a href="x">x</a></body></html>""";

        var links = HtmlLinkExtractor.Extract(html, new Uri("https://example.com/dir/page.html"), StartHost);

        Assert.Equal("https://example.com/elsewhere/x", Assert.Single(links).Url);
    }
}
