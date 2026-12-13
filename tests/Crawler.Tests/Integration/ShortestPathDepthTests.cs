using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Tests.Integration;

/// <summary>
/// Pages are processed concurrently, so a page can be discovered through a long path before its shortest one.
///
/// Fixture (shortest depth):  depth/index (0) -> a (1) -> x (2) -> y (3)
///                                            -> b (1) -> c (2) -> x
/// </summary>
[Collection(PostgresCollection.Name)]
public class ShortestPathDepthTests(PostgresFixture postgres)
{
    private const string Site = "http://fixture.test/depth/";

    [Fact]
    public async Task Queued_page_found_again_through_a_shorter_path_takes_the_shorter_depth_and_parent()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(maxDepth: 3, url: Site + "index.html");
        var handler = harness.CreateHandler();
        var pending = new Dictionary<string, CrawlPageTask>();

        // "a" is slow: the long path index -> b -> c reaches x first and records it at depth 3.
        foreach (var page in new[] { "index", "b", "c" }) await DeliverAsync(page);

        await using (var db = postgres.CreateDbContext())
        {
            var x = await db.Pages.SingleAsync(p => p.JobId == jobId && p.Url == Site + "x.html");
            Assert.Equal(3, x.Depth);
        }

        // "a" finishes while x is still queued, then x is delivered with the stale depth 3 in its message.
        await DeliverAsync("a");
        var staleTask = pending[Site + "x.html"];
        Assert.Equal(3, staleTask.Depth);
        await DeliverAsync("x");
        await DeliverAsync("y");

        await using (var db = postgres.CreateDbContext())
        {
            var pages = await db.Pages.Where(p => p.JobId == jobId).ToDictionaryAsync(p => p.Url);
            var x = pages[Site + "x.html"];
            Assert.Equal(2, x.Depth);
            Assert.Equal(pages[Site + "a.html"].Id, x.ParentPageId);

            // x is below maxDepth at its true depth, so its link was followed.
            var y = pages[Site + "y.html"];
            Assert.Equal(PageStatus.Crawled, y.Status);
            Assert.Equal(3, y.Depth);
            Assert.Equal(x.Id, y.ParentPageId);

            var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
            Assert.Equal(JobStatus.Completed, job.Status);
            Assert.Equal(6, job.PagesTotal);
            Assert.Equal(6, job.PagesProcessed);
        }

        async Task DeliverAsync(string page)
        {
            await harness.RelayAsync();
            while (harness.Publisher.Pending.TryDequeue(out var task)) pending[task.Url] = task;

            Assert.True(pending.Remove(Site + page + ".html", out var next), $"No task published for {page}.");
            await handler.HandleAsync(next!, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Page_found_again_through_a_longer_path_keeps_its_depth_and_parent()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(maxDepth: 3, url: Site + "index.html");

        await harness.DrainAsync(); // breadth-first order: a records x at depth 2 before c sees it

        await using var db = postgres.CreateDbContext();
        var pages = await db.Pages.Where(p => p.JobId == jobId).ToDictionaryAsync(p => p.Url);
        Assert.Equal(2, pages[Site + "x.html"].Depth);
        Assert.Equal(pages[Site + "a.html"].Id, pages[Site + "x.html"].ParentPageId);
        Assert.Equal(JobStatus.Completed, (await db.Jobs.SingleAsync(j => j.Id == jobId)).Status);
    }
}
