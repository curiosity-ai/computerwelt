using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Agents;

/// <summary>A digest a download must match: <c>sha256</c> or <c>sha512</c>, as hex or base64 (npm's SRI <c>sha512-...</c>).</summary>
public sealed record ExpectedHash(string Algorithm, byte[] Value)
{
    /// <summary>A sha256 given as hex.</summary>
    public static ExpectedHash Sha256(string hex) => new("sha256", Convert.FromHexString(hex.Trim()));

    /// <summary>A subresource-integrity string (<c>sha512-BASE64</c>, <c>sha256-BASE64</c>), as npm's <c>dist.integrity</c>.</summary>
    public static ExpectedHash FromIntegrity(string integrity)
    {
        // An SRI may list several; the strongest supported one wins.
        ExpectedHash? best = null;
        foreach (string part in integrity.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int dash = part.IndexOf('-', StringComparison.Ordinal);
            if (dash < 0) continue;
            string algo = part[..dash];
            if (algo is not ("sha512" or "sha256")) continue;
            var h = new ExpectedHash(algo, Convert.FromBase64String(part[(dash + 1)..]));
            if (best is null || algo == "sha512") best = h;
        }
        return best ?? throw new FormatException($"'{integrity}' names no sha256 or sha512 digest");
    }

    internal IncrementalHash Create() => IncrementalHash.CreateHash(Algorithm == "sha512" ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256);

    /// <summary>A short, file-name-safe form.</summary>
    internal string Key => Algorithm + "-" + Convert.ToHexStringLower(Value)[..32];

    /// <inheritdoc />
    public override string ToString() => $"{Algorithm}:{Convert.ToHexStringLower(Value)}";
}

/// <summary>Reading packages (tar, gzip, zstd) into a file tree, and writing a tree back as a layer.</summary>
internal static class PackageArchive
{
    internal static readonly FsLimits LayerLimits = new()
    {
        MaxTotalBytes = 16L << 30,
        MaxFileBytes = int.MaxValue - 64,
        MaxFiles = 4_000_000,
        MaxDirectories = 4_000_000,
        MaxDepth = 256,
    };

    /// <summary>A fresh in-memory tree with room for a tool.</summary>
    internal static InMemoryFileSystem NewLayer() => new(LayerLimits);

    static FsLimits LimitsOf(IFileSystem fs) => fs is InMemoryFileSystem memory ? memory.Limits : LayerLimits;

    /// <summary>Room for a member of the size its archive claims, checked against what a file may hold before it is allocated.</summary>
    static byte[] Buffer(IFileSystem fs, string name, long length)
    {
        long max = LimitsOf(fs).MaxFileBytes;
        if (length < 0 || length > max) throw new InvalidDataException($"{name}: {length} bytes, more than a file may hold ({max})");
        return length == 0 ? [] : new byte[length];
    }

    /// <summary>
    /// Extracts the members of a tar archive (any compression) that <paramref name="map"/>
    /// places, to the path it returns in <paramref name="fs"/>; returns how many were placed.
    /// A member whose path has a <c>..</c> component is never placed.
    /// </summary>
    internal static async Task<int> ExtractAsync(Stream archive, IFileSystem fs, Func<string, string?> map, CancellationToken ct)
    {
        await using Stream tar = await LayerArchive.DecompressAsync(archive, ct).ConfigureAwait(false);
        ArchiveBudget budget = ArchiveBudget.For(LimitsOf(fs));
        await using var reader = new TarReader(budget.Count(tar), leaveOpen: true);
        int placed = 0;
        // Links this archive made: nothing is placed below one (the layer would follow it, and a
        // link to /usr/local/bin would put the archive's files outside where it was mapped to).
        var links = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
        {
            budget.TakeEntry();
            string? name = LayerArchive.Normalize(entry.Name);
            if (name is null || name == "/") continue;
            string? target = map(name[1..]);
            if (target is null) continue;
            VPath p = VPath.Parse(target);
            for (VPath? up = p.Parent; up is { IsRoot: false } a; up = a.Parent)
                if (links.Contains(a.Value)) throw new InvalidDataException($"{name}: below a symbolic link the archive made");
            if (p.Parent is { IsRoot: false } parent) await fs.CreateDirectoryAsync(parent, recursive: true, ct).ConfigureAwait(false);
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    await fs.CreateDirectoryAsync(p, recursive: true, ct).ConfigureAwait(false);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                {
                    byte[] content = Buffer(fs, name, entry.Length);
                    if (entry.DataStream is { } data && content.Length > 0) await data.ReadExactlyAsync(content, ct).ConfigureAwait(false);
                    if (await fs.ExistsAsync(p, ct).ConfigureAwait(false)) await fs.RemoveAsync(p, recursive: true, ct).ConfigureAwait(false);
                    await fs.WriteFileAsync(p, content, ct).ConfigureAwait(false);
                    // A mode of 0 (some npm tarballs): readable. Programs the installer runs get 0755 there.
                    int mode = (int)entry.Mode & 0x1FF;
                    await fs.ChangeModeAsync(p, mode == 0 ? 0b110_100_100 : mode | 0b100_000_000, ct).ConfigureAwait(false);
                    break;
                }
                case TarEntryType.SymbolicLink:
                    if (await fs.ExistsAsync(p, ct).ConfigureAwait(false)) await fs.RemoveAsync(p, recursive: true, ct).ConfigureAwait(false);
                    await fs.CreateSymlinkAsync(entry.LinkName, p, ct).ConfigureAwait(false);
                    links.Add(p.Value);
                    break;
                default:
                    continue;
            }
            placed++;
        }
        return placed;
    }

    /// <summary>Writes <paramref name="fs"/>'s whole tree to <paramref name="output"/> as a gzip-compressed tar (a layer).</summary>
    internal static async Task WriteLayerAsync(IFileSystem fs, Stream output, CancellationToken ct)
    {
        await using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        await using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            await WriteTreeAsync(fs, VPath.Root, writer, ct).ConfigureAwait(false);
    }

    static async Task WriteTreeAsync(IFileSystem fs, VPath dir, TarWriter writer, CancellationToken ct)
    {
        IReadOnlyList<DirectoryEntry> entries = await fs.ReadDirectoryAsync(dir, ct).ConfigureAwait(false);
        foreach (DirectoryEntry e in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            VPath p = dir.Join(e.Name);
            string name = p.Value[1..];
            FileMetadata st = await fs.StatLinkAsync(p, ct).ConfigureAwait(false);
            var mode = (UnixFileMode)(st.Mode & 0xFFF);
            switch (st.Type)
            {
                case FileType.Directory:
                    await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/") { Mode = mode, ModificationTime = st.ModifiedAt }, ct).ConfigureAwait(false);
                    await WriteTreeAsync(fs, p, writer, ct).ConfigureAwait(false);
                    break;
                case FileType.Symlink:
                    await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, name)
                    {
                        LinkName = await fs.ReadSymlinkAsync(p, ct).ConfigureAwait(false),
                        Mode = (UnixFileMode)0x1FF,
                    }, ct).ConfigureAwait(false);
                    break;
                case FileType.File:
                {
                    byte[] content = await fs.ReadFileAsync(p, ct).ConfigureAwait(false);
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = mode, ModificationTime = st.ModifiedAt, DataStream = new MemoryStream(content, writable: false) };
                    await writer.WriteEntryAsync(entry, ct).ConfigureAwait(false);
                    break;
                }
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// Unpacks a Python wheel into <paramref name="target"/> as <c>pip install --target</c> lays
    /// it out: the archive's root there, a <c>NAME.data/purelib</c> or <c>platlib</c> merged into
    /// it, and the rest of <c>.data</c> (scripts, headers, data files) left out, since nothing
    /// here runs them. A member whose path has a <c>..</c> component is never placed.
    /// </summary>
    internal static async Task<int> ExtractWheelAsync(Stream wheel, IFileSystem fs, string target, CancellationToken ct)
    {
        await using var zip = new System.IO.Compression.ZipArchive(wheel, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
        int placed = 0;
        foreach (System.IO.Compression.ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            string? name = LayerArchive.Normalize(entry.FullName);
            if (name is null || name == "/") continue;
            string[] parts = name[1..].Split('/');
            if (parts[0].EndsWith(".data", StringComparison.Ordinal))
            {
                if (parts.Length < 3 || parts[1] is not ("purelib" or "platlib")) continue;
                parts = parts[2..];
            }
            VPath p = VPath.Parse(target + "/" + string.Join('/', parts));
            if (p.Parent is { IsRoot: false } parent) await fs.CreateDirectoryAsync(parent, recursive: true, ct).ConfigureAwait(false);
            byte[] content = Buffer(fs, name, entry.Length);
            await using (Stream data = await entry.OpenAsync(ct).ConfigureAwait(false)) await data.ReadExactlyAsync(content, ct).ConfigureAwait(false);
            await fs.WriteFileAsync(p, content, ct).ConfigureAwait(false);
            // The Unix mode, where the archiver recorded one; a shared object needs no execute bit to load.
            int mode = (entry.ExternalAttributes >> 16) & 0x1FF;
            await fs.ChangeModeAsync(p, mode == 0 ? 0b110_100_100 : mode | 0b100_000_000, ct).ConfigureAwait(false);
            placed++;
        }
        return placed;
    }

    /// <summary>Writes a file into a layer, its directories created, with <paramref name="mode"/>.</summary>
    internal static async Task WriteAsync(IFileSystem fs, string path, ReadOnlyMemory<byte> content, int mode, CancellationToken ct)
    {
        VPath p = VPath.Parse(path);
        if (p.Parent is { IsRoot: false } parent) await fs.CreateDirectoryAsync(parent, recursive: true, ct).ConfigureAwait(false);
        await fs.WriteFileAsync(p, content, ct).ConfigureAwait(false);
        await fs.ChangeModeAsync(p, mode, ct).ConfigureAwait(false);
    }

    /// <summary>Writes a text file (UTF-8, LF) into a layer.</summary>
    internal static Task WriteTextAsync(IFileSystem fs, string path, string text, int mode, CancellationToken ct) =>
        WriteAsync(fs, path, System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")), mode, ct);

    /// <summary>A symbolic link in a layer, its directory created.</summary>
    internal static async Task LinkAsync(IFileSystem fs, string target, string path, CancellationToken ct)
    {
        VPath p = VPath.Parse(path);
        if (p.Parent is { IsRoot: false } parent) await fs.CreateDirectoryAsync(parent, recursive: true, ct).ConfigureAwait(false);
        await fs.CreateSymlinkAsync(target, p, ct).ConfigureAwait(false);
    }
}
