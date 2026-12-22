using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// pi, the coding agent of <c>pi.dev</c> (npm <c>@earendil-works/pi-coding-agent</c>).
/// Installed as <c>pi.dev/install.sh</c> does, without npm: the release's
/// <c>package-lock.json</c> from pi.dev pins every package with its sha512, each tarball is
/// fetched from npm and unpacked to its place under
/// <c>/opt/computerwelt/pi/VERSION/node_modules</c> (no install scripts are run, as the
/// installer's <c>--ignore-scripts</c>), and <c>pi</c> is a wrapper that runs its CLI on the
/// <see cref="NodeJs"/> runtime installed beside it.
/// </summary>
/// <remarks>Set by default: <c>PI_SKIP_VERSION_CHECK=1</c>.</remarks>
public sealed class Pi : AgentCli<Pi>
{
    internal const string Releases = "https://pi.dev/api/installer/releases";
    const string Package = "@earendil-works/pi-coding-agent";
    readonly NodeJs _node = new();
    readonly JsonObject _settings = [];

    /// <summary>pi with the defaults.</summary>
    public Pi() => Env["PI_SKIP_VERSION_CHECK"] = "1";

    /// <inheritdoc />
    public override string Id => "pi";

    /// <inheritdoc />
    public override string Name => "pi";

    /// <inheritdoc />
    public override string Command => "pi";

    private protected override IEnumerable<string> DefaultHosts => [];

    internal override IEnumerable<AgentCli> Dependencies => [_node];

    /// <summary>A provider's API key in its usual variable (<c>anthropic</c>: <c>ANTHROPIC_API_KEY</c>, ...), and its API host allowed.</summary>
    public Pi WithApiKey(string provider, string apiKey)
    {
        (string variable, string host) = Providers.Of(provider);
        AllowUrlHost(host);
        return WithSecretEnvironmentVariable(variable, apiKey);
    }

    /// <summary>The default provider and model (<c>defaultProvider</c>, <c>defaultModel</c> in <c>settings.json</c>).</summary>
    public Pi WithModel(string provider, string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _settings["defaultProvider"] = provider;
        _settings["defaultModel"] = model;
        return WriteSettings();
    }

    /// <summary>Where it keeps its settings and sessions (<c>PI_CODING_AGENT_DIR</c>; default <c>~/.pi/agent</c>).</summary>
    public Pi WithAgentDirectory(string path)
    {
        Files.Remove(SettingsPath);
        WithEnvironmentVariable("PI_CODING_AGENT_DIR", path);
        return WriteSettings();
    }

    /// <summary>No version checks or model-catalogue fetches (<c>PI_OFFLINE=1</c>).</summary>
    public Pi WithOffline() => WithEnvironmentVariable("PI_OFFLINE", "1");

    /// <summary>The Node.js runtime it runs on (a major line, or a pinned version).</summary>
    public Pi WithNodeJs(Action<NodeJs> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_node);
        return this;
    }

    string SettingsPath => (Env.TryGetValue("PI_CODING_AGENT_DIR", out string? dir) ? dir : "~/.pi/agent") + "/settings.json";

    Pi WriteSettings() => _settings.Count == 0 ? this : WithConfigurationFile(SettingsPath, _settings.ToJsonString());

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["pi", "-p", prompt];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode latest = await context.Cache.GetJsonAsync($"{Releases}/latest", "pi-latest.json", immutable: false, ct).ConfigureAwait(false);
        return Install.CleanVersion(latest["version"]?.GetValue<string>() ?? "", $"{Releases}/latest");
    }

    // JavaScript only: one layer for either C library (the runtime is a layer of its own).
    internal override string LayerKey(AgentInstallContext context, string version) => $"pi-{version}";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        JsonNode lockfile = await context.Cache.GetJsonAsync($"{Releases}/{version}/package-lock.json", $"pi-{version}-package-lock.json", immutable: true, ct).ConfigureAwait(false);
        // The lockfile leaves integrity off pi's own packages; the release document carries it.
        JsonNode release = await context.Cache.GetJsonAsync($"{Releases}/{version}", $"pi-{version}-release.json", immutable: true, ct).ConfigureAwait(false);
        var released = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonNode? p in release["packages"]?.AsArray() ?? [])
        {
            if (p?["tarball"]?.GetValue<string>() is string t && p["integrity"]?.GetValue<string>() is string i) released[t] = i;
        }
        string root = $"{InstallRoot}/pi/{version}";
        var work = new List<(string Path, string Url, ExpectedHash Integrity)>();
        foreach ((string path, JsonNode? entry) in lockfile["packages"]?.AsObject() ?? [])
        {
            if (path.Length == 0 || entry is null || entry["link"]?.GetValue<bool>() == true || entry["dev"]?.GetValue<bool>() == true) continue;
            if (!Fits(entry["os"], "linux") || !Fits(entry["cpu"], "arm64") || !Fits(entry["libc"], context.Libc == Libc.Musl ? "musl" : "glibc")) continue;
            string? url = entry["resolved"]?.GetValue<string>();
            string? integrity = entry["integrity"]?.GetValue<string>() ?? (url is null ? null : released.GetValueOrDefault(url));
            if (url is null || integrity is null) throw new AgentInstallException($"pi {version}: {path} has no resolved tarball, or no integrity in the lockfile or the release");
            if (!url.StartsWith(Npm.Registry + "/", StringComparison.Ordinal)) throw new AgentInstallException($"pi {version}: {path} resolves outside the npm registry ({url})");
            if (path.Split('/').Any(s => s is ".." or ".")) throw new AgentInstallException($"pi {version}: '{path}' is not a package path");
            work.Add((path, url, ExpectedHash.FromIntegrity(integrity)));
        }
        context.Log?.Invoke($"pi {version}: {work.Count} packages");
        // Downloads in parallel; each package is extracted into the layer one at a time.
        using var gate = new SemaphoreSlim(1, 1);
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (w, token) =>
        {
            string file = await context.Cache.DownloadAsync(w.Url, w.Integrity, token).ConfigureAwait(false);
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Npm.ExtractPackageAsync(context.Cache, w.Url, w.Integrity, layer, $"{root}/{w.Path}", token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
            _ = file;
        }).ConfigureAwait(false);

        string packageDir = $"{root}/node_modules/{Package}";
        JsonNode manifest = JsonNode.Parse(await layer.ReadFileAsync($"{packageDir}/package.json", ct).ConfigureAwait(false))
            ?? throw new AgentInstallException($"pi {version}: no package.json");
        string bin = manifest["bin"] switch
        {
            JsonObject o => o["pi"]?.GetValue<string>() ?? o.First().Value?.GetValue<string>() ?? "",
            JsonValue v => v.GetValue<string>(),
            _ => "",
        };
        if (bin.Length == 0) throw new AgentInstallException($"pi {version}: the package names no bin");
        // The publisher's words, about to be a line of a script on PATH: a file of the package, as one word.
        string cli = VPath.Parse($"{packageDir}/{bin}").Value;
        if (!cli.StartsWith(packageDir + "/", StringComparison.Ordinal) || bin.Any(char.IsControl))
            throw new AgentInstallException($"pi {version}: its bin '{bin}' is not a file of the package");
        await PackageArchive.WriteTextAsync(layer, "/usr/local/bin/pi",
            $"#!/bin/sh\nexec {NodeJs.Executable} {Install.Shell(cli)} \"$@\"\n", 0b111_101_101, ct).ConfigureAwait(false);
    }

    /// <summary>Whether a lockfile's <c>os</c>/<c>cpu</c>/<c>libc</c> list admits <paramref name="value"/> (absent: all).</summary>
    static bool Fits(JsonNode? list, string value)
    {
        if (list is not JsonArray a || a.Count == 0) return true;
        var items = a.Select(x => x?.GetValue<string>() ?? "").ToList();
        if (items.Contains("!" + value)) return false;
        return items.All(i => i.StartsWith('!')) || items.Contains(value);
    }
}
