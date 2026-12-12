using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using static Computerwelt.Unkernel.Tests.WasmBuilder;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// Span host functions (<see cref="HostFunction.SpanHostFunc"/>): their arguments and
/// results are slices of the calling thread's scratch, in the interpreter and from
/// compiled code alike. Calls nest (a host function re-entering wasm), a slice is
/// released however the call ends, and a call allocates nothing.
/// </summary>
public class HostCallTests
{
    /// <summary>
    /// down(n) = h(n) + 1, where h(n) = down(n - 1) + n (0 at 0), so down(n) = 1 + n(n+1)/2 + n.
    /// sum(n) calls add(i, (i64)i) for i in 0..n-1 and sums the results.
    /// pair(x) returns h2(x): (x + 1, (i64)x * 2), both results of a host function.
    /// </summary>
    sealed class Harness
    {
        public readonly WasmRuntime Runtime = new();
        public readonly Dictionary<string, FuncAddr> Exports = [];
        public long AddCalls;

        public Harness(bool compiled)
        {
            var b = new WasmBuilder();
            int h = b.ImportFunc("env", "h", [I32], [I32]);
            int add = b.ImportFunc("env", "add", [I32, I64], [I32]);
            int h2 = b.ImportFunc("env", "h2", [I32], [I32, I64]);
            b.Func("down", [I32], [I32], [0x20, 0, 0x10, (byte)h, 0x41, 1, 0x6a]);
            b.Func("sum", [I32], [I32], [0x02, 0x40, 0x03, 0x40, 0x20, 1, 0x20, 0, 0x4e, 0x0d, 1,
                0x20, 2, 0x20, 1, 0x20, 1, 0xac, 0x10, (byte)add, 0x6a, 0x21, 2,
                0x20, 1, 0x41, 1, 0x6a, 0x21, 1, 0x0c, 0, 0x0b, 0x0b, 0x20, 2], (2, I32));
            b.Func("pair", [I32], [I32, I64], [0x20, 0, 0x10, (byte)h2]);
            byte[] wasm = b.Build();

            FuncAddr hAddr = Runtime.AllocateSpanHostFunction("env", "h",
                new FunctionType(new ResultType([ValType.I32]), new ResultType([ValType.I32])), (_, a, r) =>
                {
                    int n = a[0].Data.Int32;
                    if (n < 0) throw new InvalidOperationException("negative");
                    if (n == 0) { r[0] = new Value(0); return; }
                    int inner = Runtime.Invoke(Exports["down"], [new Value(n - 1)])[0].Data.Int32;
                    // The argument is read after the nested call: its slice was not reused.
                    r[0] = new Value(inner + a[0].Data.Int32);
                });
            FuncAddr addAddr = Runtime.AllocateSpanHostFunction("env", "add",
                new FunctionType(new ResultType([ValType.I32, ValType.I64]), new ResultType([ValType.I32])), (_, a, r) =>
                {
                    AddCalls++;
                    r[0] = new Value(a[0].Data.Int32 + (int)a[1].Data.Int64);
                });
            FuncAddr h2Addr = Runtime.AllocateSpanHostFunction("env", "h2",
                new FunctionType(new ResultType([ValType.I32]), new ResultType([ValType.I32, ValType.I64])), (_, a, r) =>
                {
                    Assert.Equal(1, a.Length);
                    Assert.Equal(2, r.Length);
                    r[0] = new Value(a[0].Data.Int32 + 1);
                    r[1] = new Value(a[0].Data.Int32 * 2L);
                });

            WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
            ModuleInstance instance = Runtime.InstantiateModule(module, [hAddr, addAddr, h2Addr], new RuntimeOptions());
            WasmEngine? engine = compiled ? WasmEngine.Get(Runtime) : null;
            engine?.Attach(instance, wasm);
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Value is not ExternalValue.Function f) continue;
                Exports[e.Name] = f.Address;
                if (engine is not null) Assert.True(engine.CompileNow(f.Address), e.Name);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Arguments_AndResults_CrossTheBoundary(bool compiled)
    {
        var w = new Harness(compiled);
        Assert.Equal(0 + 2 + 4 + 6 + 8, w.Runtime.Invoke(w.Exports["sum"], [new Value(5)])[0].Data.Int32);
        Assert.Equal(5, w.AddCalls);
        Value[] pair = w.Runtime.Invoke(w.Exports["pair"], [new Value(20)]);
        Assert.Equal(21, pair[0].Data.Int32);
        Assert.Equal(40L, pair[1].Data.Int64);
        Assert.Equal(0, w.Runtime.ExecContext.HostScratch.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedCalls_KeepTheirOwnSlices_AcrossAGrowingBuffer(bool compiled)
    {
        var w = new Harness(compiled);
        // 60 nested host calls: the scratch (16 values to start) grows under them.
        const int n = 60;
        Assert.Equal(1 + n * (n + 1) / 2 + n, w.Runtime.Invoke(w.Exports["down"], [new Value(n)])[0].Data.Int32);
        Assert.Equal(0, w.Runtime.ExecContext.HostScratch.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AThrowingHostFunction_ReleasesItsSlice(bool compiled)
    {
        var w = new Harness(compiled);
        Assert.ThrowsAny<Exception>(() => w.Runtime.Invoke(w.Exports["down"], [new Value(-1)]));
        Assert.Equal(0, w.Runtime.ExecContext.HostScratch.Height);
        Assert.Equal(1 + 3 + 2, w.Runtime.Invoke(w.Exports["down"], [new Value(2)])[0].Data.Int32);
        Assert.Equal(0, w.Runtime.ExecContext.HostScratch.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHostCall_AllocatesNothing(bool compiled)
    {
        var w = new Harness(compiled);
        FuncAddr sum = w.Exports["sum"];
        Value[] args = [new Value(1000)];
        Span<Value> result = new Value[1];
        for (int i = 0; i < 50; i++) w.Runtime.Invoke(sum, args, result);
        long before = GC.GetAllocatedBytesForCurrentThread();
        w.Runtime.Invoke(sum, args, result);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(999 * 1000, result[0].Data.Int32);
        // A thousand host calls (they allocated two arrays each, 144 bytes); the invocation itself, none.
        Assert.True(allocated < 1000, $"{allocated} bytes allocated by an invocation of 1000 host calls");
    }

    [Fact]
    public void InvokeWithResultSpan_ChecksItsLength()
    {
        var w = new Harness(compiled: false);
        Value[] two = new Value[2];
        w.Runtime.Invoke(w.Exports["pair"], [new Value(3)], two);
        Assert.Equal(4, two[0].Data.Int32);
        Assert.Equal(6L, two[1].Data.Int64);
        Assert.Throws<ArgumentException>(() => w.Runtime.Invoke(w.Exports["pair"], [new Value(3)], new Value[1]));
    }

    [Fact]
    public void ACachedInvoker_ServesEveryCall()
    {
        var w = new Harness(compiled: true);
        Func<int, int> down = w.Runtime.CreateInvokerFunc<int, int>(w.Exports["down"]);
        for (int n = 0; n < 5; n++) Assert.Equal(1 + n * (n + 1) / 2 + n, down(n));
    }
}
