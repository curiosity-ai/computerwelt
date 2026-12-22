using System.Formats.Tar;
using System.IO.Compression;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers;

/// <summary>What applying a layer did: entries written, and those an <see cref="IFileSystem"/> cannot hold.</summary>
public sealed record LayerApplyResult(int Entries, int Whiteouts, int Skipped);

/// <summary>
/// Applies an OCI layer (a tar, plain, gzip or zstd) to an <see cref="IFileSystem"/>, as
/// a container runtime unpacks one onto the layers below it:
/// <c>.wh.NAME</c> removes NAME from below, <c>.wh..wh..opq</c> empties its directory of
/// what came from below, a hard link becomes a copy (an <see cref="IFileSystem"/> has no
/// links of that kind), and device nodes and FIFOs are skipped (the guest's /dev is the
/// kernel's own). Paths are confined to the file system: a <c>..</c> component is refused
/// rather than resolved.
/// </summary>
public static class LayerArchive
{
    /// <summary>Applies the layer in <paramref name="archive"/> (compression detected from its first bytes) to <paramref name="fs"/>.</summary>
    public static Task<LayerApplyResult> ApplyAsync(Stream archive, IFileSystem fs, CancellationToken cancellationToken = default) =>
        ApplyAsync(archive, fs, contents: null, budget: null, cancellationToken);

    /// <summary>
    /// The same, with every regular file's bytes appended to <paramref name="contents"/> rather than held in
    /// <paramref name="fs"/>, when <paramref name="fs"/> is an <see cref="InMemoryFileSystem"/> (it keeps them as
    /// <see cref="ExternalFileContent"/>); and with what is read counted against <paramref name="budget"/>, which an
    /// image's layers share (null: one for this archive alone, of <paramref name="fs"/>'s limits).
    /// </summary>
    internal static async Task<LayerApplyResult> ApplyAsync(Stream archive, IFileSystem fs, ImageContentFile? contents, ArchiveBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(fs);
        budget ??= ArchiveBudget.For(fs is InMemoryFileSystem own ? own.Limits : ImageStore.DefaultRootLimits);
        await using Stream tar = await DecompressAsync(archive, cancellationToken).ConfigureAwait(false);
        await using var reader = new TarReader(budget.Count(tar), leaveOpen: true);
        var created = new HashSet<string>(StringComparer.Ordinal);
        var opaque = new HashSet<string>(StringComparer.Ordinal);
        int entries = 0, whiteouts = 0, skipped = 0;
        while (await reader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
        {
            budget.TakeEntry();
            string? path = Normalize(entry.Name);
            if (path is null) { skipped++; continue; }
            if (path == "/")
            {
                if (entry.EntryType == TarEntryType.Directory) await fs.ChangeModeAsync(VPath.Root, (int)entry.Mode & 0xFFF, cancellationToken).ConfigureAwait(false);
                continue;
            }
            VPath p = VPath.Parse(path);
            string name = p.FileName;
            VPath dir = p.Parent ?? VPath.Root;
            if (name == ".wh..wh..opq")
            {
                opaque.Add(dir.Value);
                whiteouts++;
                continue;
            }
            if (name.StartsWith(".wh.", StringComparison.Ordinal))
            {
                // ".wh.", ".wh.." and ".wh..." name no entry of the directory, but itself or the one above.
                if (name[4..] is "" or "." or "..") { skipped++; continue; }
                VPath target = dir.Join(name[4..]);
                if (!created.Contains(target.Value) && await LinkExistsAsync(fs, target, cancellationToken).ConfigureAwait(false))
                    await fs.RemoveAsync(target, recursive: true, cancellationToken).ConfigureAwait(false);
                whiteouts++;
                continue;
            }
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    await EnsureParentAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    FileMetadata? existing = await TryStatLinkAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    if (existing is { IsDirectory: false })
                    {
                        // A symlink to a directory stays (merged /usr: lib -> usr/lib), anything else goes.
                        if (!(existing.IsSymlink && await IsDirectoryAsync(fs, p, cancellationToken).ConfigureAwait(false)))
                        {
                            await fs.RemoveAsync(p, recursive: true, cancellationToken).ConfigureAwait(false);
                            existing = null;
                        }
                    }
                    if (existing is null) await fs.CreateDirectoryAsync(p, recursive: true, cancellationToken).ConfigureAwait(false);
                    if (existing is null || existing.IsDirectory) await fs.ChangeModeAsync(p, (int)entry.Mode & 0xFFF, cancellationToken).ConfigureAwait(false);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                {
                    await EnsureParentAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    await RemoveExistingAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    // A size the archive claims is checked before anything is allocated or written for it.
                    if (fs is InMemoryFileSystem limited && entry.Length > limited.Limits.MaxFileBytes)
                        throw new InvalidDataException($"{p}: {entry.Length} bytes, more than a file may hold ({limited.Limits.MaxFileBytes})");
                    if (contents is not null && fs is InMemoryFileSystem memory && entry.Length > 0 && entry.DataStream is { } stream)
                    {
                        ExternalFileContent external = await contents.AppendAsync(stream, entry.Length, cancellationToken).ConfigureAwait(false);
                        await memory.WriteExternalFileAsync(p, external, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        byte[] content = entry.Length == 0 ? [] : new byte[entry.Length];
                        if (entry.DataStream is { } data && content.Length > 0) await data.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
                        await fs.WriteFileAsync(p, content, cancellationToken).ConfigureAwait(false);
                    }
                    await fs.ChangeModeAsync(p, (int)entry.Mode & 0xFFF, cancellationToken).ConfigureAwait(false);
                    await fs.SetModifiedTimeAsync(p, entry.ModificationTime, cancellationToken).ConfigureAwait(false);
                    break;
                }
                case TarEntryType.SymbolicLink:
                    await EnsureParentAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    await RemoveExistingAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    await fs.CreateSymlinkAsync(entry.LinkName, p, cancellationToken).ConfigureAwait(false);
                    break;
                case TarEntryType.HardLink:
                {
                    string? target = Normalize(entry.LinkName);
                    if (target is null || !await fs.ExistsAsync(target, cancellationToken).ConfigureAwait(false)) { skipped++; continue; }
                    await EnsureParentAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    await RemoveExistingAsync(fs, p, cancellationToken).ConfigureAwait(false);
                    await fs.CopyAsync(target, p, cancellationToken).ConfigureAwait(false);
                    FileMetadata st = await fs.StatAsync(target, cancellationToken).ConfigureAwait(false);
                    await fs.ChangeModeAsync(p, st.Mode & 0xFFF, cancellationToken).ConfigureAwait(false);
                    break;
                }
                default:
                    // Character and block devices, FIFOs, GNU sparse and volume headers.
                    skipped++;
                    continue;
            }
            created.Add(p.Value);
            entries++;
        }
        foreach (string dir in opaque)
            await ClearOpaqueAsync(fs, VPath.Parse(dir), created, cancellationToken).ConfigureAwait(false);
        return new LayerApplyResult(entries, whiteouts, skipped);
    }

    /// <summary>Wraps <paramref name="archive"/> in the decompressor its first bytes name (gzip 1f 8b, zstd 28 b5 2f fd), or none.</summary>
    internal static async Task<Stream> DecompressAsync(Stream archive, CancellationToken ct)
    {
        byte[] head = new byte[4];
        int n = 0;
        while (n < head.Length)
        {
            int r = await archive.ReadAsync(head.AsMemory(n), ct).ConfigureAwait(false);
            if (r == 0) break;
            n += r;
        }
        Stream all = new PrefixedStream(head.AsMemory(0, n), archive);
        if (n >= 2 && head[0] == 0x1f && head[1] == 0x8b) return new GZipStream(all, CompressionMode.Decompress);
        if (n >= 4 && head[0] == 0x28 && head[1] == 0xb5 && head[2] == 0x2f && head[3] == 0xfd) return new ZstandardStream(all, CompressionMode.Decompress);
        return all;
    }

    /// <summary>An archive member's path as an absolute, normalised path; null for one that would leave the root.</summary>
    internal static string? Normalize(string name)
    {
        string s = name.Replace('\\', '/');
        var parts = new List<string>();
        foreach (string part in s.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") return null;
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    static async Task ClearOpaqueAsync(IFileSystem fs, VPath dir, HashSet<string> created, CancellationToken ct)
    {
        if (!await IsDirectoryAsync(fs, dir, ct).ConfigureAwait(false)) return;
        foreach (DirectoryEntry e in await fs.ReadDirectoryAsync(dir, ct).ConfigureAwait(false))
        {
            VPath child = dir.Join(e.Name);
            if (!created.Contains(child.Value)) await fs.RemoveAsync(child, recursive: true, ct).ConfigureAwait(false);
            else if (e.Type == FileType.Directory) await ClearOpaqueAsync(fs, child, created, ct).ConfigureAwait(false);
        }
    }

    static async Task EnsureParentAsync(IFileSystem fs, VPath p, CancellationToken ct)
    {
        VPath? parent = p.Parent;
        if (parent is { IsRoot: false } d && !await fs.ExistsAsync(d, ct).ConfigureAwait(false))
            await fs.CreateDirectoryAsync(d, recursive: true, ct).ConfigureAwait(false);
    }

    static async Task RemoveExistingAsync(IFileSystem fs, VPath p, CancellationToken ct)
    {
        if (await LinkExistsAsync(fs, p, ct).ConfigureAwait(false)) await fs.RemoveAsync(p, recursive: true, ct).ConfigureAwait(false);
    }

    static async Task<bool> LinkExistsAsync(IFileSystem fs, VPath p, CancellationToken ct) =>
        await TryStatLinkAsync(fs, p, ct).ConfigureAwait(false) is not null;

    static async Task<FileMetadata?> TryStatLinkAsync(IFileSystem fs, VPath p, CancellationToken ct)
    {
        try
        {
            return await fs.StatLinkAsync(p, ct).ConfigureAwait(false);
        }
        catch (FileSystemException)
        {
            return null;
        }
    }

    static async Task<bool> IsDirectoryAsync(IFileSystem fs, VPath p, CancellationToken ct)
    {
        try
        {
            return (await fs.StatAsync(p, ct).ConfigureAwait(false)).IsDirectory;
        }
        catch (FileSystemException)
        {
            return false;
        }
    }

    /// <summary>A few bytes already read, then the rest of a stream.</summary>
    sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        ReadOnlyMemory<byte> _prefix = prefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_prefix.Length > 0)
            {
                int n = Math.Min(buffer.Length, _prefix.Length);
                _prefix.Span[..n].CopyTo(buffer);
                _prefix = _prefix[n..];
                return n;
            }
            return rest.Read(buffer);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_prefix.Length > 0) return Read(buffer.Span);
            return await rest.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
