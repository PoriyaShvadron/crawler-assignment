using Crawler.Domain.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Worker.Crawling;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Tests.Integration;

/// <summary>
/// Pages are processed concurrently, so a page can be discovered through a long path before its shortest one.
/// These tests control the delivery order to make "a" slow, so that x is first reached through b -> c.
///
/// Fixture (shortest depth):  depth/index (0) -> a (1) -> x (2) -> y (3) -> z (4)
///                                            -> b (1) -> c (2) -> x
/// </summary>
[Collection(PostgresCollection.Name)]
public class ShortestPathDepthTests(PostgresFixture postgres)
{
    private const string Site = "http://fixture.test/depth/";

    [Fact]
    public async Task Queued_page_found_again_through_a_shorter_path_takes_the_shorter_depth_and_parent()
    {
        var run = await StartAsync(maxDepth: 3);

        await run.DeliverAsync("index", "b", "c"); // x is recorded at depth 3 by c
        Assert.Equal(3, (await run.PageAsync("x")).Depth);

        await run.DeliverAsync("a"); // x is still queued; its message keeps the stale depth 3
        await run.DeliverAsync("x", "y");

        var pages = await run.PagesAsync();
        AssertPlace(pages, "x", depth: 2, parent: "a");
        AssertPlace(pages, "y", depth: 3, parent: "x"); // x was below maxDepth at its true depth, so y was followed
        Assert.Equal(PageStatus.Crawled, pages["y"].Status);
        await run.AssertCompletedAsync(pages: 6);
    }

    [Fact]
    public async Task Crawled_page_found_again_through_a_shorter_path_has_its_unfollowed_links_queued()
    {
        var run = await StartAsync(maxDepth: 3);

        await run.DeliverAsync("index", "b", "c", "x"); // x is crawled at depth 3 = maxDepth: y is not followed
        Assert.DoesNotContain("y", (await run.PagesAsync()).Keys);

        await run.DeliverAsync("a"); // shorter path to x: x moves up and y is queued

        var job = await run.JobAsync();
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal((6, 5), (job.PagesTotal, job.PagesProcessed));

        await run.DeliverAsync("y");

        var pages = await run.PagesAsync();
        AssertPlace(pages, "x", depth: 2, parent: "a");
        AssertPlace(pages, "y", depth: 3, parent: "x");
        Assert.Equal(PageStatus.Crawled, pages["y"].Status);
        await run.AssertCompletedAsync(pages: 6);
        Assert.Equal(run.Harness.Site.Requests.Count, run.Harness.Site.Requests.Distinct().Count()); // nothing fetched twice
    }

    [Fact]
    public async Task Shorter_depth_spreads_through_pages_that_were_already_crawled()
    {
        var run = await StartAsync(maxDepth: 4);

        await run.DeliverAsync("index", "b", "c", "x", "y"); // x at 3, y at 4 = maxDepth: z is not followed
        Assert.Equal(4, (await run.PageAsync("y")).Depth);

        await run.DeliverAsync("a"); // x -> 2, then y -> 3, then z is queued at 4
        await run.DeliverAsync("z");

        var pages = await run.PagesAsync();
        AssertPlace(pages, "x", depth: 2, parent: "a");
        AssertPlace(pages, "y", depth: 3, parent: "x");
        AssertPlace(pages, "z", depth: 4, parent: "y");
        await run.AssertCompletedAsync(pages: 7);
    }

    [Fact]
    public async Task Links_queued_after_a_shorter_path_respect_the_page_budget_and_redelivery()
    {
        var run = await StartAsync(maxDepth: 3, maxPages: 5); // index, a, b, c, x use the whole budget

        await run.DeliverAsync("index", "b", "c", "x");
        var a = await run.DeliverAsync("a");
        await run.Handler.HandleAsync(a, CancellationToken.None); // duplicate delivery of the page that shortened the path

        var pages = await run.PagesAsync();
        AssertPlace(pages, "x", depth: 2, parent: "a");
        Assert.DoesNotContain("y", pages.Keys); // no budget left
        await run.AssertCompletedAsync(pages: 5);
    }

    [Fact]
    public async Task Page_found_again_through_a_longer_path_keeps_its_depth_and_parent()
    {
        var run = await StartAsync(maxDepth: 3);

        await run.Harness.DrainAsync(); // breadth-first order: a records x at depth 2 before c sees it

        var pages = await run.PagesAsync();
        AssertPlace(pages, "x", depth: 2, parent: "a");
        await run.AssertCompletedAsync(pages: 6);
    }

    private static void AssertPlace(Dictionary<string, CrawlPage> pages, string page, int depth, string parent)
    {
        Assert.Equal(depth, pages[page].Depth);
        Assert.Equal(pages[parent].Id, pages[page].ParentPageId);
    }

    private async Task<Run> StartAsync(int maxDepth, int? maxPages = null)
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync(maxDepth, maxPages, Site + "index.html");
        return new Run(postgres, harness, jobId);
    }

    /// <summary>One job whose tasks are delivered in the order the test names them.</summary>
    private sealed class Run(PostgresFixture postgres, CrawlHarness harness, Guid jobId)
    {
        private readonly Dictionary<string, CrawlPageTask> _pending = [];

        public CrawlHarness Harness => harness;
        public PageTaskHandler Handler { get; } = harness.CreateHandler();

        public async Task<CrawlPageTask> DeliverAsync(params string[] pages)
        {
            CrawlPageTask? last = null;
            foreach (var page in pages)
            {
                await harness.RelayAsync();
                while (harness.Publisher.Pending.TryDequeue(out var task)) _pending[task.Url] = task;

                Assert.True(_pending.Remove(Url(page), out last), $"No task published for {page}.");
                await Handler.HandleAsync(last!, CancellationToken.None);
            }
            return last!;
        }

        /// <summary>The job's pages by short name ("x" for depth/x.html).</summary>
        public async Task<Dictionary<string, CrawlPage>> PagesAsync()
        {
            await using var db = postgres.CreateDbContext();
            return await db.Pages.Where(p => p.JobId == jobId)
                .ToDictionaryAsync(p => p.Url[Site.Length..^".html".Length]);
        }

        public async Task<CrawlPage> PageAsync(string page) => (await PagesAsync())[page];

        public async Task<CrawlJob> JobAsync()
        {
            await using var db = postgres.CreateDbContext();
            return await db.Jobs.SingleAsync(j => j.Id == jobId);
        }

        public async Task AssertCompletedAsync(int pages)
        {
            await harness.RelayAsync();
            Assert.Empty(harness.Publisher.Pending); // no task left undelivered

            var job = await JobAsync();
            Assert.Equal(JobStatus.Completed, job.Status);
            Assert.Equal((pages, pages), (job.PagesTotal, job.PagesProcessed));
            Assert.Equal(pages, (await PagesAsync()).Count);
        }

        private static string Url(string page) => Site + page + ".html";
    }
}
