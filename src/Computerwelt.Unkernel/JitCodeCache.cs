using System.Collections.Concurrent;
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
internal sealed class JitCodeCache
{
    /// <summary>Most modules kept; past it, new modules are compiled per kernel.</summary>
    const int MaxEntries = 8192;

    readonly ConcurrentDictionary<UInt128, Entry> _entries = new();

    /// <summary>What every memory the cached code runs against has at least (WasmSharedCode.MinimumMemoryBytes).</summary>
    public long MinimumMemoryBytes { get; init; }

    /// <summary>The wrap mask of every memory the cached code runs against (WasmSharedCode.WrapMask; 0: checked).</summary>
    public long WrapMask { get; init; }

    internal sealed record Entry(byte[] Bytes, WasmSharedCode Code)
    {
        /// <summary>
        /// A module of these bytes passed validation (<see cref="MarkValidated"/>). Only then may another
        /// with the same bytes skip it: the entry is made before the first one is validated, and a module
        /// that failed must be validated, and refused, every time (the bytes are guest-writable, and the
        /// cache is the kernel module's, shared by every kernel in the process).
        /// </summary>
        public volatile bool Validated;
    }

    /// <summary>Records that the module of <paramref name="bytes"/> (gotten from <see cref="Get"/>) passed validation.</summary>
    public void MarkValidated(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        var key = new UInt128(BitConverter.ToUInt64(hash), BitConverter.ToUInt64(hash[8..]));
        if (_entries.TryGetValue(key, out Entry? e) && e.Bytes.AsSpan().SequenceEqual(bytes)) e.Validated = true;
    }

    /// <summary>
    /// The shared code of modules equal to <paramref name="bytes"/>; null past the cap.
    /// <paramref name="seen"/>: an equal module passed validation already.
    /// </summary>
    public WasmSharedCode? Get(byte[] bytes, out bool seen)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        var key = new UInt128(BitConverter.ToUInt64(hash), BitConverter.ToUInt64(hash[8..]));
        if (_entries.TryGetValue(key, out Entry? e))
        {
            // A hash collision would hand one module another's code.
            bool equal = e.Bytes.AsSpan().SequenceEqual(bytes);
            seen = equal && e.Validated;
            return equal ? e.Code : null;
        }
        seen = false;
        if (_entries.Count >= MaxEntries) return null;
        e = _entries.GetOrAdd(key, _ => new Entry(bytes, new WasmSharedCode { MinimumMemoryBytes = MinimumMemoryBytes, WrapMask = WrapMask, FixedMemory0 = !Kernel.ArrayMemory }));
        return e.Bytes.AsSpan().SequenceEqual(bytes) ? e.Code : null;
    }
}
