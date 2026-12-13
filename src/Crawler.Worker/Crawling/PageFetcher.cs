using System.Text;
using Microsoft.Extensions.Options;

namespace Crawler.Worker.Crawling;

public sealed class CrawlOptions
{
    public const string SectionName = "Crawl";
    public string UserAgent { get; set; } = "CrawlerAssignment/1.0";
    public int AttemptTimeoutSeconds { get; set; } = 10;
    public int MaxRetries { get; set; } = 3;
    public int TotalTimeoutSeconds { get; set; } = 60;
    public int MaxResponseBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>SSRF guard switch. Keep false anywhere but a developer machine.</summary>
    public bool AllowPrivateNetworks { get; set; }
}

public enum FetchOutcome { Html, NotHtml, Failed }

/// <param name="FinalUri">URL after redirects; the base for resolving relative links.</param>
public sealed record FetchResult(FetchOutcome Outcome, int? HttpStatus, Uri? FinalUri, string? Html, string? Error)
{
    public static FetchResult Failure(string error, int? httpStatus = null) => new(FetchOutcome.Failed, httpStatus, null, null, error);
}

public interface IPageFetcher
{
    /// <summary>Never throws for remote-site problems: those are a page outcome, not a message failure.</summary>
    Task<FetchResult> FetchAsync(string url, CancellationToken ct);
}

/// <summary>
/// Timeouts and retries (5xx, 408, 429, network errors) are applied by the resilience pipeline
/// attached to the HttpClient in Program.cs.
/// </summary>
public sealed class HttpPageFetcher(HttpClient http, IOptions<CrawlOptions> options) : IPageFetcher
{
    private static readonly string[] HtmlMediaTypes = ["text/html", "application/xhtml+xml"];
    private readonly CrawlOptions _options = options.Value;

    public async Task<FetchResult> FetchAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TotalTimeoutSeconds));

        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) return FetchResult.Failure($"HTTP {status}", status);

            var finalUri = response.RequestMessage?.RequestUri ?? new Uri(url);
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!HtmlMediaTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase))
            {
                return new FetchResult(FetchOutcome.NotHtml, status, finalUri, null, $"Not HTML ({mediaType ?? "no content type"})");
            }

            var html = await ReadCappedAsync(response.Content, timeout.Token);
            return new FetchResult(FetchOutcome.Html, status, finalUri, html, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // worker is shutting down; let the message be redelivered
        }
        catch (Exception ex)
        {
            return FetchResult.Failure(Describe(ex));
        }
    }

    /// <summary>Reads at most MaxResponseBytes so a huge document cannot exhaust memory; the rest is ignored.</summary>
    private async Task<string> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while (buffer.Length < _options.MaxResponseBytes &&
               (read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, _options.MaxResponseBytes - buffer.Length)), ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
        }
        return ResolveEncoding(content.Headers.ContentType?.CharSet).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static Encoding ResolveEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try { return Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { return Encoding.UTF8; }
    }

    private static string Describe(Exception ex) => ex switch
    {
        _ when GuardedConnector.FindBlocked(ex) is { } blocked => $"Blocked: {blocked.Message}",
        OperationCanceledException or TimeoutException => "Request timed out",
        HttpRequestException http => $"Request failed: {http.Message}",
        _ => $"{ex.GetType().Name}: {ex.Message}"
    };
}
