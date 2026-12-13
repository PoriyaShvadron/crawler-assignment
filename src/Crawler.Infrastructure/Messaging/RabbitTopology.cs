using RabbitMQ.Client;

namespace Crawler.Infrastructure.Messaging;

public sealed class RabbitOptions
{
    public const string SectionName = "RabbitMq";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";

    /// <summary>
    /// Delay before a transiently failed message is redelivered. Carried by each retry message as its expiration,
    /// not by the queue, so changing it needs no change on the broker. The broker expires messages only at the head
    /// of the queue, so a lowered value takes full effect once retries sent with the longer delay have drained;
    /// all workers should use the same value.
    /// </summary>
    public int RetryDelayMs { get; set; } = 10_000;

    /// <summary>Total delivery attempts before a message is dead-lettered.</summary>
    public int MaxAttempts { get; set; } = 5;

    public ushort Prefetch { get; set; } = 8;

    /// <summary>How often the consumer checks that its channel and subscription are still alive.</summary>
    public int ConsumerCheckIntervalMs { get; set; } = 5_000;
}

/// <summary>
/// crawl (direct) --page-task--> crawl.page-tasks --(reject)--> crawl.dlx --> crawl.page-tasks.dlq
///                 --page-task.delay--> crawl.page-tasks.delay --(message expires)--> crawl / page-task
/// Declared idempotently by the worker's publisher and consumer, whichever runs first. The declaration does not
/// depend on configuration, so it can never conflict with what already exists on the broker.
/// </summary>
public static class RabbitTopology
{
    public const string Exchange = "crawl";
    public const string DeadLetterExchange = "crawl.dlx";
    public const string TaskQueue = "crawl.page-tasks";

    /// <summary>
    /// Holds a failed message until its own expiration passes, then dead-letters it back to the task queue.
    /// The queue has no TTL of its own: queue arguments cannot be changed once the queue exists, so a delay kept
    /// there would make every declaration fail after a configuration change. (The queue and its routing key were
    /// renamed from <c>.retry</c> for the same reason: a broker that still has the old queue keeps it, unused.)
    /// </summary>
    public const string RetryQueue = "crawl.page-tasks.delay";

    public const string DeadLetterQueue = "crawl.page-tasks.dlq";
    public const string TaskRoutingKey = "page-task";
    public const string RetryRoutingKey = "page-task.delay";
    public const string AttemptHeader = "x-attempt";
    public const string FailureReasonHeader = "x-failure-reason";

    public static async Task DeclareAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Fanout, durable: true, cancellationToken: ct);

        await channel.QueueDeclareAsync(TaskQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-dead-letter-exchange"] = DeadLetterExchange },
            cancellationToken: ct);
        await channel.QueueBindAsync(TaskQueue, Exchange, TaskRoutingKey, cancellationToken: ct);

        await channel.QueueDeclareAsync(RetryQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = Exchange,
                ["x-dead-letter-routing-key"] = TaskRoutingKey
            },
            cancellationToken: ct);
        await channel.QueueBindAsync(RetryQueue, Exchange, RetryRoutingKey, cancellationToken: ct);

        await channel.QueueDeclareAsync(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: ct);
        await channel.QueueBindAsync(DeadLetterQueue, DeadLetterExchange, routingKey: "", cancellationToken: ct);
    }
}
