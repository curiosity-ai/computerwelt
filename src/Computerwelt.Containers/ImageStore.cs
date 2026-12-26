using System.Text.Json;
using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers;

/// <summary>When <see cref="ImageStore.PullAsync(string, ImagePullOptions, CancellationToken)"/> asks the registry.</summary>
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

/// <summary>How one <see cref="ImageStore.PullAsync(string, ImagePullOptions, CancellationToken)"/> pulls.</summary>
public sealed record ImagePullOptions
{
    /// <summary>When the registry is asked; default <see cref="PullPolicy.IfNotPresent"/>.</summary>
    public PullPolicy Policy { get; init; } = PullPolicy.IfNotPresent;

    /// <summary>Receives the pull's progress.</summary>
    public IProgress<PullProgress>? Progress { get; init; }

    /// <summary>
    /// The credentials this pull answers registries with (asked as
    /// <see cref="RegistryOptions.Credentials"/> is), instead of the store client's. The pull uses
    /// a client of its own (<see cref="RegistryClient.WithCredentials"/>), with the store client's
    /// mirrors, insecure registries and certificate authorities, and its tokens die with the pull.
    /// </summary>
    public Func<string, RegistryCredentials?>? Credentials { get; init; }

    /// <summary>The client this pull uses instead of the store's: a tenant's own, whose tokens outlive the pull. Not with <see cref="Credentials"/>.</summary>
    public RegistryClient? Client { get; init; }

    /// <summary>
    /// Whether an image the cache holds is served only after the registry, asked with this pull's
    /// client, resolved the reference again (an <see cref="PullPolicy.IfNotPresent"/> pull then
    /// behaves as <see cref="PullPolicy.Always"/>: the manifest is fetched, cached blobs are not).
    /// Null, the default, verifies exactly when the pull brings <see cref="Credentials"/> or a
    /// <see cref="Client"/> of its own: the cache is shared by everyone the store serves, so an
    /// image another caller's credentials pulled is not evidence that this caller may have it.
    /// False trusts the cache; true verifies even with the store's client. Verifying with
    /// <see cref="PullPolicy.Never"/> is refused (<see cref="ArgumentException"/>).
    /// </summary>
    public bool? VerifyCachedImage { get; init; }
}

/// <summary>
/// The host's image cache: a folder of content-addressed blobs (<c>blobs/sha256/HEX</c>,
/// manifests, configs and layers alike, each verified against its digest before it is
/// kept) and the tags resolved to them (<c>refs/</c>), so an image pulled once runs again
/// with no network. Several stores (and processes) can share a folder: every file is
/// written under a temporary name and moved into place.
/// </summary>
/// <remarks>
/// The images' files (<see cref="ContainerImage.GetRootFileSystemAsync"/>) are built from
/// the cached layers the first time a container of the image runs: the tree (names, modes,
/// links) in memory, the files' bytes in one file on disk under <c>roots/</c>, read through a
/// memory mapping (<see cref="KeepImageFilesInMemory"/> puts them in memory instead). They are shared
/// by every container of that image this store starts while any of them runs. Once none
/// does, only the <see cref="IdleImagesKept"/> most recently used images stay built; the
/// others are given back to the garbage collector and built again from their layers when a
/// container next needs them. A host that runs containers of many images over its life
/// holds the images in use, not every image it ever ran.
/// <para>
/// The cache is shared, the registry's authorization is not. A store serving several tenants
/// pulls each one's images with that tenant's credentials
/// (<see cref="ImagePullOptions.Credentials"/> or <see cref="ImagePullOptions.Client"/>), and such
/// a pull re-resolves the reference at the registry before it is handed a cached image, so an
/// image one tenant's credentials pulled reaches another only once the registry has shown that
/// one the same manifest. A pull with the store's own client, and the shell's <c>docker</c>
/// command, are not served what only a pull with credentials of its own fetched.
/// <see cref="TryGet"/> and <see cref="List()"/> are the host's view: the cache as it is.
/// </para>
/// </remarks>
public sealed class ImageStore : IDisposable
{
    readonly RegistryClient _client;
    readonly bool _ownsClient;
    readonly Dictionary<string, Build> _building = new(StringComparer.Ordinal);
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
        CreatePrivateDirectory(Directory);
        RemoveStaleContentFiles();
        _ownsClient = client is null;
        _client = client ?? new RegistryClient();
    }

    /// <summary>
    /// Creates <paramref name="path"/> for its owner alone, and with it all that is put under it:
    /// images pulled with credentials are not for the machine's other users. One that exists is
    /// left as whoever made it wants it (a cache several users share).
    /// </summary>
    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) System.IO.Directory.CreateDirectory(path);
        else System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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

    /// <summary>
    /// False (the default): an image's file contents go to a file on disk under <c>roots/</c> and are read through a
    /// memory mapping, so a built image costs its tree in memory, not its size. True: they are held in memory, as
    /// before.
    /// </summary>
    public bool KeepImageFilesInMemory { get; init; }

    /// <summary>Where the files holding built images' contents are made (they have no name once open, see <see cref="ImageContentFile"/>).</summary>
    public string RootsDirectory => Path.Combine(Directory, "roots");

    /// <summary>
    /// The limits of the in-memory file system an image's files are built into. They bound the image
    /// too: what its manifest may declare and a pull download, and, over all its layers together, the
    /// entries read and the bytes unpacked, those a later layer replaces or removes included.
    /// </summary>
    public FsLimits RootFileSystemLimits { get; init; } = DefaultRootLimits;

    internal static readonly FsLimits DefaultRootLimits = new()
    {
        MaxTotalBytes = 16L << 30,
        MaxFileBytes = int.MaxValue - 64,
        MaxFiles = 4_000_000,
        MaxDirectories = 4_000_000,
        MaxDepth = 256,
    };

    /// <summary>What a layer is read from when an image is built, for tests; <see cref="OpenBlob"/> when null.</summary>
    internal Func<string, Stream>? OpenLayer { get; init; }

    /// <summary>The file a blob is kept in (whether or not it is there).</summary>
    public string BlobPath(string digest)
    {
        if (!ImageReference.IsDigest(digest)) throw new ArgumentException($"'{digest}' is not a sha256 digest", nameof(digest));
        return Path.Combine(Directory, "blobs", "sha256", digest[7..]);
    }

    /// <summary>Whether blob <paramref name="digest"/> is cached.</summary>
    public bool HasBlob(string digest) => File.Exists(BlobPath(digest));

    /// <summary>Where a blob's sources are listed: the repositories it was fetched from, one a line.</summary>
    string SourcesPath(string digest) => BlobPath(digest) + ".from";

    static string SourceOf(ImageReference r) => r.Registry + "/" + r.Repository;

    // A fetch by a pull with credentials or a client of its own is recorded apart: the registry
    // showed the bytes to that caller, not to the store's own client.
    const string CredentialedMark = " credentialed";

    /// <summary>
    /// Whether <paramref name="digest"/> was fetched from <paramref name="r"/>'s repository; with
    /// <paramref name="credentialed"/> false, only by a pull with the store's own client.
    /// </summary>
    bool WasFetchedFrom(string digest, ImageReference r, bool credentialed = true)
    {
        try
        {
            string source = SourceOf(r);
            return File.ReadAllLines(SourcesPath(digest)).Any(line =>
                line == source || credentialed && line == source + CredentialedMark);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    async Task RecordFetchAsync(string digest, ImageReference r, bool credentialed, CancellationToken ct)
    {
        string path = SourcesPath(digest);
        string line = SourceOf(r) + (credentialed ? CredentialedMark : "");
        string[] known = File.Exists(path) ? await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false) : [];
        if (known.Contains(line, StringComparer.Ordinal)) return;
        await WriteAtomicAsync(path, System.Text.Encoding.UTF8.GetBytes(string.Join('\n', [.. known, line]) + "\n"), ct).ConfigureAwait(false);
    }

    /// <summary>Opens cached blob <paramref name="digest"/> for reading.</summary>
    public Stream OpenBlob(string digest) =>
        new FileStream(BlobPath(digest), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>
    /// The image <paramref name="reference"/> names, for <see cref="Platform"/>: from the cache
    /// when it holds it whole and <paramref name="policy"/> allows, else from the registry,
    /// downloading only the blobs the cache lacks. Pulled with the store's own client.
    /// </summary>
    public Task<ContainerImage> PullAsync(string reference, PullPolicy policy = PullPolicy.IfNotPresent, IProgress<PullProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        PullAsync(reference, new ImagePullOptions { Policy = policy, Progress = progress }, cancellationToken);

    /// <summary>
    /// The image <paramref name="reference"/> names, pulled as <paramref name="options"/> say: with
    /// the store's client, or with credentials or a client of this pull's own. A pull with its own
    /// credentials is served a cached image only once the registry has shown those credentials the
    /// image's manifest (<see cref="ImagePullOptions.VerifyCachedImage"/>): the cache is shared,
    /// and the registry's authorization is not.
    /// </summary>
    public async Task<ContainerImage> PullAsync(string reference, ImagePullOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Client is not null && options.Credentials is not null)
            throw new ArgumentException("a pull takes credentials or a client of its own, not both", nameof(options));
        bool scoped = options.Client is not null || options.Credentials is not null;
        bool verify = options.VerifyCachedImage ?? scoped;
        PullPolicy policy = options.Policy;
        ImageReference r = ImageReference.Parse(reference);
        if (verify && policy == PullPolicy.Never)
            throw new ArgumentException("a cached image can be verified only by asking the registry, which the pull policy Never forbids; set VerifyCachedImage = false to serve the cache as it is", nameof(options));

        using RegistryClient? own = options.Credentials is not null ? _client.WithCredentials(options.Credentials) : null;
        RegistryClient client = options.Client ?? own ?? _client;
        IProgress<PullProgress>? progress = options.Progress;

        // Verifying is resolving the reference at the registry with this pull's credentials:
        // the cached blobs are still used, the manifest is what has to be shown again. A HEAD
        // shows it without a body (and, on Docker Hub, without counting as a pull): when the
        // registry names the manifest the cache holds for this pull's source, that is served.
        if (verify && policy == PullPolicy.IfNotPresent)
        {
            policy = PullPolicy.Always;
            if (CachedManifest(r, client) is { } held
                && await client.GetManifestDigestAsync(r, r.ManifestReference, cancellationToken).ConfigureAwait(false) == held
                && TryLoad(r, client, credentialed: true) is { } shown)
                return shown;
        }
        // A pull with the store's own client is not served what only a credentialed pull fetched
        // (unless it says to trust the cache): the registry may not show that image to it at all.
        if (policy != PullPolicy.Always && TryLoad(r, client, credentialed: scoped || options.VerifyCachedImage == false) is { } cached) return cached;
        if (policy == PullPolicy.Never) throw new ImagePullException($"{r.ToShortString()}: not in the image cache ({Directory}), and the pull policy is Never");

        (byte[] body, string mediaType, string digest) = await client.GetManifestAsync(r, r.ManifestReference, cancellationToken).ConfigureAwait(false);
        // What the tag names (an index, for a multi-platform image): what a HEAD of it answers later.
        string named = digest;
        if (IsIndex(mediaType, body))
        {
            await StoreBlobAsync(digest, body, cancellationToken).ConfigureAwait(false);
            await RecordFetchAsync(digest, r, scoped, cancellationToken).ConfigureAwait(false);
            string platformDigest = SelectPlatform(r, body);
            (body, mediaType, digest) = HasBlob(platformDigest) && WasFetchedFrom(platformDigest, r)
                ? (await File.ReadAllBytesAsync(BlobPath(platformDigest), cancellationToken).ConfigureAwait(false), "", platformDigest)
                : await client.GetManifestAsync(r, platformDigest, cancellationToken).ConfigureAwait(false);
        }
        await StoreBlobAsync(digest, body, cancellationToken).ConfigureAwait(false);
        await RecordFetchAsync(digest, r, scoped, cancellationToken).ConfigureAwait(false);
        (string configDigest, List<ImageLayer> layers) = ParseManifest(r, body);
        // What the layers may still bring, all of them together: a manifest may declare no sizes.
        long left = RootFileSystemLimits.MaxTotalBytes;
        foreach (string blob in layers.Select(l => l.Digest).Prepend(configDigest))
        {
            // A cached blob is reused only for a repository it was fetched from. Digests are not
            // secret: a registry anyone controls could list another tenant's private layers and
            // have this store hand them over. Fetching proves the registry has the bytes.
            if (HasBlob(blob) && WasFetchedFrom(blob, r)) continue;
            long total = layers.FirstOrDefault(l => l.Digest == blob)?.Size ?? 0;
            // A layer takes at most the size its manifest declared (when it declared one; else the
            // most an image may hold), the config at most what a config needs.
            long max = blob == configDigest ? MaxConfigBytes : Math.Min(total > 0 ? total : long.MaxValue, left);
            long received = await DownloadAsync(client, r, blob, total, max, progress, cancellationToken).ConfigureAwait(false);
            if (blob != configDigest) left -= received;
            await RecordFetchAsync(blob, r, scoped, cancellationToken).ConfigureAwait(false);
        }
        await WriteRefAsync(r, client, digest, named, scoped, cancellationToken).ConfigureAwait(false);
        return Load(r, digest);
    }

    /// <summary>The client the store pulls with when a pull brings none of its own.</summary>
    public RegistryClient Client => _client;

    /// <summary>The cached image for <paramref name="reference"/>, or null when the cache does not hold it whole.</summary>
    public ContainerImage? TryGet(string reference) => TryLoad(ImageReference.Parse(reference), _client);

    /// <summary>
    /// The same for whoever pulls with the store's own client: null also when only a pull with
    /// credentials or a client of its own fetched it, since the registry has not shown it to this one.
    /// </summary>
    internal ContainerImage? TryGetOwn(ImageReference reference) => TryLoad(reference, _client, credentialed: false);

    /// <summary>The images whose tags the cache has resolved, with every blob present.</summary>
    public IReadOnlyList<ContainerImage> List() => List(credentialed: true);

    /// <summary>The same, without what only a pull with credentials of its own fetched when <paramref name="credentialed"/> is false.</summary>
    internal IReadOnlyList<ContainerImage> List(bool credentialed)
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
                if (!credentialed && node?["credentialed"]?.GetValue<bool>() == true) continue;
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

        Build build;
        lock (_rootsLock)
        {
            // Built and still alive: a container runs it, or it is among the idle ones kept.
            if (_built.TryGetValue(key, out WeakReference<IFileSystem>? weak) && weak.TryGetTarget(out IFileSystem? alive))
            {
                Touch(key, alive);
                return alive;
            }
            // One build per image at a time; a second container of it waits for the first's.
            if (!_building.TryGetValue(key, out Build? running) || running.Root.IsCompleted) _building[key] = running = new Build(t => BuildRootAsync(image, t));
            build = running;
            build.Waiters++;
        }
        try
        {
            IFileSystem root = await build.Root.WaitAsync(ct).ConfigureAwait(false);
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
            // The last to leave takes the build with it: finished, the next caller finds the image in
            // _built or builds again; unfinished, nobody wants it any more.
            lock (_rootsLock)
            {
                if (--build.Waiters == 0)
                {
                    if (_building.TryGetValue(key, out Build? current) && current == build) _building.Remove(key);
                    build.Abandon();
                }
            }
        }
    }

    /// <summary>One image being built, for as long as someone waits for it.</summary>
    sealed class Build
    {
        readonly CancellationTokenSource _abandoned = new();

        public Build(Func<CancellationToken, Task<IFileSystem>> build)
        {
            CancellationToken ct = _abandoned.Token;
            // On a thread of its own: the caller's cancellation has to be able to leave it behind.
            Root = Task.Run(() => build(ct), CancellationToken.None);
        }

        public Task<IFileSystem> Root { get; }

        /// <summary>The callers waiting for it, counted under the store's lock.</summary>
        public int Waiters;

        /// <summary>Stops the build when it still runs; a failure nobody waits for any more is nobody's.</summary>
        public void Abandon()
        {
            if (!Root.IsCompleted) _ = _abandoned.CancelAsync();
            _ = Root.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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

    async Task<IFileSystem> BuildRootAsync(ContainerImage image, CancellationToken ct)
    {
        var fs = new InMemoryFileSystem(RootFileSystemLimits);
        ArchiveBudget budget = ArchiveBudget.For(RootFileSystemLimits);
        ImageContentFile? contents = KeepImageFilesInMemory ? null : ImageContentFile.Create(RootsDirectory, RootFileSystemLimits.MaxTotalBytes);
        try
        {
            await fs.ChangeModeAsync(VPath.Root, 0b111_101_101, ct).ConfigureAwait(false);
            foreach (ImageLayer layer in image.Layers)
            {
                await using Stream s = OpenLayer?.Invoke(layer.Digest) ?? OpenBlob(layer.Digest);
                await LayerArchive.ApplyAsync(s, fs, contents, budget, ct).ConfigureAwait(false);
            }
            contents?.Seal();
        }
        catch
        {
            contents?.Dispose();
            throw;
        }
        // The content file lives as long as the files that refer to it, and is given back with them.
        return new ReadOnlyFileSystem(fs);
    }

    /// <summary>
    /// Content files a process left when it died on Windows (elsewhere they never have a name). One another process
    /// still has open cannot be deleted, and is left to it.
    /// </summary>
    void RemoveStaleContentFiles()
    {
        if (!System.IO.Directory.Exists(RootsDirectory)) return;
        foreach (string file in System.IO.Directory.EnumerateFiles(RootsDirectory, "*.content"))
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The digest the registry named for <paramref name="r"/> when the cache took it, as
    /// <paramref name="client"/> asks for it (the reference's own digest, or the tag's entry for that
    /// client's source: an index's digest for a multi-platform image); null when none is held.
    /// </summary>
    string? CachedManifest(ImageReference r, RegistryClient client)
    {
        if (r.Digest is not null) return HasBlob(r.Digest) ? r.Digest : null;
        string file = RefPath(r, client);
        if (!File.Exists(file)) return null;
        try
        {
            JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
            string? digest = node?["named"]?.GetValue<string>() ?? node?["manifest"]?.GetValue<string>();
            return digest is not null && ImageReference.IsDigest(digest) && HasBlob(digest) ? digest : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    ContainerImage? TryLoad(ImageReference r, RegistryClient client, bool credentialed = true)
    {
        string? digest = r.Digest;
        if (digest is null)
        {
            string file = RefPath(r, client);
            if (!File.Exists(file)) return null;
            try
            {
                JsonNode? node = JsonNode.Parse(File.ReadAllText(file));
                if (!credentialed && node?["credentialed"]?.GetValue<bool>() == true) return null;
                digest = node?["manifest"]?.GetValue<string>();
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                return null;
            }
        }
        if (digest is null || !ImageReference.IsDigest(digest) || !HasBlob(digest)) return null;
        // A reference by digest names cached content directly: it is served only to a repository
        // that content was fetched from (as a pull reuses blobs), never to any name that knows the
        // digest. A tag's ref file is already that repository's own.
        bool byDigest = r.Digest is not null;
        if (byDigest && !WasFetchedFrom(digest, r, credentialed)) return null;
        try
        {
            byte[] body = File.ReadAllBytes(BlobPath(digest));
            if (IsIndex("", body))
            {
                string platformDigest = SelectPlatform(r, body);
                if (!HasBlob(platformDigest) || byDigest && !WasFetchedFrom(platformDigest, r, credentialed)) return null;
                digest = platformDigest;
            }
            ContainerImage image = Load(r, digest);
            bool Usable(string blob) => HasBlob(blob) && (!byDigest || WasFetchedFrom(blob, r, credentialed));
            return Usable(image.ConfigDigest) && image.Layers.All(l => Usable(l.Digest)) ? image : null;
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

    /// <summary>The most layers an image may have: Docker's own limit is 127, and each is a request, a file and a pass over the tree.</summary>
    internal const int MaxLayers = 128;

    (string Config, List<ImageLayer> Layers) ParseManifest(ImageReference r, byte[] body)
    {
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("schemaVersion", out JsonElement v) && v.GetInt32() != 2)
            throw new ImagePullException($"{r}: manifest schema {v.GetInt32()} is not supported (only schema 2 / OCI)");
        if (!root.TryGetProperty("config", out JsonElement config) || !root.TryGetProperty("layers", out JsonElement layers))
            throw new ImagePullException($"{r}: the manifest has no config or no layers");
        string configDigest = config.GetProperty("digest").GetString() ?? "";
        if (!ImageReference.IsDigest(configDigest)) throw new ImagePullException($"{r}: the config digest '{configDigest}' is not sha256");
        if (layers.GetArrayLength() > MaxLayers) throw new ImagePullException($"{r}: the manifest has {layers.GetArrayLength()} layers (at most {MaxLayers})");
        var list = new List<ImageLayer>();
        long declared = 0;
        foreach (JsonElement l in layers.EnumerateArray())
        {
            string d = l.GetProperty("digest").GetString() ?? "";
            string mt = l.TryGetProperty("mediaType", out JsonElement m) ? m.GetString() ?? "" : "";
            if (!ImageReference.IsDigest(d)) throw new ImagePullException($"{r}: layer digest '{d}' is not sha256");
            if (mt.Contains("nondistributable", StringComparison.Ordinal) || mt.Contains("foreign", StringComparison.Ordinal))
                throw new ImagePullException($"{r}: layer {d} is a foreign layer ({mt}), which is not supported");
            long size = 0;
            if (l.TryGetProperty("size", out JsonElement s) && (!s.TryGetInt64(out size) || size < 0))
                throw new ImagePullException($"{r}: layer {d} has a size of {s}");
            // Compressed, so no more than what they unpack to, which the same limit bounds.
            if (size > RootFileSystemLimits.MaxTotalBytes - declared)
                throw new ImagePullException($"{r}: the manifest's layers are more than the {RootFileSystemLimits.MaxTotalBytes} bytes an image may hold");
            declared += size;
            list.Add(new ImageLayer(d, mt, size));
        }
        return (configDigest, list);
    }

    /// <summary>The largest image config taken.</summary>
    const long MaxConfigBytes = 16 << 20;

    async Task<long> DownloadAsync(RegistryClient client, ImageReference r, string digest, long total, long max, IProgress<PullProgress>? progress, CancellationToken ct)
    {
        string path = BlobPath(digest);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".partial";
        try
        {
            long received;
            await using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                IProgress<long>? p = progress is null ? null : new SyncProgress<long>(n => progress.Report(new PullProgress(digest, n, total)));
                received = await client.DownloadBlobAsync(r, digest, file, p, ct, max).ConfigureAwait(false);
            }
            File.Move(tmp, path, overwrite: true);
            return received;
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

    async Task WriteRefAsync(ImageReference r, RegistryClient client, string digest, string named, bool credentialed, CancellationToken ct)
    {
        // name:tag@digest is the digest's image; the registry was not asked what the tag is now, so
        // it says nothing about the tag for a later pull of name:tag.
        if (r.Tag is null || r.Digest is not null) return;
        var node = new JsonObject
        {
            ["reference"] = r.ToString(),
            ["manifest"] = digest,
            ["named"] = named,
            ["platform"] = Platform.ToString(),
            ["pulled"] = DateTimeOffset.UtcNow.ToString("O"),
            ["credentialed"] = credentialed,
        };
        await WriteAtomicAsync(RefPath(r, client), System.Text.Encoding.UTF8.GetBytes(node.ToJsonString()), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Where the tag's entry is kept: under the source <paramref name="client"/> asks for the image
    /// (the registry's API host, or a mirror and its path), not under the name alone. What a mirror
    /// resolved a Docker Hub name to is a mirror's answer, and never stands in for Docker Hub's.
    /// </summary>
    string RefPath(ImageReference r, RegistryClient client)
    {
        string[] source = client.SourceOf(r).Split('/');
        string registry = source[0].Replace(':', '_');
        string platform = Platform.ToString().Replace('/', '-');
        string refs = Path.GetFullPath(Path.Combine(Directory, "refs")) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine([refs, registry, .. source[1..], $"{r.Tag ?? "latest"}@{platform}.json"]));
        // ImageReference.Parse admits no "." or ".." component; a reference made another way must
        // still land under refs/, never beside or above the store.
        if (!path.StartsWith(refs, StringComparison.Ordinal))
            throw new ArgumentException($"'{r}' does not name a path in the image store", nameof(r));
        return path;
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
