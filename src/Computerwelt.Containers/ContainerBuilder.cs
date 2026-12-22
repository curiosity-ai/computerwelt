using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Containers;

/// <summary>A host file system mounted into a container (<c>docker run -v</c>).</summary>
public sealed record ContainerVolume(string ContainerPath, IFileSystem FileSystem, bool ReadOnly);

/// <summary>
/// Builds a <see cref="Container"/>: an image, what to add over it, and the Linux sandbox
/// it runs in. Nothing is pulled or booted until <see cref="StartAsync"/>.
/// </summary>
public sealed class ContainerBuilder
{
    readonly string? _reference;
    ContainerImage? _image;
    ImageStore? _store;
    PullPolicy _pull = PullPolicy.IfNotPresent;
    IProgress<PullProgress>? _progress;
    Func<string, RegistryCredentials?>? _credentials;
    RegistryClient? _client;
    bool? _verifyCached;
    readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
    readonly List<IFileSystem> _layers = [];
    readonly List<ContainerVolume> _volumes = [];
    Action<string>? _log;
    readonly List<Action<LinuxSandboxBuilder>> _configure = [];
    string? _workdir;
    string? _user;
    string? _hostname;
    int _memory = 1024;
    int _cpus = DefaultCpus;

    /// <summary>The least guest memory a container takes, in MiB (the bundled kernel boots in 88).</summary>
    public const int MinMemoryMiB = 96;

    /// <summary>
    /// A container's CPUs when not given: four where the host has four or more cores, else one. A
    /// build's processes (the CLI, the MSBuild and compiler servers) and the compiler's own threads
    /// run side by side: on a four-core host a cold csc in the SDK image took 21.7 s on four CPUs
    /// against 35.8 s on two, an edit build 18.0 s against 23.9 s (todo.md, the sixteenth round). Two
    /// lost to four until kwemu's compile threshold went up, when its compiles competed with the CPUs
    /// for the host's cores. A container whose memory holds fewer CPUs' state gets fewer, with the
    /// reason in its stats (Kernel.CpusThatFit: 224 MiB holds four).
    /// </summary>
    public static int DefaultCpus => Environment.ProcessorCount >= 4 ? 4 : 1;
    int? _writableMiB;
    ExecutionLimits _limits = new() { Timeout = TimeSpan.FromMinutes(10), MaxOutputBytes = 64_000_000 };
    NetworkOptions? _network;
    readonly List<string> _trusted = [];
    ContainerSnapshot? _restore;

    internal ContainerBuilder(string reference) => _reference = reference;

    internal ContainerBuilder(ContainerImage image) => _image = image;

    /// <summary>The image cache to pull through; default a store in <see cref="ImageStore.DefaultDirectory"/>.</summary>
    public ContainerBuilder WithImageStore(ImageStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>When the registry is asked; default <see cref="PullPolicy.IfNotPresent"/>.</summary>
    public ContainerBuilder WithPullPolicy(PullPolicy policy)
    {
        _pull = policy;
        return this;
    }

    /// <summary>Receives the pull's progress.</summary>
    public ContainerBuilder WithPullProgress(IProgress<PullProgress> progress)
    {
        _progress = progress;
        return this;
    }

    /// <summary>
    /// The credentials this container's pull answers registries with, instead of the store
    /// client's (<see cref="ImagePullOptions.Credentials"/>). A cached image is then served only
    /// once the registry has resolved it again with them.
    /// </summary>
    public ContainerBuilder WithRegistryCredentials(Func<string, RegistryCredentials?> credentials)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _client = null;
        return this;
    }

    /// <summary>
    /// The client this container's pull uses instead of the store's (<see cref="ImagePullOptions.Client"/>):
    /// a tenant's own. A cached image is then served only once the registry has resolved it again through it.
    /// </summary>
    public ContainerBuilder WithRegistryClient(RegistryClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _credentials = null;
        return this;
    }

    /// <summary>Whether a cached image is re-resolved at the registry before it is used (<see cref="ImagePullOptions.VerifyCachedImage"/>).</summary>
    public ContainerBuilder WithCachedImageVerification(bool verify)
    {
        _verifyCached = verify;
        return this;
    }

    /// <summary>An environment variable for every process of the container (over the image's).</summary>
    public ContainerBuilder WithEnvironmentVariable(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('=', StringComparison.Ordinal)) throw new ArgumentException("a variable name cannot contain '='", nameof(name));
        _env[name] = value ?? throw new ArgumentNullException(nameof(value));
        return this;
    }

    /// <summary>
    /// An environment variable whose value is a secret (an API key): every process of the container
    /// gets it as any other, and a snapshot of the container names it without its value, which a
    /// restore must then be given again (<see cref="FromSnapshot"/>). A key the container's programs
    /// need not hold at all is better given to the network
    /// (<see cref="HttpInterceptionOptions"/>), which adds it to the requests that need it.
    /// </summary>
    public ContainerBuilder WithSecretEnvironmentVariable(string name, string value)
    {
        WithEnvironmentVariable(name, value);
        _secrets.Add(name);
        return this;
    }

    /// <summary>Environment variables for every process of the container.</summary>
    public ContainerBuilder WithEnvironment(IEnumerable<KeyValuePair<string, string>> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        foreach ((string k, string v) in variables) WithEnvironmentVariable(k, v);
        return this;
    }

    /// <summary>The working directory (over the image's), created when missing.</summary>
    public ContainerBuilder WithWorkingDirectory(string path)
    {
        _workdir = Container.CheckPath(path, nameof(path));
        return this;
    }

    /// <summary>The user processes run as (over the image's): a name, a uid, <c>uid:gid</c> or <c>name:group</c>.</summary>
    public ContainerBuilder WithUser(string user)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        _user = user;
        return this;
    }

    /// <summary>The container's host name; default the first 12 digits of its id.</summary>
    public ContainerBuilder WithHostname(string hostname)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostname);
        if (hostname[0] == '-' || !hostname.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') || hostname.Length > 63)
            throw new ArgumentException($"'{hostname}' is not a host name", nameof(hostname));
        _hostname = hostname;
        return this;
    }

    /// <summary>Mounts <paramref name="fileSystem"/> at <paramref name="containerPath"/> (<c>-v</c>), live over 9p.</summary>
    public ContainerBuilder WithVolume(string containerPath, IFileSystem fileSystem, bool readOnly = false)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        string p = Container.CheckPath(containerPath, nameof(containerPath));
        if (p == "/") throw new ArgumentException("a volume cannot be mounted at /", nameof(containerPath));
        if (_volumes.Any(v => v.ContainerPath == p)) throw new ArgumentException($"{p} already has a volume", nameof(containerPath));
        _volumes.Add(new ContainerVolume(p, fileSystem, readOnly));
        return this;
    }

    /// <summary>
    /// A layer of files over the image: <paramref name="layer"/>'s tree, rooted at the
    /// container's <c>/</c>, read-only and shared (a later layer wins over an earlier one and
    /// the image). How tools get into a container without copying them into its image.
    /// </summary>
    public ContainerBuilder WithLayer(IFileSystem layer)
    {
        _layers.Add(layer ?? throw new ArgumentNullException(nameof(layer)));
        return this;
    }

    /// <summary>
    /// Guest memory in MiB; default 1024, at least 96 (the bundled kernel boots in 88 MiB or
    /// more; see <see cref="LinuxSandboxBuilder.WithMemory(int)"/> for the range).
    /// </summary>
    public ContainerBuilder WithMemory(int mebibytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mebibytes, MinMemoryMiB);
        _memory = mebibytes;
        return this;
    }

    /// <summary>
    /// Guest CPUs (<see cref="LinuxSandboxBuilder.WithCpus(int)"/>), 1 to
    /// <see cref="Kernel.MaxCpus"/>; default <see cref="DefaultCpus"/>. A build of several processes (the .NET SDK's
    /// CLI, its MSBuild and compiler servers) runs much faster on several: a `dotnet build` of a
    /// console project, 35-43 s on one, 21-31 s on two; a cold csc 35.8 s on two, 21.7 s on four
    /// (todo.md). A container restored from
    /// a snapshot has the snapshot's.
    /// </summary>
    public ContainerBuilder WithCpus(int cpus)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cpus, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cpus, Kernel.MaxCpus);
        _cpus = cpus;
        return this;
    }

    /// <summary>
    /// How the guest's compiled code reaches its memory
    /// (<see cref="LinuxSandboxBuilder.WithMemoryAccess(GuestMemoryAccess)"/>); default checked.
    /// Applies to a container restored from a snapshot too.
    /// </summary>
    public ContainerBuilder WithMemoryAccess(GuestMemoryAccess access)
    {
        _memoryAccess = access;
        return this;
    }

    GuestMemoryAccess _memoryAccess;

    /// <summary>
    /// The guest's memory in anonymous memory with transparent huge pages
    /// (<see cref="LinuxSandboxBuilder.WithHugePages(bool)"/>); default off. A cold csc in the SDK image
    /// ran 6-7 % faster with less host CPU, but the memory is then not a file the OS can page out
    /// without swap (under memory pressure the host process is killed instead, every tenant with it),
    /// a host with strict overcommit may refuse the mapping, and forks of one snapshot no longer share
    /// the pages they only read. Applies to a container restored from a snapshot too. Linux only:
    /// elsewhere it changes nothing.
    /// </summary>
    public ContainerBuilder WithHugePages(bool hugePages = true)
    {
        _hugePages = hugePages;
        return this;
    }

    bool _hugePages;

    /// <summary>The size of the writable layer (a tmpfs in guest memory) in MiB; default half the memory.</summary>
    public ContainerBuilder WithWritableLayerSize(int mebibytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mebibytes, 1);
        _writableMiB = mebibytes;
        return this;
    }

    /// <summary>The limits each exec runs under; default a 10-minute timeout and 64 MB of output.</summary>
    public ContainerBuilder WithLimits(ExecutionLimits limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>A network reaching only what <paramref name="options"/> allows (<see cref="LinuxSandboxBuilder.WithNetwork(NetworkOptions)"/>). None by default.</summary>
    public ContainerBuilder WithNetwork(NetworkOptions options)
    {
        _network = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>No network, whatever was set before.</summary>
    internal ContainerBuilder WithoutNetwork()
    {
        _network = null;
        return this;
    }

    /// <summary>A network reaching <paramref name="allowedHosts"/> and nothing else.</summary>
    public ContainerBuilder WithNetwork(params string[] allowedHosts) =>
        WithNetwork(new NetworkOptions { AllowedHosts = [.. allowedHosts] });

    /// <summary>
    /// Root certificates (PEM) the container's programs trust beside the image's own: for a proxy
    /// that inspects TLS, or a private registry. They are appended to the image's bundle
    /// (<c>/etc/ssl/certs/ca-certificates.crt</c>, created when the image has none) in a layer
    /// of their own, kept alone at <c>/etc/computerwelt/trusted.pem</c>, and named by
    /// <c>SSL_CERT_FILE</c>, <c>REQUESTS_CA_BUNDLE</c>, <c>CURL_CA_BUNDLE</c>, <c>PIP_CERT</c> and
    /// <c>NODE_EXTRA_CA_CERTS</c> where the builder sets none of them.
    /// </summary>
    public ContainerBuilder WithTrustedCertificates(string pem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pem);
        if (!pem.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)) throw new ArgumentException("not a PEM certificate", nameof(pem));
        _trusted.Add(pem.ReplaceLineEndings("\n").TrimEnd() + "\n");
        return this;
    }

    /// <summary>Where the sandbox's host diagnostics go (mounts, the network); default standard error.</summary>
    public ContainerBuilder WithLog(Action<string> log)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        return this;
    }

    /// <summary>Anything else for the Linux sandbox the container runs in (host commands, disks), applied after what this builder sets.</summary>
    public ContainerBuilder ConfigureSandbox(Action<LinuxSandboxBuilder> configure)
    {
        _configure.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
        return this;
    }

    /// <summary>
    /// Resume <paramref name="snapshot"/> (<see cref="Container.SnapshotAsync"/>) instead of
    /// starting a new container. The builder must be given what the snapshot's container was:
    /// the same image, the same layers (and trusted certificates), and volumes at the same paths,
    /// whose file systems are served again. Its environment, working directory, user and host
    /// name are the snapshot's; memory is the machine's. Secret variables
    /// (<see cref="WithSecretEnvironmentVariable"/>) are this builder's: those the snapshot names
    /// (<see cref="ContainerSnapshot.SecretVariables"/>) must be given again.
    /// </summary>
    public ContainerBuilder FromSnapshot(ContainerSnapshot snapshot)
    {
        _restore = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        return this;
    }

    /// <summary>Pulls the image when needed, boots the sandbox, and starts the container.</summary>
    public async Task<Container> StartAsync(CancellationToken cancellationToken = default)
    {
        ImageStore? owned = null;
        LinuxSandbox? sandbox = null;
        Container container;
        try
        {
            ContainerImage image;
            if (_image is not null) image = _image;
            else
            {
                ImageStore store = _store ?? (owned = new ImageStore());
                image = await store.PullAsync(_reference!, new ImagePullOptions
                {
                    Policy = _pull,
                    Progress = _progress,
                    Credentials = _credentials,
                    Client = _client,
                    VerifyCachedImage = _verifyCached,
                }, cancellationToken).ConfigureAwait(false);
            }
            IFileSystem root = await image.GetRootFileSystemAsync(cancellationToken).ConfigureAwait(false);
            var env = new Dictionary<string, string>(_env, StringComparer.Ordinal);
            List<IFileSystem> extra = [.. _layers];
            if (_trusted.Count > 0) extra.Add(await TrustLayerAsync(root, env, cancellationToken).ConfigureAwait(false));
            IReadOnlyList<IFileSystem> lowers = [root, .. extra];
            foreach (ContainerVolume v in _volumes) await Container.CheckNoSymlinkAsync(lowers, v.ContainerPath, cancellationToken).ConfigureAwait(false);
            if (_restore is { } s)
            {
                if (s.ImageConfigDigest != image.ConfigDigest)
                    throw new ArgumentException($"the snapshot is of image {s.ImageConfigDigest}, not {image.ConfigDigest}");
                if (s.Lowers != lowers.Count)
                    throw new ArgumentException($"the snapshot's container has {s.Lowers} read-only layers, this one {lowers.Count}");
                if (!s.VolumePaths.SequenceEqual(_volumes.Select(v => v.ContainerPath)))
                    throw new ArgumentException($"the snapshot's container has volumes at [{string.Join(", ", s.VolumePaths)}]; give the same");
                string[] missing = [.. s.SecretVariables.Where(n => !_secrets.Contains(n))];
                if (missing.Length > 0)
                    throw new ArgumentException($"the snapshot does not hold the values of its container's secret variables: give {string.Join(", ", missing)} with WithSecretEnvironmentVariable");
                env = new Dictionary<string, string>(s.Environment, StringComparer.Ordinal);
                foreach (string name in _secrets) env[name] = _env[name];
            }

            var b = LinuxSandbox.CreateBuilder().WithMemory(_memory).WithLimits(_limits).WithUsername("root");
            if (_cpus > 1 && _restore is null) b.WithCpus(_cpus);
            b.WithMemoryAccess(_memoryAccess);
            b.WithHugePages(_hugePages);
            if (_log is not null) b.WithLog(_log);
            // The layers' files show as root's (an IFileSystem keeps no owners), as Docker shows an
            // image's, except the home directory of a container user other than root: programs that
            // trust a directory only when it is their own (.NET's named mutexes, under ~/.dotnet: the
            // MSBuild and compiler servers) need it.
            string? owner = _restore is { } saved ? saved.User : _user ?? image.Config.User;
            (int ownerUid, _, string? ownerHome) = await Container.ResolveUserAsync(lowers, image, owner, cancellationToken).ConfigureAwait(false);
            // A user other than root owns its home directory only; the image's other files stay
            // root's, so the user cannot replace them through the overlay.
            IReadOnlyList<string>? ownerPaths = ownerUid == 0 ? null
                : ownerHome is { Length: > 1 } h && h.StartsWith('/') && !h.Split('/').Any(c => c is "." or "..") ? [h.TrimEnd('/')] : [];
            var layerOptions = new MountOptions { ReadOnly = true, Owner = (uint)ownerUid, OwnerPaths = ownerPaths };
            for (int i = 0; i < lowers.Count; i++) b.WithMount($"{Container.LayersPath}/{i}", lowers[i], layerOptions);
            for (int i = 0; i < _volumes.Count; i++) b.WithMount($"{Container.VolumesPath}/{i}", _volumes[i].FileSystem, _volumes[i].ReadOnly);
            if (_network is not null) b.WithNetwork(_network);
            foreach (Action<LinuxSandboxBuilder> c in _configure) c(b);
            if (_restore is not null) b.FromSnapshot(_restore.Kernel);
                sandbox = b.Build();
            container = _restore is { } r
                ? new Container(image, sandbox, lowers, [.. _volumes], env, _secrets, r.WorkingDirectory, r.User, r.Hostname, _writableMiB ?? Math.Max(64, _memory / 2), owned, r)
                : new Container(image, sandbox, lowers, [.. _volumes], env, _secrets,
                    _workdir ?? image.Config.WorkingDir ?? "/", _user ?? image.Config.User, _hostname, _writableMiB ?? Math.Max(64, _memory / 2), owned);
        }
        catch
        {
            // Before the container owns them: the store this call made, and a sandbox built.
            if (sandbox is not null) await sandbox.DisposeAsync().ConfigureAwait(false);
            owned?.Dispose();
            throw;
        }
        try
        {
            if (_restore is null) await container.InitializeAsync(cancellationToken).ConfigureAwait(false);
            else await sandbox.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await container.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return container;
    }

    async Task<IFileSystem> TrustLayerAsync(IFileSystem root, Dictionary<string, string> env, CancellationToken ct)
    {
        const string bundle = "/etc/ssl/certs/ca-certificates.crt", own = "/etc/computerwelt/trusted.pem";
        string ours = string.Concat(_trusted);
        string existing = "";
        try
        {
            existing = System.Text.Encoding.UTF8.GetString(await root.ReadFileAsync(bundle, ct).ConfigureAwait(false));
            if (existing.Length > 0 && !existing.EndsWith('\n')) existing += "\n";
        }
        catch (FileSystemException)
        {
        }
        var layer = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 64 << 20, MaxFileBytes = 32 << 20 });
        await layer.CreateDirectoryAsync("/etc/ssl/certs", recursive: true, ct).ConfigureAwait(false);
        await layer.CreateDirectoryAsync("/etc/computerwelt", recursive: true, ct).ConfigureAwait(false);
        await layer.WriteFileAsync(bundle, System.Text.Encoding.UTF8.GetBytes(existing + ours), ct).ConfigureAwait(false);
        await layer.WriteFileAsync(own, System.Text.Encoding.UTF8.GetBytes(ours), ct).ConfigureAwait(false);
        foreach (string v in new[] { "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "PIP_CERT" }) env.TryAdd(v, bundle);
        env.TryAdd("NODE_EXTRA_CA_CERTS", own);
        return layer;
    }
}
