using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Computerwelt.Containers;

/// <summary>A user name and password (or token) for a registry, sent only to its token service or as Basic auth.</summary>
public sealed record RegistryCredentials(string Username, string Password);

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
/// realm, or as Basic auth to a registry that asks for it.
/// </summary>
/// <remarks>
/// This runs in the host, with the host's network: a pull is the host's decision, made
/// before a container runs. Nothing in a guest can reach it. Every blob is checked against
/// its digest as it is written; a mismatch is an <see cref="ImagePullException"/> and
/// nothing is kept.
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
    readonly Dictionary<string, AuthenticationHeaderValue> _auth = new(StringComparer.Ordinal);
    readonly Lock _authLock = new();

    /// <summary>
    /// A client over <paramref name="http"/> (one of its own when null).
    /// <paramref name="credentials"/> is asked per registry name (<c>docker.io</c>, <c>ghcr.io</c>).
    /// </summary>
    public RegistryClient(HttpClient? http = null, Func<string, RegistryCredentials?>? credentials = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        _credentials = credentials;
    }

    /// <summary>Fetches the manifest <paramref name="reference"/> names (a tag or a digest): its bytes, media type and digest.</summary>
    public async Task<(byte[] Body, string MediaType, string Digest)> GetManifestAsync(ImageReference image, string reference, CancellationToken cancellationToken = default)
    {
        Uri uri = new($"https://{image.ApiHost}/v2/{image.Repository}/manifests/{reference}");
        using HttpResponseMessage response = await SendAsync(image, () =>
        {
            var m = new HttpRequestMessage(HttpMethod.Get, uri);
            foreach (string t in ManifestMediaTypes) m.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(t));
            return m;
        }, cancellationToken).ConfigureAwait(false);
        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));
        if (ImageReference.IsDigest(reference) && reference != digest)
            throw new ImagePullException($"{image.Registry}/{image.Repository}@{reference}: the registry sent a manifest whose digest is {digest}");
        string mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Length == 0 || mediaType == "application/json")
            mediaType = JsonNode.Parse(body)?["mediaType"]?.GetValue<string>() ?? mediaType;
        return (body, mediaType, digest);
    }

    /// <summary>Downloads blob <paramref name="digest"/> into <paramref name="destination"/>, checking its digest; returns its length.</summary>
    public async Task<long> DownloadBlobAsync(ImageReference image, string digest, Stream destination, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!ImageReference.IsDigest(digest)) throw new ImagePullException($"'{digest}' is not a sha256 digest");
        Uri uri = new($"https://{image.ApiHost}/v2/{image.Repository}/blobs/{digest}");
        using HttpResponseMessage response = await SendAsync(image, () => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await CopyVerifiedAsync(body, destination, digest, $"{image.Registry}/{image.Repository}@{digest}", progress, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<long> CopyVerifiedAsync(Stream body, Stream destination, string digest, string what, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 16];
        long total = 0;
        for (int n; (n = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0;)
        {
            hash.AppendData(buffer, 0, n);
            await destination.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
            total += n;
            progress?.Report(total);
        }
        string got = "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        if (got != digest) throw new ImagePullException($"{what}: the bytes received hash to {got}");
        return total;
    }

    async Task<HttpResponseMessage> SendAsync(ImageReference image, Func<HttpRequestMessage> make, CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        string key = image.ApiHost + "/" + image.Repository;
        for (int attempt = 0; ; attempt++)
        {
            using HttpRequestMessage request = make();
            lock (_authLock)
                if (_auth.TryGetValue(key, out AuthenticationHeaderValue? a)) request.Headers.Authorization = a;
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (attempt < 2)
            {
                _ = e;
                await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                AuthenticationHeaderValue? challenge = response.Headers.WwwAuthenticate.FirstOrDefault();
                response.Dispose();
                AuthenticationHeaderValue auth = await AuthenticateAsync(image, challenge, ct).ConfigureAwait(false);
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
                try { detail = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim(); }
                catch (HttpRequestException) { }
                if (detail.Length > 300) detail = detail[..300];
                HttpStatusCode status = response.StatusCode;
                response.Dispose();
                throw new ImagePullException($"{request.RequestUri}: {(int)status} {status}{(detail.Length > 0 ? ": " + detail : "")}");
            }
            return response;
        }
    }

    async Task<AuthenticationHeaderValue> AuthenticateAsync(ImageReference image, AuthenticationHeaderValue? challenge, CancellationToken ct)
    {
        RegistryCredentials? creds = _credentials?.Invoke(image.Registry);
        if (challenge is null) throw new ImagePullException($"{image}: the registry refused the request and named no way to authenticate");
        if (challenge.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            if (creds is null) throw new ImagePullException($"{image}: the registry asks for a user name and password, and none was given");
            return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Username}:{creds.Password}")));
        }
        if (!challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            throw new ImagePullException($"{image}: the registry asks for '{challenge.Scheme}' authentication, which is not supported");
        Dictionary<string, string> p = ParseChallenge(challenge.Parameter ?? "");
        if (!p.TryGetValue("realm", out string? realm) || !Uri.TryCreate(realm, UriKind.Absolute, out Uri? realmUri) || realmUri.Scheme != Uri.UriSchemeHttps)
            throw new ImagePullException($"{image}: the registry's token realm is not an https URL");
        var query = new StringBuilder();
        if (p.TryGetValue("service", out string? service)) query.Append("service=").Append(Uri.EscapeDataString(service));
        string scope = $"repository:{image.Repository}:pull";
        query.Append(query.Length > 0 ? "&" : "").Append("scope=").Append(Uri.EscapeDataString(scope));
        var builder = new UriBuilder(realmUri) { Query = query.ToString() };
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        if (creds is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{creds.Username}:{creds.Password}")));
        using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ImagePullException($"{image}: the token service answered {(int)response.StatusCode} {response.StatusCode}");
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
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
