using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// GitHub Copilot CLI. Installed as its npm package does (<c>@github/copilot</c>'s loader
/// picks a platform package by C library): <c>@github/copilot-linux-arm64</c> (glibc) or
/// <c>@github/copilot-linuxmusl-arm64</c>, checked against npm's sha512, unpacked to
/// <c>/opt/computerwelt/copilot/VERSION</c>, its native <c>copilot</c> linked as <c>copilot</c>.
/// No Node.js is needed at run time.
/// </summary>
/// <remarks>Set by default: <c>COPILOT_AUTO_UPDATE=false</c>.</remarks>
public sealed class Copilot : AgentCli<Copilot>
{
    /// <summary>Copilot with the defaults.</summary>
    public Copilot() => Env["COPILOT_AUTO_UPDATE"] = "false";

    /// <inheritdoc />
    public override string Id => "copilot";

    /// <inheritdoc />
    public override string Name => "GitHub Copilot CLI";

    /// <inheritdoc />
    public override string Command => "copilot";

    private protected override IEnumerable<string> DefaultHosts =>
        ["api.githubcopilot.com", "*.githubcopilot.com", "api.github.com", "github.com", "copilot-proxy.githubusercontent.com"];

    /// <summary>A fine-grained GitHub token with the Copilot Requests permission (<c>COPILOT_GITHUB_TOKEN</c>).</summary>
    public Copilot WithGitHubToken(string token) => WithSecretEnvironmentVariable("COPILOT_GITHUB_TOKEN", token);

    /// <summary>The model (<c>COPILOT_MODEL</c>).</summary>
    public Copilot WithModel(string model) => WithEnvironmentVariable("COPILOT_MODEL", model);

    /// <summary>A GitHub Enterprise host (<c>COPILOT_GH_HOST</c>); it is allowed.</summary>
    public Copilot WithGitHubHost(string host)
    {
        AllowUrlHost(host);
        return WithEnvironmentVariable("COPILOT_GH_HOST", host);
    }

    /// <summary>
    /// Your own model provider instead of GitHub's (<c>COPILOT_PROVIDER_TYPE</c>: <c>openai</c>,
    /// <c>azure</c> or <c>anthropic</c>; <c>COPILOT_PROVIDER_BASE_URL</c>; <c>COPILOT_PROVIDER_API_KEY</c>).
    /// </summary>
    public Copilot WithProvider(string type, string baseUrl, string apiKey)
    {
        AllowUrlHost(baseUrl);
        WithEnvironmentVariable("COPILOT_PROVIDER_TYPE", type);
        WithEnvironmentVariable("COPILOT_PROVIDER_BASE_URL", baseUrl);
        return WithSecretEnvironmentVariable("COPILOT_PROVIDER_API_KEY", apiKey);
    }

    /// <summary>Where it keeps its configuration and sessions (<c>COPILOT_HOME</c>; default <c>~/.copilot</c>).</summary>
    public Copilot WithHome(string path) => WithEnvironmentVariable("COPILOT_HOME", path);

    /// <summary>Every tool, path and URL allowed without asking (<c>COPILOT_ALLOW_ALL=true</c>).</summary>
    public Copilot WithAllowAll() => WithEnvironmentVariable("COPILOT_ALLOW_ALL", "true");

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["copilot", "-p", prompt, "--allow-all-tools"];

    string PlatformPackage(AgentInstallContext context) =>
        context.Libc == Libc.Musl ? "@github/copilot-linuxmusl-arm64" : "@github/copilot-linux-arm64";

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct) =>
        (await Npm.ResolveAsync(context.Cache, "@github/copilot", "latest", ct).ConfigureAwait(false)).Version;

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        (_, string tarball, ExpectedHash integrity) = await Npm.ResolveAsync(context.Cache, PlatformPackage(context), version, ct).ConfigureAwait(false);
        string root = $"{InstallRoot}/copilot/{version}";
        await Npm.ExtractPackageAsync(context.Cache, tarball, integrity, layer, root, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, $"{root}/copilot", "copilot", ct).ConfigureAwait(false);
    }
}
