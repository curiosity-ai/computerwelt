using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// Claude Code (Anthropic). Installed as its native installer does
/// (<c>claude.ai/install.sh</c>): the release's <c>manifest.json</c> from
/// <c>downloads.claude.ai</c> names the binary of each platform and its sha256; the
/// <c>linux-arm64</c> or <c>linux-arm64-musl</c> one goes to
/// <c>/opt/computerwelt/claude/VERSION/claude</c>, linked as <c>claude</c>.
/// </summary>
/// <remarks>
/// Set by default: <c>DISABLE_AUTOUPDATER=1</c> (the version is the host's choice),
/// <c>DISABLE_TELEMETRY=1</c>, <c>DISABLE_ERROR_REPORTING=1</c>, and <c>IS_SANDBOX=1</c>,
/// which lets <c>--dangerously-skip-permissions</c> run as root: the container is the sandbox.
/// </remarks>
public sealed class ClaudeCode : AgentCli<ClaudeCode>
{
    internal const string Releases = "https://downloads.claude.ai/claude-code-releases";
    string _channel = "latest";

    /// <summary>Claude Code with the defaults.</summary>
    public ClaudeCode()
    {
        Env["DISABLE_AUTOUPDATER"] = "1";
        Env["DISABLE_TELEMETRY"] = "1";
        Env["DISABLE_ERROR_REPORTING"] = "1";
        Env["IS_SANDBOX"] = "1";
    }

    /// <inheritdoc />
    public override string Id => "claude";

    /// <inheritdoc />
    public override string Name => "Claude Code";

    /// <inheritdoc />
    public override string Command => "claude";

    private protected override IEnumerable<string> DefaultHosts => ["api.anthropic.com", "claude.ai", "console.anthropic.com", "platform.claude.com"];

    /// <summary>The release channel when no version is pinned: <c>latest</c> (default) or <c>stable</c>.</summary>
    public ClaudeCode WithChannel(string channel)
    {
        if (channel is not ("latest" or "stable")) throw new ArgumentException("the channel is 'latest' or 'stable'", nameof(channel));
        _channel = channel;
        return this;
    }

    /// <summary>An Anthropic API key (<c>ANTHROPIC_API_KEY</c>).</summary>
    public ClaudeCode WithApiKey(string apiKey) => WithSecretEnvironmentVariable("ANTHROPIC_API_KEY", apiKey);

    /// <summary>A bearer token for a gateway (<c>ANTHROPIC_AUTH_TOKEN</c>).</summary>
    public ClaudeCode WithAuthToken(string token) => WithSecretEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", token);

    /// <summary>Another API endpoint, a gateway or proxy (<c>ANTHROPIC_BASE_URL</c>); its host is allowed.</summary>
    public ClaudeCode WithBaseUrl(string url)
    {
        AllowUrlHost(url);
        return WithEnvironmentVariable("ANTHROPIC_BASE_URL", url);
    }

    /// <summary>The model (<c>ANTHROPIC_MODEL</c>): an alias such as <c>sonnet</c> or a model id.</summary>
    public ClaudeCode WithModel(string model) => WithEnvironmentVariable("ANTHROPIC_MODEL", model);

    /// <summary>The model background tasks use (<c>ANTHROPIC_DEFAULT_HAIKU_MODEL</c>).</summary>
    public ClaudeCode WithSmallFastModel(string model) => WithEnvironmentVariable("ANTHROPIC_DEFAULT_HAIKU_MODEL", model);

    /// <summary>Where its settings and sessions are kept (<c>CLAUDE_CONFIG_DIR</c>; default <c>~/.claude</c>).</summary>
    public ClaudeCode WithConfigDirectory(string path) => WithEnvironmentVariable("CLAUDE_CONFIG_DIR", path);

    /// <summary>Turns off every request that is not the model's (<c>CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1</c>).</summary>
    public ClaudeCode WithoutNonessentialTraffic() => WithEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC", "1");

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["claude", "-p", prompt, "--dangerously-skip-permissions"];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        string url = $"{Releases}/{_channel}";
        return Install.CleanVersion(await context.Cache.GetTextAsync(url, $"claude-{_channel}.txt", immutable: false, ct).ConfigureAwait(false), url);
    }

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        JsonNode manifest = await context.Cache.GetJsonAsync($"{Releases}/{version}/manifest.json", $"claude-{version}-manifest.json", immutable: true, ct).ConfigureAwait(false);
        string platform = context.Platform;
        string? checksum = manifest["platforms"]?[platform]?["checksum"]?.GetValue<string>();
        if (checksum is null) throw new AgentInstallException($"Claude Code {version} has no {platform} build");
        string file = await context.Cache.DownloadAsync($"{Releases}/{version}/{platform}/claude", ExpectedHash.Sha256(checksum), ct).ConfigureAwait(false);
        string target = $"{InstallRoot}/claude/{version}/claude";
        await PackageArchive.WriteAsync(layer, target, await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false), 0b111_101_101, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, target, "claude", ct).ConfigureAwait(false);
    }
}
