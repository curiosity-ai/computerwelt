using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>The C library of the image an agent is installed into, which picks a vendor's build.</summary>
public enum Libc
{
    /// <summary>glibc (Debian, Ubuntu, the <c>-slim</c> images).</summary>
    Gnu,

    /// <summary>musl (Alpine).</summary>
    Musl,
}

/// <summary>What installing a tool needs: the cache, the image's C library, and a way to run a build step in a container of the image.</summary>
internal sealed class AgentInstallContext
{
    public required AgentPackageCache Cache { get; init; }
    public required ContainerImage Image { get; init; }
    public required Libc Libc { get; init; }
    public Action<string>? Log { get; init; }

    /// <summary>Starts a container of the image with a network reaching <c>hosts</c>, and <c>output</c> mounted at /out.</summary>
    public required Func<IReadOnlyList<string>, IFileSystem, CancellationToken, Task<Container>> StartBuilder { get; init; }

    public string Platform => Libc == Libc.Musl ? "linux-arm64-musl" : "linux-arm64";
}

/// <summary>
/// A coding-agent CLI to install in an <see cref="AgentEnvironment"/>: where its vendor
/// publishes it, how its files are laid out, and how it is configured. Every setting is an
/// environment variable or a configuration file the CLI reads, set fluently
/// (<see cref="AgentCli{TSelf}"/>), and applied to every process of the environment.
/// </summary>
public abstract class AgentCli
{
    /// <summary>Where the tools' files go in the container.</summary>
    public const string InstallRoot = "/opt/computerwelt";

    private protected readonly Dictionary<string, string> Env = new(StringComparer.Ordinal);
    private protected readonly HashSet<string> Secrets = new(StringComparer.Ordinal);
    private protected readonly Dictionary<string, string> Files = new(StringComparer.Ordinal);
    private protected readonly List<string> Hosts = [];

    /// <summary>A short id (<c>claude</c>, <c>codex</c>, ...), used in cache keys.</summary>
    public abstract string Id { get; }

    /// <summary>The product's name.</summary>
    public abstract string Name { get; }

    /// <summary>The command it is run by, on the container's PATH.</summary>
    public abstract string Command { get; }

    /// <summary>The version to install, or null for the vendor's current release.</summary>
    public string? Version { get; private protected set; }

    /// <summary>The version installed, once the environment has started.</summary>
    public string? InstalledVersion { get; internal set; }

    /// <summary>The environment variables it gets (and every other process of the environment).</summary>
    public IReadOnlyDictionary<string, string> EnvironmentVariables => Env;

    /// <summary>Those of <see cref="EnvironmentVariables"/> whose values are secrets: the keys and tokens it was given.</summary>
    public IReadOnlyCollection<string> SecretVariables => Secrets;

    /// <summary>Configuration files written into the container (absolute paths; <c>~</c> is the user's home).</summary>
    public IReadOnlyDictionary<string, string> ConfigurationFiles => Files;

    /// <summary>The hosts its network needs: the vendor's API, sign-in, and any base URL given.</summary>
    public IReadOnlyList<string> AllowedHosts => [.. DefaultHosts, .. Hosts];

    /// <summary>The hosts it reaches by default.</summary>
    private protected abstract IEnumerable<string> DefaultHosts { get; }

    /// <summary>The tools it needs installed beside it (the Node.js runtime for a JavaScript CLI).</summary>
    internal virtual IEnumerable<AgentCli> Dependencies => [];

    /// <summary>The command line that runs one prompt non-interactively, with every tool allowed (the container is the sandbox).</summary>
    public abstract IReadOnlyList<string> PromptCommand(string prompt);

    /// <summary>The command line that prints its version.</summary>
    public virtual IReadOnlyList<string> VersionCommand => [Command, "--version"];

    /// <summary>The vendor's current version (asked of the vendor, or the copy cached when it cannot be reached).</summary>
    internal abstract Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct);

    /// <summary>The cache key of the finished layer of <paramref name="version"/>.</summary>
    internal virtual string LayerKey(AgentInstallContext context, string version) => $"{Id}-{version}-{context.Platform}";

    /// <summary>Downloads (through the cache) and lays out <paramref name="version"/> in <paramref name="layer"/>.</summary>
    internal abstract Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct);

    /// <summary>Adds a host its network may reach, from a URL or a host pattern.</summary>
    private protected void AllowUrlHost(string urlOrHost)
    {
        if (Uri.TryCreate(urlOrHost, UriKind.Absolute, out Uri? u) && u.Host.Length > 0)
            Hosts.Add(u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}");
        else Hosts.Add(urlOrHost);
    }

    /// <inheritdoc />
    public override string ToString() => Version is null ? Name : $"{Name} {Version}";
}

/// <summary>The fluent settings every agent CLI has.</summary>
public abstract class AgentCli<TSelf> : AgentCli where TSelf : AgentCli<TSelf>
{
    TSelf Self => (TSelf)this;

    /// <summary>Installs <paramref name="version"/> rather than the current release (no version lookup: offline once cached).</summary>
    public TSelf WithVersion(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!char.IsAsciiLetterOrDigit(version[0]) || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_'))
            throw new ArgumentException($"'{version}' is not a version", nameof(version));
        Version = version;
        return Self;
    }

    /// <summary>An environment variable for the CLI (any the vendor documents; these win over the ones the fluent settings set).</summary>
    public TSelf WithEnvironmentVariable(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Env[name] = value ?? throw new ArgumentNullException(nameof(value));
        return Self;
    }

    /// <summary>The same for a secret, whose value a snapshot of the container leaves out (<see cref="ContainerBuilder.WithSecretEnvironmentVariable"/>).</summary>
    public TSelf WithSecretEnvironmentVariable(string name, string value)
    {
        WithEnvironmentVariable(name, value);
        Secrets.Add(name);
        return Self;
    }

    /// <summary>A configuration file, written into the container before anything runs (<c>~/</c> is the user's home).</summary>
    public TSelf WithConfigurationFile(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!(path.StartsWith('/') || path.StartsWith("~/", StringComparison.Ordinal))) throw new ArgumentException("an absolute path, or one under ~/", nameof(path));
        if (path.Split('/').Any(s => s is ".." or ".")) throw new ArgumentException($"'{path}' has a '.' or '..' component", nameof(path));
        Files[path] = content ?? throw new ArgumentNullException(nameof(content));
        return Self;
    }

    /// <summary>More hosts the CLI's network may reach (<c>host</c>, <c>host:port</c>, <c>*.domain</c>, or a URL).</summary>
    public TSelf WithAllowedHosts(params string[] hosts)
    {
        foreach (string h in hosts) AllowUrlHost(h);
        return Self;
    }
}
