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

    /// <summary>
    /// Writes <paramref name="source"/> at byte offset <paramref name="offset"/>. A write that does not
    /// lie within <see cref="Size"/> is refused (<see cref="ArgumentOutOfRangeException"/>), and nothing
    /// of it written.
    /// </summary>
    void Write(long offset, ReadOnlySpan<byte> source);

    /// <summary>Makes what was written durable.</summary>
    void Flush();
}

/// <summary>
/// A disk that can be part of a machine snapshot (js/core/block.ts
/// snapshotState/snapshotSeal). Snapshots do not copy disks: a disk says
/// which disk it is and keeps a write generation, which changes before the
/// first write after it was made and after each seal; a restore refuses a
/// disk whose identity or generation differs.
/// </summary>
public interface ISnapshotDisk : IBlockDevice
{
    /// <summary>Which disk this is and its write generation now.</summary>
    /// <exception cref="InvalidOperationException">The disk cannot be part of a snapshot (the message says why).</exception>
    DiskSnapshotState SnapshotState();

    /// <summary>
    /// At a snapshot's consistent point (the kernel parked, no request in
    /// flight): make the content durable and return its state, with a
    /// read-only view of the content at this point if the disk can give one
    /// (what a fork layers its writes over). The next write starts a new generation.
    /// </summary>
    DiskSnapshotSeal SnapshotSeal();
}

/// <summary>What <see cref="ISnapshotDisk.SnapshotSeal"/> returns.</summary>
/// <param name="State">The disk's state, which the snapshot records.</param>
/// <param name="Content">The content at the snapshot point, read-only and never changing, or null.</param>
public readonly record struct DiskSnapshotSeal(DiskSnapshotState State, IBlockDevice? Content);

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
    /// <summary>The most segments one request may have (the driver sends far fewer: a request is bounded by the queue limits).</summary>
    const uint MaxSegments = 4096;
    /// <summary>Requests of up to this many segments take nothing from the heap.</summary>
    const uint InlineSegments = 128;

    /// <summary>Refuses a transfer of <paramref name="length"/> bytes at <paramref name="offset"/> that does not lie within a disk of <paramref name="size"/>.</summary>
    internal static void CheckRange(long offset, int length, long size)
    {
        if (offset < 0 || length > size || offset > size - length)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, $"{length} bytes at {offset} are not within the disk's {size}");
    }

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
        ulong sector = m.U64(p + 8), rawBytes = m.U64(p + 16);
        uint nseg = m.U32(p + 24);
        if ((uint)dev >= (uint)disks.Count) return -Enodev;
        IBlockDevice d = disks[dev];
        // Every number here is the guest's: the request must lie within the disk (overflow-free),
        // and its segments add up to exactly the request, each within one span of guest memory.
        // They are copied out first: the guest can write them while they are served, and what is
        // transferred must be what was checked.
        scoped Span<(long Address, int Length)> segments = default;
        if (op != OpFlush)
        {
            ulong size = (ulong)d.Size;
            if (sector > size / 512 || rawBytes > size - sector * 512 || nseg > MaxSegments) return -Eio;
            segments = nseg <= InlineSegments ? stackalloc (long, int)[(int)nseg] : new (long, int)[nseg];
            ulong sum = 0;
            for (int i = 0; i < segments.Length; i++)
            {
                ulong len = m.U64(p + ReqSegs + 16L * i + 8);
                if (len > int.MaxValue || len > rawBytes - sum) return -Eio;
                segments[i] = ((long)m.U64(p + ReqSegs + 16L * i), (int)len);
                sum += len;
            }
            if (sum != rawBytes) return -Eio;
        }
        long off = (long)(sector * 512), bytes = (long)rawBytes;
        try
        {
            switch (op)
            {
                case OpRead:
                    Stats.Reads++;
                    Stats.BytesRead += bytes;
                    foreach ((long addr, int len) in segments)
                    {
                        d.Read(off, m.Span(addr, len));
                        off += len;
                    }
                    return 0;
                case OpWrite:
                    if (d.ReadOnly) return -Erofs;
                    Stats.Writes++;
                    Stats.BytesWritten += bytes;
                    foreach ((long addr, int len) in segments)
                    {
                        d.Write(off, m.Span(addr, len));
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
public sealed class FileDisk : ISnapshotDisk, IDisposable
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
    public void Write(long offset, ReadOnlySpan<byte> source)
    {
        BlockHost.CheckRange(offset, source.Length, Size); // else the file grows
        RandomAccess.Write(_handle, source, offset);
    }

    /// <inheritdoc/>
    public void Flush() => RandomAccess.FlushToDisk(_handle);

    /// <inheritdoc/>
    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// A read-only image is <c>file-ro size=N</c>, generation 0, stamped with
    /// its size and modification time, which catch writes by other programs.
    /// </summary>
    /// <remarks>
    /// Upstream also takes a writable image, whose generation it keeps in a
    /// sidecar file (<c>image.kwsnap</c>); this host refuses one. Upstream's
    /// stamp has the mtime in nanoseconds; .NET reads it in 100 ns units, so
    /// the last two digits are zero here, and a stamp made by the Node host
    /// for the same file does not match.
    /// </remarks>
    public DiskSnapshotState SnapshotState()
    {
        if (!ReadOnly) throw new InvalidOperationException($"{Path}: a writable image file cannot be part of a snapshot on this host");
        long mtimeNs = (File.GetLastWriteTimeUtc(_handle).Ticks - DateTime.UnixEpoch.Ticks) * 100;
        return new DiskSnapshotState(Path, $"file-ro size={Size}", 0, $"size={RandomAccess.GetLength(_handle)} mtime={mtimeNs}");
    }

    /// <inheritdoc/>
    public DiskSnapshotSeal SnapshotSeal() => new(SnapshotState(), this);
}

/// <summary>
/// A copy-on-write overlay (4 KiB blocks, kept in memory) over a read-only
/// base (js/core/block.ts CowDisk without a store): the guest may write; the
/// base never changes, and the writes are gone with the overlay.
/// </summary>
/// <remarks>
/// Snapshots: upstream refuses an overlay kept only in memory that was
/// written, since its process may be gone by the restore. Here a seal
/// freezes the overlay instead (the blocks written after it are copied
/// first), so the snapshot's view of the disk lives as long as the snapshot,
/// in this process, and a fork layers a new overlay over it.
/// </remarks>
public sealed class CowDisk(IBlockDevice baseDisk) : ISnapshotDisk
{
    const int Block = 4096;
    readonly Dictionary<long, byte[]> _blocks = [];
    /// <summary>The blocks of the last seal: a block still shared with it is copied before a write.</summary>
    Dictionary<long, byte[]>? _frozen;
    string _identity = NewIdentity();
    string _name = "an in-memory overlay";
    long _gen;
    bool _sealed = true;
    // A fork's disk shares its identity with its siblings until it is written.
    bool _forked;

    static string NewIdentity() => "memory cow " + Guid.NewGuid().ToString("N");

    /// <summary>A disk of a machine forked from a snapshot: an overlay over the disk's content there, with its state.</summary>
    internal static CowDisk Fork(IBlockDevice content, DiskSnapshotState state) =>
        new(content) { _identity = state.Identity, _gen = state.Gen, _name = state.Name, _forked = true };

    /// <inheritdoc/>
    public DiskSnapshotState SnapshotState() => new(_name, _identity, _gen);

    /// <inheritdoc/>
    public DiskSnapshotSeal SnapshotSeal()
    {
        _sealed = true;
        _frozen = new Dictionary<long, byte[]>(_blocks);
        return new(SnapshotState(), new FrozenOverlay(baseDisk, _frozen));
    }

    /// <summary>A sealed overlay: the blocks at the seal over the base. Never written.</summary>
    sealed class FrozenOverlay(IBlockDevice baseDisk, Dictionary<long, byte[]> blocks) : IBlockDevice
    {
        public long Size => baseDisk.Size;

        public bool ReadOnly => true;

        public void Read(long offset, Span<byte> destination)
        {
            while (!destination.IsEmpty)
            {
                long block = offset / Block;
                int within = (int)(offset % Block);
                int take = Math.Min(Block - within, destination.Length);
                if (blocks.TryGetValue(block, out byte[]? data)) data.AsSpan(within, take).CopyTo(destination);
                else baseDisk.Read(offset, destination[..take]);
                destination = destination[take..];
                offset += take;
            }
        }

        public void Write(long offset, ReadOnlySpan<byte> source) => throw new InvalidOperationException("a snapshot's disk content is read-only");

        public void Flush()
        {
        }
    }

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
        BlockHost.CheckRange(offset, source.Length, Size);
        if (_sealed)
        {
            _sealed = false;
            _gen++;
            if (_forked)
            {
                _forked = false;
                _identity = NewIdentity();
            }
        }
        while (!source.IsEmpty)
        {
            long block = offset / Block;
            int within = (int)(offset % Block);
            int take = Math.Min(Block - within, source.Length);
            if (!_blocks.TryGetValue(block, out byte[]? data))
            {
                data = new byte[Block];
                if (take < Block) baseDisk.Read(block * Block, data.AsSpan(0, (int)Math.Min(Block, Size - block * Block)));
                _blocks[block] = data;
            }
            else if (_frozen is not null && _frozen.TryGetValue(block, out byte[]? held) && ReferenceEquals(held, data))
            {
                data = (byte[])data.Clone();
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
/// <remarks>
/// Snapshots: as for <see cref="CowDisk"/>, a seal freezes the content (the
/// first write after it copies the disk), which the snapshot keeps.
/// </remarks>
public sealed class MemoryDisk : ISnapshotDisk
{
    byte[] _data;
    byte[]? _frozen;
    readonly string _identity = "memory " + Guid.NewGuid().ToString("N");
    long _gen;
    bool _sealed = true;

    /// <inheritdoc/>
    public DiskSnapshotState SnapshotState() => new("a memory disk", _identity, _gen);

    /// <inheritdoc/>
    public DiskSnapshotSeal SnapshotSeal()
    {
        _sealed = true;
        _frozen = _data;
        return new(SnapshotState(), new MemoryDisk(_data));
    }

    /// <summary>A sealed disk's content: read-only, sharing the array the disk copies before its next write.</summary>
    MemoryDisk(byte[] frozen)
    {
        _data = frozen;
        _frozen = frozen;
        ReadOnly = true;
    }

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
    public void Read(long offset, Span<byte> destination)
    {
        BlockHost.CheckRange(offset, destination.Length, Size);
        _data.AsSpan((int)offset, destination.Length).CopyTo(destination);
    }

    /// <inheritdoc/>
    public void Write(long offset, ReadOnlySpan<byte> source)
    {
        BlockHost.CheckRange(offset, source.Length, Size);
        if (_sealed)
        {
            _sealed = false;
            _gen++;
        }
        if (ReferenceEquals(_data, _frozen))
        {
            _data = (byte[])_data.Clone();
            _frozen = null;
        }
        source.CopyTo(_data.AsSpan((int)offset));
    }

    /// <inheritdoc/>
    public void Flush()
    {
    }
}
