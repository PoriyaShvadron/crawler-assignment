using RabbitMQ.Client;

namespace Crawler.Infrastructure.Messaging;

public sealed class RabbitOptions
{
    public const string SectionName = "RabbitMq";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";

    /// <summary>Delay before a transiently failed message is redelivered.</summary>
    public int RetryDelayMs { get; set; } = 10_000;

    /// <summary>Total delivery attempts before a message is dead-lettered.</summary>
    public int MaxAttempts { get; set; } = 5;

    public ushort Prefetch { get; set; } = 8;
}

/// <summary>
/// crawl (direct) --page-task--> crawl.page-tasks --(reject)--> crawl.dlx --> crawl.page-tasks.dlq
///                 --page-task.retry--> crawl.page-tasks.retry --(TTL expires)--> crawl / page-task
/// Declared idempotently by both the API (publisher) and the worker (consumer), so start order does not matter.
/// </summary>
public static class RabbitTopology
{
    public const string Exchange = "crawl";
    public const string DeadLetterExchange = "crawl.dlx";
    public const string TaskQueue = "crawl.page-tasks";
    public const string RetryQueue = "crawl.page-tasks.retry";
    public const string DeadLetterQueue = "crawl.page-tasks.dlq";
    public const string TaskRoutingKey = "page-task";
    public const string RetryRoutingKey = "page-task.retry";
    public const string AttemptHeader = "x-attempt";
    public const string FailureReasonHeader = "x-failure-reason";

    public static async Task DeclareAsync(IChannel channel, RabbitOptions options, CancellationToken ct)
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
                ["x-message-ttl"] = options.RetryDelayMs,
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
