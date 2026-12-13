using Crawler.Infrastructure.Outbox;
using Microsoft.Extensions.Options;

namespace Crawler.Worker.Messaging;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    /// <summary>
    /// How often the outbox is checked when nothing in this process signaled new rows. Bounds the delay before a
    /// job created by the API starts.
    /// </summary>
    public int PollIntervalMs { get; set; } = 500;

    public int BatchSize { get; set; } = OutboxRelay.DefaultBatchSize;
}

/// <summary>
/// Runs <see cref="OutboxRelay"/> until the outbox is empty, then waits for a signal from this process
/// (a page with new children was committed) or the poll interval. Safe to run in every worker instance.
/// </summary>
public sealed class OutboxRelayService(
    OutboxRelay relay,
    OutboxSignal signal,
    IOptions<OutboxOptions> options,
    ILogger<OutboxRelayService> logger) : BackgroundService
{
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromMilliseconds(options.Value.PollIntervalMs);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await relay.PublishBatchAsync(stoppingToken, options.Value.BatchSize) == options.Value.BatchSize)
                {
                    // a full batch: there may be more
                }
                await signal.WaitAsync(poll, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Broker or database unavailable: the rows stay in the outbox and are published once it is back.
                logger.LogWarning(ex, "Outbox relay failed; retrying in {Delay}", ErrorBackoff);
                await Task.Delay(ErrorBackoff, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }
}
