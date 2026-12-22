// Port of the compilation policy of src/wasm/module-compiler.cc and
// src/wasm/function-compiler.cc: when functions are compiled (lazily on the
// first call, V8's --wasm-lazy-compilation, or all at instantiation) and with
// what (WasmCompilationUnit::ExecuteCompilation).
//
// V8 compiles with Liftoff first and tiers hot functions up to TurboFan.
// V8Sharp has one compiler, the Liftoff port in Baseline/, whose IL RyuJIT
// compiles with full optimization (RyuJIT is V8Sharp's optimizing tier for
// wasm; deviations.md). --liftoff, --no-liftoff and --wasm-tier-up all select
// it; --wasm-jitless (implied by --jitless) keeps every function in the
// interpreter, V8's DrumBrake analogue.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Computerwelt.WebAssembly.Compiler.Baseline;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.WebAssembly.Compiler;

internal sealed class WasmModuleCompiler
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("COMPUTERWELT_TRACE_WASM_COMPILE") == "1";

    /// <summary>COMPUTERWELT_WASM_COMPILE_LOG=1: one tab-separated line per compiled or declined function on stderr (coverage statistics).</summary>
    static readonly bool s_log = Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_COMPILE_LOG") == "1";
    static readonly object s_logLock = new();
    static readonly bool s_disabled = Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_INTERPRETER") == "1";

    /// <summary>
    /// V8SHARP_WASM_INTERPRET_FUNCTIONS=1,3: function indices the compiler
    /// leaves to the interpreter (to test mixed compiled and interpreted code).
    /// </summary>
    static readonly HashSet<int> s_interpreted = ParseIndices(Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_INTERPRET_FUNCTIONS"));

    static HashSet<int> ParseIndices(string? list)
    {
        var set = new HashSet<int>();
        if (list is null) return set;
        foreach (string s in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int i)) set.Add(i);
        }
        return set;
    }

    readonly WasmEngine _engine;

    // Compile-ahead: a function being compiled compiles the functions it
    // calls directly first, so that its calls to them are direct IL calls.
    // Bounded per first call so that one call does not compile a whole module.
    const int kMaxCompileAheadDepth = 4;
    const int kMaxCompileAheadFunctions = 64;
    [ThreadStatic] static int t_compileDepth;
    [ThreadStatic] static int t_compiledAhead;

    /// <summary>
    /// Set on a thread that compiles tier-ups in the background: it compiles
    /// no callee ahead, so that it takes no function's compile lock while the
    /// thread running the code may hold another's.
    /// </summary>
    [ThreadStatic] internal static bool t_noCompileAhead;

    /// <summary>Whether a callee of the function being compiled may be compiled ahead of its first call.</summary>
    internal static bool MayCompileAhead() =>
        !t_noCompileAhead && t_compileDepth <= kMaxCompileAheadDepth && t_compiledAhead < kMaxCompileAheadFunctions;

    internal static void CountCompileAhead() => t_compiledAhead++;

    WasmModuleCompiler(WasmEngine engine) => _engine = engine;

    /// <summary>Whether the engine compiles wasm (V8: not --wasm-jitless).</summary>
    public static bool IsEnabled(WasmEngine engine) => !s_disabled && !engine.Flags.wasm_jitless;

    /// <summary>
    /// Sets up compiled code for a new instance (V8: the NativeModule's code
    /// table and the instance's dispatch tables), compiling every function
    /// now unless compilation is lazy.
    /// </summary>
    public static void Attach(WasmEngine engine, ModuleInstance module, byte[] wireBytes, WasmSharedCode? sharedCode = null)
    {
        if (!IsEnabled(engine)) return;
        // The compiler decodes function bodies from these bytes, and what it emits is only as valid
        // as they are: they must be the ones the module was decoded, and validated, from. (A module
        // decoded eagerly does not keep its bytes, so that one is taken at the caller's word.)
        if (module.Repr.LazyWireBytes is { } decoded && !ReferenceEquals(decoded, wireBytes) && !decoded.AsSpan().SequenceEqual(wireBytes))
            throw new ArgumentException("the bytes are not the ones the instance's module was decoded from", nameof(wireBytes));
        if (sharedCode is { MinimumMemoryBytes: > 0 } floor && module.MemAddrs.Count > 0 &&
            (long)engine.Store[module.MemAddrs[(Wacs.Core.Types.MemIdx)0]].ByteLength < floor.MinimumMemoryBytes)
        {
            throw new ArgumentException($"memory 0 is smaller than the {floor.MinimumMemoryBytes} bytes the shared code takes for granted", nameof(module));
        }
        if (sharedCode is { FixedMemory0: true } &&
            (module.MemAddrs.Count == 0 ||
             engine.Store[module.MemAddrs[(Wacs.Core.Types.MemIdx)0]] is not { Mapping: not null } fixed0 ||
             fixed0.Type.Limits.Maximum is not long fixedMax ||
             fixedMax * Wacs.Core.Utilities.Constants.PageSize != (long)fixed0.ByteLength))
        {
            throw new ArgumentException("the shared code takes memory 0 to never change size or move: it must be mapped, and its maximum must be its size", nameof(module));
        }
        if (sharedCode is { WrapMask: not 0 } wrap)
        {
            // Every wrapped address must stay inside memory 0's own mapping (WasmSharedCode.WrapMask).
            long mask = wrap.WrapMask;
            if (mask < 0 || (mask & (mask + 1)) != 0)
                throw new ArgumentException("WrapMask must be 2^k - 1", nameof(sharedCode));
            if (module.MemAddrs.Count == 0 ||
                engine.Store[module.MemAddrs[(Wacs.Core.Types.MemIdx)0]] is not { Mapping: { } mapping } memory0 ||
                memory0.Type.Limits.AddressType != Wacs.Core.Types.Defs.AddrType.I64 ||
                mapping.Capacity < mask + 1 + WasmSharedCode.WrapTailBytes)
            {
                throw new ArgumentException("wrapping accesses need memory 0 to be a memory64 in a mapping of mask + 1 + WrapTailBytes bytes or more", nameof(module));
            }
        }
        var data = new WasmInstanceData(engine, module, wireBytes, new WasmModuleCompiler(engine), sharedCode ?? new WasmSharedCode());
        module.Compiler = data;
        data.SharedCode.InstallInto(data);
        if (ModuleLog.Enabled) ModuleLog.Attached(data);
        if (!engine.Flags.wasm_lazy_compilation)
        {
            // CompileNativeModule: every function, eagerly.
            for (int i = data.ImportedFunctionCount; i < data.Code.Length; i++)
            {
                WasmCode code = data.Code[i];
                if (code.Instance == data && code.State == WasmCodeState.Lazy) code.Compile();
            }
        }
    }

    /// <summary>
    /// WasmCompilationUnit::ExecuteFunctionCompilation: compiles one function,
    /// or returns null (the function stays in the interpreter).
    /// </summary>
    /// <summary>Whether V8SHARP_WASM_INTERPRET_FUNCTIONS keeps the function in the interpreter.</summary>
    internal static bool IsForcedInterpreted(int functionIndex) => s_interpreted.Contains(functionIndex);

    public Delegate? CompileFunction(WasmCode code, out string? bailout, bool tierUp = false)
    {
        Delegate? result;
        if (s_interpreted.Contains(code.FunctionIndex))
        {
            bailout = "COMPUTERWELT_WASM_INTERPRET_FUNCTIONS";
            return null;
        }
        int instructions = 0, generic = 0;
        if (t_compileDepth == 0) t_compiledAhead = 0;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        t_compileDepth++;
        try
        {
            result = LiftoffCompiler.Compile(code, tierUp, out bailout, out instructions, out generic);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A compiler failure must not change what the program does: the
            // function runs in the interpreter.
            bailout = "compiler error: " + e.GetType().Name + ": " + e.Message;
            result = null;
        }
        finally
        {
            t_compileDepth--;
        }
        if (s_log)
        {
            lock (s_logLock)
            {
                Console.Error.Write("[wasm-compile]\t" + (result is null ? "bailout\t" + bailout : "compiled") + "\t" + instructions + "\t" + generic + "\t" + code.ILSize + "\t" + System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) + "\n");
            }
        }
        if (s_trace)
        {
            Console.Error.WriteLine(result is null
                ? $"[wasm-compile] function #{code.FunctionIndex} bailed out: {bailout}"
                : $"[wasm-compile] function #{code.FunctionIndex} compiled{(tierUp ? " (tier-up)" : "")} ({instructions} instructions, {code.ILSize} bytes of IL, {code.InlinedCalls} calls inlined)");
        }
        return result;
    }
}
