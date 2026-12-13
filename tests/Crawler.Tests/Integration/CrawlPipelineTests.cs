using Crawler.Api.Jobs;
using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Worker.Crawling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crawler.Tests.Integration;

/// <summary>
/// End-to-end over the real SQL and the real handler, with local HTML fixtures instead of the network
/// and an in-memory queue instead of RabbitMQ.
///
/// Fixture site (depth):  index (0) -> about (1) -> team (2) -> deep (3, beyond maxDepth)
///                                               -> missing (2, 404)
///                                   -> products (1) -> products/widget (2, no links)
///                                                   -> file.pdf (2, not HTML)
/// </summary>
[Collection(PostgresCollection.Name)]
public class CrawlPipelineTests(PostgresFixture postgres)
{
    private const string Site = "http://fixture.test/";

    [Fact]
    public async Task Crawls_the_fixture_site_to_completion_with_correct_tree_and_ratios()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();

        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.NotNull(job.StartedAt);
        Assert.NotNull(job.CompletedAt);
        Assert.Equal(7, job.PagesTotal);
        Assert.Equal(7, job.PagesProcessed);

        var pages = await db.Pages.Where(p => p.JobId == jobId).ToDictionaryAsync(p => p.Url);
        Assert.Equal(7, pages.Count);
        Assert.DoesNotContain(Site + "deep.html", pages.Keys); // beyond maxDepth: recorded as an edge, never queued

        AssertPage(pages[Site + "index.html"], PageStatus.Crawled, depth: 0, total: 3, internalLinks: 2, ratio: 0.6667m);
        AssertPage(pages[Site + "about.html"], PageStatus.Crawled, depth: 1, total: 3, internalLinks: 3, ratio: 1m);
        AssertPage(pages[Site + "products.html"], PageStatus.Crawled, depth: 1, total: 3, internalLinks: 2, ratio: 0.6667m);
        AssertPage(pages[Site + "team.html"], PageStatus.Crawled, depth: 2, total: 1, internalLinks: 1, ratio: 1m);
        AssertPage(pages[Site + "products/widget.html"], PageStatus.Crawled, depth: 2, total: 0, internalLinks: 0, ratio: 0m);
        AssertPage(pages[Site + "missing.html"], PageStatus.Failed, depth: 2, total: 0, internalLinks: 0, ratio: 0m);
        AssertPage(pages[Site + "file.pdf"], PageStatus.Skipped, depth: 2, total: 0, internalLinks: 0, ratio: 0m);
        Assert.Equal(404, pages[Site + "missing.html"].HttpStatus);

        Assert.Equal(10, await db.Edges.CountAsync(e => e.JobId == jobId));
        Assert.Equal(harness.Site.Requests.Count, harness.Site.Requests.Distinct().Count()); // each URL fetched once

        var tree = await harness.CreateJobService(db).GetTreeAsync(jobId, default);
        Assert.Equal(Site + "index.html", tree!.Root!.Url);
        Assert.Equal([Site + "about.html", Site + "products.html"], tree.Root.Children.Select(c => c.Url));
        Assert.Equal([Site + "missing.html", Site + "team.html"], tree.Root.Children[0].Children.Select(c => c.Url));
    }

    [Fact]
    public async Task Delivering_every_task_twice_creates_no_duplicate_rows_and_keeps_counters_exact()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();

        await harness.DrainAsync(deliveries: 2);

        // ...and replay the whole message history once more after the job has completed.
        var handler = harness.CreateHandler();
        foreach (var task in harness.Publisher.Published.ToList()) await handler.HandleAsync(task, default);

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(7, job.PagesTotal);
        Assert.Equal(7, job.PagesProcessed);
        Assert.Equal(7, await db.Pages.CountAsync(p => p.JobId == jobId));
        Assert.Equal(10, await db.Edges.CountAsync(e => e.JobId == jobId));
        Assert.Equal(7, harness.Site.Requests.Count); // duplicates did not even re-fetch
    }

    [Fact]
    public async Task Concurrent_duplicate_deliveries_of_the_same_task_are_applied_once()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();
        var rootTask = await harness.NextTaskAsync();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => harness.CreateHandler().HandleAsync(rootTask, default)));

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(1, job.PagesProcessed);
        Assert.Equal(3, job.PagesTotal); // root + about + products
        Assert.Equal(3, await db.Pages.CountAsync(p => p.JobId == jobId));
        Assert.Equal(3, await db.Edges.CountAsync(e => e.JobId == jobId));
        Assert.Equal(2, await harness.OutboxCountAsync(jobId)); // exactly one task per child, despite 8 deliveries
    }

    [Fact]
    public async Task Max_pages_limit_caps_the_crawl_and_the_job_still_completes()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(maxPages: 3);

        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(3, job.PagesTotal);
        Assert.Equal(3, await db.Pages.CountAsync(p => p.JobId == jobId));
    }

    [Fact]
    public async Task Max_depth_zero_crawls_only_the_start_page()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(maxDepth: 0);

        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(1, job.PagesTotal);
        Assert.Equal(3, await db.Edges.CountAsync(e => e.JobId == jobId)); // links are still recorded
    }

    [Fact]
    public async Task Canceled_job_stops_processing_remaining_tasks()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();
        await harness.CreateHandler().HandleAsync(await harness.NextTaskAsync(), default); // root only

        await using var db = postgres.CreateDbContext();
        var jobs = harness.CreateJobService(db);
        Assert.Equal(CancelResult.Canceled, await jobs.CancelAsync(jobId, default));
        Assert.Equal(CancelResult.AlreadyFinished, await jobs.CancelAsync(jobId, default));

        await harness.DrainAsync();

        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Canceled, job.Status);
        Assert.Equal(1, job.PagesProcessed);
        Assert.Single(harness.Site.Requests);

        // Nothing is left waiting: the root keeps its result, every page that was still queued is Canceled.
        var pages = await db.Pages.AsNoTracking().Where(p => p.JobId == jobId).ToListAsync();
        Assert.Equal(PageStatus.Crawled, pages.Single(p => p.Depth == 0).Status);
        Assert.NotEmpty(pages.Where(p => p.Depth > 0));
        Assert.All(pages.Where(p => p.Depth > 0), p => Assert.Equal(PageStatus.Canceled, p.Status));
    }

    [Fact]
    public async Task Unreachable_start_url_fails_the_job_with_a_reason()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(url: Site + "nope.html");

        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("HTTP 404", job.FailureReason);
    }

    [Fact]
    public async Task Task_for_an_unknown_job_is_poison()
    {
        var harness = new CrawlHarness(postgres);
        var task = CrawlPageTask.Create(Guid.NewGuid(), Guid.NewGuid(), FixtureSiteHandler.Root, 0, Guid.NewGuid());

        await Assert.ThrowsAsync<PoisonMessageException>(() => harness.CreateHandler().HandleAsync(task, default));
    }

    private static void AssertPage(CrawlPage page, PageStatus status, int depth, int total, int internalLinks, decimal ratio)
    {
        Assert.Equal(status, page.Status);
        Assert.Equal(depth, page.Depth);
        Assert.Equal(total, page.TotalLinks);
        Assert.Equal(internalLinks, page.InternalLinks);
        Assert.Equal(ratio, page.DomainLinkRatio);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1_000_000)]
    public async Task History_page_far_past_the_end_is_empty(int page)
    {
        var harness = new CrawlHarness(postgres);
        await harness.CreateJobAsync();

        await using var db = postgres.CreateDbContext();
        var history = await harness.CreateJobService(db).ListAsync(page, pageSize: 20, default);

        Assert.Empty(history.Items);
        Assert.True(history.Total >= 1);
    }
}
