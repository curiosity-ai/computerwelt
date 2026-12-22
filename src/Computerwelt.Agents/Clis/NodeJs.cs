using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// The Node.js runtime, for the CLIs written in JavaScript (pi). Installed from
/// <c>nodejs.org</c>: the newest release of a major line (22 by default) from
/// <c>dist/index.json</c>, its <c>linux-arm64</c> archive checked against the release's
/// <c>SHASUMS256.txt</c>, <c>bin/node</c> kept at <c>/opt/computerwelt/node/VERSION</c>
/// with <c>/opt/computerwelt/node/current</c> pointing at it. nodejs.org publishes no
/// musl build for arm64, so this needs a glibc image.
/// </summary>
public sealed class NodeJs : AgentCli<NodeJs>
{
    internal const string Dist = "https://nodejs.org/dist";

    /// <summary>The <c>node</c> every installed JavaScript CLI runs on.</summary>
    public const string Executable = InstallRoot + "/node/current/bin/node";

    int _major = 22;
    bool _link;

    /// <inheritdoc />
    public override string Id => "node";

    /// <inheritdoc />
    public override string Name => "Node.js";

    /// <inheritdoc />
    public override string Command => _link ? "node" : Executable;

    private protected override IEnumerable<string> DefaultHosts => [];

    /// <summary>The major release line when no version is pinned (default 22).</summary>
    public NodeJs WithMajorVersion(int major)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(major, 18);
        _major = major;
        return this;
    }

    /// <summary>Links <c>node</c> into <c>/usr/local/bin</c> too (by default it is only the CLIs' runtime).</summary>
    public NodeJs WithCommandLink(bool link = true)
    {
        _link = link;
        return this;
    }

    /// <summary>Node.js runs no prompts.</summary>
    public override IReadOnlyList<string> PromptCommand(string prompt) => throw new NotSupportedException("Node.js is a runtime, not an agent");

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode index = await context.Cache.GetJsonAsync($"{Dist}/index.json", "node-index.json", immutable: false, ct).ConfigureAwait(false);
        foreach (JsonNode? release in index.AsArray())
        {
            string? v = release?["version"]?.GetValue<string>();
            bool arm = (release?["files"] as JsonArray)?.Any(f => f?.GetValue<string>() == "linux-arm64") == true;
            if (v is not null && arm && v.StartsWith($"v{_major}.", StringComparison.Ordinal)) return Install.CleanVersion(v, $"{Dist}/index.json");
        }
        throw new AgentInstallException($"nodejs.org has no linux-arm64 release of Node.js {_major}");
    }

    internal override string LayerKey(AgentInstallContext context, string version) => $"node-{version}-{context.Platform}{(_link ? "-linked" : "")}";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        if (context.Libc == Libc.Musl)
            throw new AgentInstallException("nodejs.org has no musl build for arm64: use a glibc image (Debian), or one that ships Node.js");
        string name = $"node-v{version}-linux-arm64.tar.gz";
        string sums = await context.Cache.GetTextAsync($"{Dist}/v{version}/SHASUMS256.txt", $"node-{version}-SHASUMS256.txt", immutable: true, ct).ConfigureAwait(false);
        string? line = sums.Split('\n').FirstOrDefault(l => l.TrimEnd().EndsWith("  " + name, StringComparison.Ordinal));
        if (line is null) throw new AgentInstallException($"Node.js {version}: {name} is not in SHASUMS256.txt");
        string file = await context.Cache.DownloadAsync($"{Dist}/v{version}/{name}", ExpectedHash.Sha256(line[..64]), ct).ConfigureAwait(false);
        string root = $"{InstallRoot}/node/{version}";
        string prefix = $"node-v{version}-linux-arm64/bin/node";
        await using (Stream s = File.OpenRead(file))
            await PackageArchive.ExtractAsync(s, layer, path => path == prefix ? root + "/bin/node" : null, ct).ConfigureAwait(false);
        await layer.ChangeModeAsync($"{root}/bin/node", 0b111_101_101, ct).ConfigureAwait(false);
        await PackageArchive.LinkAsync(layer, version, $"{InstallRoot}/node/current", ct).ConfigureAwait(false);
        if (_link) await PackageArchive.LinkAsync(layer, Executable, "/usr/local/bin/node", ct).ConfigureAwait(false);
    }
}
