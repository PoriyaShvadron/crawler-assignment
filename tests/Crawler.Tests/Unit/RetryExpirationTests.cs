using Crawler.Infrastructure.Messaging;

namespace Crawler.Tests.Unit;

public class RetryExpirationTests
{
    [Theory]
    [InlineData(10_000, "10000")]
    [InlineData(30_000, "30000")]
    [InlineData(0, "0")]
    [InlineData(-5, "0")]
    public void Delay_is_sent_as_whole_milliseconds(int delayMs, string expected) =>
        Assert.Equal(expected, RabbitPageTaskPublisher.FormatExpiration(TimeSpan.FromMilliseconds(delayMs)));

    [Fact]
    public void Ordinary_tasks_do_not_expire() =>
        Assert.Null(RabbitPageTaskPublisher.FormatExpiration(null));
}
