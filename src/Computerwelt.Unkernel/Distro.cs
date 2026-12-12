// Port of js/core/distro.ts (DistroDisk, probeDistro, the identity hash)
// and readDistroHeader of js/core/block.ts: the distro image, a read-only
// file system labelled kwroot (erofs or ext4) that the base initramfs of the
// bundled kernel mounts as the lower layer of the root overlay. The host
// attaches it as the first disk (/dev/wda), before the others, and never
// writes it (LinuxSandboxBuilder.WithDistro).
//
// A DistroDisk gives the image a content identity for machine snapshots: the
// file system, size, superblock UUID and label, and a hash of the first
// 64 KiB, read once at open. The stamp is the SHA-256 the caller gives (the
// release's), so a snapshot restores with the same image from any copy, or
// else the underlying disk's own stamp (a file's size and mtime).
using System.Buffers.Binary;
using System.Text;

namespace Computerwelt.Unkernel;

/// <summary>What the host read off a distro image (distro.ts DistroInfo).</summary>
/// <param name="Name">Its path, for messages.</param>
/// <param name="FileSystem"><c>erofs</c> or <c>ext4</c>, from its superblock.</param>
/// <param name="Label">The volume label: the base initramfs looks for <c>kwroot</c>.</param>
/// <param name="Uuid">The file system UUID, hex.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="Identity">The content identity a snapshot records.</param>
/// <param name="Sha256">The SHA-256 the caller gave (hex), which a snapshot records as the stamp; or null.</param>
/// <param name="Distro">From the image's distro header, if it has one: the distro's name (<c>/usr/lib/kw-distro</c>).</param>
/// <param name="Image">From the distro header: the image id (<c>/usr/lib/kw-image</c>).</param>
public sealed record DistroInfo(
    string  Name,
    string  FileSystem,
    string  Label,
    string  Uuid,
    long    Size,
    string  Identity,
    string? Sha256,
    string? Distro,
    string? Image);

/// <summary>
/// A distro image as a disk (distro.ts DistroDisk): read-only whatever the
/// underlying disk allows, with a content identity for snapshots.
/// </summary>
public sealed class DistroDisk : ISnapshotDisk, IDisposable
{
    const int Sb = 1024, Head = 65536;
    const uint ErofsMagic = 0xe0f5e1e2;
    const ushort Ext4Magic = 0xef53;
    const string Label = "kwroot";

    readonly IBlockDevice _inner;

    DistroDisk(IBlockDevice inner, DistroInfo info)
    {
        _inner = inner;
        Info = info;
    }

    /// <summary>What was read off the image at open.</summary>
    public DistroInfo Info { get; }

    /// <summary>The disk it reads.</summary>
    public IBlockDevice Inner => _inner;

    /// <summary>
    /// Wraps <paramref name="inner"/> (a <see cref="DistroDisk"/> is returned as it is), reading its first
    /// 64 KiB. <paramref name="sha256"/>, the image's SHA-256 in lowercase hex, replaces the underlying
    /// disk's stamp in snapshots; it is the caller's word, not checked here (<see cref="DistroImages"/>
    /// checks what it downloads).
    /// </summary>
    /// <exception cref="ArgumentException">The image is neither erofs nor ext4, or <paramref name="sha256"/> is not 64 hex digits.</exception>
    public static DistroDisk Open(IBlockDevice inner, string? name = null, string? sha256 = null, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (inner is DistroDisk d) return d;

        name ??= Stamp(inner)?.Name ?? "the distro image";
        byte[] head = new byte[(int)Math.Min(Head, inner.Size)];
        inner.Read(0, head);

        (string Fs, string Label, string Uuid)? fs = Probe(head);
        if (fs is null) throw new ArgumentException($"{name} is neither an erofs nor an ext4 image", nameof(inner));
        if (sha256 is not null && !IsSha256(sha256)) throw new ArgumentException($"{name}: sha256 must be 64 lowercase hex digits", nameof(sha256));
        if (fs.Value.Label != Label) log?.Invoke($"[host] distro: {name} is labelled \"{fs.Value.Label}\", not \"{Label}\": the base initramfs will not find it");

        string identity = $"distro {fs.Value.Fs} size={inner.Size} uuid={fs.Value.Uuid} label={fs.Value.Label} head={Hash53(head)}";
        DistroHeader? h = ReadHeader(head, inner.Size);
        return new DistroDisk(inner, new DistroInfo(name, fs.Value.Fs, fs.Value.Label, fs.Value.Uuid, inner.Size, identity, sha256, h?.Distro, h?.Image));
    }

    /// <summary>Opens the image file at <paramref name="path"/> read-only (<see cref="Open(IBlockDevice, string?, string?, Action{string}?)"/>).</summary>
    public static DistroDisk Open(string path, string? sha256 = null, Action<string>? log = null)
    {
        var file = new FileDisk(path);
        try
        {
            return Open(file, path, sha256, log);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public long Size => _inner.Size;

    /// <inheritdoc/>
    public bool ReadOnly => true;

    /// <inheritdoc/>
    public void Read(long offset, Span<byte> destination) => _inner.Read(offset, destination);

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> source) => throw new InvalidOperationException("the distro image is read-only");

    /// <inheritdoc/>
    public void Flush() { }

    /// <summary>Generation 0 always (nothing writes it), stamped with the SHA-256 when given, else the underlying disk's stamp.</summary>
    public DiskSnapshotState SnapshotState() =>
        new(Info.Name, Info.Identity, 0, Info.Sha256 is not null ? "sha256=" + Info.Sha256 : Stamp(_inner)?.Stamp);

    /// <inheritdoc/>
    public DiskSnapshotSeal SnapshotSeal() => new(SnapshotState(), this);

    /// <summary>Closes the underlying disk, if it can be closed.</summary>
    public void Dispose() => (_inner as IDisposable)?.Dispose();

    /// <summary>The underlying disk's name and stamp (a file's size and mtime), if it can be part of a snapshot.</summary>
    static (string Name, string? Stamp)? Stamp(IBlockDevice d)
    {
        if (d is not ISnapshotDisk s) return null;
        try
        {
            DiskSnapshotState state = s.SnapshotState();
            return (state.Name, state.Stamp ?? state.Identity);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static bool IsSha256(string s) => s.Length == 64 && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The file system in the first bytes of an image (distro.ts probeDistro), or null.</summary>
    internal static (string Fs, string Label, string Uuid)? Probe(ReadOnlySpan<byte> head)
    {
        if (head.Length < Sb + 136) return null;

        // struct erofs_super_block: magic @0, uuid[16] @48, volume_name[16] @64.
        if (BinaryPrimitives.ReadUInt32LittleEndian(head[Sb..]) == ErofsMagic)
            return ("erofs", Text(head.Slice(Sb + 64, 16)), Convert.ToHexStringLower(head.Slice(Sb + 48, 16)));

        // struct ext4_super_block: s_magic @0x38, s_uuid[16] @0x68, s_volume_name[16] @0x78.
        if (BinaryPrimitives.ReadUInt16LittleEndian(head[(Sb + 0x38)..]) == Ext4Magic)
            return ("ext4", Text(head.Slice(Sb + 0x78, 16)), Convert.ToHexStringLower(head.Slice(Sb + 0x68, 16)));

        return null;
    }

    /// <summary>The distro header (block.ts readDistroHeader).</summary>
    internal sealed record DistroHeader(long Size, long Prefetch, long Background, string Distro, string Image);

    /// <summary>The distro header at offset 0 of an image, or null (none, another version, or another size than <paramref name="size"/>).</summary>
    internal static DistroHeader? ReadHeader(ReadOnlySpan<byte> head, long? size = null)
    {
        if (head.Length < 128 || !head[..8].SequenceEqual("KWDISTRO"u8)) return null;

        uint hlen = BinaryPrimitives.ReadUInt32LittleEndian(head[12..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(head[8..]) != 1 || hlen < 128) return null;

        long n        = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[16..]);
        long prefetch = Math.Min((long)BinaryPrimitives.ReadUInt64LittleEndian(head[24..]), n);
        if (size is not null && n != size) return null;

        // A longer header (136) adds `background` at 128; one that names no more than the prefetch means none.
        long bg = hlen >= 136 && head.Length >= 136 ? Math.Min((long)BinaryPrimitives.ReadUInt64LittleEndian(head[128..]), n) : 0;
        return new DistroHeader(n, prefetch, bg > prefetch ? bg : 0, Text(head.Slice(32, 32)), Text(head.Slice(64, 64)));
    }

    static string Text(ReadOnlySpan<byte> b)
    {
        int nul = b.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul < 0 ? b : b[..nul]);
    }

    /// <summary>cyrb53 (distro.ts hash53), hex, 14 digits: the same identity the Node host records for the same image.</summary>
    internal static string Hash53(ReadOnlySpan<byte> b)
    {
        uint h1 = 0xdeadbeef, h2 = 0x41c6ce57;
        foreach (byte c in b)
        {
            h1 = unchecked((h1 ^ c) * 2654435761);
            h2 = unchecked((h2 ^ c) * 1597334677);
        }
        h1 = unchecked(((h1 ^ (h1 >> 16)) * 2246822507) ^ ((h2 ^ (h2 >> 13)) * 3266489909));
        h2 = unchecked(((h2 ^ (h2 >> 16)) * 2246822507) ^ ((h1 ^ (h1 >> 13)) * 3266489909));
        ulong v = 4294967296UL * (2097151 & h2) + h1;
        return v.ToString("x").PadLeft(14, '0');
    }
}
