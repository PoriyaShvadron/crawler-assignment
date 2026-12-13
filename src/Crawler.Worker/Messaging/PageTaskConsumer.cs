using System.Text.Json;
using Crawler.Infrastructure.Messaging;
using Crawler.Worker.Crawling;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Crawler.Worker.Messaging;

public sealed class ConsumerState : IHealthCheck
{
    public volatile bool IsConsuming;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(IsConsuming ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Not consuming from the task queue."));
}

public enum ConsumerHealth
{
    Consuming,
    /// <summary>The connection is down; the client library is restoring it together with the channel and the consumer.</summary>
    Recovering,
    /// <summary>The connection is fine but the channel or the subscription is gone: nothing will restore it but us.</summary>
    Broken
}

/// <summary>
/// Turns a series of health checks into two decisions: is the worker consuming right now, and must the subscription
/// be rebuilt. A rebuild needs several Broken checks in a row, so a recovery still in flight is not cut short.
/// </summary>
public sealed class ConsumerWatch(int brokenChecksBeforeRestart = ConsumerWatch.DefaultBrokenChecksBeforeRestart)
{
    public const int DefaultBrokenChecksBeforeRestart = 2;
    private int _brokenChecks;

    public (bool IsConsuming, bool Restart) Observe(ConsumerHealth health)
    {
        _brokenChecks = health == ConsumerHealth.Broken ? _brokenChecks + 1 : 0;
        return (health == ConsumerHealth.Consuming, _brokenChecks >= brokenChecksBeforeRestart);
    }
}

/// <summary>
/// Consumes <c>crawl.page-tasks</c> with manual acks.
///   success                      -> ack
///   poison (can never succeed)   -> reject without requeue -> DLQ
///   any other failure (transient)-> re-publish to the delay queue with x-attempt+1 and an expiration, then ack;
///                                   after MaxAttempts -> record the page as Failed, reject -> DLQ
/// </summary>
public sealed class PageTaskConsumer(
    RabbitConnection connection,
    RabbitPageTaskPublisher publisher,
    IServiceScopeFactory scopes,
    ConsumerState state,
    ILogger<PageTaskConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private IChannel? _channel;

    private sealed record Subscription(IConnection Connection, IChannel Channel, AsyncEventingBasicConsumer Consumer);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var subscription = await StartConsumingAsync(stoppingToken);
                state.IsConsuming = true;
                logger.LogInformation("Consuming {Queue} (prefetch {Prefetch})", RabbitTopology.TaskQueue, connection.Options.Prefetch);

                await WatchAsync(subscription, stoppingToken);
                logger.LogWarning("The consumer channel or subscription was closed; reopening in {Delay}", ReconnectDelay);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not start consuming; retrying in {Delay}", ReconnectDelay);
            }

            state.IsConsuming = false;
            await CloseChannelAsync();
            await Task.Delay(ReconnectDelay, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
        state.IsConsuming = false;
    }

    /// <summary>
    /// The client library restores a lost connection by itself, with its channels and consumers. It does not restore a
    /// channel the broker closed on its own (a channel-level error) or a subscription the broker canceled (the queue
    /// was deleted). Left alone, the worker would then sit idle and still report healthy.
    /// </summary>
    public static ConsumerHealth Assess(bool connectionOpen, bool channelOpen, bool consumerRunning) =>
        !connectionOpen ? ConsumerHealth.Recovering
        : channelOpen && consumerRunning ? ConsumerHealth.Consuming
        : ConsumerHealth.Broken;

    /// <summary>Keeps <see cref="ConsumerState"/> truthful and returns when the subscription has to be rebuilt.</summary>
    private async Task WatchAsync(Subscription subscription, CancellationToken ct)
    {
        var watch = new ConsumerWatch();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(connection.Options.ConsumerCheckIntervalMs));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var health = Assess(subscription.Connection.IsOpen, subscription.Channel.IsOpen, subscription.Consumer.IsRunning);
            (state.IsConsuming, var restart) = watch.Observe(health);
            if (restart) return;
        }
    }

    private async Task<Subscription> StartConsumingAsync(CancellationToken ct)
    {
        var options = connection.Options;
        var conn = await connection.GetAsync(ct);
        var channel = await conn.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: false, publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: options.Prefetch), ct);
        _channel = channel;

        await RabbitTopology.DeclareAsync(channel, ct);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: options.Prefetch, global: false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => OnReceivedAsync(channel, delivery, ct);
        await channel.BasicConsumeAsync(RabbitTopology.TaskQueue, autoAck: false, consumer, ct);
        return new Subscription(conn, channel, consumer);
    }

    private async Task CloseChannelAsync()
    {
        if (_channel is null) return;
        try { await _channel.DisposeAsync(); }
        catch (Exception ex) { logger.LogDebug(ex, "Closing the old consumer channel failed"); }
        _channel = null;
    }

    private async Task OnReceivedAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var attempt = ReadAttempt(delivery.BasicProperties);

        CrawlPageTask task;
        try
        {
            task = Deserialize(delivery.Body);
        }
        catch (PoisonMessageException ex)
        {
            await DeadLetterPoisonAsync(channel, delivery, ex);
            return;
        }

        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["JobId"] = task.JobId,
            ["PageId"] = task.PageId,
            ["CorrelationId"] = task.CorrelationId,
            ["Attempt"] = attempt
        });

        try
        {
            await using var services = scopes.CreateAsyncScope();
            await services.ServiceProvider.GetRequiredService<PageTaskHandler>().HandleAsync(task, ct);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
        }
        catch (PoisonMessageException ex)
        {
            await DeadLetterPoisonAsync(channel, delivery, ex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await RetryOrDeadLetterAsync(channel, delivery, task, attempt, ex);
        }
    }

    private async Task DeadLetterPoisonAsync(IChannel channel, BasicDeliverEventArgs delivery, PoisonMessageException error)
    {
        logger.LogError(error, "Poison message {MessageId} dead-lettered: {Reason}", delivery.BasicProperties.MessageId, error.Message);
        await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, CancellationToken.None);
    }

    private async Task RetryOrDeadLetterAsync(IChannel channel, BasicDeliverEventArgs delivery, CrawlPageTask task, int attempt, Exception error)
    {
        var props = delivery.BasicProperties;
        if (attempt >= connection.Options.MaxAttempts)
        {
            logger.LogError(error, "Message {MessageId} failed {Attempt} times; dead-lettered", props.MessageId, attempt);
            await GiveUpOnPageAsync(task, error);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, CancellationToken.None);
            return;
        }

        try
        {
            logger.LogWarning(error, "Message {MessageId} failed on attempt {Attempt}; scheduling retry", props.MessageId, attempt);
            await publisher.PublishRetryAsync(delivery.Body.ToArray(), props.MessageId, props.CorrelationId, attempt + 1, CancellationToken.None);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, CancellationToken.None);
        }
        catch (Exception publishError)
        {
            // Broker trouble: hand the message back untouched rather than lose it.
            logger.LogError(publishError, "Could not schedule retry for {MessageId}; requeueing", props.MessageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true, CancellationToken.None);
        }
    }

    /// <summary>
    /// The message still goes to the DLQ for inspection, but the page is recorded as Failed so the job is not left
    /// waiting for it. If even that write fails (typically: the database is the reason the task kept failing),
    /// the stalled-job reaper fails the job later.
    /// </summary>
    private async Task GiveUpOnPageAsync(CrawlPageTask task, Exception error)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var services = scopes.CreateAsyncScope();
            await services.ServiceProvider.GetRequiredService<PageTaskHandler>().GiveUpAsync(task, error.Message, timeout.Token);
        }
        catch (Exception recordError)
        {
            logger.LogError(recordError, "Could not record the abandoned page; the reaper will fail the job if it stalls");
        }
    }

    private static CrawlPageTask Deserialize(ReadOnlyMemory<byte> body)
    {
        CrawlPageTask? task;
        try
        {
            task = JsonSerializer.Deserialize<CrawlPageTask>(body.Span, MessageJson.Options);
        }
        catch (JsonException ex)
        {
            throw new PoisonMessageException($"Malformed JSON: {ex.Message}");
        }

        if (task is null) throw new PoisonMessageException("Empty message body.");
        if (task.SchemaVersion != CrawlPageTask.CurrentSchemaVersion)
            throw new PoisonMessageException($"Unsupported schemaVersion {task.SchemaVersion}.");
        if (task.JobId == Guid.Empty || task.PageId == Guid.Empty || task.Depth < 0 ||
            !Uri.TryCreate(task.Url, UriKind.Absolute, out _))
            throw new PoisonMessageException("Message is missing jobId, pageId, url or has a negative depth.");
        return task;
    }

    private static int ReadAttempt(IReadOnlyBasicProperties properties)
    {
        if (properties.Headers is not null &&
            properties.Headers.TryGetValue(RabbitTopology.AttemptHeader, out var value) && value is not null)
        {
            try { return Math.Max(1, Convert.ToInt32(value)); }
            catch (Exception) { /* fall through */ }
        }
        return 1;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await CloseChannelAsync();
    }
}
