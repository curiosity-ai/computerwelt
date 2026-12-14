using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Concurrency;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using static Computerwelt.Unkernel.Tests.WasmBuilder;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// The threads proposal in the engine: every atomic instruction against a model of it,
/// compiled and interpreted; atomicity across threads of separate runtimes sharing one
/// memory (the SMP kernel's shape); wait and notify; alignment and bounds traps.
/// </summary>
public class AtomicsTests
{
    static readonly (int Size, bool Wide)[] Shapes = [(4, false), (8, true), (1, false), (2, false), (1, true), (2, true), (4, true)];

    /// <summary>A module over an imported shared memory of one page: "aXX" runs atomic opcode 0xfe XX.</summary>
    internal static byte[] Module()
    {
        var b = new WasmBuilder().ImportMemory(3, 1, 1);
        for (int op = 0x10; op <= 0x4e; op++)
        {
            (int size, bool wide) = Shapes[op <= 0x16 ? op - 0x10 : op <= 0x1d ? op - 0x17 : (op - 0x1e) % 7];
            byte t = wide ? I64 : I32;
            byte[] ps = op <= 0x16 ? [I32] : op >= 0x48 ? [I32, t, t] : [I32, t];
            byte[] rs = op is >= 0x17 and <= 0x1d ? [] : [t];
            var code = new List<byte>();
            for (int i = 0; i < ps.Length; i++) code.AddRange([0x20, (byte)i]);
            code.AddRange([0xfe, (byte)op, (byte)Log2(size), 0x00]);
            b.Func($"a{op:x2}", ps, rs, code);
        }
        b.Func("notify", [I32, I32], [I32], [0x20, 0, 0x20, 1, 0xfe, 0x00, 0x02, 0x00]);
        b.Func("wait32", [I32, I32, I64], [I32], [0x20, 0, 0x20, 1, 0x20, 2, 0xfe, 0x01, 0x02, 0x00]);
        b.Func("wait64", [I32, I64, I64], [I32], [0x20, 0, 0x20, 1, 0x20, 2, 0xfe, 0x02, 0x03, 0x00]);
        b.Func("fence", [], [], [0xfe, 0x03, 0x00]);
        // count(p, n): n times i32.atomic.rmw.add p, 1.
        b.Func("count", [I32, I32], [], [0x03, 0x40, 0x20, 0, 0x41, 1, 0xfe, 0x1e, 0x02, 0x00, 0x1a, 0x20, 1, 0x41, 1, 0x6b, 0x22, 1, 0x0d, 0, 0x0b]);
        return b.Build();
    }

    static int Log2(int size) => size switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };

    /// <summary>One instance of <see cref="Module"/> in a runtime of its own.</summary>
    internal sealed class Instance
    {
        readonly WasmRuntime _runtime;
        readonly Dictionary<string, FuncAddr> _exports = [];
        public readonly MemoryInstance Memory;

        public Instance(byte[] wasm, bool compile, MemoryInstance? memory, IConcurrencyPolicy policy)
        {
            _runtime = new WasmRuntime(new RuntimeAttributes { ConcurrencyPolicy = policy });
            WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: compile);
            MemAddr mem = memory is null
                ? _runtime.AllocateMemory(new MemoryType(new Limits(AddrType.I32, 1, 1, shared: true)))
                : _runtime.AddMemory(memory);
            Memory = _runtime.RuntimeStore[mem];
            ModuleInstance instance = _runtime.InstantiateModule(module, [mem], new RuntimeOptions());
            WasmEngine? engine = compile ? WasmEngine.Get(_runtime) : null;
            engine?.Attach(instance, wasm);
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Value is not ExternalValue.Function f) continue;
                _exports[e.Name] = f.Address;
                if (engine is not null) Assert.True(engine.CompileNow(f.Address), e.Name);
            }
        }

        public Value[] Call(string name, params Value[] args) => _runtime.Invoke(_exports[name], args);
    }

    static ulong Mask(int size) => size == 8 ? ulong.MaxValue : (1UL << (size * 8)) - 1;

    static ulong ReadCell(byte[] m, int a, int size)
    {
        ulong v = 0;
        for (int i = size - 1; i >= 0; i--) v = v << 8 | m[a + i];
        return v;
    }

    static ulong Result(Value v, bool wide) => wide ? (ulong)v.Data.Int64 : (uint)v.Data.Int32;

    static Value Arg(ulong v, bool wide) => wide ? new Value((long)v) : new Value((int)(uint)v);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryAtomicOpcode_MatchesTheModel(bool compile)
    {
        var m = new Instance(Module(), compile, null, new HostDefinedPolicy());
        var rng = new Random(7);
        byte[] data = m.Memory.Data;
        for (int op = 0x10; op <= 0x4e; op++)
        {
            (int size, bool wide) = Shapes[op <= 0x16 ? op - 0x10 : op <= 0x1d ? op - 0x17 : (op - 0x1e) % 7];
            for (int round = 0; round < 8; round++)
            {
                int a = 64 + 8 * rng.Next(16) + size * rng.Next(8 / size);
                rng.NextBytes(data.AsSpan(64, 256));
                ulong old = ReadCell(data, a, size);
                ulong v = (ulong)rng.NextInt64() ^ ((ulong)rng.Next() << 63);
                ulong e = round % 2 == 0 ? old : (ulong)rng.NextInt64();
                ulong mask = Mask(size);
                byte before = data[a + size < data.Length ? a + size : a - 1];
                Value[] r;
                ulong cell;
                if (op <= 0x16)
                {
                    r = m.Call($"a{op:x2}", new Value(a));
                    Assert.Equal(old, Result(r[0], wide));
                    continue;
                }
                if (op <= 0x1d)
                {
                    m.Call($"a{op:x2}", new Value(a), Arg(v, wide));
                    Assert.Equal(v & mask, ReadCell(data, a, size));
                    continue;
                }
                int group = (op - 0x1e) / 7;
                r = group == 6
                    ? m.Call($"a{op:x2}", new Value(a), Arg(e, wide), Arg(v, wide))
                    : m.Call($"a{op:x2}", new Value(a), Arg(v, wide));
                cell = group switch
                {
                    0 => old + v,
                    1 => old - v,
                    2 => old & v,
                    3 => old | v,
                    4 => old ^ v,
                    5 => v,
                    _ => (e & mask) == old ? v : old,
                } & mask;
                Assert.True(old == Result(r[0], wide), $"opcode 0x{op:x2}: old {old:x}, got {Result(r[0], wide):x}");
                Assert.True(cell == ReadCell(data, a, size), $"opcode 0x{op:x2}: cell {cell:x}, got {ReadCell(data, a, size):x}");
                Assert.Equal(before, data[a + size < data.Length ? a + size : a - 1]);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnalignedAndOutOfBoundsAccesses_Trap(bool compile)
    {
        var m = new Instance(Module(), compile, null, new HostDefinedPolicy());
        Assert.ThrowsAny<TrapException>(() => m.Call("a1f", new Value(4), new Value(1L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("a1e", new Value(2), new Value(1)));
        Assert.ThrowsAny<TrapException>(() => m.Call("a10", new Value(65536)));
        Assert.ThrowsAny<TrapException>(() => m.Call("a11", new Value(65536 - 4)));
        Assert.ThrowsAny<TrapException>(() => m.Call("wait32", new Value(6), new Value(0), new Value(0L)));
        // A byte is always aligned.
        Assert.Equal(0, m.Call("a12", new Value(65535))[0].Data.Int32);
    }

    [Fact]
    public void AtomicAdds_FromThreadsOfSeparateRuntimes_AreNotLost()
    {
        const int Threads = 4, Each = 200_000;
        byte[] wasm = Module();
        var policy = new HostDefinedPolicy();
        var first = new Instance(wasm, true, null, policy);
        var instances = new Instance[Threads];
        instances[0] = first;
        for (int i = 1; i < Threads; i++) instances[i] = new Instance(wasm, true, first.Memory, policy);
        using var go = new Barrier(Threads);
        var threads = new Thread[Threads];
        for (int i = 0; i < Threads; i++)
        {
            Instance inst = instances[i];
            threads[i] = new Thread(() =>
            {
                go.SignalAndWait();
                inst.Call("count", new Value(128), new Value(Each));
            });
            threads[i].Start();
        }
        foreach (Thread t in threads) t.Join();
        Assert.Equal(Threads * Each, BitConverter.ToInt32(first.Memory.Data, 128));
    }

    [Fact]
    public void Wait_EndsOnNotifyFromAnotherRuntime_AndOnTimeoutOrInequality()
    {
        byte[] wasm = Module();
        var policy = new HostDefinedPolicy();
        var waiter = new Instance(wasm, true, null, policy);
        var waker = new Instance(wasm, true, waiter.Memory, policy);
        Assert.Equal(2, waiter.Call("wait32", new Value(256), new Value(5), new Value(-1L))[0].Data.Int32);
        Assert.Equal(1, waiter.Call("wait32", new Value(256), new Value(0), new Value(1_000_000L))[0].Data.Int32);
        Assert.Equal(1, waiter.Call("wait64", new Value(264), new Value(0L), new Value(1_000_000L))[0].Data.Int32);
        int result = -1;
        var t = new Thread(() => result = waiter.Call("wait32", new Value(256), new Value(0), new Value(-1L))[0].Data.Int32);
        t.Start();
        int woken = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Only notify until the waiter is woken: storing the new value first raced a waiter thread
        // that started late (it saw 1, returned "not equal", and no notify could wake it).
        while (woken == 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            woken = waker.Call("notify", new Value(256), new Value(1))[0].Data.Int32;
            if (woken == 0) Thread.Sleep(1);
        }
        waker.Call("a17", new Value(256), new Value(1));
        Assert.True(t.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, woken);
        Assert.Equal(0, result);
        waker.Call("fence");
    }
}

/// <summary>memory64 and table64: 64-bit addresses and table indices, compiled and interpreted.</summary>
public class Memory64Tests
{
    static byte[] Module()
    {
        var b = new WasmBuilder().Memory(5, 2, 2);
        // load(p: i64) -> i64, store(p: i64, v: i64), size() -> i64 pages, grow(n: i64) -> i64.
        b.Func("load", [I64], [I64], [0x20, 0, 0x29, 0x03, 0x00]);
        b.Func("store", [I64, I64], [], [0x20, 0, 0x20, 1, 0x37, 0x03, 0x00]);
        b.Func("load8", [I64], [I32], [0x20, 0, 0x2d, 0x00, 0x08]);
        b.Func("size", [], [I64], [0x3f, 0x00]);
        int f42 = b.Func(null, [], [I32], [0x41, 42]);
        int f7 = b.Func(null, [], [I32], [0x41, 7]);
        b.Table(5, f42, f7);
        // call(i: i64) -> i32: call_indirect (type () -> i32) through the table64.
        int type = b.Type([], [I32]);
        b.Func("call", [I64], [I32], [0x20, 0, 0x11, (byte)type, 0x00]);
        return b.Build();
    }

    static byte[] SharedModule()
    {
        var b = new WasmBuilder().Memory(7, 1, 1);
        // add(p: i64, v: i64) -> i64: i64.atomic.rmw.add on a shared memory64.
        b.Func("add", [I64, I64], [I64], [0x20, 0, 0x20, 1, 0xfe, 0x1f, 0x03, 0x00]);
        b.Func("cmpxchg", [I64, I32, I32], [I32], [0x20, 0, 0x20, 1, 0x20, 2, 0xfe, 0x48, 0x02, 0x00]);
        return b.Build();
    }

    sealed class Instance
    {
        readonly WasmRuntime _runtime = new();
        readonly Dictionary<string, FuncAddr> _exports = [];

        public Instance(byte[] wasm, bool compile)
        {
            WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: compile);
            ModuleInstance instance = _runtime.InstantiateModule(module, [], new RuntimeOptions());
            WasmEngine? engine = compile ? WasmEngine.Get(_runtime) : null;
            engine?.Attach(instance, wasm);
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Value is not ExternalValue.Function f) continue;
                _exports[e.Name] = f.Address;
                if (engine is not null) Assert.True(engine.CompileNow(f.Address), e.Name);
            }
        }

        public Value Call(string name, params Value[] args)
        {
            Value[] r = _runtime.Invoke(_exports[name], args);
            return r.Length > 0 ? r[0] : default;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LoadsAndStores_Take64BitAddresses(bool compile)
    {
        var m = new Instance(Module(), compile);
        Assert.Equal(2, m.Call("size").Data.Int64);
        m.Call("store", new Value(131064L), new Value(0x0102030405060708L));
        Assert.Equal(0x0102030405060708L, m.Call("load", new Value(131064L)).Data.Int64);
        Assert.Equal(0x04, m.Call("load8", new Value(131064L - 4)).Data.Int32);
        Assert.ThrowsAny<TrapException>(() => m.Call("load", new Value(131065L)));
        // An address above 4 GiB is not wrapped to 32 bits.
        Assert.ThrowsAny<TrapException>(() => m.Call("load", new Value(0x1_0000_0000L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("load", new Value(-8L)));
        // load8 has offset 8: the sum may not wrap around 2^64.
        Assert.ThrowsAny<TrapException>(() => m.Call("load8", new Value(-4L)));
    }

    // Runs of accesses from one i64 local, whose bounds checks the IL compiler folds into the first.
    static byte[] RunsModule()
    {
        var b = new WasmBuilder().Memory(5, 1, 1);
        // sum(p): load p+0 + load p+8 + load p+16
        b.Func("sum", [I64], [I64], [0x20, 0, 0x29, 0x03, 0x00, 0x20, 0, 0x29, 0x03, 0x08, 0x7c, 0x20, 0, 0x29, 0x03, 0x10, 0x7c]);
        // storeThenLoad(p): store 7 at p+0; load p+4096
        b.Func("storeThenLoad", [I64], [I64], [0x20, 0, 0x42, 0x07, 0x37, 0x03, 0x00, 0x20, 0, 0x29, 0x03, 0x80, 0x20]);
        // dominated(p): load p+64; store 3 at p+0; + load p+56
        b.Func("dominated", [I64], [I64], [0x20, 0, 0x29, 0x03, 0x40, 0x20, 0, 0x42, 0x03, 0x37, 0x03, 0x00, 0x20, 0, 0x29, 0x03, 0x38, 0x7c]);
        b.Func("read", [I64], [I64], [0x20, 0, 0x29, 0x03, 0x00]);
        return b.Build();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunsOfAccessesFromOneBase_TrapWhereTheyWould(bool compile)
    {
        const long size = 65536;
        var m = new Instance(RunsModule(), compile);
        Assert.Equal(0, m.Call("sum", new Value(size - 24)).Data.Int64);
        Assert.ThrowsAny<TrapException>(() => m.Call("sum", new Value(size - 23)));
        // The run's extent may not wrap around 2^64.
        Assert.ThrowsAny<TrapException>(() => m.Call("sum", new Value(-16L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("sum", new Value(long.MaxValue)));
        Assert.ThrowsAny<TrapException>(() => m.Call("storeThenLoad", new Value(size - 8)));
        Assert.Equal(7, m.Call("read", new Value(size - 8)).Data.Int64);
        m = new Instance(RunsModule(), compile);
        Assert.Equal(0, m.Call("dominated", new Value(size - 72)).Data.Int64);
        Assert.Equal(3, m.Call("read", new Value(size - 72)).Data.Int64);
        Assert.ThrowsAny<TrapException>(() => m.Call("dominated", new Value(size - 71)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEmptyMemory64_TrapsEveryAccess(bool compile)
    {
        var b = new WasmBuilder().Memory(5, 0, 0);
        b.Func("load", [I64], [I64], [0x20, 0, 0x29, 0x03, 0x00]);
        b.Func("load8", [I64], [I32], [0x20, 0, 0x2d, 0x00, 0x00]);
        var m = new Instance(b.Build(), compile);
        Assert.ThrowsAny<TrapException>(() => m.Call("load", new Value(0L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("load8", new Value(0L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("load8", new Value(-1L)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CallIndirect_TakesA64BitIndex(bool compile)
    {
        var m = new Instance(Module(), compile);
        Assert.Equal(42, m.Call("call", new Value(0L)).Data.Int32);
        Assert.Equal(7, m.Call("call", new Value(1L)).Data.Int32);
        Assert.ThrowsAny<TrapException>(() => m.Call("call", new Value(2L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("call", new Value(0x1_0000_0000L)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Atomics_OnASharedMemory64(bool compile)
    {
        var m = new Instance(SharedModule(), compile);
        Assert.Equal(0, m.Call("add", new Value(8L), new Value(5L)).Data.Int64);
        Assert.Equal(5, m.Call("add", new Value(8L), new Value(1L)).Data.Int64);
        Assert.Equal(6, m.Call("cmpxchg", new Value(8L), new Value(6), new Value(9)).Data.Int32);
        Assert.Equal(9, m.Call("add", new Value(8L), new Value(0L)).Data.Int64);
        Assert.ThrowsAny<TrapException>(() => m.Call("add", new Value(0x1_0000_0008L), new Value(1L)));
        Assert.ThrowsAny<TrapException>(() => m.Call("add", new Value(65536L), new Value(1L)));
    }
}
