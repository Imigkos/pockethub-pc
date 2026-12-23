using System.Net;
using System.Net.Sockets;

namespace PocketHub.Pc;

/// <summary>
/// Which callers may reach the API: loopback, private LAN, link-local and Tailscale addresses only.
/// Mirrors the handheld's PrivateEndpoints rules, so nothing on the public internet can talk to the PC app
/// even if a port is forwarded by mistake.
/// </summary>
public static class NetworkPolicy
{
    private static readonly (IPAddress Network, int Prefix)[] AllowedV4 =
    [
        (IPAddress.Parse("127.0.0.0"), 8),     // loopback
        (IPAddress.Parse("10.0.0.0"), 8),      // private
        (IPAddress.Parse("172.16.0.0"), 12),   // private
        (IPAddress.Parse("192.168.0.0"), 16),  // private
        (IPAddress.Parse("169.254.0.0"), 16),  // link-local
        (IPAddress.Parse("100.64.0.0"), 10),   // CGNAT, used by Tailscale
    ];

    private static readonly (IPAddress Network, int Prefix)[] AllowedV6 =
    [
        (IPAddress.IPv6Loopback, 128),
        (IPAddress.Parse("fc00::"), 7),        // unique local, includes Tailscale's fd7a:115c:a1e0::/48
        (IPAddress.Parse("fe80::"), 10),       // link-local
    ];

    private static readonly IPAddress TailscaleV4 = IPAddress.Parse("100.64.0.0");
    private static readonly IPAddress TailscaleV6 = IPAddress.Parse("fd7a:115c:a1e0::");

    public static bool IsAllowed(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var ranges = address.AddressFamily switch
        {
            AddressFamily.InterNetwork => AllowedV4,
            AddressFamily.InterNetworkV6 => AllowedV6,
            _ => [],
        };
        return ranges.Any(r => InRange(address, r.Network, r.Prefix));
    }

    /// <summary>True for addresses Tailscale gives its devices: 100.64.0.0/10 and fd7a:115c:a1e0::/48.</summary>
    public static bool IsTailscale(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return InRange(address, TailscaleV4, 10) || InRange(address, TailscaleV6, 48);
    }

    public static bool IsLoopback(IPAddress? address) =>
        address is not null && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool InRange(IPAddress address, IPAddress network, int prefix)
    {
        var a = address.GetAddressBytes();
        var n = network.GetAddressBytes();
        if (a.Length != n.Length) return false;
        var fullBytes = prefix / 8;
        for (var i = 0; i < fullBytes; i++)
            if (a[i] != n[i]) return false;
        var remainingBits = prefix % 8;
        if (remainingBits == 0) return true;
        var mask = (byte)(0xFF << (8 - remainingBits));
        return (a[fullBytes] & mask) == (n[fullBytes] & mask);
    }
}
