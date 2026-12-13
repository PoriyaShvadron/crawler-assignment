using System.Net;
using Crawler.Api.Jobs;
using Crawler.Infrastructure.Messaging;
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

/// <summary>Stands in for RabbitMQ: collects published tasks so the test decides when (and how often) to deliver them.</summary>
public sealed class InMemoryPublisher : IPageTaskPublisher
{
    public Queue<CrawlPageTask> Pending { get; } = new();
    public List<CrawlPageTask> Published { get; } = [];

    public Task PublishAsync(IReadOnlyCollection<CrawlPageTask> tasks, CancellationToken ct)
    {
        foreach (var task in tasks)
        {
            Pending.Enqueue(task);
            Published.Add(task);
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

/// <summary>Wires the real API use case, worker handler, fetcher and SQL store around the fakes above.</summary>
public sealed class CrawlHarness(PostgresFixture postgres)
{
    public InMemoryPublisher Publisher { get; } = new();
    public FixtureSiteHandler Site { get; } = new();

    public async Task<Guid> CreateJobAsync(int maxDepth = 2, int? maxPages = null)
    {
        await using var db = postgres.CreateDbContext();
        var jobs = new JobService(db, Publisher, NullLogger<JobService>.Instance);
        var jobId = await jobs.CreateAsync(FixtureSiteHandler.Root, FixtureSiteHandler.Root, maxDepth, CancellationToken.None);

        if (maxPages is { } limit)
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.MaxPages, limit));
        return jobId;
    }

    public PageTaskHandler CreateHandler() => new(
        new CrawlStore(postgres.DataSource),
        new HttpPageFetcher(new HttpClient(Site, disposeHandler: false), Options.Create(new CrawlOptions())),
        Publisher,
        NullLogger<PageTaskHandler>.Instance);

    /// <summary>Delivers every pending task <paramref name="deliveries"/> times until the queue is empty.</summary>
    public async Task DrainAsync(int deliveries = 1)
    {
        var handler = CreateHandler();
        while (Publisher.Pending.TryDequeue(out var task))
        {
            for (var i = 0; i < deliveries; i++) await handler.HandleAsync(task, CancellationToken.None);
        }
    }
}
