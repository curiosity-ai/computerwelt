// Computerwelt: what the IL compiler (Baseline/, WasmCodeManager.cs,
// RuntimeWasm*.cs, from V8Sharp's src/V8Sharp/Wasm) took from V8Sharp's
// JavaScript engine: the per-runtime engine (V8Sharp's WasmEngine, minus the
// JavaScript API), the compiler flags (V8's FlagList defaults), the stack
// guard (interrupts) and the trap messages (V8's MessageTemplate texts).
//
// One deliberate difference: V8Sharp runs wasm on its isolate's thread
// only, and caches that thread's ExecContext. Here a runtime may run on many
// threads (unkernel runs each kernel task's stack on a thread of its own),
// so the execution context and the compiled frames are per thread.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>The compiler's flags (V8's names and defaults).</summary>
public sealed class WasmCompilerFlags
{
    /// <summary>Compile every function in the interpreter only (V8: --wasm-jitless).</summary>
    public bool wasm_jitless;
    /// <summary>Compile functions on their first call (V8's default) rather than all at instantiation.</summary>
    public bool wasm_lazy_compilation = true;
    public int wasm_tiering_budget = 13000000;
    public bool wasm_inlining = true;
    public ulong wasm_inlining_budget = 5000;
    public ulong wasm_inlining_max_size = 500;
    public ulong wasm_inlining_factor = 3;
    public ulong wasm_inlining_min_budget = 50;
    public bool wasm_inlining_ignore_call_counts;
    public bool trace_wasm_inlining;
    public bool wasm_inlining_call_indirect = true;
    /// <summary>Compile a tier-up on the thread that triggered it, rather than in the background (V8: --wasm-sync-tier-up, for testing).</summary>
    public bool wasm_sync_tier_up;
}

/// <summary>Interrupts for running wasm (V8's StackGuard, reduced to one hook).</summary>
public sealed class StackGuard
{
    // Read by compiled code directly (LiftoffCompiler.EmitInterruptCheck): a
    // call to the getter is not inlined into Tier0 code.
    internal int _pending;

    /// <summary>Called on the wasm thread when an interrupt was requested.</summary>
    public Action? OnInterrupt;

    public bool HasPendingInterrupts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Volatile.Read(ref _pending) != 0;
    }

    /// <summary>Asks running code to call <see cref="OnInterrupt"/> at its next check.</summary>
    public void RequestInterrupt() => Volatile.Write(ref _pending, 1);

    public void HandleInterrupts()
    {
        if (Interlocked.Exchange(ref _pending, 0) != 0) OnInterrupt?.Invoke();
    }
}

/// <summary>The trap reasons compiled code raises (V8's kWasmTrap* message templates).</summary>
public enum MessageTemplate
{
    WasmTrapUnreachable,
    WasmTrapMemOutOfBounds,
    WasmTrapDivByZero,
    WasmTrapDivUnrepresentable,
    WasmTrapRemByZero,
    WasmTrapFloatUnrepresentable,
    WasmTrapFuncSigMismatch,
    WasmTrapNullFunc,
    WasmTrapTableOutOfBounds,
    WasmTrapNullDereference,
    WasmTrapRethrowNull,
    WasmTrapUnalignedAccess,
}

public static class MessageFormatter
{
    /// <summary>V8's text of a trap template.</summary>
    public static string TemplateString(MessageTemplate t) => t switch
    {
        MessageTemplate.WasmTrapUnreachable => "unreachable",
        MessageTemplate.WasmTrapMemOutOfBounds => "memory access out of bounds",
        MessageTemplate.WasmTrapDivByZero => "divide by zero",
        MessageTemplate.WasmTrapDivUnrepresentable => "divide result unrepresentable",
        MessageTemplate.WasmTrapRemByZero => "remainder by zero",
        MessageTemplate.WasmTrapFloatUnrepresentable => "float unrepresentable in integer range",
        MessageTemplate.WasmTrapFuncSigMismatch => "null function or function signature mismatch",
        MessageTemplate.WasmTrapNullFunc => "null function or function signature mismatch",
        MessageTemplate.WasmTrapTableOutOfBounds => "table index is out of bounds",
        MessageTemplate.WasmTrapNullDereference => "dereferencing a null pointer",
        MessageTemplate.WasmTrapRethrowNull => "rethrowing null value",
        MessageTemplate.WasmTrapUnalignedAccess => "operation does not support unaligned accesses",
        _ => "wasm trap",
    };
}

/// <summary>A trap raised by compiled code, with its V8 message template.</summary>
public sealed class WasmTemplateTrapException(MessageTemplate template, string message) : TrapException(message)
{
    public MessageTemplate Template { get; } = template;
}

/// <summary>
/// The compiled tier of one <see cref="WasmRuntime"/>: its code table and
/// flags. <see cref="Attach"/> after instantiating a module compiles its
/// functions (lazily by default).
/// </summary>
public sealed class WasmEngine
{
    static readonly ConditionalWeakTable<WasmRuntime, WasmEngine> s_engines = new();

    WasmCode?[] _code = new WasmCode?[64];
    readonly Lock _codeLock = new();

    WasmEngine(WasmRuntime runtime)
    {
        Runtime = runtime;
        // A wait in the interpreter polls the engine's interrupts too (ExecContext.PollInterrupts).
        runtime.SharedState.StackGuard = StackGuard;
    }

    /// <summary>The engine of <paramref name="runtime"/>, created on first use.</summary>
    public static WasmEngine Get(WasmRuntime runtime) => s_engines.GetValue(runtime, r => new WasmEngine(r));

    public WasmRuntime Runtime { get; }

    public WasmCompilerFlags Flags { get; } = new();

    public StackGuard StackGuard { get; } = new();

    public Store Store => Runtime.RuntimeStore;

    /// <summary>The calling thread's execution context.</summary>
    public ExecContext ExecContext
    {
        get
        {
            if (ReferenceEquals(t_runtime, Runtime)) return t_context!;
            t_context = Runtime.GetExecContext();
            t_runtime = Runtime;
            return t_context;
        }
    }

    [ThreadStatic] static ExecContext? t_context;
    [ThreadStatic] static WasmRuntime? t_runtime;

    /// <summary>
    /// Compiles <paramref name="instance"/>'s functions: on their first call
    /// (the default), or all now without lazy compilation. Without it the
    /// instance runs in the interpreter.
    /// </summary>
    /// <param name="sharedCode">
    /// Code compiled for other instances of the same module (in any runtime):
    /// what they compiled serves this one, and what this one compiles serves
    /// them (V8: one NativeModule per module).
    /// </param>
    public void Attach(ModuleInstance instance, byte[] wireBytes, WasmSharedCode? sharedCode = null) =>
        WasmModuleCompiler.Attach(this, instance, wireBytes, sharedCode);

    /// <summary>
    /// Compiles the function at <paramref name="address"/> now, if it is still
    /// waiting for its first call. False: it runs in the interpreter (the
    /// compiler bailed out, or the instance is not attached).
    /// </summary>
    public bool CompileNow(FuncAddr address)
    {
        WasmCode? code = FindCode(address);
        if (code is { State: WasmCodeState.Lazy, Instance: not null }) code.Compile();
        return code is { State: WasmCodeState.Compiled };
    }

    /// <summary>
    /// Computerwelt: compiles the function at <paramref name="address"/> on a
    /// background thread, if it is still waiting for its first call. Until its
    /// code is installed, calls to it run <paramref name="placeholder"/> (a
    /// delegate of the function's signature type, which the caller knows to be
    /// a correct stand-in). RyuJIT compiles it on the background thread too, before
    /// it is installed; none of the function runs there. <paramref name="completed"/> is
    /// called once the compile ended (true: compiled, or no longer wanted: released, or
    /// its memory given up by an owner that is done with it).
    /// False: nothing was queued (the function is not lazy, or the placeholder
    /// does not fit it).
    /// </summary>
    public bool CompileInBackground(FuncAddr address, Delegate placeholder, Action<bool>? completed = null, bool bulk = false)
    {
        WasmCode? code = FindCode(address);
        if (code is not { State: WasmCodeState.Lazy, Instance: not null } || !code.SetPlaceholder(placeholder)) return false;
        (bulk ? WasmBackgroundCompiler.Restores : WasmBackgroundCompiler.Blocks).Enqueue(() =>
        {
            bool ok = false;
            // The instance's memory stays mapped while it is compiled for, and one already
            // unmapped (a kernel that exited) has no use for the code.
            MemoryInstance[] memories = code.Instance.Memories;
            MappedMemory? mapping = memories.Length > 0 ? memories[0].Mapping : null;
            bool held = false;
            try
            {
                held = mapping is null || mapping.AddUser();
                // A function released before its turn (kwemu freed the block)
                // is not a failed compile: nothing will call it.
                if (held && !code.Released) code.Compile(prepare: true);
                ok = !held || code.Released || code.State == WasmCodeState.Compiled;
            }
            finally
            {
                if (held) mapping?.RemoveUser();
                completed?.Invoke(ok);
            }
        });
        return true;
    }

    /// <summary>
    /// Computerwelt: forgets a module instance nothing will call again (a freed
    /// JIT block), so its functions and their code can be collected. Its
    /// addresses are never reused; a call through one traps.
    /// </summary>
    public void Release(ModuleInstance instance)
    {
        lock (_codeLock)
        {
            foreach (FuncAddr address in instance.FuncAddrs)
            {
                if (address.Value < 0 || !Store.Contains(address) || Store[address] is not FunctionInstance f || f.Module != instance) continue;
                var trap = new HostFunction(("released", "function"), f.Type,
                    static (_, _, _) => throw new TrapException("call to a released function"));
                if ((uint)address.Value < (uint)_code.Length)
                {
                    if (_code[address.Value] is { } released)
                    {
                        released.Released = true;
                        released.ForgetRemembered();
                        // Computerwelt: a call site's inline cache (and any slot) that holds the
                        // code reaches its entry, not the store: the entry traps from now on.
                        released.ReleaseTo(new WasmCode(this, null, trap, address, -1).Entry);
                    }
                    _code[address.Value] = null;
                }
                Store.ReplaceFunction(address, trap);
            }
        }
    }

    internal void RegisterCode(WasmCode code)
    {
        lock (_codeLock)
        {
            int address = code.Address.Value;
            if (address >= _code.Length) Array.Resize(ref _code, Math.Max(address + 1, _code.Length * 2));
            _code[address] = code;
        }
    }

    internal WasmCode? FindCode(FuncAddr address)
    {
        WasmCode?[] code = Volatile.Read(ref _code);
        return (uint)address.Value < (uint)code.Length ? code[address.Value] : null;
    }

    internal WasmCode CodeAt(FuncAddr address) => FindCode(address) ?? GetOrCreateCode(address);

    internal WasmCode GetOrCreateCode(FuncAddr address)
    {
        lock (_codeLock)
        {
            if (FindCode(address) is { } existing) return existing;
            IFunctionInstance function = Store[address];
            var code = new WasmCode(this, null, function, address, -1);
            RegisterCode(code);
            return code;
        }
    }
}
