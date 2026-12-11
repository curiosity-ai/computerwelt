using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers;

/// <summary>When <see cref="ImageStore.PullAsync"/> asks the registry.</summary>
public enum PullPolicy
{
    /// <summary>Use the cached image for the reference when the store has it whole; else pull. The default.</summary>
    IfNotPresent,

    /// <summary>Always resolve the reference at the registry (blobs already cached are not downloaded again).</summary>
    Always,

    /// <summary>Never contact the registry: the image must be cached.</summary>
    Never,
}

/// <summary>Progress of a pull: the blob being downloaded and how far it is.</summary>
public sealed record PullProgress(string Digest, long Received, long Total);

/// <summary>
/// The host's image cache: a folder of content-addressed blobs (<c>blobs/sha256/HEX</c>,
/// manifests, configs and layers alike, each verified against its digest before it is
/// kept) and the tags resolved to them (<c>refs/</c>), so an image pulled once runs again
/// with no network. Several stores (and processes) can share a folder: every file is
/// written under a temporary name and moved into place.
/// </summary>
/// <remarks>
/// The images' files (<see cref="ContainerImage.GetRootFileSystemAsync"/>) are built in
/// memory from the cached layers the first time a container of the image runs, and shared
/// by every container of that image this store starts while any of them runs. Once none
/// does, only the <see cref="IdleImagesKept"/> most recently used images stay built; the
/// others are given back to the garbage collector and built again from their layers when a
/// container next needs them. A host that runs containers of many images over its life
/// holds the images in use, not every image it ever ran.
/// </remarks>
public sealed class ImageStore : IDisposable
{
    readonly RegistryClient _client;
    readonly bool _ownsClient;
    readonly ConcurrentDictionary<string, Lazy<Task<IFileSystem>>> _building = new(StringComparer.Ordinal);
    readonly Dictionary<string, WeakReference<IFileSystem>> _built = new(StringComparer.Ordinal);
    readonly LinkedList<(string Key, IFileSystem Root)> _idle = new();
    readonly object _rootsLock = new();

    /// <summary>
    /// A store in <paramref name="directory"/> (created if missing; <see cref="DefaultDirectory"/> when null),
    /// pulling through <paramref name="client"/> (one of its own when null).
    /// </summary>
    public ImageStore(string? directory = null, RegistryClient? client = null)
    {
        Directory = Path.GetFullPath(directory ?? DefaultDirectory);
        System.IO.Directory.CreateDirectory(Directory);
        _ownsClient = client is null;
        _client = client ?? new RegistryClient();
    }

    /// <summary>
    /// <c>$COMPUTERWELT_IMAGE_CACHE</c>, else <c>$XDG_CACHE_HOME/computerwelt/images</c>,
    /// else <c>~/.cache/computerwelt/images</c> (the local application data folder on Windows).
    /// </summary>
    public static string DefaultDirectory
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("COMPUTERWELT_IMAGE_CACHE");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(CacheRoot, "images");
        }
    }

    /// <summary><c>$XDG_CACHE_HOME/computerwelt</c>, else <c>~/.cache/computerwelt</c> (the local application data folder on Windows).</summary>
    public static string CacheRoot
    {
        get
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            if (!string.IsNullOrEmpty(xdg)) return Path.Combine(xdg, "computerwelt");
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "computerwelt");
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "computerwelt");
        }
    }

    /// <summary>The cache folder.</summary>
    public string Directory { get; }

    /// <summary>The platform images are pulled for. <see cref="ImagePlatform.LinuxArm64"/>: the guest's.</summary>
    public ImagePlatform Platform { get; init; } = ImagePlatform.LinuxArm64;

    /// <summary>
    /// How many built images are kept after their last container stops, most recently used
    /// first (1 by default: the next session usually runs the image the last one did). The
    /// images a running container uses are kept regardless. 0 keeps none.
    /// </summary>
    public int IdleImagesKept { get; init; } = 1;

    /// <summary>The limits of the in-memory file system an image's files are built into.</summary>
    public FsLimits RootFileSystemLimits { get; init; } = new()
    {
        MaxTotalBytes = 16L << 30,
        MaxFileBytes = int.MaxValue - 64,
        MaxFiles = 4_000_000,
        MaxDepth = 256,
    };

    /// <summary>The file a blob is kept in (whether or not it is there).</summary>
    public string BlobPath(string digest)
    {
        if (!ImageReference.IsDigest(digest)) throw new ArgumentException($"'{digest}' is not a sha256 digest", nameof(digest));
        return Path.Combine(Directory, "blobs", "sha256", digest[7..]);
    }

    /// <summary>Whether blob <paramref name="digest"/> is cached.</summary>
    public bool HasBlob(string digest) => File.Exists(BlobPath(digest));

    /// <summary>Opens cached blob <paramref name="digest"/> for reading.</summary>
    public Stream OpenBlob(string digest) =>
        new FileStream(BlobPath(digest), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>
    /// The image <paramref name="reference"/> names, for <see cref="Platform"/>: from the cache
    /// when it holds it whole and <paramref name="policy"/> allows, else from the registry,
    /// downloading only the blobs the cache lacks.
    /// </summary>
    public async Task<ContainerImage> PullAsync(string reference, PullPolicy policy = PullPolicy.IfNotPresent, IProgress<PullProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ImageReference r = ImageReference.Parse(reference);
        if (policy != PullPolicy.Always && TryLoad(r) is { } cached) return cached;
        if (policy == PullPolicy.Never) throw new ImagePullException($"{r.ToShortString()}: not in the image cache ({Directory}), and the pull policy is Never");

        (byte[] body, string mediaType, string digest) = await _client.GetManifestAsync(r, r.ManifestReference, cancellationToken).ConfigureAwait(false);
        if (IsIndex(mediaType, body))
        {
            await StoreBlobAsync(digest, body, cancellationToken).ConfigureAwait(false);
            string platformDigest = SelectPlatform(r, body);
            (body, mediaType, digest) = HasBlob(platformDigest)
                ? (await File.ReadAllBytesAsync(BlobPath(platformDigest), cancellationToken).ConfigureAwait(false), "", platformDigest)
                : await _client.GetManifestAsync(r, platformDigest, cancellationToken).ConfigureAwait(false);
        }
        await StoreBlobAsync(digest, body, cancellationToken).ConfigureAwait(false);
        (string configDigest, List<ImageLayer> layers) = ParseManifest(r, body);
        foreach (string blob in layers.Select(l => l.Digest).Prepend(configDigest))
        {
            if (HasBlob(blob)) continue;
            long total = layers.FirstOrDefault(l => l.Digest == blob)?.Size ?? 0;
            await DownloadAsync(r, blob, total, progress, cancellationToken).ConfigureAwait(false);
        }
        await WriteRefAsync(r, digest, cancellationToken).ConfigureAwait(false);
        return Load(r, digest);
    }

    /// <summary>The cached image for <paramref name="reference"/>, or null when the cache does not hold it whole.</summary>
    public ContainerImage? TryGet(string reference) => TryLoad(ImageReference.Parse(reference));

    /// <summary>The images whose tags the cache has resolved, with every blob present.</summary>
    public IReadOnlyList<ContainerImage> List()
    {
        string refs = Path.Combine(Directory, "refs");
        var result = new List<ContainerImage>();
        if (!System.IO.Directory.Exists(refs)) return result;
        foreach (string file in System.IO.Directory.EnumerateFiles(refs, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
                string? name = node?["reference"]?.GetValue<string>();
                string? digest = node?["manifest"]?.GetValue<string>();
                if (name is null || digest is null || !ImageReference.IsDigest(digest) || !HasBlob(digest)) continue;
                ContainerImage image = Load(ImageReference.Parse(name), digest);
                if (image.Layers.All(l => HasBlob(l.Digest))) result.Add(image);
            }
            catch (Exception e) when (e is JsonException or FormatException or ImagePullException or IOException or InvalidOperationException)
            {
                // A ref another process is writing, or one left by another version: not listed.
            }
        }
        return result;
    }

    /// <summary>Forgets the image files built in memory (containers running keep theirs).</summary>
    public void ClearMemoryCache()
    {
        lock (_rootsLock)
        {
            _built.Clear();
            _idle.Clear();
        }
    }

    internal async Task<IFileSystem> GetRootFileSystemAsync(ContainerImage image, CancellationToken ct)
    {
        string key = image.ConfigDigest + "|" + string.Join(',', image.Layers.Select(l => l.Digest));

        // Built and still alive: a container runs it, or it is among the idle ones kept.
        lock (_rootsLock)
        {
            if (_built.TryGetValue(key, out WeakReference<IFileSystem>? weak) && weak.TryGetTarget(out IFileSystem? alive))
            {
                Touch(key, alive);
                return alive;
            }
        }

        // One build per image at a time; a second container of it waits for the first's.
        Lazy<Task<IFileSystem>> lazy = _building.GetOrAdd(key, _ => new Lazy<Task<IFileSystem>>(() => BuildRootAsync(image)));
        try
        {
            IFileSystem root = await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
            lock (_rootsLock)
            {
                _built[key] = new WeakReference<IFileSystem>(root);
                Touch(key, root);
                PruneDeadEntries();
            }
            return root;
        }
        finally
        {
            // Built (or failed): the next caller finds it in _built, or builds again.
            if (lazy.IsValueCreated && lazy.Value.IsCompleted) _building.TryRemove(new(key, lazy));
        }
    }

    /// <summary>Moves the image to the front of the idle list and drops what falls past <see cref="IdleImagesKept"/>.</summary>
    void Touch(string key, IFileSystem root)
    {
        for (LinkedListNode<(string Key, IFileSystem Root)>? n = _idle.First; n is not null; n = n.Next)
        {
            if (n.Value.Key == key)
            {
                _idle.Remove(n);
                break;
            }
        }
        if (IdleImagesKept <= 0) return;
        _idle.AddFirst((key, root));
        while (_idle.Count > IdleImagesKept) _idle.RemoveLast();
    }

    void PruneDeadEntries()
    {
        foreach (string dead in _built.Where(e => !e.Value.TryGetTarget(out _)).Select(e => e.Key).ToList()) _built.Remove(dead);
    }

    async Task<IFileSystem> BuildRootAsync(ContainerImage image)
    {
        var fs = new InMemoryFileSystem(RootFileSystemLimits);
        await fs.ChangeModeAsync(VPath.Root, 0b111_101_101).ConfigureAwait(false);
        foreach (ImageLayer layer in image.Layers)
        {
            await using Stream s = OpenBlob(layer.Digest);
            await LayerArchive.ApplyAsync(s, fs).ConfigureAwait(false);
        }
        return new ReadOnlyFileSystem(fs);
    }

    ContainerImage? TryLoad(ImageReference r)
    {
        string? digest = r.Digest;
        if (digest is null)
        {
            string file = RefPath(r);
            if (!File.Exists(file)) return null;
            try
            {
                digest = JsonNode.Parse(File.ReadAllText(file))?["manifest"]?.GetValue<string>();
            }
            catch (JsonException)
            {
                return null;
            }
        }
        if (digest is null || !ImageReference.IsDigest(digest) || !HasBlob(digest)) return null;
        try
        {
            byte[] body = File.ReadAllBytes(BlobPath(digest));
            if (IsIndex("", body))
            {
                string platformDigest = SelectPlatform(r, body);
                if (!HasBlob(platformDigest)) return null;
                digest = platformDigest;
            }
            ContainerImage image = Load(r, digest);
            return HasBlob(image.ConfigDigest) && image.Layers.All(l => HasBlob(l.Digest)) ? image : null;
        }
        catch (Exception e) when (e is JsonException or ImagePullException or IOException)
        {
            return null;
        }
    }

    ContainerImage Load(ImageReference r, string manifestDigest)
    {
        byte[] body = File.ReadAllBytes(BlobPath(manifestDigest));
        (string configDigest, List<ImageLayer> layers) = ParseManifest(r, body);
        ImageConfig config = ImageConfig.Parse(File.ReadAllBytes(BlobPath(configDigest)));
        return new ContainerImage(this, r, manifestDigest, configDigest, config, layers);
    }

    static bool IsIndex(string mediaType, byte[] body)
    {
        if (mediaType is "application/vnd.oci.image.index.v1+json" or "application/vnd.docker.distribution.manifest.list.v2+json") return true;
        if (mediaType.Length > 0) return false;
        using JsonDocument doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("manifests", out _);
    }

    string SelectPlatform(ImageReference r, byte[] index)
    {
        using JsonDocument doc = JsonDocument.Parse(index);
        var seen = new List<string>();
        foreach (JsonElement m in doc.RootElement.GetProperty("manifests").EnumerateArray())
        {
            if (!m.TryGetProperty("platform", out JsonElement p)) continue;
            string os = p.TryGetProperty("os", out JsonElement o) ? o.GetString() ?? "?" : "?";
            string arch = p.TryGetProperty("architecture", out JsonElement a) ? a.GetString() ?? "?" : "?";
            if (os != "unknown") seen.Add($"{os}/{arch}");
            if (Platform.Matches(p)) return m.GetProperty("digest").GetString() ?? throw new ImagePullException($"{r}: an index entry has no digest");
        }
        throw new ImagePullException($"{r.ToShortString()}: no image for {Platform} (the image has {(seen.Count == 0 ? "none" : string.Join(", ", seen.Distinct()))}); the guest runs aarch64 Linux");
    }

    static (string Config, List<ImageLayer> Layers) ParseManifest(ImageReference r, byte[] body)
    {
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("schemaVersion", out JsonElement v) && v.GetInt32() != 2)
            throw new ImagePullException($"{r}: manifest schema {v.GetInt32()} is not supported (only schema 2 / OCI)");
        if (!root.TryGetProperty("config", out JsonElement config) || !root.TryGetProperty("layers", out JsonElement layers))
            throw new ImagePullException($"{r}: the manifest has no config or no layers");
        string configDigest = config.GetProperty("digest").GetString() ?? "";
        if (!ImageReference.IsDigest(configDigest)) throw new ImagePullException($"{r}: the config digest '{configDigest}' is not sha256");
        var list = new List<ImageLayer>();
        foreach (JsonElement l in layers.EnumerateArray())
        {
            string d = l.GetProperty("digest").GetString() ?? "";
            string mt = l.TryGetProperty("mediaType", out JsonElement m) ? m.GetString() ?? "" : "";
            if (!ImageReference.IsDigest(d)) throw new ImagePullException($"{r}: layer digest '{d}' is not sha256");
            if (mt.Contains("nondistributable", StringComparison.Ordinal) || mt.Contains("foreign", StringComparison.Ordinal))
                throw new ImagePullException($"{r}: layer {d} is a foreign layer ({mt}), which is not supported");
            list.Add(new ImageLayer(d, mt, l.TryGetProperty("size", out JsonElement s) ? s.GetInt64() : 0));
        }
        return (configDigest, list);
    }

    async Task DownloadAsync(ImageReference r, string digest, long total, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        string path = BlobPath(digest);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        try
        {
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                IProgress<long>? p = progress is null ? null : new SyncProgress<long>(n => progress.Report(new PullProgress(digest, n, total)));
                await _client.DownloadBlobAsync(r, digest, file, p, ct).ConfigureAwait(false);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    async Task StoreBlobAsync(string digest, byte[] body, CancellationToken ct)
    {
        string path = BlobPath(digest);
        if (File.Exists(path)) return;
        await WriteAtomicAsync(path, body, ct).ConfigureAwait(false);
    }

    async Task WriteRefAsync(ImageReference r, string digest, CancellationToken ct)
    {
        if (r.Tag is null) return;
        var node = new JsonObject
        {
            ["reference"] = r.ToString(),
            ["manifest"] = digest,
            ["platform"] = Platform.ToString(),
            ["pulled"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        await WriteAtomicAsync(RefPath(r), System.Text.Encoding.UTF8.GetBytes(node.ToJsonString()), ct).ConfigureAwait(false);
    }

    string RefPath(ImageReference r)
    {
        string registry = r.Registry.Replace(':', '_');
        string platform = Platform.ToString().Replace('/', '-');
        return Path.Combine([Directory, "refs", registry, .. r.Repository.Split('/'), $"{r.Tag ?? "latest"}@{platform}.json"]);
    }

    internal static async Task WriteAtomicAsync(string path, byte[] content, CancellationToken ct)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        try
        {
            await File.WriteAllBytesAsync(tmp, content, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
    }

    /// <summary>A progress reporter that calls back on the reporting thread (Progress&lt;T&gt; posts to a context).</summary>
    internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
