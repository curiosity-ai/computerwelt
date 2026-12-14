using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// Atomics at effective addresses of 2 GiB and more (a memory that large): the wait policies and
/// the interpreter's atomic and SIMD paths took the address as an int, which a memory past 2 GiB
/// turned into an address before the memory. They must see the bytes at the address they were given.
/// </summary>
public class HighAddressAtomicsTests
{
    const long Pages = 40960; // 2.5 GiB
    const long High = 0x9000_0000; // 2.25 GiB

    // store(a, v) = i32.store (a, v); wait(a, e) = memory.atomic.wait32 (a, e, timeout 0);
    // rmw(a, v) = i32.atomic.rmw.add (a, v) (returns the old value)
    static byte[] Module()
    {
        var b = new WasmBuilder().ImportMemory(0x03, Pages, Pages);
        byte[] i32 = [WasmBuilder.I32], two = [WasmBuilder.I32, WasmBuilder.I32];
        b.Func("store", two, i32, [0x20, 0x00, 0x20, 0x01, 0x36, 0x02, 0x00, 0x41, 0x00]);
        b.Func("wait", two, i32, [0x20, 0x00, 0x20, 0x01, 0x42, 0x00, 0xfe, 0x01, 0x02, 0x00]);
        b.Func("rmw", two, i32, [0x20, 0x00, 0x20, 0x01, 0xfe, 0x1e, 0x02, 0x00]);
        return b.Build();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Atomics_at_two_GiB_and_above_see_their_own_bytes(bool compiled)
    {
        if (!OperatingSystem.IsLinux()) return; // the 2.5 GiB memory is reserved, not committed, only here
        byte[] wasm = Module();
        var runtime = new WasmRuntime();
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, Pages, Pages, shared: true));
        var mem = new MemoryInstance(type, MappedMemory.CreateAnonymous(Pages * 65536, hugePages: false));
        MemAddr memAddr = runtime.AddMemory(mem);
        ModuleInstance instance = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: compiled), [memAddr], new RuntimeOptions());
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
        string Call(string name, long a, int v)
        {
            try { return runtime.Invoke(fns[name], [new Value((int)a), new Value(v)])[0].Data.Int32.ToString(); }
            catch (TrapException t) { return "trap: " + t.Message.Split(':')[0]; }
        }

        // The same bytes at a low address and at a high one answer the same.
        Call("store", 64, 1234);
        Call("store", High, 1234);
        Assert.Equal(Call("wait", 64, 1234), Call("wait", High, 1234));
        Assert.Equal(Call("wait", 64, 99), Call("wait", High, 99));
        Assert.NotEqual(Call("wait", High, 1234), Call("wait", High, 99));
        // A read-modify-write at the high address returns its own old value and updates its own cell.
        Assert.Equal("1234", Call("rmw", High, 1));
        Assert.Equal("1235", Call("rmw", High, 0));
        Assert.Equal("1234", Call("rmw", 64, 0));
    }
}
