using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Persistence;

namespace Crawler.Worker.Crawling;

/// <summary>A message that can never succeed, however often it is retried. Goes straight to the DLQ.</summary>
public sealed class PoisonMessageException(string message) : Exception(message);

/// <summary>
/// Processes one <see cref="CrawlPageTask"/>. Safe under at-least-once delivery:
/// every write is guarded in <see cref="CrawlStore"/>, and a redelivered task for an already
/// recorded page only re-publishes child tasks that may have been lost.
/// </summary>
public sealed class PageTaskHandler(
    CrawlStore store,
    IPageFetcher fetcher,
    IPageTaskPublisher publisher,
    ILogger<PageTaskHandler> logger)
{
    public async Task HandleAsync(CrawlPageTask task, CancellationToken ct)
    {
        var context = await store.BeginTaskAsync(task.JobId, task.PageId, ct)
            ?? throw new PoisonMessageException($"Job {task.JobId} / page {task.PageId} does not exist.");

        if (context.JobStatus.IsTerminal())
        {
            logger.LogInformation("Skipping page: job is already {JobStatus}", context.JobStatus);
            return;
        }

        if (context.PageStatus != PageStatus.Queued)
        {
            await RepublishLostChildrenAsync(task, ct);
            return;
        }

        var result = await CrawlAsync(task, context.StartHost, ct);
        var completion = await store.CompletePageAsync(result, context.MaxDepth, ct);
        if (!completion.Applied)
        {
            logger.LogInformation("Page result discarded: already recorded or job is {JobStatus}", completion.JobStatus);
            return;
        }

        // After commit. If we crash here the message is redelivered and RepublishLostChildrenAsync recovers.
        await publisher.PublishAsync(ToTasks(task, completion.NewPages), ct);

        logger.LogInformation(
            "Page {PageStatus}: {Url} links={TotalLinks} internal={InternalLinks} newPages={NewPages} job={JobStatus}",
            result.Status, task.Url, result.TotalLinks, result.InternalLinks, completion.NewPages.Count, completion.JobStatus);
    }

    private async Task<PageResult> CrawlAsync(CrawlPageTask task, string startHost, CancellationToken ct)
    {
        var fetch = await fetcher.FetchAsync(task.Url, ct);
        return fetch.Outcome switch
        {
            FetchOutcome.Html => new PageResult(task.JobId, task.PageId, task.Depth, PageStatus.Crawled, fetch.HttpStatus, null,
                HtmlLinkExtractor.Extract(fetch.Html!, fetch.FinalUri!, startHost)),
            FetchOutcome.NotHtml => new PageResult(task.JobId, task.PageId, task.Depth, PageStatus.Skipped, fetch.HttpStatus, fetch.Error, []),
            _ => new PageResult(task.JobId, task.PageId, task.Depth, PageStatus.Failed, fetch.HttpStatus, fetch.Error, [])
        };
    }

    private async Task RepublishLostChildrenAsync(CrawlPageTask task, CancellationToken ct)
    {
        var children = await store.GetQueuedChildrenAsync(task.PageId, ct);
        logger.LogInformation("Duplicate delivery: page already recorded, re-publishing {Count} queued children", children.Count);
        await publisher.PublishAsync(ToTasks(task, children), ct);
    }

    private static CrawlPageTask[] ToTasks(CrawlPageTask parent, IReadOnlyList<QueuedPage> pages) =>
        pages.Select(p => CrawlPageTask.Create(parent.JobId, p.PageId, p.Url, p.Depth, parent.CorrelationId)).ToArray();
}
