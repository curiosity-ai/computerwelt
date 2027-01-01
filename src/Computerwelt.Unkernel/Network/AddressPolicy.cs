// The one set of address rules every destination passes, whoever named it: an
// address the guest dialled or wrote in a Host header or SNI (NetStack.BackendHostOf,
// NetPolicyBackend.GuestAddress), and every address a name resolves to on the host
// (DirectBackend.ResolveAsync).
//
//   Denied   never reached through a name, never through the "*" wildcard, never
//            dialled by the guest: this host and "any" (0.0.0.0/8, 127/8, ::, ::1),
//            link-local (169.254/16, where clouds serve instance metadata; fe80::/10),
//            multicast, broadcast and the reserved space (224/4 and up; ff00::/8), the
//            IPv4-compatible ::/96, and IPv4-mapped / NAT64 forms of all of these.
//   Private  RFC 1918 (10/8, 172.16/12, 192.168/16), shared address space (100.64/10)
//            and unique-local IPv6 (fc00::/7, the old site-local fec0::/10). Reached only
//            when the host named them: an AllowedHosts entry other than "*" (the literal,
//            or a name the host listed), a Policy verdict, a Hosts target. "*" means the
//            public internet, so a name that is allowed only by "*" and resolves to a
//            private address is refused, as is a private address dialled under "*".
//   Public   everything else.
//
// A Denied address can still be reached when the host itself chose it as a literal: the
// gateway with HostLoopback (127.0.0.1, which "*" does not cover: list it), a Hosts
// target, a Policy RouteTo. The guest cannot produce such a literal on its own.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Computerwelt.Unkernel.Network;

/// <summary>What an address is to the sandbox (<see cref="AddressPolicy"/>).</summary>
internal enum AddressClass
{
    /// <summary>The public internet.</summary>
    Public,
    /// <summary>Private networks: reached only when the host named the destination.</summary>
    Private,
    /// <summary>This host, link-local, multicast, reserved: never reached through a name or by the guest.</summary>
    Denied,
}

internal static class AddressPolicy
{
    /// <summary>The class of an IPv4 address (host byte order).</summary>
    public static AddressClass Classify(uint ip)
    {
        uint a = ip >> 24;
        if (a == 0 || a == 127 || a >= 224) return AddressClass.Denied;        // "this network", loopback, multicast, reserved, broadcast
        if ((ip & 0xFFFF0000) == 0xA9FE0000) return AddressClass.Denied;      // 169.254/16 link-local (instance metadata)
        if ((ip & 0xFFFFFF00) == 0xC0000000) return AddressClass.Denied;      // 192.0.0/24 IETF protocol assignments
        // 192.0.2/24 and 203.0.113/24 documentation. Not the third such range, 198.51.100/24: NetRoutes
        // gives its addresses to routed names, and the guest dials them.
        if ((ip & 0xFFFFFF00) is 0xC0000200 or 0xCB007100) return AddressClass.Denied;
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

    /// <summary>The class of <paramref name="host"/> when it is an address in any form .NET parses; null for a name.</summary>
    public static AddressClass? ClassifyLiteral(string host) =>
        IPAddress.TryParse(host, out IPAddress? a) ? Classify(a) : null;
}
