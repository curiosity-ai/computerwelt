using System.Security.Cryptography;
using Computerwelt.WebAssembly.Compiler;

namespace Computerwelt.Unkernel;

/// <summary>
/// The compiled code of kwemu's modules, by content, for every kernel of one
/// <see cref="KernelModule"/>. kwemu emits the same module for the same guest
/// code, so a block a kernel compiled is not compiled again by the next one:
/// the instance takes the methods and clones their constants
/// (<see cref="WasmSharedCode"/>). The JS host has no such cache; V8 compiles
/// each module afresh.
/// </summary>
/// <remarks>
/// The bytes are the guest's and the cache is shared by every kernel in the process, so what it keeps is
/// bounded: at most <see cref="MaxBytes"/> of module bytes (the compiled code an entry keeps grows with them)
/// and <see cref="MaxEntries"/> entries. Past either, the least recently used entry goes, entries whose module
/// never passed validation before any that did: those are the ones a guest makes by writing modules it does
/// not run, and they are kept only on probation. An entry that goes is only forgotten; instances attached to its
/// code keep it.
/// </remarks>
internal sealed class JitCodeCache
{
    /// <summary>Most modules kept.</summary>
    internal const int MaxEntries = 8192;

    /// <summary>Most module bytes kept (kwemu's modules are a few KiB; one may be 1 MiB).</summary>
    internal const long MaxBytes = 64L * 1024 * 1024;

    readonly object _gate = new();
    readonly Dictionary<UInt128, LinkedListNode<Entry>> _entries = [];
    // Least recently used first. Entries move from probation to validated when MarkValidated finds them.
    readonly LinkedList<Entry> _probation = new(), _validated = new();
    long _bytes;

    /// <summary>What every memory the cached code runs against has at least (WasmSharedCode.MinimumMemoryBytes).</summary>
    public long MinimumMemoryBytes { get; init; }

    /// <summary>The wrap mask of every memory the cached code runs against (WasmSharedCode.WrapMask; 0: checked).</summary>
    public long WrapMask { get; init; }

    /// <summary>Entries kept now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    /// <summary>Module bytes kept now.</summary>
    internal long Bytes
    {
        get
        {
            lock (_gate) return _bytes;
        }
    }

    internal sealed record Entry(UInt128 Key, byte[] Bytes, WasmSharedCode Code)
    {
        /// <summary>
        /// A module of these bytes passed validation (<see cref="MarkValidated"/>). Only then may another
        /// with the same bytes skip it: the entry is made before the first one is validated, and a module
        /// that failed must be validated, and refused, every time (the bytes are guest-writable, and the
        /// cache is the kernel module's, shared by every kernel in the process).
        /// </summary>
        public bool Validated;
    }

    static UInt128 Key(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return new UInt128(BitConverter.ToUInt64(hash), BitConverter.ToUInt64(hash[8..]));
    }

    /// <summary>Records that the module of <paramref name="bytes"/> (gotten from <see cref="Get"/>) passed validation.</summary>
    public void MarkValidated(byte[] bytes)
    {
        UInt128 key = Key(bytes);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out LinkedListNode<Entry>? node) || !node.Value.Bytes.AsSpan().SequenceEqual(bytes)) return;
            node.List!.Remove(node);
            node.Value.Validated = true;
            _validated.AddLast(node);
        }
    }

    /// <summary>
    /// The shared code of modules equal to <paramref name="bytes"/>; null when it cannot be kept.
    /// <paramref name="seen"/>: an equal module passed validation already.
    /// </summary>
    public WasmSharedCode? Get(byte[] bytes, out bool seen)
    {
        UInt128 key = Key(bytes);
        seen = false;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out LinkedListNode<Entry>? node))
            {
                // A hash collision would hand one module another's code.
                Entry e = node.Value;
                if (!e.Bytes.AsSpan().SequenceEqual(bytes)) return null;
                seen = e.Validated;
                // Used: to the end of its list.
                LinkedList<Entry> list = node.List!;
                list.Remove(node);
                list.AddLast(node);
                return e.Code;
            }
            if (bytes.Length > MaxBytes / 16) return null;
            while (_entries.Count > 0 && (_entries.Count >= MaxEntries || _bytes + bytes.Length > MaxBytes)) Evict();
            var entry = new Entry(key, bytes, new WasmSharedCode { MinimumMemoryBytes = MinimumMemoryBytes, WrapMask = WrapMask, FixedMemory0 = !Kernel.ArrayMemory });
            _entries[key] = _probation.AddLast(entry);
            _bytes += bytes.Length;
            return entry.Code;
        }
    }

    /// <summary>Forgets the least recently used entry, one that never passed validation if there is one (under the lock).</summary>
    void Evict()
    {
        LinkedListNode<Entry> node = _probation.First ?? _validated.First!;
        node.List!.Remove(node);
        _entries.Remove(node.Value.Key);
        _bytes -= node.Value.Bytes.Length;
    }
}
