using Crawler.Worker.Jobs;

namespace Crawler.Tests.Unit;

public class ReapGateTests
{
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(10);
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reaps_only_after_a_full_stall_timeout_of_uninterrupted_consuming()
    {
        var gate = new ReapGate(StallTimeout);

        Assert.False(gate.ShouldReap(canConsume: true, Start)); // just started: old idle time proves nothing
        Assert.False(gate.ShouldReap(canConsume: true, Start.AddMinutes(9)));
        Assert.True(gate.ShouldReap(canConsume: true, Start.AddMinutes(10)));
        Assert.True(gate.ShouldReap(canConsume: true, Start.AddMinutes(11)));
    }

    [Fact]
    public void Broker_outage_stops_reaping_and_restarts_the_clock()
    {
        var gate = new ReapGate(StallTimeout);
        gate.ShouldReap(canConsume: true, Start);
        Assert.True(gate.ShouldReap(canConsume: true, Start.AddMinutes(10)));

        Assert.False(gate.ShouldReap(canConsume: false, Start.AddMinutes(11))); // broker down
        Assert.False(gate.ShouldReap(canConsume: false, Start.AddMinutes(40)));

        Assert.False(gate.ShouldReap(canConsume: true, Start.AddMinutes(41))); // back: jobs get a full timeout again
        Assert.False(gate.ShouldReap(canConsume: true, Start.AddMinutes(50)));
        Assert.True(gate.ShouldReap(canConsume: true, Start.AddMinutes(51)));
    }
}
