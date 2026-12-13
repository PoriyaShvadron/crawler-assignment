using System.Net;
using Crawler.Api.Jobs;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Outbox;
using Crawler.Infrastructure.Persistence;
using Crawler.Worker.Crawling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Crawler.Tests.Integration;

/// <summary>Real PostgreSQL (Testcontainers) with the real migrations; shared by all integration tests.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:16-alpine").Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();
    }

    public CrawlerDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<CrawlerDbContext>().UseNpgsql(DataSource).Options);

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await _container.DisposeAsync();
    }
}

/// <summary>
/// Stands in for RabbitMQ: collects published tasks so the test decides when (and how often) to deliver them.
/// Tests share one database and its outbox, so only tasks of jobs this harness created are kept.
/// </summary>
public sealed class InMemoryPublisher(ISet<Guid> ownJobs) : IPageTaskPublisher
{
    public Queue<CrawlPageTask> Pending { get; } = new();
    public List<CrawlPageTask> Published { get; } = [];

    /// <summary>Simulates the broker refusing publishes (no confirm).</summary>
    public bool BrokerDown { get; set; }

    public Task PublishAsync(IReadOnlyCollection<CrawlPageTask> tasks, CancellationToken ct)
    {
        if (BrokerDown) throw new InvalidOperationException("Broker unavailable (simulated).");

        lock (Published) // concurrent relays in OutboxTests
        {
            foreach (var task in tasks.Where(t => ownJobs.Contains(t.JobId)))
            {
                Pending.Enqueue(task);
                Published.Add(task);
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>Serves tests/Fixtures/site as http://fixture.test/ without any network.</summary>
public sealed class FixtureSiteHandler : HttpMessageHandler
{
    public const string Root = "http://fixture.test/index.html";
    private static readonly string SiteDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "site");

    public List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        lock (Requests) Requests.Add(path);

        var file = Path.Combine(SiteDirectory, path.Replace('/', Path.DirectorySeparatorChar));
        if (request.RequestUri.Host != "fixture.test" || !File.Exists(file))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });

        var content = new ByteArrayContent(File.ReadAllBytes(file));
        content.Headers.ContentType = new(path.EndsWith(".pdf") ? "application/pdf" : "text/html") { CharSet = "utf-8" };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
    }
}

/// <summary>
/// Wires the real API use case, worker handler, fetcher, SQL store and outbox relay around the fakes above.
/// Tasks travel exactly as in production: written to the outbox in the state-changing transaction, then moved to
/// the (in-memory) broker by <see cref="RelayAsync"/>.
/// </summary>
public sealed class CrawlHarness
{
    private readonly PostgresFixture _postgres;
    private readonly HashSet<Guid> _jobs = [];

    public CrawlHarness(PostgresFixture postgres)
    {
        _postgres = postgres;
        Publisher = new InMemoryPublisher(_jobs);
        Relay = new OutboxRelay(postgres.DataSource, Publisher, NullLogger<OutboxRelay>.Instance);
    }

    public InMemoryPublisher Publisher { get; }
    public OutboxRelay Relay { get; }
    public FixtureSiteHandler Site { get; } = new();
    public CrawlStore Store => new(_postgres.DataSource);

    public JobService CreateJobService(CrawlerDbContext db) => new(db, NullLogger<JobService>.Instance);

    public async Task<Guid> CreateJobAsync(int maxDepth = 2, int? maxPages = null, string url = FixtureSiteHandler.Root)
    {
        await using var db = _postgres.CreateDbContext();
        var jobId = await CreateJobService(db).CreateAsync(url, url, maxDepth, CancellationToken.None);
        _jobs.Add(jobId);

        if (maxPages is { } limit)
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.MaxPages, limit));
        return jobId;
    }

    public PageTaskHandler CreateHandler() => new(
        Store,
        new HttpPageFetcher(new HttpClient(Site, disposeHandler: false), Options.Create(new CrawlOptions())),
        new OutboxSignal(),
        NullLogger<PageTaskHandler>.Instance);

    /// <summary>Publishes everything in the outbox to <see cref="Publisher"/>.</summary>
    public async Task RelayAsync()
    {
        while (await Relay.PublishBatchAsync(CancellationToken.None) > 0) { }
    }

    /// <summary>Relays and delivers every task <paramref name="deliveries"/> times until nothing is left.</summary>
    public async Task DrainAsync(int deliveries = 1)
    {
        var handler = CreateHandler();
        await RelayAsync();
        while (Publisher.Pending.TryDequeue(out var task))
        {
            for (var i = 0; i < deliveries; i++) await handler.HandleAsync(task, CancellationToken.None);
            await RelayAsync();
        }
    }

    /// <summary>Takes the next task off the in-memory queue, relaying the outbox first if needed.</summary>
    public async Task<CrawlPageTask> NextTaskAsync()
    {
        if (Publisher.Pending.Count == 0) await RelayAsync();
        return Publisher.Pending.Dequeue();
    }

    public async Task<int> OutboxCountAsync(Guid jobId)
    {
        await using var db = _postgres.CreateDbContext();
        return await db.Outbox.CountAsync(m => m.JobId == jobId);
    }
}
