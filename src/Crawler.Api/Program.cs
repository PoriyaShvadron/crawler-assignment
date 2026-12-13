using System.Text.Json.Serialization;
using Crawler.Api.Jobs;
using Crawler.Infrastructure;
using Crawler.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

if (await HealthProbe.TryRunAsync(args) is { } probeExitCode) return probeExitCode; // Docker HEALTHCHECK

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders().AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.UseUtcTimestamp = true;
});

builder.Services.AddCrawlerPersistence(builder.Configuration); // no broker: tasks go through the outbox
builder.Services.AddScoped<JobService>();
builder.Services.Configure<CrawlPolicyOptions>(builder.Configuration.GetSection(CrawlPolicyOptions.SectionName));
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapJobEndpoints();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(DependencyInjection.ReadyTag) });

await MigrateAsync(app);
app.Run();
return 0;

// The API owns the schema. Retries cover the database still starting up.
static async Task MigrateAsync(WebApplication app)
{
    if (!app.Configuration.GetValue("Database:MigrateOnStartup", true)) return;

    var logger = app.Services.GetRequiredService<ILogger<Program>>();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CrawlerDbContext>().Database.MigrateAsync();
            return;
        }
        catch (Exception ex) when (attempt < 10)
        {
            logger.LogWarning(ex, "Database not ready (attempt {Attempt}); retrying", attempt);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}
