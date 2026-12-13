namespace Crawler.Domain.Jobs;

public enum JobStatus
{
    Pending,
    Running,
    Completed,
    Failed,
    Canceled
}

public static class JobStatusExtensions
{
    public static bool IsTerminal(this JobStatus status) =>
        status is JobStatus.Completed or JobStatus.Failed or JobStatus.Canceled;
}

public sealed class CrawlJob
{
    public const int DefaultMaxDepth = 2;
    public const int MaxAllowedDepth = 5;
    public const int DefaultMaxPages = 200;

    public Guid Id { get; set; }
    public string InputUrl { get; set; } = "";

    /// <summary>Host of the input URL; the "starting domain" for the Domain Link Ratio.</summary>
    public string StartHost { get; set; } = "";

    public int MaxDepth { get; set; } = DefaultMaxDepth;
    public int MaxPages { get; set; } = DefaultMaxPages;
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Last time the job started or recorded a page. A Pending/Running job idle for too long is failed by the reaper.</summary>
    public DateTimeOffset LastActivityAt { get; set; }

    /// <summary>Pages accepted for crawling (bounded by <see cref="MaxPages"/>).</summary>
    public int PagesTotal { get; set; }

    /// <summary>Pages that reached a terminal page status. Job completes when it equals <see cref="PagesTotal"/>.</summary>
    public int PagesProcessed { get; set; }
}
