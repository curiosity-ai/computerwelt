using System.Text.Json.Nodes;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>The npm registry, the part an install needs: a version's tarball and its integrity.</summary>
internal static class Npm
{
    internal const string Registry = "https://registry.npmjs.org";

    /// <summary>The version a dist-tag (<c>latest</c>) or version names, with its tarball URL and integrity.</summary>
    internal static async Task<(string Version, string Tarball, ExpectedHash Integrity)> ResolveAsync(AgentPackageCache cache, string package, string versionOrTag, CancellationToken ct)
    {
        bool exact = versionOrTag.Length > 0 && char.IsAsciiDigit(versionOrTag[0]);
        JsonNode doc = await cache.GetJsonAsync($"{Registry}/{package}/{versionOrTag}", $"npm-{package}-{versionOrTag}.json", immutable: exact, ct).ConfigureAwait(false);
        string version = Install.CleanVersion(doc["version"]?.GetValue<string>() ?? throw new AgentInstallException($"npm {package}@{versionOrTag}: no version"), $"npm {package}@{versionOrTag}");
        string tarball = doc["dist"]?["tarball"]?.GetValue<string>() ?? throw new AgentInstallException($"npm {package}@{version}: no tarball");
        string integrity = doc["dist"]?["integrity"]?.GetValue<string>() ?? throw new AgentInstallException($"npm {package}@{version}: no integrity");
        return (version, tarball, ExpectedHash.FromIntegrity(integrity));
    }

    /// <summary>Downloads a package tarball and extracts its <c>package/</c> folder to <paramref name="target"/> in <paramref name="layer"/>.</summary>
    internal static async Task ExtractPackageAsync(AgentPackageCache cache, string tarball, ExpectedHash integrity, IFileSystem layer, string target, CancellationToken ct)
    {
        string file = await cache.DownloadAsync(tarball, integrity, ct).ConfigureAwait(false);
        await using Stream s = File.OpenRead(file);
        // npm's tarballs hold one top folder, almost always "package/".
        int placed = await PackageArchive.ExtractAsync(s, layer, path =>
        {
            int slash = path.IndexOf('/', StringComparison.Ordinal);
            return slash < 0 ? null : target + "/" + path[(slash + 1)..];
        }, ct).ConfigureAwait(false);
        if (placed == 0) throw new AgentInstallException($"{tarball}: an empty package");
    }
}

/// <summary>Helpers the installers share.</summary>
internal static class Install
{
    /// <summary>Makes <paramref name="path"/> executable and links it as <c>/usr/local/bin/NAME</c>.</summary>
    internal static async Task LinkCommandAsync(IFileSystem layer, string path, string name, CancellationToken ct)
    {
        if (!await layer.ExistsAsync(path, ct).ConfigureAwait(false)) throw new AgentInstallException($"the package has no {path}");
        await layer.ChangeModeAsync(path, 0b111_101_101, ct).ConfigureAwait(false);
        await PackageArchive.LinkAsync(layer, path, "/usr/local/bin/" + name, ct).ConfigureAwait(false);
    }

    /// <summary>A sha256 file's digest: its first word (<c>HEX  name</c>, or just <c>HEX</c>).</summary>
    internal static ExpectedHash Sha256File(string text, string url)
    {
        string first = text.Trim().Split((char[])[' ', '\t', '\n'], 2)[0];
        if (first.Length != 64) throw new AgentInstallException($"{url}: not a sha256 file");
        return ExpectedHash.Sha256(first);
    }

    /// <summary>A version string as a vendor's endpoint returns it (trimmed, a leading <c>v</c> dropped), checked.</summary>
    internal static string CleanVersion(string text, string url)
    {
        string v = text.Trim();
        if (v.StartsWith('v')) v = v[1..];
        // It names directories of the layer and files of the cache: "." and ".." are none.
        if (v.Length == 0 || v.Length > 64 || !char.IsAsciiLetterOrDigit(v[0]) || !v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_'))
            throw new AgentInstallException($"{url}: '{(v.Length > 64 ? v[..64] : v)}' is not a version");
        return v;
    }

    /// <summary>A string as one word of a shell script.</summary>
    internal static string Shell(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>A string as a TOML basic string.</summary>
    internal static string Toml(string s) =>
        "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
}
