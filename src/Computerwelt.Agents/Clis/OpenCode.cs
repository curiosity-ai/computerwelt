using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// OpenCode. Installed as <c>opencode.ai/v2/install</c> does: the current version from
/// opencode.ai's update service, then the platform package <c>@opencode/cli-linux-arm64</c>
/// (or <c>-musl</c>) from npm, checked against its sha512, unpacked to
/// <c>/opt/computerwelt/opencode/VERSION</c>, <c>bin/opencode</c> linked as <c>opencode</c>.
/// </summary>
/// <remarks>
/// Set by default: <c>OPENCODE_DISABLE_AUTOUPDATE=1</c>. The model and providers are
/// OpenCode's JSON configuration; the fluent settings build it into
/// <c>OPENCODE_CONFIG_CONTENT</c>.
/// </remarks>
public sealed class OpenCode : AgentCli<OpenCode>
{
    internal const string UpdateService = "https://opencode.ai/update/api/latest/cli/npm";
    readonly JsonObject _config = new() { ["$schema"] = "https://opencode.ai/config.json" };

    /// <summary>OpenCode with the defaults.</summary>
    public OpenCode() => Env["OPENCODE_DISABLE_AUTOUPDATE"] = "1";

    /// <inheritdoc />
    public override string Id => "opencode";

    /// <inheritdoc />
    public override string Name => "OpenCode";

    /// <inheritdoc />
    public override string Command => "opencode";

    private protected override IEnumerable<string> DefaultHosts => ["opencode.ai", "models.dev"];

    /// <summary>
    /// A provider's API key in its usual variable (<c>anthropic</c>: <c>ANTHROPIC_API_KEY</c>,
    /// <c>openai</c>: <c>OPENAI_API_KEY</c>, ...), and its API host allowed.
    /// </summary>
    public OpenCode WithApiKey(string provider, string apiKey)
    {
        (string variable, string host) = Providers.Of(provider);
        AllowUrlHost(host);
        return WithSecretEnvironmentVariable(variable, apiKey);
    }

    /// <summary>The model, as <c>provider/model</c> (<c>model</c> in the configuration).</summary>
    public OpenCode WithModel(string model)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _config["model"] = model;
        return Sync();
    }

    /// <summary>Another endpoint for <paramref name="provider"/> (<c>provider.ID.options.baseURL</c>); its host is allowed.</summary>
    public OpenCode WithBaseUrl(string provider, string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        AllowUrlHost(url);
        var providers = (JsonObject)(_config["provider"] ??= new JsonObject());
        var p = (JsonObject)(providers[provider] ??= new JsonObject());
        var options = (JsonObject)(p["options"] ??= new JsonObject());
        options["baseURL"] = url;
        return Sync();
    }

    /// <summary>Every tool allowed without asking (<c>permission: allow</c>).</summary>
    public OpenCode WithAllowAll()
    {
        _config["permission"] = "allow";
        return Sync();
    }

    /// <summary>No model catalogue fetched from models.dev (<c>OPENCODE_DISABLE_MODELS_FETCH=1</c>).</summary>
    public OpenCode WithoutModelsFetch() => WithEnvironmentVariable("OPENCODE_DISABLE_MODELS_FETCH", "1");

    OpenCode Sync() => WithEnvironmentVariable("OPENCODE_CONFIG_CONTENT", _config.ToJsonString());

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["opencode", "run", prompt];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode latest = await context.Cache.GetJsonAsync(UpdateService, "opencode-latest.json", immutable: false, ct).ConfigureAwait(false);
        return Install.CleanVersion(latest["version"]?.GetValue<string>() ?? "", UpdateService);
    }

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        string package = context.Libc == Libc.Musl ? "@opencode/cli-linux-arm64-musl" : "@opencode/cli-linux-arm64";
        (_, string tarball, ExpectedHash integrity) = await Npm.ResolveAsync(context.Cache, package, version, ct).ConfigureAwait(false);
        string root = $"{InstallRoot}/opencode/{version}";
        await Npm.ExtractPackageAsync(context.Cache, tarball, integrity, layer, root, ct).ConfigureAwait(false);
        await Install.LinkCommandAsync(layer, $"{root}/bin/opencode", "opencode", ct).ConfigureAwait(false);
    }
}

/// <summary>The API-key variable and host of the providers the multi-provider CLIs know.</summary>
internal static class Providers
{
    internal static (string Variable, string Host) Of(string provider) => provider.ToLowerInvariant() switch
    {
        "anthropic" => ("ANTHROPIC_API_KEY", "api.anthropic.com"),
        "openai" => ("OPENAI_API_KEY", "api.openai.com"),
        "mistral" => ("MISTRAL_API_KEY", "api.mistral.ai"),
        "xai" => ("XAI_API_KEY", "api.x.ai"),
        "google" or "gemini" => ("GEMINI_API_KEY", "generativelanguage.googleapis.com"),
        "openrouter" => ("OPENROUTER_API_KEY", "openrouter.ai"),
        "groq" => ("GROQ_API_KEY", "api.groq.com"),
        "deepseek" => ("DEEPSEEK_API_KEY", "api.deepseek.com"),
        _ => throw new ArgumentException($"'{provider}' is not a known provider (anthropic, openai, mistral, xai, google, openrouter, groq, deepseek); set its variable with WithEnvironmentVariable", nameof(provider)),
    };
}
