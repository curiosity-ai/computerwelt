using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// Grok Build, xAI's coding agent CLI. Installed as <c>x.ai/cli/unified/install.sh</c>
/// does: the current version from <c>x.ai/cli/unified/latest</c>, then the static aarch64
/// binary <c>agent-host-VERSION-linux-aarch64</c> checked against its published
/// <c>.sha256</c>, placed at <c>/opt/computerwelt/grok/VERSION/agent-host</c> and linked as
/// <c>grok</c>.
/// </summary>
public sealed class Grok : AgentCli<Grok>
{
    internal const string Releases = "https://x.ai/cli/unified";
    bool _autoUpdate;
    string? _model;

    /// <summary>Grok with the defaults: auto-update off (<c>[cli] auto_update = false</c> in <c>$GROK_HOME/config.toml</c>).</summary>
    public Grok() => WriteConfig();

    /// <inheritdoc />
    public override string Id => "grok";

    /// <inheritdoc />
    public override string Name => "Grok Build";

    /// <inheritdoc />
    public override string Command => "grok";

    private protected override IEnumerable<string> DefaultHosts => ["api.x.ai", "x.ai", "accounts.x.ai", "auth.x.ai", "grok.com"];

    /// <summary>An xAI API key (<c>XAI_API_KEY</c>).</summary>
    public Grok WithApiKey(string apiKey) => WithSecretEnvironmentVariable("XAI_API_KEY", apiKey);

    /// <summary>The model (<c>model</c> in <c>$GROK_HOME/config.toml</c>; <c>-m</c> overrides it).</summary>
    public Grok WithModel(string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = model;
        return WriteConfig();
    }

    /// <summary>Where it keeps its configuration and sessions (<c>GROK_HOME</c>; default <c>~/.grok</c>).</summary>
    public Grok WithHome(string path)
    {
        Files.Remove(ConfigPath);
        WithEnvironmentVariable("GROK_HOME", path);
        return WriteConfig();
    }

    /// <summary>Lets it update itself (off by default: the host pins what runs).</summary>
    public Grok WithAutoUpdate(bool enabled = true)
    {
        _autoUpdate = enabled;
        return WriteConfig();
    }

    string ConfigPath => (Env.TryGetValue("GROK_HOME", out string? home) ? home : "~/.grok") + "/config.toml";

    Grok WriteConfig()
    {
        string toml = (_model is null ? "" : $"model = {Install.Toml(_model)}\n") + $"[cli]\nauto_update = {(_autoUpdate ? "true" : "false")}\n";
        return WithConfigurationFile(ConfigPath, toml);
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["grok", "-p", prompt, "--always-approve", "--no-auto-update"];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct) =>
        Install.CleanVersion(await context.Cache.GetTextAsync($"{Releases}/latest", "grok-latest.txt", immutable: false, ct).ConfigureAwait(false), $"{Releases}/latest");

    // A static binary: one layer for either C library.
    internal override string LayerKey(AgentInstallContext context, string version) => $"grok-{version}-linux-arm64";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        string name = $"agent-host-{version}-linux-aarch64";
        string shaUrl = $"{Releases}/{name}.sha256";
        ExpectedHash hash = Install.Sha256File(await context.Cache.GetTextAsync(shaUrl, $"grok-{version}.sha256", immutable: true, ct).ConfigureAwait(false), shaUrl);
        string file = await context.Cache.DownloadAsync($"{Releases}/{name}", hash, ct).ConfigureAwait(false);
        string target = $"{InstallRoot}/grok/{version}/agent-host";
        await PackageArchive.WriteAsync(layer, target, await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false), 0b111_101_101, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, target, "grok", ct).ConfigureAwait(false);
    }
}
