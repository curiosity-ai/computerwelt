using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Concurrency;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Wacs.Core.Validation;
using static Computerwelt.Unkernel.Tests.WasmBuilder;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel.Tests;

/// <summary>Raw modules and their instances for the engine's hardening tests.</summary>
internal static class Raw
{
    public static readonly byte[] Magic = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00];

    public static List<byte> Sec(byte id, IEnumerable<byte> content)
    {
        var c = content.ToList();
        var s = new List<byte> { id };
        s.AddRange(Uleb(c.Count));
        s.AddRange(c);
        return s;
    }

    public static byte[] Wasm(params List<byte>[] sections)
    {
        var m = new List<byte>(Magic);
        foreach (var s in sections) m.AddRange(s);
        return [.. m];
    }

    /// <summary>A code section of bodies (each: locals, instructions, end).</summary>
    public static List<byte> Code(params List<byte>[] bodies)
    {
        var c = new List<byte>(Uleb(bodies.Length));
        foreach (var b in bodies)
        {
            c.AddRange(Uleb(b.Count));
            c.AddRange(b);
        }
        return Sec(10, c);
    }

    public static List<byte> Export(string name, byte kind, int index)
    {
        var e = new List<byte>(Uleb(name.Length));
        e.AddRange(System.Text.Encoding.UTF8.GetBytes(name));
        e.Add(kind);
        e.AddRange(Uleb(index));
        return e;
    }

    public static List<byte> Import(string module, string name, IEnumerable<byte> desc)
    {
        var e = new List<byte>(Uleb(module.Length));
        e.AddRange(System.Text.Encoding.UTF8.GetBytes(module));
        e.AddRange(Uleb(name.Length));
        e.AddRange(System.Text.Encoding.UTF8.GetBytes(name));
        e.AddRange(desc);
        return e;
    }

    public static List<byte> Vec(params IEnumerable<byte>[] items)
    {
        var v = new List<byte>(Uleb(items.Length));
        foreach (var i in items) v.AddRange(i);
        return v;
    }
}

/// <summary>An instance: compiled (lazy bodies, the engine attached, every export compiled) or interpreted.</summary>
internal sealed class Loaded
{
    public readonly WasmRuntime Runtime;
    public readonly ModuleInstance Instance;
    public readonly Dictionary<string, FuncAddr> Functions = [];
    public readonly Dictionary<string, IAddress> Exports = [];

    public Loaded(byte[] wasm, bool compile, WasmRuntime? runtime = null, IAddress[]? imports = null, RuntimeAttributes? attributes = null)
    {
        Runtime = runtime ?? new WasmRuntime(attributes);
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: compile);
        Instance = Runtime.InstantiateModule(module, imports ?? [], new RuntimeOptions());
        WasmEngine? engine = compile ? WasmEngine.Get(Runtime) : null;
        engine?.Attach(Instance, wasm);
        foreach (ExportInstance e in Instance.Exports)
        {
            switch (e.Value)
            {
                case ExternalValue.Function f:
                    Functions[e.Name] = f.Address;
                    Exports[e.Name] = f.Address;
                    if (engine is not null) Assert.True(engine.CompileNow(f.Address), e.Name);
                    break;
                case ExternalValue.Table t: Exports[e.Name] = t.Address; break;
                case ExternalValue.Memory m: Exports[e.Name] = m.Address; break;
                case ExternalValue.Global g: Exports[e.Name] = g.Address; break;
            }
        }
    }

    public Value[] Call(string name, params Value[] args) => Runtime.Invoke(Functions[name], args);
}

/// <summary>
/// Block nesting is bounded (MaxControlNesting) and every recursive walk of the instruction
/// tree checks the native stack: a deeply nested body is an error, never a stack overflow
/// that ends the process.
/// </summary>
public class ControlNestingTests
{
    static byte[] Nested(int depth)
    {
        var code = new List<byte>();
        for (int i = 0; i < depth; i++) code.AddRange([0x02, 0x40]);
        for (int i = 0; i < depth; i++) code.Add(0x0b);
        var b = new WasmBuilder();
        b.Func("f", [], [], code);
        return b.Build();
    }

    static Exception? OnThread(int stackSize, Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        }, stackSize);
        t.Start();
        t.Join();
        return error;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestingPastTheLimit_IsAFormatError(bool compile)
    {
        foreach (int depth in new[] { BinaryModuleParser.MaxControlNesting + 1, 20000, 200000 })
        {
            Exception? e = OnThread(16 << 20, () => _ = new Loaded(Nested(depth), compile));
            Assert.IsType<FormatException>(e);
            Assert.Contains("control nesting", e!.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestingAtTheLimit_Runs(bool compile)
    {
        Exception? e = OnThread(64 << 20, () => new Loaded(Nested(BinaryModuleParser.MaxControlNesting), compile).Call("f"));
        Assert.Null(e);
        // As deep as the kernel's deepest function, on an ordinary thread.
        new Loaded(Nested(400), compile).Call("f");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestingASmallStackCannotHold_IsAnException(bool compile)
    {
        Exception? e = OnThread(256 << 10, () => new Loaded(Nested(BinaryModuleParser.MaxControlNesting), compile).Call("f"));
        Assert.NotNull(e);
        Assert.Contains(nameof(InsufficientExecutionStackException), e!.ToString());
    }
}

/// <summary>
/// Declared supertype chains: at most 63 deep (V8's limit), a supertype before its subtype,
/// and subtyping decided on canonical types without recursion.
/// </summary>
public class SubtypingTests
{
    /// <summary>
    /// Types 0..n-1 a chain of (sub $i-1 (func)), type n (func (param i32)), type n+1 (func);
    /// f0 of the deepest type, in table slot 0; g calls slot 0 as type <paramref name="callAs"/>.
    /// </summary>
    static byte[] Chain(int n, int callAs)
    {
        var t = new List<byte>(Uleb(n + 2));
        t.AddRange([0x50, 0x00, 0x60, 0x00, 0x00]);
        for (int i = 1; i < n; i++)
        {
            t.AddRange([0x50, 0x01]);
            t.AddRange(Uleb(i - 1));
            t.AddRange([0x60, 0x00, 0x00]);
        }
        t.AddRange([0x60, 0x01, 0x7f, 0x00]);
        t.AddRange([0x60, 0x00, 0x00]);
        var f = new List<byte> { 2 };
        f.AddRange(Uleb(n - 1));
        f.AddRange(Uleb(n + 1));
        var g = new List<byte> { 0x00, 0x41, 0x00, 0x11 };
        if (callAs == n) g.InsertRange(1, [0x41, 0x00]);
        g.AddRange(Uleb(callAs));
        g.AddRange([0x00, 0x0b]);
        return Raw.Wasm(
            Raw.Sec(1, t),
            Raw.Sec(3, f),
            Raw.Sec(4, [1, 0x70, 0x00, 0x01]),
            Raw.Sec(7, Raw.Vec(Raw.Export("g", 0, 1))),
            Raw.Sec(9, [1, 0x00, 0x41, 0x00, 0x0b, 0x01, 0x00]),
            Raw.Code([0x00, 0x0b], g));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChainOf63_IsValid_AndItsDeepestTypeMatchesItsRoot(bool compile)
    {
        // 64 types: the deepest has 63 supertypes.
        new Loaded(Chain(64, 0), compile).Call("g");
        new Loaded(Chain(64, 40), compile).Call("g");
        var mismatch = new Loaded(Chain(64, 64), compile);
        Assert.ThrowsAny<TrapException>(() => mismatch.Call("g"));
    }

    [Theory]
    [InlineData(65)]
    [InlineData(100000)]
    public void ADeeperChain_IsInvalid(int n)
    {
        var e = Assert.Throws<ValidationException>(() => new Loaded(Chain(n, 0), compile: false));
        Assert.Contains("subtyping depth", e.Message);
    }

    [Fact]
    public void ASupertypeAfterItsSubtype_IsInvalid()
    {
        // (rec (type (sub 1 (func))) (type (sub (func)))): a forward supertype; and (sub 0) of itself.
        byte[] forward = Raw.Wasm(Raw.Sec(1, [1, 0x4e, 0x02, 0x50, 0x01, 0x01, 0x60, 0x00, 0x00, 0x50, 0x00, 0x60, 0x00, 0x00]));
        byte[] self = Raw.Wasm(Raw.Sec(1, [1, 0x50, 0x01, 0x00, 0x60, 0x00, 0x00]));
        foreach (byte[] wasm in new[] { forward, self })
        {
            var e = Assert.ThrowsAny<Exception>(() => new Loaded(wasm, compile: false));
            Assert.Contains("not defined before it", e.Message);
        }
    }
}

/// <summary>
/// Type identity is canonical (iso-recursive) equivalence, decided by structure: a 32-bit hash
/// no longer stands for it, in call_indirect's check, the side array, or an import's check.
/// </summary>
public class TypeIdentityTests
{
    // Two parameter lists of reference types whose types had equal 32-bit hashes (the
    // hash WACS's type identity was: 31x + value, so collisions are easy to search for).
    static readonly byte[] T1 = Convert.FromHexString("70716A73716F6F6A706D");
    static readonly byte[] T2 = Convert.FromHexString("6C6B6D716C706A716C6A");

    static List<byte> FuncType(byte[] ps, byte[] rs)
    {
        var t = new List<byte> { 0x60 };
        t.AddRange(Uleb(ps.Length));
        t.AddRange(ps);
        t.AddRange(Uleb(rs.Length));
        t.AddRange(rs);
        return t;
    }

    [Fact]
    public void TypesWithEqualHashes_AreDistinctCanonicalTypes()
    {
        WasmModule m = BinaryModuleParser.ParseWasm(Raw.Wasm(Raw.Sec(1, Raw.Vec(FuncType(T1, [I32]), FuncType(T2, [I32])))), lazyFunctionBodies: true);
        var types = new TypesSpace(m);
        Assert.Equal(types[(TypeIdx)0].GetHashCode(), types[(TypeIdx)1].GetHashCode());
        Assert.NotSame(types[(TypeIdx)0].Canonical, types[(TypeIdx)1].Canonical);
        Assert.False(types[(TypeIdx)0].Matches(types[(TypeIdx)1], types));
    }

    [Fact]
    public void EqualTypesOfDifferentModules_AreOneCanonicalType()
    {
        // (func (param i32)) as type 0 of one module and type 1 of another; a struct type
        // referring to it, in each; and one with a different field mutability.
        byte[] a = Raw.Wasm(Raw.Sec(1, Raw.Vec(FuncType([I32], []), [0x5f, 0x01, 0x63, 0x00, 0x00], [0x5f, 0x01, 0x63, 0x00, 0x01])));
        byte[] b = Raw.Wasm(Raw.Sec(1, Raw.Vec(FuncType([I64], []), FuncType([I32], []), [0x5f, 0x01, 0x63, 0x01, 0x00])));
        var ta = new TypesSpace(BinaryModuleParser.ParseWasm(a, lazyFunctionBodies: true));
        var tb = new TypesSpace(BinaryModuleParser.ParseWasm(b, lazyFunctionBodies: true));
        Assert.Same(ta[(TypeIdx)0].Canonical, tb[(TypeIdx)1].Canonical);
        Assert.NotSame(ta[(TypeIdx)0].Canonical, tb[(TypeIdx)0].Canonical);
        Assert.Same(ta[(TypeIdx)1].Canonical, tb[(TypeIdx)2].Canonical);
        Assert.NotSame(ta[(TypeIdx)2].Canonical, tb[(TypeIdx)2].Canonical);
    }

    /// <summary>
    /// The attack: h (of T1 -> i32) stores its first parameter, a funcref, into the table and
    /// calls it; g calls h through a type T2 whose hash equals T1's, passing an i31 that names
    /// another module's private function. With hash identity the call went through and the
    /// i31 became a reference to the function, which returned 1337.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACallThroughATypeWithAnEqualHash_Traps(bool compile)
    {
        var runtime = new WasmRuntime();
        var victim = new WasmBuilder();
        victim.Func(null, [], [I32], [0x41, 0xb9, 0x0a]);
        victim.Func("pub", [], [I32], [0x41, 0x01]);
        int secret = new Loaded(victim.Build(), compile, runtime).Functions["pub"].Value - 1;

        var types = Raw.Vec(FuncType(T1, [I32]), FuncType(T2, [I32]), FuncType([], [I32]));
        var h = new List<byte> { 0x00, 0x41, 0x01, 0x20, 0x00, 0x26, 0x00, 0x41, 0x01, 0x11, 0x02, 0x00, 0x0b };
        var g = new List<byte> { 0x00, 0x41 };
        g.AddRange(Sleb(secret));
        g.AddRange([0xfb, 0x1c]);
        for (int i = 1; i < T2.Length; i++) g.AddRange([0xd0, T2[i]]);
        g.AddRange([0x41, 0x00, 0x11, 0x01, 0x00, 0x0b]);
        byte[] attacker = Raw.Wasm(
            Raw.Sec(1, types),
            Raw.Sec(3, [2, 0x00, 0x02]),
            Raw.Sec(4, [1, 0x70, 0x00, 0x02]),
            Raw.Sec(7, Raw.Vec(Raw.Export("g", 0, 1))),
            Raw.Sec(9, [1, 0x00, 0x41, 0x00, 0x0b, 0x01, 0x00]),
            Raw.Code(h, g));
        var x = new Loaded(attacker, compile, runtime);
        Assert.ThrowsAny<TrapException>(() => x.Call("g"));
    }

    // Module A: types (func), (func (param i32)); a table and a global of (ref null 1), exported.
    static readonly byte[] Exporter = Raw.Wasm(
        Raw.Sec(1, Raw.Vec(FuncType([], []), FuncType([I32], []))),
        Raw.Sec(4, [1, 0x63, 0x01, 0x00, 0x01]),
        Raw.Sec(6, [1, 0x63, 0x01, 0x00, 0xd0, 0x01, 0x0b]),
        Raw.Sec(7, Raw.Vec(Raw.Export("t", 1, 0), Raw.Export("g", 3, 0))));

    // Module B: types (func (param i32)), (func): imports the table and the global as (ref null idx).
    static byte[] Importer(byte idx) => Raw.Wasm(
        Raw.Sec(1, Raw.Vec(FuncType([I32], []), FuncType([], []))),
        Raw.Sec(2, Raw.Vec(
            Raw.Import("env", "t", [0x01, 0x63, idx, 0x00, 0x01]),
            Raw.Import("env", "g", [0x03, 0x63, idx, 0x00]))));

    [Fact]
    public void TypedImports_AreComparedByCanonicalType_NotByIndex()
    {
        var runtime = new WasmRuntime();
        var a = new Loaded(Exporter, compile: false, runtime);
        IAddress[] imports = [a.Exports["t"], a.Exports["g"]];
        // The same index names another type in B: refused (the table, then the global).
        var e = Assert.ThrowsAny<Exception>(() => new Loaded(Importer(0x01), compile: false, runtime, imports));
        Assert.Contains("Table", e.Message);
        var g = Assert.ThrowsAny<Exception>(() => new Loaded(Importer(0x01), compile: false, runtime, [runtime.AllocateTable(
            new TableType(ValType.FuncRef, new Limits(AddrType.I32, 1, null)), new Value(ValType.FuncRef)), a.Exports["g"]]));
        Assert.Contains("Table", g.Message);
        // The index of the same type: accepted.
        new Loaded(Importer(0x00), compile: false, runtime, imports);
    }

    [Fact]
    public void MemoryImports_AreChecked_WhenTheEmbedderResolvesThem()
    {
        var runtime = new WasmRuntime();
        MemAddr unshared = runtime.AllocateMemory(new MemoryType(new Limits(AddrType.I32, 1, 1)));
        // Shared declared, unshared given.
        byte[] shared = new WasmBuilder().ImportMemory(3, 1, 1).Build();
        var e = Assert.ThrowsAny<Exception>(() => new Loaded(shared, compile: false, runtime, [unshared]));
        Assert.Contains("Memory", e.Message);
        // A minimum larger than the memory (which compiled code trusts to elide bounds checks).
        byte[] larger = new WasmBuilder().ImportMemory(4, 1L << 20, 0).Build();
        MemAddr small64 = runtime.AllocateMemory(new MemoryType(new Limits(AddrType.I64, 1, null)));
        Assert.ThrowsAny<Exception>(() => new Loaded(larger, compile: true, runtime, [small64]));
        new Loaded(new WasmBuilder().ImportMemory(4, 1, 0).Build(), compile: true, runtime, [small64]);
    }
}

/// <summary>atomic.wait in slices that poll the runtime's interrupts; wait slots are removed once empty.</summary>
public class AtomicWaitTests
{
    static byte[] Waiter(long timeoutNs)
    {
        var code = new List<byte> { 0x41, 0x00, 0x41, 0x00, 0x42 };
        code.AddRange(Sleb(timeoutNs));
        code.AddRange([0xfe, 0x01, 0x02, 0x00]);
        var b = new WasmBuilder().ImportMemory(3, 1, 1);
        b.Func("w", [], [I32], code);
        b.Func("wait32", [I32, I32, I64], [I32], [0x20, 0, 0x20, 1, 0x20, 2, 0xfe, 0x01, 0x02, 0x00]);
        return b.Build();
    }

    static Loaded Load(byte[] wasm, bool compile, IConcurrencyPolicy policy)
    {
        var runtime = new WasmRuntime(new RuntimeAttributes { ConcurrencyPolicy = policy });
        MemAddr mem = runtime.AllocateMemory(new MemoryType(new Limits(AddrType.I32, 1, 1, shared: true)));
        // The engine (its interrupts) exists whether or not the code is compiled.
        WasmEngine.Get(runtime);
        return new Loaded(wasm, compile, runtime, [mem]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void AWaitWithoutEnd_IsStoppedByAnInterrupt(bool compile, bool hostDefined)
    {
        // Infinite for the host-defined policy; an hour for the single-threaded one (which traps on infinite).
        IConcurrencyPolicy policy = hostDefined ? new HostDefinedPolicy() : new NotSupportedPolicy();
        var x = Load(Waiter(hostDefined ? -1 : 3_600_000_000_000), compile, policy);
        StackGuard guard = WasmEngine.Get(x.Runtime).StackGuard;
        guard.OnInterrupt = () => throw new TrapException("stopped by the host");
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { x.Call("w"); }
            catch (Exception e) { error = e; }
        });
        t.Start();
        Thread.Sleep(200);
        Assert.True(t.IsAlive);
        guard.RequestInterrupt();
        Assert.True(t.Join(TimeSpan.FromSeconds(10)), "the wait outlived the interrupt");
        Assert.NotNull(error);
        Assert.Contains("stopped by the host", error!.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WaitSlots_DoNotOutliveTheirWaiters(bool compile)
    {
        var policy = new HostDefinedPolicy();
        var x = Load(Waiter(0), compile, policy);
        for (int a = 0; a < 4096; a += 4)
        {
            Assert.Equal(2, x.Call("wait32", new Value(a), new Value(1), new Value(-1L))[0].Data.Int32);
            Assert.Equal(1, x.Call("wait32", new Value(a), new Value(0), new Value(1000L))[0].Data.Int32);
        }
        Assert.Equal(0, policy.SlotCount);
    }
}

/// <summary>
/// The runtime's heap budget (RuntimeAttributes.MaxHeapBytes): GC objects at their real size,
/// tables, and the memories modules define, charged before they are allocated.
/// </summary>
public class HeapBudgetTests
{
    // (type (array (mut T))) (type (func (param i32))) (table 1 anyref)
    // keep(n): table.set 0 0 (array.new_default 0 n); drop(n): array.new_default 0 n; drop
    static byte[] ArraysOf(byte element) => Raw.Wasm(
        Raw.Sec(1, [2, 0x5e, element, 0x01, 0x60, 0x01, 0x7f, 0x00]),
        Raw.Sec(3, [2, 0x01, 0x01]),
        Raw.Sec(4, [1, 0x6e, 0x00, 0x01]),
        Raw.Sec(7, Raw.Vec(Raw.Export("keep", 0, 0), Raw.Export("drop", 0, 1))),
        Raw.Code(
            [0x00, 0x41, 0x00, 0x20, 0x00, 0xfb, 0x07, 0x00, 0x26, 0x00, 0x0b],
            [0x00, 0x20, 0x00, 0xfb, 0x07, 0x00, 0x1a, 0x0b]));

    static readonly byte[] Arrays = ArraysOf(I64);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnArrayPastTheBudget_Traps_WithoutBeingAllocated(bool compile)
    {
        // A billion i8s: within V8's length limit, 1 GB in wasm, tens of GB as Values; under the default budget.
        var x = new Loaded(ArraysOf(0x78), compile);
        var e = Assert.ThrowsAny<TrapException>(() => x.Call("keep", new Value(1_000_000_000)));
        Assert.Contains(HeapBudget.Exceeded, e.Message);
        Assert.True(GC.GetTotalMemory(false) < 2L << 30);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ArraysKeptAlive_AreBoundedByTheBudget_AndCollectedOnesGiveTheirChargeBack(bool compile)
    {
        var x = new Loaded(Arrays, compile, attributes: new RuntimeAttributes { MaxHeapBytes = 64L << 20 });
        // 1 M elements is 24 MB or more here.
        x.Call("keep", new Value(1_000_000));
        Assert.True(x.Runtime.RuntimeStore.Heap.Used >= 1_000_000L * 16);
        // Garbage gives its charge back: forty times the budget, allocated and dropped.
        for (int i = 0; i < 100; i++) x.Call("drop", new Value(1_000_000));
        var e = Assert.ThrowsAny<TrapException>(() => x.Call("keep", new Value(10_000_000)));
        Assert.Contains(HeapBudget.Exceeded, e.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TableAndMemoryGrowth_FailsPastTheBudget(bool compile)
    {
        // (table 0 funcref) (memory 1) grow_t(n) = table.grow (ref.null func) n; grow_m(n) = memory.grow n
        var b = new WasmBuilder().Memory(0, 1, 0);
        b.Func("grow_t", [I32], [I32], [0xd0, 0x70, 0x20, 0x00, 0xfc, 0x0f, 0x00]);
        b.Func("grow_m", [I32], [I32], [0x20, 0x00, 0x40, 0x00]);
        byte[] wasm = b.Table(0).Build();
        var x = new Loaded(wasm, compile, attributes: new RuntimeAttributes { MaxHeapBytes = 4L << 20 });
        Assert.Equal(0, x.Call("grow_t", new Value(10))[0].Data.Int32);
        Assert.Equal(-1, x.Call("grow_t", new Value(1_000_000))[0].Data.Int32);
        Assert.Equal(1, x.Call("grow_m", new Value(10))[0].Data.Int32);
        Assert.Equal(-1, x.Call("grow_m", new Value(1000))[0].Data.Int32);
    }

    [Fact]
    public void AModuleMemoryPastTheBudget_FailsInstantiation()
    {
        byte[] wasm = new WasmBuilder().Memory(0, 1000, 0).Build();
        var e = Assert.ThrowsAny<Exception>(() => new Loaded(wasm, compile: false, attributes: new RuntimeAttributes { MaxHeapBytes = 4L << 20 }));
        Assert.Contains(HeapBudget.Exceeded, e.Message);
    }
}

/// <summary>The interpreters' bulk memory operations and the switch runtime's bounds.</summary>
public class InterpreterBoundsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MemoryFillOnAMemory64_TakesAnI64Length(bool compile)
    {
        // (memory i64 1 1) fill(d: i64, n: i64) = memory.fill d 7 n; get(a: i64) = i32.load8_u a
        var b = new WasmBuilder().Memory(5, 1, 1);
        b.Func("fill", [I64, I64], [], [0x20, 0x00, 0x41, 0x07, 0x20, 0x01, 0xfc, 0x0b, 0x00]);
        b.Func("get", [I64], [I32], [0x20, 0x00, 0x2d, 0x00, 0x00]);
        var x = new Loaded(b.Build(), compile);
        x.Call("fill", new Value(100L), new Value(16L));
        Assert.Equal(7, x.Call("get", new Value(115L))[0].Data.Int32);
        Assert.Equal(0, x.Call("get", new Value(116L))[0].Data.Int32);
        Assert.ThrowsAny<TrapException>(() => x.Call("fill", new Value(0L), new Value(1L << 40)));
        Assert.ThrowsAny<TrapException>(() => x.Call("fill", new Value(65536L - 8), new Value(16L)));
        Assert.ThrowsAny<TrapException>(() => x.Call("fill", new Value(8L), new Value(-1L)));
    }

    [Fact]
    public void TheSwitchRuntimesEffectiveAddress_CannotWrap()
    {
        var mem = new MemoryInstance(new MemoryType(new Limits(AddrType.I64, 1, 1)));
        Assert.Equal(65534, Wacs.Core.Instructions.MemoryHandlers.CheckedEa(mem, 65530, 4, 2, "op", "access"));
        Assert.Throws<TrapException>(() => Wacs.Core.Instructions.MemoryHandlers.CheckedEa(mem, 65535, 0, 2, "op", "access"));
        // A memory64 offset near 2^63: the signed sum's end wrapped negative and passed.
        Assert.Throws<TrapException>(() => Wacs.Core.Instructions.MemoryHandlers.CheckedEa(mem, 0, 0x7FFF_FFFF_FFFF_FFFE, 2, "op", "access"));
        Assert.Throws<TrapException>(() => Wacs.Core.Instructions.MemoryHandlers.CheckedEa(mem, 2, ulong.MaxValue - 1, 1, "op", "access"));
    }

    [Fact]
    public void TheSwitchRuntime_RefusesAMemory64()
    {
        var runtime = new WasmRuntime { UseSwitchRuntime = true };
        byte[] wasm = new WasmBuilder().Memory(5, 1, 1).Build();
        Assert.ThrowsAny<NotSupportedException>(() => new Loaded(wasm, compile: false, runtime));
    }

    [Fact]
    public void TheSwitchRuntimesOperandStack_IsBoundsChecked()
    {
        // r(n) = n == 0 ? 0 : n + (n + r(n - 1)): two operands pending at every call, so the
        // operand stack (2048 values) runs out before the call stack (2048 frames).
        var b = new WasmBuilder();
        b.Func("r", [I32], [I32], [0x20, 0x00, 0x45, 0x04, 0x7f, 0x41, 0x00, 0x05, 0x20, 0x00, 0x20, 0x00, 0x20, 0x00, 0x41, 0x01, 0x6b,
            0x10, 0x00, 0x6a, 0x6a, 0x0b]);
        var runtime = new WasmRuntime { UseSwitchRuntime = true };
        var x = new Loaded(b.Build(), compile: false, runtime);
        Assert.Equal(2 * (10 * 11 / 2), x.Call("r", new Value(10))[0].Data.Int32);
        Assert.ThrowsAny<Exception>(() => x.Call("r", new Value(1500)));
        // The runtime is intact.
        var fresh = new Loaded(b.Build(), compile: false, new WasmRuntime { UseSwitchRuntime = true });
        Assert.Equal(2 * (10 * 11 / 2), fresh.Call("r", new Value(10))[0].Data.Int32);
    }
}

/// <summary>A released function's code is not reached through a call site's inline cache.</summary>
public class ReleasedTargetTests
{
    [Fact]
    public void AnInlineCacheHoldingAReleasedTarget_Traps()
    {
        // (table (export "t") 8 funcref) run(i: i32) -> i64 = call_indirect (i64 -> i64) 5 i
        byte[] caller = WasmBytes.Module(
            types: [[0x60, 0x01, 0x7e, 0x01, 0x7e], [0x60, 0x01, 0x7f, 0x01, 0x7e]],
            imports: [],
            functions: [1],
            tables: [[0x70, 0x00, 0x08]],
            exports: [WasmBytes.Export("run", 0, 0), WasmBytes.Export("t", 1, 0)],
            bodies: [[0x00, 0x42, 0x05, 0x20, 0x00, 0x11, 0x00, 0x00, 0x0b]]);
        byte[] callee = WasmBytes.Module(
            types: [[0x60, 0x01, 0x7e, 0x01, 0x7e]],
            imports: [],
            functions: [0],
            tables: [],
            exports: [WasmBytes.Export("f", 0, 0)],
            bodies: [[0x00, 0x20, 0x00, 0x42, 0x01, 0x7c, 0x0b]]);
        var runtime = new WasmRuntime();
        var c = new Loaded(caller, compile: true, runtime);
        var target = new Loaded(callee, compile: true, runtime);
        var table = (TableAddr)c.Exports["t"];
        runtime.RuntimeStore[table].Elements[1] = new Value(ValType.FuncRef, target.Functions["f"].Value);
        for (int i = 0; i < 4; i++) Assert.Equal(6, c.Call("run", new Value(1))[0].Data.Int64);
        WasmEngine.Get(runtime).Release(target.Instance);
        var e = Assert.ThrowsAny<Exception>(() => c.Call("run", new Value(1)));
        Assert.Contains("released function", e.ToString());
    }
}

/// <summary>
/// What a module's own counts name is checked against the bytes it has before anything of that size is
/// made: every element of a vector, string or segment takes a byte or more. Locals, which are written as
/// (count, type) runs, are bounded in all as well as per function.
/// </summary>
public class ModuleSizeTests
{
    /// <summary>What parsing <paramref name="wasm"/> throws, and how much it allocated on the way.</summary>
    static (Exception? Error, long Allocated) Parse(byte[] wasm, bool lazy = true)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        Exception? error = Record.Exception(() => { BinaryModuleParser.ParseWasm(wasm, lazy); });
        return (error, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // 4 Mi elements: enough to see the allocation, too few to trouble the host.
    static readonly byte[] Many = [.. Uleb(4 << 20)];

    public static TheoryData<string> Counts => ["types", "parameters", "imports", "functions", "exports", "name", "data", "locals", "br_table"];

    static byte[] Claiming(string what) => what switch
    {
        "types" => Raw.Wasm(Raw.Sec(1, Many)),
        "parameters" => Raw.Wasm(Raw.Sec(1, [1, 0x60, .. Many])),
        "imports" => Raw.Wasm(Raw.Sec(2, Many)),
        "functions" => Raw.Wasm(Raw.Sec(1, [1, 0x60, 0, 0]), Raw.Sec(3, Many)),
        "exports" => Raw.Wasm(Raw.Sec(7, Many)),
        "name" => Raw.Wasm(Raw.Sec(7, [1, .. Many, 0x61])),
        "data" => Raw.Wasm(Raw.Sec(5, [1, 0, 1]), Raw.Sec(11, [1, 0x01, .. Many, 0x61])),
        "locals" => Raw.Wasm(Raw.Sec(1, [1, 0x60, 0, 0]), Raw.Sec(3, [1, 0]), Raw.Code([.. Many])),
        "br_table" => Raw.Wasm(Raw.Sec(1, [1, 0x60, 0, 0]), Raw.Sec(3, [1, 0]), Raw.Code([0x00, 0x41, 0x00, 0x0e, .. Many, 0x0b])),
        _ => throw new ArgumentException(what),
    };

    [Theory]
    [MemberData(nameof(Counts))]
    public void ACountPastTheBytesLeft_IsAFormatError_BeforeItIsAllocated(string what)
    {
        (Exception? error, long allocated) = Parse(Claiming(what), lazy: what != "br_table");
        Assert.IsType<FormatException>(error);
        Assert.True(allocated < 1 << 20, $"{what}: {allocated} bytes allocated");
    }

    /// <summary><paramref name="functions"/> functions of <paramref name="locals"/> i64 locals each: a few bytes a function.</summary>
    static byte[] WithLocals(int functions, int locals)
    {
        var body = new List<byte> { 0x01 };
        body.AddRange(Uleb(locals));
        body.AddRange([I64, 0x0b]);
        return Raw.Wasm(
            Raw.Sec(1, [1, 0x60, 0, 0]),
            Raw.Sec(3, [.. Uleb(functions), .. new byte[functions]]),
            Raw.Code([.. Enumerable.Repeat(body, functions)]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheLocalsOfAModule_AreBoundedInAll(bool lazy)
    {
        int per = (int)BinaryModuleParser.MaximumFunctionLocals;
        int most = (int)(BinaryModuleParser.MaximumModuleLocals / per);
        Assert.Null(Parse(WithLocals(16, per), lazy).Error);
        (Exception? error, _) = Parse(WithLocals(most + 1, per), lazy);
        Assert.IsType<FormatException>(error);
        Assert.Contains("locals", error!.Message);
    }

    [Fact]
    public void TheKernels_AreFarBelowTheBoundOnLocals()
    {
        foreach (KernelModule m in new[] { KernelModules.Bundled, KernelModules.Bundled.Smp! })
        {
            long locals = m.Decode().Funcs.Sum(f => (long)f.Locals.Length);
            Assert.True(locals * 8 < BinaryModuleParser.MaximumModuleLocals, $"{locals} locals");
        }
    }

    /// <summary>A block's module is the guest's: one that cannot be decoded, or that asks for more memory than there is, is a refused compile.</summary>
    [Fact]
    public void ABlockOfImpossibleCounts_IsARefusedCompile()
    {
        using var h = new JitHostTests.Host();
        Assert.Equal(-1, h.Compile(Claiming("types")));
        Assert.Equal(-1, h.Compile(Claiming("data")));
        Assert.Equal(2, h.Kernel.JitHost.Stats.Failed);
    }
}
