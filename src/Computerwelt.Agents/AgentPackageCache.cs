using System.Text.Json.Nodes;
using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>A download did not match the digest its publisher gave, or could not be fetched.</summary>
public sealed class AgentInstallException : Exception
{
    /// <summary>An install failure.</summary>
    public AgentInstallException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>An install failure.</summary>
    public AgentInstallException() { }

    /// <summary>An install failure.</summary>
    public AgentInstallException(string message) : base(message) { }
}

/// <summary>
/// The host's cache of what the agent CLIs are installed from: each vendor's own downloads
/// (<c>downloads/</c>, kept only once they match the digest the vendor publishes, and checked
/// against it again when they are used), the
/// version metadata last seen (<c>meta/</c>, the fallback when the network is not there),
/// and each tool's finished file tree as a layer (<c>layers/</c>, what a container mounts).
/// A tool installed once installs again with no network, in about the time it takes to
/// read its layer.
/// </summary>
/// <remarks>
/// Downloads run in the host, with the host's network, before any container starts: the
/// guest never fetches a tool. Several caches (and processes) can share the folder, since
/// every file is written under a temporary name and moved into place.
/// </remarks>
public sealed class AgentPackageCache : IDisposable
{
    readonly HttpClient _http;
    readonly bool _ownsHttp;

    /// <summary>A cache in <paramref name="directory"/> (<see cref="DefaultDirectory"/> when null), downloading through <paramref name="http"/>.</summary>
    public AgentPackageCache(string? directory = null, HttpClient? http = null)
    {
        Directory = Path.GetFullPath(directory ?? DefaultDirectory);
        ImageStore.CreatePrivateDirectory(Directory);
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        if (_ownsHttp) _http.DefaultRequestHeaders.UserAgent.ParseAdd("computerwelt-agents/1.0");
    }

    /// <summary><c>$COMPUTERWELT_AGENT_CACHE</c>, else <c>agents</c> under <see cref="ImageStore.CacheRoot"/>.</summary>
    public static string DefaultDirectory
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("COMPUTERWELT_AGENT_CACHE");
            return string.IsNullOrEmpty(env) ? Path.Combine(ImageStore.CacheRoot, "agents") : env;
        }
    }

    /// <summary>The cache folder.</summary>
    public string Directory { get; }

    /// <summary>When true, nothing is fetched: versions must be pinned or seen before, and downloads and layers cached.</summary>
    public bool Offline { get; init; }

    /// <summary>The largest version document or manifest taken.</summary>
    const int MaxDocumentBytes = 32 << 20;

    /// <summary>The largest file downloaded: more than any CLI's package, and less than a disk.</summary>
    internal long MaxDownloadBytes { get; init; } = 2L << 30;

    /// <summary>Where messages about downloads go.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// The text at <paramref name="url"/>, kept under <paramref name="key"/>. An immutable document
    /// (a versioned manifest) is read from the cache when it is there; a mutable one (a "latest"
    /// pointer) is fetched each time and the cached copy used only when the fetch fails.
    /// </summary>
    internal async Task<string> GetTextAsync(string url, string key, bool immutable, CancellationToken ct)
    {
        string path = Path.Combine(Directory, "meta", Safe(key));
        if ((immutable || Offline) && File.Exists(path)) return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        if (Offline) throw new AgentInstallException($"{url}: not cached, and the cache is offline");
        try
        {
            // The body is not buffered by HttpClient, which would take any length: it is read up to a limit.
            using HttpResponseMessage r = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode) throw new AgentInstallException($"{url}: {(int)r.StatusCode} {r.StatusCode}");
            byte[] body;
            try
            {
                body = await RegistryClient.ReadBoundedAsync(r.Content, MaxDocumentBytes, url, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is ImagePullException or IOException)
            {
                throw new AgentInstallException(e.Message, e);
            }
            using var reader = new StreamReader(new MemoryStream(body), System.Text.Encoding.UTF8);
            string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            await ImageStore.WriteAtomicAsync(path, System.Text.Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
            return text;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or AgentInstallException && !ct.IsCancellationRequested && File.Exists(path))
        {
            Log?.Invoke($"{url}: {e.Message}; using the copy cached {File.GetLastWriteTimeUtc(path):u}");
            return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        }
    }

    /// <summary>JSON at <paramref name="url"/> (<see cref="GetTextAsync"/>).</summary>
    internal async Task<JsonNode> GetJsonAsync(string url, string key, bool immutable, CancellationToken ct) =>
        JsonNode.Parse(await GetTextAsync(url, key, immutable, ct).ConfigureAwait(false))
        ?? throw new AgentInstallException($"{url}: not JSON");

    /// <summary>
    /// The file at <paramref name="url"/>, downloaded once and kept when it matches
    /// <paramref name="hash"/>; the path of the cached copy.
    /// </summary>
    internal async Task<string> DownloadAsync(string url, ExpectedHash hash, CancellationToken ct)
    {
        var uri = new Uri(url);
        if (uri.Scheme != Uri.UriSchemeHttps) throw new AgentInstallException($"{url}: only https downloads are allowed");
        string name = Safe(Path.GetFileName(uri.AbsolutePath));
        string path = Path.Combine(Directory, "downloads", hash.Key, name.Length == 0 ? "download" : name);
        // Checked when it is used too, so that what is unpacked is what its publisher gave,
        // whatever happened to the file since.
        if (File.Exists(path))
        {
            if (await MatchesAsync(path, hash, ct).ConfigureAwait(false)) return path;
            Log?.Invoke($"{path}: no longer matches its {hash.Algorithm}; downloading it again");
        }
        if (Offline) throw new AgentInstallException($"{url}: not cached, and the cache is offline");
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        Log?.Invoke($"downloading {url}");
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using HttpResponseMessage r = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!r.IsSuccessStatusCode) throw new AgentInstallException($"{url}: {(int)r.StatusCode} {r.StatusCode}");
                    if (r.Content.Headers.ContentLength > MaxDownloadBytes) throw TooLarge(url);
                    await using Stream body = await r.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                    using var h = hash.Create();
                    byte[] buffer = new byte[1 << 16];
                    long total = 0;
                    for (int n; (n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
                    {
                        if ((total += n) > MaxDownloadBytes) throw TooLarge(url);
                        h.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    }
                    byte[] got = h.GetHashAndReset();
                    if (!got.AsSpan().SequenceEqual(hash.Value))
                        throw new AgentInstallException($"{url}: the download's {hash.Algorithm} is {Convert.ToHexStringLower(got)}, but its publisher gives {Convert.ToHexStringLower(hash.Value)}; it was discarded");
                    break;
                }
                catch (HttpRequestException) when (attempt < 2)
                {
                    await Task.Delay(1000 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    AgentInstallException TooLarge(string url) => new($"{url}: the download is larger than {MaxDownloadBytes} bytes; it was discarded");

    static async Task<bool> MatchesAsync(string path, ExpectedHash hash, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var h = hash.Create();
        byte[] buffer = new byte[1 << 16];
        for (int n; (n = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;) h.AppendData(buffer, 0, n);
        return h.GetHashAndReset().AsSpan().SequenceEqual(hash.Value);
    }

    /// <summary>The cached layer <paramref name="key"/> as a fresh in-memory tree, or null.</summary>
    internal async Task<IFileSystem?> TryLoadLayerAsync(string key, CancellationToken ct)
    {
        string path = LayerPath(key);
        if (!File.Exists(path)) return null;
        InMemoryFileSystem fs = PackageArchive.NewLayer();
        await using Stream s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await LayerArchive.ApplyAsync(s, fs, ct).ConfigureAwait(false);
        return fs;
    }

    /// <summary>Keeps <paramref name="layer"/> as layer <paramref name="key"/>.</summary>
    internal async Task SaveLayerAsync(string key, IFileSystem layer, CancellationToken ct)
    {
        string path = LayerPath(key);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        try
        {
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
                await PackageArchive.WriteLayerAsync(layer, file, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>Whether layer <paramref name="key"/> is cached.</summary>
    internal bool HasLayer(string key) => File.Exists(LayerPath(key));

    string LayerPath(string key) => Path.Combine(Directory, "layers", Safe(key) + ".tar.gz");

    internal static string Safe(string s) =>
        string.Concat(s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+' or '@' ? c : '_'));

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
