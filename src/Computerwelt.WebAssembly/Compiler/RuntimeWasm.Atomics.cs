// The threads proposal's atomic memory instructions for compiled code
// (LiftoffCompiler::AtomicLoadMem, AtomicStoreMem, AtomicBinop,
// AtomicCompareExchange, AtomicWait, AtomicNotify in
// src/wasm/baseline/liftoff-compiler.cc).
//
// V8 emits the machine's atomic instructions inline. Here an access the
// compiler has checked (in bounds, naturally aligned) reaches one of these
// helpers with a managed pointer into the memory's array, and they are .NET's
// Interlocked and Volatile operations on it: sequentially consistent, as wasm
// atomics are (Interlocked operations are full fences; an atomic load is an
// acquire load, which with stores that are exchanges is SC on x64 and ARM64).
// 8- and 16-bit read-modify-writes that .NET has no instruction for are a
// compare-exchange loop on the narrow cell itself. Wait and notify go to the
// runtime's concurrency policy (RuntimeAttributes.ConcurrencyPolicy), as the
// interpreter's do.
using System.Runtime.CompilerServices;
using System.Threading;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.WebAssembly.Compiler;

public static partial class RuntimeWasm
{
    // ---- Stores ------------------------------------------------------------------------

    public static void AtomicStore8(ref byte p, int value) => Interlocked.Exchange(ref p, (byte)value);

    public static void AtomicStore16(ref byte p, int value) => Interlocked.Exchange(ref Unsafe.As<byte, ushort>(ref p), (ushort)value);

    public static void AtomicStore32(ref byte p, int value) => Interlocked.Exchange(ref Unsafe.As<byte, int>(ref p), value);

    public static void AtomicStore64(ref byte p, long value) => Interlocked.Exchange(ref Unsafe.As<byte, long>(ref p), value);

    // ---- Read-modify-write: the old value, zero-extended ---------------------------------

    public static int AtomicAdd8(ref byte p, int v)
    {
        byte old;
        do old = Volatile.Read(ref p); while (Interlocked.CompareExchange(ref p, (byte)(old + v), old) != old);
        return old;
    }

    public static int AtomicAdd16(ref byte p, int v)
    {
        ref ushort c = ref Unsafe.As<byte, ushort>(ref p);
        ushort old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, (ushort)(old + v), old) != old);
        return old;
    }

    public static int AtomicAdd32(ref byte p, int v) => Interlocked.Add(ref Unsafe.As<byte, int>(ref p), v) - v;

    public static long AtomicAdd64(ref byte p, long v) => Interlocked.Add(ref Unsafe.As<byte, long>(ref p), v) - v;

    public static int AtomicSub8(ref byte p, int v) => AtomicAdd8(ref p, -v);

    public static int AtomicSub16(ref byte p, int v) => AtomicAdd16(ref p, -v);

    public static int AtomicSub32(ref byte p, int v) => AtomicAdd32(ref p, -v);

    public static long AtomicSub64(ref byte p, long v) => AtomicAdd64(ref p, -v);

    public static int AtomicAnd8(ref byte p, int v)
    {
        byte old;
        do old = Volatile.Read(ref p); while (Interlocked.CompareExchange(ref p, (byte)(old & v), old) != old);
        return old;
    }

    public static int AtomicAnd16(ref byte p, int v)
    {
        ref ushort c = ref Unsafe.As<byte, ushort>(ref p);
        ushort old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, (ushort)(old & v), old) != old);
        return old;
    }

    public static int AtomicAnd32(ref byte p, int v) => Interlocked.And(ref Unsafe.As<byte, int>(ref p), v);

    public static long AtomicAnd64(ref byte p, long v) => Interlocked.And(ref Unsafe.As<byte, long>(ref p), v);

    public static int AtomicOr8(ref byte p, int v)
    {
        byte old;
        do old = Volatile.Read(ref p); while (Interlocked.CompareExchange(ref p, (byte)(old | v), old) != old);
        return old;
    }

    public static int AtomicOr16(ref byte p, int v)
    {
        ref ushort c = ref Unsafe.As<byte, ushort>(ref p);
        ushort old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, (ushort)(old | v), old) != old);
        return old;
    }

    public static int AtomicOr32(ref byte p, int v) => Interlocked.Or(ref Unsafe.As<byte, int>(ref p), v);

    public static long AtomicOr64(ref byte p, long v) => Interlocked.Or(ref Unsafe.As<byte, long>(ref p), v);

    public static int AtomicXor8(ref byte p, int v)
    {
        byte old;
        do old = Volatile.Read(ref p); while (Interlocked.CompareExchange(ref p, (byte)(old ^ v), old) != old);
        return old;
    }

    public static int AtomicXor16(ref byte p, int v)
    {
        ref ushort c = ref Unsafe.As<byte, ushort>(ref p);
        ushort old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, (ushort)(old ^ v), old) != old);
        return old;
    }

    public static int AtomicXor32(ref byte p, int v)
    {
        ref int c = ref Unsafe.As<byte, int>(ref p);
        int old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, old ^ v, old) != old);
        return old;
    }

    public static long AtomicXor64(ref byte p, long v)
    {
        ref long c = ref Unsafe.As<byte, long>(ref p);
        long old;
        do old = Volatile.Read(ref c); while (Interlocked.CompareExchange(ref c, old ^ v, old) != old);
        return old;
    }

    public static int AtomicXchg8(ref byte p, int v) => Interlocked.Exchange(ref p, (byte)v);

    public static int AtomicXchg16(ref byte p, int v) => Interlocked.Exchange(ref Unsafe.As<byte, ushort>(ref p), (ushort)v);

    public static int AtomicXchg32(ref byte p, int v) => Interlocked.Exchange(ref Unsafe.As<byte, int>(ref p), v);

    public static long AtomicXchg64(ref byte p, long v) => Interlocked.Exchange(ref Unsafe.As<byte, long>(ref p), v);

    // The expected value is wrapped to the access's width, as V8 does.
    public static int AtomicCmpxchg8(ref byte p, int expected, int replacement) =>
        Interlocked.CompareExchange(ref p, (byte)replacement, (byte)expected);

    public static int AtomicCmpxchg16(ref byte p, int expected, int replacement) =>
        Interlocked.CompareExchange(ref Unsafe.As<byte, ushort>(ref p), (ushort)replacement, (ushort)expected);

    public static int AtomicCmpxchg32(ref byte p, int expected, int replacement) =>
        Interlocked.CompareExchange(ref Unsafe.As<byte, int>(ref p), replacement, expected);

    public static long AtomicCmpxchg64(ref byte p, long expected, long replacement) =>
        Interlocked.CompareExchange(ref Unsafe.As<byte, long>(ref p), replacement, expected);

    /// <summary>atomic.fence.</summary>
    public static void AtomicFence() => Interlocked.MemoryBarrier();

    // ---- Wait and notify ---------------------------------------------------------------------

    /// <summary>memory.atomic.notify at a checked address: the waiters woken.</summary>
    public static int AtomicNotify(long address, int count, int memory, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        MemoryInstance mem = data.Memories[memory];
        data.Frames.Pc[data.Frames.Sp - 1] = pc;
        return data.Context.ConcurrencyPolicy.Notify(mem, address, count);
    }

    /// <summary>memory.atomic.wait32 at a checked address: 0 woken, 1 timed out, 2 not equal.</summary>
    public static int AtomicWait32(long address, int expected, long timeoutNs, int memory, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        MemoryInstance mem = data.Memories[memory];
        data.Frames.Pc[data.Frames.Sp - 1] = pc;
        return data.Context.ConcurrencyPolicy.Wait32(data.Context, mem, address, expected, timeoutNs);
    }

    /// <summary>memory.atomic.wait64 at a checked address.</summary>
    public static int AtomicWait64(long address, long expected, long timeoutNs, int memory, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        MemoryInstance mem = data.Memories[memory];
        data.Frames.Pc[data.Frames.Sp - 1] = pc;
        return data.Context.ConcurrencyPolicy.Wait64(data.Context, mem, address, expected, timeoutNs);
    }
}
