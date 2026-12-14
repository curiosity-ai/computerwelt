using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Runtime.Exceptions;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// Functions that call nothing but in tail position keep no frame (LiftoffCompiler.Frameless):
/// what reads the frames still finds them where they would be. A trap reports the function it
/// happened in above its caller, an interrupt served in one of its loops sees it on top, and the
/// frame count is the caller's again afterwards.
/// </summary>
public class FramelessTests
{
    const byte I32 = WasmBuilder.I32;

    sealed class Module
    {
        public readonly WasmRuntime Runtime = new();
        public readonly WasmEngine Engine;
        public readonly Dictionary<string, FuncAddr> Exports = [];
        public readonly int Leaf, Spin, Outer, Tail;

        public Module()
        {
            var b = new WasmBuilder().Memory(0, 1, 0);
            // leaf(p) = load p
            Leaf = b.Func("leaf", [I32], [I32], [0x20, 0x00, 0x28, 0x02, 0x00]);
            // spin(n): loop { n = n - 1; br_if n } ; n
            Spin = b.Func("spin", [I32], [I32],
                [0x03, 0x40, 0x20, 0x00, 0x41, 0x01, 0x6b, 0x22, 0x00, 0x0d, 0x00, 0x0b, 0x20, 0x00]);
            // outer(p) = leaf(p) + 1
            Outer = b.Func("outer", [I32], [I32], [0x20, 0x00, 0x10, (byte)Leaf, 0x41, 0x01, 0x6a]);
            // tail(p) = return_call leaf(p)
            Tail = b.Func("tail", [I32], [I32], [0x20, 0x00, 0x12, (byte)Leaf]);
            byte[] wasm = b.Build();
            WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
            ModuleInstance instance = Runtime.InstantiateModule(module, [], new RuntimeOptions());
            Engine = WasmEngine.Get(Runtime);
            Engine.Attach(instance, wasm);
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Value is not ExternalValue.Function f) continue;
                Exports[e.Name] = f.Address;
                Assert.True(Engine.CompileNow(f.Address), e.Name);
            }
        }

        public WasmCode Code(string name) => Engine.FindCode(Exports[name])!;

        public uint[] TrapFrames(string name, int arg)
        {
            var e = Assert.ThrowsAny<TrapException>(() => Runtime.Invoke(Exports[name], [new Value(arg)]));
            Assert.NotNull(e.WasmFrames);
            return [.. e.WasmFrames!.Select(f => f.FuncAddr)];
        }
    }

    [Fact]
    public void Only_functions_that_call_nothing_but_in_tail_position_go_without_a_frame()
    {
        var m = new Module();
        Assert.True(m.Code("leaf").Frameless, "leaf");
        Assert.True(m.Code("spin").Frameless, "spin");
        // tail has leaf inlined (a frame of an inlined callee is recorded by its caller's code):
        // whatever it inlined could call, so it keeps its frame.
        Assert.False(m.Code("tail").Frameless);
        Assert.False(m.Code("outer").Frameless);
        Assert.Equal(1, m.Runtime.Invoke(m.Exports["outer"], [new Value(65536 - 4)])[0].Data.Int32);
    }

    [Fact]
    public void A_trap_in_a_frameless_callee_reports_it_above_its_caller()
    {
        var m = new Module();
        uint leaf = (uint)m.Exports["leaf"].Value, outer = (uint)m.Exports["outer"].Value;
        Assert.Equal([leaf, outer], m.TrapFrames("outer", 65536 - 3));
        Assert.Equal([leaf], m.TrapFrames("leaf", 65536));
        // The tail call replaced the frame of its caller.
        Assert.Equal([leaf], m.TrapFrames("tail", 65536));
        // The frames are as they were: the next calls see none left behind.
        Assert.Equal(1, m.Runtime.Invoke(m.Exports["outer"], [new Value(0)])[0].Data.Int32);
        Assert.Equal([leaf, outer], m.TrapFrames("outer", 65536));
    }

    [Fact]
    public void An_interrupt_in_a_frameless_loop_sees_it_on_top_and_leaves_the_frames_as_they_were()
    {
        var m = new Module();
        CompiledFrames frames = m.Code("spin").Instance!.Frames;
        int served = 0, depth = -1, top = -1;
        int before = frames.Sp;
        m.Engine.StackGuard.OnInterrupt = () =>
        {
            served++;
            depth = frames.Sp;
            top = frames.Func[frames.Sp - 1];
        };
        m.Engine.StackGuard.RequestInterrupt();
        Assert.Equal(0, m.Runtime.Invoke(m.Exports["spin"], [new Value(1000)])[0].Data.Int32);
        Assert.Equal(1, served);
        Assert.Equal(before + 1, depth);
        Assert.Equal((int)m.Exports["spin"].Value, top);
        Assert.Equal(before, frames.Sp);
    }
}

/// <summary>
/// WasmInstanceData.ActiveFrames: a prologue takes the instance's active frames only when its own
/// frame lies on their thread's stack. Another thread running the same code finds its own frames,
/// and its own stack limit still turns deep recursion into an error rather than a native overflow.
/// </summary>
public class ActiveFramesTests
{
    // r(n) = n == 0 ? 0 : r(n - 1) + 1
    static readonly byte[] Wasm =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f, 0x03, 0x02, 0x01, 0x00, 0x07, 0x05, 0x01,
        0x01, 0x72, 0x00, 0x00, 0x0a, 0x17, 0x01, 0x15, 0x00, 0x20, 0x00, 0x45, 0x04, 0x7f, 0x41, 0x00, 0x05, 0x20, 0x00, 0x41, 0x01, 0x6b, 0x10,
        0x00, 0x41, 0x01, 0x6a, 0x0b, 0x0b,
    ];

    [Fact]
    public void The_native_stack_range_holds_the_calling_threads_frames()
    {
        static bool Holds() => Wacs.Core.Runtime.NativeStack.HoldsCurrentFrame();
        Assert.True(Holds() || !OperatingSystem.IsLinux());
        bool other = false;
        var t = new Thread(() => other = Holds(), 256 * 1024);
        t.Start();
        t.Join();
        Assert.True(other || !OperatingSystem.IsLinux());
    }

    [Fact]
    public void Another_thread_uses_its_own_frames_and_its_own_stack_limit()
    {
        var runtime = new WasmRuntime();
        WasmModule module = BinaryModuleParser.ParseWasm(Wasm, lazyFunctionBodies: true);
        ModuleInstance instance = runtime.InstantiateModule(module, [], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, Wasm);
        FuncAddr r = default;
        foreach (ExportInstance e in instance.Exports)
            if (e.Value is ExternalValue.Function f) r = f.Address;
        Assert.True(engine.CompileNow(r));
        var data = (WasmInstanceData)instance.Compiler!;
        // This thread declares it runs the instance, and uses it.
        data.EnterThread();
        CompiledFrames mine = data.ActiveFrames!;
        Assert.Equal(100, runtime.Invoke(r, [new Value(100)])[0].Data.Int32);
        int sp = mine.Sp;

        // A thread with a small stack runs the same code while the active frames are this thread's.
        Exception? error = null;
        int shallow = -1;
        var thread = new Thread(() =>
        {
            shallow = runtime.Invoke(r, [new Value(100)])[0].Data.Int32;
            try { runtime.Invoke(r, [new Value(1_000_000)]); }
            catch (Exception e) { error = e; }
        }, 256 * 1024);
        thread.Start();
        thread.Join();
        Assert.Equal(100, shallow);
        Assert.NotNull(error);
        Assert.Contains("stack", error!.Message, StringComparison.OrdinalIgnoreCase);
        // Nothing the other thread did touched this thread's frames.
        Assert.Same(mine, data.ActiveFrames);
        Assert.Equal(sp, mine.Sp);
        Assert.Equal(100, runtime.Invoke(r, [new Value(100)])[0].Data.Int32);
    }
}

/// <summary>
/// A function's frame is bounded by its IL locals, the operand stack's slots included, not by its
/// wasm locals alone (LiftoffCompiler.CheckFrame): one local and a deep expression make a large frame,
/// which must keep its own stack check rather than go frameless, so deep recursion through it is an
/// error and not a native stack overflow (which ends the process).
/// </summary>
public class LargeFrameTests
{
    // L(p) = p+1 + p+1 + ... (n terms: a deep operand stack, one local); F(k) = k == 0 ? 0 : L(k) + F(k - 1)
    static byte[] Module(int n)
    {
        var b = new WasmBuilder();
        byte[] i64 = [WasmBuilder.I64];
        var body = new List<byte>();
        for (int i = 0; i < n; i++) body.AddRange([0x20, 0x00, 0x42, 0x01, 0x7c]);
        for (int i = 1; i < n; i++) body.Add(0x7c);
        int l = b.Func("L", i64, i64, body);
        // if (k == 0) 0 else L(k) + F(k - 1)
        b.Func("F", i64, i64, [0x20, 0x00, 0x50, 0x04, 0x7e, 0x42, 0x00, 0x05, 0x20, 0x00, 0x10, (byte)l,
            0x20, 0x00, 0x42, 0x01, 0x7d, 0x10, (byte)(l + 1), 0x7c, 0x0b]);
        return b.Build();
    }

    [Theory]
    [InlineData(2000)]   // compiled, with its frame kept and checked
    [InlineData(20000)]  // too large for any check to cover: interpreted
    public void Deep_recursion_through_a_large_frame_is_an_error_not_a_native_overflow(int n)
    {
        byte[] wasm = Module(n);
        var runtime = new WasmRuntime();
        ModuleInstance instance = runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm);
        var fns = new Dictionary<string, FuncAddr>();
        foreach (ExportInstance e in instance.Exports)
        {
            if (e.Value is not ExternalValue.Function f) continue;
            fns[e.Name] = f.Address;
            engine.CompileNow(f.Address);
        }
        // Not frameless any more, whatever its single local says.
        Assert.False(engine.FindCode(fns["L"])!.Frameless);
        Exception? error = null;
        long shallow = -1;
        Exception? shallowError = null;
        var thread = new Thread(() =>
        {
            try { shallow = runtime.Invoke(fns["F"], [new Value(3L)])[0].Data.Int64; }
            catch (Exception e) { shallowError = e; }
            try { runtime.Invoke(fns["F"], [new Value(1_000_000L)]); }
            catch (Exception e) { error = e; }
        }, 1 << 20);
        thread.Start();
        thread.Join();
        if (n == 2000) Assert.Equal(n * (3L + 1) + n * (2L + 1) + n * (1L + 1), shallow);
        // In the interpreter an operand stack this deep is past its own limit: an error too.
        else if (shallowError is not null) Assert.Contains("stack", shallowError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(error);
        Assert.Contains("stack", error!.Message, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// A frameless function is entered without the stack check, so it can run with the frame count
/// at its limit: a trap in it is still reported as that trap (its frame takes the spare slot),
/// never as a stack overflow blamed on it one frame late.
/// </summary>
public class FramelessAtTheFrameLimitTests
{
    const byte I32 = WasmBuilder.I32;

    [Fact]
    public void A_trap_in_a_frameless_function_at_the_limit_is_reported_as_the_trap()
    {
        var b = new WasmBuilder().Memory(0, 1, 0);
        int type = b.Type([I32], [I32]);
        // leaf(p) = load p: frameless, and out of bounds for p = 65536.
        int leaf = b.Func("leaf", [I32], [I32], [0x20, 0x00, 0x28, 0x02, 0x00]);
        // deep(n, p) = n == 0 ? (call_indirect leaf)(p) : deep(n - 1, p): a frame per level, and
        // leaf reached through the table so that it is never inlined.
        int deepIndex = leaf + 1;
        int deep = b.Func("deep", [I32, I32], [I32],
        [
            0x20, 0x00, 0x45, 0x04, 0x7f,
            0x20, 0x01, 0x41, 0x00, 0x11, (byte)type, 0x00,
            0x05,
            0x20, 0x00, 0x41, 0x01, 0x6b, 0x20, 0x01, 0x10, (byte)deepIndex,
            0x0b,
        ]);
        Assert.Equal(deepIndex, deep);
        b.Table(0, leaf);
        byte[] wasm = b.Build();
        var runtime = new WasmRuntime();
        WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
        ModuleInstance instance = runtime.InstantiateModule(module, [], new RuntimeOptions());
        WasmEngine engine = WasmEngine.Get(runtime);
        engine.Attach(instance, wasm);
        var exports = new Dictionary<string, FuncAddr>();
        foreach (ExportInstance e in instance.Exports)
            if (e.Value is ExternalValue.Function f)
            {
                exports[e.Name] = f.Address;
                Assert.True(engine.CompileNow(f.Address), e.Name);
            }
        Assert.True(engine.FindCode(exports["leaf"])!.Frameless);
        int leafAddr = exports["leaf"].Value;

        int traps = 0, overflows = 0;
        string? wrong = null;
        var thread = new Thread(() =>
        {
            // The first depth that overflows (the compiler may inline some levels of deep, so it is
            // searched for), then every depth around it: each either traps in leaf or overflows
            // entering deep, and the last that traps has leaf's frame at the limit.
            bool Overflows(int n)
            {
                try
                {
                    runtime.Invoke(exports["deep"], [new Value(n), new Value(65536)]);
                    return false;
                }
                catch (WasmRuntimeException e) when (e.Message.Contains("stack exhausted", StringComparison.Ordinal))
                {
                    return true;
                }
                catch (TrapException)
                {
                    return false;
                }
            }
            int lo = 0, hi = 1 << 22;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Overflows(mid)) hi = mid;
                else lo = mid + 1;
            }
            for (int n = Math.Max(0, lo - 64); n <= lo + 8; n++)
            {
                try
                {
                    runtime.Invoke(exports["deep"], [new Value(n), new Value(65536)]);
                    wrong ??= $"n={n} returned";
                }
                catch (WasmRuntimeException e) when (e.Message.Contains("stack exhausted", StringComparison.Ordinal))
                {
                    overflows++;
                    if (e.CalleeFuncAddr == leafAddr) wrong ??= $"n={n}: the overflow was blamed on the frameless leaf";
                }
                catch (TrapException)
                {
                    traps++;
                    if (overflows > 0) wrong ??= $"n={n} trapped after a shallower depth overflowed";
                }
            }
        }, 512 << 20);
        thread.Start();
        thread.Join();
        Assert.Null(wrong);
        Assert.True(traps > 0 && overflows > 0, $"traps {traps}, overflows {overflows}");
    }
}
