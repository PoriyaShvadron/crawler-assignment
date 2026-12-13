using System.Net;
using System.Net.Sockets;
using Crawler.Domain.Urls;

namespace Crawler.Worker.Crawling;

/// <summary>The target host resolves only to addresses the crawler must not reach. Never retried.</summary>
public sealed class BlockedAddressException(string host)
    : Exception($"{host} resolves to a private, loopback or otherwise non-public address");

/// <summary>
/// SSRF guard as a <see cref="SocketsHttpHandler.ConnectCallback"/>: resolves the host itself, checks every address
/// against <see cref="AddressPolicy"/> and connects to the checked address. Because it runs for every connection,
/// redirects are covered, and because the socket connects to the address that was checked, a DNS answer that
/// changes between check and connect (DNS rebinding) cannot slip through.
/// </summary>
public static class GuardedConnector
{
    public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> Create(bool allowPrivateNetworks) =>
        (context, ct) => ConnectAsync(context.DnsEndPoint, allowPrivateNetworks, ct);

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool allowPrivateNetworks, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, ct);

        // A host with any non-public address is refused as a whole rather than filtered: mixing a public and a
        // private answer is a known rebinding trick.
        if (!allowPrivateNetworks && (addresses.Length == 0 || !addresses.All(AddressPolicy.IsPublic)))
            throw new BlockedAddressException(endpoint.Host);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>HttpClient wraps connect failures in HttpRequestException; this finds the guard's refusal inside.</summary>
    public static BlockedAddressException? FindBlocked(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is BlockedAddressException blocked) return blocked;
        }
        return null;
    }
}
