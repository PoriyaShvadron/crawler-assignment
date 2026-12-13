using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Persistence;
using Crawler.Worker.Messaging;
using Microsoft.Extensions.Options;

namespace Crawler.Worker.Jobs;

public sealed class ReaperOptions
{
    public const string SectionName = "Reaper";

    /// <summary>
    /// A Pending/Running job that records nothing for this long is failed, once this worker has also been consuming
    /// without a break for the same length of time (see <see cref="ReapGate"/>). Must stay well above the worst case for
    /// one page: the HTTP budget (60 s) plus all message retries (5 attempts x 10 s delay), plus queue backlog.
    /// </summary>
    public int StallTimeoutMinutes { get; set; } = 10;

    public int CheckIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Decides whether "no progress for the stall timeout" can be blamed on the jobs. While this worker cannot consume
/// (broker down, or the worker itself just started) nothing can progress, so idle time says nothing about a job.
/// Reaping is allowed only after the worker has been able to consume for a full stall timeout without a break:
/// a job still idle after that had every chance to move and did not.
/// </summary>
public sealed class ReapGate(TimeSpan stallTimeout)
{
    private DateTimeOffset? _consumingSince;

    public bool ShouldReap(bool canConsume, DateTimeOffset now)
    {
        if (!canConsume)
        {
            _consumingSince = null;
            return false;
        }

        _consumingSince ??= now;
        return now - _consumingSince >= stallTimeout;
    }
}

/// <summary>
/// Periodically fails jobs that stopped making progress, so no job stays Running forever. Every worker instance runs
/// it; the reap is a single guarded UPDATE, so concurrent reapers cannot fail a job twice or race a live worker.
/// It stands down during a broker outage (see <see cref="ReapGate"/>), so an outage only delays jobs.
/// </summary>
public sealed class StalledJobReaper(
    CrawlStore store,
    RabbitConnection connection,
    ConsumerState consumer,
    IOptions<ReaperOptions> options,
    ILogger<StalledJobReaper> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var stallTimeout = TimeSpan.FromMinutes(options.Value.StallTimeoutMinutes);
        var gate = new ReapGate(stallTimeout);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.CheckIntervalSeconds));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var canConsume = consumer.IsConsuming && connection.IsOpen;
                if (gate.ShouldReap(canConsume, DateTimeOffset.UtcNow)) await ReapAsync(stallTimeout, stoppingToken);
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
