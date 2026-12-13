using Crawler.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Tests.Integration;

/// <summary>No job stays Running forever: dead-lettered pages are recorded, and stalled jobs are reaped.</summary>
[Collection(PostgresCollection.Name)]
public class RecoveryTests(PostgresFixture postgres)
{
    private const string Site = "http://fixture.test/";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task Giving_up_on_a_page_records_it_as_failed_and_the_job_still_completes()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();
        var handler = harness.CreateHandler();
        await handler.HandleAsync(await harness.NextTaskAsync(), default); // root

        var about = await harness.NextTaskAsync();
        Assert.Equal(Site + "about.html", about.Url);
        await handler.GiveUpAsync(about, "database timeout", default); // its attempts ran out

        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(job.PagesTotal, job.PagesProcessed);

        var page = await db.Pages.SingleAsync(p => p.Id == about.PageId);
        Assert.Equal(PageStatus.Failed, page.Status);
        Assert.Contains("database timeout", page.Error);
        Assert.False(await db.Pages.AnyAsync(p => p.JobId == jobId && p.Url == Site + "team.html")); // never discovered
    }

    [Fact]
    public async Task Giving_up_on_the_start_page_fails_the_job_with_the_reason()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();

        await harness.CreateHandler().GiveUpAsync(await harness.NextTaskAsync(), "broker flapping", default);

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("broker flapping", job.FailureReason);
    }

    [Fact]
    public async Task Giving_up_on_a_page_that_was_recorded_meanwhile_changes_nothing()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();
        var handler = harness.CreateHandler();
        var root = await harness.NextTaskAsync();
        await handler.HandleAsync(root, default);

        await handler.GiveUpAsync(root, "late duplicate", default);

        await using var db = postgres.CreateDbContext();
        var page = await db.Pages.SingleAsync(p => p.Id == root.PageId);
        Assert.Equal(PageStatus.Crawled, page.Status);
        Assert.Equal(1, (await db.Jobs.SingleAsync(j => j.Id == jobId)).PagesProcessed);
    }

    [Fact]
    public async Task Reaper_fails_only_active_jobs_without_recent_progress_and_abandons_their_queued_pages()
    {
        var harness = new CrawlHarness(postgres);

        var handler = harness.CreateHandler();

        // Running, root done, both child tasks lost.
        var stalled = await harness.CreateJobAsync();
        await handler.HandleAsync(await harness.NextTaskAsync(), default);
        var lostChild = await harness.NextTaskAsync();
        harness.Publisher.Pending.Clear();

        // Completed long ago.
        var finished = await harness.CreateJobAsync(maxDepth: 0);
        await handler.HandleAsync(await harness.NextTaskAsync(), default);

        // Pending, just created.
        var active = await harness.CreateJobAsync();

        await using var db = postgres.CreateDbContext();
        await db.Jobs.Where(j => j.Id == stalled || j.Id == finished)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LastActivityAt, DateTimeOffset.UtcNow.AddMinutes(-30)));

        var reaped = await harness.Store.FailStalledJobsAsync(StallTimeout, default);

        Assert.Contains(stalled, reaped);
        Assert.DoesNotContain(active, reaped);
        Assert.DoesNotContain(finished, reaped); // already Completed: never touched

        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == stalled);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Contains("No progress for 10 minutes", job.FailureReason);
        Assert.NotNull(job.CompletedAt);
        Assert.False(await db.Pages.AnyAsync(p => p.JobId == stalled && p.Status == PageStatus.Queued));

        // A task of the reaped job that turns up late is dropped, not crawled.
        var requestsBefore = harness.Site.Requests.Count;
        await harness.CreateHandler().HandleAsync(lostChild, default);
        Assert.Equal(requestsBefore, harness.Site.Requests.Count);

        Assert.Empty(await harness.Store.FailStalledJobsAsync(StallTimeout, default)); // idempotent
    }
}
