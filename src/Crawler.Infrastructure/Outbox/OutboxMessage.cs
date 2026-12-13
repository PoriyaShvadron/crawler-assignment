using System.Text.Json;
using Crawler.Infrastructure.Messaging;

namespace Crawler.Infrastructure.Outbox;

/// <summary>
/// A task waiting to be published. Written in the same transaction as the state change that produced it
/// (job creation, or a page result with new child pages), deleted by <see cref="OutboxRelay"/> once the broker confirmed it.
/// </summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid JobId { get; set; }

    /// <summary>The page id: becomes the AMQP message_id.</summary>
    public Guid MessageId { get; set; }

    /// <summary>The serialized <see cref="CrawlPageTask"/> (jsonb).</summary>
    public string Payload { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public static OutboxMessage For(CrawlPageTask task) => new()
    {
        JobId = task.JobId,
        MessageId = task.PageId,
        Payload = Serialize(task),
        CreatedAt = DateTimeOffset.UtcNow
    };

    public static string Serialize(CrawlPageTask task) => JsonSerializer.Serialize(task, MessageJson.Options);
}
