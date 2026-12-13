using System.Text;
using System.Text.RegularExpressions;

namespace Crawler.Worker.Crawling;

/// <summary>
/// Turns the bytes of an HTML response into text. The encoding is taken, in the order browsers use, from the
/// byte-order mark, the <c>charset</c> of the Content-Type header, a <c>&lt;meta charset&gt;</c> near the top of the
/// document, and finally UTF-8. Getting it wrong corrupts non-ASCII characters in links, which then point nowhere.
/// </summary>
public static partial class HtmlDecoder
{
    /// <summary>How far into the document a meta charset declaration is looked for (the HTML standard's prescan window).</summary>
    private const int MetaScanBytes = 1024;

    static HtmlDecoder()
    {
        // Legacy code pages (windows-1255, windows-1251...) are not available on .NET until registered.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static string Decode(ReadOnlySpan<byte> body, string? headerCharset)
    {
        if (DetectByteOrderMark(body) is { } bom) return bom.Encoding.GetString(body[bom.Length..]);

        var encoding = Find(headerCharset) ?? FromMeta(body) ?? Encoding.UTF8;
        return encoding.GetString(body);
    }

    private static (Encoding Encoding, int Length)? DetectByteOrderMark(ReadOnlySpan<byte> body) => body switch
    {
        [0xEF, 0xBB, 0xBF, ..] => (Encoding.UTF8, 3),
        [0xFF, 0xFE, ..] => (Encoding.Unicode, 2),
        [0xFE, 0xFF, ..] => (Encoding.BigEndianUnicode, 2),
        _ => null
    };

    /// <summary>
    /// A meta tag that could be read as single-byte text proves the document is not UTF-16 or UTF-32, whatever it
    /// claims; like browsers, such a declaration is ignored (UTF-8 is used instead).
    /// </summary>
    private static Encoding? FromMeta(ReadOnlySpan<byte> body) =>
        Find(FindMetaCharset(body)) is { } declared && !IsMultiByteUnicode(declared) ? declared : null;

    private static bool IsMultiByteUnicode(Encoding encoding) => encoding.CodePage is 1200 or 1201 or 12000 or 12001;

    private static string? FindMetaCharset(ReadOnlySpan<byte> body)
    {
        // Latin-1 maps every byte to one char, so the ASCII markup can be searched before the real encoding is known.
        var head = Encoding.Latin1.GetString(body[..Math.Min(body.Length, MetaScanBytes)]);
        var match = MetaCharset().Match(head);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static Encoding? Find(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return null;
        try { return Encoding.GetEncoding(charset.Trim().Trim('"', '\'')); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; } // unknown, or known but unusable (utf-7)
    }

    // Matches both <meta charset="x"> and <meta http-equiv="Content-Type" content="text/html; charset=x">.
    [GeneratedRegex("""<meta\b[^>]*?\bcharset\s*=\s*["']?\s*([A-Za-z0-9_.:\-]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MetaCharset();
}
