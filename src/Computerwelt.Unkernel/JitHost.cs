// Port of js/core/jit.ts: the host side of kwemu's JIT tier
// (src/emu/jitcore.zig; contract in include/kw_emu.h).
//
// A kernel whose kwemu is built with the tier imports three functions from
// module "unkernel":
//
//   kw_host_jit_caps() -> u32        bit 0 available, bit 1 32-bit memory,
//                                    bit 4 the kernel's table is offered as
//                                    env.table, bit 5 SIMD, bit 7 tail calls, ...
//   kw_host_jit_compile(ptr, len, slot, flags) -> i32
//                                    compile the module at ptr (it imports
//                                    env.memory and env.table, exports "f")
//                                    and install "f" in table slot `slot`;
//                                    0 ok, -1 failed, 1 ok and compiles cost
//                                    what they should, 2 ok and they are slow
//   kw_host_jit_free(slot)           put the slot's original function back
//
// kwemu owns the slots: stub functions already in the kernel's exported
// __indirect_function_table. The JS host compiles with new
// WebAssembly.Module/Instance; this one decodes the module, instantiates it
// in the kernel's own runtime (so the kernel's call_indirect reaches it
// through the engine's code table) and compiles its function to IL at once,
// which is the JS host's warm call (flags bit 0): the compile happens inside
// the import, never at kwemu's first call.
//
// Where the JS host has the engine's garbage collector release a module once
// its slot is freed (and has to nudge JavaScriptCore and V8 into collecting),
// a freed module here is dropped from the store and the code table at once:
// kwemu frees a slot only when nothing can enter it any more.
using System.Diagnostics;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel;

/// <summary>JIT counters of one kernel (js/core/jit.ts JitStats).</summary>
public sealed class JitStats
{
    /// <summary>The host offers the JIT (<see cref="KernelOptions.Jit"/>).</summary>
    public bool Enabled { get; internal set; }
    /// <summary>The kernel's kwemu asked for it (kw_host_jit_caps was called).</summary>
    public bool Requested { get; internal set; }
    /// <summary>
    /// kwemu's own counters (struct Stats of src/emu/kwemu.zig, word by word) as of the last
    /// compile, from a kernel built with -Dkwemu-stats (upstream's kernel/build.sh stats);
    /// null from any other kernel. See <see cref="KwemuCounters"/> for the words' meaning.
    /// </summary>
    public ulong[]? Kwemu;
    /// <summary>Blocks compiled and installed.</summary>
    public long Compiled;
    /// <summary>Compiled blocks currently installed.</summary>
    public long Live;
    /// <summary>Most blocks installed at once (kwemu's pool grows to 4096 slots with its caches).</summary>
    public long MaxLive;
    /// <summary>Slots kwemu released.</summary>
    public long Freed;
    /// <summary>Compiles that failed (kwemu interprets those blocks).</summary>
    public long Failed;
    /// <summary>Compiled modules served from the host's cache of identical modules.</summary>
    public long CacheHits;
    /// <summary>Modules a restore installed again (the snapshot's slots).</summary>
    public long Restored;
    /// <summary>Total size of the compiled modules, in bytes.</summary>
    public long Bytes;
    /// <summary>Time spent decoding, instantiating and compiling, in <see cref="Stopwatch"/> ticks.</summary>
    public long CompileTicks;
    /// <summary>Longest single compile, in <see cref="Stopwatch"/> ticks.</summary>
    public long MaxCompileTicks;

    /// <summary>Of <see cref="CompileTicks"/>: decoding and validating, instantiating, generating code.</summary>
    public long DecodeTicks, InstantiateTicks, CodegenTicks;

    /// <summary>Blocks compiled on the background thread, and the time that took there (not the kernel's).</summary>
    public long Background, BackgroundTicks;

    /// <summary>Total compile time.</summary>
    public TimeSpan CompileTime => Stopwatch.GetElapsedTime(0, CompileTicks);

    /// <summary>Every CPU's counters together (jitStatsAll); maxima are the largest of them.</summary>
    internal static JitStats Sum(IReadOnlyList<JitStats> all)
    {
        var t = new JitStats();
        foreach (JitStats s in all)
        {
            t.Enabled |= s.Enabled;
            t.Requested |= s.Requested;
            t.Compiled += s.Compiled;
            t.Live += s.Live;
            t.MaxLive = Math.Max(t.MaxLive, s.MaxLive);
            t.Freed += s.Freed;
            t.Failed += s.Failed;
            t.CacheHits += s.CacheHits;
            t.Restored += s.Restored;
            t.Bytes += s.Bytes;
            t.CompileTicks += s.CompileTicks;
            t.MaxCompileTicks = Math.Max(t.MaxCompileTicks, s.MaxCompileTicks);
            t.DecodeTicks += s.DecodeTicks;
            t.InstantiateTicks += s.InstantiateTicks;
            t.CodegenTicks += s.CodegenTicks;
            t.Background += s.Background;
            t.BackgroundTicks += s.BackgroundTicks;
        }
        return t;
    }

    /// <inheritdoc />
    public override string ToString() =>
        $"compiled {Compiled} (cache {CacheHits}, restored {Restored}), live {Live} (max {MaxLive}), freed {Freed}, failed {Failed}, " +
        $"{Bytes / 1024} KiB, {CompileTime.TotalMilliseconds:F0} ms (decode {Ms(DecodeTicks)}, instantiate {Ms(InstantiateTicks)}, " +
        $"codegen {Ms(CodegenTicks)}; max {Stopwatch.GetElapsedTime(0, MaxCompileTicks).TotalMilliseconds:F2} ms; " +
        $"background {Background}, {Ms(BackgroundTicks)} ms)";

    static string Ms(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
}

internal sealed class JitHost(Kernel kernel, bool enabled)
{
    const int CapAvailable = 1;
    const int CapMem32 = 2;
    const int CapShared = 8;
    const int CapTable = 16;
    const int CapSimd = 32;
    const int CapFma = 64;
    const int CapTail = 128;
    const int CapV2 = 256;
    const int CapChain = 512;
    /// <summary>i64.mul_wide_s/u compiled: kwemu emits them for UMULH and SMULH instead of a 32x32 decomposition.</summary>
    const int CapWideMul = 1024;
    /// <summary>
    /// Asked by kw_host_reset only (build/kernel-patches): every slot holds the module the
    /// snapshot's host held there, so kwemu keeps its compiled and decoded code.
    /// </summary>
    const int CapRestored = 2048;
    /// <summary>kwemu's emit buffer is 32 KiB; anything much larger is not from kwemu.</summary>
    const int MaxModule = 1 << 20;
    const int MaxLogged = 5;
    /// <summary>Compiles before the cost is judged (the first ones carry the engine's warm-up).</summary>
    const int CostMinCompiles = 64;
    /// <summary>
    /// Compile cost (µs per KiB of module) from which kwemu is told compiles
    /// are slow (it doubles its compile threshold), and below which it is told
    /// they are not, once they were (js/core/jit.ts COST_*_US_PER_KIB).
    /// </summary>
    const double CostSlowUsPerKiB = 68, CostNormalUsPerKiB = 54;

    public JitStats Stats { get; } = new() { Enabled = enabled };

    /// <summary>
    /// kw_host_jit_compile flags bit 0: compile f now, not at its first call. The JS host does it with
    /// a call, f(x, 0, irqp, jl), which kwemu's blocks return from at once; here it is never called to be
    /// compiled, because the bytes are guest-writable and nothing makes another f return.
    /// </summary>
    const int CompileWarm = 1;

    /// <summary>
    /// COMPUTERWELT_KWEMU_JIT=0: offer kwemu no JIT on any CPU, as KernelOptions.Jit = false does, for
    /// measuring a workload without it (a dotnet build ran 12-18 % faster so, todo.md fourteenth round).
    /// </summary>
    internal static readonly bool OffByEnvironment = Environment.GetEnvironmentVariable("COMPUTERWELT_KWEMU_JIT") == "0";

    /// <summary>COMPUTERWELT_JIT_BACKGROUND=0: compile every block inside the import.</summary>
    static readonly bool s_background = Environment.GetEnvironmentVariable("COMPUTERWELT_JIT_BACKGROUND") != "0";

    /// <summary>What a slot runs while its block compiles: kwemu's stub's result, handed back at op 0 with jl untouched.</summary>
    static long Pending(long x, long cpu, long irqp, long jl) => jl << 8;

    static readonly Func<long, long, long, long, long> s_pending = Pending;

    WasmRuntime? _runtime;
    /// <summary>kw_debug_stats and kw_debug_cpu_of_jit_buf, exported by a -Dkwemu-stats kernel only.</summary>
    FuncAddr? _debugStats, _cpuOfBuf;
    TableInstance? _table;
    TableAddr _tableAddr;
    MemAddr _memory;
    /// <summary>slot -> the function it held before its first compile (kwemu's stub), and the module installed there, and its bytes.</summary>
    readonly Dictionary<int, (Value Original, ModuleInstance Module, byte[] Bytes)> _saved = [];
    /// <summary>A restore's slots, installed when the restored kwemu asks the offer (kw_host_reset).</summary>
    IReadOnlyList<KeyValuePair<int, byte[]>>? _restore;
    int _logged;
    JitCodeCache? _cache;
    bool _slow;

    public void Register(HostImports imports)
    {
        imports.Add("unkernel", "kw_host_jit_caps", (a, r) => r[0] = new Value(Caps()));
        imports.Add("unkernel", "kw_host_jit_compile", (a, r) =>
            r[0] = new Value(Compile(Ptr(a[0]), Ptr(a[1]), a[2].Data.Int32, a.Length > 3 ? a[3].Data.Int32 : 0)));
        imports.Add("unkernel", "kw_host_jit_free", (a, r) => Free(a[0].Data.Int32));
    }

    static long Ptr(in Value v) => v.Type == ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    /// <summary>Binds to the kernel instance's function table; after instantiation, before _start.</summary>
    public void Attach(WasmRuntime runtime, ModuleInstance instance, MemAddr memory, JitCodeCache? cache)
    {
        _cache = cache;
        _runtime = runtime;
        _memory = memory;
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Name == "__indirect_function_table" && e.Value is ExternalValue.Table t)
            {
                // A block is installed as a function reference: in a table of anything else it
                // would be a value of the wrong type to all that reads it.
                TableInstance table = runtime.RuntimeStore[t.Address];
                if (table.Type.ElementType != ValType.FuncRef)
                {
                    Warn($"the kernel's function table holds {table.Type.ElementType}, not funcref");
                    continue;
                }
                _tableAddr = t.Address;
                _table = table;
            }
            else if (e.Name == "kw_debug_stats" && e.Value is ExternalValue.Function ds) _debugStats = ds.Address;
            else if (e.Name == "kw_debug_cpu_of_jit_buf" && e.Value is ExternalValue.Function cb) _cpuOfBuf = cb.Address;
        }
    }

    int Caps()
    {
        Stats.Requested = true;
        // Offered only with the IL tier: in the interpreter a compiled block
        // runs no faster than kwemu's own interpreter does.
        if (!Stats.Enabled || !kernel.Compiling) return 0;
        if (_table is null)
        {
            Warn("the kernel exports no __indirect_function_table; JIT off");
            return 0;
        }
        // jit.ts: a 32-bit memory (not the wasm64 kernel's), and whether it is shared (an
        // SMP kernel's, which kwemu's modules then import as shared, even on one CPU).
        MemoryInstance mem = _runtime!.RuntimeStore[_memory];
        int caps = CapAvailable | CapTable
            | (mem.Type.Limits.AddressType == AddrType.I64 ? 0 : CapMem32)
            | (mem.Type.Limits.Shared ? CapShared : 0);
        // The IL compiler takes fixed-width SIMD (jit.ts offers it wherever
        // the engine validates its probe). Without it kwemu emits a call to
        // its interpreter for every NEON instruction: gzip -1 of 4 MB ran
        // 2.6x as long. KW_JIT_SIMD=0 turns it off.
        if (Environment.GetEnvironmentVariable("KW_JIT_SIMD") != "0")
        {
            caps |= CapSimd;
            // kwemu's fused multiply-adds (FMADD and friends, FMLA) as relaxed_madd lanes,
            // where the engine's are fused, as jit.ts offers them: without, kwemu hands every
            // one to its interpreter (a double-precision matrix multiply ran 3x as long as on
            // V8). KW_JIT_FMA=0 turns it off.
            if (Environment.GetEnvironmentVariable("KW_JIT_FMA") != "0" && FmaProbe.Fused) caps |= CapFma;
        }
        // Wide multiply (jit.ts offers it where the engine validates its probe; the IL compiler
        // lowers it to one 64x64->128 multiply). Without it UMULH and SMULH are four 32-bit
        // multiplies and their carries. KW_JIT_WIDE_MUL=0 turns it off.
        if (Environment.GetEnvironmentVariable("KW_JIT_WIDE_MUL") != "0") caps |= CapWideMul;
        if (Environment.GetEnvironmentVariable("KW_JIT_V2") == "1") caps |= CapV2;
        // Tail calls, and chaining between compiled blocks (a block enters the
        // next one itself instead of returning to kw_run), as jit.ts offers
        // them where the engine validates tail calls: shell loop 2.2 to 2.0 s,
        // seq | sort | md5sum 4.7 to 3.5 s. KW_JIT_TAIL=0 or KW_JIT_CHAIN=0 turns them off.
        if (Environment.GetEnvironmentVariable("KW_JIT_TAIL") != "0")
        {
            caps |= CapTail;
            if (Environment.GetEnvironmentVariable("KW_JIT_CHAIN") != "0") caps |= CapChain;
        }
        if (_restore is { } restore)
        {
            // The snapshot's slots, put back before kwemu decides to keep them: a
            // slot that could not be is left with the stub, which kwemu answers by
            // interpreting its block (and frees, and compiles again, as usual).
            _restore = null;
            foreach ((int slot, byte[] bytes) in restore) Install(bytes, slot, CompileWarm, restoring: true);
            Stats.Restored += restore.Count;
            caps |= CapRestored;
        }
        return caps;
    }

    /// <summary>The module in each slot, for a snapshot: what <see cref="Restore"/> installs again.</summary>
    public KeyValuePair<int, byte[]>[] Slots() =>
        [.. _saved.OrderBy(e => e.Key).Select(e => KeyValuePair.Create(e.Key, e.Value.Bytes))];

    /// <summary>
    /// A restored kernel's slots (<see cref="Slots"/> of the snapshot's host), installed at
    /// the restored kwemu's first question (kw_host_reset). Before the kernel starts.
    /// </summary>
    public void Restore(IReadOnlyList<KeyValuePair<int, byte[]>> slots) => _restore = slots;

    int Compile(long ptr, long len, int slot, int flags)
    {
        GuestMemory mem = kernel.Memory;
        if (!(len > 0 && len <= MaxModule && ptr >= 0 && ptr + len <= mem.Length))
        {
            Interlocked.Increment(ref Stats.Failed);
            Warn($"compile into slot {slot} failed: bad module range {ptr}+{len}");
            return -1;
        }
        // The guest's bytes are copied before they are decoded: kwemu
        // reuses its emit buffer for the next block.
        byte[] bytes = mem.Span(ptr, (int)len).ToArray();
        ReadKwemuStats(ptr);
        return Install(bytes, slot, flags);
    }

    /// <summary>
    /// A -Dkwemu-stats kernel's counters, copied into the emit buffer at <paramref name="buf"/>
    /// (free once the module is copied out of it) and read from there: what upstream's
    /// js/core/jit.ts kwemuStats does. On the kernel's thread, inside the compile import.
    /// </summary>
    void ReadKwemuStats(long buf)
    {
        if (_debugStats is not { } ds || _cpuOfBuf is not { } cb || _runtime is null) return;
        const int Words = KwemuCounters.Words;
        GuestMemory mem = kernel.Memory;
        if (buf < 0 || buf + Words * 8 > mem.Length) return;
        try
        {
            Value[] cpu = _runtime.Invoke(cb, [new Value(buf)]);
            _runtime.Invoke(ds, [cpu[0], new Value(buf)]);
            var words = new ulong[Words];
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(mem.Span(buf, Words * 8)).CopyTo(words);
            Stats.Kwemu = words;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _debugStats = null;
            Warn("kw_debug_stats failed: " + e.Message);
        }
    }

    int Install(byte[] bytes, int slot, int flags, bool restoring = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        long len = bytes.Length;
        try
        {
            if (!Stats.Enabled || _table is null || _runtime is null) throw new InvalidOperationException("JIT not enabled");
            if (!ValidSlot(slot)) throw new InvalidOperationException($"bad slot {slot}");
            if (len <= 0 || len > MaxModule) throw new InvalidOperationException($"bad module size {len}");
            bool seen = false;
            // Lazy bodies: the IL compiler reads the wire bytes, so the
            // interpreter's form of the function is never built unless a
            // validation or a fallback needs it.
            WasmModule module = BinaryModuleParser.ParseWasm(bytes, lazyFunctionBodies: true);
            // kwemu's blocks import the kernel's memory and table and define functions: anything a
            // block's module would make the host hold or run on its own (a memory or table of its
            // own, segments copied in, a start function, tags) is refused before it is instantiated.
            if (module.Memories.Count > 0 || module.Tables.Count > 0 || module.Datas.Length > 0 || module.Elements.Length > 0
                || module.Tags.Count > 0 || module.StartIndex != FuncIdx.Default)
                throw new InvalidOperationException("the module defines a memory, a table, segments, tags or a start function");
            WasmSharedCode? shared = _cache?.Get(bytes, out seen);
            long t1 = Stopwatch.GetTimestamp();
            Stats.DecodeTicks += t1 - t0;
            var imports = new IAddress?[module.Imports.Length];
            for (int i = 0; i < imports.Length; i++)
            {
                WasmModule.Import import = module.Imports[i];
                imports[i] = (import.ModuleName, import.Name, import.Desc) switch
                {
                    ("env", "memory", WasmModule.ImportDesc.MemDesc) => _memory,
                    ("env", "table", WasmModule.ImportDesc.TableDesc) => _tableAddr,
                    _ => throw new InvalidOperationException($"the module imports {import.ModuleName}.{import.Name}"),
                };
            }
            // Validated: the bytes come from guest-writable memory, and an
            // invalid module must be a refused compile, not a fault in the IL
            // the compiler would emit for it.
            // A module equal to one that was validated already need not be again.
            ModuleInstance instance = _runtime.InstantiateModule(module, imports, new RuntimeOptions { SkipModuleValidation = seen });
            // Validated (or equal to one that was): equal bytes may skip it from now on.
            if (!seen) _cache?.MarkValidated(bytes);
            FuncAddr f = default;
            bool found = false;
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Name == "f" && e.Value is ExternalValue.Function fn) { f = fn.Address; found = true; }
            }
            if (!found) throw new InvalidOperationException("the module exports no function f");
            long t2 = Stopwatch.GetTimestamp();
            Stats.InstantiateTicks += t2 - t1;
            WasmEngine engine = WasmEngine.Get(_runtime);
            engine.Attach(instance, bytes, shared);
            if (seen) Stats.CacheHits++;
            // V8 compiles a block with Liftoff inside the import (the JS host's
            // warm call, flags bit 0), in about a millisecond; RyuJIT takes
            // 10-20 ms over the IL of one, which on the kernel's thread cost
            // more than the compiled blocks saved. So a block not compiled
            // before is compiled on a background thread, and until it is
            // installed the slot runs a stand-in for kwemu's stub ("handed back
            // at op 0", which kwemu answers by interpreting the block): the
            // slot already names f, so installing the code is the engine's
            // atomic entry swap, not a table write from another thread.
            // A block the compiler cannot take is better left to kwemu's own
            // interpreter than run in this engine's: a synchronous compile
            // that bails out is refused, a background one keeps the stand-in.
            bool queued = !seen && (flags & CompileWarm) != 0 && s_background &&
                engine.CompileInBackground(f, s_pending, bulk: restoring, completed: ok =>
                {
                    long ticks = Stopwatch.GetTimestamp() - t2;
                    Interlocked.Add(ref Stats.BackgroundTicks, ticks);
                    Interlocked.Increment(ref Stats.Background);
                    if (!ok)
                    {
                        Interlocked.Increment(ref Stats.Failed);
                        Warn($"background compile of slot {slot} bailed out; kwemu interprets the block");
                    }
                });
            if (!queued && !engine.CompileNow(f))
            {
                engine.Release(instance);
                throw new InvalidOperationException("the IL compiler bailed out");
            }
            Stats.CodegenTicks += Stopwatch.GetTimestamp() - t2;
            List<Value> elements = _table.Elements;
            Value prev = elements[slot];
            elements[slot] = new Value(ValType.FuncRef, f.Value);
            if (_saved.TryGetValue(slot, out var installed))
            {
                // A compile into an installed slot (after a second kw_cpu_init,
                // which forgets slots) replaces it and keeps the original stub.
                Release(installed.Module);
                Stats.Freed++;
                _saved[slot] = (installed.Original, instance, bytes);
            }
            else
            {
                _saved[slot] = (prev, instance, bytes);
            }
            Stats.Compiled++;
            Stats.Bytes += len;
            return Cost();
        }
        catch (Exception e)
        {
            // OutOfMemoryException too: what the module asks for is the guest's choice, and a compile
            // refused leaves kwemu its interpreter, where one thrown on would end the kernel.
            Interlocked.Increment(ref Stats.Failed);
            Warn($"compile into slot {slot} failed: {e.Message}");
            return -1;
        }
        finally
        {
            long ticks = Stopwatch.GetTimestamp() - t0;
            Stats.CompileTicks += ticks;
            if (ticks > Stats.MaxCompileTicks) Stats.MaxCompileTicks = ticks;
            Stats.Live = _saved.Count;
            if (Stats.Live > Stats.MaxLive) Stats.MaxLive = Stats.Live;
        }
    }

    /// <summary>
    /// kw_host_jit_compile's result for a compile that worked: 0 (no opinion)
    /// for the first compiles, then <see cref="SlowCost"/> while compiles are slow,
    /// else 1, with hysteresis (js/core/jit.ts #cost answers 2). kwemu raises its
    /// threshold (2^17) by 2^(result - 1), at most 2^max_cost_shift (4 in the
    /// bundled kernel, build/kernel-patches/kwemu-host-cost-shift.patch).
    /// KW_JIT_COST=1..5 pins it.
    /// </summary>
    int Cost()
    {
        string? pin = Environment.GetEnvironmentVariable("KW_JIT_COST");
        if (pin is { Length: 1 } && pin[0] is >= '1' and <= '5') return pin[0] - '0';
        if (Stats.Compiled < CostMinCompiles || Stats.Bytes <= 0) return 0;
        double us = Stopwatch.GetElapsedTime(0, Stats.CompileTicks).TotalMicroseconds / (Stats.Bytes / 1024.0);
        _slow = us >= (_slow ? CostNormalUsPerKiB : CostSlowUsPerKiB);
        return _slow ? SlowCost : 1;
    }

    /// <summary>
    /// The answer while compiles are slow: 4, a threshold of 2^20. RyuJIT takes
    /// ~20 ms a block where V8 takes ~1, and on a dotnet build in the guest (two
    /// CPUs) 2^20 beat upstream's 2^18 by 15% (no-op build 26.2 -> 22.3 s, cold
    /// csc 41.0 -> 37.3 s); 2^21 gained a little more there but cost hot shell
    /// loops 10-25% (todo.md, the fourteenth round).
    /// </summary>
    internal const int SlowCost = 4;

    void Free(int slot)
    {
        try
        {
            if (_table is null || !_saved.Remove(slot, out var installed))
                throw new InvalidOperationException($"free of slot {slot}, which holds no compiled block");
            _table.Elements[slot] = installed.Original;
            Release(installed.Module);
            Stats.Freed++;
        }
        catch (InvalidOperationException e)
        {
            Interlocked.Increment(ref Stats.Failed);
            Warn(e.Message);
        }
        finally
        {
            Stats.Live = _saved.Count;
        }
    }

    /// <summary>Drops a freed module's functions from the engine, so its code can be collected.</summary>
    void Release(ModuleInstance module)
    {
        if (_runtime is null) return;
        WasmEngine.Get(_runtime).Release(module);
    }

    /// <summary>An existing, non-null table entry that is not slot 0 (the null function).</summary>
    bool ValidSlot(int slot)
    {
        List<Value> elements = _table!.Elements;
        if (slot <= 0 || slot >= elements.Count) return false;
        return _saved.ContainsKey(slot) || !elements[slot].IsNullRef;
    }

    void Warn(string msg)
    {
        int logged = Interlocked.Increment(ref _logged);
        if (logged > MaxLogged) return;
        kernel.Log($"[jit] {msg}{(logged == MaxLogged ? " (further JIT messages suppressed)" : "")}");
    }
}
