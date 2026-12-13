using System.Globalization;

namespace Computerwelt.Unkernel.Network;

/// <summary>What a guest connection, UDP flow or name lookup is.</summary>
public enum NetTransport
{
    /// <summary>A TCP connection.</summary>
    Tcp,
    /// <summary>A UDP flow (a guest port and one remote address and port).</summary>
    Udp,
    /// <summary>A name lookup through the stack's DNS server (10.0.2.3).</summary>
    Dns,
}

/// <summary>What the first bytes of a sniffed port are parsed as (net-policy.ts SniffProtocol).</summary>
public enum SniffProtocol
{
    /// <summary>A TLS ClientHello: its SNI host_name.</summary>
    Tls,
    /// <summary>An HTTP/1.x request head: its Host header.</summary>
    Http,
}

/// <summary>One guest connection, UDP flow or lookup, as the policy sees it (net-policy.ts NetPolicyInfo).</summary>
public sealed record NetPolicyInfo
{
    /// <summary>TCP, UDP or DNS.</summary>
    public NetTransport Transport { get; init; }

    /// <summary>
    /// The address the guest chose (an IPv4 dotted quad; 127.0.0.1 for the gateway with
    /// <see cref="NetworkOptions.HostLoopback"/>). For <see cref="NetTransport.Dns"/>, the name.
    /// </summary>
    public string Host { get; init; } = "";

    /// <summary>The port (0 for DNS).</summary>
    public int Port { get; init; }

    /// <summary>The name the guest last looked up through this stack that resolved to <see cref="Host"/> (lower case), if any.</summary>
    public string? DnsName { get; init; }

    /// <summary>What the sniffed bytes were; null when not sniffed or not recognised.</summary>
    public SniffProtocol? Protocol { get; init; }

    /// <summary>
    /// The guest asked the explicit HTTP proxy (<see cref="HttpInterceptionOptions.ExplicitProxy"/>)
    /// for this endpoint, with an absolute-form request or a <c>CONNECT</c>: <see cref="Host"/>
    /// and <see cref="Name"/> are the name it gave (or <see cref="Host"/> the address), and
    /// <see cref="Protocol"/> is <see cref="SniffProtocol.Http"/> for a request, null for a
    /// <c>CONNECT</c> (its bytes are not seen yet; TLS or HTTP must follow).
    /// </summary>
    public bool ViaProxy { get; init; }

    /// <summary>
    /// The sniffed name: the ClientHello's SNI or the request's Host without its port, lower
    /// case, no trailing dot. It is what the guest wrote, so it binds only when the connection
    /// goes to it (<see cref="NetworkOptions.ConnectByName"/>). For DNS, the name looked up.
    /// </summary>
    public string? Name { get; init; }
}

/// <summary>
/// A policy's answer: refuse (the default value), allow, or allow to somewhere else
/// (net-policy.ts NetPolicyVerdict). A refusal may carry a <see cref="Reason"/> for the guest.
/// </summary>
public readonly record struct NetPolicyVerdict(bool Allowed, string? Host = null, int? Port = null)
{
    /// <summary>
    /// Why a refusal was made, in words for the program that was refused, or null for the stack's
    /// own wording. Only a protocol that can carry text shows it: the explicit HTTP proxy answers
    /// its <c>403</c> with it (the body, and the status line's reason phrase as printable ASCII);
    /// a reset, ICMP port unreachable or NXDOMAIN carries nothing. Ignored on an allowed verdict.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>Refuse, saying why (<see cref="Reason"/>).</summary>
    public static NetPolicyVerdict RefuseBecause(string reason) => new(false) { Reason = reason };

    /// <summary>Connect (to the name that was checked, with <see cref="NetworkOptions.ConnectByName"/>).</summary>
    public static NetPolicyVerdict Allow => new(true);

    /// <summary>Refuse: a reset, ICMP port unreachable, or NXDOMAIN.</summary>
    public static NetPolicyVerdict Refuse => default;

    /// <summary>Connect there instead (either may be null: kept).</summary>
    public static NetPolicyVerdict RouteTo(string? host, int? port = null) => new(true, host, port);

    /// <summary>true allows, false refuses.</summary>
    public static implicit operator NetPolicyVerdict(bool allowed) => new(allowed);
}

/// <summary>
/// The guest's network (kwnet and the host's user-mode stack, js/core/net.ts). A kernel
/// without one has no network interface at all; one with the defaults has an interface,
/// an address and a resolver, and reaches nothing.
/// </summary>
/// <remarks>
/// <para>
/// Everything here is the host's decision. Every TCP connection, UDP flow and name lookup
/// the guest makes is checked before it reaches the backend: a host matching
/// <see cref="AllowedHosts"/> is allowed; anything else goes to <see cref="Policy"/>, and
/// without one is refused. A refused TCP connection is reset, a refused UDP flow gets ICMP
/// port unreachable, a refused name is NXDOMAIN, so the host's resolver never sees it.
/// </para>
/// <para>
/// On ports 443 and 80 the name is read from the guest's TLS ClientHello (SNI) or HTTP
/// <c>Host</c> header before the connection reaches the backend, and with
/// <see cref="ConnectByName"/> (the default) the connection then goes to that name, not to
/// the address the guest chose: allowing <c>example.org</c> lets the guest reach
/// <c>example.org</c>, whatever address it dialled. Elsewhere the address is checked, or
/// the name the guest looked up through this stack that resolved to it.
/// </para>
/// </remarks>
public sealed record NetworkOptions
{
    /// <summary>
    /// The hosts the guest may reach: <c>example.org</c> (any port), <c>example.org:443</c>,
    /// <c>*.example.org</c> (it and its subdomains), an IPv4 address (<c>127.0.0.1:8080</c>),
    /// or <c>*</c> (anything). Empty by default: nothing is reachable.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>
    /// Asked for what <see cref="AllowedHosts"/> does not allow: allow, refuse, or route
    /// elsewhere. A policy that throws refuses. Null: refuse.
    /// </summary>
    public Func<NetPolicyInfo, ValueTask<NetPolicyVerdict>>? Policy { get; init; }

    /// <summary>
    /// TCP and UDP to the gateway (10.0.2.2) go to this host's 127.0.0.1 (net.ts
    /// hostLoopback). The policy still decides: it sees host <c>127.0.0.1</c>.
    /// </summary>
    public bool HostLoopback { get; init; }

    /// <summary>
    /// Names the guest resolves to a destination of the host's choosing, like a hosts file
    /// on the host's side: <c>["db.test"] = "127.0.0.1"</c>. The guest gets an address in
    /// 198.51.100.0/24 for the name, and its connections there go to the target (the
    /// guest's port kept). <see cref="AllowedHosts"/> still has to allow the name.
    /// </summary>
    public IReadOnlyDictionary<string, string> Hosts { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Names whose plain-HTTP requests (port 80) are answered in this process by a handler
    /// rather than over the network (net-fetch.ts fetchRoutes): the guest's
    /// <c>wget http://api.test/x</c> becomes a request to the handler.
    /// <see cref="AllowedHosts"/> still has to allow the name.
    /// </summary>
    public IReadOnlyDictionary<string, HttpMessageHandler> HttpRoutes { get; init; } = new Dictionary<string, HttpMessageHandler>();

    /// <summary>
    /// Intercept the guest's HTTP and HTTPS on the sniffed ports (<see cref="Sniff"/>) and
    /// apply header rules to each request: set, add or remove headers (an auth token the
    /// guest never sees), or deny. Null (the default): no interception, connections are
    /// carried as they are. A connection must still be allowed by <see cref="AllowedHosts"/>
    /// or <see cref="Policy"/>; the rules act on its requests.
    /// </summary>
    public HttpInterceptionOptions? HttpInterception { get; init; }

    /// <summary>The transport; default the host's sockets and resolver (<see cref="DirectBackend"/>). The policy is in front of it either way.</summary>
    public INetBackend? Backend { get; init; }

    /// <summary>
    /// An HTTP proxy the default backend carries every TCP connection through (<c>CONNECT host:port</c>),
    /// for a host whose own traffic must go through one; <see cref="DirectBackend.SystemProxy"/> reads
    /// <c>HTTPS_PROXY</c>. A connection to a literal loopback address (<see cref="HostLoopback"/>) is
    /// made directly. UDP is not proxied. Null (the default): no proxy. Ignored with <see cref="Backend"/>.
    /// </summary>
    public Uri? HttpProxy { get; init; }

    /// <summary>Connect to the sniffed name rather than the address the guest chose (net-policy.ts connectByName). Default true.</summary>
    public bool ConnectByName { get; init; } = true;

    /// <summary>The ports whose first bytes are sniffed, and as what. Default 443 as TLS, 80 as HTTP; empty sniffs none.</summary>
    public IReadOnlyDictionary<int, SniffProtocol> Sniff { get; init; } = new Dictionary<int, SniffProtocol> { [443] = SniffProtocol.Tls, [80] = SniffProtocol.Http };

    /// <summary>Bytes held while sniffing before the policy is asked without a name. Default 32 KiB.</summary>
    public int SniffMaxBytes { get; init; } = 32 * 1024;

    /// <summary>Time from connect to a complete ClientHello or request head before the policy is asked without a name. Default 10 s.</summary>
    public TimeSpan SniffTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The MTU DHCP advertises (option 26); null: none (the guest keeps 1500).</summary>
    public int? Mtu { get; init; }

    /// <summary>The guest's MAC address. Default 52:54:00:12:34:56.</summary>
    public string Mac { get; init; } = "52:54:00:12:34:56";
}

/// <summary><see cref="NetworkOptions.AllowedHosts"/>, compiled.</summary>
internal sealed class HostAllowList
{
    readonly (string Host, int Port)[] _patterns;
    readonly bool _any;

    public HostAllowList(IReadOnlyList<string> hosts)
    {
        var list = new List<(string, int)>();
        foreach (string raw in hosts)
        {
            string h = raw.Trim().ToLowerInvariant();
            if (h.Length == 0) continue;
            if (h == "*")
            {
                _any = true;
                continue;
            }
            int port = -1;
            int colon = h.LastIndexOf(':');
            if (colon > 0 && colon + 1 < h.Length && int.TryParse(h.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int p))
            {
                port = p;
                h = h[..colon];
            }
            list.Add((h.TrimEnd('.'), port));
        }
        _patterns = [.. list];
    }

    public bool IsEmpty => !_any && _patterns.Length == 0;

    /// <summary>Whether <paramref name="host"/> (lower case) on <paramref name="port"/> (-1: any, for DNS) matches.</summary>
    public bool Matches(string host, int port)
    {
        if (_any) return true;
        foreach ((string pattern, int pport) in _patterns)
        {
            if (pport >= 0 && port >= 0 && pport != port) continue;
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                if (host.EndsWith(pattern.AsSpan(1), StringComparison.Ordinal) || host == pattern[2..]) return true;
            }
            else if (host == pattern)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the list alone allows <paramref name="info"/>, connecting where <paramref name="byName"/> says.</summary>
    public bool Allows(NetPolicyInfo info, bool byName)
    {
        if (info.Transport == NetTransport.Dns) return info.Name is { } n && Matches(n, -1);
        // A sniffed name binds only when the connection goes to it; then it alone counts.
        if (byName && info.Name is { } name) return Matches(name, info.Port);
        return Matches(info.Host, info.Port) || (info.DnsName is { } d && Matches(d, info.Port));
    }
}
