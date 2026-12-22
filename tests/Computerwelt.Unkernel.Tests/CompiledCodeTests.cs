using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// The IL compiler elides bounds checks an earlier check implies, and checks a run of
/// accesses from one base at its first: out-of-bounds accesses still trap, and effects
/// before them still happen.
/// </summary>
public class BoundsCheckTests
{
    // (memory 1 page)
    // sum(p: i32): load p+0 + load p+8 + load p+16
    // wide(p: i64): load (i32)p+0 + load (i32)p+24
    // storeThenLoad(p): store 7 at p+0; load p+4096
    // arms(p, c): if c: load p+100 else load p+50
    // dominated(p): load p+64; store 3 at p+0; + load p+56
    // read(p): load p+0
    static readonly byte[] Wasm =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x11, 0x03, 0x60, 0x01, 0x7f, 0x01, 0x7e, 0x60, 0x01, 0x7e, 0x01, 0x7e, 0x60, 0x02,
        0x7f, 0x7f, 0x01, 0x7e, 0x03, 0x07, 0x06, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x05, 0x03, 0x01, 0x00, 0x01, 0x07, 0x3e, 0x07, 0x03, 0x6d,
        0x65, 0x6d, 0x02, 0x00, 0x03, 0x73, 0x75, 0x6d, 0x00, 0x00, 0x04, 0x77, 0x69, 0x64, 0x65, 0x00, 0x01, 0x0d, 0x73, 0x74, 0x6f, 0x72, 0x65,
        0x54, 0x68, 0x65, 0x6e, 0x4c, 0x6f, 0x61, 0x64, 0x00, 0x02, 0x04, 0x61, 0x72, 0x6d, 0x73, 0x00, 0x03, 0x09, 0x64, 0x6f, 0x6d, 0x69, 0x6e,
        0x61, 0x74, 0x65, 0x64, 0x00, 0x04, 0x04, 0x72, 0x65, 0x61, 0x64, 0x00, 0x05, 0x0a, 0x65, 0x06, 0x13, 0x00, 0x20, 0x00, 0x29, 0x03, 0x00,
        0x20, 0x00, 0x29, 0x03, 0x08, 0x7c, 0x20, 0x00, 0x29, 0x03, 0x10, 0x7c, 0x0b, 0x0f, 0x00, 0x20, 0x00, 0xa7, 0x29, 0x03, 0x00, 0x20, 0x00,
        0xa7, 0x29, 0x03, 0x18, 0x7c, 0x0b, 0x0f, 0x00, 0x20, 0x00, 0x42, 0x07, 0x37, 0x03, 0x00, 0x20, 0x00, 0x29, 0x03, 0x80, 0x20, 0x0b, 0x12,
        0x00, 0x20, 0x01, 0x04, 0x7e, 0x20, 0x00, 0x29, 0x03, 0x64, 0x05, 0x20, 0x00, 0x29, 0x03, 0x32, 0x0b, 0x0b, 0x14, 0x00, 0x20, 0x00, 0x29,
        0x03, 0x40, 0x20, 0x00, 0x42, 0x03, 0x37, 0x03, 0x00, 0x20, 0x00, 0x29, 0x03, 0x38, 0x7c, 0x0b, 0x07, 0x00, 0x20, 0x00, 0x29, 0x03, 0x00,
        0x0b,
    ];

    const int Size = 65536;

    [Fact]
    public void ARunOfLoads_TrapsWhereItsLastLoadWould()
    {
        var m = new CompiledModule(Wasm);
        Assert.Equal(0, m.Call("sum", new Value(Size - 24)));
        m.Traps("sum", new Value(Size - 23));
        Assert.Equal(0, m.Call("wide", new Value((long)Size - 32)));
        m.Traps("wide", new Value((long)Size - 31));
        m.Traps("wide", new Value(unchecked((long)0xFFFF_FFFF_0000_FFF0)));
        Assert.Equal(0, m.Call("wide", new Value(unchecked((long)0xFFFF_FFFF_0000_0000))));
    }

    [Fact]
    public void AStoreBeforeAnOutOfBoundsLoad_HappensFirst()
    {
        var m = new CompiledModule(Wasm);
        m.Traps("storeThenLoad", new Value(Size - 8));
        Assert.Equal(7, m.Call("read", new Value(Size - 8)));
    }

    [Fact]
    public void ACheckInOneArm_DoesNotCoverTheOther()
    {
        var m = new CompiledModule(Wasm);
        m.Traps("arms", new Value(Size - 100), new Value(1));
        m.Traps("arms", new Value(Size - 55), new Value(0));
        Assert.Equal(0, m.Call("arms", new Value(Size - 58), new Value(0)));
    }

    [Fact]
    public void AnAccessWithinACheckedExtent_IsInBounds()
    {
        var m = new CompiledModule(Wasm);
        Assert.Equal(0, m.Call("dominated", new Value(Size - 72)));
        Assert.Equal(3, m.Call("read", new Value(Size - 72)));
        m.Traps("dominated", new Value(Size - 71));
    }
}

/// <summary>
/// A memory64's bounds check where the module's declared minimum covers offset + size (one
/// compare), and where it does not (the clamped check): both trap exactly past the end.
/// </summary>
public class Memory64BoundsCheckTests
{
    // (memory i64 1 2): two pages after the grow; load(p) = i64.load offset=8 (p),
    // far(p) = i64.load offset=70000 (p), grow() = memory.grow 1.
    static byte[] Module()
    {
        var b = new WasmBuilder().Memory(0x05, 1, 2);
        byte[] i64 = [WasmBuilder.I64];
        b.Func("load", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(8)]);
        b.Func("far", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(70000)]);
        b.Func("grow", [], i64, [0x42, 0x01, 0x40, 0x00]);
        return b.Build();
    }

    [Fact]
    public void AnAccessWithinTheDeclaredMinimum_TrapsExactlyPastTheEnd()
    {
        var m = new CompiledModule(Module());
        const long Size = 65536;
        Assert.Equal(0, m.Call("load", new Value(Size - 16)));
        m.Traps("load", new Value(Size - 15));
        m.Traps("load", new Value(-8L));
        m.Traps("load", new Value(long.MaxValue));
        // After a grow the same code takes the larger size.
        Assert.Equal(1, m.Call("grow"));
        Assert.Equal(0, m.Call("load", new Value(2 * Size - 16)));
        m.Traps("load", new Value(2 * Size - 15));
    }

    [Fact]
    public void AroundTheCachedLimit_AccessesAreDecidedExactly()
    {
        // Four pages, then five: the compiled check compares the index with the size less
        // 64 KiB, and the runtime decides the last 64 KiB exactly.
        var b = new WasmBuilder().Memory(0x05, 4, 5);
        byte[] i64 = [WasmBuilder.I64];
        b.Func("load", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(8)]);
        b.Func("grow", [], i64, [0x42, 0x01, 0x40, 0x00]);
        var m = new CompiledModule(b.Build());
        const long Size = 4 * 65536, Slack = 65536;
        foreach (long p in new[] { 0L, Size - Slack - 16, Size - Slack - 15, Size - Slack, Size - 16 })
            Assert.Equal(0, m.Call("load", new Value(p)));
        m.Traps("load", new Value(Size - 15));
        m.Traps("load", new Value(Size));
        m.Traps("load", new Value(-16L));
        Assert.Equal(4, m.Call("grow"));
        Assert.Equal(0, m.Call("load", new Value(Size + 65536 - 16)));
        m.Traps("load", new Value(Size + 65536 - 15));
    }

    [Fact]
    public void AnOffsetPastTheDeclaredMinimum_IsCheckedAgainstTheSize()
    {
        var m = new CompiledModule(Module());
        m.Traps("far", new Value(0L));
        Assert.Equal(1, m.Call("grow"));
        Assert.Equal(0, m.Call("far", new Value(2 * 65536 - 70008)));
        m.Traps("far", new Value(2 * 65536 - 70007));
    }
}

/// <summary>
/// WasmSharedCode.MinimumMemoryBytes: the sharer vouches for a memory size, the compiler shortens
/// bounds checks that fit in it, accesses past the memory's real end still trap, and an instance
/// whose memory is smaller is refused.
/// </summary>
public class MemoryFloorTests
{
    // Imports a memory64 of one page at least; load(p) = i64.load offset=8 (p).
    static byte[] Module()
    {
        var b = new WasmBuilder().ImportMemory(0x05, 1, 64);
        byte[] i64 = [WasmBuilder.I64];
        b.Func("load", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(8)]);
        return b.Build();
    }

    static (WasmRuntime, FuncAddr) Instantiate(int pages, long floor)
    {
        byte[] wasm = Module();
        var runtime = new WasmRuntime();
        var mem = new MemoryInstance(new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I64, pages, 64)));
        MemAddr memAddr = runtime.AddMemory(mem);
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
        ModuleInstance instance = runtime.InstantiateModule(module, [memAddr], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm, new WasmSharedCode { MinimumMemoryBytes = floor });
        FuncAddr f = instance.Exports.First(e => e.Name == "load").Value is ExternalValue.Function fn ? fn.Address : default;
        Assert.True(engine.CompileNow(f));
        return (runtime, f);
    }

    [Fact]
    public void Accesses_trap_at_the_real_end_of_a_memory_larger_than_the_floor()
    {
        const long Size = 4 * 65536;
        (WasmRuntime runtime, FuncAddr load) = Instantiate(4, 2 * 65536);
        Assert.Equal(0, runtime.Invoke(load, [new Value(Size - 16)])[0].Data.Int64);
        Assert.ThrowsAny<TrapException>(() => runtime.Invoke(load, [new Value(Size - 15)]));
        Assert.ThrowsAny<TrapException>(() => runtime.Invoke(load, [new Value(-8L)]));
    }

    [Fact]
    public void A_memory_smaller_than_the_floor_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Instantiate(1, 2 * 65536));
    }
}

/// <summary>A module compiled by the IL compiler, every export compiled before it runs.</summary>
internal sealed class CompiledModule
{
    readonly WasmRuntime _runtime = new();
    readonly Dictionary<string, FuncAddr> _exports = [];

    public CompiledModule(byte[] wasm)
    {
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
        ModuleInstance instance = _runtime.InstantiateModule(module, [], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(_runtime);
        engine.Attach(instance, wasm);
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is not ExternalValue.Function f) continue;
            _exports[e.Name] = f.Address;
            Assert.True(engine.CompileNow(f.Address), e.Name);
        }
    }

    public long Call(string name, params Value[] args) => _runtime.Invoke(_exports[name], args)[0].Data.Int64;

    public void Traps(string name, params Value[] args) => Assert.ThrowsAny<TrapException>(() => _runtime.Invoke(_exports[name], args));
}

/// <summary>The prologue's stack check: deep recursion is an error, not a native stack overflow.</summary>
public class StackCheckTests
{
    // r(n) = n == 0 ? 0 : r(n - 1) + 1
    static readonly byte[] Wasm =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f, 0x03, 0x02, 0x01, 0x00, 0x07, 0x05, 0x01,
        0x01, 0x72, 0x00, 0x00, 0x0a, 0x17, 0x01, 0x15, 0x00, 0x20, 0x00, 0x45, 0x04, 0x7f, 0x41, 0x00, 0x05, 0x20, 0x00, 0x41, 0x01, 0x6b, 0x10,
        0x00, 0x41, 0x01, 0x6a, 0x0b, 0x0b,
    ];

    [Fact]
    public void RecursionOnASmallThreadStack_IsReportedAsExhausted()
    {
        Exception? error = null;
        long shallow = -1;
        // 256 KiB of native stack runs out long before the frame limit (32768 frames).
        var thread = new Thread(() =>
        {
            var m = new CompiledModule(Wasm);
            shallow = m.Call("r", new Value(100));
            try
            {
                m.Call("r", new Value(1_000_000));
            }
            catch (Exception e)
            {
                error = e;
            }
        }, 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Equal(100, shallow);
        Assert.NotNull(error);
        Assert.Contains("stack", error!.Message, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// A function over the outlining budget is split into region methods; compiled in the
/// background, its regions are compiled there too (none of them is called for it), and the
/// code computes what it would otherwise.
/// </summary>
public class RegionCompileTests
{
    const int Blocks = 300, Steps = 8;

    // f(x: i64) -> i64: Blocks blocks of Steps steps, step k: x = (x + k) * 3 ^ k.
    static byte[] Wasm()
    {
        var body = new List<byte> { 0x00 };
        for (int b = 0; b < Blocks; b++)
        {
            body.AddRange([0x02, 0x40]);
            for (int j = 0; j < Steps; j++)
            {
                int k = b * Steps + j;
                body.AddRange([0x20, 0x00]);
                body.Add(0x42); body.AddRange(Sleb(k));
                body.Add(0x7c);
                body.AddRange([0x42, 0x03, 0x7e]);
                body.Add(0x42); body.AddRange(Sleb(k));
                body.AddRange([0x85, 0x21, 0x00]);
            }
            body.Add(0x0b);
        }
        body.AddRange([0x20, 0x00, 0x0b]);
        var code = new List<byte>();
        code.AddRange(Uleb(1));
        code.AddRange(Uleb(body.Count));
        code.AddRange(body);
        var wasm = new List<byte> { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 };
        wasm.AddRange([0x01, 0x06, 0x01, 0x60, 0x01, 0x7e, 0x01, 0x7e]);
        wasm.AddRange([0x03, 0x02, 0x01, 0x00]);
        wasm.AddRange([0x07, 0x05, 0x01, 0x01, 0x66, 0x00, 0x00]);
        wasm.Add(0x0a); wasm.AddRange(Uleb(code.Count)); wasm.AddRange(code);
        return [.. wasm];
    }

    static long Expected(long x)
    {
        for (int k = 0; k < Blocks * Steps; k++) x = ((x + k) * 3) ^ k;
        return x;
    }

    static IEnumerable<byte> Uleb(int v)
    {
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            yield return v != 0 ? (byte)(b | 0x80) : b;
        } while (v != 0);
    }

    static IEnumerable<byte> Sleb(long v)
    {
        while (true)
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            bool done = (v == 0 && (b & 0x40) == 0) || (v == -1 && (b & 0x40) != 0);
            yield return done ? b : (byte)(b | 0x80);
            if (done) yield break;
        }
    }

    static (WasmRuntime Runtime, WasmEngine Engine, FuncAddr F) Instantiate()
    {
        byte[] wasm = Wasm();
        var runtime = new WasmRuntime();
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
        ModuleInstance instance = runtime.InstantiateModule(module, [], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm);
        FuncAddr f = default;
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is ExternalValue.Function fn) f = fn.Address;
        }
        return (runtime, engine, f);
    }

    static long Placeholder(long x) => -1;

    [Fact]
    public async Task ABackgroundCompile_CompilesTheRegionsAndComputesTheSame()
    {
        var (runtime, engine, f) = Instantiate();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<long, long> placeholder = Placeholder;
        Assert.True(engine.CompileInBackground(f, placeholder, ok => done.SetResult(ok)));
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromMinutes(2)));
        WasmCode code = engine.FindCode(f)!;
        Assert.Null(code.DynamicMethods);
        Assert.Equal(Expected(7), runtime.Invoke(f, [new Value(7L)])[0].Data.Int64);

        // Compiled again, on this thread: the function and its regions are the methods it lists.
        var (_, other, g) = Instantiate();
        WasmCode again = other.FindCode(g)!;
        Assert.NotNull(again.Instance!.Compiler.CompileFunction(again, out _));
        Assert.True(again.DynamicMethods!.Length > 1, "the function was not split into regions");
    }

    [Fact]
    public async Task AFunctionCompiledInTheBackground_HasNothingLeftToCompileAtItsFirstCall()
    {
        var (runtime, engine, f) = Instantiate();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(engine.CompileInBackground(f, (Func<long, long>)Placeholder, ok => done.SetResult(ok)));
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromMinutes(2)));
        // What the first call of any function compiles of the engine's own is compiled by another's.
        // It has all of its own methods left to compile (the function's and its regions').
        var (first, firstEngine, g) = Instantiate();
        first.GetExecContext();
        Assert.True(firstEngine.CompileNow(g));
        long before = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        first.Invoke(g, [new Value(7L)]);
        Assert.True(System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - before > 1);
        // As is this thread's execution context.
        engine.FindCode(f)!.Instance!.EnterThread();
        _ = runtime.GetExecContext();
        var entry = (Func<long, long>)engine.FindCode(f)!.Entry;
        before = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        long result = entry(7);
        long compiled = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - before;
        Assert.Equal(Expected(7), result);
        Assert.Equal(0, compiled);
    }
}

/// <summary>
/// call_indirect into functions of other instances (kwemu's compiled blocks are each a
/// module of their own): the signature check compares types structurally across
/// modules, and still traps on a mismatch after other targets were cached.
/// </summary>
public class CrossInstanceCallTests
{
    // (type (func (param i64) (result i64)))
    // (table (export "t") 8 funcref) (func (export "run") (param i32) (result i64)
    //   i64.const 5  local.get 0  call_indirect (type 0))
    static readonly byte[] Caller = WasmBytes.Module(
        types: [[0x60, 0x01, 0x7e, 0x01, 0x7e], [0x60, 0x01, 0x7f, 0x01, 0x7e]],
        imports: [],
        functions: [1],
        tables: [[0x70, 0x00, 0x08]],
        exports: [WasmBytes.Export("run", 0, 0), WasmBytes.Export("t", 1, 0)],
        bodies: [[0x00, 0x42, 0x05, 0x20, 0x00, 0x11, 0x00, 0x00, 0x0b]]);

    // (import "env" "table" (table 8 funcref)) (func (export "f") (param i64) (result i64) local.get 0 i64.const k i64.add)
    static byte[] Callee(int k) => WasmBytes.Module(
        types: [[0x60, 0x01, 0x7e, 0x01, 0x7e]],
        imports: [WasmBytes.Import("env", "table", [0x01, 0x70, 0x00, 0x08])],
        functions: [0],
        tables: [],
        exports: [WasmBytes.Export("f", 0, 0)],
        bodies: [[0x00, 0x20, 0x00, 0x42, (byte)k, 0x7c, 0x0b]]);

    // (func (export "f") (param i32) (result i32) local.get 0): another signature.
    static readonly byte[] Mismatched = WasmBytes.Module(
        types: [[0x60, 0x01, 0x7f, 0x01, 0x7f]],
        imports: [WasmBytes.Import("env", "table", [0x01, 0x70, 0x00, 0x08])],
        functions: [0],
        tables: [],
        exports: [WasmBytes.Export("f", 0, 0)],
        bodies: [[0x00, 0x20, 0x00, 0x0b]]);

    [Fact]
    public void TargetsInOtherInstances_AreCheckedByTheirTypesStructure()
    {
        var runtime = new WasmRuntime();
        WasmEngine engine = WasmEngine.Get(runtime);
        ModuleInstance caller = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(Caller, lazyFunctionBodies: true), [], new RuntimeOptions());
        engine.Attach(caller, Caller);
        FuncAddr run = default;
        TableAddr table = default;
        foreach (ExportInstance e in caller.Exports)
        {
            if (e.Value is ExternalValue.Function f) run = f.Address;
            if (e.Value is ExternalValue.Table t) table = t.Address;
        }
        Assert.True(engine.CompileNow(run));
        var callees = new List<FuncAddr>();
        var instances = new List<ModuleInstance>();
        foreach (byte[] wasm in new[] { Callee(1), Callee(2), Mismatched })
        {
            ModuleInstance m = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [table], new RuntimeOptions());
            instances.Add(m);
            engine.Attach(m, wasm);
            foreach (ExportInstance e in m.Exports)
            {
                if (e.Value is ExternalValue.Function f)
                {
                    Assert.True(engine.CompileNow(f.Address));
                    callees.Add(f.Address);
                }
            }
        }
        // A function of a single-function module collects no feedback: no target can be inlined into it.
        Assert.Null(engine.FindCode(callees[0])!.Feedback);
        List<Value> elements = runtime.RuntimeStore[table].Elements;
        for (int i = 0; i < 3; i++) elements[i + 1] = new Value(Wacs.Core.Types.Defs.ValType.FuncRef, callees[i].Value);
        for (int round = 0; round < 3; round++)
        {
            Assert.Equal(6, runtime.Invoke(run, [new Value(1)])[0].Data.Int64);
            Assert.Equal(7, runtime.Invoke(run, [new Value(2)])[0].Data.Int64);
            Assert.ThrowsAny<TrapException>(() => runtime.Invoke(run, [new Value(3)]));
            Assert.Equal(7, runtime.Invoke(run, [new Value(2)])[0].Data.Int64);
        }

        // The misses into other instances are served by the table's side array, whose entries
        // hold only while their slot holds their function.
        CallTarget?[] targets = runtime.RuntimeStore[table].CallTargets;
        Assert.Equal(callees[0].Value, targets[1]!.Ptr);
        Assert.Equal(callees[1].Value, targets[2]!.Ptr);
        elements[1] = new Value(Wacs.Core.Types.Defs.ValType.FuncRef, callees[1].Value);
        Assert.Equal(7, runtime.Invoke(run, [new Value(1)])[0].Data.Int64);
        elements[1] = new Value(Wacs.Core.Types.Defs.ValType.FuncRef, callees[2].Value);
        Assert.ThrowsAny<TrapException>(() => runtime.Invoke(run, [new Value(1)]));
        elements[1] = new Value(Wacs.Core.Types.Defs.ValType.FuncRef, callees[0].Value);
        Assert.Equal(6, runtime.Invoke(run, [new Value(1)])[0].Data.Int64);
        Assert.Equal(7, runtime.Invoke(run, [new Value(2)])[0].Data.Int64);
        Assert.Equal(6, runtime.Invoke(run, [new Value(1)])[0].Data.Int64);
        // A released function's entry is not believed: the call reaches the released function.
        engine.Release(instances[0]);
        // And its entry is dropped, so the side array does not keep the released code alive.
        Assert.Null(runtime.RuntimeStore[table].CallTargets[1]);
        Assert.Equal(7, runtime.Invoke(run, [new Value(2)])[0].Data.Int64);
        Assert.ThrowsAny<Exception>(() => runtime.Invoke(run, [new Value(1)]));
    }
}

/// <summary>Builds small wasm modules for the tests.</summary>
internal static class WasmBytes
{
    public static byte[] Export(string name, byte kind, int index) => [.. Name(name), kind, .. Uleb(index)];

    public static byte[] Import(string module, string name, byte[] desc) => [.. Name(module), .. Name(name), .. desc];

    public static byte[] Module(byte[][] types, byte[][] imports, int[] functions, byte[][] tables, byte[][] exports, byte[][] bodies)
    {
        var wasm = new List<byte> { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 };
        Section(wasm, 1, types);
        if (imports.Length > 0) Section(wasm, 2, imports);
        Section(wasm, 3, [.. functions.Select(f => Uleb(f))]);
        if (tables.Length > 0) Section(wasm, 4, tables);
        Section(wasm, 7, exports);
        Section(wasm, 10, [.. bodies.Select(b => (byte[])[.. Uleb(b.Length), .. b])]);
        return [.. wasm];
    }

    static void Section(List<byte> wasm, byte id, byte[][] items)
    {
        var body = new List<byte>(Uleb(items.Length));
        foreach (byte[] item in items) body.AddRange(item);
        wasm.Add(id);
        wasm.AddRange(Uleb(body.Count));
        wasm.AddRange(body);
    }

    static byte[] Name(string s) => [.. Uleb(s.Length), .. System.Text.Encoding.UTF8.GetBytes(s)];

    public static byte[] Uleb(int v)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            bytes.Add(v != 0 ? (byte)(b | 0x80) : b);
        } while (v != 0);
        return [.. bytes];
    }
}

/// <summary>
/// memory.init without a data count section is malformed, also when the bodies are decoded
/// lazily (where only the bodies that may hold one are decoded to check).
/// </summary>
public class DataCountTests
{
    static byte[] Module(bool dataCount) =>
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x04, 0x01, 0x60, 0x00, 0x00,
        0x03, 0x02, 0x01, 0x00,
        0x05, 0x03, 0x01, 0x00, 0x01,
        .. (dataCount ? (byte[])[0x0c, 0x01, 0x01] : []),
        // (func i32.const 0 i32.const 0 i32.const 0 memory.init 0 0)
        0x0a, 0x0e, 0x01, 0x0c, 0x00, 0x41, 0x00, 0x41, 0x00, 0x41, 0x00, 0xfc, 0x08, 0x00, 0x00, 0x0b,
        0x0b, 0x04, 0x01, 0x01, 0x01, 0x2a,
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MemoryInit_WithoutADataCountSection_IsMalformed(bool lazy)
    {
        Assert.Throws<FormatException>(() => BinaryModuleParser.ParseWasm(Module(false), lazy));
        Assert.NotNull(BinaryModuleParser.ParseWasm(Module(true), lazy));
    }
}

/// <summary>Wide arithmetic (i64.add128, sub128, mul_wide_s/u): compiled, and interpreted, against UInt128 and Math.BigMul.</summary>
public class WideArithmeticTests
{
    static byte[] Module()
    {
        var b = new WasmBuilder();
        byte I = WasmBuilder.I64;
        byte[] two = [I, I], four = [I, I, I, I], one = [I];
        // lo: op, drop the high half; hi: op, keep the high half (the local after the parameters), drop the low.
        foreach ((string name, byte op, byte[] ps) in new[] { ("mul_s", (byte)0x15, two), ("mul_u", (byte)0x16, two), ("add", (byte)0x13, four), ("sub", (byte)0x14, four) })
        {
            var gets = new List<byte>();
            for (int i = 0; i < ps.Length; i++) gets.AddRange(new byte[] { 0x20, (byte)i });
            b.Func(name + "_lo", ps, one, [.. gets, 0xfc, op, 0x1a], (1, I));
            b.Func(name + "_hi", ps, one, [.. gets, 0xfc, op, 0x21, (byte)ps.Length, 0x1a, 0x20, (byte)ps.Length], (1, I));
        }
        return b.Build();
    }

    static readonly long[] Samples = [0, 1, -1, 2, long.MaxValue, long.MinValue, 0x1234_5678_9abc_def0, -0x0fed_cba9_8765_4321, 3_000_000_007];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Matches_the_reference(bool compiled)
    {
        byte[] wasm = Module();
        var runtime = new WasmRuntime();
        ModuleInstance instance = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: !compiled ? false : true), [], new RuntimeOptions());
        var fns = new Dictionary<string, FuncAddr>();
        WasmEngine? engine = null;
        if (compiled)
        {
            engine = WasmEngine.Get(runtime);
            engine.Attach(instance, wasm);
        }
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is not ExternalValue.Function f) continue;
            fns[e.Name] = f.Address;
            if (engine is not null) Assert.True(engine.CompileNow(f.Address), e.Name);
        }
        long Call(string name, params long[] args) => runtime.Invoke(fns[name], args.Select(a => new Value(a)).ToArray())[0].Data.Int64;

        foreach (long a in Samples)
        foreach (long c in Samples)
        {
            long hs = Math.BigMul(a, c, out long ls);
            Assert.Equal(ls, Call("mul_s_lo", a, c));
            Assert.Equal(hs, Call("mul_s_hi", a, c));
            ulong hu = Math.BigMul((ulong)a, (ulong)c, out ulong lu);
            Assert.Equal((long)lu, Call("mul_u_lo", a, c));
            Assert.Equal((long)hu, Call("mul_u_hi", a, c));
            UInt128 x = new((ulong)c, (ulong)a), y = new((ulong)a, (ulong)c);
            UInt128 sum = x + y, diff = x - y;
            Assert.Equal((long)(ulong)sum, Call("add_lo", a, c, c, a));
            Assert.Equal((long)(ulong)(sum >> 64), Call("add_hi", a, c, c, a));
            Assert.Equal((long)(ulong)diff, Call("sub_lo", a, c, c, a));
            Assert.Equal((long)(ulong)(diff >> 64), Call("sub_hi", a, c, c, a));
        }
    }
}

/// <summary>Opt-in wrapping accesses (WasmSharedCode.WrapMask): masked into the memory's own mapping, never trapping, never outside it.</summary>
public class WrappedMemoryTests
{
    const long Size = 3 * 65536; // not a power of two: the mask reaches past the end
    static readonly long Mask = WasmSharedCode.WrapMaskFor(Size);

    // load(p) = i64.load offset=8 (p); store(p, v) = i64.store offset=8 (p, v); far(p) = i64.load offset=2 MiB (p)
    static byte[] Module()
    {
        var b = new WasmBuilder().ImportMemory(0x05, 1, 64);
        byte[] i64 = [WasmBuilder.I64], two = [WasmBuilder.I64, WasmBuilder.I64];
        b.Func("load", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(8)]);
        b.Func("store", two, i64, [0x20, 0x00, 0x20, 0x01, 0x37, 0x03, .. WasmBuilder.Uleb(8), 0x42, 0x00]);
        b.Func("far", i64, i64, [0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(2 << 20)]);
        // two(p) = drop(i64.load (p)); i64.load offset=8 (p): a second access from a local the
        // first one covered (the elided checks must not skip the mask).
        b.Func("two", i64, i64, [0x20, 0x00, 0x29, 0x03, 0x00, 0x1a, 0x20, 0x00, 0x29, 0x03, .. WasmBuilder.Uleb(8)]);
        // high(p) = i64.load offset=2^64-8 (p): always out of bounds (the tail test must not overflow).
        b.Func("high", i64, i64, [0x20, 0x00, 0x29, 0x03, .. Uleb64(ulong.MaxValue - 7)]);
        return b.Build();
    }

    static byte[] Uleb64(ulong v)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            bytes.Add(v != 0 ? (byte)(b | 0x80) : b);
        } while (v != 0);
        return [.. bytes];
    }

    [Fact]
    public void A_second_access_from_a_covered_local_is_masked_too()
    {
        (WasmRuntime rt, Dictionary<string, FuncAddr> f, _) = Instantiate(WasmSharedCode.WrapCapacity(Size), Mask);
        rt.Invoke(f["store"], [new Value(100L), new Value(0x4141414141414141L)]);
        // p wraps onto 100: the second load must read the wrapped 108 (where store put it), not p + 8.
        Assert.Equal(0x4141414141414141L, rt.Invoke(f["two"], [new Value(100L + Mask + 1)])[0].Data.Int64);
        // A pointer far outside the reservation stays inside it as well (it used to read base + 2^40).
        Assert.Equal(0x4141414141414141L, rt.Invoke(f["two"], [new Value(100L + (1L << 40))])[0].Data.Int64);
    }

    [Fact]
    public void An_offset_near_two_to_the_64_traps_instead_of_reaching_before_the_mapping()
    {
        (WasmRuntime rt, Dictionary<string, FuncAddr> f, _) = Instantiate(WasmSharedCode.WrapCapacity(Size), Mask);
        Assert.ThrowsAny<TrapException>(() => rt.Invoke(f["high"], [new Value(0L)]));
    }

    static (WasmRuntime, Dictionary<string, FuncAddr>, MemoryInstance) Instantiate(long capacity, long mask)
    {
        byte[] wasm = Module();
        var runtime = new WasmRuntime();
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I64, Size / 65536, Size / 65536));
        var mem = new MemoryInstance(type, MappedMemory.Create(capacity));
        MemAddr memAddr = runtime.AddMemory(mem);
        ModuleInstance instance = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [memAddr], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm, new WasmSharedCode { WrapMask = mask });
        var fns = new Dictionary<string, FuncAddr>();
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is not ExternalValue.Function f) continue;
            fns[e.Name] = f.Address;
            Assert.True(engine.CompileNow(f.Address), e.Name);
        }
        return (runtime, fns, mem);
    }

    [Fact]
    public void Accesses_are_masked_into_the_mapping_and_do_not_trap()
    {
        (WasmRuntime rt, Dictionary<string, FuncAddr> f, MemoryInstance mem) = Instantiate(WasmSharedCode.WrapCapacity(Size), Mask);
        rt.Invoke(f["store"], [new Value(100L), new Value(0x1122334455667788L)]);
        Assert.Equal(0x1122334455667788L, rt.Invoke(f["load"], [new Value(100L)])[0].Data.Int64);
        // An index past the end wraps onto the same bytes as index & mask: no trap.
        Assert.Equal(0x1122334455667788L, rt.Invoke(f["load"], [new Value(100L + Mask + 1)])[0].Data.Int64);
        Assert.Equal(0x1122334455667788L, rt.Invoke(f["load"], [new Value(unchecked(100L + (long)0x8000_0000_0000_0000UL))])[0].Data.Int64);
        // Between the memory's end and the mask: the reservation, not trapped, not part of the memory.
        rt.Invoke(f["store"], [new Value(Size + 16), new Value(7L)]);
        Assert.Equal(7L, rt.Invoke(f["load"], [new Value(Size + 16)])[0].Data.Int64);
        Assert.Equal(Size, (long)mem.ByteLength);
    }

    [Fact]
    public void An_offset_past_the_tail_is_checked_as_always()
    {
        (WasmRuntime rt, Dictionary<string, FuncAddr> f, _) = Instantiate(WasmSharedCode.WrapCapacity(Size), Mask);
        Assert.ThrowsAny<TrapException>(() => rt.Invoke(f["far"], [new Value(0L)]));
    }

    [Fact]
    public void A_mapping_that_does_not_cover_the_mask_and_tail_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Instantiate(Mask + 1, Mask));
        Assert.Throws<ArgumentException>(() => Instantiate(WasmSharedCode.WrapCapacity(Size), Mask - 1));
    }
}

/// <summary>
/// WasmSharedCode.FixedMemory0: code compiled for a memory that never changes size or moves
/// re-reads its base and size from the instance data after a call. A host call that writes the
/// memory is seen, memory.grow fails, the bounds stay exact, and an instance whose memory could
/// grow or is not mapped is refused.
/// </summary>
public class FixedMemoryTests
{
    const long Pages = 2;

    // pokeThenLoad(p) = poke(p); i32.load8_u (p)   grow() = memory.grow 1   load(p) = i32.load8_u (p)
    static byte[] Module()
    {
        var b = new WasmBuilder().ImportMemory(0x01, 1, 4);
        int poke = b.ImportFunc("env", "poke", [WasmBuilder.I32], []);
        b.Func("pokeThenLoad", [WasmBuilder.I32], [WasmBuilder.I32], [0x20, 0x00, 0x10, (byte)poke, 0x20, 0x00, 0x2d, 0x00, 0x00]);
        b.Func("grow", [], [WasmBuilder.I32], [0x41, 0x01, 0x40, 0x00]);
        b.Func("load", [WasmBuilder.I32], [WasmBuilder.I32], [0x20, 0x00, 0x2d, 0x00, 0x00]);
        return b.Build();
    }

    static (WasmRuntime, Dictionary<string, FuncAddr>) Instantiate(MemoryInstance mem)
    {
        byte[] wasm = Module();
        var runtime = new WasmRuntime();
        MemAddr memAddr = runtime.AddMemory(mem);
        FuncAddr poke = runtime.AllocateSpanHostFunction("env", "poke",
            new Wacs.Core.Types.FunctionType(new Wacs.Core.Types.ResultType([Wacs.Core.Types.Defs.ValType.I32]), new Wacs.Core.Types.ResultType(Array.Empty<Wacs.Core.Types.Defs.ValType>())),
            (_, a, _) => mem.Span(a[0].Data.Int32, 1)[0] = 0x5a);
        ModuleInstance instance = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [memAddr, poke], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm, new WasmSharedCode { FixedMemory0 = true });
        var fns = new Dictionary<string, FuncAddr>();
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is not ExternalValue.Function f) continue;
            fns[e.Name] = f.Address;
            Assert.True(engine.CompileNow(f.Address), e.Name);
        }
        return (runtime, fns);
    }

    static Wacs.Core.Types.MemoryType Type(long min, long max) =>
        new(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, min, max));

    [Fact]
    public void A_write_by_a_callee_is_seen_and_the_bounds_stay_exact()
    {
        var mem = new MemoryInstance(Type(Pages, Pages), MappedMemory.Create(Pages * 65536));
        (WasmRuntime rt, Dictionary<string, FuncAddr> f) = Instantiate(mem);
        Assert.Equal(0x5a, rt.Invoke(f["pokeThenLoad"], [new Value(1000)])[0].Data.Int32);
        Assert.Equal(-1, rt.Invoke(f["grow"], [])[0].Data.Int32);
        Assert.Equal(0, rt.Invoke(f["load"], [new Value((int)(Pages * 65536 - 1))])[0].Data.Int32);
        Assert.ThrowsAny<TrapException>(() => rt.Invoke(f["load"], [new Value((int)(Pages * 65536))]));
    }

    [Fact]
    public void A_memory_that_could_grow_or_is_not_mapped_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Instantiate(new MemoryInstance(Type(Pages, 4), MappedMemory.Create(4 * 65536))));
        Assert.Throws<ArgumentException>(() => Instantiate(new MemoryInstance(Type(Pages, Pages))));
    }
}
