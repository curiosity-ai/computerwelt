using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Computerwelt.Containers;

/// <summary>
/// A registry that answers for another one: every request for an image of the mirrored
/// registry goes to <see cref="Host"/> instead, at <c>/v2/{PathPrefix}/{repository}/…</c>
/// when a prefix is given (Artifactory's and Nexus's remote repositories), else at
/// <c>/v2/{repository}/…</c> (a pull-through cache such as <c>registry:2</c> or Harbor's proxy).
/// </summary>
/// <param name="Host">The mirror's host, with a port when it is not the default (<c>mirror.example.com:5000</c>).</param>
/// <param name="PathPrefix">Repository components put before the image's repository (<c>docker-remote</c>), or null.</param>
public sealed record RegistryMirror(string Host, string? PathPrefix = null);

/// <summary>
/// How a <see cref="RegistryClient"/> reaches registries: the credentials it answers them with,
/// the mirrors it sends a registry's requests to, the registries it may reach over plain HTTP and
/// the certificate authorities it trusts for particular hosts. Everything is off by default:
/// an empty <see cref="RegistryOptions"/> is the client as it always was.
/// </summary>
/// <remarks>
/// Every setting is keyed by the name the request goes to, and nothing falls back to another:
/// a mirror that fails is an error, not a reason to ask the registry it mirrors (whose
/// credentials it does not hold, and which may be unreachable on purpose); a registry that is
/// not listed as insecure is never asked over HTTP, whatever HTTPS answered; a certificate
/// authority is trusted for its host only.
/// </remarks>
public sealed record RegistryOptions
{
    /// <summary>
    /// Asked for the credentials of the registry a request goes to: the registry's name as a
    /// reference writes it (<c>docker.io</c>, <c>ghcr.io</c>, <c>localhost:5000</c>) or, for a
    /// mirrored registry, the mirror's <see cref="RegistryMirror.Host"/>, so a mirror's
    /// credentials are never sent to the registry it mirrors. A static bearer token
    /// (<see cref="RegistryCredentials.FromBearerToken"/>) is sent with every request; a user
    /// name and password answer the registry's challenge.
    /// </summary>
    public Func<string, RegistryCredentials?>? Credentials { get; init; }

    /// <summary>
    /// Registries (as references name them; <c>docker.io</c> for Docker Hub) whose images are
    /// pulled from a mirror instead. The registry itself is then never contacted.
    /// </summary>
    public IReadOnlyDictionary<string, RegistryMirror> Mirrors { get; init; } = new Dictionary<string, RegistryMirror>();

    /// <summary>
    /// Hosts (with their port when not the default: <c>localhost:5000</c>) asked over plain
    /// HTTP instead of HTTPS, and token services on them. Empty by default; a host not listed
    /// here is asked over HTTPS only and a failure there is a failure. Credentials sent to a
    /// listed host travel in clear.
    /// </summary>
    public IReadOnlyCollection<string> InsecureRegistries { get; init; } = [];

    /// <summary>
    /// Certificate authorities (PEM, one or more certificates) trusted for one host each, keyed
    /// by the host name (a port, if written, is ignored: a certificate names a host, not a port).
    /// A server certificate the system does not trust is accepted when it chains to the host's
    /// own authorities and still names the host; no other host trusts them. Enforced by the
    /// handler <see cref="RegistryClient.CreateHttpHandler"/> builds, which a client makes for
    /// itself when it is given no <see cref="HttpClient"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> TrustedCertificateAuthorities { get; init; } = new Dictionary<string, string>();

    /// <summary>A host as these options compare it: lower case, Docker Hub's API names folded into <c>docker.io</c>.</summary>
    internal static string NormalizeRegistry(string host)
    {
        string h = host.Trim().ToLowerInvariant();
        return h is "registry-1.docker.io" or "index.docker.io" ? ImageReference.DockerHub : h;
    }

    /// <summary>The host name of <c>host[:port]</c> (an IPv6 literal keeps its brackets).</summary>
    internal static string HostName(string authority)
    {
        string a = authority.Trim().ToLowerInvariant();
        if (a.StartsWith('[')) return a.IndexOf(']') is int end and > 0 ? a[..(end + 1)] : a;
        int colon = a.IndexOf(':');
        return colon > 0 ? a[..colon] : a;
    }

    internal static void CheckHost(string host, string what)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Contains("://", StringComparison.Ordinal) || host.Contains('/', StringComparison.Ordinal)
            || host.Any(c => char.IsWhiteSpace(c) || c is '@' or '?' or '#'))
            throw new ArgumentException($"{what}: '{host}' is not a host name with an optional port (no scheme, no path)");
    }

    /// <summary>The validated, normalized form a client keeps.</summary>
    internal sealed class Resolved
    {
        public required Dictionary<string, RegistryMirror> Mirrors { get; init; }
        public required HashSet<string> Insecure { get; init; }
        public required Dictionary<string, X509Certificate2Collection> Roots { get; init; }
    }

    internal Resolved Resolve()
    {
        var mirrors = new Dictionary<string, RegistryMirror>(StringComparer.Ordinal);
        foreach ((string registry, RegistryMirror mirror) in Mirrors ?? new Dictionary<string, RegistryMirror>())
        {
            ArgumentNullException.ThrowIfNull(mirror);
            CheckHost(registry, "a mirrored registry");
            CheckHost(mirror.Host, "a mirror");
            string from = NormalizeRegistry(registry), to = mirror.Host.Trim().ToLowerInvariant();
            if (NormalizeRegistry(to) == from) throw new ArgumentException($"{registry} cannot be its own mirror");
            string? prefix = mirror.PathPrefix?.Trim().Trim('/');
            if (prefix is { Length: > 0 })
            {
                foreach (string part in prefix.Split('/'))
                {
                    if (part.Length == 0 || !part.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '_' or '-'))
                        throw new ArgumentException($"the mirror path prefix '{mirror.PathPrefix}' is not repository components (lowercase letters, digits, '.', '_', '-')");
                }
            }
            if (!mirrors.TryAdd(from, new RegistryMirror(to, prefix is { Length: > 0 } ? prefix : null)))
                throw new ArgumentException($"{registry} has two mirrors");
        }

        var insecure = new HashSet<string>(StringComparer.Ordinal);
        foreach (string host in InsecureRegistries ?? [])
        {
            CheckHost(host, "an insecure registry");
            string h = host.Trim().ToLowerInvariant();
            insecure.Add(h);
            if (NormalizeRegistry(h) == ImageReference.DockerHub) insecure.Add("registry-1.docker.io");
        }

        var roots = new Dictionary<string, X509Certificate2Collection>(StringComparer.Ordinal);
        foreach ((string host, string pem) in TrustedCertificateAuthorities ?? new Dictionary<string, string>())
        {
            CheckHost(host, "a host with its own certificate authority");
            var collection = new X509Certificate2Collection();
            try
            {
                collection.ImportFromPem(pem ?? "");
            }
            catch (CryptographicException e)
            {
                throw new ArgumentException($"the certificate authority for {host} is not PEM: {e.Message}", e);
            }
            if (collection.Count == 0) throw new ArgumentException($"the certificate authority for {host} holds no certificate (-----BEGIN CERTIFICATE-----)");
            string name = HostName(host);
            if (NormalizeRegistry(name) == ImageReference.DockerHub) name = "registry-1.docker.io";
            if (!roots.TryAdd(name, collection)) throw new ArgumentException($"{host} has two certificate authority entries");
        }
        return new Resolved { Mirrors = mirrors, Insecure = insecure, Roots = roots };
    }
}
