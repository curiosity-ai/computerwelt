// Port of js/core/snapshot.ts: what Kernel.SnapshotAsync() returns and
// KernelOptions.Restore takes, the checks a restore makes, and the byte
// encoding (KWSNAP1), which is upstream's byte for byte.
//
// The kernel parks every task at a point where all of its state is in
// memory (arch/wasm/kernel/park.c), so a snapshot is the memory plus a few
// host values. Disks are not copied into the encoding: the snapshot records
// each disk's identity and write generation (DiskSnapshotState), and a
// restore refuses disks that changed since. In this process a snapshot also
// keeps a read-only view of each disk's content at the snapshot point
// (ForkDisks), which upstream does not have: the disks here are mostly
// in memory, and a fork needs something to put its copy-on-write layer over.
// The other devices keep their host side's state (Devices); connections do
// not survive (the kernel resets its vsock connections after a restore).
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Computerwelt.Unkernel;

/// <summary>What a snapshot records about a disk (js/core/block.ts DiskSnapshotState).</summary>
/// <param name="Name">For messages: a path or a store name.</param>
/// <param name="Identity">Which disk: the same for the same content source.</param>
/// <param name="Gen">Write generation: differs whenever the content may differ.</param>
/// <param name="Stamp">What changes when another program writes the disk (a file's size and mtime), if known.</param>
public sealed record DiskSnapshotState(string Name, string Identity, long Gen, string? Stamp = null);

/// <summary>How a <see cref="SnapshotOptions.Hold"/> ends: the kernel goes on, or stops at the snapshot.</summary>
public enum SnapshotHoldDecision
{
    /// <summary>Stop at the snapshot, as without a hold.</summary>
    Stop,
    /// <summary>Go on as after a snapshot without <see cref="SnapshotOptions.Stop"/> (the stored snapshot is then stale).</summary>
    Continue,
}

/// <summary>Options of <see cref="Kernel.SnapshotAsync"/> (js/core/snapshot.ts SnapshotOptions).</summary>
/// <remarks>
/// <see cref="Commit"/> saves a machine without the risk of <see cref="Stop"/>,
/// whose stop comes before the caller has stored the snapshot (a failed store
/// then loses the machine). The kernel waits at its consistent point (every
/// task parked) while the host runs the commit, which stores the snapshot.
/// Completed: the kernel stops there (<see cref="ExitKind.Stopped"/>).
/// Failed, or still running after <see cref="CommitTimeout"/>: the kernel
/// goes on as after a snapshot without <see cref="Stop"/>, and the snapshot
/// fails with a <see cref="SnapshotCommitException"/>. The token is cancelled
/// when the snapshot is given up (the timeout, or the kernel ended); a commit
/// that stored something should then remove it, since the machine runs on past it.
/// </remarks>
public sealed class SnapshotOptions
{
    /// <summary>Stop the kernel right after the copy (no task runs after it).</summary>
    public bool Stop { get; init; }

    /// <summary>Store the snapshot before the kernel is given up (implies <see cref="Stop"/>).</summary>
    public Func<KernelSnapshot, CancellationToken, Task>? Commit { get; init; }

    /// <summary>How long <see cref="Commit"/> may take. Default 30 s.</summary>
    public TimeSpan CommitTimeout { get; init; } = SnapshotLimits.CommitTimeout;

    /// <summary>
    /// After a successful commit: keep the kernel at its consistent point until
    /// this decides (no timeout applies). Needs <see cref="Commit"/>. A failure
    /// stops the kernel (the stored snapshot is safe to resume).
    /// </summary>
    public Func<KernelSnapshot, CancellationToken, Task<SnapshotHoldDecision>>? Hold { get; init; }

    /// <summary>
    /// Have the guest write back its dirty file data and drop its clean file
    /// cache on the way to the snapshot, so that the cache is not saved.
    /// Default: true with <see cref="Stop"/> or <see cref="Commit"/>, false otherwise.
    /// </summary>
    public bool? DropCaches { get; init; }
}

/// <summary>The constants of js/core/snapshot.ts.</summary>
public static class SnapshotLimits
{
    /// <summary>SNAPSHOT_COMMIT_TIMEOUT_MS.</summary>
    public static readonly TimeSpan CommitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>SNAPSHOT_BUSY_RETRIES: how often a snapshot point with host I/O in flight is tried again before the snapshot is refused.</summary>
    public const int BusyRetries = 10;

    /// <summary>SNAPSHOT_BUSY_RETRY_MS: how long the guest runs on between two tries.</summary>
    public static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// HOLD_CLOCK_LAG_MS: the host's wall clock ran ahead of its monotonic clock by
    /// this much over a hold before the guest's monotonic clock is advanced to match.
    /// </summary>
    public const double HoldClockLagMs = 1000;
}

/// <summary>A snapshot was refused, or a restore cannot resume it; the message says why.</summary>
public class SnapshotException : InvalidOperationException
{
    /// <summary>A refusal with its reason.</summary>
    public SnapshotException(string message) : base(message)
    {
    }

    /// <summary>A refusal with its reason and cause.</summary>
    public SnapshotException(string message, Exception? innerException) : base(message, innerException)
    {
    }

    /// <summary>Refused for I/O in flight at each snapshot point tried, or for a mount being made: the same request may succeed a moment later.</summary>
    public bool InFlight { get; init; }
}

/// <summary>
/// A snapshot with a commit was given up after the copy (the commit failed or
/// timed out): the kernel runs on, unless it ended meanwhile for another reason.
/// </summary>
public sealed class SnapshotCommitException(string message, bool timedOut, Exception? innerException)
    : SnapshotException(message, innerException)
{
    /// <summary>The commit took longer than <see cref="SnapshotOptions.CommitTimeout"/>.</summary>
    public bool TimedOut { get; } = timedOut;
}

/// <summary>
/// A saved machine (<see cref="Kernel.SnapshotAsync"/>): resume it with
/// <see cref="KernelOptions.Restore"/>, <see cref="Kernel.Fork"/> or
/// <see cref="LinuxSandboxBuilder.FromSnapshot"/>. <see cref="Encode(Stream)"/>
/// writes upstream's format, which <see cref="Decode(ReadOnlySpan{byte})"/> reads.
/// </summary>
public sealed class KernelSnapshot
{
    internal const string Magic = "KWSNAP1\n";

    internal KernelSnapshot(string fingerprint, int cpus, bool memory64, SnapshotMemory memory, long freeBytes, double monotonicMs, int consoleSize,
        byte[] input, IReadOnlyList<DiskSnapshotState> disks, JsonObject devices, IBlockDevice?[]? diskContents, bool[]? diskReadOnly = null)
    {
        Fingerprint = fingerprint;
        Cpus = cpus;
        Memory64 = memory64;
        Memory = memory;
        FreeBytes = freeBytes;
        MonotonicMs = monotonicMs;
        ConsoleSize = consoleSize;
        Input = input;
        Disks = disks;
        Devices = devices;
        DiskContents = diskContents;
        DiskReadOnly = diskReadOnly;
    }

    /// <summary>The format version (1).</summary>
    public int Version => 1;

    /// <summary>The kernel build it came from (<see cref="Kernel.Fingerprint"/>); a restore refuses another.</summary>
    public string Fingerprint { get; }

    /// <summary>CPUs the machine had; a restore needs the same number.</summary>
    public int Cpus { get; }

    /// <summary>Whether the kernel's memory was 64-bit (the wasm64 kernel).</summary>
    public bool Memory64 { get; }

    internal SnapshotMemory Memory { get; }

    /// <summary>The size of the kernel's memory.</summary>
    public long MemoryBytes => Memory.Length;

    Dictionary<long, Wacs.Core.Runtime.Types.MappedMemory>? _templates;
    readonly object _templateLock = new();

    /// <summary>
    /// A copy-on-write view of the snapshot's memory: the snapshot's own region (never written once made), mapped
    /// privately, so a restore copies a page only when the guest writes it and forks share the pages they read.
    /// </summary>
    internal Wacs.Core.Runtime.Types.MappedMemory CopyOnWriteMemory(long capacity)
    {
        if (capacity <= Memory.Length) return Memory.Region.CopyOnWrite();
        lock (_templateLock)
        {
            // A wrapping memory (GuestMemoryAccess.Wrapped) maps more than the memory holds: a
            // template of that capacity, filled once from the snapshot's region, then viewed
            // copy-on-write like it.
            _templates ??= [];
            if (!_templates.TryGetValue(capacity, out Wacs.Core.Runtime.Types.MappedMemory? t))
            {
                t = Wacs.Core.Runtime.Types.MappedMemory.Create(capacity);
                for (int c = 0; c < Memory.ChunkCount; c++)
                {
                    if (!Memory.IsUsed(c)) continue;
                    Memory.ChunkSpan(c).CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(
                        ref Unsafe.Add(ref t.Base, (nint)((long)c * SnapshotMemory.Chunk)), SnapshotMemory.Chunk));
                }
                _templates[capacity] = t;
            }
            return t.CopyOnWrite();
        }
    }

    /// <summary>
    /// The snapshot's memory copied into a new anonymous region of <paramref name="capacity"/> bytes
    /// with huge pages asked for (<see cref="KernelOptions.HugePages"/>): its used chunks only.
    /// </summary>
    internal Wacs.Core.Runtime.Types.MappedMemory AnonymousMemory(long capacity)
    {
        var region = Wacs.Core.Runtime.Types.MappedMemory.CreateAnonymous(Math.Max(capacity, Memory.Length), hugePages: true);
        for (int c = 0; c < Memory.ChunkCount; c++)
        {
            if (!Memory.IsUsed(c)) continue;
            Memory.ChunkSpan(c).CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(
                ref Unsafe.Add(ref region.Base, (nint)((long)c * SnapshotMemory.Chunk)), SnapshotMemory.Chunk));
        }
        return region;
    }

    /// <summary>Bytes of memory the snapshot holds: the 64 KiB chunks that are not zero.</summary>
    public long StoredBytes => Memory.StoredBytes;

    /// <summary>Bytes of free pages left out of the memory (0 if the kernel reported none).</summary>
    public long FreeBytes { get; }

    /// <summary>The guest's monotonic clock at the snapshot, in ms; a restore continues from it.</summary>
    public double MonotonicMs { get; }

    /// <summary>The console's size, rows &lt;&lt; 16 | cols (0 = unknown).</summary>
    public int ConsoleSize { get; }

    /// <summary>Console input the guest had not read yet.</summary>
    public ReadOnlyMemory<byte> Input { get; }

    /// <summary>The disks, in order (/dev/wda, wdb, ...); a restore needs the same ones, unchanged.</summary>
    public IReadOnlyList<DiskSnapshotState> Disks { get; }

    /// <summary>
    /// The host side of each device the machine had (js/core/snapshot.ts
    /// DeviceSnapshots), by kind: a key is present when the device was
    /// configured, its value null if the kernel had not started its driver.
    /// Kinds this host does not have are kept as they came, so a decoded
    /// snapshot encodes the same.
    /// </summary>
    public JsonObject Devices { get; }

    /// <summary>
    /// The detachable terminal sessions (<see cref="GuestPtyOptions.Detachable"/>)
    /// open at the snapshot point, which the restored guest keeps: take each
    /// over with <see cref="LinuxSandbox.AttachTerminalAsync(TtySessionSnapshot, GuestAttachOptions?, CancellationToken)"/>
    /// within its detach timeout. Empty when there were none.
    /// </summary>
    public IList<TtySessionSnapshot> Ttys { get; } = [];

    /// <summary>
    /// Read-only views of the disks' content at the snapshot point, in this
    /// process (not encoded): what <see cref="ForkDisks"/> layers its writes over.
    /// </summary>
    internal IBlockDevice?[]? DiskContents { get; }

    /// <summary>
    /// A copy of the guest's root file system at the snapshot point, when the machine's root was a
    /// host file system (<see cref="KernelOptions.RootFileSystem"/>), in this process (not encoded):
    /// a machine resumed without a root of its own gets a fresh copy of it.
    /// </summary>
    internal Computerwelt.Emulation.Bash.InMemoryFileSystem? HostRoot { get; set; }

    /// <summary>Whether this snapshot carries a copy of its machine's host root (taken in this process, not decoded).</summary>
    public bool HasRootFileSystem => HostRoot is not null;

    /// <summary>
    /// Per CPU, the module kwemu's JIT had compiled into each table slot (JitHost.Slots):
    /// a restore installs them again, so the resumed machine runs the code it had compiled
    /// (build/kernel-patches). Null for a snapshot without them; encoded after the memory.
    /// </summary>
    internal KeyValuePair<int, byte[]>[]?[]? JitSlots { get; set; }

    /// <summary>The modules <see cref="JitSlots"/> holds, on every CPU.</summary>
    public int JitModules => JitSlots?.Sum(c => c?.Length ?? 0) ?? 0;

    long JitLength => JitSlots is not { } js ? 0 : 4 + js.Sum(c => 4 + (c?.Sum(e => 8L + e.Value.Length) ?? 0));

    /// <summary>Which of the disks the machine could not write: a fork shares their content as it is.</summary>
    internal bool[]? DiskReadOnly { get; }

    /// <summary>Whether this snapshot carries its disks' content (taken in this process, not decoded).</summary>
    public bool HasDiskContent => Disks.Count == 0 || (DiskContents is { } c && Array.TrueForAll(c, d => d is not null));

    /// <summary>
    /// Disks for one more machine resumed from this snapshot: each a
    /// <see cref="CowDisk"/> of its own over the disk's content at the
    /// snapshot point (a read-only disk is shared as it is). The disks match
    /// the snapshot until the machine writes them. Each call gives new ones.
    /// </summary>
    /// <exception cref="SnapshotException">A decoded snapshot: it has no disk content.</exception>
    public IReadOnlyList<IBlockDevice> ForkDisks()
    {
        var disks = new IBlockDevice[Disks.Count];
        for (int i = 0; i < disks.Length; i++)
        {
            IBlockDevice content = DiskContents is { } c && i < c.Length && c[i] is { } d
                ? d
                : throw new SnapshotException($"snapshot: disk {SnapshotChecks.DiskName(i)} ({Disks[i].Name}): this snapshot does not carry its content (it was decoded); give the disks");
            disks[i] = DiskReadOnly is { } ro && i < ro.Length && ro[i] ? content : CowDisk.Fork(content, Disks[i]);
        }
        return disks;
    }

    static readonly JsonSerializerOptions s_json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonWriterOptions s_writer = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The header: everything but the memory and the input, in the order and
    /// the names of js/core/snapshot.ts encodeSnapshot().
    /// </summary>
    byte[] Header()
    {
        using var buf = new MemoryStream();
        using (var w = new Utf8JsonWriter(buf, s_writer))
        {
            w.WriteStartObject();
            w.WriteNumber("version", Version);
            w.WriteString("fingerprint", Fingerprint);
            w.WriteNumber("cpus", Cpus);
            w.WriteBoolean("memory64", Memory64);
            w.WriteNumber("memoryBytes", Memory.Length);
            w.WriteNumber("freeBytes", FreeBytes);
            w.WriteNumber("monotonicMs", MonotonicMs);
            w.WriteNumber("consoleSize", ConsoleSize);
            w.WriteNumber("inputBytes", Input.Length);
            w.WriteNumber("chunks", Memory.UsedChunks);
            // Not upstream's: a decoder that does not know it ignores the key and the bytes after the memory.
            if (JitSlots is not null) w.WriteNumber("jitBytes", JitLength);
            w.WriteStartArray("disks");
            foreach (DiskSnapshotState d in Disks)
            {
                w.WriteStartObject();
                w.WriteString("name", d.Name);
                w.WriteString("identity", d.Identity);
                w.WriteNumber("gen", d.Gen);
                if (d.Stamp is not null) w.WriteString("stamp", d.Stamp);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("devices");
            Devices.WriteTo(w, s_json);
            if (Ttys.Count > 0)
            {
                w.WriteStartArray("ttys");
                foreach (TtySessionSnapshot t in Ttys)
                {
                    w.WriteStartObject();
                    w.WriteString("id", t.Id);
                    w.WriteNumber("pid", t.Pid);
                    w.WriteNumber("pts", t.Pts);
                    w.WriteNumber("cols", t.Columns);
                    w.WriteNumber("rows", t.Rows);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return buf.ToArray();
    }

    /// <summary>
    /// Writes the snapshot: "KWSNAP1\n", a u32 header length, the JSON header
    /// (everything but the memory and the input), the input, then each
    /// non-zero 64 KiB chunk of the memory as a u32 chunk index and its bytes.
    /// Little-endian. The format of js/core/snapshot.ts encodeSnapshot().
    /// </summary>
    public void Encode(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        byte[] header = Header();
        Span<byte> u32 = stackalloc byte[4];
        destination.Write(Encoding.ASCII.GetBytes(Magic));
        BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)header.Length);
        destination.Write(u32);
        destination.Write(header);
        destination.Write(Input.Span);
        for (int c = 0; c < Memory.ChunkCount; c++)
        {
            if (!Memory.IsUsed(c)) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)c);
            destination.Write(u32);
            destination.Write(Memory.ChunkSpan(c));
        }
        if (JitSlots is { } js)
        {
            // u32 CPUs; per CPU a u32 count, then per slot a u32 slot, a u32 length and the module.
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)js.Length);
            destination.Write(u32);
            foreach (KeyValuePair<int, byte[]>[]? cpu in js)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)(cpu?.Length ?? 0));
                destination.Write(u32);
                foreach ((int slot, byte[] module) in cpu ?? [])
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)slot);
                    destination.Write(u32);
                    BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)module.Length);
                    destination.Write(u32);
                    destination.Write(module);
                }
            }
        }
    }

    static KeyValuePair<int, byte[]>[]?[] ReadJit(Stream source, long length)
    {
        Span<byte> u32 = stackalloc byte[4];
        long left = length;
        uint Next(Span<byte> b)
        {
            if ((left -= 4) < 0) throw new SnapshotException("snapshot: its JIT modules are cut short");
            source.ReadExactly(b);
            return BinaryPrimitives.ReadUInt32LittleEndian(b);
        }
        uint cpus = Next(u32);
        if (cpus > SnapshotChecks.MaxCpus) throw new SnapshotException($"snapshot: JIT modules for {cpus} CPUs");
        var js = new KeyValuePair<int, byte[]>[]?[cpus];
        for (int c = 0; c < cpus; c++)
        {
            uint n = Next(u32);
            if (n > 1 << 16 || (long)n * 8 > left) throw new SnapshotException($"snapshot: {n} JIT modules on one CPU");
            var slots = new KeyValuePair<int, byte[]>[n];
            for (int i = 0; i < n; i++)
            {
                int slot = (int)Next(u32);
                uint len = Next(u32);
                if (len > 1 << 20 || (left -= len) < 0) throw new SnapshotException("snapshot: a JIT module is larger than its section");
                byte[] module = new byte[len];
                source.ReadExactly(module);
                slots[i] = KeyValuePair.Create(slot, module);
            }
            js[c] = slots;
        }
        if (left != 0) throw new SnapshotException("snapshot: its JIT section has bytes left over");
        return js;
    }

    /// <summary>The encoded snapshot (<see cref="Encode(Stream)"/>) as one array.</summary>
    public byte[] Encode()
    {
        long size = EncodedLength;
        if (size > Array.MaxLength) throw new InvalidOperationException($"snapshot: {size} bytes encoded do not fit one array; encode to a stream");
        using var ms = new MemoryStream((int)size);
        Encode(ms);
        return ms.GetBuffer().Length == ms.Length ? ms.GetBuffer() : ms.ToArray();
    }

    /// <summary>The size of the encoding.</summary>
    public long EncodedLength => Magic.Length + 4 + Header().Length + Input.Length + (long)Memory.UsedChunks * (4 + SnapshotMemory.Chunk) + JitLength;

    /// <summary>The largest header a snapshot may have: it is JSON of a few KiB, plus the host file systems' fids.</summary>
    internal const int MaxHeaderBytes = 64 * 1024 * 1024;

    /// <summary>The most console input a snapshot may carry (what the guest had not read yet).</summary>
    internal const int MaxInputBytes = 64 * 1024 * 1024;

    /// <summary>The largest memory a snapshot may have: the wasm64 kernel's most (<see cref="Kernel.MaxMemoryMiB64"/>).</summary>
    internal const long MaxMemoryBytes = (long)Kernel.MaxMemoryMiB64 << 20;

    /// <summary>
    /// Reads an encoded snapshot (js/core/snapshot.ts decodeSnapshot()). A snapshot is untrusted input: every size
    /// in it is checked against what is left of <paramref name="bytes"/> and against a cap before anything of that
    /// size is made, and anything malformed is a <see cref="SnapshotException"/>.
    /// </summary>
    public static KernelSnapshot Decode(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return DecodeSpan(bytes);
        }
        catch (Exception e) when (Malformed(e))
        {
            throw new SnapshotException("snapshot: malformed: " + e.Message, e);
        }
    }

    static KernelSnapshot DecodeSpan(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Magic.Length + 4 || !bytes[..Magic.Length].SequenceEqual(Encoding.ASCII.GetBytes(Magic)))
            throw new SnapshotException("not an unkernel snapshot");
        long p = Magic.Length;
        uint hlen = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)p..]);
        p += 4;
        if (hlen > MaxHeaderBytes || hlen > bytes.Length - p) throw new SnapshotException("snapshot: its header is cut short");
        JsonObject h = ParseHeader(bytes.Slice((int)p, (int)hlen));
        p += hlen;
        long inputBytes = Size(h, "inputBytes", MaxInputBytes);
        if (inputBytes > bytes.Length - p) throw new SnapshotException("snapshot: its console input is cut short");
        byte[] input = bytes.Slice((int)p, (int)inputBytes).ToArray();
        p += inputBytes;
        long memoryBytes = Size(h, "memoryBytes", MaxMemoryBytes);
        long chunks = Size(h, "chunks", memoryBytes / SnapshotMemory.Chunk);
        if (chunks > (bytes.Length - p) / (4 + SnapshotMemory.Chunk)) throw new SnapshotException("snapshot: its memory is cut short");
        var memory = new SnapshotMemory(memoryBytes);
        for (long i = 0; i < chunks; i++)
        {
            uint c = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)p..]);
            memory.Set(c, bytes.Slice((int)p + 4, SnapshotMemory.Chunk));
            p += 4 + SnapshotMemory.Chunk;
        }
        KernelSnapshot snap = FromHeader(h, memory, input);
        if (h["jitBytes"] is not null)
        {
            long jitBytes = Size(h, "jitBytes", long.MaxValue);
            if (jitBytes > bytes.Length - p) throw new SnapshotException("snapshot: its JIT modules are cut short");
            using var ms = new MemoryStream(bytes.Slice((int)p, (int)jitBytes).ToArray());
            snap.JitSlots = ReadJit(ms, jitBytes);
        }
        return snap;
    }

    /// <summary>
    /// Reads an encoded snapshot from a stream. A snapshot is untrusted input: every size in it is checked
    /// against a cap (and, for a stream that can seek, against what is left of it) before anything of that size
    /// is made, and anything malformed or cut short is a <see cref="SnapshotException"/>.
    /// </summary>
    public static KernelSnapshot Decode(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            return DecodeStream(source);
        }
        catch (Exception e) when (Malformed(e))
        {
            throw new SnapshotException("snapshot: malformed: " + e.Message, e);
        }
    }

    static KernelSnapshot DecodeStream(Stream source)
    {
        // What is left of a stream that knows its length; long.MaxValue for one that does not.
        long Left() => source.CanSeek ? source.Length - source.Position : long.MaxValue;
        Span<byte> head = stackalloc byte[Magic.Length + 4];
        source.ReadExactly(head);
        if (!head[..Magic.Length].SequenceEqual(Encoding.ASCII.GetBytes(Magic))) throw new SnapshotException("not an unkernel snapshot");
        uint hlen = BinaryPrimitives.ReadUInt32LittleEndian(head[Magic.Length..]);
        if (hlen > MaxHeaderBytes || hlen > Left()) throw new SnapshotException("snapshot: its header is cut short");
        JsonObject h = ParseHeader(ReadBlob(source, hlen));
        long inputBytes = Size(h, "inputBytes", MaxInputBytes);
        if (inputBytes > Left()) throw new SnapshotException("snapshot: its console input is cut short");
        byte[] input = ReadBlob(source, (int)inputBytes);
        long memoryBytes = Size(h, "memoryBytes", MaxMemoryBytes);
        long chunks = Size(h, "chunks", memoryBytes / SnapshotMemory.Chunk);
        if (chunks > Left() / (4 + SnapshotMemory.Chunk)) throw new SnapshotException("snapshot: its memory is cut short");
        var memory = new SnapshotMemory(memoryBytes);
        byte[] buf = new byte[4 + SnapshotMemory.Chunk];
        for (long i = 0; i < chunks; i++)
        {
            source.ReadExactly(buf);
            memory.Set(BinaryPrimitives.ReadUInt32LittleEndian(buf), buf.AsSpan(4));
        }
        KernelSnapshot snap = FromHeader(h, memory, input);
        if (h["jitBytes"] is not null)
        {
            long jitBytes = Size(h, "jitBytes", long.MaxValue);
            if (jitBytes > Left()) throw new SnapshotException("snapshot: its JIT modules are cut short");
            snap.JitSlots = ReadJit(source, jitBytes);
        }
        return snap;
    }

    /// <summary>
    /// <paramref name="length"/> bytes of <paramref name="source"/> (at most a cap the caller checked), read in
    /// pieces so that a stream that ends early has made no buffer of the size it claimed.
    /// </summary>
    static byte[] ReadBlob(Stream source, long length)
    {
        const int Piece = 1 << 20;
        if (length <= Piece)
        {
            byte[] small = new byte[length];
            source.ReadExactly(small);
            return small;
        }
        using var ms = new MemoryStream();
        byte[] piece = new byte[Piece];
        for (long left = length; left > 0;)
        {
            int n = (int)Math.Min(left, Piece);
            source.ReadExactly(piece, 0, n);
            ms.Write(piece, 0, n);
            left -= n;
        }
        return ms.ToArray();
    }

    /// <summary>A header's size field: a whole number from 0 to <paramref name="max"/>, or the snapshot is refused.</summary>
    static long Size(JsonObject h, string name, long max)
    {
        if (h[name] is not JsonValue v || !v.TryGetValue(out long n)) throw new SnapshotException($"snapshot: its header has no {name}");
        if (n < 0 || n > max) throw new SnapshotException($"snapshot: {name} {n} is out of range (0 to {max})");
        return n;
    }

    /// <summary>What reading a malformed snapshot can throw besides a <see cref="SnapshotException"/>: refused as one.</summary>
    static bool Malformed(Exception e) => e is not SnapshotException
        && e is EndOfStreamException or System.Text.Json.JsonException or InvalidOperationException or FormatException or OverflowException
            or InvalidCastException or KeyNotFoundException or ArgumentException or IndexOutOfRangeException or NullReferenceException;

    static JsonObject ParseHeader(ReadOnlySpan<byte> json)
    {
        if (JsonNode.Parse(json) is not JsonObject h) throw new SnapshotException("not an unkernel snapshot (its header is not an object)");
        long version = h["version"] is JsonValue v && v.TryGetValue(out long n) ? n : -1;
        if (version != 1) throw new SnapshotException($"unsupported snapshot version {h["version"]?.ToJsonString() ?? "undefined"}");
        return h;
    }

    static KernelSnapshot FromHeader(JsonObject h, SnapshotMemory memory, byte[] input)
    {
        int cpus = h["cpus"] is JsonValue cv && cv.TryGetValue(out long c) && c > 1 && c <= int.MaxValue ? (int)c : 1;
        var disks = new List<DiskSnapshotState>();
        if (h["disks"] is JsonArray da)
        {
            foreach (JsonNode? d in da)
            {
                if (d is not JsonObject o) continue;
                disks.Add(new DiskSnapshotState(Str(o["name"]) ?? "", Str(o["identity"]) ?? "", o["gen"] is JsonValue g && g.TryGetValue(out long gen) ? gen : 0, Str(o["stamp"])));
            }
        }
        JsonObject devices = h["devices"] is JsonObject dv ? (JsonObject)dv.DeepClone() : [];
        var snap = new KernelSnapshot(Str(h["fingerprint"]) ?? "", cpus, h["memory64"] is JsonValue m && m.TryGetValue(out bool m64) && m64, memory,
            h["freeBytes"] is JsonValue f && f.TryGetValue(out long free) ? free : 0, Num(h["monotonicMs"]), (int)Num(h["consoleSize"]), input, disks, devices, null);
        if (h["ttys"] is JsonArray ta)
        {
            foreach (JsonNode? t in ta)
            {
                if (t is JsonObject o && Str(o["id"]) is { } id)
                    snap.Ttys.Add(new TtySessionSnapshot(id, (int)Num(o["pid"]), (int)Num(o["pts"]), (int)Num(o["cols"]), (int)Num(o["rows"])));
            }
        }
        return snap;
    }

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    static double Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : 0;
}

/// <summary>
/// A snapshot's copy of the kernel's memory, laid out as the memory is: one region of its size, in which a chunk
/// (64 KiB) the kernel never used is a hole. On Linux and macOS the region is a sparse file in
/// <see cref="Wacs.Core.Runtime.Types.MappedMemory.ScratchDirectory"/> with no name once open: written with
/// ordinary writes while the snapshot is made (so a full disk is an <see cref="IOException"/>, not a fault), then
/// mapped read-only, so its pages are the file's and the kernel can drop them; on Windows it is a region the paging
/// file backs. Not written once made, so restores and forks share it: a restore maps it copy-on-write
/// (<see cref="KernelSnapshot"/>), and nothing else holds a second copy.
/// </summary>
internal sealed class SnapshotMemory
{
    public const int Chunk = 65536;
    const int Page = 4096;
    const int PagesPerChunk = Chunk / Page;

    readonly bool[] _used;
    readonly object _gate = new();
    FileStream? _file;
    Wacs.Core.Runtime.Types.MappedMemory? _region;

    public SnapshotMemory(long length)
    {
        if (length < 0 || length % Chunk != 0) throw new SnapshotException("snapshot memory must be whole 64 KiB pages");
        Length = length;
        _used = new bool[length / Chunk];
        if (length == 0) return;
        if (OperatingSystem.IsWindows())
        {
            _region = Wacs.Core.Runtime.Types.MappedMemory.Create(length);
        }
        else
        {
            string directory = Wacs.Core.Runtime.Types.MappedMemory.ScratchDirectory;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".snapshot");
            // Owner-only from creation: the file holds a whole guest's memory.
            _file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                BufferSize = 1,
                UnixCreateMode = Wacs.Core.Runtime.Types.MappedMemory.PrivateFileMode,
            });
            File.Delete(path);
            _file.SetLength(length);
        }
    }

    public long Length { get; }

    public int UsedChunks { get; private set; }

    public long StoredBytes => (long)UsedChunks * Chunk;

    public int ChunkCount => _used.Length;

    public bool IsUsed(int chunk) => _used[chunk];

    /// <summary>A chunk's bytes (zero where it is not used). Ends writing: the snapshot is complete from the first read.</summary>
    public ReadOnlySpan<byte> ChunkSpan(int chunk)
    {
        Wacs.Core.Runtime.Types.MappedMemory region = Region;
        return System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref region.Base, (nint)((long)chunk * Chunk)), Chunk);
    }

    /// <summary>The region holding the snapshot, mapped (read-only) once it is complete.</summary>
    public Wacs.Core.Runtime.Types.MappedMemory Region
    {
        get
        {
            lock (_gate)
            {
                if (_region is null)
                {
                    if (_file is null) throw new SnapshotException("snapshot: the memory is empty");
                    _file.Flush();
                    _region = Wacs.Core.Runtime.Types.MappedMemory.OpenFrozen(_file, Length);
                    _file = null;
                }
                return _region;
            }
        }
    }

    void Write(int chunk, ReadOnlySpan<byte> data)
    {
        if (_file is { } file)
        {
            RandomAccess.Write(file.SafeFileHandle, data, (long)chunk * Chunk);
            return;
        }
        if (_region is null || !OperatingSystem.IsWindows()) throw new InvalidOperationException("snapshot: the memory is complete and cannot be written");
        data.CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref Unsafe.Add(ref _region.Base, (nint)((long)chunk * Chunk)), Chunk));
    }

    internal void Set(uint chunk, ReadOnlySpan<byte> data)
    {
        if (chunk >= _used.Length) throw new SnapshotException($"snapshot: chunk {chunk} is outside the memory ({Length} bytes)");
        if (data.IndexOfAnyExcept((byte)0) < 0)
        {
            if (!_used[chunk]) return;
            Write((int)chunk, new byte[Chunk]);
            _used[chunk] = false;
            UsedChunks--;
            return;
        }
        Write((int)chunk, data);
        if (!_used[chunk]) UsedChunks++;
        _used[chunk] = true;
    }

    /// <summary>
    /// Copies the kernel's memory, leaving out the pages it reported free
    /// (<paramref name="free"/>: one bit per 4 KiB page, least significant bit
    /// first, for the first <paramref name="bits"/> pages): they read as zero,
    /// which is what a restore gives them (copySnapshotMemory).
    /// </summary>
    public static SnapshotMemory Capture(GuestMemory mem, ReadOnlySpan<byte> free, long bits, out long freeBytes)
    {
        var s = new SnapshotMemory(mem.Length);
        long pages = Math.Min(Math.Min(bits, mem.Length / Page), (long)free.Length * 8);
        long skipped = 0;
        byte[] copy = new byte[Chunk];
        for (int c = 0; c < s._used.Length; c++)
        {
            long first = (long)c * PagesPerChunk;
            // The chunk's 16 bits, set where a page is free.
            int mask = 0;
            for (int i = 0; i < PagesPerChunk && first + i < pages; i++)
            {
                long p = first + i;
                if ((free[(int)(p >> 3)] & (1 << (int)(p & 7))) != 0) mask |= 1 << i;
            }
            skipped += System.Numerics.BitOperations.PopCount((uint)mask);
            if (mask == 0xffff) continue;
            ReadOnlySpan<byte> src = mem.Span((long)c * Chunk, Chunk);
            if (mask == 0)
            {
                if (src.IndexOfAnyExcept((byte)0) < 0) continue;
                s.Write(c, src);
            }
            else
            {
                src.CopyTo(copy);
                for (int i = 0; i < PagesPerChunk; i++)
                {
                    if ((mask & (1 << i)) != 0) copy.AsSpan(i * Page, Page).Clear();
                }
                if (copy.AsSpan().IndexOfAnyExcept((byte)0) < 0) continue;
                s.Write(c, copy);
            }
            s._used[c] = true;
            s.UsedChunks++;
        }
        freeBytes = skipped * Page;
        return s;
    }

    /// <summary>
    /// Copies the snapshot over a fresh instance's memory of the same size
    /// (restoreSnapshotMemory): a chunk that is zero in the snapshot is
    /// cleared where <paramref name="dst"/> may hold something (below
    /// <paramref name="dstUsedEnd"/>, the kernel image's end; everything above
    /// it is zero in a fresh instance).
    /// </summary>
    public void RestoreInto(GuestMemory dst, long dstUsedEnd, bool onTemplate = false)
    {
        if (dst.Length != Length) throw new SnapshotException($"snapshot: the memory is {Length} bytes, the instance's {dst.Length}");
        for (int c = 0; c < _used.Length; c++)
        {
            Span<byte> to = dst.Span((long)c * Chunk, Chunk);
            if (_used[c])
            {
                // A copy-on-write view of the snapshot holds it already: only what
                // instantiation wrote (below dstUsedEnd) is copied again.
                if (!onTemplate || (long)c * Chunk < dstUsedEnd) ChunkSpan(c).CopyTo(to);
            }
            else if ((long)c * Chunk < dstUsedEnd) to.Clear();
        }
    }
}

/// <summary>Why a machine cannot resume a snapshot (snapshotCpuMismatch, snapshotDiskMismatch, snapshotDeviceMismatch).</summary>
internal static class SnapshotChecks
{
    /// <summary>MAX_CPUS (js/core/cpu.ts): the kernel's limit.</summary>
    public const int MaxCpus = 16;

    /// <summary>The devices of a snapshot that a restore must find configured, or not, as saved (DeviceKind).</summary>
    public static readonly string[] DeviceKinds = ["display", "sound", "soundIn", "camera", "vsock", "shm", "network", "gpu"];

    public static string DiskName(int i) => "wd" + (char)('a' + i);

    /// <summary>
    /// Why a machine with <paramref name="cpus"/> CPUs cannot resume
    /// <paramref name="saved"/>, or null: a task stays on the CPU it ran on,
    /// so a restore needs every CPU the snapshot had, and no more.
    /// </summary>
    public static string? CpuMismatch(KernelSnapshot saved, int cpus)
    {
        int had = Math.Min(saved.Cpus, MaxCpus);
        cpus = Math.Min(cpus, MaxCpus);
        if (had == cpus) return null;
        return $"the snapshot has {had} CPU{(had == 1 ? "" : "s")}, this machine has {cpus}";
    }

    /// <summary>
    /// Why a machine with the devices <paramref name="present"/> cannot resume
    /// <paramref name="saved"/>, or null: the restored kernel has exactly the
    /// drivers it had, so each device must be configured, or not, as it was.
    /// </summary>
    public static string? DeviceMismatch(JsonObject saved, Func<string, bool> present)
    {
        foreach (string kind in DeviceKinds)
        {
            bool had = saved.ContainsKey(kind);
            if (had && !present(kind)) return $"the snapshot has a {kind} device, which this machine is not given";
            if (!had && present(kind)) return $"the snapshot has no {kind} device, but this machine is given one";
        }
        return null;
    }

    /// <summary>
    /// Why <paramref name="disks"/> cannot resume <paramref name="saved"/>, or
    /// null: the same number of disks, each with the same identity, write
    /// generation and stamp. A disk that changed after the snapshot would not
    /// match the restored kernel's caches (its file systems would be corrupted).
    /// </summary>
    public static string? DiskMismatch(IReadOnlyList<DiskSnapshotState> saved, IReadOnlyList<IBlockDevice> disks)
    {
        for (int i = 0; i < Math.Max(saved.Count, disks.Count); i++)
        {
            if (i >= disks.Count) return $"disk {DiskName(i)} ({saved[i].Name}) is missing: the snapshot has {saved.Count} disk(s), {disks.Count} given";
            if (i >= saved.Count) return $"disk {DiskName(i)} was not in the snapshot: it has {saved.Count} disk(s), {disks.Count} given";
            DiskSnapshotState s = saved[i];
            if (disks[i] is not ISnapshotDisk d) return $"disk {DiskName(i)} cannot be checked against the snapshot (no snapshotState)";
            DiskSnapshotState now;
            try
            {
                now = d.SnapshotState();
            }
            catch (InvalidOperationException e)
            {
                return $"disk {DiskName(i)}: {e.Message}";
            }
            if (now.Identity != s.Identity) return $"disk {DiskName(i)} ({now.Name}) is not the disk of the snapshot ({s.Name})";
            if (now.Gen != s.Gen) return $"disk {DiskName(i)} ({now.Name}) was written after the snapshot (generation {now.Gen}, the snapshot has {s.Gen})";
            if ((now.Stamp ?? "") != (s.Stamp ?? "")) return StampMismatch($"disk {DiskName(i)} ({now.Name})", s, now);
        }
        return null;
    }

    /// <summary>Why a disk with the snapshot's identity and generation has another stamp.</summary>
    static string StampMismatch(string disk, DiskSnapshotState s, DiskSnapshotState now)
    {
        static string? Sha(string? stamp) => stamp is not null && stamp.StartsWith("sha256=", StringComparison.Ordinal) ? stamp["sha256=".Length..] : null;
        string? was = Sha(s.Stamp), isNow = Sha(now.Stamp);
        if (was is not null && isNow is not null) return $"{disk} was given the SHA-256 {isNow}, the snapshot's image has {was}";
        if (was is not null) return $"{disk}: the snapshot knows this image by its SHA-256 ({was}): give that as the distro's sha256";
        if (isNow is not null) return $"{disk} was given a SHA-256, but the snapshot knows this image by its source ({s.Stamp ?? "-"}): restore without sha256";
        string changed = $"{disk} was changed by another program after the snapshot ({s.Stamp ?? "-"}, now {now.Stamp ?? "-"})";
        return s.Identity.StartsWith("distro ", StringComparison.Ordinal)
            ? changed + ", or it is the same image from another file or URL (a snapshot taken with the image's sha256 restores from any copy)"
            : changed;
    }
}
