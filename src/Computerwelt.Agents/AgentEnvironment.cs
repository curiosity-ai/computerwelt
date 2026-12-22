using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Agents;

/// <summary>What setting up one tool did.</summary>
public sealed record AgentInstallResult(AgentCli Agent, string Version, string LayerKey, bool FromCache, TimeSpan Elapsed);

/// <summary>
/// A container with coding-agent CLIs installed and configured: the image
/// (<c>python:3.14-slim</c> by default), one read-only layer per CLI from the
/// <see cref="AgentPackageCache"/>, their configuration files, a workspace, and a network
/// that reaches the hosts the CLIs need and nothing else.
/// </summary>
/// <example>
/// <code>
/// await using AgentEnvironment env = await AgentEnvironment.CreateBuilder()
///     .WithClaudeCode(c => c.WithApiKey(key).WithModel("sonnet"))
///     .WithCodex(c => c.WithApiKey(openAiKey))
///     .WithWorkspace(bash.FileSystem)
///     .StartAsync();
/// ExecResult r = await env.RunPromptAsync&lt;ClaudeCode&gt;("fix the failing test");
/// </code>
/// </example>
public sealed class AgentEnvironment : IAsyncDisposable
{
    readonly IDisposable[] _owned;

    internal AgentEnvironment(Container container, IReadOnlyList<AgentCli> agents, IReadOnlyList<AgentInstallResult> installs, string workspace, IDisposable[] owned)
    {
        Container = container;
        Agents = agents;
        Installs = installs;
        WorkspacePath = workspace;
        _owned = owned;
    }

    /// <summary>A builder.</summary>
    public static AgentEnvironmentBuilder CreateBuilder() => new();

    /// <summary>The container the agents run in.</summary>
    public Container Container { get; }

    /// <summary>The agents installed (not the runtimes they need).</summary>
    public IReadOnlyList<AgentCli> Agents { get; }

    /// <summary>Every tool set up, the runtimes included, with its version and whether it came from the cache.</summary>
    public IReadOnlyList<AgentInstallResult> Installs { get; }

    /// <summary>The workspace's path in the container, where processes start.</summary>
    public string WorkspacePath { get; }

    /// <summary>The agent of type <typeparamref name="T"/>; throws when it was not installed.</summary>
    public T Get<T>() where T : AgentCli =>
        Agents.OfType<T>().FirstOrDefault() ?? throw new InvalidOperationException($"no {typeof(T).Name} in this environment");

    /// <summary>Runs <paramref name="script"/> with <c>/bin/sh -c</c> in the workspace.</summary>
    public ValueTask<ExecResult> ExecAsync(string script, ContainerExecOptions? options = null, CancellationToken cancellationToken = default) =>
        Container.ExecAsync(script, options, cancellationToken);

    /// <summary>Runs a command in the workspace.</summary>
    public ValueTask<ExecResult> RunAsync(IReadOnlyList<string> command, ContainerExecOptions? options = null, CancellationToken cancellationToken = default) =>
        Container.RunAsync(command, options, cancellationToken);

    /// <summary>Runs one prompt with <paramref name="agent"/>, non-interactively, every tool allowed (<see cref="AgentCli.PromptCommand"/>).</summary>
    public ValueTask<ExecResult> RunPromptAsync(AgentCli agent, string prompt, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrEmpty(prompt);
        if (!Agents.Contains(agent)) throw new ArgumentException($"{agent.Name} is not installed in this environment", nameof(agent));
        return Container.RunAsync(agent.PromptCommand(prompt), options, cancellationToken);
    }

    /// <summary>Runs one prompt with the agent of type <typeparamref name="T"/>.</summary>
    public ValueTask<ExecResult> RunPromptAsync<T>(string prompt, ContainerExecOptions? options = null, CancellationToken cancellationToken = default) where T : AgentCli =>
        RunPromptAsync(Get<T>(), prompt, options, cancellationToken);

    /// <summary>Opens a terminal on <paramref name="agent"/>'s interactive interface.</summary>
    public Task<GuestPty> OpenTerminalAsync(AgentCli? agent = null, GuestPtyOptions? terminal = null, CancellationToken cancellationToken = default) =>
        Container.OpenTerminalAsync(agent is null ? null : [agent.Command], null, terminal, cancellationToken);

    /// <summary>Stops the container.</summary>
    public async ValueTask DisposeAsync()
    {
        await Container.DisposeAsync().ConfigureAwait(false);
        foreach (IDisposable d in _owned) d.Dispose();
    }
}

/// <summary>Builds an <see cref="AgentEnvironment"/>, fluently.</summary>
public sealed class AgentEnvironmentBuilder
{
    /// <summary>The default image: Debian with Python 3.14 and glibc, which every supported CLI runs on.</summary>
    public const string DefaultImage = "python:3.14-slim";

    readonly List<AgentCli> _agents = [];
    readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    readonly List<string> _hosts = [];
    readonly List<string> _trusted = [];
    readonly List<Action<ContainerBuilder>> _configure = [];
    string _image = DefaultImage;
    string? _cacheDirectory;
    ImageStore? _store;
    AgentPackageCache? _cache;
    bool _offline;
    bool _network = true;
    Uri? _proxy;
    IFileSystem? _workspace;
    string _workspacePath = "/workspace";
    int _memory = 2048;
    int _cpus = ContainerBuilder.DefaultCpus;
    ExecutionLimits _limits = new() { Timeout = TimeSpan.FromMinutes(30), MaxOutputBytes = 64_000_000 };
    Action<string>? _log;

    internal AgentEnvironmentBuilder() { }

    /// <summary>The image the agents run in; default <see cref="DefaultImage"/>.</summary>
    public AgentEnvironmentBuilder WithImage(string image)
    {
        _ = ImageReference.Parse(image);
        _image = image;
        return this;
    }

    /// <summary>One folder for everything downloaded: images in <c>images/</c>, agent packages in <c>agents/</c>.</summary>
    public AgentEnvironmentBuilder WithCacheDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _cacheDirectory = directory;
        return this;
    }

    /// <summary>The image cache (over <see cref="WithCacheDirectory"/>).</summary>
    public AgentEnvironmentBuilder WithImageStore(ImageStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        return this;
    }

    /// <summary>The agent package cache (over <see cref="WithCacheDirectory"/>).</summary>
    public AgentEnvironmentBuilder WithPackageCache(AgentPackageCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        return this;
    }

    /// <summary>Nothing downloaded: the image and every package must be cached (pin versions, or have seen them before).</summary>
    public AgentEnvironmentBuilder WithOffline(bool offline = true)
    {
        _offline = offline;
        return this;
    }

    /// <summary>Installs <paramref name="agent"/> (any <see cref="AgentCli"/>, configured).</summary>
    public AgentEnvironmentBuilder WithAgent(AgentCli agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (_agents.Any(a => a.Id == agent.Id)) throw new ArgumentException($"{agent.Name} is already added", nameof(agent));
        _agents.Add(agent);
        return this;
    }

    AgentEnvironmentBuilder Add<T>(Action<T>? configure) where T : AgentCli, new()
    {
        var a = new T();
        configure?.Invoke(a);
        return WithAgent(a);
    }

    /// <summary>Claude Code (Anthropic), configured by <paramref name="configure"/>.</summary>
    public AgentEnvironmentBuilder WithClaudeCode(Action<ClaudeCode>? configure = null) => Add(configure);

    /// <summary>OpenAI Codex CLI.</summary>
    public AgentEnvironmentBuilder WithCodex(Action<Codex>? configure = null) => Add(configure);

    /// <summary>GitHub Copilot CLI.</summary>
    public AgentEnvironmentBuilder WithCopilot(Action<Copilot>? configure = null) => Add(configure);

    /// <summary>Mistral Vibe.</summary>
    public AgentEnvironmentBuilder WithMistralVibe(Action<MistralVibe>? configure = null) => Add(configure);

    /// <summary>pi (pi.dev), with the Node.js runtime it runs on.</summary>
    public AgentEnvironmentBuilder WithPi(Action<Pi>? configure = null) => Add(configure);

    /// <summary>OpenCode.</summary>
    public AgentEnvironmentBuilder WithOpenCode(Action<OpenCode>? configure = null) => Add(configure);

    /// <summary>Grok Build (xAI).</summary>
    public AgentEnvironmentBuilder WithGrok(Action<Grok>? configure = null) => Add(configure);

    /// <summary>Devin CLI (Cognition).</summary>
    public AgentEnvironmentBuilder WithDevin(Action<Devin>? configure = null) => Add(configure);

    /// <summary>Node.js on the PATH, for the agents' own use (pi brings its own runtime either way).</summary>
    public AgentEnvironmentBuilder WithNodeJs(Action<NodeJs>? configure = null) =>
        Add<NodeJs>(n => { n.WithCommandLink(); configure?.Invoke(n); });

    /// <summary>The workspace: <paramref name="fileSystem"/> mounted at <paramref name="path"/> (default <c>/workspace</c>), where processes start.</summary>
    public AgentEnvironmentBuilder WithWorkspace(IFileSystem fileSystem, string path = "/workspace")
    {
        _workspace = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _workspacePath = path;
        return this;
    }

    /// <summary>An environment variable for every process (wins over the agents' own settings).</summary>
    public AgentEnvironmentBuilder WithEnvironmentVariable(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _env[name] = value ?? throw new ArgumentNullException(nameof(value));
        return this;
    }

    /// <summary>More hosts the network reaches, beside the agents' own (<c>host</c>, <c>host:port</c>, <c>*.domain</c>).</summary>
    public AgentEnvironmentBuilder WithAllowedHosts(params string[] hosts)
    {
        _hosts.AddRange(hosts);
        return this;
    }

    /// <summary>No network at all (the agents can then only run against a host route or not at all).</summary>
    public AgentEnvironmentBuilder WithoutNetwork()
    {
        _network = false;
        return this;
    }

    /// <summary>Carries the guest's connections through an HTTP proxy (<see cref="NetworkOptions.HttpProxy"/>).</summary>
    public AgentEnvironmentBuilder WithHttpProxy(Uri proxy)
    {
        _proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
        return this;
    }

    /// <summary>Carries the guest's connections through this host's own proxy (<c>HTTPS_PROXY</c>), when it has one.</summary>
    public AgentEnvironmentBuilder WithSystemProxy()
    {
        _proxy = DirectBackend.SystemProxy;
        return this;
    }

    /// <summary>Root certificates (PEM) the container trusts beside the image's (<see cref="ContainerBuilder.WithTrustedCertificates"/>).</summary>
    public AgentEnvironmentBuilder WithTrustedCertificates(string pem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pem);
        _trusted.Add(pem);
        return this;
    }

    /// <summary>Guest memory in MiB; default 2048 (Node and the native CLIs are large).</summary>
    public AgentEnvironmentBuilder WithMemory(int mebibytes)
    {
        _memory = mebibytes;
        return this;
    }

    /// <summary>Guest CPUs (<see cref="ContainerBuilder.WithCpus(int)"/>); default <see cref="ContainerBuilder.DefaultCpus"/>.</summary>
    public AgentEnvironmentBuilder WithCpus(int cpus)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cpus, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cpus, Kernel.MaxCpus);
        _cpus = cpus;
        return this;
    }

    /// <summary>The limits each command runs under; default a 30-minute timeout.</summary>
    public AgentEnvironmentBuilder WithLimits(ExecutionLimits limits)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        return this;
    }

    /// <summary>Where progress messages go.</summary>
    public AgentEnvironmentBuilder WithLog(Action<string> log)
    {
        _log = log;
        return this;
    }

    /// <summary>Anything else for the container (volumes, host commands, a user).</summary>
    public AgentEnvironmentBuilder ConfigureContainer(Action<ContainerBuilder> configure)
    {
        _configure.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
        return this;
    }

    /// <summary>
    /// Downloads (or finds cached) the image and every tool, and builds each tool's layer,
    /// without starting the environment: run once, and later starts need no network.
    /// </summary>
    public async Task<IReadOnlyList<AgentInstallResult>> PrepareAsync(CancellationToken cancellationToken = default)
    {
        (ImageStore store, AgentPackageCache cache, List<IDisposable> owned) = Caches();
        try
        {
            ContainerImage image = await PullAsync(store, cancellationToken).ConfigureAwait(false);
            (List<AgentInstallResult> results, _) = await InstallAsync(store, cache, image, cancellationToken).ConfigureAwait(false);
            return results;
        }
        finally
        {
            foreach (IDisposable d in owned) d.Dispose();
        }
    }

    /// <summary>Sets up every tool (from the cache when it can) and starts the environment.</summary>
    public async Task<AgentEnvironment> StartAsync(CancellationToken cancellationToken = default)
    {
        (ImageStore store, AgentPackageCache cache, List<IDisposable> owned) = Caches();
        try
        {
            ContainerImage image = await PullAsync(store, cancellationToken).ConfigureAwait(false);
            (List<AgentInstallResult> results, List<IFileSystem> layers) = await InstallAsync(store, cache, image, cancellationToken).ConfigureAwait(false);
            IFileSystem root = await image.GetRootFileSystemAsync(cancellationToken).ConfigureAwait(false);
            IFileSystem? config = await ConfigLayerAsync(root, cancellationToken).ConfigureAwait(false);

            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (AgentCli a in Expand())
                foreach ((string k, string v) in a.EnvironmentVariables) env[k] = v;
            foreach ((string k, string v) in _env) env[k] = v;

            ContainerBuilder b = Configure(Container.Create(image).WithImageStore(store), Hosts());
            foreach (IFileSystem layer in layers) b.WithLayer(layer);
            if (config is not null) b.WithLayer(config);
            b.WithEnvironment(env);
            foreach (string name in Expand().SelectMany(a => a.SecretVariables).Distinct(StringComparer.Ordinal)) b.WithSecretEnvironmentVariable(name, env[name]);
            if (_workspace is not null) b.WithVolume(_workspacePath, _workspace);
            b.WithWorkingDirectory(_workspacePath);
            foreach (Action<ContainerBuilder> c in _configure) c(b);
            _log?.Invoke("starting the container");
            Container container = await b.StartAsync(cancellationToken).ConfigureAwait(false);
            return new AgentEnvironment(container, [.. _agents], results, _workspacePath, [.. owned]);
        }
        catch
        {
            foreach (IDisposable d in owned) d.Dispose();
            throw;
        }
    }

    (ImageStore, AgentPackageCache, List<IDisposable>) Caches()
    {
        var owned = new List<IDisposable>();
        ImageStore store = _store ?? new ImageStore(_cacheDirectory is null ? null : Path.Combine(_cacheDirectory, "images"));
        if (_store is null) owned.Add(store);
        AgentPackageCache cache = _cache ?? new AgentPackageCache(_cacheDirectory is null ? null : Path.Combine(_cacheDirectory, "agents")) { Offline = _offline, Log = _log };
        if (_cache is null) owned.Add(cache);
        return (store, cache, owned);
    }

    async Task<ContainerImage> PullAsync(ImageStore store, CancellationToken ct)
    {
        _log?.Invoke($"image {_image}");
        return await store.PullAsync(_image, _offline ? PullPolicy.Never : PullPolicy.IfNotPresent, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>The agents and the runtimes they need, runtimes first, each once.</summary>
    List<AgentCli> Expand()
    {
        var list = new List<AgentCli>();
        void Visit(AgentCli a)
        {
            foreach (AgentCli d in a.Dependencies) Visit(d);
            if (!list.Any(x => x.Id == a.Id)) list.Add(a);
        }
        foreach (AgentCli a in _agents) Visit(a);
        return list;
    }

    List<string> Hosts()
    {
        var hosts = new List<string>();
        foreach (AgentCli a in Expand()) hosts.AddRange(a.AllowedHosts);
        hosts.AddRange(_hosts);
        return [.. hosts.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    ContainerBuilder Configure(ContainerBuilder b, IReadOnlyList<string> hosts)
    {
        if (_log is not null) b.WithLog(_log);
        b.WithMemory(_memory).WithCpus(_cpus).WithLimits(_limits);
        if (_network) b.WithNetwork(new NetworkOptions { AllowedHosts = [.. hosts], HttpProxy = _proxy });
        foreach (string pem in _trusted) b.WithTrustedCertificates(pem);
        return b;
    }

    async Task<(List<AgentInstallResult>, List<IFileSystem>)> InstallAsync(ImageStore store, AgentPackageCache cache, ContainerImage image, CancellationToken ct)
    {
        IFileSystem root = await image.GetRootFileSystemAsync(ct).ConfigureAwait(false);
        Libc libc = await root.ExistsAsync("/lib/ld-musl-aarch64.so.1", ct).ConfigureAwait(false) ? Libc.Musl : Libc.Gnu;
        var context = new AgentInstallContext
        {
            Cache = cache,
            Image = image,
            Libc = libc,
            Log = _log,
            StartBuilder = (hosts, output, token) =>
            {
                if (_offline) throw new AgentInstallException("a tool must be built with the network, and the environment is offline");
                ContainerBuilder b = Configure(Container.Create(image).WithImageStore(store), hosts)
                    .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromMinutes(60), MaxOutputBytes = 64_000_000 })
                    .WithVolume("/out", output)
                    .WithWorkingDirectory("/tmp");
                if (!_network) b.WithNetwork(new NetworkOptions { AllowedHosts = [.. hosts], HttpProxy = _proxy });
                return b.StartAsync(token);
            },
        };
        var results = new List<AgentInstallResult>();
        var layers = new List<IFileSystem>();
        foreach (AgentCli tool in Expand())
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string version = tool.Version ?? await tool.ResolveVersionAsync(context, ct).ConfigureAwait(false);
            string key = tool.LayerKey(context, version);
            IFileSystem? layer = await cache.TryLoadLayerAsync(key, ct).ConfigureAwait(false);
            bool cached = layer is not null;
            if (layer is null)
            {
                _log?.Invoke($"installing {tool.Name} {version}");
                InMemoryFileSystem fresh = PackageArchive.NewLayer();
                await tool.BuildLayerAsync(context, version, fresh, ct).ConfigureAwait(false);
                await cache.SaveLayerAsync(key, fresh, ct).ConfigureAwait(false);
                layer = fresh;
            }
            else _log?.Invoke($"{tool.Name} {version}: cached");
            tool.InstalledVersion = version;
            layers.Add(new ReadOnlyFileSystem(layer));
            results.Add(new AgentInstallResult(tool, version, key, cached, sw.Elapsed));
        }
        return (results, layers);
    }

    /// <summary>The agents' configuration files as one layer (<c>~</c> is the home of the image's user), or null when there are none.</summary>
    async Task<IFileSystem?> ConfigLayerAsync(IFileSystem root, CancellationToken ct)
    {
        var files = Expand().SelectMany(a => a.ConfigurationFiles).ToList();
        if (files.Count == 0) return null;
        string home = "/root";
        var layer = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 64 << 20, MaxFileBytes = 16 << 20 });
        foreach ((string path, string content) in files)
        {
            string p = path.StartsWith("~/", StringComparison.Ordinal) ? home + path[1..] : path;
            await PackageArchive.WriteTextAsync(layer, VPath.Parse(p).Value, content, 0b110_100_100, ct).ConfigureAwait(false);
        }
        _ = root;
        return layer;
    }
}
