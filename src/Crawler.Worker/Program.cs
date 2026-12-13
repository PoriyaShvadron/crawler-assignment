using Crawler.Infrastructure;
using Crawler.Worker.Crawling;
using Crawler.Worker.Jobs;
using Crawler.Worker.Messaging;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Http.Resilience;
using Polly;

if (await HealthProbe.TryRunAsync(args) is { } probeExitCode) return probeExitCode; // Docker HEALTHCHECK

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders().AddJsonConsole(o =>
{
    o.IncludeScopes = true; // JobId / PageId / CorrelationId on every line
    o.UseUtcTimestamp = true;
});

builder.Services.AddCrawlerPersistence(builder.Configuration);
builder.Services.AddCrawlerMessaging(builder.Configuration);
builder.Services.Configure<OutboxOptions>(builder.Configuration.GetSection(OutboxOptions.SectionName));
builder.Services.AddHostedService<OutboxRelayService>();
builder.Services.Configure<ReaperOptions>(builder.Configuration.GetSection(ReaperOptions.SectionName));
builder.Services.AddHostedService<StalledJobReaper>();

var crawl = builder.Configuration.GetSection(CrawlOptions.SectionName).Get<CrawlOptions>() ?? new CrawlOptions();
builder.Services.Configure<CrawlOptions>(builder.Configuration.GetSection(CrawlOptions.SectionName));

builder.Services
    .AddHttpClient<IPageFetcher, HttpPageFetcher>(http =>
    {
        http.Timeout = Timeout.InfiniteTimeSpan; // timeouts are owned by the pipeline + fetcher
        http.DefaultRequestHeaders.UserAgent.ParseAdd(crawl.UserAgent);
        http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.1");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        ConnectCallback = GuardedConnector.Create(crawl.AllowPrivateNetworks) // SSRF guard, applies to redirects too
    })
    .AddResilienceHandler("page-fetch", pipeline =>
    {
        // Transient = 5xx, 408, 429, network errors and per-attempt timeouts, except an SSRF refusal,
        // which would be refused again on every attempt.
        pipeline.AddRetry(new HttpRetryStrategyOptions
        {
            MaxRetryAttempts = crawl.MaxRetries,
            BackoffType = DelayBackoffType.Exponential,
            Delay = TimeSpan.FromMilliseconds(500),
            UseJitter = true,
            ShouldHandle = args => ValueTask.FromResult(
                GuardedConnector.FindBlocked(args.Outcome.Exception) is null &&
                HttpClientResiliencePredicates.IsTransient(args.Outcome))
        });
        pipeline.AddTimeout(TimeSpan.FromSeconds(crawl.AttemptTimeoutSeconds));
    });

builder.Services.AddTransient<PageTaskHandler>();
builder.Services.AddSingleton<ConsumerState>();
builder.Services.AddHostedService<PageTaskConsumer>();
builder.Services.AddHealthChecks()
    .AddCheck<ConsumerState>("consumer", tags: [DependencyInjection.ReadyTag]);

var app = builder.Build();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(DependencyInjection.ReadyTag) });

app.Run();
return 0;
