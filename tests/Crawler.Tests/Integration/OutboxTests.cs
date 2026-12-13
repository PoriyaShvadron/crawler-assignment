using Crawler.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Crawler.Tests.Integration;

/// <summary>One PostgreSQL container for all integration test classes; they run one after another.</summary>
[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

/// <summary>The transactional outbox: tasks are never lost and never published for state that was not committed.</summary>
[Collection(PostgresCollection.Name)]
public class OutboxTests(PostgresFixture postgres)
{
    [Fact]
    public async Task Creating_a_job_writes_its_root_task_to_the_outbox_and_publishes_nothing_directly()
    {
        var harness = new CrawlHarness(postgres);

        var jobId = await harness.CreateJobAsync();

        Assert.Empty(harness.Publisher.Published);
        Assert.Equal(1, await harness.OutboxCountAsync(jobId));

        await harness.RelayAsync();

        var task = Assert.Single(harness.Publisher.Published);
        Assert.Equal(jobId, task.JobId);
        Assert.Equal(jobId, task.CorrelationId);
        Assert.Equal(0, await harness.OutboxCountAsync(jobId)); // deleted once the broker confirmed
    }

    [Fact]
    public async Task Child_tasks_survive_a_broker_outage_and_the_crawl_completes_once_it_is_back()
    {
        var harness = new CrawlHarness(postgres);
        var jobId = await harness.CreateJobAsync();
        await harness.CreateHandler().HandleAsync(await harness.NextTaskAsync(), default); // root: 2 children committed

        harness.Publisher.BrokerDown = true;
        await Assert.ThrowsAsync<InvalidOperationException>(harness.RelayAsync);
        Assert.Equal(2, await harness.OutboxCountAsync(jobId)); // rolled back, nothing lost

        harness.Publisher.BrokerDown = false;
        await harness.DrainAsync();

        await using var db = postgres.CreateDbContext();
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.Equal(7, job.PagesProcessed);
        Assert.Equal(0, await harness.OutboxCountAsync(jobId));
    }

    [Fact]
    public async Task Concurrent_relays_never_publish_the_same_row_twice()
    {
        var harness = new CrawlHarness(postgres);
        for (var i = 0; i < 20; i++) await harness.CreateJobAsync();

        // Batches of one, four relays at once: SKIP LOCKED hands each row to exactly one of them.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            while (await harness.Relay.PublishBatchAsync(default, batchSize: 1) > 0) { }
        }));

        Assert.Equal(20, harness.Publisher.Published.Count);
        Assert.Equal(20, harness.Publisher.Published.Select(t => t.PageId).Distinct().Count());
    }
}
