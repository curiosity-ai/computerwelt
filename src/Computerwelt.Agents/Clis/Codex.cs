using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// OpenAI Codex CLI. Installed as <c>chatgpt.com/codex/install.sh</c> does: the release
/// channel on <c>releases.openai.com</c> lists each asset with its sha256, and the package
/// <c>codex-package-aarch64-unknown-linux-musl.tar.gz</c> (a static binary, so any C library
/// will do, with its bundled ripgrep and helpers) is unpacked to
/// <c>/opt/computerwelt/codex/VERSION</c>, <c>bin/codex</c> linked as <c>codex</c>.
/// </summary>
public sealed class Codex : AgentCli<Codex>
{
    internal const string Releases = "https://releases.openai.com/codex";
    const string Asset = "codex-package-aarch64-unknown-linux-musl.tar.gz";
    string? _model;
    string? _reasoning;

    /// <inheritdoc />
    public override string Id => "codex";

    /// <inheritdoc />
    public override string Name => "Codex CLI";

    /// <inheritdoc />
    public override string Command => "codex";

    private protected override IEnumerable<string> DefaultHosts => ["api.openai.com", "chatgpt.com", "auth.openai.com"];

    /// <summary>An OpenAI API key (<c>OPENAI_API_KEY</c>, and <c>CODEX_API_KEY</c>, which <c>codex exec</c> reads).</summary>
    public Codex WithApiKey(string apiKey)
    {
        WithSecretEnvironmentVariable("CODEX_API_KEY", apiKey);
        return WithSecretEnvironmentVariable("OPENAI_API_KEY", apiKey);
    }

    /// <summary>Another OpenAI-compatible endpoint (<c>OPENAI_BASE_URL</c>); its host is allowed.</summary>
    public Codex WithBaseUrl(string url)
    {
        AllowUrlHost(url);
        return WithEnvironmentVariable("OPENAI_BASE_URL", url);
    }

    /// <summary>The model (<c>model</c> in <c>$CODEX_HOME/config.toml</c>).</summary>
    public Codex WithModel(string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = model;
        return WriteConfig();
    }

    /// <summary>The reasoning effort (<c>model_reasoning_effort</c>: minimal, low, medium, high).</summary>
    public Codex WithReasoningEffort(string effort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effort);
        _reasoning = effort;
        return WriteConfig();
    }

    /// <summary>Where it keeps its configuration, sign-in and sessions (<c>CODEX_HOME</c>; default <c>~/.codex</c>).</summary>
    public Codex WithHome(string path)
    {
        Files.Remove(ConfigPath);
        WithEnvironmentVariable("CODEX_HOME", path);
        return WriteConfig();
    }

    string ConfigPath => (Env.TryGetValue("CODEX_HOME", out string? home) ? home : "~/.codex") + "/config.toml";

    Codex WriteConfig()
    {
        var toml = new System.Text.StringBuilder();
        if (_model is not null) toml.Append("model = ").Append(Install.Toml(_model)).Append('\n');
        if (_reasoning is not null) toml.Append("model_reasoning_effort = ").Append(Install.Toml(_reasoning)).Append('\n');
        return WithConfigurationFile(ConfigPath, toml.ToString());
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) =>
        ["codex", "exec", "--skip-git-repo-check", "--dangerously-bypass-approvals-and-sandbox", prompt];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode latest = await context.Cache.GetJsonAsync($"{Releases}/channels/latest", "codex-latest.json", immutable: false, ct).ConfigureAwait(false);
        string tag = latest["tag_name"]?.GetValue<string>() ?? throw new AgentInstallException("Codex: the release channel names no tag");
        return Install.CleanVersion(tag.StartsWith("rust-v", StringComparison.Ordinal) ? tag[6..] : tag, $"{Releases}/channels/latest");
    }

    // The library is musl-static whatever the image: one layer for both.
    internal override string LayerKey(AgentInstallContext context, string version) => $"codex-{version}-linux-arm64";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        JsonNode release = await context.Cache.GetJsonAsync($"{Releases}/releases/{version}/release.json", $"codex-{version}-release.json", immutable: true, ct).ConfigureAwait(false);
        JsonNode? asset = (release["assets"] as JsonArray)?.FirstOrDefault(a => a?["name"]?.GetValue<string>() == Asset);
        string? digest = asset?["digest"]?.GetValue<string>();
        string? url = asset?["browser_download_url"]?.GetValue<string>();
        if (digest is null || url is null || !digest.StartsWith("sha256:", StringComparison.Ordinal))
            throw new AgentInstallException($"Codex {version}: the release has no {Asset} with a sha256");
        string file = await context.Cache.DownloadAsync(url, ExpectedHash.Sha256(digest[7..]), ct).ConfigureAwait(false);
        string root = $"{InstallRoot}/codex/{version}";
        await using (Stream s = File.OpenRead(file))
            await PackageArchive.ExtractAsync(s, layer, path => root + "/" + path, ct).ConfigureAwait(false);
        foreach (string helper in new[] { "bin/codex-code-mode-host", "bin/codex-exec-server", "codex-path/rg", "codex-resources/bwrap" })
            if (await layer.ExistsAsync($"{root}/{helper}", ct).ConfigureAwait(false)) await layer.ChangeModeAsync($"{root}/{helper}", 0b111_101_101, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, $"{root}/bin/codex", "codex", ct).ConfigureAwait(false);
    }
}
