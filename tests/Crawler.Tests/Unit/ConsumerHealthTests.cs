using Crawler.Worker.Messaging;

namespace Crawler.Tests.Unit;

public class ConsumerHealthTests
{
    [Theory]
    [InlineData(true, true, true, ConsumerHealth.Consuming)]
    [InlineData(true, false, true, ConsumerHealth.Broken)]    // broker closed the channel
    [InlineData(true, true, false, ConsumerHealth.Broken)]    // broker canceled the subscription (queue deleted)
    [InlineData(true, false, false, ConsumerHealth.Broken)]
    [InlineData(false, false, false, ConsumerHealth.Recovering)] // connection lost: the client library restores it
    [InlineData(false, true, true, ConsumerHealth.Recovering)]
    public void Assess(bool connectionOpen, bool channelOpen, bool consumerRunning, ConsumerHealth expected) =>
        Assert.Equal(expected, PageTaskConsumer.Assess(connectionOpen, channelOpen, consumerRunning));
}
