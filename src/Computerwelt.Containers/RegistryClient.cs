using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Computerwelt.Containers;

/// <summary>
/// What a registry is answered with: a user name and password (or token) sent to its token
/// service or as Basic auth, or — <see cref="FromBearerToken"/> — a static bearer token sent
/// as it is with every request.
/// </summary>
public sealed record RegistryCredentials(string Username, string Password)
{
    /// <summary>A static bearer token, sent as <c>Authorization: Bearer</c> with every request; null for a user name and password.</summary>
    public string? BearerToken { get; init; }

    /// <summary>Whether these are a static bearer token rather than a user name and password.</summary>
    public bool IsBearerToken => BearerToken is not null;

    /// <summary>A static bearer token (an access token a registry accepts as it is, with no token service between).</summary>
    public static RegistryCredentials FromBearerToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Any(c => char.IsControl(c) || c == ' ')) throw new ArgumentException("a bearer token is one word", nameof(token));
        return new RegistryCredentials("", "") { BearerToken = token };
    }

    // The secret stays out of logs and exception messages that print the record.
    bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Username = ").Append(Username).Append(", Password = ").Append(Password.Length == 0 ? "" : "***");
        if (BearerToken is not null) builder.Append(", BearerToken = ***");
        return true;
    }
}

/// <summary>An image could not be pulled: the registry refused it, it does not exist, or its bytes did not match their digest.</summary>
public sealed class ImagePullException : Exception
{
    /// <summary>A pull failure.</summary>
    public ImagePullException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>A pull failure.</summary>
    public ImagePullException() { }

    /// <summary>A pull failure.</summary>
    public ImagePullException(string message) : base(message) { }
}

/// <summary>
/// The Docker Registry HTTP API v2 / OCI distribution API, the part a pull needs:
/// manifests (an index or a manifest list resolved to one platform) and blobs. Anonymous
/// pulls get a bearer token the way <c>docker</c> does (the <c>WWW-Authenticate</c>
/// challenge, then the realm it names); <see cref="RegistryCredentials"/> are sent to that
/// realm, or as Basic auth to a registry that asks for it, and a static bearer token with
/// every request. <see cref="RegistryOptions"/> add mirrors, plain-HTTP registries and
/// per-host certificate authorities, all off by default.
/// </summary>
/// <remarks>
/// This runs in the host, with the host's network: a pull is the host's decision, made
/// before a container runs. Nothing in a guest can reach it. Every blob is checked against
/// its digest as it is written; a mismatch is an <see cref="ImagePullException"/> and
/// nothing is kept.
/// <para>
/// A client caches the Basic header or token it obtained per host and repository, for its
/// own life. Two tenants with different credentials therefore use two clients: one each
/// (<see cref="WithCredentials"/> makes one that shares this one's connections and settings,
/// not its tokens), and <see cref="ForgetAuthentication(string)"/> drops what one cached.
/// </para>
/// </remarks>
public sealed class RegistryClient : IDisposable
{
    internal static readonly string[] ManifestMediaTypes =
    [
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.v2+json",
    ];

    readonly HttpClient _http;
    readonly bool _ownsHttp;
    readonly Func<string, RegistryCredentials?>? _credentials;
    readonly RegistryOptions.Resolved _resolved;
    readonly Dictionary<string, AuthenticationHeaderValue> _auth = new(StringComparer.Ordinal);
    readonly Lock _authLock = new();

    /// <summary>
    /// A client over <paramref name="http"/> (one of its own when null).
    /// <paramref name="credentials"/> is asked per registry name (<c>docker.io</c>, <c>ghcr.io</c>).
    /// </summary>
    public RegistryClient(HttpClient? http = null, Func<string, RegistryCredentials?>? credentials = null)
        : this(new RegistryOptions { Credentials = credentials }, http)
    {
    }

    /// <summary>
    /// A client following <paramref name="options"/>, over <paramref name="http"/>, or when null
    /// over a client of its own whose handler (<see cref="CreateHttpHandler"/>) enforces
    /// <see cref="RegistryOptions.TrustedCertificateAuthorities"/>. A client given here keeps its
    /// own certificate validation: a host's own authorities are trusted only through a handler
    /// <see cref="CreateHttpHandler"/> made. Its handler should keep no cookies
    /// (<see cref="SocketsHttpHandler.UseCookies"/> false, as <see cref="CreateHttpHandler"/> has it)
    /// when clients of several tenants share it.
    /// </summary>
    public RegistryClient(RegistryOptions options, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        _resolved = options.Resolve();
        _credentials = options.Credentials;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(CreateHandler(_resolved)) { Timeout = TimeSpan.FromMinutes(30), MaxResponseContentBufferSize = MaxManifestBytes };
    }

    RegistryClient(RegistryClient parent, Func<string, RegistryCredentials?>? credentials)
    {
        Options = parent.Options with { Credentials = credentials };
        _resolved = parent._resolved;
        _credentials = credentials;
        _http = parent._http;
        _ownsHttp = false;
    }

    /// <summary>The settings this client follows.</summary>
    public RegistryOptions Options { get; }

    /// <summary>
    /// A client with the same settings and connections as this one, answering registries with
    /// <paramref name="credentials"/> (none when null) and caching tokens of its own: what one
    /// tenant's pull uses so that it neither sees another tenant's tokens nor leaves its own
    /// behind. It uses this client's <see cref="HttpClient"/>, so this client must outlive it;
    /// disposing it disposes nothing shared.
    /// </summary>
    public RegistryClient WithCredentials(Func<string, RegistryCredentials?>? credentials) => new(this, credentials);

    /// <summary>
    /// The handler a client makes for itself: the system's certificate validation, except that a
    /// host with its own authorities in <see cref="RegistryOptions.TrustedCertificateAuthorities"/>
    /// also accepts a certificate that chains to one of them, for a server-authentication use, and
    /// names the host. For a host that wants a handler of its own (a proxy, a different pool), to
    /// pass in an <see cref="HttpClient"/>.
    /// </summary>
    public static SocketsHttpHandler CreateHttpHandler(RegistryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CreateHandler(options.Resolve());
    }

    static SocketsHttpHandler CreateHandler(RegistryOptions.Resolved resolved)
    {
        // No cookies: the clients of several tenants share this handler (WithCredentials), and a
        // session cookie one's request was answered with must not go out with another's.
        var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None, UseCookies = false };
        if (resolved.Roots.Count > 0)
        {
            Dictionary<string, X509Certificate2Collection> roots = resolved.Roots;
            handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
                ValidateServerCertificate(roots, (sender as SslStream)?.TargetHostName, certificate, chain, errors);
        }
        return handler;
    }

    /// <summary>
    /// The system's verdict; or, for a host with its own authorities and a certificate whose only
    /// fault is a chain the system does not trust, a chain built on those authorities alone.
    /// A name mismatch, or a missing certificate, is never forgiven.
    /// </summary>
    internal static bool ValidateServerCertificate(IReadOnlyDictionary<string, X509Certificate2Collection> roots, string? host,
        X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if (certificate is null || host is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
        if (!roots.TryGetValue(RegistryOptions.HostName(host), out X509Certificate2Collection? trusted)) return false;
        X509Certificate2 leaf = certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        try
        {
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            custom.ChainPolicy.CustomTrustStore.AddRange(trusted);
            custom.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
            if (chain is not null)
                foreach (X509ChainElement e in chain.ChainElements)
                    if (!ReferenceEquals(e.Certificate, leaf)) custom.ChainPolicy.ExtraStore.Add(e.Certificate);
            return custom.Build(leaf);
        }
        finally
        {
            if (!ReferenceEquals(leaf, certificate)) leaf.Dispose();
        }
    }

    /// <summary>Where requests for an image go: scheme, host, the repository as that host names it, and whose credentials it is asked with.</summary>
    internal readonly record struct Endpoint(string Scheme, string Authority, string Repository, string CredentialsFor)
    {
        public string AuthKey => Authority + "/" + Repository;

        public string Url(string path) => $"{Scheme}://{Authority}/v2/{Repository}/{path}";
    }

    internal Endpoint Resolve(ImageReference image)
    {
        string registry = RegistryOptions.NormalizeRegistry(image.Registry);
        string authority, repository, credentialsFor;
        if (_resolved.Mirrors.TryGetValue(registry, out RegistryMirror? mirror))
        {
            authority = mirror.Host;
            repository = mirror.PathPrefix is null ? image.Repository : mirror.PathPrefix + "/" + image.Repository;
            credentialsFor = mirror.Host;
        }
        else
        {
            authority = image.ApiHost.ToLowerInvariant();
            repository = image.Repository;
            credentialsFor = image.Registry;
        }
        string scheme = _resolved.Insecure.Contains(authority) ? Uri.UriSchemeHttp : Uri.UriSchemeHttps;
        return new Endpoint(scheme, authority, repository, credentialsFor);
    }

    /// <summary>
    /// Drops the Basic headers and bearer tokens this client cached for <paramref name="registry"/>
    /// (a registry name or the host a request went to; for a mirrored registry, its mirror's
    /// too): the next request asks the credentials callback, and the token service, again.
    /// </summary>
    public void ForgetAuthentication(string registry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registry);
        HashSet<string> hosts = AuthoritiesOf(registry);
        lock (_authLock)
        {
            foreach (string key in _auth.Keys.Where(k => hosts.Contains(k[..k.IndexOf('/', StringComparison.Ordinal)])).ToList())
                _auth.Remove(key);
        }
    }

    /// <summary>Drops what this client cached for one repository of <paramref name="registry"/> (<c>library/redis</c>).</summary>
    public void ForgetAuthentication(string registry, string repository)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        string repo = repository.Trim('/');
        HashSet<string> keys = [.. AuthoritiesOf(registry).Select(h => h + "/" + repo)];
        string normalized = RegistryOptions.NormalizeRegistry(registry);
        if (normalized == ImageReference.DockerHub && !repo.Contains('/', StringComparison.Ordinal)) keys.UnionWith(AuthoritiesOf(registry).Select(h => h + "/library/" + repo));
        if (_resolved.Mirrors.TryGetValue(normalized, out RegistryMirror? mirror) && mirror.PathPrefix is not null)
        {
            keys.Add(mirror.Host + "/" + mirror.PathPrefix + "/" + repo);
            if (normalized == ImageReference.DockerHub && !repo.Contains('/', StringComparison.Ordinal)) keys.Add(mirror.Host + "/" + mirror.PathPrefix + "/library/" + repo);
        }
        lock (_authLock)
            foreach (string key in keys) _auth.Remove(key);
    }

    /// <summary>Drops everything this client cached.</summary>
    public void ForgetAuthentication()
    {
        lock (_authLock) _auth.Clear();
    }

    HashSet<string> AuthoritiesOf(string registry)
    {
        string h = registry.Trim().ToLowerInvariant();
        string normalized = RegistryOptions.NormalizeRegistry(h);
        var hosts = new HashSet<string>(StringComparer.Ordinal) { h };
        if (normalized == ImageReference.DockerHub) hosts.Add("registry-1.docker.io");
        if (_resolved.Mirrors.TryGetValue(normalized, out RegistryMirror? mirror)) hosts.Add(mirror.Host);
        return hosts;
    }

    /// <summary>Fetches the manifest <paramref name="reference"/> names (a tag or a digest): its bytes, media type and digest.</summary>
    public async Task<(byte[] Body, string MediaType, string Digest)> GetManifestAsync(ImageReference image, string reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        Endpoint endpoint = Resolve(image);
        Uri uri = new(endpoint.Url($"manifests/{reference}"));
        using HttpResponseMessage response = await SendAsync(image, endpoint, () =>
        {
            var m = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (string t in ManifestMediaTypes) m.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(t));
            return m;
        }, cancellationToken, bufferAs: $"{image.Registry}/{image.Repository}: a manifest").ConfigureAwait(false);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));
        if (ImageReference.IsDigest(reference) && reference != digest)
            throw new ImagePullException($"{image.Registry}/{image.Repository}@{reference}: the registry sent a manifest whose digest is {digest}");
        string mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Length == 0 || mediaType == "application/json")
            mediaType = JsonNode.Parse(body)?["mediaType"]?.GetValue<string>() ?? mediaType;
        return (body, mediaType, digest);
    }

    /// <summary>
    /// The digest the registry names for <paramref name="reference"/>, asked without the manifest's body
    /// (<c>HEAD</c>, which Docker Hub does not count as a pull), with this client's credentials: a
    /// registry that refuses them refuses this as it would the manifest. Null when the answer names
    /// no digest (<c>Docker-Content-Digest</c>), and the manifest has to be fetched to know it.
    /// </summary>
    public async Task<string?> GetManifestDigestAsync(ImageReference image, string reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        Endpoint endpoint = Resolve(image);
        Uri uri = new(endpoint.Url($"manifests/{reference}"));
        using HttpResponseMessage response = await SendAsync(image, endpoint, () =>
        {
            var m = new HttpRequestMessage(HttpMethod.Head, uri);
            foreach (string t in ManifestMediaTypes) m.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(t));
            return m;
        }, cancellationToken).ConfigureAwait(false);
        return response.Headers.TryGetValues("Docker-Content-Digest", out IEnumerable<string>? values)
            && values.FirstOrDefault()?.Trim() is { } digest && ImageReference.IsDigest(digest) ? digest : null;
    }

    /// <summary>Where this client asks for <paramref name="image"/>: the registry's own host, or its mirror and path, and the repository there.</summary>
    internal string SourceOf(ImageReference image) => Resolve(image).AuthKey;

    /// <summary>Downloads blob <paramref name="digest"/> into <paramref name="destination"/>, checking its digest; returns its length.</summary>
    /// <param name="image">The image whose repository holds the blob.</param>
    /// <param name="digest">The blob's digest.</param>
    /// <param name="destination">Where its bytes go.</param>
    /// <param name="progress">Bytes received so far.</param>
    /// <param name="cancellationToken">Cancels the download.</param>
    /// <param name="maxBytes">The most bytes taken (the size the manifest declared): a registry that sends more is refused as it does, not when the disk is full.</param>
    public async Task<long> DownloadBlobAsync(ImageReference image, string digest, Stream destination, IProgress<long>? progress = null, CancellationToken cancellationToken = default, long maxBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!ImageReference.IsDigest(digest)) throw new ImagePullException($"'{digest}' is not a sha256 digest");
        Endpoint endpoint = Resolve(image);
        Uri uri = new(endpoint.Url($"blobs/{digest}"));
        using HttpResponseMessage response = await SendAsync(image, endpoint, () => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await CopyVerifiedAsync(body, destination, digest, $"{image.Registry}/{image.Repository}@{digest}", progress, cancellationToken, maxBytes).ConfigureAwait(false);
    }

    /// <summary>The largest manifest, index or token answer taken (the distribution spec's manifests are at most 4 MiB).</summary>
    public const int MaxManifestBytes = 4 << 20;

    // Of a small answer's body: HttpClient's own timeout ends once its headers are read.
    static readonly TimeSpan SmallBodyTimeout = TimeSpan.FromMinutes(5);

    /// <summary>A response body of at most <paramref name="max"/> bytes, refused as soon as it is longer (or takes minutes).</summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int max, string what, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > max)
            throw new ImagePullException($"{what} of {declared} bytes is larger than {max}");
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SmallBodyTimeout);
        try
        {
            await using Stream body = await content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[1 << 16];
            for (int n; (n = await body.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0;)
            {
                if (buffer.Length + n > max) throw new ImagePullException($"{what} is larger than {max} bytes");
                buffer.Write(chunk, 0, n);
            }
            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ImagePullException($"{what} was not received within {SmallBodyTimeout.TotalMinutes:0} minutes");
        }
    }

    internal static async Task<long> CopyVerifiedAsync(Stream body, Stream destination, string digest, string what, IProgress<long>? progress, CancellationToken cancellationToken, long maxBytes = long.MaxValue)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 16];
        long total = 0;
        for (int n; (n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0;)
        {
            if (n > maxBytes - total) throw new ImagePullException($"{what}: more bytes than the {maxBytes} its manifest declared");
            hash.AppendData(buffer, 0, n);
            await destination.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
            total += n;
            progress?.Report(total);
        }
        string got = "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        if (got != digest) throw new ImagePullException($"{what}: the bytes received hash to {got}");
        return total;
    }

    /// <summary>
    /// Sends a request, authenticating when challenged and trying again when the connection fails. The
    /// answer's body is not read: HttpClient would buffer all of it, whatever its length. With
    /// <paramref name="bufferAs"/> (what to call it in an error) it is, up to <see cref="MaxManifestBytes"/>.
    /// </summary>
    async Task<HttpResponseMessage> SendAsync(ImageReference image, Endpoint endpoint, Func<HttpRequestMessage> make, CancellationToken ct, string? bufferAs = null)
    {
        string key = endpoint.AuthKey;
        for (int attempt = 0; ; attempt++)
        {
            using HttpRequestMessage request = make();
            AuthenticationHeaderValue? cached;
            lock (_authLock) _auth.TryGetValue(key, out cached);
            if (cached is null && _credentials?.Invoke(endpoint.CredentialsFor) is { BearerToken: { } staticToken })
            {
                // A static token is sent from the first request: there is no challenge to wait for.
                cached = new AuthenticationHeaderValue("Bearer", staticToken);
                lock (_authLock) _auth[key] = cached;
            }
            if (cached is not null) request.Headers.Authorization = cached;
            HttpResponseMessage? response = null;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (bufferAs is not null && response.IsSuccessStatusCode)
                {
                    var read = new ByteArrayContent(await ReadBoundedAsync(response.Content, MaxManifestBytes, bufferAs, ct).ConfigureAwait(false));
                    read.Headers.ContentType = response.Content.Headers.ContentType;
                    response.Content = read;
                }
            }
            catch (Exception e) when (attempt < 2 && e is (HttpRequestException or IOException) && !IsUntrustedCertificate(e))
            {
                response?.Dispose();
                await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                AuthenticationHeaderValue? challenge = response.Headers.WwwAuthenticate.FirstOrDefault();
                response.Dispose();
                AuthenticationHeaderValue auth = await AuthenticateAsync(image, endpoint, challenge, ct).ConfigureAwait(false);
                lock (_authLock) _auth[key] = auth;
                continue;
            }
            if ((int)response.StatusCode >= 500 && attempt < 2)
            {
                response.Dispose();
                await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                string detail = "";
                try { detail = Encoding.UTF8.GetString(await ReadBoundedAsync(response.Content, 64 * 1024, "an error answer", ct).ConfigureAwait(false)).Trim(); }
                catch (Exception e) when (e is HttpRequestException or ImagePullException or IOException) { }
                if (detail.Length > 300) detail = detail[..300];
                HttpStatusCode status = response.StatusCode;
                response.Dispose();
                throw new ImagePullException($"{request.RequestUri}: {(int)status} {status}{(detail.Length > 0 ? ": " + detail : "")}");
            }
            return response;
        }
    }

    /// <summary>A TLS certificate the client refused: asking again changes nothing.</summary>
    static bool IsUntrustedCertificate(Exception e)
    {
        for (Exception? inner = e; inner is not null; inner = inner.InnerException)
            if (inner is AuthenticationException) return true;
        return false;
    }

    async Task<AuthenticationHeaderValue> AuthenticateAsync(ImageReference image, Endpoint endpoint, AuthenticationHeaderValue? challenge, CancellationToken ct)
    {
        RegistryCredentials? creds = _credentials?.Invoke(endpoint.CredentialsFor);
        if (creds is { IsBearerToken: true }) throw new ImagePullException($"{image}: {endpoint.Authority} refused the bearer token");
        if (challenge is null) throw new ImagePullException($"{image}: the registry refused the request and named no way to authenticate");
        if (challenge.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            if (creds is null) throw new ImagePullException($"{image}: the registry asks for a user name and password, and none was given");
            return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Username}:{creds.Password}")));
        }
        if (!challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new ImagePullException($"{image}: the registry asks for '{challenge.Scheme}' authentication, which is not supported");
        Dictionary<string, string> p = ParseChallenge(challenge.Parameter ?? "");
        if (!p.TryGetValue("realm", out string? realm) || !Uri.TryCreate(realm, UriKind.Absolute, out Uri? realmUri)
            || !(realmUri.Scheme == Uri.UriSchemeHttps || realmUri.Scheme == Uri.UriSchemeHttp && _resolved.Insecure.Contains(realmUri.Authority.ToLowerInvariant())))
            throw new ImagePullException($"{image}: the registry's token realm is not an https URL (nor an http one on a host listed as insecure)");
        var query = new StringBuilder();
        if (p.TryGetValue("service", out string? service)) query.Append("service=").Append(Uri.EscapeDataString(service));
        string scope = $"repository:{endpoint.Repository}:pull";
        query.Append(query.Length > 0 ? "&" : "").Append("scope=").Append(Uri.EscapeDataString(scope));
        var builder = new UriBuilder(realmUri) { Query = query.ToString() };
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        if (creds is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Username}:{creds.Password}")));
        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ImagePullException($"{image}: the token service answered {(int)response.StatusCode} {response.StatusCode}");
        using JsonDocument doc = JsonDocument.Parse(await ReadBoundedAsync(response.Content, MaxManifestBytes, $"{image}: the token service's answer", ct).ConfigureAwait(false));
        string? token = doc.RootElement.TryGetProperty("token", out JsonElement t) ? t.GetString()
            : doc.RootElement.TryGetProperty("access_token", out JsonElement at) ? at.GetString() : null;
        if (string.IsNullOrEmpty(token)) throw new ImagePullException($"{image}: the token service sent no token");
        return new AuthenticationHeaderValue("Bearer", token);
    }

    internal static Dictionary<string, string> ParseChallenge(string s)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && (s[i] == ',' || s[i] == ' ')) i++;
            int eq = s.IndexOf('=', i);
            if (eq < 0) break;
            string name = s[i..eq].Trim();
            i = eq + 1;
            string value;
            if (i < s.Length && s[i] == '"')
            {
                int end = s.IndexOf('"', i + 1);
                if (end < 0) end = s.Length;
                value = s[(i + 1)..end];
                i = end + 1;
            }
            else
            {
                int end = s.IndexOf(',', i);
                if (end < 0) end = s.Length;
                value = s[i..end].Trim();
                i = end;
            }
            result[name] = value;
        }
        return result;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
