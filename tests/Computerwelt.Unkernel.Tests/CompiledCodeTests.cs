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
