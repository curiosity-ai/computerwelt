// Port of js/core/block.ts: the host side of kwblk (drivers/block/kwblk.c),
// and its disk backends (FileDisk of node/disk.ts, CowDisk, ZeroBase).
//
// The kernel describes each request in memory (struct kwblk_req) and calls
// wasm_driver_block_submit(), which must not suspend. A JavaScript disk may
// answer later through a promise and the reap queue; every disk here is
// synchronous (RandomAccess on a file, or memory), so a request completes in
// the submit and the reap queue stays empty.
namespace Computerwelt.Unkernel;

/// <summary>
/// A kwblk disk (/dev/wda, wdb, ... in the order given). Byte offsets;
/// every call completes before it returns.
/// </summary>
public interface IBlockDevice
{
    /// <summary>Size in bytes (a multiple of 512).</summary>
    long Size { get; }

    /// <summary>The guest may not write it.</summary>
    bool ReadOnly { get; }

    /// <summary>Fills <paramref name="destination"/> from byte offset <paramref name="offset"/>.</summary>
    void Read(long offset, Span<byte> destination);

    /// <summary>Writes <paramref name="source"/> at byte offset <paramref name="offset"/>.</summary>
    void Write(long offset, ReadOnlySpan<byte> source);

    /// <summary>Makes what was written durable.</summary>
    void Flush();
}

/// <summary>Block I/O counters of one kernel.</summary>
public sealed class BlockStats
{
    /// <summary>Read requests.</summary>
    public long Reads;
    /// <summary>Write requests.</summary>
    public long Writes;
    /// <summary>Flush requests.</summary>
    public long Flushes;
    /// <summary>Bytes read.</summary>
    public long BytesRead;
    /// <summary>Bytes written.</summary>
    public long BytesWritten;
}

internal sealed class BlockHost(Kernel k, IReadOnlyList<IBlockDevice> disks)
{
    const int OpRead = 0, OpWrite = 1, OpFlush = 2, OpDiscard = 3, OpWriteZeroes = 4;
    const int FRo = 1, FFlush = 2;
    const int Eio = 5, Erofs = 30, Enodev = 19, Eopnotsupp = 95;
    /// <summary>The most disks the kernel takes (KWBLK_MAX_DEVS): /dev/wda to /dev/wdp.</summary>
    public const int MaxDevs = 16;
    // struct kwblk_req (packed): dev u32 @0, op u32 @4, sector u64 @8, bytes u64 @16,
    // nr_segs u32 @24, status s32 @28, segs[] {addr u64, len u64} @32.
    const int ReqSegs = 32;

    public BlockStats Stats { get; } = new();

    public IReadOnlyList<IBlockDevice> Disks => disks;

    public void Register(HostImports imports)
    {
        imports.Add("unkernel", "wasm_driver_block_info", (a, r) =>
        {
            int dev = a[0].Data.Int32;
            long info = a[1].Data.Int64;
            if ((uint)dev >= (uint)disks.Count || dev >= MaxDevs)
            {
                r[0] = new Wacs.Core.Runtime.Value(-Enodev);
                return;
            }
            IBlockDevice d = disks[dev];
            k.Memory.SetU64(info, (ulong)d.Size);
            k.Memory.SetU32(info + 8, (uint)(FFlush | (d.ReadOnly ? FRo : 0)));
            k.Memory.SetU32(info + 12, 512);
            r[0] = new Wacs.Core.Runtime.Value(0);
        });
        imports.Add("unkernel", "wasm_driver_block_submit", (a, r) => r[0] = new Wacs.Core.Runtime.Value(Submit(a[0].Data.Int64)));
        imports.Add("unkernel", "wasm_driver_block_reap", (a, r) => r[0] = new Wacs.Core.Runtime.Value(0L));
    }

    int Submit(long p)
    {
        GuestMemory m = k.Memory;
        int dev = (int)m.U32(p);
        int op = (int)m.U32(p + 4);
        long off = (long)m.U64(p + 8) * 512;
        long bytes = (long)m.U64(p + 16);
        int nseg = (int)m.U32(p + 24);
        if ((uint)dev >= (uint)disks.Count) return -Enodev;
        IBlockDevice d = disks[dev];
        if (op != OpFlush && off + bytes > d.Size) return -Eio;
        try
        {
            switch (op)
            {
                case OpRead:
                    Stats.Reads++;
                    Stats.BytesRead += bytes;
                    for (int i = 0; i < nseg; i++)
                    {
                        long addr = (long)m.U64(p + ReqSegs + 16 * i), len = (long)m.U64(p + ReqSegs + 16 * i + 8);
                        d.Read(off, m.Span(addr, (int)len));
                        off += len;
                    }
                    return 0;
                case OpWrite:
                    if (d.ReadOnly) return -Erofs;
                    Stats.Writes++;
                    Stats.BytesWritten += bytes;
                    for (int i = 0; i < nseg; i++)
                    {
                        long addr = (long)m.U64(p + ReqSegs + 16 * i), len = (long)m.U64(p + ReqSegs + 16 * i + 8);
                        d.Write(off, m.Span(addr, (int)len));
                        off += len;
                    }
                    return 0;
                case OpFlush:
                    Stats.Flushes++;
                    d.Flush();
                    return 0;
                case OpDiscard:
                case OpWriteZeroes:
                default:
                    return -Eopnotsupp;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            k.Log($"[host] block: wd{(char)('a' + dev)} op {op} @{off}+{bytes}: {e.Message}");
            return -Eio;
        }
    }
}

/// <summary>A disk image file (node/disk.ts FileDisk): positional reads and writes.</summary>
public sealed class FileDisk : IBlockDevice, IDisposable
{
    readonly Microsoft.Win32.SafeHandles.SafeFileHandle _handle;

    /// <summary>Opens <paramref name="path"/>; read-only unless <paramref name="writable"/>.</summary>
    public FileDisk(string path, bool writable = false)
    {
        _handle = File.OpenHandle(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read,
            writable ? FileShare.Read : FileShare.ReadWrite);
        ReadOnly = !writable;
        Size = RandomAccess.GetLength(_handle) / 512 * 512;
        Path = path;
    }

    /// <summary>The image file.</summary>
    public string Path { get; }

    /// <inheritdoc/>
    public long Size { get; }

    /// <inheritdoc/>
    public bool ReadOnly { get; }

    /// <inheritdoc/>
    public void Read(long offset, Span<byte> destination)
    {
        int n = 0;
        while (n < destination.Length)
        {
            int got = RandomAccess.Read(_handle, destination[n..], offset + n);
            if (got <= 0)
            {
                destination[n..].Clear();
                return;
            }
            n += got;
        }
    }

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> source) => RandomAccess.Write(_handle, source, offset);

    /// <inheritdoc/>
    public void Flush() => RandomAccess.FlushToDisk(_handle);

    /// <inheritdoc/>
    public void Dispose() => _handle.Dispose();
}

/// <summary>
/// A copy-on-write overlay (4 KiB blocks, kept in memory) over a read-only
/// base (js/core/block.ts CowDisk without a store): the guest may write; the
/// base never changes, and the writes are gone with the overlay.
/// </summary>
public sealed class CowDisk(IBlockDevice baseDisk) : IBlockDevice
{
    const int Block = 4096;
    readonly Dictionary<long, byte[]> _blocks = [];

    /// <summary>Bytes the overlay holds.</summary>
    public long OverlayBytes => (long)_blocks.Count * Block;

    /// <inheritdoc/>
    public long Size => baseDisk.Size;

    /// <inheritdoc/>
    public bool ReadOnly => false;

    /// <inheritdoc/>
    public void Read(long offset, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            long block = offset / Block;
            int within = (int)(offset % Block);
            int take = Math.Min(Block - within, destination.Length);
            if (_blocks.TryGetValue(block, out byte[]? data)) data.AsSpan(within, take).CopyTo(destination);
            else baseDisk.Read(offset, destination[..take]);
            destination = destination[take..];
            offset += take;
        }
    }

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            long block = offset / Block;
            int within = (int)(offset % Block);
            int take = Math.Min(Block - within, source.Length);
            if (!_blocks.TryGetValue(block, out byte[]? data))
            {
                data = new byte[Block];
                if (take < Block) baseDisk.Read(block * Block, data);
                _blocks[block] = data;
            }
            source[..take].CopyTo(data.AsSpan(within));
            source = source[take..];
            offset += take;
        }
    }

    /// <inheritdoc/>
    public void Flush()
    {
    }
}

/// <summary>A disk held in memory: an empty one of a size, or a copy of an image.</summary>
public sealed class MemoryDisk : IBlockDevice
{
    readonly byte[] _data;

    /// <summary>An all-zero disk of <paramref name="size"/> bytes (rounded up to 512).</summary>
    public MemoryDisk(long size) => _data = new byte[(size + 511) / 512 * 512];

    /// <summary>A disk with this content (a copy of it); read-only if asked.</summary>
    public MemoryDisk(ReadOnlySpan<byte> image, bool readOnly = false)
    {
        _data = new byte[(image.Length + 511) / 512 * 512];
        image.CopyTo(_data);
        ReadOnly = readOnly;
    }

    /// <inheritdoc/>
    public long Size => _data.LongLength;

    /// <inheritdoc/>
    public bool ReadOnly { get; }

    /// <inheritdoc/>
    public void Read(long offset, Span<byte> destination) => _data.AsSpan((int)offset, destination.Length).CopyTo(destination);

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> source) => source.CopyTo(_data.AsSpan((int)offset));

    /// <inheritdoc/>
    public void Flush()
    {
    }
}
