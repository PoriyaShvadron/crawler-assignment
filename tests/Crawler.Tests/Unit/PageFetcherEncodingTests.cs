using System.Net;
using Crawler.Worker.Crawling;
using Microsoft.Extensions.Options;

namespace Crawler.Tests.Unit;

/// <summary>The fetcher hands the raw bytes and the header charset to the decoder, and the links survive.</summary>
public class PageFetcherEncodingTests
{
    // <a href="/מוצרים">x</a> with the Hebrew path in windows-1255.
    private static readonly byte[] Windows1255Page =
        [.. "<html><head>"u8, .. "<meta charset=\"windows-1255\">"u8, .. "</head><body><a href=\"/"u8,
         0xEE, 0xE5, 0xF6, 0xF8, 0xE9, 0xED, .. "\">x</a></body></html>"u8];

    [Theory]
    [InlineData("windows-1255")] // declared by the server
    [InlineData(null)]           // declared only by the page's meta tag
    public async Task Legacy_encoded_page_yields_the_right_link(string? headerCharset)
    {
        var fetcher = new HttpPageFetcher(new HttpClient(new SinglePage(Windows1255Page, headerCharset)), Options.Create(new CrawlOptions()));

        var result = await fetcher.FetchAsync("http://fixture.test/", default);

        Assert.Equal(FetchOutcome.Html, result.Outcome);
        var link = Assert.Single(HtmlLinkExtractor.Extract(result.Html!, result.FinalUri!, "fixture.test"));
        Assert.Equal("http://fixture.test/" + Uri.EscapeDataString("מוצרים"), link.Url);
    }

    private sealed class SinglePage(byte[] body, string? charset) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new("text/html") { CharSet = charset };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
