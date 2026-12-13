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

    internal sealed record Entry(byte[] Bytes, WasmSharedCode Code);

    /// <summary>The shared code of modules equal to <paramref name="bytes"/>; null past the cap.</summary>
    public WasmSharedCode? Get(byte[] bytes, out bool seen)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        var key = new UInt128(BitConverter.ToUInt64(hash), BitConverter.ToUInt64(hash[8..]));
        if (_entries.TryGetValue(key, out Entry? e))
        {
            // A hash collision would hand one module another's code.
            seen = e.Bytes.AsSpan().SequenceEqual(bytes);
            return seen ? e.Code : null;
        }
        seen = false;
        if (_entries.Count >= MaxEntries) return null;
        e = _entries.GetOrAdd(key, _ => new Entry(bytes, new WasmSharedCode { MinimumMemoryBytes = MinimumMemoryBytes, WrapMask = WrapMask, FixedMemory0 = !Kernel.ArrayMemory }));
        return e.Bytes.AsSpan().SequenceEqual(bytes) ? e.Code : null;
    }
}
