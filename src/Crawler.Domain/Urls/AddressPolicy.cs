using System.Net;

namespace Crawler.Domain.Urls;

/// <summary>
/// Which IP addresses the crawler may connect to. Everything that is not routable on the public internet is refused,
/// so a submitted URL cannot make the worker reach its own host, the container network or a cloud metadata endpoint.
/// </summary>
public static class AddressPolicy
{
    private static readonly (IPAddress Network, int PrefixLength)[] BlockedRanges =
    [
        (IPAddress.Parse("0.0.0.0"), 8),         // "this network"
        (IPAddress.Parse("10.0.0.0"), 8),        // private
        (IPAddress.Parse("100.64.0.0"), 10),     // carrier-grade NAT
        (IPAddress.Parse("127.0.0.0"), 8),       // loopback
        (IPAddress.Parse("169.254.0.0"), 16),    // link-local, incl. 169.254.169.254 cloud metadata
        (IPAddress.Parse("172.16.0.0"), 12),     // private (Docker networks live here)
        (IPAddress.Parse("192.0.0.0"), 24),      // IETF protocol assignments
        (IPAddress.Parse("192.168.0.0"), 16),    // private
        (IPAddress.Parse("198.18.0.0"), 15),     // benchmarking
        (IPAddress.Parse("224.0.0.0"), 4),       // multicast
        (IPAddress.Parse("240.0.0.0"), 4),       // reserved, incl. broadcast
        (IPAddress.Parse("fc00::"), 7),          // unique local
        (IPAddress.Parse("fe80::"), 10),         // link-local
        (IPAddress.Parse("fec0::"), 10),         // site-local (deprecated, still private)
        (IPAddress.Parse("ff00::"), 8),          // multicast

        // IPv6 forms that carry an IPv4 address inside. A translating gateway forwards them to that IPv4 address,
        // which can be a private one, so they are refused outright rather than unpacked and re-checked.
        (IPAddress.Parse("::"), 96),             // IPv4-compatible ::a.b.c.d, incl. unspecified (::) and loopback (::1)
        (IPAddress.Parse("64:ff9b::"), 96),      // NAT64
        (IPAddress.Parse("64:ff9b:1::"), 48),    // NAT64, local use
        (IPAddress.Parse("2002::"), 16),         // 6to4
        (IPAddress.Parse("2001::"), 32)          // Teredo
    ];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return !BlockedRanges.Any(range => IsInRange(address, range.Network, range.PrefixLength));
    }

    /// <summary>
    /// Cheap check without DNS, for request validation: rejects <c>localhost</c> and literal non-public IPs.
    /// A host name that <em>resolves</em> to a private address is caught by the worker when it connects.
    /// </summary>
    public static bool IsObviouslyPrivateHost(string host)
    {
        host = host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(host, out var ip) && !IsPublic(ip);
    }

    private static bool IsInRange(IPAddress address, IPAddress network, int prefixLength)
    {
        if (address.AddressFamily != network.AddressFamily) return false;

        var addressBytes = address.GetAddressBytes();
        var networkBytes = network.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (addressBytes[i] != networkBytes[i]) return false;
        }

        var remainingBits = prefixLength % 8;
        if (remainingBits == 0) return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (addressBytes[fullBytes] & mask) == (networkBytes[fullBytes] & mask);
    }
}
