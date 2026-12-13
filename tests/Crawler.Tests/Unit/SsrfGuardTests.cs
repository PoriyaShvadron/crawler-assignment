using System.Net;
using Crawler.Api.Jobs;
using Crawler.Domain.Urls;
using Crawler.Worker.Crawling;

namespace Crawler.Tests.Unit;

public class SsrfGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.10.20.30")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.10")]
    [InlineData("169.254.169.254")] // cloud metadata endpoint
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")] // IPv4-mapped loopback
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("fec0::1")]                 // site-local
    [InlineData("::169.254.169.254")]       // IPv4-compatible
    [InlineData("64:ff9b::a9fe:a9fe")]      // NAT64 -> 169.254.169.254
    [InlineData("64:ff9b::808:808")]        // NAT64 is refused whatever it embeds
    [InlineData("64:ff9b:1::a00:1")]        // local-use NAT64 -> 10.0.0.1
    [InlineData("2002:a9fe:a9fe::1")]       // 6to4 -> 169.254.169.254
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")] // Teredo
    public void Non_public_addresses_are_blocked(string address) =>
        Assert.False(AddressPolicy.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("93.184.215.14")]
    [InlineData("8.8.8.8")]
    [InlineData("172.15.255.255")] // just below 172.16/12
    [InlineData("172.32.0.1")]     // just above 172.16/12
    [InlineData("100.128.0.1")]    // just above 100.64/10
    [InlineData("2606:2800:21f:cb07:6820:80da:af6b:8b2c")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("2001:4860:4860::8888")] // 2001:4860::/32 is not Teredo (2001::/32)
    [InlineData("2003::1")]              // just above 6to4 (2002::/16)
    public void Public_addresses_are_allowed(string address) =>
        Assert.True(AddressPolicy.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://localhost:8080/")]
    [InlineData("http://LOCALHOST/")]
    [InlineData("http://app.localhost/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://192.168.0.1/admin")]
    [InlineData("http://[::1]/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public void Api_rejects_obviously_private_urls(string url)
    {
        Assert.False(JobService.TryValidate(new CreateJobRequest(url, null), allowPrivateNetworks: false, out _, out _, out var errors));
        Assert.Contains("public host", errors["url"][0]);
    }

    [Fact]
    public void Api_accepts_private_urls_when_allowed()
    {
        Assert.True(JobService.TryValidate(new CreateJobRequest("http://localhost:8080/", null), allowPrivateNetworks: true,
            out var url, out _, out _));
        Assert.Equal("http://localhost:8080/", url);
    }

    [Fact]
    public void Api_accepts_public_host_names_without_resolving_them() =>
        Assert.True(JobService.TryValidate(new CreateJobRequest("https://example.com/", null), allowPrivateNetworks: false,
            out _, out _, out _));

    [Theory]
    [InlineData("http://127.0.0.1:1/")]
    [InlineData("http://localhost:1/")] // name that resolves to loopback
    public async Task Connect_guard_refuses_before_opening_a_socket(string url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = GuardedConnector.Create(allowPrivateNetworks: false) });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(url));
        Assert.NotNull(GuardedConnector.FindBlocked(ex));
    }

    [Fact]
    public async Task Connect_guard_lets_private_addresses_through_when_allowed()
    {
        using var http = new HttpClient(new SocketsHttpHandler { ConnectCallback = GuardedConnector.Create(allowPrivateNetworks: true) });

        // Port 1 on loopback is closed: the request fails, but on the connect itself, not on the guard.
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://127.0.0.1:1/"));
        Assert.Null(GuardedConnector.FindBlocked(ex));
    }
}
