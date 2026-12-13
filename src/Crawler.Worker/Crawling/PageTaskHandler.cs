using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Outbox;
using Crawler.Infrastructure.Persistence;

namespace Crawler.Worker.Crawling;

/// <summary>A message that can never succeed, however often it is retried. Goes straight to the DLQ.</summary>
public sealed class PoisonMessageException(string message) : Exception(message);

/// <summary>
/// Processes one <see cref="CrawlPageTask"/>. Safe under at-least-once delivery: every write is guarded in
/// <see cref="CrawlStore"/>, and child tasks are written to the outbox in the same transaction as the page result,
/// so a redelivered task for an already recorded page has nothing left to do.
/// </summary>
public sealed class PageTaskHandler(
    CrawlStore store,
    IPageFetcher fetcher,
    OutboxSignal outbox,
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
            logger.LogInformation("Duplicate delivery: page already recorded as {PageStatus}", context.PageStatus);
            return;
        }

        var result = await CrawlAsync(task, context.StartHost, ct);
        var completion = await store.CompletePageAsync(result, context.MaxDepth, ct);
        if (!completion.Applied)
        {
            logger.LogInformation("Page result discarded: already recorded or job is {JobStatus}", completion.JobStatus);
            return;
        }

        if (completion.NewPages.Count > 0) outbox.Notify(); // publish the children now rather than at the next poll

        logger.LogInformation(
            "Page {PageStatus}: {Url} links={TotalLinks} internal={InternalLinks} newPages={NewPages} job={JobStatus}",
            result.Status, task.Url, result.TotalLinks, result.InternalLinks, completion.NewPages.Count, completion.JobStatus);
    }

    /// <summary>
    /// Called when a task has used up its delivery attempts: records the page as Failed so the job can still
    /// complete (or fail, for the start page) instead of waiting for the reaper. Same guarded write as a normal
    /// result, so it is a no-op if the page was recorded in the meantime.
    /// </summary>
    public async Task GiveUpAsync(CrawlPageTask task, string reason, CancellationToken ct)
    {
        var result = Result(task, PageStatus.Failed, null, $"Gave up after repeated failures: {reason}", []);
        var completion = await store.CompletePageAsync(result, maxDepth: 0, ct);
        logger.LogWarning("Gave up on page {Url}: recorded={Applied} job={JobStatus}", task.Url, completion.Applied, completion.JobStatus);
    }

    private async Task<PageResult> CrawlAsync(CrawlPageTask task, string startHost, CancellationToken ct)
    {
        var fetch = await fetcher.FetchAsync(task.Url, ct);
        return fetch.Outcome switch
        {
            FetchOutcome.Html => Result(task, PageStatus.Crawled, fetch.HttpStatus, null,
                HtmlLinkExtractor.Extract(fetch.Html!, fetch.FinalUri!, startHost)),
            FetchOutcome.NotHtml => Result(task, PageStatus.Skipped, fetch.HttpStatus, fetch.Error, []),
            _ => Result(task, PageStatus.Failed, fetch.HttpStatus, fetch.Error, [])
        };
    }

    private static PageResult Result(CrawlPageTask task, PageStatus status, int? httpStatus, string? error, IReadOnlyList<OutgoingLink> links) =>
        new(task.JobId, task.PageId, task.CorrelationId, task.Depth, status, httpStatus, error, links);
}
