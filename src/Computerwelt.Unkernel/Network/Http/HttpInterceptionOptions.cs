// The host's side of HTTP interception: what it configures (rules, secrets,
// the certificate authority, upstream roots, limits). The rule model is gvx's
// HTTP policy (src/Gvx.Netbackend/HttpProxy/HttpPolicy.cs, the same
// organisation's sandbox) as C# records instead of its JSON document; the
// allow/deny of a connection stays NetworkOptions' (AllowedHosts, Policy),
// and these rules act on the requests of connections it allowed.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Computerwelt.Unkernel.Network;

/// <summary>
/// The guest's HTTP and HTTPS, intercepted on the host (<see cref="NetworkOptions.HttpInterception"/>):
/// each request of a connection the policy allowed is parsed here, matched against
/// <see cref="Rules"/>, and forwarded with the headers they set, add or remove, such as an
/// <c>Authorization</c> the guest never sees.
/// </summary>
/// <remarks>
/// <para>
/// The connections intercepted are those on the ports <see cref="NetworkOptions.Sniff"/>
/// reads (443 as TLS, 80 as HTTP, by default). TLS is terminated here with a leaf
/// certificate for the name the guest asked for (its SNI), signed by
/// <see cref="CertificateAuthority"/>, which the guest is made to trust
/// (<see cref="InstallCertificate"/>); the request then goes upstream over a new TLS
/// connection to that name, validated against this host's roots (and <see cref="UpstreamRoots"/>).
/// Every request must name the host its connection was allowed for (<c>421</c> otherwise),
/// so one allowed name cannot carry requests for another.
/// </para>
/// <para>
/// A secret (<see cref="HttpSecret"/>) is resolved on the host for each request that needs
/// it and written only into the request head sent upstream: it is never in the guest's
/// memory, files, environment, the log or the stats. A rule that injects one must be
/// <c>https</c> and name one host exactly. An upstream that echoes request headers back
/// (a debugging endpoint) hands the value to the guest: inject secrets only toward origins
/// that do not.
/// </para>
/// </remarks>
public sealed record HttpInterceptionOptions
{
    /// <summary>
    /// The rules, in order: the first that matches a request decides it. A request no rule
    /// matches is forwarded unchanged (the connection was allowed by the network's policy).
    /// </summary>
    public IReadOnlyList<HttpRule> Rules { get; init; } = [];

    /// <summary>
    /// The certificate authority that signs the leaves the guest is shown: a certificate
    /// with its private key (ECDSA or RSA) that may sign certificates. Null: one is made
    /// (ECDSA P-256, a year) the first time a sandbox uses these options, kept in this
    /// process's memory with them, and shared by every sandbox built from them (forks and
    /// restores of their snapshots included). Give one (<see cref="CreateCertificateAuthority"/>,
    /// persisted by the host) to restore a snapshot in another process: the restored guest
    /// trusts the authority it was saved with, and a restore with another one is refused.
    /// </summary>
    public X509Certificate2? CertificateAuthority { get; init; }

    /// <summary>
    /// Install the authority's certificate (never its key) in the guest once it boots: into
    /// the system bundles that exist, <c>/etc/ssl/certs/ca-certificates.crt</c> when there
    /// is none, and the trust variables (<c>SSL_CERT_FILE</c>, <c>REQUESTS_CA_BUNDLE</c>,
    /// <c>CURL_CA_BUNDLE</c>, <c>NODE_EXTRA_CA_CERTS</c>) of programs the sandbox starts.
    /// Default true.
    /// </summary>
    public bool InstallCertificate { get; init; } = true;

    /// <summary>Roots trusted for upstream servers besides this host's own (a private CA, or a test's).</summary>
    public IReadOnlyList<X509Certificate2> UpstreamRoots { get; init; } = [];

    /// <summary>Trust this host's root store for upstream servers. Default true.</summary>
    public bool UseSystemRoots { get; init; } = true;

    /// <summary>Request line (default 8 KiB, else <c>414</c>), header block (64 KiB, else <c>431</c>), fields (128, else <c>431</c>), and the time to receive a head (30 s).</summary>
    public HttpRequestLimits Limits { get; init; } = new();

    /// <summary>Intercepted connections open at once (two host threads each); one more is reset and counted as refused. Default 128.</summary>
    public int MaxConnections { get; init; } = 128;

    /// <summary>The upstream connect and TLS handshake timeout, and the bound on resolving a secret. Default 30 s.</summary>
    public TimeSpan UpstreamTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Serve an explicit HTTP proxy at <c>10.0.2.3:</c><see cref="ExplicitProxyPort"/> (the stack's
    /// DNS address, where nothing else listens on TCP), for clients that honour <c>HTTP_PROXY</c>
    /// but not the system bundle, or that never reach port 443 or 80 themselves. Programs the
    /// sandbox starts get <c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c>, their lower-case forms and
    /// <c>NO_PROXY</c> (unless the host set any of them). Absolute-form requests
    /// (<c>GET http://host/path</c>, and <c>https://</c>, as busybox wget sends them: the proxy
    /// then opens validated TLS upstream) are decided per request and sent on a new upstream per
    /// authority; a connection may instead start with one <c>CONNECT host:port</c>, refused at
    /// once (<c>403</c>, with <see cref="NetPolicyVerdict.Reason"/> when the policy gave one, in the
    /// body and the status line) when the network's policy would not allow a connection there, and then
    /// carrying TLS (intercepted, its server name equal to the CONNECT host) or plain HTTP for
    /// that host. Every request passes <see cref="NetworkOptions.AllowedHosts"/> or
    /// <see cref="NetworkOptions.Policy"/> (which see <see cref="NetPolicyInfo.ViaProxy"/>) and
    /// <see cref="Rules"/>, as on the transparent path, which keeps working beside it. Default false.
    /// </summary>
    public bool ExplicitProxy { get; init; }

    /// <summary>The explicit proxy's TCP port on 10.0.2.3, 1 to 65535 except 53. Default 3128.</summary>
    public int ExplicitProxyPort { get; init; } = 3128;

    /// <summary>
    /// Offer HTTP/2 (<c>h2</c>) to the guest in ALPN on intercepted TLS, beside <c>http/1.1</c>.
    /// Each stream is decided like an HTTP/1.1 request (its <c>:authority</c> must be the TLS
    /// server name, else <c>421</c> on that stream), and sent upstream over HTTP/2 when the origin
    /// offers it, HTTP/1.1 otherwise. Default false: HTTP/1.1 only, the smaller attack surface.
    /// </summary>
    public bool Http2 { get; init; }

    /// <summary>
    /// HTTP/2 streams a guest connection may have open at once (SETTINGS_MAX_CONCURRENT_STREAMS),
    /// 1 to 1000: a stream the guest reset still counts until its upstream request has ended.
    /// Default 100.
    /// </summary>
    public int Http2MaxConcurrentStreams { get; init; } = 100;

    /// <summary>Receives one record per decision (allowed, denied, failed). Never a header value. Called on the proxy's threads; it must not block for long.</summary>
    public Action<HttpAuditRecord>? Audit { get; init; }

    /// <summary>
    /// A new certificate authority for interception: ECDSA P-256, valid a year, path
    /// length 0, with its private key. Keep it (for instance as PKCS#12) to restore
    /// snapshots of sandboxes that trusted it in another process.
    /// </summary>
    public static X509Certificate2 CreateCertificateAuthority(string name = "Computerwelt sandbox HTTP interception", TimeSpan? validity = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dn = new X500DistinguishedNameBuilder();
        dn.AddOrganizationName("Computerwelt");
        dn.AddCommonName(name);
        var req = new CertificateRequest(dn.Build(), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return req.CreateSelfSigned(now.AddHours(-1), now + (validity ?? TimeSpan.FromDays(365)));
    }

    /// <summary>The certificate (without its key) of the authority these options use, made now if it has not been.</summary>
    public X509Certificate2 GetCertificate() => X509CertificateLoader.LoadCertificate(HttpInterceptionState.Of(this).Authority.Der);
}

/// <summary>Bounds on a request head (gvx's <c>max_request_line</c>, <c>max_header_bytes</c>, <c>max_headers</c>, <c>header_timeout_seconds</c>).</summary>
public sealed record HttpRequestLimits
{
    /// <summary>The request line, 256 B to 64 KiB; longer is answered <c>414</c>. Default 8 KiB.</summary>
    public int MaxRequestLine { get; init; } = 8 << 10;

    /// <summary>The header block, 1 KiB to 1 MiB; larger is answered <c>431</c>. Default 64 KiB.</summary>
    public int MaxHeaderBytes { get; init; } = 64 << 10;

    /// <summary>Header fields, 8 to 1024; more is answered <c>431</c>. Default 128.</summary>
    public int MaxHeaders { get; init; } = 128;

    /// <summary>From the connection (or the end of the previous response) to a complete head, 1 s to an hour. Default 30 s.</summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>What a rule does with the requests it matches.</summary>
public enum HttpRuleAction
{
    /// <summary>Forward it, with the rule's header edits.</summary>
    Allow,

    /// <summary>Answer it here with <see cref="HttpRule.Status"/> (default 403); it never leaves.</summary>
    Deny,
}

/// <summary>
/// One rule of <see cref="HttpInterceptionOptions.Rules"/>: conditions, all of which must hold,
/// and an action. Conditions left null match anything.
/// </summary>
public sealed record HttpRule
{
    /// <summary>For audit records and errors; default <c>rule-N</c>.</summary>
    public string? Name { get; init; }

    /// <summary>Allow (default) or deny.</summary>
    public HttpRuleAction Action { get; init; } = HttpRuleAction.Allow;

    /// <summary><c>http</c> or <c>https</c> (intercepted TLS); null: either.</summary>
    public string? Scheme { get; init; }

    /// <summary>
    /// The host: exact (<c>api.example.com</c>, case-insensitive), <c>*.example.com</c>
    /// (one or more labels below it, not itself), or <c>*</c> (default).
    /// </summary>
    public string Host { get; init; } = "*";

    /// <summary>The port the guest connected to; null: any.</summary>
    public int? Port { get; init; }

    /// <summary>Methods, exact and case-sensitive; null: any.</summary>
    public IReadOnlyList<string>? Methods { get; init; }

    /// <summary>
    /// A path prefix (the path without its query). At most one of the three path conditions. All three compare the path as
    /// the guest wrote it: <c>/%61dmin</c>, which many servers read as <c>/admin</c>, does not match <c>/admin</c>.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>The exact path (without its query).</summary>
    public string? PathExact { get; init; }

    /// <summary>A glob of the path: <c>*</c> within one segment, <c>**</c> across segments (at most 16 stars).</summary>
    public string? PathGlob { get; init; }

    /// <summary>Header conditions.</summary>
    public IReadOnlyList<HttpHeaderCondition> Headers { get; init; } = [];

    /// <summary>Headers that replace every field of their name (at the place of the first), or are appended when absent.</summary>
    public IReadOnlyList<HttpHeaderValue> SetHeaders { get; init; } = [];

    /// <summary>Headers appended after the request's own.</summary>
    public IReadOnlyList<HttpHeaderValue> AddHeaders { get; init; } = [];

    /// <summary>Header names removed from the request.</summary>
    public IReadOnlyList<string> RemoveHeaders { get; init; } = [];

    /// <summary>A deny rule's status, 400 to 599. Default 403.</summary>
    public int? Status { get; init; }

    /// <summary>A deny rule's body (at most 4 KiB). Default "blocked by the sandbox HTTP policy".</summary>
    public string? Body { get; init; }
}

/// <summary>A header condition of a rule: the field (case-insensitive) is present with <see cref="Value"/>, with <see cref="Prefix"/>, at all, or (<see cref="Absent"/>) not.</summary>
public sealed record HttpHeaderCondition(string Name)
{
    /// <summary>One instance has exactly this value.</summary>
    public string? Value { get; init; }

    /// <summary>One instance starts with this.</summary>
    public string? Prefix { get; init; }

    /// <summary>The field is absent.</summary>
    public bool Absent { get; init; }
}

/// <summary>A header a rule sets or adds: a literal <see cref="Value"/>, or a <see cref="Secret"/> after <see cref="Prefix"/>.</summary>
public sealed record HttpHeaderValue
{
    /// <summary>A header with a literal value.</summary>
    public HttpHeaderValue(string name, string value)
    {
        Name = name;
        Value = value;
    }

    /// <summary>A header whose value is <paramref name="prefix"/> and a host secret (<c>"Bearer "</c> and a token).</summary>
    public HttpHeaderValue(string name, HttpSecret secret, string prefix = "")
    {
        Name = name;
        Secret = secret;
        Prefix = prefix;
    }

    /// <summary>The field name. Not one the proxy owns: Host, Content-Length, Transfer-Encoding, Connection, Upgrade, TE, Trailer, Expect.</summary>
    public string Name { get; init; }

    /// <summary>The literal value, or null with a secret.</summary>
    public string? Value { get; init; }

    /// <summary>The secret, or null.</summary>
    public HttpSecret? Secret { get; init; }

    /// <summary>Written before the secret.</summary>
    public string Prefix { get; init; } = "";
}

/// <summary>
/// A value that stays on the host: a string, or a provider asked on the host for each request
/// that uses it (so a token can rotate). A value with CR, LF or NUL, empty, or over 8 KiB is
/// refused: the request is answered <c>502</c> and nothing is sent upstream.
/// </summary>
public sealed class HttpSecret
{
    readonly Func<CancellationToken, ValueTask<string>> _get;

    HttpSecret(Func<CancellationToken, ValueTask<string>> get) => _get = get;

    /// <summary>A fixed value.</summary>
    public static HttpSecret FromValue(string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(value);
        return new HttpSecret(_ => ValueTask.FromResult(value));
    }

    /// <summary>A value the host computes, for each request that uses it.</summary>
    public static HttpSecret FromProvider(Func<CancellationToken, ValueTask<string>> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new HttpSecret(provider);
    }

    /// <summary>A value the host computes, for each request that uses it.</summary>
    public static HttpSecret FromProvider(Func<string> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new HttpSecret(_ => ValueTask.FromResult(provider()));
    }

    internal ValueTask<string> GetAsync(CancellationToken ct) => _get(ct);

    /// <inheritdoc/>
    public override string ToString() => "HttpSecret";
}

/// <summary>
/// One decision of the interception proxy: <see cref="Action"/> is <c>allow</c>, <c>deny</c> or
/// <c>error</c>; <see cref="Path"/> is at most 256 bytes, without the query. Header values never appear.
/// </summary>
public readonly record struct HttpAuditRecord(string Action, string Scheme, string Method, string Host, int Port, string Path, string Rule, int Status, string Reason);
