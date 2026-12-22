namespace Computerwelt.Containers;

/// <summary>
/// A parsed image reference, as <c>docker pull</c> reads one:
/// <c>[registry/]repository[:tag][@digest]</c>. A first component with a dot, a
/// colon or <c>localhost</c> is a registry; without one the registry is Docker Hub,
/// where a one-component name is an official image (<c>alpine</c> is
/// <c>docker.io/library/alpine</c>). Without a tag or a digest the tag is <c>latest</c>.
/// </summary>
public sealed record ImageReference
{
    /// <summary>Docker Hub's name, as references write it.</summary>
    public const string DockerHub = "docker.io";

    /// <summary>The registry, its host in lower case (<c>docker.io</c>, <c>ghcr.io</c>, <c>localhost:5000</c>).</summary>
    public required string Registry { get; init; }

    /// <summary>The repository within the registry (<c>library/alpine</c>).</summary>
    public required string Repository { get; init; }

    /// <summary>The tag, or null when the reference names a digest only.</summary>
    public string? Tag { get; init; }

    /// <summary>The manifest digest (<c>sha256:...</c>), when the reference pins one.</summary>
    public string? Digest { get; init; }

    /// <summary>The host the registry API answers on (Docker Hub's is <c>registry-1.docker.io</c>).</summary>
    public string ApiHost => Registry == DockerHub ? "registry-1.docker.io" : Registry;

    /// <summary>What a manifest request names: the digest when pinned, else the tag.</summary>
    public string ManifestReference => Digest ?? Tag ?? "latest";

    /// <summary>Parses <paramref name="reference"/>; throws <see cref="FormatException"/> on a malformed one.</summary>
    public static ImageReference Parse(string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        string s = reference.Trim();
        string? digest = null;
        int at = s.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            digest = s[(at + 1)..];
            s = s[..at];
            if (!IsDigest(digest)) throw new FormatException($"'{reference}': '{digest}' is not a digest (sha256:<64 hex>)");
        }
        string? tag = null;
        int slash = s.LastIndexOf('/');
        int colon = s.LastIndexOf(':');
        if (colon > slash)
        {
            tag = s[(colon + 1)..];
            s = s[..colon];
            if (tag.Length == 0 || tag.Length > 128 || !tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-') || tag[0] is '.' or '-')
                throw new FormatException($"'{reference}': '{tag}' is not a valid tag");
        }
        string registry = DockerHub;
        int first = s.IndexOf('/', StringComparison.Ordinal);
        if (first > 0)
        {
            string head = s[..first];
            if (head.Contains('.', StringComparison.Ordinal) || head.Contains(':', StringComparison.Ordinal) || head == "localhost")
            {
                registry = head.ToLowerInvariant(); // a host has no case
                s = s[(first + 1)..];
            }
        }
        if (!IsRegistryHost(registry)) throw new FormatException($"'{reference}': '{registry}' is not a registry host");
        if (registry is "index.docker.io" or "registry-1.docker.io") registry = DockerHub;
        if (s.Length == 0) throw new FormatException($"'{reference}': no repository");
        foreach (string part in s.Split('/'))
        {
            if (!IsComponent(part))
                throw new FormatException($"'{reference}': '{part}' is not a valid repository component (lowercase letters and digits, joined by '.', '_', '__' or dashes)");
        }
        if (registry == DockerHub && !s.Contains('/', StringComparison.Ordinal)) s = "library/" + s;
        if (tag is null && digest is null) tag = "latest";
        return new ImageReference { Registry = registry, Repository = s, Tag = tag, Digest = digest };
    }

    /// <summary>
    /// A path component as the distribution spec has it: <c>[a-z0-9]+((\.|_|__|-+)[a-z0-9]+)*</c>.
    /// Separators only between letters and digits, so never "." or "..": a reference names the
    /// same repository wherever it is matched, cached or requested.
    /// </summary>
    static bool IsComponent(string part)
    {
        if (part.Length == 0 || !char.IsAsciiLetterLower(part[0]) && !char.IsAsciiDigit(part[0])) return false;
        int i = 0;
        while (i < part.Length)
        {
            char c = part[i];
            if (char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c))
            {
                i++;
                continue;
            }
            int start = i;
            if (c == '.') i++;
            else if (c == '_') i += i + 1 < part.Length && part[i + 1] == '_' ? 2 : 1;
            else if (c == '-') while (i < part.Length && part[i] == '-') i++;
            else return false;
            // A separator is followed by a letter or digit.
            if (i == start || i >= part.Length || !(char.IsAsciiLetterLower(part[i]) || char.IsAsciiDigit(part[i]))) return false;
        }
        return true;
    }

    /// <summary>A registry host: DNS labels of letters, digits and inner dashes, dot-separated, with an optional port; or <c>localhost</c>.</summary>
    static bool IsRegistryHost(string host)
    {
        string name = host;
        int colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            string port = host[(colon + 1)..];
            if (port.Length is 0 or > 5 || !port.All(char.IsAsciiDigit) || int.Parse(port, System.Globalization.CultureInfo.InvariantCulture) is 0 or > 65535) return false;
            name = host[..colon];
        }
        if (name.Length is 0 or > 253) return false;
        foreach (string label in name.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' || !label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        }
        return true;
    }

    /// <summary>Whether <paramref name="value"/> is <c>sha256:</c> and 64 lowercase hex digits.</summary>
    public static bool IsDigest(string? value) =>
        value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal) && value.AsSpan(7).ContainsAnyExcept("0123456789abcdef") == false;

    /// <summary>The canonical form: <c>docker.io/library/alpine:3.22</c>.</summary>
    public override string ToString() =>
        $"{Registry}/{Repository}{(Tag is null ? "" : ":" + Tag)}{(Digest is null ? "" : "@" + Digest)}";

    /// <summary>The short form <c>docker</c> prints: <c>alpine:3.22</c> for an official image.</summary>
    public string ToShortString()
    {
        string repo = Registry == DockerHub
            ? (Repository.StartsWith("library/", StringComparison.Ordinal) ? Repository["library/".Length..] : Repository)
            : $"{Registry}/{Repository}";
        return $"{repo}{(Tag is null ? "" : ":" + Tag)}{(Digest is null ? "" : "@" + Digest)}";
    }
}
