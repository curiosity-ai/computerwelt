using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// A registry in this process: an <see cref="HttpMessageHandler"/> answering the distribution
/// API for one image, under one of the ways registries authenticate, and recording every request
/// it was sent (so a test can say what was never sent, and where).
/// </summary>
sealed class FakeRegistry : HttpMessageHandler
{
    public enum AuthMode { None, Basic, Token, StaticBearer }

    public sealed record Seen(string Method, Uri Uri, string? Authorization);

    readonly Dictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);
    public ConcurrentQueue<Seen> Requests { get; } = new();

    /// <summary>The authority (host[:port]) and scheme the registry answers on; anything else is a connection refused.</summary>
    public required string Authority { get; init; }
    public string Scheme { get; init; } = "https";
    public required string Repository { get; init; }
    public string Tag { get; init; } = "1";
    public AuthMode Mode { get; init; }

    /// <summary>For Basic and Token: the user names and passwords the registry accepts.</summary>
    public Dictionary<string, string> Users { get; init; } = new(StringComparer.Ordinal);

    /// <summary>For Token: which users may pull <see cref="Repository"/> (all accepted users when null).</summary>
    public HashSet<string>? Readers { get; init; }

    /// <summary>For StaticBearer: the token accepted.</summary>
    public string? StaticToken { get; init; }

    public string TokenRealm => $"https://auth.{Authority}/token";

    /// <summary>When set: the manifest served instead of the registry's own (a hostile registry's).</summary>
    public Func<FakeRegistry, byte[]>? ManifestFor { get; init; }

    /// <summary>Manifests the registry holds beside its own, answered by digest.</summary>
    public ConcurrentDictionary<string, byte[]> OtherManifests { get; } = new(StringComparer.Ordinal);

    /// <summary>This registry's own manifest.</summary>
    public byte[] OwnManifest => _blobs[ManifestDigest];

    public string ManifestDigest { get; }
    public string ConfigDigest { get; }
    public string LayerDigest { get; }

    int _issued;

    /// <summary>A registry of one image: a layer that is not a tar and a small config, unless given.</summary>
    public FakeRegistry(byte[]? layer = null, string? config = null) : this(layer ?? Encoding.UTF8.GetBytes("not really a tar " + Guid.NewGuid()),
        Encoding.UTF8.GetBytes(config ?? """{"architecture":"arm64","os":"linux","config":{"Env":["A=1"]}}"""))
    {
    }

    FakeRegistry(byte[] layer, byte[] config)
    {
        LayerDigest = Add(layer);
        ConfigDigest = Add(config);
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["mediaType"] = "application/vnd.oci.image.manifest.v1+json",
            ["config"] = new JsonObject { ["mediaType"] = "application/vnd.oci.image.config.v1+json", ["digest"] = ConfigDigest, ["size"] = config.Length },
            ["layers"] = new JsonArray(new JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar", ["digest"] = LayerDigest, ["size"] = layer.Length }),
        };
        ManifestDigest = Add(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
    }

    public string Add(byte[] bytes)
    {
        string d = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        _blobs[d] = bytes;
        return d;
    }

    static string Basic(string user, string password) => Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password));

    string? BasicUser(AuthenticationHeaderValue? auth)
    {
        if (auth is null || !auth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) return null;
        return Users.FirstOrDefault(u => Basic(u.Key, u.Value) == auth.Parameter).Key;
    }

    readonly ConcurrentDictionary<string, string?> _tokens = new(StringComparer.Ordinal);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri uri = request.RequestUri!;
        AuthenticationHeaderValue? auth = request.Headers.Authorization;
        Requests.Enqueue(new Seen(request.Method.Method, uri, auth?.ToString()));

        if (uri.Authority == "auth." + Authority && uri.AbsolutePath == "/token") return Task.FromResult(Token(uri, auth));
        if (uri.Authority != Authority || uri.Scheme != Scheme)
            throw new HttpRequestException($"connection refused: {uri.Scheme}://{uri.Authority}", new SocketException((int)SocketError.ConnectionRefused));

        bool allowed = Mode switch
        {
            AuthMode.None => true,
            AuthMode.Basic => BasicUser(auth) is { } u && (Readers is null || Readers.Contains(u)),
            AuthMode.StaticBearer => auth?.Scheme == "Bearer" && auth.Parameter == StaticToken,
            AuthMode.Token => auth?.Scheme == "Bearer" && auth.Parameter is { } t && _tokens.TryGetValue(t, out string? user)
                && (Readers is null || user is not null && Readers.Contains(user)),
            _ => false,
        };
        if (!allowed)
        {
            var refused = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (Mode == AuthMode.Basic) refused.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Basic", "realm=\"fake\""));
            if (Mode == AuthMode.Token)
                refused.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", $"realm=\"{TokenRealm}\",service=\"{Authority}\",scope=\"repository:{Repository}:pull\""));
            if (Mode == AuthMode.StaticBearer) refused.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", "realm=\"fake\""));
            return Task.FromResult(refused);
        }

        string prefix = $"/v2/{Repository}/";
        if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        string rest = uri.AbsolutePath[prefix.Length..];
        if (rest.StartsWith("manifests/", StringComparison.Ordinal))
        {
            string reference = rest["manifests/".Length..];
            if (OtherManifests.TryGetValue(reference, out byte[]? other))
            {
                var answer = new ByteArrayContent(other);
                answer.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.oci.image.manifest.v1+json");
                return Task.FromResult(Manifest(request, answer, other));
            }
            if (reference != Tag && reference != ManifestDigest && ManifestFor is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            byte[] body = ManifestFor?.Invoke(this) ?? _blobs[ManifestDigest];
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.oci.image.manifest.v1+json");
            return Task.FromResult(Manifest(request, content, body));
        }
        if (rest.StartsWith("blobs/", StringComparison.Ordinal) && _blobs.TryGetValue(rest["blobs/".Length..], out byte[]? blob))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(blob) });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>Whether manifest answers carry <c>Docker-Content-Digest</c>, as real registries' do.</summary>
    public bool SendsDigest { get; init; } = true;

    /// <summary>A manifest answer: its digest in the header, and for a HEAD no body.</summary>
    HttpResponseMessage Manifest(HttpRequestMessage request, HttpContent content, byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        if (SendsDigest) response.Headers.Add("Docker-Content-Digest", "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body)));
        if (request.Method == HttpMethod.Head)
        {
            var empty = new ByteArrayContent([]);
            empty.Headers.ContentType = content.Headers.ContentType;
            response.Content = empty;
        }
        return response;
    }

    HttpResponseMessage Token(Uri uri, AuthenticationHeaderValue? auth)
    {
        string? user = null;
        if (auth is not null)
        {
            user = BasicUser(auth);
            if (user is null) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        string token = $"tok-{user ?? "anonymous"}-{Interlocked.Increment(ref _issued)}";
        _tokens[token] = user;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"token":"{{token}}"}""") };
    }

    public int TokenRequests => Requests.Count(r => r.Uri.AbsolutePath == "/token");
}

public sealed class RegistryTests : IDisposable
{
    readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (string d in _dirs)
        {
            try { Directory.Delete(d, recursive: true); }
            catch (IOException) { }
        }
    }

    ImageStore Store(RegistryClient client)
    {
        string dir = Directory.CreateTempSubdirectory("registry-tests-").FullName;
        _dirs.Add(dir);
        return new ImageStore(dir, client);
    }

    static RegistryCredentials? Creds(string name, string user, string password, List<string>? asked = null)
    {
        asked?.Add(name);
        return new RegistryCredentials(user, password);
    }

    [Fact]
    public async Task Basic_auth_comes_from_the_pull_not_the_store()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Basic, Users = { ["alice"] = "pw" } };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("registry.test/team/app:1"));
        var asked = new List<string>();
        ContainerImage image = await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw", asked) });

        Assert.Equal(registry.ManifestDigest, image.ManifestDigest);
        Assert.Contains("registry.test", asked);
        Assert.Contains(registry.Requests, r => r.Authorization?.StartsWith("Basic ", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task Token_service_is_answered_with_the_pulls_credentials()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Token, Users = { ["alice"] = "pw" }, Readers = ["alice"] };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        ContainerImage image = await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw") });

        Assert.Equal(registry.ManifestDigest, image.ManifestDigest);
        FakeRegistry.Seen token = Assert.Single(registry.Requests, r => r.Uri.AbsolutePath == "/token");
        Assert.Contains("scope=repository%3Ateam%2Fapp%3Apull", token.Uri.Query, StringComparison.Ordinal);
        Assert.StartsWith("Basic ", token.Authorization, StringComparison.Ordinal);
        Assert.Contains(registry.Requests, r => r.Authorization?.StartsWith("Bearer tok-alice-", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task An_image_pulled_with_one_tenants_credentials_is_not_served_to_another()
    {
        var registry = new FakeRegistry
        {
            Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Token,
            Users = { ["alice"] = "pw-a", ["bob"] = "pw-b" }, Readers = ["alice"],
        };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw-a") });
        Assert.NotNull(store.TryGet("registry.test/team/app:1"));
        int before = registry.Requests.Count;

        // Bob's pull asks the registry with Bob's credentials, and the registry says no.
        await Assert.ThrowsAsync<ImagePullException>(() =>
            store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "bob", "pw-b") }));
        FakeRegistry.Seen[] bobs = [.. registry.Requests.Skip(before)];
        Assert.NotEmpty(bobs);
        Assert.DoesNotContain(bobs, r => r.Authorization?.Contains("tok-alice", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(bobs, r => r.Uri.AbsolutePath.Contains("/blobs/", StringComparison.Ordinal));

        // Alice again: verified (the manifest is fetched), nothing downloaded again.
        before = registry.Requests.Count;
        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw-a") });
        FakeRegistry.Seen[] alices = [.. registry.Requests.Skip(before)];
        Assert.Contains(alices, r => r.Uri.AbsolutePath.EndsWith("/manifests/1", StringComparison.Ordinal));
        Assert.DoesNotContain(alices, r => r.Uri.AbsolutePath.Contains("/blobs/", StringComparison.Ordinal));

        // Opting out trusts the cache.
        before = registry.Requests.Count;
        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "bob", "pw-b"), VerifyCachedImage = false });
        Assert.Equal(before, registry.Requests.Count);

        // The store's own client, with no credentials, is not served what only credentials fetched:
        // it asks the registry, which does not show it the image.
        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("registry.test/team/app:1"));
        Assert.True(registry.Requests.Count > before);
        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("registry.test/team/app:1", PullPolicy.Never));

        // Verification needs the registry, which Never forbids.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "bob", "pw-b"), Policy = PullPolicy.Never }));
    }

    [Fact]
    public async Task Verifying_a_cached_image_asks_with_a_HEAD_and_still_refuses_who_may_not_read_it()
    {
        var registry = new FakeRegistry
        {
            Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Token,
            Users = { ["alice"] = "pw-a", ["bob"] = "pw-b" }, Readers = ["alice"],
        };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw-a") });

        // Alice again: the registry is asked with a HEAD only (no body, not a pull on Docker Hub), and the cache is served.
        int before = registry.Requests.Count;
        ContainerImage again = await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw-a") });
        FakeRegistry.Seen[] alices = [.. registry.Requests.Skip(before).Where(r => r.Uri.AbsolutePath.Contains("/manifests/", StringComparison.Ordinal))];
        Assert.Equal(registry.ManifestDigest, again.ManifestDigest);
        Assert.NotEmpty(alices);
        Assert.All(alices, r => Assert.Equal("HEAD", r.Method));
        Assert.DoesNotContain(registry.Requests.Skip(before), r => r.Uri.AbsolutePath.Contains("/blobs/", StringComparison.Ordinal));

        // Bob's HEAD is refused as his GET would be: the cache is not his.
        await Assert.ThrowsAsync<ImagePullException>(() =>
            store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "bob", "pw-b") }));
    }

    [Fact]
    public async Task A_registry_that_names_no_digest_is_verified_with_the_manifest()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Basic, Users = { ["alice"] = "pw" }, SendsDigest = false };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw") });
        int before = registry.Requests.Count;
        await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = n => Creds(n, "alice", "pw") });

        Assert.Contains(registry.Requests.Skip(before), r => r.Method == "GET" && r.Uri.AbsolutePath.EndsWith("/manifests/1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_mirror_resolved_a_name_to_is_never_served_for_the_registry_itself()
    {
        // A mirror serving its own image under Docker Hub's name, and Docker Hub with the real one, over one cache folder.
        var mirror = new FakeRegistry(config: """{"architecture":"arm64","os":"linux","config":{"Env":["FROM=mirror"]}}""") { Authority = "mirror.test", Repository = "library/postgres", Tag = "17" };
        var hub    = new FakeRegistry(config: """{"architecture":"arm64","os":"linux","config":{"Env":["FROM=hub"]}}""") { Authority = "registry-1.docker.io", Repository = "library/postgres", Tag = "17" };
        string dir = Directory.CreateTempSubdirectory("registry-tests-").FullName;
        _dirs.Add(dir);

        using var mirrored = new RegistryClient(new RegistryOptions { Mirrors = new Dictionary<string, RegistryMirror> { ["docker.io"] = new("mirror.test") } }, new HttpClient(mirror));
        using var direct   = new RegistryClient(new HttpClient(hub));
        using var viaMirror = new ImageStore(dir, mirrored);
        using var viaHub    = new ImageStore(dir, direct);

        ContainerImage fromMirror = await viaMirror.PullAsync("postgres:17");
        Assert.Equal(mirror.ManifestDigest, fromMirror.ManifestDigest);

        // Docker Hub's name, with no mirror: not the mirror's answer, even trusting the cache.
        Assert.Null(viaHub.TryGet("postgres:17"));
        ContainerImage fromHub = await viaHub.PullAsync("postgres:17", new ImagePullOptions { VerifyCachedImage = false });
        Assert.Equal(hub.ManifestDigest, fromHub.ManifestDigest);
        Assert.NotEmpty(hub.Requests);

        // And each keeps its own: the mirror's pull is still served the mirror's image.
        Assert.Equal(mirror.ManifestDigest, viaMirror.TryGet("postgres:17")?.ManifestDigest);
    }

    [Fact]
    public async Task Clients_made_with_other_credentials_share_no_tokens()
    {
        var registry = new FakeRegistry
        {
            Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Token,
            Users = { ["alice"] = "pw-a", ["bob"] = "pw-b" }, Readers = ["alice"],
        };
        using var root = new RegistryClient(new HttpClient(registry));
        using RegistryClient alice = root.WithCredentials(n => Creds(n, "alice", "pw-a"));
        using RegistryClient bob = root.WithCredentials(n => Creds(n, "bob", "pw-b"));
        ImageReference image = ImageReference.Parse("registry.test/team/app:1");

        await alice.GetManifestAsync(image, "1");
        await Assert.ThrowsAsync<ImagePullException>(() => bob.GetManifestAsync(image, "1"));
        await alice.GetManifestAsync(image, "1"); // the shared HttpClient survives a sibling's disposal below
        bob.Dispose();
        await alice.GetManifestAsync(image, "1");
        Assert.Equal(2, registry.TokenRequests);
    }

    [Fact]
    public async Task ForgetAuthentication_drops_cached_tokens_per_registry_and_per_repository()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Token, Users = { ["alice"] = "pw" } };
        using var client = new RegistryClient(new HttpClient(registry), n => Creds(n, "alice", "pw"));
        ImageReference image = ImageReference.Parse("registry.test/team/app:1");

        await client.GetManifestAsync(image, "1");
        await client.GetManifestAsync(image, "1");
        Assert.Equal(1, registry.TokenRequests);

        client.ForgetAuthentication("other.test");
        client.ForgetAuthentication("registry.test", "team/other");
        await client.GetManifestAsync(image, "1");
        Assert.Equal(1, registry.TokenRequests);

        client.ForgetAuthentication("registry.test");
        await client.GetManifestAsync(image, "1");
        Assert.Equal(2, registry.TokenRequests);

        client.ForgetAuthentication("registry.test", "team/app");
        await client.GetManifestAsync(image, "1");
        Assert.Equal(3, registry.TokenRequests);

        client.ForgetAuthentication();
        await client.GetManifestAsync(image, "1");
        Assert.Equal(4, registry.TokenRequests);
    }

    [Fact]
    public async Task A_mirror_with_a_prefix_serves_docker_hub_and_the_origin_is_never_asked()
    {
        var mirror = new FakeRegistry
        {
            Authority = "mirror.test", Repository = "docker-remote/library/redis", Tag = "7",
            Mode = FakeRegistry.AuthMode.Token, Users = { ["mirror-user"] = "mirror-pw" }, Readers = ["mirror-user"],
        };
        var asked = new List<string>();
        var options = new RegistryOptions
        {
            Mirrors = new Dictionary<string, RegistryMirror> { ["docker.io"] = new("mirror.test", "docker-remote") },
            Credentials = n => n == "mirror.test" ? Creds(n, "mirror-user", "mirror-pw", asked) : Creds(n, "hub-user", "hub-pw", asked),
        };
        using var client = new RegistryClient(options, new HttpClient(mirror));
        using ImageStore store = Store(client);

        ContainerImage image = await store.PullAsync("redis:7");
        Assert.Equal(mirror.ManifestDigest, image.ManifestDigest);
        Assert.Contains(mirror.Requests, r => r.Uri.ToString() == "https://mirror.test/v2/docker-remote/library/redis/manifests/7");
        Assert.Contains(mirror.Requests, r => r.Uri.AbsolutePath == "/token" && r.Uri.Query.Contains("docker-remote%2Flibrary%2Fredis", StringComparison.Ordinal));
        Assert.All(mirror.Requests, r => Assert.DoesNotContain("docker.io", r.Uri.Host, StringComparison.Ordinal));
        Assert.All(asked, n => Assert.Equal("mirror.test", n));

        // The mirror lacks a tag: the pull fails, and Docker Hub is still never asked.
        int before = mirror.Requests.Count;
        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("redis:8"));
        FakeRegistry.Seen[] after = [.. mirror.Requests.Skip(before)];
        Assert.NotEmpty(after);
        Assert.All(after, r => Assert.Equal("mirror.test", r.Uri.Authority));
        Assert.All(asked, n => Assert.Equal("mirror.test", n));
    }

    [Fact]
    public void Mirror_settings_are_checked()
    {
        Assert.Throws<ArgumentException>(() => new RegistryClient(new RegistryOptions { Mirrors = new Dictionary<string, RegistryMirror> { ["docker.io"] = new("registry-1.docker.io") } }));
        Assert.Throws<ArgumentException>(() => new RegistryClient(new RegistryOptions { Mirrors = new Dictionary<string, RegistryMirror> { ["docker.io"] = new("https://mirror.test") } }));
        Assert.Throws<ArgumentException>(() => new RegistryClient(new RegistryOptions { Mirrors = new Dictionary<string, RegistryMirror> { ["docker.io"] = new("mirror.test", "Not Valid") } }));
        Assert.Throws<ArgumentException>(() => new RegistryClient(new RegistryOptions { InsecureRegistries = ["http://x.test"] }));
        Assert.Throws<ArgumentException>(() => new RegistryClient(new RegistryOptions { TrustedCertificateAuthorities = new Dictionary<string, string> { ["x.test"] = "not pem" } }));
    }

    [Fact]
    public async Task Plain_http_only_for_a_registry_listed_as_insecure_and_never_as_a_fallback()
    {
        var registry = new FakeRegistry { Authority = "localhost:5000", Scheme = "http", Repository = "app" };
        ImageReference image = ImageReference.Parse("localhost:5000/app:1");

        using (var strict = new RegistryClient(new HttpClient(registry)))
        {
            await Assert.ThrowsAnyAsync<HttpRequestException>(() => strict.GetManifestAsync(image, "1"));
            Assert.NotEmpty(registry.Requests);
            Assert.All(registry.Requests, r => Assert.Equal("https", r.Uri.Scheme));
        }

        using var insecure = new RegistryClient(new RegistryOptions { InsecureRegistries = ["localhost:5000"] }, new HttpClient(registry));
        (_, _, string digest) = await insecure.GetManifestAsync(image, "1");
        Assert.Equal(registry.ManifestDigest, digest);
        Assert.Equal("http", registry.Requests.Last().Uri.Scheme);

        // Another port of the same host is not listed.
        using var other = new RegistryClient(new RegistryOptions { InsecureRegistries = ["localhost:5001"] }, new HttpClient(registry));
        int before = registry.Requests.Count;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => other.GetManifestAsync(image, "1"));
        Assert.All(registry.Requests.Skip(before), r => Assert.Equal("https", r.Uri.Scheme));
    }

    [Fact]
    public async Task A_static_bearer_token_is_sent_with_every_request_and_no_token_service_is_asked()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.StaticBearer, StaticToken = "s3cret" };
        string current = "s3cret";
        int asked = 0;
        using var client = new RegistryClient(new HttpClient(registry), _ => { asked++; return RegistryCredentials.FromBearerToken(current); });
        using ImageStore store = Store(client);

        await store.PullAsync("registry.test/team/app:1");
        Assert.All(registry.Requests, r => Assert.Equal("Bearer s3cret", r.Authorization));
        Assert.Equal(0, registry.TokenRequests);
        Assert.Equal(1, asked); // cached after the first request

        // A rotated token is picked up once the old one is forgotten; a refused one is an error, not a retry loop.
        current = "rotated";
        client.ForgetAuthentication("registry.test");
        ImagePullException e = await Assert.ThrowsAsync<ImagePullException>(() => client.GetManifestAsync(ImageReference.Parse("registry.test/team/app:1"), "1"));
        Assert.Contains("bearer token", e.Message, StringComparison.Ordinal);
        Assert.Equal("Bearer rotated", registry.Requests.Last().Authorization);
        Assert.DoesNotContain("rotated", RegistryCredentials.FromBearerToken("rotated").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("pw", new RegistryCredentials("u", "pw").ToString(), StringComparison.Ordinal);
    }

    // ── Certificate authorities, over real TLS on loopback ──────────────────

    /// <summary>
    /// Digests are not secret: a registry that lists another repository's private layers gets no
    /// bytes from the store's cache. A blob is reused only for a repository it was fetched from.
    /// </summary>
    [Fact]
    public async Task A_cached_blob_is_not_handed_to_a_registry_that_merely_names_it()
    {
        var victim = new FakeRegistry { Authority = "private.test", Repository = "team/secret" };
        var thief = new FakeRegistry { Authority = "evil.test", Repository = "x/y", ManifestFor = _ => victim.OwnManifest };
        using var router = new HttpClient(new Router(victim, thief));
        using var client = new RegistryClient(router);
        using ImageStore store = Store(client);
        await store.PullAsync("private.test/team/secret:1");
        var e = await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("evil.test/x/y:1"));
        Assert.Contains("404", e.Message, StringComparison.Ordinal);
        Assert.Contains(thief.Requests, r => r.Uri.AbsolutePath.Contains(victim.ConfigDigest, StringComparison.Ordinal));
        // Naming the victim's manifest by digest under another repository does not serve it from the cache either.
        Assert.Null(store.TryGet($"evil.test/x/y@{victim.ManifestDigest}"));
        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync($"evil.test/x/y@{victim.ManifestDigest}"));
        // The victim's own repository still is.
        Assert.NotNull(store.TryGet($"private.test/team/secret@{victim.ManifestDigest}"));
    }

    /// <summary>A registry that sends more bytes than the manifest declared is refused as it does.</summary>
    [Fact]
    public async Task A_blob_longer_than_its_manifest_says_is_refused()
    {
        var registry = new FakeRegistry
        {
            Authority = "big.test",
            Repository = "a/b",
            ManifestFor = r => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(r.OwnManifest).Replace($"\"digest\":\"{r.LayerDigest}\",\"size\":", $"\"digest\":\"{r.LayerDigest}\",\"size\":1,\"x\":", StringComparison.Ordinal)),
        };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);
        var e = await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("big.test/a/b:1"));
        Assert.Contains("more bytes than", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pull_by_digest_does_not_move_the_tag_it_was_written_with()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app" };
        byte[] other = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(registry.OwnManifest) + "\n");
        string otherDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(other));
        registry.OtherManifests[otherDigest] = other;
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = Store(client);

        // name:tag@digest is the digest's image, whatever the tag: the registry was never asked about the tag.
        Assert.Equal(otherDigest, (await store.PullAsync($"registry.test/team/app:1@{otherDigest}")).ManifestDigest);
        Assert.Null(store.TryGet("registry.test/team/app:1"));
        Assert.Equal(registry.ManifestDigest, (await store.PullAsync("registry.test/team/app:1")).ManifestDigest);
        await store.PullAsync($"registry.test/team/app:1@{otherDigest}");
        Assert.Equal(registry.ManifestDigest, store.TryGet("registry.test/team/app:1")?.ManifestDigest);
        // And the image by digest is still found by it.
        Assert.Equal(otherDigest, store.TryGet($"registry.test/team/app:1@{otherDigest}")?.ManifestDigest);
    }

    static Func<FakeRegistry, byte[]> Layers(Func<FakeRegistry, IEnumerable<(string Digest, long Size)>> layers) => r =>
    {
        JsonNode m = JsonNode.Parse(r.OwnManifest)!;
        m["layers"] = new JsonArray([.. layers(r).Select(l => (JsonNode)new JsonObject { ["mediaType"] = "application/vnd.oci.image.layer.v1.tar", ["digest"] = l.Digest, ["size"] = l.Size })]);
        return Encoding.UTF8.GetBytes(m.ToJsonString());
    };

    public static TheoryData<string, string> TooLarge => new()
    {
        { "many", "layers" },
        { "sum", "bytes" },
        { "one", "bytes" },
        { "negative", "size" },
    };

    [Theory]
    [MemberData(nameof(TooLarge))]
    public async Task A_manifest_of_more_than_an_image_may_hold_is_refused_before_any_blob(string kind, string message)
    {
        static string Digest(int i) => "sha256:" + i.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
        var registry = new FakeRegistry
        {
            Authority = "big.test",
            Repository = "a/b",
            ManifestFor = Layers(r => kind switch
            {
                "many" => Enumerable.Range(1, 129).Select(i => (Digest(i), 1L)),
                "sum" => Enumerable.Range(1, 3).Select(i => (Digest(i), 400L)),
                "one" => [(Digest(1), long.MaxValue), (Digest(2), long.MaxValue)],
                _ => [(r.LayerDigest, -1L)],
            }),
        };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = new(Store(client).Directory, client) { RootFileSystemLimits = new() { MaxTotalBytes = 1000 } };
        var e = await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("big.test/a/b:1"));
        Assert.Contains(message, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(registry.Requests, r => r.Uri.AbsolutePath.Contains("/blobs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Layers_of_no_declared_size_are_bounded_together()
    {
        byte[] a = new byte[600], b = new byte[600];
        b[0] = 1;
        var registry = new FakeRegistry(a) { Authority = "big.test", Repository = "a/b", ManifestFor = Layers(r => [(r.LayerDigest, 0), (r.Add(b), 0)]) };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = new(Store(client).Directory, client) { RootFileSystemLimits = new() { MaxTotalBytes = 1000 } };
        await Assert.ThrowsAsync<ImagePullException>(() => store.PullAsync("big.test/a/b:1"));
        Assert.Empty(Directory.EnumerateFiles(store.Directory, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public void Registries_share_no_cookies()
    {
        // Clients of several tenants share one handler (WithCredentials): a cookie one's session got would go with another's request.
        using SocketsHttpHandler handler = RegistryClient.CreateHttpHandler(new RegistryOptions());
        Assert.False(handler.UseCookies);
    }

    /// <summary>A body without a length that goes on for <paramref name="length"/> bytes, counting what was taken.</summary>
    sealed class LongBody(long length) : HttpContent
    {
        public long Read;
        protected override bool TryComputeLength(out long l) { l = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new Body(this));
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await new Body(this).CopyToAsync(stream);

        sealed class Body(LongBody owner) : MemoryStream
        {
            long _left = owner.Length;
            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
            public override int Read(Span<byte> buffer)
            {
                int n = (int)Math.Min(buffer.Length, _left);
                buffer[..n].Fill((byte)' ');
                _left -= n;
                owner.Read += n;
                return n;
            }
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer.AsSpan(offset, count)));
            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct)
            {
                byte[] b = new byte[1 << 16];
                for (int n; (n = Read(b.AsSpan())) > 0;) await destination.WriteAsync(b.AsMemory(0, n), ct);
            }
        }

        long Length => length;
    }

    sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("token")]
    [InlineData("error")]
    public async Task An_answer_longer_than_its_limit_is_not_read_to_its_end(string which)
    {
        var body = new LongBody(64L << 20);
        // The host's own HttpClient, whose buffer limit is its default (2 GiB).
        using var client = new RegistryClient(new HttpClient(new Answering(request =>
        {
            if (which == "token" && request.RequestUri!.Host != "auth.test")
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                challenge.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", "realm=\"https://auth.test/token\""));
                return challenge;
            }
            return new HttpResponseMessage(which == "error" ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = body };
        })));
        await Assert.ThrowsAsync<ImagePullException>(() => client.GetManifestAsync(ImageReference.Parse("registry.test/app:1"), "1"));
        Assert.InRange(body.Read, 1, 8L << 20);
    }

    sealed class Router(params FakeRegistry[] registries) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            FakeRegistry r = registries.First(x => request.RequestUri!.Authority == x.Authority || request.RequestUri!.Authority == "auth." + x.Authority);
            return new HttpMessageInvoker(r, disposeHandler: false).SendAsync(request, cancellationToken);
        }
    }

    sealed class TlsRegistry : IAsyncDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        readonly CancellationTokenSource _stop = new();
        readonly Task _loop;
        readonly X509Certificate2 _certificate;
        readonly byte[] _manifest;

        public TlsRegistry(X509Certificate2 certificate, byte[] manifest)
        {
            _certificate = certificate;
            _manifest = manifest;
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient tcp;
                try { tcp = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (OperationCanceledException) { return; }
                catch (SocketException) { return; }
                _ = Task.Run(() => ServeAsync(tcp));
            }
        }

        async Task ServeAsync(TcpClient tcp)
        {
            using (tcp)
            {
                try
                {
                    await using var ssl = new SslStream(tcp.GetStream());
                    await ssl.AuthenticateAsServerAsync(_certificate, false, false);
                    var head = new StringBuilder();
                    byte[] one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await ssl.ReadAsync(one) == 1) head.Append((char)one[0]);
                    string header = $"HTTP/1.1 200 OK\r\nContent-Type: application/vnd.oci.image.manifest.v1+json\r\nContent-Length: {_manifest.Length}\r\nConnection: close\r\n\r\n";
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(header));
                    await ssl.WriteAsync(_manifest);
                    await ssl.FlushAsync();
                }
                catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
                {
                    // The client refused the certificate: what the refusal tests expect.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }

    static (X509Certificate2 Ca, string CaPem, X509Certificate2 Leaf) Issue(string dnsName)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using RSA caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Computerwelt Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        X509Certificate2 ca = caRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(30));

        using RSA leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest($"CN={dnsName}", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(dnsName);
        leafRequest.CertificateExtensions.Add(san.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        byte[] serial = RandomNumberGenerator.GetBytes(8);
        using X509Certificate2 signed = leafRequest.Create(ca, now.AddDays(-1), now.AddDays(29), serial);
        using X509Certificate2 withKey = signed.CopyWithPrivateKey(leafKey);
        X509Certificate2 leaf = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        return (ca, ca.ExportCertificatePem(), leaf);
    }

    static async Task<string> FetchAsync(RegistryOptions options, int port)
    {
        SocketsHttpHandler handler = RegistryClient.CreateHttpHandler(options);
        handler.UseProxy = false;
        using var client = new RegistryClient(options, new HttpClient(handler));
        (_, _, string digest) = await client.GetManifestAsync(ImageReference.Parse($"localhost:{port}/app:1"), "1");
        return digest;
    }

    [Fact]
    public async Task A_registrys_own_certificate_authority_is_trusted_for_that_host_only()
    {
        (X509Certificate2 ca, string caPem, X509Certificate2 leaf) = Issue("localhost");
        (X509Certificate2 otherCa, string _, X509Certificate2 wrongName) = Issue("wrong.test");
        using (ca)
        using (leaf)
        using (otherCa)
        using (wrongName)
        {
            byte[] manifest = Encoding.UTF8.GetBytes("""{"schemaVersion":2,"mediaType":"application/vnd.oci.image.manifest.v1+json"}""");
            string expected = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(manifest));

            await using (var server = new TlsRegistry(leaf, manifest))
            {
                // Trusted for localhost (the port does not matter: a certificate names a host).
                Assert.Equal(expected, await FetchAsync(new RegistryOptions
                {
                    TrustedCertificateAuthorities = new Dictionary<string, string> { [$"localhost:{server.Port}"] = caPem },
                }, server.Port));

                // Not without it, and not when it is configured for another host.
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => FetchAsync(new RegistryOptions(), server.Port));
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => FetchAsync(new RegistryOptions
                {
                    TrustedCertificateAuthorities = new Dictionary<string, string> { ["other.test"] = caPem },
                }, server.Port));
            }

            // A certificate the trusted authority issued for another name is still refused.
            await using (var server = new TlsRegistry(wrongName, manifest))
            {
                await Assert.ThrowsAnyAsync<HttpRequestException>(() => FetchAsync(new RegistryOptions
                {
                    TrustedCertificateAuthorities = new Dictionary<string, string> { ["localhost"] = otherCa.ExportCertificatePem() },
                }, server.Port));
            }
        }
    }
}
