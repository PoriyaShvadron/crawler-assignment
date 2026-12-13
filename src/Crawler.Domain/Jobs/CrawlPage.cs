namespace Crawler.Domain.Jobs;

public enum PageStatus
{
    /// <summary>Accepted for crawling, task published, not processed yet.</summary>
    Queued,
    Crawled,
    /// <summary>Fetch failed after HTTP retries (4xx/5xx, timeout, DNS...).</summary>
    Failed,
    /// <summary>Fetched but not HTML, so not parsed.</summary>
    Skipped,
    /// <summary>Still waiting when the job was canceled; never fetched.</summary>
    Canceled
}

public sealed class CrawlPage
{
    public Guid Id { get; set; }
    public Guid JobId { get; set; }
    public string Url { get; set; } = "";

    /// <summary>De-duplication key within a job. See <c>UrlNormalizer</c>.</summary>
    public string NormalizedUrl { get; set; } = "";

    public int Depth { get; set; }

    /// <summary>Page that discovered this one on its shortest path from the start page. Gives a strict tree over the link graph.</summary>
    public Guid? ParentPageId { get; set; }

    public PageStatus Status { get; set; } = PageStatus.Queued;
    public int? HttpStatus { get; set; }
    public string? Error { get; set; }
    public int TotalLinks { get; set; }
    public int InternalLinks { get; set; }
    public decimal DomainLinkRatio { get; set; }
    public DateTimeOffset? CrawledAt { get; set; }
}

/// <summary>Outgoing link (parent page → target URL). Holds the full link graph, including external links.</summary>
public sealed class CrawlEdge
{
    public Guid JobId { get; set; }
    public Guid FromPageId { get; set; }
    public string TargetUrl { get; set; } = "";
    public bool IsInternal { get; set; }
}
