using System.Text.Json;

namespace Computerwelt.Containers;

/// <summary>The platform an image is pulled for: the guest is aarch64 Linux, so <c>linux/arm64</c> by default.</summary>
public sealed record ImagePlatform(string OperatingSystem, string Architecture, string? Variant = null)
{
    /// <summary><c>linux/arm64</c>, what the unkernel guest runs.</summary>
    public static ImagePlatform LinuxArm64 { get; } = new("linux", "arm64");

    /// <summary>Whether an index entry's platform is this one (an arm64 entry's variant may be absent or <c>v8</c>).</summary>
    internal bool Matches(JsonElement platform)
    {
        string? os = platform.TryGetProperty("os", out JsonElement o) ? o.GetString() : null;
        string? arch = platform.TryGetProperty("architecture", out JsonElement a) ? a.GetString() : null;
        string? variant = platform.TryGetProperty("variant", out JsonElement v) ? v.GetString() : null;
        if (os != OperatingSystem || arch != Architecture) return false;
        if (Variant is not null) return variant == Variant;
        return variant is null || (Architecture == "arm64" && variant == "v8");
    }

    /// <inheritdoc />
    public override string ToString() => Variant is null ? $"{OperatingSystem}/{Architecture}" : $"{OperatingSystem}/{Architecture}/{Variant}";
}

/// <summary>One layer of an image: a tar archive (plain, gzip or zstd), by digest.</summary>
public sealed record ImageLayer(string Digest, string MediaType, long Size);

/// <summary>What an image's config says about running it (the <c>config</c> object of the OCI image config).</summary>
public sealed record ImageConfig
{
    /// <summary><c>KEY=value</c> pairs, in order.</summary>
    public IReadOnlyList<string> Env { get; init; } = [];

    /// <summary>The entrypoint, or empty.</summary>
    public IReadOnlyList<string> Entrypoint { get; init; } = [];

    /// <summary>The default command (the entrypoint's arguments when there is one), or empty.</summary>
    public IReadOnlyList<string> Cmd { get; init; } = [];

    /// <summary>The working directory, or null for <c>/</c>.</summary>
    public string? WorkingDir { get; init; }

    /// <summary>The user (<c>name</c>, <c>uid</c>, <c>uid:gid</c>, <c>name:group</c>), or null for root.</summary>
    public string? User { get; init; }

    /// <summary>Labels.</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>The image's architecture as its config states it.</summary>
    public string? Architecture { get; init; }

    internal static ImageConfig Parse(ReadOnlySpan<byte> json)
    {
        using JsonDocument doc = JsonDocument.Parse(json.ToArray());
        JsonElement root = doc.RootElement;
        string? arch = root.TryGetProperty("architecture", out JsonElement a) ? a.GetString() : null;
        if (!root.TryGetProperty("config", out JsonElement c) || c.ValueKind != JsonValueKind.Object)
            return new ImageConfig { Architecture = arch };
        static List<string> Strings(JsonElement e, string name) =>
            e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Array
                ? [.. v.EnumerateArray().Select(x => x.GetString() ?? "")]
                : [];
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (c.TryGetProperty("Labels", out JsonElement l) && l.ValueKind == JsonValueKind.Object)
            foreach (JsonProperty p in l.EnumerateObject()) labels[p.Name] = p.Value.GetString() ?? "";
        string? wd = c.TryGetProperty("WorkingDir", out JsonElement w) ? w.GetString() : null;
        string? user = c.TryGetProperty("User", out JsonElement u) ? u.GetString() : null;
        return new ImageConfig
        {
            Env = Strings(c, "Env"),
            Entrypoint = Strings(c, "Entrypoint"),
            Cmd = Strings(c, "Cmd"),
            WorkingDir = string.IsNullOrEmpty(wd) ? null : wd,
            User = string.IsNullOrEmpty(user) ? null : user,
            Labels = labels,
            Architecture = arch,
        };
    }
}

/// <summary>
/// An image in an <see cref="ImageStore"/>: its manifest, config and layers, all on disk
/// in the store's cache. <see cref="ImageStore.PullAsync(string, ImagePullOptions, CancellationToken)"/> gives one.
/// </summary>
public sealed class ContainerImage
{
    internal ContainerImage(ImageStore store, ImageReference reference, string manifestDigest, string configDigest, ImageConfig config, IReadOnlyList<ImageLayer> layers)
    {
        Store = store;
        Reference = reference;
        ManifestDigest = manifestDigest;
        ConfigDigest = configDigest;
        Config = config;
        Layers = layers;
    }

    /// <summary>The store it is cached in.</summary>
    public ImageStore Store { get; }

    /// <summary>The reference it was pulled by.</summary>
    public ImageReference Reference { get; }

    /// <summary>The platform manifest's digest (what <c>name@digest</c> would pin).</summary>
    public string ManifestDigest { get; }

    /// <summary>The config's digest: the image id <c>docker images</c> shows.</summary>
    public string ConfigDigest { get; }

    /// <summary>The image id, short form (12 hex digits).</summary>
    public string Id => ConfigDigest[7..19];

    /// <summary>How the image says it should run.</summary>
    public ImageConfig Config { get; }

    /// <summary>The layers, base first.</summary>
    public IReadOnlyList<ImageLayer> Layers { get; }

    /// <summary>The layers' compressed size.</summary>
    public long Size => Layers.Sum(l => l.Size);

    /// <summary>
    /// The image's files: every layer applied in order (whiteouts and opaque directories
    /// honoured) into one read-only <see cref="Emulation.Bash.IFileSystem"/>, built once per store and shared by
    /// every container of the image.
    /// </summary>
    public Task<Emulation.Bash.IFileSystem> GetRootFileSystemAsync(CancellationToken cancellationToken = default) =>
        Store.GetRootFileSystemAsync(this, cancellationToken);

    /// <inheritdoc />
    public override string ToString() => $"{Reference.ToShortString()} ({Id})";
}
