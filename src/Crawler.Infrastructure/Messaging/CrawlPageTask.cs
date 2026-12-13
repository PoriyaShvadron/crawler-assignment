namespace Crawler.Infrastructure.Messaging;

/// <summary>
/// The only message in the system: "crawl this one page of this job".
/// Delivered at-least-once; the handler is idempotent on <see cref="PageId"/>.
/// </summary>
public sealed record CrawlPageTask(
    int SchemaVersion,
    Guid JobId,
    Guid PageId,
    string Url,
    int Depth,
    Guid CorrelationId)
{
    public const int CurrentSchemaVersion = 1;

    public static CrawlPageTask Create(Guid jobId, Guid pageId, string url, int depth, Guid correlationId) =>
        new(CurrentSchemaVersion, jobId, pageId, url, depth, correlationId);
}

public interface IPageTaskPublisher
{
    /// <summary>Publishes with publisher confirms; throws if the broker did not confirm.</summary>
    Task PublishAsync(IReadOnlyCollection<CrawlPageTask> tasks, CancellationToken ct);
}
