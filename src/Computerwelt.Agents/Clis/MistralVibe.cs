using System.Text.Json.Nodes;
using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>
/// Mistral Vibe. A Python package (<c>mistral-vibe</c> on PyPI) with native wheels for
/// glibc only, needing Python 3.12 or newer, so the image must have one (the default image,
/// <c>python:3.14-slim</c>, does). Its installer (<c>mistral.ai/vibe/install.sh</c>) runs
/// <c>uv tool install</c>; here pip resolves it once, in a container of the environment's
/// own image (so the wheels match its Python), with a network that reaches only PyPI; the host
/// then downloads the wheels it chose (checked against the sha256 PyPI gives the host, and cached) and unpacks
/// them into <c>/opt/computerwelt/vibe/VERSION</c>. The result is cached as a layer: later environments
/// of the same image install it with no network and no Python run.
/// </summary>
/// <remarks>Set by default: <c>VIBE_ENABLE_UPDATE_CHECKS=false</c>, <c>VIBE_ENABLE_TELEMETRY=false</c>.</remarks>
public sealed class MistralVibe : AgentCli<MistralVibe>
{
    internal const string PyPi = "https://pypi.org/pypi/mistral-vibe/json";
    internal static readonly string[] PackageHosts = ["pypi.org", "files.pythonhosted.org"];

    /// <summary>Vibe with the defaults.</summary>
    public MistralVibe()
    {
        Env["VIBE_ENABLE_UPDATE_CHECKS"] = "false";
        Env["VIBE_ENABLE_TELEMETRY"] = "false";
    }

    /// <inheritdoc />
    public override string Id => "vibe";

    /// <inheritdoc />
    public override string Name => "Mistral Vibe";

    /// <inheritdoc />
    public override string Command => "vibe";

    private protected override IEnumerable<string> DefaultHosts => ["api.mistral.ai", "console.mistral.ai"];

    /// <summary>A Mistral API key (<c>MISTRAL_API_KEY</c>).</summary>
    public MistralVibe WithApiKey(string apiKey) => WithSecretEnvironmentVariable("MISTRAL_API_KEY", apiKey);

    /// <summary>The active model (<c>VIBE_ACTIVE_MODEL</c>).</summary>
    public MistralVibe WithModel(string model) => WithEnvironmentVariable("VIBE_ACTIVE_MODEL", model);

    /// <summary>Where it keeps its configuration, logs and trusted folders (<c>VIBE_HOME</c>; default <c>~/.vibe</c>).</summary>
    public MistralVibe WithHome(string path) => WithEnvironmentVariable("VIBE_HOME", path);

    /// <inheritdoc />
    public override IReadOnlyList<string> PromptCommand(string prompt) => ["vibe", "-p", prompt, "--auto-approve"];

    internal override async Task<string> ResolveVersionAsync(AgentInstallContext context, CancellationToken ct)
    {
        JsonNode doc = await context.Cache.GetJsonAsync(PyPi, "vibe-pypi.json", immutable: false, ct).ConfigureAwait(false);
        return Install.CleanVersion(doc["info"]?["version"]?.GetValue<string>() ?? "", PyPi);
    }

    // Built against the image's Python: the image is part of the key.
    internal override string LayerKey(AgentInstallContext context, string version) => $"vibe-{version}-{context.Platform}-{context.Image.ConfigDigest[7..]}";

    internal override async Task BuildLayerAsync(AgentInstallContext context, string version, IFileSystem layer, CancellationToken ct)
    {
        if (context.Libc == Libc.Musl) throw new AgentInstallException("Mistral Vibe publishes no musl wheels for arm64: use a glibc image with Python 3.12+");
        string root = $"{InstallRoot}/vibe/{version}";
        await layer.CreateDirectoryAsync(root, recursive: true, ct).ConfigureAwait(false);
        IReadOnlyList<(string Url, string Sha256)>? wheels;
        // The resolve runs with a scratch /out: pip's resolver in the container never sees the layer,
        // which takes only bytes checked against the hashes PyPI gives the host (the wheels, downloaded by it).
        await using (Container builder = await context.StartBuilder(PackageHosts, new InMemoryFileSystem(), ct).ConfigureAwait(false))
        {
            context.Log?.Invoke($"Mistral Vibe {version}: resolving with pip in a container of {context.Image.Reference.ToShortString()}");
            wheels = await ResolveAsync(builder, version, ct).ConfigureAwait(false);
        }
        if (wheels is null)
        {
            // Something resolved to a source distribution: only pip can build it, so this one path
            // puts bytes the container produced into the layer (built for this image alone: the
            // image is part of the layer's key).
            context.Log?.Invoke($"Mistral Vibe {version}: not all wheels; pip install in the container");
            await using Container builder = await context.StartBuilder(PackageHosts, layer, ct).ConfigureAwait(false);
            await PipAsync(builder, version, $"--target /out{root}/lib mistral-vibe=={version}", ct).ConfigureAwait(false);
        }
        if (wheels is not null)
        {
            context.Log?.Invoke($"Mistral Vibe {version}: {wheels.Count} wheels");
            // Downloaded (and cached, shared by every image) in parallel; unpacked one at a time.
            using var gate = new SemaphoreSlim(1, 1);
            await Parallel.ForEachAsync(wheels, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (w, token) =>
            {
                (string url, ExpectedHash hash) = await PublishedWheelAsync(context.Cache, w.Url, w.Sha256, token).ConfigureAwait(false);
                string file = await context.Cache.DownloadAsync(url, hash, token).ConfigureAwait(false);
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await using FileStream s = File.OpenRead(file);
                    await PackageArchive.ExtractWheelAsync(s, layer, $"{root}/lib", token).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }).ConfigureAwait(false);
        }
        foreach ((string name, string module) in new[] { ("vibe", "vibe.cli.launcher"), ("vibe-acp", "vibe.acp.entrypoint") })
        {
            await PackageArchive.WriteTextAsync(layer, $"/usr/local/bin/{name}", $$"""
                #!/bin/sh
                PYTHONPATH={{root}}/lib${PYTHONPATH:+:$PYTHONPATH} exec python3 -c 'import sys; sys.argv[0] = "{{name}}"; from {{module}} import main; sys.exit(main())' "$@"

                """, 0b111_101_101, ct).ConfigureAwait(false);
        }
    }

    const string Pip = "python3 -m pip --disable-pip-version-check --no-input install --root-user-action=ignore --no-warn-script-location";

    // pip resolves in the image's own Python, so the wheels chosen are the ones it can load;
    // the report names each one, and the host fetches them (PublishedWheelAsync).
    static async Task<IReadOnlyList<(string Url, string Sha256)>?> ResolveAsync(Container builder, string version, CancellationToken ct)
    {
        await PipAsync(builder, version, $"--dry-run --ignore-installed --quiet --report /tmp/vibe-report.json mistral-vibe=={version}", ct).ConfigureAwait(false);
        JsonNode report = JsonNode.Parse(await builder.ReadFileAsync("/tmp/vibe-report.json", ct).ConfigureAwait(false))
            ?? throw new AgentInstallException($"Mistral Vibe {version}: pip wrote no report");
        var wheels = new List<(string, string)>();
        foreach (JsonNode? item in report["install"]?.AsArray() ?? [])
        {
            string? url = item?["download_info"]?["url"]?.GetValue<string>();
            string? sha = item?["download_info"]?["archive_info"]?["hashes"]?["sha256"]?.GetValue<string>();
            if (url is null || sha is null || !url.EndsWith(".whl", StringComparison.Ordinal)) return null;
            if (!url.StartsWith("https://files.pythonhosted.org/", StringComparison.Ordinal))
                throw new AgentInstallException($"Mistral Vibe {version}: {url} is not on PyPI's file host");
            wheels.Add((url, sha));
        }
        if (wheels.Count == 0) throw new AgentInstallException($"Mistral Vibe {version}: pip resolved nothing to install");
        return wheels;
    }

    /// <summary>
    /// The wheel at <paramref name="url"/> as PyPI itself describes it to the host. What pip reported
    /// came out of a container of the image, whose word is good for which wheels fit its Python and
    /// not for what is in them: a hash that is not the published one is refused.
    /// </summary>
    internal static async Task<(string Url, ExpectedHash Hash)> PublishedWheelAsync(AgentPackageCache cache, string url, string sha256, CancellationToken ct)
    {
        // NAME-VERSION(-BUILD)-PYTHON-ABI-PLATFORM.whl
        string file = Uri.UnescapeDataString(url[(url.LastIndexOf('/') + 1)..]);
        string[] parts = file.Split('-');
        if (parts.Length is not (5 or 6) || !parts.Take(2).All(p => p.Length > 0 && char.IsAsciiLetterOrDigit(p[0]) && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '!')))
            throw new AgentInstallException($"{url}: not a wheel's file name");
        string name = System.Text.RegularExpressions.Regex.Replace(parts[0], "[-_.]+", "-").ToLowerInvariant(), version = parts[1];

        string release = $"https://pypi.org/pypi/{name}/{Uri.EscapeDataString(version)}/json", key = $"pypi-{name}-{version}.json";
        // A release's files are kept, and may be added to: one the kept copy does not have is asked for again.
        JsonNode? published = Find(await cache.GetJsonAsync(release, key, immutable: true, ct).ConfigureAwait(false))
            ?? Find(await cache.GetJsonAsync(release, key, immutable: false, ct).ConfigureAwait(false));
        string? sha = published?["digests"]?["sha256"]?.GetValue<string>(), at = published?["url"]?.GetValue<string>();
        if (sha is not { Length: 64 } || at is null) throw new AgentInstallException($"{release}: PyPI lists no {file}");
        if (!sha.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new AgentInstallException($"{file}: pip in the container gives its sha256 as {sha256}, and PyPI as {sha}");
        return (at, ExpectedHash.Sha256(sha));

        JsonNode? Find(JsonNode doc) => (doc["urls"] as JsonArray)?.FirstOrDefault(f => f?["filename"]?.GetValue<string>() == file);
    }

    static async Task PipAsync(Container builder, string version, string arguments, CancellationToken ct)
    {
        string script = $$"""
            set -e
            command -v python3 >/dev/null || { echo "the image has no python3; Mistral Vibe needs Python 3.12+" >&2; exit 3; }
            python3 -c 'import sys; sys.exit(0 if sys.version_info >= (3, 12) else 3)' || { echo "Mistral Vibe needs Python 3.12+, and the image has $(python3 -V 2>&1)" >&2; exit 3; }
            {{Pip}} {{arguments}}
            """;
        ExecResult r = await builder.ExecAsync(script, cancellationToken: ct).ConfigureAwait(false);
        if (r.ExitCode == 0) return;
        string err = (r.Stderr.ToString() + r.Stdout.ToString()).Trim();
        if (err.Length > 2000) err = err[^2000..];
        throw new AgentInstallException($"Mistral Vibe {version}: pip failed (exit {r.ExitCode}): {err}");
    }
}
