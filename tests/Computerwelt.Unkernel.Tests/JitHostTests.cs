using System.Reflection;
using System.Runtime;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using static Computerwelt.Unkernel.Tests.WasmBuilder;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// kwemu's compiled blocks are modules the guest can write: the host compiles one without running
/// any of it, off the kernel's own threads, and refuses a malformed one without taking anything of
/// the size it names.
/// </summary>
public class JitHostTests
{
    const int Marker = 0x100, At = 0x8000, Slot = 1;

    /// <summary>A kernel that never boots, whose "kernel module" only exports a function table, with the JIT host attached to it.</summary>
    internal sealed class Host : IDisposable
    {
        public readonly Kernel Kernel;
        public readonly GuestMemory Memory;
        public readonly MappedMemory Mapping = MappedMemory.Create(16 * 65536);
        public readonly WasmRuntime Runtime = new();
        public readonly TableInstance Table;
        public readonly MemAddr Address;
        readonly HostImports _imports = new();

        public Host(byte elementType = 0x70)
        {
            Kernel = new Kernel(new KernelOptions { Log = _ => { } });
            var memory = new MemoryInstance(new MemoryType(new Limits(AddrType.I64, 16, 16)), Mapping);
            Memory = new GuestMemory(memory);
            typeof(Kernel).GetProperty("Memory", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Kernel, Memory);
            Address = Runtime.AddMemory(memory);
            // (table (export "__indirect_function_table") 2 funcref): both slots a stub.
            var stub = new List<byte> { 0x00, 0x42, 0x07, 0x0b };
            List<byte> elements = elementType == 0x70 ? Raw.Sec(9, [1, 0x00, 0x41, 0x00, 0x0b, 0x02, 0x00, 0x00]) : [];
            byte[] module = Raw.Wasm(
                Raw.Sec(1, [1, 0x60, 0x04, I64, I64, I64, I64, 0x01, I64]),
                Raw.Sec(3, [1, 0x00]),
                Raw.Sec(4, [1, elementType, 0x00, 0x02]),
                Raw.Sec(7, Raw.Vec(Raw.Export("__indirect_function_table", 1, 0))),
                elements,
                Raw.Code(stub));
            ModuleInstance instance = Runtime.InstantiateModule(BinaryModuleParser.ParseWasm(module, lazyFunctionBodies: false), [], new RuntimeOptions());
            var table = (ExternalValue.Table)instance.Exports.Single().Value;
            Table = Runtime.RuntimeStore[table.Address];
            Kernel.JitHost.Attach(Runtime, instance, Address, new JitCodeCache());
            Kernel.JitHost.Register(_imports);
        }

        public int Compile(byte[] module, int flags = 1)
        {
            module.CopyTo(Memory.Span(At, module.Length));
            var r = new Value[1];
            _imports.Get("unkernel", "kw_host_jit_compile")([new Value((long)At), new Value((long)module.Length), new Value(Slot), new Value(flags)], r);
            return r[0].Data.Int32;
        }

        public async Task Compiled()
        {
            for (int i = 0; i < 3000 && Interlocked.Read(ref Kernel.JitHost.Stats.Background) == 0; i++) await Task.Delay(10);
            Assert.Equal(1, Interlocked.Read(ref Kernel.JitHost.Stats.Background));
        }

        public FuncAddr Installed => new((int)Table.Elements[Slot].Data.Ptr);

        public void Dispose()
        {
            Kernel.Dispose();
            Mapping.Dispose();
        }
    }

    /// <summary>f(x, cpu, irqp, jl): counts its calls at Marker, whatever cpu is, and returns x + 1.</summary>
    static byte[] Counting()
    {
        var b = new WasmBuilder().ImportMemory(5, 1, 16);
        b.Func("f", [I64, I64, I64, I64], [I64],
        [
            0x42, .. Sleb(Marker), 0x42, .. Sleb(Marker), 0x28, 0x02, 0x00, 0x41, 0x01, 0x6a, 0x36, 0x02, 0x00,
            0x20, 0x00, 0x42, 0x01, 0x7c,
        ]);
        return b.Build();
    }

    /// <summary>
    /// A block's f is the guest's: nothing says it returns at once when cpu is 0. Compiling it ahead must
    /// not call it (here it only counts; one that did not return held every kernel's compiles).
    /// </summary>
    [Fact]
    public async Task ABackgroundCompile_RunsNoneOfTheBlock()
    {
        using var h = new Host();
        Assert.True(h.Compile(Counting()) >= 0);
        await h.Compiled();
        Assert.Equal(0u, h.Memory.U32(Marker));

        // It was compiled all the same: the call that comes first computes, and has nothing left to JIT.
        WasmCode code = WasmEngine.Get(h.Runtime).FindCode(h.Installed)!;
        Assert.Equal(WasmCodeState.Compiled, code.State);
        var f = (Func<long, long, long, long, long>)code.Entry;
        long before = JitInfo.GetCompiledMethodCount(currentThread: true);
        long result = f(41, 0, 0, 0);
        long after = JitInfo.GetCompiledMethodCount(currentThread: true);
        Assert.Equal(42, result);
        Assert.Equal(1u, h.Memory.U32(Marker));
        Assert.Equal(0, after - before);
    }

    /// <summary>Blocks are installed as function references: a table of anything else is not taken for the kernel's.</summary>
    [Fact]
    public void ATableOfAnotherType_IsNotUsed()
    {
        using var h = new Host(elementType: 0x6f);
        Value before = h.Table.Elements[Slot] = new Value(ValType.ExternRef, 7);
        Assert.Equal(-1, h.Compile(Counting()));
        Assert.Equal(before, h.Table.Elements[Slot]);
    }

    /// <summary>A block still queued when its kernel exits is dropped: its memory is unmapped, and nothing will call it.</summary>
    [Fact]
    public async Task ABlockOfAnExitedKernel_IsNotCompiled()
    {
        using var h = new Host();
        byte[] wasm = Counting();
        ModuleInstance instance = h.Runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [h.Address], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(h.Runtime);
        engine.Attach(instance, wasm);
        FuncAddr f = ((ExternalValue.Function)instance.Exports.Single().Value).Address;
        h.Mapping.Dispose();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<long, long, long, long, long> placeholder = static (_, _, _, jl) => jl;
        Assert.True(engine.CompileInBackground(f, placeholder, done.SetResult));
        Assert.True(await done.Task.WaitAsync(TimeSpan.FromMinutes(1)));
        Assert.Equal(WasmCodeState.Lazy, engine.FindCode(f)!.State);
        Assert.Same(placeholder, engine.FindCode(f)!.Entry);
    }
}
