using Crawler.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace Crawler.Worker.Jobs;

public sealed class ReaperOptions
{
    public const string SectionName = "Reaper";

    /// <summary>
    /// A Pending/Running job that records nothing for this long is failed. Must stay well above the worst case for
    /// one page: the HTTP budget (60 s) plus all message retries (5 attempts x 10 s delay), plus queue backlog.
    /// </summary>
    public int StallTimeoutMinutes { get; set; } = 10;

    public int CheckIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Periodically fails jobs that stopped making progress, so no job stays Running forever. Every worker instance runs
/// it; the reap is a single guarded UPDATE, so concurrent reapers cannot fail a job twice or race a live worker.
/// </summary>
public sealed class StalledJobReaper(CrawlStore store, IOptions<ReaperOptions> options, ILogger<StalledJobReaper> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var stallTimeout = TimeSpan.FromMinutes(options.Value.StallTimeoutMinutes);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.CheckIntervalSeconds));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReapAsync(stallTimeout, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private async Task ReapAsync(TimeSpan stallTimeout, CancellationToken ct)
    {
        try
        {
            foreach (var jobId in await store.FailStalledJobsAsync(stallTimeout, ct))
            {
                using var scope = logger.BeginScope(new Dictionary<string, object> { ["JobId"] = jobId, ["CorrelationId"] = jobId });
                logger.LogWarning("Job failed by the reaper: no progress for {StallTimeout}", stallTimeout);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Stalled-job check failed; will retry on the next tick");
        }
    }
}
