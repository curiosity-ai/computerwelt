using System.Globalization;
using System.Net;
using Computerwelt.Playwright.Interop;

namespace Computerwelt.Playwright;

/// <summary>
/// Decides which URLs a page in the sandbox may load.
/// </summary>
/// <remarks>
/// The sandbox's rule for the network is that nothing is reachable until a host names it,
/// and a browser does not change that — it only makes the surface wider, because a page
/// fetches on its own behalf. So the policy is applied to every request the browser makes
/// and not only to the navigation a script typed.
/// </remarks>
public sealed class NavigationPolicy
{
    private readonly Pattern[] _hosts;
    private readonly Pattern[] _denied;
    private readonly HashSet<string> _schemes;
    private readonly bool _anyHost;

    /// <summary>Builds the policy an <see cref="PlaywrightOptions"/> describes.</summary>
    public NavigationPolicy(PlaywrightOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _hosts = [.. options.AllowedHosts.Select(Pattern.Parse).OfType<Pattern>()];
        _anyHost = _hosts.Any(static h => h.Any);
        _denied = [.. options.DeniedHosts.Select(Pattern.Parse).OfType<Pattern>()];
        _schemes = new HashSet<string>(
            options.AllowedSchemes.Select(static s => s.Trim().TrimEnd(':').ToLowerInvariant()),
            StringComparer.Ordinal);
    }

    /// <summary>True when no host at all was allowed, so the browser can reach nothing.</summary>
    public bool IsClosed => _hosts.Length == 0;

    /// <summary>
    /// Whether <paramref name="url"/> may be loaded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A URL that will not parse is refused. That is not pedantry: the check exists to be
    /// the thing that decides, and something it cannot read is something it cannot decide
    /// about.
    /// </para>
    /// <para>
    /// A host is compared in one spelling: without a trailing dot, an address as the address it
    /// is (<c>[::ffff:169.254.169.254]</c> is <c>169.254.169.254</c>, <c>0</c> is <c>0.0.0.0</c>).
    /// An address that is loopback, link-local, multicast or otherwise not on the internet is
    /// reached only through an entry naming it exactly, and a private one only through an entry
    /// other than <c>*</c>: <c>*</c> means the public internet. The session's proxy applies the
    /// same rules to every address a name resolves to, which is where a name pointing somewhere
    /// internal is caught.
    /// </para>
    /// </remarks>
    public bool IsAllowed(string? url) => Target(url) switch
    {
        null => false,
        { NeedsNoHost: true } => true,
        { } target => Allows(target.Host, target.Port, target.Address ?? (IsLocalName(target.Host) ? IPAddress.Loopback : null)),
    };

    /// <summary>
    /// Whether a connection for <paramref name="url"/> may go to <paramref name="address"/>, one of
    /// the addresses its host resolved to: what the session's proxy asks before it connects.
    /// </summary>
    internal bool AllowsConnection(string url, IPAddress address) =>
        Target(url) is { NeedsNoHost: false } target
        && Allows(target.Host, target.Port, target.Address ?? (IsLocalName(target.Host) ? IPAddress.Loopback : null))
        && Allows(target.Host, target.Port, AddressPolicy.Canonical(address));

    // A URL's scheme, host and port, or null when it is refused before its host is looked at.
    private Parsed? Target(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        // `about:blank` is the page a fresh tab already shows, and no request leaves the
        // browser for it.
        if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return _schemes.Contains("about") ? new Parsed(true, string.Empty, string.Empty, null) : null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return null;
        }

        var scheme = parsed.Scheme.ToLowerInvariant();

        if (!_schemes.Contains(scheme))
        {
            return null;
        }

        // A `data:` or `blob:` URL carries its own content and names no host, so the host
        // list has nothing to say about it.
        if (scheme is "data" or "blob" or "about")
        {
            return new Parsed(true, string.Empty, string.Empty, null);
        }

        var (host, address) = Normalize(parsed.Host);
        var port = parsed.IsDefaultPort
            ? string.Empty
            : parsed.Port.ToString(CultureInfo.InvariantCulture);

        // A URL with no host at all - `file:///…`, when a host allows that scheme - is decided by
        // the host list as written: `*` covers it, as it always has.
        return new Parsed(false, host, port, address);
    }

    // Whether `host` - reached at `address`, when that is known - may be reached on `port`.
    private bool Allows(string host, string port, IPAddress? address)
    {
        // A denied host is refused whatever the allow-list says, `*` included: by its name, and by
        // the address it is reached at.
        foreach (var pattern in _denied)
        {
            if (pattern.Matches(host, port) || (address is not null && pattern.Matches(address, port)))
            {
                return false;
            }
        }

        var byName = Grant.None;
        var byAddress = Grant.None;

        foreach (var pattern in _hosts)
        {
            if (pattern.Matches(host, port))
            {
                byName = (Grant)Math.Max((int)byName, (int)pattern.Grant);
            }

            if (address is not null && pattern.Matches(address, port))
            {
                byAddress = Grant.Exact;
            }
        }

        var grant = (Grant)Math.Max((int)byName, (int)byAddress);

        return (address is null ? AddressClass.Public : AddressPolicy.Classify(address)) switch
        {
            AddressClass.Public => grant >= Grant.Any,
            AddressClass.Private => grant >= Grant.Named,

            // This machine, link-local (instance metadata), multicast: only where the host wrote the
            // address itself, or `localhost` by name. A name of anybody else's that resolves here is
            // refused even when it was listed, because what it resolves to is not the host's to fix.
            _ => byAddress == Grant.Exact || (IsLocalName(host) && byName == Grant.Exact),
        };
    }

    /// <summary>
    /// The sentence a refusal reports, which names the setting that would allow it - the session's
    /// <see cref="PlaywrightOptions.AllowedHosts"/> or a scope's <see cref="PlaywrightScopeOptions.AllowedHosts"/>.
    /// </summary>
    public string Refusal(string url) =>
        IsClosed
            ? $"navigating to {url} is denied: this sandbox may reach no hosts. "
              + "The host names the ones it may in AllowedHosts."
            : IsDenied(url)
                ? $"navigating to {url} is denied: the host is one this sandbox may never reach (DeniedHosts)."
                : IsInternal(url)
                    ? $"navigating to {url} is denied: it is a loopback, link-local or private address, which a wildcard "
                      + "in AllowedHosts does not cover; the host lists it there by name to allow it."
                    : $"navigating to {url} is denied: it is not among the hosts this sandbox may reach (AllowedHosts).";

    private bool IsDenied(string url) =>
        Target(url) is { NeedsNoHost: false } target
        && _denied.Any(p => p.Matches(target.Host, target.Port) || (target.Address is { } a && p.Matches(a, target.Port)));

    private bool IsInternal(string url) =>
        Target(url) is { NeedsNoHost: false } target
        && (IsLocalName(target.Host)
            || (target.Address is { } a && AddressPolicy.Classify(a) != AddressClass.Public));

    // `localhost` and its subdomains are this machine wherever they are resolved (RFC 6761), and a
    // browser answers them itself, so they are held to the rules of the loopback address.
    private static bool IsLocalName(string host) =>
        host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal);

    /// <summary>
    /// A host in its one spelling: lower case, no brackets, no trailing dot, and an address in the
    /// form <see cref="IPAddress"/> prints it - which is also how <c>0</c>, <c>2130706433</c>,
    /// <c>0x7f.1</c> and <c>::ffff:127.0.0.1</c> all come out as the address they mean.
    /// </summary>
    internal static (string Host, IPAddress? Address) Normalize(string host)
    {
        var text = host.Trim().ToLowerInvariant();

        if (text.Length >= 2 && text[0] == '[' && text[^1] == ']')
        {
            text = text[1..^1];
        }

        text = text.TrimEnd('.');

        if (text.Length > 0 && IPAddress.TryParse(text, out var address))
        {
            address = AddressPolicy.Canonical(address);
            return (address.ToString(), address);
        }

        return (text, null);
    }

    private sealed record Parsed(bool NeedsNoHost, string Host, string Port, IPAddress? Address);

    // What an entry in AllowedHosts grants, from least to most specific.
    private enum Grant
    {
        None,

        /// <summary><c>*</c>: the public internet.</summary>
        Any,

        /// <summary><c>*.example.com</c>: names under it, wherever they resolve but loopback and link-local.</summary>
        Named,

        /// <summary>
        /// An exact name or address: private addresses too, and loopback or link-local when the entry
        /// is the address itself or <c>localhost</c>.
        /// </summary>
        Exact,
    }

    // One entry of AllowedHosts or DeniedHosts, parsed once.
    private sealed record Pattern(string Host, string Port, bool Any, bool Suffix, IPAddress? Address)
    {
        public Grant Grant => Any ? Grant.Any : Suffix ? Grant.Named : Grant.Exact;

        public static Pattern? Parse(string raw)
        {
            var text = raw.Trim().ToLowerInvariant();

            if (text.Length == 0)
            {
                return null;
            }

            if (text == "*")
            {
                return new Pattern("*", string.Empty, true, false, null);
            }

            var host = text;
            var port = string.Empty;

            if (text[0] == '[')
            {
                // `[::1]` or `[::1]:8080`.
                var close = text.IndexOf(']', StringComparison.Ordinal);
                var rest = close < 0 ? string.Empty : text[(close + 1)..];

                if (close > 0 && rest.Length > 1 && rest[0] == ':' && rest[1..].All(char.IsAsciiDigit))
                {
                    host = text[..(close + 1)];
                    port = rest[1..];
                }
            }
            else if (text.Count(static c => c == ':') == 1)
            {
                // Only a trailing `:digits` is a port; a bare IPv6 literal is full of colons.
                var colon = text.IndexOf(':', StringComparison.Ordinal);

                if (colon > 0 && colon + 1 < text.Length && text[(colon + 1)..].All(char.IsAsciiDigit))
                {
                    host = text[..colon];
                    port = text[(colon + 1)..];
                }
            }

            port = port.TrimStart('0') is { Length: > 0 } trimmed ? trimmed : port.Length > 0 ? "0" : string.Empty;

            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                return new Pattern(Normalize(host[2..]).Host, port, false, true, null);
            }

            var (name, address) = Normalize(host);
            return new Pattern(name, port, false, false, address);
        }

        public bool Matches(string host, string port)
        {
            if (Any)
            {
                return true;
            }

            // A pattern with no port allows any port on that host; one with a port pins it.
            if (Port.Length > 0 && !string.Equals(Port, port, StringComparison.Ordinal))
            {
                return false;
            }

            if (Suffix)
            {
                // `*.example.com` covers `a.example.com` and `example.com` itself, which is what
                // a reader of that pattern expects it to mean. Never an address: `*.169.254` is
                // not a way to name a range.
                return !IPAddress.TryParse(host, out _)
                    && (host.EndsWith("." + Host, StringComparison.Ordinal) || string.Equals(host, Host, StringComparison.Ordinal));
            }

            return string.Equals(Host, host, StringComparison.Ordinal);
        }

        public bool Matches(IPAddress address, string port) =>
            Address is not null
            && (Port.Length == 0 || string.Equals(Port, port, StringComparison.Ordinal))
            && Address.Equals(AddressPolicy.Canonical(address));
    }
}
