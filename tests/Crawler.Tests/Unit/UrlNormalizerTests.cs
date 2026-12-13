using Crawler.Domain.Urls;

namespace Crawler.Tests.Unit;

public class UrlNormalizerTests
{
    private static readonly Uri Base = new("https://example.com/docs/guide/index.html?x=1");

    [Theory]
    [InlineData("page.html", "https://example.com/docs/guide/page.html")]
    [InlineData("./page.html", "https://example.com/docs/guide/page.html")]
    [InlineData("../other", "https://example.com/docs/other")]
    [InlineData("../../../too-far", "https://example.com/too-far")]
    [InlineData("/root", "https://example.com/root")]
    [InlineData("?q=2", "https://example.com/docs/guide/index.html?q=2")]
    [InlineData("//cdn.example.org/lib", "https://cdn.example.org/lib")]
    [InlineData("http://other.org/a", "http://other.org/a")]
    public void Resolves_relative_links_against_the_base(string href, string expected)
    {
        Assert.True(UrlNormalizer.TryNormalize(Base, href, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("page.html#section", "https://example.com/docs/guide/page.html")]
    [InlineData("/root#top", "https://example.com/root")]
    [InlineData("https://example.com/a?b=1#frag", "https://example.com/a?b=1")]
    public void Drops_the_fragment(string href, string expected)
    {
        Assert.True(UrlNormalizer.TryNormalize(Base, href, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Urls_differing_only_by_fragment_normalize_to_the_same_key()
    {
        UrlNormalizer.TryNormalize(Base, "/a#one", out var first);
        UrlNormalizer.TryNormalize(Base, "/a#two", out var second);
        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData("HTTPS://EXAMPLE.COM/Path", "https://example.com/Path")] // host lower-cased, path case kept
    [InlineData("https://example.com:443/a", "https://example.com/a")]
    [InlineData("http://example.com:80/a", "http://example.com/a")]
    [InlineData("http://example.com:8080/a", "http://example.com:8080/a")]
    [InlineData("https://example.com", "https://example.com/")]
    [InlineData("https://user:pw@example.com/a", "https://example.com/a")]
    [InlineData("  https://example.com/a  ", "https://example.com/a")]
    public void Canonicalizes_scheme_host_port_and_empty_path(string href, string expected)
    {
        Assert.True(UrlNormalizer.TryNormalize(Base, href, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("#")]
    [InlineData("#section")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("tel:+123456789")]
    [InlineData("javascript:void(0)")]
    [InlineData("ftp://example.com/file")]
    [InlineData("data:text/plain,hello")]
    public void Rejects_non_links_and_non_http_schemes(string? href)
    {
        Assert.False(UrlNormalizer.TryNormalize(Base, href, out _));
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("/relative/only")]
    [InlineData("ftp://example.com")]
    [InlineData(null)]
    public void Absolute_overload_rejects_anything_but_absolute_http_urls(string? url)
    {
        Assert.False(UrlNormalizer.TryNormalize(url, out _));
    }

    [Fact]
    public void Urls_longer_than_the_limit_are_rejected()
    {
        var prefix = "https://example.com/?q=";
        var atLimit = prefix + new string('a', UrlNormalizer.MaxLength - prefix.Length);

        Assert.True(UrlNormalizer.TryNormalize(atLimit, out var normalized));
        Assert.Equal(UrlNormalizer.MaxLength, normalized.Length);
        Assert.False(UrlNormalizer.TryNormalize(atLimit + "a", out _));
        Assert.False(UrlNormalizer.TryNormalize(new Uri("https://example.com/"), "/?q=" + new string('a', UrlNormalizer.MaxLength), out _));
    }

    [Fact]
    public void Limit_applies_to_the_escaped_form()
    {
        // Each Hebrew letter becomes 6 ASCII characters (%D7%90) in the normalized URL.
        Assert.False(UrlNormalizer.TryNormalize("https://example.com/" + new string('א', 400), out _));
    }
}
