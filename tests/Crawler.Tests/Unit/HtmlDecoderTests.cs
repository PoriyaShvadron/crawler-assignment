using System.Text;
using Crawler.Worker.Crawling;

namespace Crawler.Tests.Unit;

public class HtmlDecoderTests
{
    private const string Hebrew = "<a href=\"/מוצרים\">מוצרים</a>";

    private static byte[] Encode(string text, string charset)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(charset).GetBytes(text);
    }

    [Theory]
    [InlineData("windows-1255")]
    [InlineData("\"windows-1255\"")]
    [InlineData("utf-8")]
    public void Charset_of_the_content_type_header_is_used(string headerCharset) =>
        Assert.Equal(Hebrew, HtmlDecoder.Decode(Encode(Hebrew, headerCharset.Trim('"')), headerCharset));

    [Theory]
    [InlineData("<meta charset=\"windows-1255\">")]
    [InlineData("<meta charset=windows-1255>")]
    [InlineData("<META HTTP-EQUIV='Content-Type' CONTENT='text/html; charset=windows-1255'>")]
    public void Meta_charset_is_used_when_the_header_has_none(string meta)
    {
        var html = $"<html><head>{meta}</head><body>{Hebrew}</body></html>";
        Assert.Equal(html, HtmlDecoder.Decode(Encode(html, "windows-1255"), headerCharset: null));
    }

    [Fact]
    public void Legacy_code_pages_work_without_any_setup_by_the_caller()
    {
        // "/מוצרים" in windows-1255, as raw bytes: this passes only if the decoder itself makes the code page available.
        byte[] body = [.. "<a href=\"/"u8, 0xEE, 0xE5, 0xF6, 0xF8, 0xE9, 0xED, .. "\">"u8];
        Assert.Equal("<a href=\"/מוצרים\">", HtmlDecoder.Decode(body, "windows-1255"));
    }

    [Theory]
    [InlineData("utf-16")]
    [InlineData("utf-16le")]
    [InlineData("utf-32")]
    [InlineData("utf-7")]
    public void Meta_charset_that_cannot_be_right_is_ignored(string charset)
    {
        var html = $"<meta charset=\"{charset}\">{Hebrew}";
        Assert.Equal(html, HtmlDecoder.Decode(Encoding.UTF8.GetBytes(html), headerCharset: null));
    }

    [Fact]
    public void Unusable_header_charset_falls_back_to_utf8() =>
        Assert.Equal(Hebrew, HtmlDecoder.Decode(Encoding.UTF8.GetBytes(Hebrew), "utf-7"));

    [Fact]
    public void Utf16_byte_order_mark_is_honored()
    {
        byte[] body = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Hebrew)];
        Assert.Equal(Hebrew, HtmlDecoder.Decode(body, headerCharset: null));
    }

    [Fact]
    public void Header_wins_over_meta()
    {
        var html = $"<meta charset=\"windows-1251\">{Hebrew}";
        Assert.Equal(html, HtmlDecoder.Decode(Encode(html, "windows-1255"), "windows-1255"));
    }

    [Fact]
    public void Byte_order_mark_wins_and_is_removed()
    {
        byte[] body = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Hebrew)];
        Assert.Equal(Hebrew, HtmlDecoder.Decode(body, "windows-1255"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-such-charset")]
    public void Falls_back_to_utf8(string? headerCharset) =>
        Assert.Equal(Hebrew, HtmlDecoder.Decode(Encoding.UTF8.GetBytes(Hebrew), headerCharset));

    [Fact]
    public void Meta_charset_beyond_the_scan_window_is_ignored()
    {
        var html = new string(' ', 2000) + "<meta charset=\"windows-1255\">" + Hebrew;
        Assert.Equal(html, HtmlDecoder.Decode(Encoding.UTF8.GetBytes(html), headerCharset: null));
    }
}
