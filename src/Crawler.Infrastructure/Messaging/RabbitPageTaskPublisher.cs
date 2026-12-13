using System.Text.Json;
using RabbitMQ.Client;

namespace Crawler.Infrastructure.Messaging;

public static class MessageJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// Publishes persistent messages on a dedicated channel with publisher confirms:
/// <c>BasicPublishAsync</c> completes only after the broker confirmed, and throws otherwise.
/// </summary>
public sealed class RabbitPageTaskPublisher(RabbitConnection connection) : IPageTaskPublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1); // a channel is not safe for concurrent publishes
    private IChannel? _channel;

    public async Task PublishAsync(IReadOnlyCollection<CrawlPageTask> tasks, CancellationToken ct)
    {
        if (tasks.Count == 0) return;

        await _gate.WaitAsync(ct);
        try
        {
            var channel = await GetChannelAsync(ct);
            foreach (var task in tasks)
            {
                await PublishAsync(channel, RabbitTopology.TaskRoutingKey, task.PageId.ToString(),
                    task.CorrelationId.ToString(), attempt: 1, JsonSerializer.SerializeToUtf8Bytes(task, MessageJson.Options), ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Re-publishes a raw body to the delay queue with an incremented attempt counter. The message expires there
    /// after <see cref="RabbitOptions.RetryDelayMs"/> and is then dead-lettered back to the task queue.
    /// </summary>
    public async Task PublishRetryAsync(ReadOnlyMemory<byte> body, string? messageId, string? correlationId, int attempt, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var channel = await GetChannelAsync(ct);
            await PublishAsync(channel, RabbitTopology.RetryRoutingKey, messageId, correlationId, attempt, body, ct,
                expiration: TimeSpan.FromMilliseconds(connection.Options.RetryDelayMs));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ValueTask PublishAsync(IChannel channel, string routingKey, string? messageId, string? correlationId,
        int attempt, ReadOnlyMemory<byte> body, CancellationToken ct, TimeSpan? expiration = null)
    {
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = messageId,
            CorrelationId = correlationId,
            Headers = new Dictionary<string, object?> { [RabbitTopology.AttemptHeader] = attempt },
            Expiration = FormatExpiration(expiration)
        };
        return channel.BasicPublishAsync(RabbitTopology.Exchange, routingKey, mandatory: true, properties, body, ct);
    }

    /// <summary>AMQP carries a per-message TTL as a string of whole milliseconds; none means the message never expires.</summary>
    public static string? FormatExpiration(TimeSpan? expiration) =>
        expiration is { } value
            ? Math.Max(0L, (long)value.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true }) return _channel;

        var conn = await connection.GetAsync(ct);
        var options = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);
        _channel = await conn.CreateChannelAsync(options, ct);
        await RabbitTopology.DeclareAsync(_channel, ct);
        return _channel;
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
        _gate.Dispose();
    }
}
