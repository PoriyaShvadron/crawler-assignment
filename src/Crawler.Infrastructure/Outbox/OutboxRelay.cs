using System.Text.Json;
using Crawler.Infrastructure.Messaging;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Crawler.Infrastructure.Outbox;

/// <summary>
/// Moves rows from <c>outbox_messages</c> to RabbitMQ.
///
/// One batch = one transaction: lock the oldest rows (<c>FOR UPDATE SKIP LOCKED</c>, so several relays never pick the
/// same row), publish them with publisher confirms, delete them, commit. If publishing fails the transaction rolls
/// back and the rows are tried again on the next run. A crash after the broker confirmed but before the commit
/// publishes the batch twice, which the idempotent consumer absorbs: delivery stays at-least-once, never at-most-once.
/// </summary>
public sealed class OutboxRelay(NpgsqlDataSource dataSource, IPageTaskPublisher publisher, ILogger<OutboxRelay> logger)
{
    public const int DefaultBatchSize = 100;

    /// <returns>The number of messages published; 0 when the outbox is empty.</returns>
    public async Task<int> PublishBatchAsync(CancellationToken ct, int batchSize = DefaultBatchSize)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        var batch = await LockBatchAsync(connection, tx, batchSize, ct);
        if (batch.Count == 0) return 0;

        await publisher.PublishAsync(batch.Select(m => m.Task).ToArray(), ct);
        await DeleteAsync(connection, tx, batch.Select(m => m.Id).ToArray(), ct);
        await tx.CommitAsync(ct);

        logger.LogDebug("Published {Count} outbox messages", batch.Count);
        return batch.Count;
    }

    private sealed record PendingMessage(long Id, CrawlPageTask Task);

    private static async Task<List<PendingMessage>> LockBatchAsync(
        NpgsqlConnection connection, NpgsqlTransaction tx, int batchSize, CancellationToken ct)
    {
        const string sql = """
            SELECT id, payload FROM outbox_messages
            ORDER BY id
            LIMIT @batch
            FOR UPDATE SKIP LOCKED
            """;

        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue("batch", batchSize);

        var batch = new List<PendingMessage>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var task = JsonSerializer.Deserialize<CrawlPageTask>(reader.GetString(1), MessageJson.Options)
                ?? throw new InvalidOperationException($"Outbox message {reader.GetInt64(0)} has an empty payload.");
            batch.Add(new PendingMessage(reader.GetInt64(0), task));
        }
        return batch;
    }

    private static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long[] ids, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("DELETE FROM outbox_messages WHERE id = ANY(@ids)", connection, tx);
        command.Parameters.AddWithValue("ids", ids);
        await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// Lets code that just committed outbox rows wake the relay in the same process instead of waiting for its next poll.
/// Signals coalesce: many notifications before the relay runs cause one run.
/// </summary>
public sealed class OutboxSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try { _signal.Release(); }
        catch (SemaphoreFullException) { /* already signaled */ }
    }

    /// <returns>True when notified, false when the timeout elapsed.</returns>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
