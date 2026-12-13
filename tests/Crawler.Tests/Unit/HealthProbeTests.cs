using Crawler.Infrastructure;

namespace Crawler.Tests.Unit;

public class HealthProbeTests
{
    [Theory]
    [InlineData]
    [InlineData("--urls", "http://+:8080")]
    [InlineData("--probe")]
    public async Task Normal_startup_arguments_do_not_trigger_the_probe(params string[] args) =>
        Assert.Null(await HealthProbe.TryRunAsync(args));

    [Fact]
    public async Task Unreachable_endpoint_reports_unhealthy() =>
        Assert.Equal(1, await HealthProbe.TryRunAsync(["--probe", "http://127.0.0.1:1/health/ready"]));
}
