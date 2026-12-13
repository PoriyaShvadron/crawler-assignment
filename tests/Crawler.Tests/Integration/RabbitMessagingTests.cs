using System.Text;
using System.Text.Json;
using Crawler.Infrastructure.Messaging;
using Crawler.Infrastructure.Outbox;
using Crawler.Infrastructure.Persistence;
using Crawler.Worker.Crawling;
using Crawler.Worker.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace Crawler.Tests.Integration;

/// <summary>A real RabbitMQ (Testcontainers), same image as docker-compose.</summary>
public sealed class RabbitFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder().WithImage("rabbitmq:3.13-management-alpine").Build();

    public Task InitializeAsync() => _container.StartAsync();
    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public RabbitOptions Options(int retryDelayMs = 500, int maxAttempts = 3)
    {
        var uri = new Uri(_container.GetConnectionString());
        var credentials = uri.UserInfo.Split(':');
        return new RabbitOptions
        {
            Host = uri.Host,
            Port = uri.Port,
            User = Uri.UnescapeDataString(credentials[0]),
            Password = Uri.UnescapeDataString(credentials[1]),
            RetryDelayMs = retryDelayMs,
            MaxAttempts = maxAttempts,
            ConsumerCheckIntervalMs = 200
        };
    }
}

[CollectionDefinition(Name)]
public sealed class RabbitCollection : ICollectionFixture<RabbitFixture>
{
    public const string Name = "rabbitmq";
}

/// <summary>
/// The parts that only a real broker can prove: the delay queue (per-message expiration, dead-lettering back to the
/// task queue), the consumer's ack / retry / DLQ routing, and its recovery when the broker takes the queue away.
/// </summary>
[Collection(RabbitCollection.Name)]
public class RabbitMessagingTests(RabbitFixture rabbit) : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly List<IAsyncDisposable> _disposables = [];
    private IChannel _probe = null!;

    public async Task InitializeAsync()
    {
        var connection = Track(new RabbitConnection(Microsoft.Extensions.Options.Options.Create(rabbit.Options())));
        _probe = await (await connection.GetAsync(default)).CreateChannelAsync();
        await RabbitTopology.DeclareAsync(_probe, default);
        foreach (var queue in new[] { RabbitTopology.TaskQueue, RabbitTopology.RetryQueue, RabbitTopology.DeadLetterQueue })
            await _probe.QueuePurgeAsync(queue);
    }

    public async Task DisposeAsync()
    {
        _disposables.Reverse();
        foreach (var disposable in _disposables) await disposable.DisposeAsync();
    }

    [Fact]
    public async Task Ordinary_task_reaches_the_task_queue_at_once_and_never_expires()
    {
        var publisher = CreatePublisher(rabbit.Options());
        var task = CrawlPageTask.Create(Guid.NewGuid(), Guid.NewGuid(), "http://fixture.test/", 0, Guid.NewGuid());

        await publisher.PublishAsync([task], default);

        var message = await _probe.BasicGetAsync(RabbitTopology.TaskQueue, autoAck: true);
        Assert.NotNull(message);
        Assert.Null(message.BasicProperties.Expiration);
        Assert.Equal(task.PageId.ToString(), message.BasicProperties.MessageId);
        Assert.Equal(1, Convert.ToInt32(message.BasicProperties.Headers![RabbitTopology.AttemptHeader]));
        Assert.Equal(task, JsonSerializer.Deserialize<CrawlPageTask>(message.Body.Span, MessageJson.Options));
    }

    [Fact]
    public async Task Retry_waits_in_the_delay_queue_for_its_own_expiration_then_returns_to_the_task_queue()
    {
        var publisher = CreatePublisher(rabbit.Options(retryDelayMs: 1500));
        var body = Encoding.UTF8.GetBytes("""{"any":"body"}""");

        await publisher.PublishRetryAsync(body, "message-1", "correlation-1", attempt: 2, default);

        var waiting = await _probe.BasicGetAsync(RabbitTopology.RetryQueue, autoAck: false);
        Assert.NotNull(waiting);
        Assert.Equal("1500", waiting.BasicProperties.Expiration); // the delay travels with the message
        await _probe.BasicNackAsync(waiting.DeliveryTag, multiple: false, requeue: true);
        Assert.Null(await _probe.BasicGetAsync(RabbitTopology.TaskQueue, autoAck: true)); // not redelivered early

        var redelivered = await WaitForMessageAsync(RabbitTopology.TaskQueue);
        Assert.Equal(body, redelivered.Body.ToArray());
        Assert.Equal("message-1", redelivered.BasicProperties.MessageId);
        Assert.Equal("correlation-1", redelivered.BasicProperties.CorrelationId);
        Assert.Equal(2, Convert.ToInt32(redelivered.BasicProperties.Headers![RabbitTopology.AttemptHeader]));
        Assert.Equal(0u, await _probe.MessageCountAsync(RabbitTopology.RetryQueue));
    }

    [Fact]
    public async Task Changing_the_retry_delay_does_not_conflict_with_the_existing_queues()
    {
        await CreatePublisher(rabbit.Options(retryDelayMs: 10_000)).PublishRetryAsync(new byte[] { 1 }, "a", "a", 2, default);

        // A queue-level TTL made this second declaration fail with PRECONDITION_FAILED.
        var changed = CreatePublisher(rabbit.Options(retryDelayMs: 300));
        await changed.PublishRetryAsync(new byte[] { 2 }, "b", "b", 2, default);

        Assert.Equal(2u, await _probe.MessageCountAsync(RabbitTopology.RetryQueue));
    }

    [Fact]
    public async Task Poison_message_is_dead_lettered_without_retries()
    {
        await StartConsumerAsync(rabbit.Options());

        await _probe.BasicPublishAsync(RabbitTopology.Exchange, RabbitTopology.TaskRoutingKey, mandatory: true,
            new BasicProperties { MessageId = "poison" }, Encoding.UTF8.GetBytes("this is not json"));

        var dead = await WaitForMessageAsync(RabbitTopology.DeadLetterQueue);
        Assert.Equal("poison", dead.BasicProperties.MessageId);
        Assert.Equal(0u, await _probe.MessageCountAsync(RabbitTopology.RetryQueue));
    }

    [Fact]
    public async Task Transient_failure_is_retried_through_the_delay_queue_and_dead_lettered_after_the_last_attempt()
    {
        var options = rabbit.Options(retryDelayMs: 300, maxAttempts: 3);
        await StartConsumerAsync(options); // its database is unreachable, so every attempt fails
        var task = CrawlPageTask.Create(Guid.NewGuid(), Guid.NewGuid(), "http://fixture.test/", 0, Guid.NewGuid());

        await CreatePublisher(options).PublishAsync([task], default);

        var dead = await WaitForMessageAsync(RabbitTopology.DeadLetterQueue);
        Assert.Equal(task.PageId.ToString(), dead.BasicProperties.MessageId);
        Assert.Equal(3, Convert.ToInt32(dead.BasicProperties.Headers![RabbitTopology.AttemptHeader])); // attempts 1, 2, 3
        Assert.Equal(task, JsonSerializer.Deserialize<CrawlPageTask>(dead.Body.Span, MessageJson.Options));
        Assert.Equal(0u, await _probe.MessageCountAsync(RabbitTopology.TaskQueue));
        Assert.Equal(0u, await _probe.MessageCountAsync(RabbitTopology.RetryQueue));
    }

    [Fact]
    public async Task Consumer_notices_a_deleted_queue_reports_it_and_resumes_consuming()
    {
        var state = await StartConsumerAsync(rabbit.Options());

        await _probe.QueueDeleteAsync(RabbitTopology.TaskQueue); // the broker cancels the subscription

        await WaitUntilAsync(() => !state.IsConsuming, "the consumer to report that it stopped consuming");
        await WaitUntilAsync(() => state.IsConsuming, "the consumer to redeclare the queue and resume");

        // It really consumes again: a poison message is picked up and dead-lettered.
        await _probe.BasicPublishAsync(RabbitTopology.Exchange, RabbitTopology.TaskRoutingKey, mandatory: true,
            new BasicProperties { MessageId = "after-recovery" }, Encoding.UTF8.GetBytes("not json"));
        Assert.Equal("after-recovery", (await WaitForMessageAsync(RabbitTopology.DeadLetterQueue)).BasicProperties.MessageId);
    }

    private RabbitPageTaskPublisher CreatePublisher(RabbitOptions options) =>
        Track(new RabbitPageTaskPublisher(Track(new RabbitConnection(Microsoft.Extensions.Options.Options.Create(options)))));

    /// <summary>The real consumer and handler; the handler's database does not exist, which makes every task fail.</summary>
    private async Task<ConsumerState> StartConsumerAsync(RabbitOptions options)
    {
        var connection = Track(new RabbitConnection(Microsoft.Extensions.Options.Options.Create(options)));
        var publisher = Track(new RabbitPageTaskPublisher(connection));
        var unreachableDatabase = Track(NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Timeout=2;Username=x;Password=x"));

        var services = Track(new ServiceCollection()
            .AddTransient(_ => new PageTaskHandler(
                new CrawlStore(unreachableDatabase),
                new HttpPageFetcher(new HttpClient(new FixtureSiteHandler()), Microsoft.Extensions.Options.Options.Create(new CrawlOptions())),
                new OutboxSignal(),
                NullLogger<PageTaskHandler>.Instance))
            .BuildServiceProvider());

        var state = new ConsumerState();
        var consumer = new PageTaskConsumer(connection, publisher, services.GetRequiredService<IServiceScopeFactory>(),
            state, NullLogger<PageTaskConsumer>.Instance);
        await consumer.StartAsync(default);
        _disposables.Add(new Stopper(consumer));

        await WaitUntilAsync(() => state.IsConsuming, "the consumer to start");
        return state;
    }

    private async Task<BasicGetResult> WaitForMessageAsync(string queue)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (DateTime.UtcNow < deadline)
        {
            if (await _probe.BasicGetAsync(queue, autoAck: true) is { } message) return message;
            await Task.Delay(100);
        }
        throw new TimeoutException($"No message arrived in {queue} within {Patience}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}.");
            await Task.Delay(50);
        }
    }

    private T Track<T>(T disposable) where T : IAsyncDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private sealed class Stopper(PageTaskConsumer consumer) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await consumer.StopAsync(default);
            consumer.Dispose();
        }
    }
}
