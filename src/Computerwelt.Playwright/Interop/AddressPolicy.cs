// The address rules every destination a page reaches passes, mirroring the Linux sandbox's own
// (src/Computerwelt.Unkernel/Network/AddressPolicy.cs) so the two read the same:
//
//   Denied   this host and "any" (0.0.0.0/8, 127/8, ::, ::1), link-local (169.254/16, where
//            clouds serve instance metadata; fe80::/10), multicast, broadcast and the reserved
//            space (224/4 and up; ff00::/8), the IPv4-compatible ::/96, and IPv4-mapped / NAT64
//            forms of all of these. Reached only through an AllowedHosts entry that is the address
//            itself ("127.0.0.1:8080") or the name localhost - never through "*" or "*.x", and
//            never through any other name, listed or not, that resolves to one.
//   Private  RFC 1918 (10/8, 172.16/12, 192.168/16), shared address space (100.64/10) and
//            unique-local IPv6 (fc00::/7, fec0::/10). Reached only through an entry other than
//            "*": the literal, a name the host listed, or a "*.x" wildcard covering the name.
//   Public   everything else. "*" means these, and only these.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Computerwelt.Playwright.Interop;

/// <summary>What an address is to the sandbox (<see cref="AddressPolicy"/>).</summary>
internal enum AddressClass
{
    /// <summary>The public internet.</summary>
    Public,

    /// <summary>Private networks: reached only when the host named the destination.</summary>
    Private,

    /// <summary>This host, link-local, multicast, reserved: reached only through an exact entry.</summary>
    Denied,
}

internal static class AddressPolicy
{
    /// <summary>The class of an IPv4 address (host byte order).</summary>
    public static AddressClass Classify(uint ip)
    {
        var a = ip >> 24;
        if (a == 0 || a == 127 || a >= 224) return AddressClass.Denied;        // "this network", loopback, multicast, reserved, broadcast
        if ((ip & 0xFFFF0000) == 0xA9FE0000) return AddressClass.Denied;      // 169.254/16 link-local (instance metadata)
        if ((ip & 0xFFFFFF00) == 0xC0000000) return AddressClass.Denied;      // 192.0.0/24 IETF protocol assignments
        if ((ip & 0xFFFFFF00) == 0xC0586300) return AddressClass.Denied;      // 192.88.99/24 6to4 relay anycast
        if ((ip & 0xFFFE0000) == 0xC6120000) return AddressClass.Denied;      // 198.18/15 benchmarking
        if (a == 10) return AddressClass.Private;                              // 10/8
        if ((ip & 0xFFF00000) == 0xAC100000) return AddressClass.Private;     // 172.16/12
        if ((ip & 0xFFFF0000) == 0xC0A80000) return AddressClass.Private;     // 192.168/16
        if ((ip & 0xFFC00000) == 0x64400000) return AddressClass.Private;     // 100.64/10 shared address space
        return AddressClass.Public;
    }

    /// <summary>The class of an address of either family.</summary>
    public static AddressClass Classify(IPAddress address)
    {
        Span<byte> b = stackalloc byte[16];

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            address.TryWriteBytes(b, out _);
            return Classify(BinaryPrimitives.ReadUInt32BigEndian(b));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return AddressClass.Denied;

        address.TryWriteBytes(b, out _);
        ulong hi = BinaryPrimitives.ReadUInt64BigEndian(b), lo = BinaryPrimitives.ReadUInt64BigEndian(b[8..]);
        if (hi == 0 && lo >> 32 == 0xFFFF) return Classify((uint)lo);                 // ::ffff:a.b.c.d, IPv4-mapped
        if (hi == 0x0064FF9B00000000 && lo >> 32 == 0) return Classify((uint)lo);     // 64:ff9b::a.b.c.d, NAT64
        if (hi == 0 && lo >> 32 == 0) return AddressClass.Denied;                     // ::, ::1, IPv4-compatible ::/96
        byte b0 = b[0], b1 = b[1];
        if (b0 == 0xFF) return AddressClass.Denied;                                   // ff00::/8 multicast
        if (b0 == 0xFE && (b1 & 0xC0) == 0x80) return AddressClass.Denied;            // fe80::/10 link-local
        if (b0 == 0xFE && (b1 & 0xC0) == 0xC0) return AddressClass.Private;           // fec0::/10 site-local (deprecated)
        if ((b0 & 0xFE) == 0xFC) return AddressClass.Private;                         // fc00::/7 unique-local
        return AddressClass.Public;
    }

    /// <summary>
    /// The one spelling of an address: an IPv4-mapped IPv6 address as the IPv4 address it maps,
    /// an IPv6 address without its zone.
    /// </summary>
    public static IPAddress Canonical(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes())
            : address;
    }
}
