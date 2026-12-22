using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// Devin CLI (Cognition). Installed as <c>cli.devin.ai/install.sh</c> does: the release
/// manifest on <c>static.devin.ai</c> names each platform's archive and its sha256; the
/// <c>aarch64-unknown-linux</c> one (a static binary) is unpacked to
/// <c>/opt/computerwelt/devin/VERSION</c>, <c>bin/devin</c> linked as <c>devin</c>.
/// </summary>
/// <remarks>
/// Devin signs in with <c>devin auth login</c>, which keeps its credentials under the
/// user's data folder; there is no documented API-key variable for the CLI. Set what the
/// vendor documents with <see cref="AgentCli{TSelf}.WithEnvironmentVariable"/>.
/// </remarks>
public sealed class Devin : AgentCli<Devin>
{
    internal const string Releases = "https://static.devin.ai/cli";

    /// <inheritdoc />
    public override string Id => "devin";

    /// <inheritdoc />
    public override string Name => "Devin CLI";

    /// <inheritdoc />
    public override string Command => "devin";

    private protected override IEnumerable<string> DefaultHosts => ["*.devin.ai", "devin.ai", "*.cognition.ai", "*.windsurf.com", "*.codeium.com"];

    /// <summary>The model (<c>DEVIN_MODEL</c>).</summary>
    public Devin WithModel(string model) => WithEnvironmentVariable("DEVIN_MODEL", model);

    /// <summary>The permission mode (<c>DEVIN_PERMISSION_MODE</c>: <c>dangerous</c>, <c>accept-edits</c>, <c>smart</c>, <c>autonomous</c>).</summary>
    public Devin WithPermissionMode(string mode) => WithEnvironmentVariable("DEVIN_PERMISSION_MODE", mode);

    /// <summary>A Windsurf API key, which <c>devin acp</c> reads (<c>WINDSURF_API_KEY</c>).</summary>
    public Devin WithWindsurfApiKey(string apiKey) => WithSecretEnvironmentVariable("WINDSURF_API_KEY", apiKey);

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["devin", "-p", prompt, "--permission-mode", "dangerous"];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode m = await context.Cache.GetJsonAsync($"{Releases}/current/manifest.json", "devin-current.json", immutable: false, ct).ConfigureAwait(false);
        return Install.CleanVersion(m["version"]?.GetValue<string>() ?? "", $"{Releases}/current/manifest.json");
    }

    internal override string LayerKey(AgentInstallContext context, string version) => $"devin-{version}-linux-arm64";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        JsonNode m = await context.Cache.GetJsonAsync($"{Releases}/{version}/manifest.json", $"devin-{version}.json", immutable: true, ct).ConfigureAwait(false);
        JsonNode? p = m["platforms"]?["aarch64-unknown-linux"];
        string? url = p?["url"]?.GetValue<string>();
        string? sha = p?["sha256"]?.GetValue<string>();
        if (url is null || sha is null) throw new AgentInstallException($"Devin {version} has no aarch64-unknown-linux build");
        string file = await context.Cache.DownloadAsync(url, ExpectedHash.Sha256(sha), ct).ConfigureAwait(false);
        string root = $"{InstallRoot}/devin/{version}";
        await using (Stream s = File.OpenRead(file))
            await PackageArchive.ExtractAsync(s, layer, path => root + "/" + path, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, $"{root}/bin/devin", "devin", ct).ConfigureAwait(false);
    }
}
