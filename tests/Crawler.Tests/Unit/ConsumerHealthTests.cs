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

    [Fact]
    public void Subscription_is_rebuilt_after_two_broken_checks_in_a_row()
    {
        var watch = new ConsumerWatch();

        Assert.Equal((true, false), watch.Observe(ConsumerHealth.Consuming));
        Assert.Equal((false, false), watch.Observe(ConsumerHealth.Broken)); // not consuming at once, restart not yet
        Assert.Equal((false, true), watch.Observe(ConsumerHealth.Broken));
    }

    [Fact]
    public void A_lost_connection_is_left_to_the_client_library()
    {
        var watch = new ConsumerWatch();

        for (var i = 0; i < 10; i++) Assert.Equal((false, false), watch.Observe(ConsumerHealth.Recovering));
        Assert.Equal((true, false), watch.Observe(ConsumerHealth.Consuming));
    }

    [Fact]
    public void Broken_checks_must_be_consecutive()
    {
        var watch = new ConsumerWatch();

        watch.Observe(ConsumerHealth.Broken);
        watch.Observe(ConsumerHealth.Recovering); // the connection dropped meanwhile: start counting again
        Assert.Equal((false, false), watch.Observe(ConsumerHealth.Broken));
        Assert.Equal((false, true), watch.Observe(ConsumerHealth.Broken));
    }
}
