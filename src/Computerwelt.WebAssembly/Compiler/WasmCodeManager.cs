// The code of compiled wasm functions: V8's WasmCode and the code table of
// src/wasm/wasm-code-manager.{h,cc}, the per-instance data compiled code reads
// (WasmTrustedInstanceData, src/wasm/wasm-objects.h), and the call stubs
// between calling conventions (the lazy-compile stub of the jump table,
// src/wasm/jump-table-assembler and WasmCompileLazy; the interpreter entry
// and the import call stubs of src/wasm/wrappers.cc).
//
// V8 emits machine code into a code space and calls through a jump table
// that starts pointing at the lazy-compile builtin. V8Sharp emits IL
// (DynamicMethods, compiled by RyuJIT) and calls through typed delegates: a
// function's delegate is first the lazy stub, which compiles the function and
// then calls it; once compiled, every slot that holds the function's
// delegate is patched to the compiled code (deviations.md, "WebAssembly").
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Computerwelt.WebAssembly.Compiler;

/// <summary>How compiled code holds a wasm value (V8: the machine representation of a ValueType).</summary>
public enum WasmKind : byte
{
    I32,
    I64,
    F32,
    F64,
    /// <summary>v128, held as a Vector128&lt;byte&gt; (WasmSimd.cs).</summary>
    S128,
    /// <summary>Any reference, held as a <see cref="Value"/> (the interpreter's form).</summary>
    Ref,
}

public static class WasmKinds
{
    public static WasmKind Of(ValType type) => type switch
    {
        ValType.I32 => WasmKind.I32,
        ValType.I64 => WasmKind.I64,
        ValType.F32 => WasmKind.F32,
        ValType.F64 => WasmKind.F64,
        ValType.V128 => WasmKind.S128,
        ValType.I8 or ValType.I16 => WasmKind.I32,
        _ => WasmKind.Ref,
    };

    public static Type ClrType(WasmKind kind) => kind switch
    {
        WasmKind.I32 => typeof(int),
        WasmKind.I64 => typeof(long),
        WasmKind.F32 => typeof(float),
        WasmKind.F64 => typeof(double),
        WasmKind.S128 => typeof(System.Runtime.Intrinsics.Vector128<byte>),
        _ => typeof(Value),
    };

    public static char Letter(WasmKind kind) => kind switch
    {
        WasmKind.I32 => 'i',
        WasmKind.I64 => 'l',
        WasmKind.F32 => 'f',
        WasmKind.F64 => 'd',
        WasmKind.S128 => 's',
        _ => 'r',
    };

    public static WasmKind[] Of(ValType[] types)
    {
        var kinds = new WasmKind[types.Length];
        for (int i = 0; i < types.Length; i++) kinds[i] = Of(types[i]);
        return kinds;
    }
}

/// <summary>Conversions between compiled code's representation and the interpreter's <see cref="Value"/>.</summary>
public static class WasmValues
{
    public static Value FromI32(int v) => new(v);
    public static Value FromI64(long v) => new(v);
    public static Value FromF32(float v) => new(v);
    public static Value FromF64(double v) => new(v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToI32(Value v) => v.Data.Int32;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long ToI64(Value v) => v.Data.Int64;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToF32(Value v) => v.Data.Float32;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToF64(Value v) => v.Data.Float64;

    internal static readonly MethodInfo[] s_from =
    [
        typeof(WasmValues).GetMethod(nameof(FromI32))!, typeof(WasmValues).GetMethod(nameof(FromI64))!,
        typeof(WasmValues).GetMethod(nameof(FromF32))!, typeof(WasmValues).GetMethod(nameof(FromF64))!,
    ];

    internal static readonly MethodInfo[] s_to =
    [
        typeof(WasmValues).GetMethod(nameof(ToI32))!, typeof(WasmValues).GetMethod(nameof(ToI64))!,
        typeof(WasmValues).GetMethod(nameof(ToF32))!, typeof(WasmValues).GetMethod(nameof(ToF64))!,
    ];

    /// <summary>Emits the conversion of the value on the IL stack to a <see cref="Value"/>.</summary>
    internal static void EmitToValue(ILGenerator il, WasmKind kind)
    {
        if (kind < WasmKind.S128) il.Emit(OpCodes.Call, s_from[(int)kind]);
        else if (kind == WasmKind.S128) il.Emit(OpCodes.Call, typeof(WasmSimd).GetMethod(nameof(WasmSimd.ToValue))!);
    }

    /// <summary>Emits the conversion of the <see cref="Value"/> on the IL stack to <paramref name="kind"/>.</summary>
    internal static void EmitFromValue(ILGenerator il, WasmKind kind)
    {
        if (kind < WasmKind.S128) il.Emit(OpCodes.Call, s_to[(int)kind]);
        else if (kind == WasmKind.S128) il.Emit(OpCodes.Call, typeof(WasmSimd).GetMethod(nameof(WasmSimd.FromValue))!);
    }
}

/// <summary>
/// A function signature in compiled code's calling convention: the method
/// <c>R f(WasmCode code, P0 p0, ...)</c> (R: the first result, or void; further
/// results go through <see cref="CompiledFrames.Returns"/>) and the delegate
/// type <c>R (P0, ...)</c> of its closed delegates. Also builds the stubs of the
/// signature (V8: the wrappers and the lazy-compile entry of the jump table).
/// </summary>
public sealed class WasmSignature
{
    static readonly ConcurrentDictionary<Key, WasmSignature> s_cache = new();

    /// <summary>A signature's kinds, compared by value: the cache's key (formerly their letters as a string, built at every lookup).</summary>
    readonly struct Key(WasmKind[] parameters, WasmKind[] results) : IEquatable<Key>
    {
        public readonly WasmKind[] Parameters = parameters;
        public readonly WasmKind[] Results = results;

        public bool Equals(Key other) =>
            Parameters.AsSpan().SequenceEqual(other.Parameters) && Results.AsSpan().SequenceEqual(other.Results);

        public override bool Equals(object? obj) => obj is Key k && Equals(k);

        public override int GetHashCode()
        {
            var h = new HashCode();
            foreach (WasmKind k in Parameters) h.Add(k);
            h.Add(-1);
            foreach (WasmKind k in Results) h.Add(k);
            return h.ToHashCode();
        }
    }

    public readonly WasmKind[] Params;
    public readonly WasmKind[] Results;
    public readonly Type[] ParamTypes;
    public readonly Type ReturnType;
    public readonly Type[] MethodParameterTypes;
    public readonly Type DelegateType;
    public readonly MethodInfo Invoke;
    readonly string _key;

    DynamicMethod? _lazyStub;
    DynamicMethod? _valueStub;
    Action<WasmCode, ExecContext>? _interpreterEntry;

    WasmSignature(WasmKind[] parameters, WasmKind[] results, string key)
    {
        Params = parameters;
        Results = results;
        _key = key;
        ParamTypes = new Type[parameters.Length];
        for (int i = 0; i < parameters.Length; i++) ParamTypes[i] = WasmKinds.ClrType(parameters[i]);
        ReturnType = results.Length == 0 ? typeof(void) : WasmKinds.ClrType(results[0]);
        MethodParameterTypes = [typeof(WasmCode), .. ParamTypes];
        DelegateType = System.Linq.Expressions.Expression.GetDelegateType([.. ParamTypes, ReturnType]);
        Invoke = DelegateType.GetMethod("Invoke")!;
    }

    public static WasmSignature Get(FunctionType type) =>
        Get(WasmKinds.Of(type.ParameterTypes.Types), WasmKinds.Of(type.ResultType.Types));

    public static WasmSignature Get(WasmKind[] parameters, WasmKind[] results)
    {
        if (s_cache.TryGetValue(new Key(parameters, results), out WasmSignature? sig)) return sig;
        // A copy of the kinds for the entry: the caller's arrays are its own.
        WasmKind[] p = [.. parameters], r = [.. results];
        return s_cache.GetOrAdd(new Key(p, r), static k => new WasmSignature(k.Parameters, k.Results, Name(k.Parameters, k.Results)));
    }

    public override string ToString() => _key;

    /// <summary>The signature's letters ("il_l"), for names of its stubs.</summary>
    static string Name(WasmKind[] parameters, WasmKind[] results)
    {
        var chars = new char[parameters.Length + 1 + results.Length];
        int n = 0;
        foreach (WasmKind k in parameters) chars[n++] = WasmKinds.Letter(k);
        chars[n++] = '_';
        foreach (WasmKind k in results) chars[n++] = WasmKinds.Letter(k);
        return new string(chars);
    }

    static DynamicMethod NewStub(string name, Type ret, Type[] parameters) =>
        new(name, ret, parameters, typeof(WasmSignature).Module, skipVisibility: true);

    /// <summary>
    /// The lazy-compile stub (V8: the jump table's initial target,
    /// WasmCompileLazy): compiles the function, then calls it.
    /// </summary>
    public Delegate CreateLazyStub(WasmCode code)
    {
        DynamicMethod stub = _lazyStub ??= BuildForwardingStub("wasm-lazy:" + _key,
            typeof(WasmCode).GetMethod(nameof(WasmCode.CompileLazily))!);
        return stub.CreateDelegate(DelegateType, code);
    }

    DynamicMethod BuildForwardingStub(string name, MethodInfo resolve)
    {
        DynamicMethod m = NewStub(name, ReturnType, MethodParameterTypes);
        ILGenerator il = m.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, resolve);
        il.Emit(OpCodes.Castclass, DelegateType);
        for (int i = 0; i < ParamTypes.Length; i++) il.Emit(OpCodes.Ldarg, (short)(i + 1));
        il.Emit(OpCodes.Callvirt, Invoke);
        il.Emit(OpCodes.Ret);
        return m;
    }

    /// <summary>
    /// The stub of a function that compiled code calls with <see cref="Value"/>s:
    /// an import from the host (V8: the wasm-to-JS wrapper's entry) or a
    /// function the compiler left to the interpreter.
    /// </summary>
    public Delegate CreateValueStub(WasmCode code)
    {
        DynamicMethod stub = _valueStub ??= BuildValueStub();
        return stub.CreateDelegate(DelegateType, code);
    }

    DynamicMethod BuildValueStub()
    {
        // Computerwelt: the arguments and results go in a slice of the calling
        // thread's HostCallScratch (WasmCode.RentValues), not in arrays per call.
        DynamicMethod m = NewStub("wasm-to-values:" + _key, ReturnType, MethodParameterTypes);
        ILGenerator il = m.GetILGenerator();
        LocalBuilder buffer = il.DeclareLocal(typeof(Value[]));
        LocalBuilder start = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, start);
        il.Emit(OpCodes.Call, typeof(WasmCode).GetMethod(nameof(WasmCode.RentValues))!);
        il.Emit(OpCodes.Stloc, buffer);
        for (int i = 0; i < Params.Length; i++)
        {
            il.Emit(OpCodes.Ldloc, buffer);
            il.Emit(OpCodes.Ldloc, start);
            if (i > 0)
            {
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Ldarg, (short)(i + 1));
            WasmValues.EmitToValue(il, Params[i]);
            il.Emit(OpCodes.Stelem, typeof(Value));
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, buffer);
        il.Emit(OpCodes.Ldloc, start);
        il.Emit(OpCodes.Call, typeof(WasmCode).GetMethod(nameof(WasmCode.CallWithScratch))!);
        if (Results.Length == 0)
        {
            il.Emit(OpCodes.Pop);
        }
        else
        {
            WasmValues.EmitFromValue(il, Results[0]);
        }
        il.Emit(OpCodes.Ret);
        return m;
    }

    /// <summary>
    /// The interpreter's entry into compiled code: pops the arguments from the
    /// operand stack, calls the function's current code and pushes the results.
    /// </summary>
    public Action<WasmCode, ExecContext> InterpreterEntry => _interpreterEntry ??= BuildInterpreterEntry();

    Action<WasmCode, ExecContext> BuildInterpreterEntry()
    {
        DynamicMethod m = NewStub("wasm-entry:" + _key, typeof(void), [typeof(WasmCode), typeof(ExecContext)]);
        ILGenerator il = m.GetILGenerator();
        FieldInfo opStack = typeof(ExecContext).GetField(nameof(ExecContext.OpStack))!;
        var args = new LocalBuilder[Params.Length];
        for (int i = Params.Length - 1; i >= 0; i--)
        {
            args[i] = il.DeclareLocal(ParamTypes[i]);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, opStack);
            il.Emit(OpCodes.Call, typeof(OpStack).GetMethod(Params[i] switch
            {
                WasmKind.I32 => nameof(OpStack.PopI32),
                WasmKind.I64 => nameof(OpStack.PopI64),
                WasmKind.F32 => nameof(OpStack.PopF32),
                WasmKind.F64 => nameof(OpStack.PopF64),
                _ => nameof(OpStack.PopAny),
            })!);
            if (Params[i] == WasmKind.S128) WasmValues.EmitFromValue(il, WasmKind.S128);
            il.Emit(OpCodes.Stloc, args[i]);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, typeof(WasmCode).GetField(nameof(WasmCode.Entry))!);
        il.Emit(OpCodes.Castclass, DelegateType);
        for (int i = 0; i < Params.Length; i++) il.Emit(OpCodes.Ldloc, args[i]);
        il.Emit(OpCodes.Callvirt, Invoke);
        if (Results.Length > 0)
        {
            LocalBuilder r0 = il.DeclareLocal(ReturnType);
            il.Emit(OpCodes.Stloc, r0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, opStack);
            il.Emit(OpCodes.Ldloc, r0);
            WasmValues.EmitToValue(il, Results[0]);
            il.Emit(OpCodes.Call, typeof(OpStack).GetMethod(nameof(OpStack.PushValue))!);
            for (int i = 1; i < Results.Length; i++)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, opStack);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldfld, typeof(ExecContext).GetField(nameof(ExecContext.CompiledFrames))!);
                il.Emit(OpCodes.Ldfld, typeof(CompiledFrames).GetField(nameof(CompiledFrames.Returns))!);
                il.Emit(OpCodes.Ldc_I4, i - 1);
                il.Emit(OpCodes.Ldelem, typeof(Value));
                il.Emit(OpCodes.Call, typeof(OpStack).GetMethod(nameof(OpStack.PushValue))!);
            }
        }
        il.Emit(OpCodes.Ret);
        return m.CreateDelegate<Action<WasmCode, ExecContext>>();
    }
}

/// <summary>The state of a function's code (V8: the jump table slot's target).</summary>
public enum WasmCodeState
{
    /// <summary>Not compiled yet: the entry is the lazy stub.</summary>
    Lazy,
    /// <summary>Compiled to IL.</summary>
    Compiled,
    /// <summary>The compiler bailed out: the entry calls the interpreter.</summary>
    Interpreted,
    /// <summary>A host function (an import from JavaScript).</summary>
    Host,
}

/// <summary>
/// The code of one wasm function (V8: WasmCode, and its jump table slot):
/// the typed delegate that calls it in compiled code's convention.
/// </summary>
public sealed class WasmCode : ICompiledFunctionCode
{
    public readonly WasmEngine Engine;
    /// <summary>The instance the function belongs to (null for a host function).</summary>
    public readonly WasmInstanceData? Instance;
    public readonly IFunctionInstance Function;
    public readonly FuncAddr Address;
    /// <summary>The function index in its own module (-1 for a host function).</summary>
    public readonly int FunctionIndex;
    public readonly WasmSignature Signature;
    /// <summary>The function's defined type, for call_indirect's signature check.</summary>
    public readonly DefType? DefType;

    /// <summary>The current entry (a delegate of <see cref="WasmSignature.DelegateType"/>).</summary>
    public Delegate Entry = null!;

    public WasmCodeState State;

    /// <summary>The objects the compiled code reads (V8: the code's relocation targets).</summary>
    public object[] Constants = [];

    /// <summary>For code that collects feedback: its call sites, (instruction index, constant index).</summary>
    public (int Instruction, int Constant)[]? FeedbackSites;

    /// <summary>The functions <see cref="Method"/> calls directly (by their methods).</summary>
    public int[] DirectCallees = [];

    /// <summary>The compiled method (for direct calls from functions compiled later).</summary>
    public MethodInfo? Method;

    /// <summary>The last type a call_indirect matched this function against (the check's cache).</summary>
    public DefType? LastMatchedType;

    /// <summary>
    /// The feedback the function's call_indirect and call_ref sites collect
    /// (V8: the function's FunctionTypeFeedback), while its code may tier up.
    /// </summary>
    public Baseline.WasmFunctionFeedback? Feedback;

    /// <summary>
    /// The tiering budget (V8: the tiering budget of the instance's
    /// function, decremented by Liftoff code at returns and loop back edges):
    /// when it runs out, the function is compiled again with its feedback.
    /// </summary>
    public int TieringBudget;

    /// <summary>Whether the code collects feedback and may be replaced by a tier-up (calls to it go through its slot).</summary>
    public bool MayTierUp;

    /// <summary>Whether the code is the tiered-up compile (with speculative inlining).</summary>
    public bool TieredUp;

    /// <summary>The number of calls inlined into the current code.</summary>
    public int InlinedCalls;

    /// <summary>The slots holding <see cref="Entry"/> (patched when the code changes).</summary>
    readonly List<(Delegate[] Slots, int Index)> _slots = [];

    /// <summary>Why the compiler left the function to the interpreter (V8: the Liftoff bailout reason).</summary>
    public string? BailoutReason;

    /// <summary>Whether <see cref="Method"/> serves every instance of the module (it is in its <see cref="WasmSharedCode"/>).</summary>
    public bool Shareable;

    /// <summary>The size of the compiled IL (V8SHARP_TRACE_WASM_COMPILE).</summary>
    public int ILSize;

    /// <summary>
    /// Whether the compiled code records no frame of its own (LiftoffCompiler.Frameless):
    /// a runtime function it calls with its position pushes its frame (RuntimeWasm.PushFramelessFrame).
    /// </summary>
    public bool Frameless;

    internal WasmCode(WasmEngine engine, WasmInstanceData? instance, IFunctionInstance function, FuncAddr address,
        int functionIndex)
    {
        Engine = engine;
        Instance = instance;
        Function = function;
        Address = address;
        FunctionIndex = functionIndex;
        Signature = WasmSignature.Get(function.Type);
        DefType = function switch
        {
            FunctionInstance f => f.DefType,
            HostFunction { DefType: { } d } => d,
            _ => null,
        };
        if (function is FunctionInstance && instance != null)
        {
            State = WasmCodeState.Lazy;
            Entry = Signature.CreateLazyStub(this);
        }
        else
        {
            // A host function, or a wasm function of an instance that is not
            // compiled (it runs in the interpreter).
            State = function is FunctionInstance ? WasmCodeState.Interpreted : WasmCodeState.Host;
            Entry = Signature.CreateValueStub(this);
        }
    }

    internal void AddSlot(Delegate[] slots, int index)
    {
        slots[index] = Entry;
        lock (_slots) _slots.Add((slots, index));
    }

    /// <summary>Computerwelt: the function was released (<see cref="WasmEngine.Release"/>): its entry becomes <paramref name="trap"/>.</summary>
    internal void ReleaseTo(Delegate trap) => SetEntry(trap);

    void SetEntry(Delegate entry)
    {
        Entry = entry;
        lock (_slots)
        {
            foreach (var (slots, index) in _slots) slots[index] = entry;
        }
    }

    /// <summary>
    /// WasmCompileLazy: compiles the function if it is not yet, and returns
    /// its entry (the compiled code, or the interpreter's stub on a bailout).
    /// </summary>
    public Delegate CompileLazily()
    {
        if (State == WasmCodeState.Lazy) Compile();
        return Entry;
    }

    /// <summary>Compiles the function (once).</summary>
    /// <summary>Set while the function is being compiled (a call to it from its callees stays a delegate call).</summary>
    internal bool Compiling;

    /// <summary>The inlining decisions of a tier-up queued for the background (made when it was triggered).</summary>
    internal Baseline.WasmInliningTree? TierUpPlan;

    /// <summary>
    /// The DynamicMethods of the last compile (the function's and its regions'), for a background
    /// compile to have RyuJIT compile them before the code is installed (<see cref="Prepare"/>);
    /// null once done.
    /// </summary>
    internal DynamicMethod[]? DynamicMethods;

    /// <summary>
    /// Has RyuJIT compile the last compile's methods now, on this thread. None of them is called:
    /// a compiled function is the module's code, which may be anyone's, may never return, and
    /// must not run on a thread every engine of the process shares.
    /// </summary>
    void Prepare()
    {
        DynamicMethod[]? methods = DynamicMethods;
        DynamicMethods = null;
        if (methods is null) return;
        foreach (DynamicMethod m in methods) WasmBackgroundCompiler.Prepare(m);
    }

    /// <summary>A tier-up is queued or compiling in the background.</summary>
    bool _tierUpQueued;

    /// <summary>
    /// The tier-up (V8: TriggerTierUp and the TurboFan compile): compiles the
    /// function again with the feedback its code collected, and installs it.
    /// Activations of the old code finish in it.
    /// </summary>
    /// <remarks>
    /// As in V8, the optimizing compile is a background job: the feedback is
    /// processed here, on the thread that runs the code (the inlining plan),
    /// and the code keeps running until the job installs the new code, which
    /// RyuJIT has compiled by then. A tier-up of a large function costs tens
    /// of milliseconds of IL and as much again of RyuJIT; on the thread that
    /// runs wasm, every tier-up stalled the program that long.
    /// </remarks>
    internal void TierUp()
    {
        lock (this)
        {
            TieringBudget = int.MaxValue;
            if (State == WasmCodeState.Lazy) Compile();
            if (State != WasmCodeState.Compiled || TieredUp || Compiling || _tierUpQueued) return;
            // Computerwelt: with no target of this instance seen at any site
            // there is nothing to inline speculatively, and the tier-up compile
            // would make the same code again (V8 compiles TurboFan code, which
            // is better code than Liftoff's; ours is the same IL).
            if (!HasInlineableFeedback())
            {
                TieredUp = true;
                return;
            }
            if (Engine.Flags.wasm_sync_tier_up)
            {
                InstallTierUp(CompileTierUp());
                return;
            }
            TierUpPlan = Baseline.LiftoffCompiler.PlanTierUp(this);
            _tierUpQueued = true;
        }
        WasmBackgroundCompiler.TierUps.Enqueue(() =>
        {
            Delegate? compiled = null;
            WasmModuleCompiler.t_noCompileAhead = true;
            try
            {
                if (!Released)
                {
                    compiled = CompileTierUp();
                    if (compiled is not null) Prepare();
                }
            }
            finally
            {
                WasmModuleCompiler.t_noCompileAhead = false;
                lock (this)
                {
                    TierUpPlan = null;
                    DynamicMethods = null;
                    _tierUpQueued = false;
                    if (!Released) InstallTierUp(compiled);
                }
            }
        });
    }

    Delegate? CompileTierUp()
    {
        Compiling = true;
        try
        {
            return Instance!.Compiler.CompileFunction(this, out _, tierUp: true);
        }
        finally
        {
            Compiling = false;
        }
    }

    void InstallTierUp(Delegate? compiled)
    {
        TieredUp = true;
        if (compiled is null) return;
        MayTierUp = false;
        SetEntry(compiled);
    }

    internal void Compile() => Compile(prepare: false);

    bool HasInlineableFeedback()
    {
        if (Feedback is null) return false;
        foreach (Baseline.WasmCallSite site in Feedback.Sites.Values)
        {
            if (site.Cases > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Set by <see cref="WasmEngine.Release"/>: nothing calls the function any
    /// more, so a background compile of it need not run.
    /// </summary>
    internal volatile bool Released;

    /// <summary>
    /// The side-array slots this code was remembered in (<see cref="Wacs.Core.Runtime.Types.TableInstance.CallTargets"/>):
    /// cleared when it is released, so a released block is not kept alive by an entry until its
    /// slot is reused. A few, the latest kept (a block is installed in one slot, as a rule).
    /// </summary>
    readonly List<(Wacs.Core.Runtime.Types.TableInstance Table, int Index)> _remembered = [];

    internal void Remembered(Wacs.Core.Runtime.Types.TableInstance table, int index)
    {
        lock (_remembered)
        {
            foreach ((Wacs.Core.Runtime.Types.TableInstance t, int i) in _remembered) if (t == table && i == index) return;
            if (_remembered.Count == 4) _remembered.RemoveAt(0);
            _remembered.Add((table, index));
        }
    }

    /// <summary>Drops this code's side-array entries (on release).</summary>
    internal void ForgetRemembered()
    {
        lock (_remembered)
        {
            foreach ((Wacs.Core.Runtime.Types.TableInstance table, int index) in _remembered)
            {
                CallTarget?[] targets = Volatile.Read(ref table.CallTargets);
                if ((uint)index < (uint)targets.Length && targets[index] is { } t && t.Code == this)
                    Interlocked.CompareExchange(ref targets[index], null, t);
            }
            _remembered.Clear();
        }
    }

    /// <summary>
    /// Replaces the lazy stub with <paramref name="placeholder"/> until a
    /// background compile installs the code (<see cref="WasmEngine.CompileInBackground"/>).
    /// </summary>
    internal bool SetPlaceholder(Delegate placeholder)
    {
        lock (this)
        {
            if (State != WasmCodeState.Lazy || Compiling || placeholder.GetType() != Signature.DelegateType) return false;
            SetEntry(placeholder);
            return true;
        }
    }

    /// <summary>
    /// Compiles the function (once); with <paramref name="prepare"/>, RyuJIT
    /// compiles its methods before it is installed, on this thread rather than
    /// at the first call (without running any of it: <see cref="Prepare"/>).
    /// </summary>
    internal void Compile(bool prepare)
    {
        lock (this)
        {
            if (State != WasmCodeState.Lazy || Compiling) return;
            var function = (FunctionInstance)Function;
            if (Instance!.SharedCode.TryGet(FunctionIndex) is { } shared)
            {
                InstallShared(shared);
                return;
            }
            Delegate? compiled;
            string? bailout;
            Compiling = true;
            try
            {
                compiled = Instance!.Compiler.CompileFunction(this, out bailout);
            }
            finally
            {
                Compiling = false;
            }
            if (compiled is null)
            {
                BailoutReason = bailout;
                State = WasmCodeState.Interpreted;
                function.NotCompilable = true;
                SetEntry(Signature.CreateValueStub(this));
                return;
            }
            if (prepare)
            {
                try
                {
                    Prepare();
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // Only compiled early: the code is installed all the same.
                }
            }
            DynamicMethods = null;
            State = WasmCodeState.Compiled;
            SetEntry(compiled);
            function.Compiled = this;
            // Shared with fresh call sites, not this instance's: a site's inline cache holds the
            // code it last called, and through it the instance, which the shared code (kept for
            // the module's lifetime) would then keep alive, memory and all.
            if (Shareable) Instance.SharedCode.Add(FunctionIndex, new WasmSharedCode.Entry(Method!, InstanceConstants(Constants), DirectCallees, FeedbackSites, Frameless));
        }
    }

    /// <summary>Takes the code another instance of the module compiled for the function.</summary>
    internal void InstallShared(WasmSharedCode.Entry shared)
    {
        lock (this)
        {
            if (State != WasmCodeState.Lazy || Compiling) return;
            Method = shared.Method;
            Constants = InstanceConstants(shared.Constants);
            DirectCallees = shared.DirectCallees;
            Frameless = shared.Frameless;
            Shareable = true;
            if (shared.FeedbackSites is { } sites)
            {
                // Feedback of this instance's own, over its own call sites.
                FeedbackSites = sites;
                Feedback = new Baseline.WasmFunctionFeedback();
                foreach ((int instruction, int constant) in sites) Feedback.Sites[instruction] = (Baseline.WasmCallSite)Constants[constant];
                MayTierUp = true;
                TieringBudget = Instance!.Engine.Flags.wasm_tiering_budget;
            }
            State = WasmCodeState.Compiled;
            SetEntry(shared.Method.CreateDelegate(Signature.DelegateType, this));
            ((FunctionInstance)Function).Compiled = this;
        }
        // The method calls these by their methods, passing this instance's code for them:
        // that code must be compiled here too. Another instance compiled them, so they are
        // shared (a call to a function that is not makes the caller instance-specific).
        foreach (int callee in shared.DirectCallees)
        {
            WasmCode c = Instance!.Code[callee];
            if (c.State == WasmCodeState.Lazy && Instance.SharedCode.TryGet(callee) is { } e) c.InstallShared(e);
        }
    }

    /// <summary>
    /// This instance's copy of shared constants. The method reads them through
    /// its code, so it serves every instance; a call site is per instance,
    /// because its inline cache is keyed by function address, and every
    /// instance of one module numbers its functions the same: a site shared
    /// between instances would call another instance's function.
    /// </summary>
    static object[] InstanceConstants(object[] shared)
    {
        object[] mine = shared;
        for (int i = 0; i < shared.Length; i++)
        {
            if (shared[i] is not Baseline.WasmCallSite site) continue;
            if (ReferenceEquals(mine, shared)) mine = (object[])shared.Clone();
            mine[i] = new Baseline.WasmCallSite(site.CallIndex, site.TypeIndex);
        }
        return mine;
    }

    /// <summary>
    /// Calls the function with <see cref="Value"/>s: a host function directly,
    /// a wasm function in the interpreter. Extra results go to the frames'
    /// return buffer, as compiled code returns them.
    /// </summary>
    public Value[] CallWithValues(Value[] args)
    {
        ExecContext context = Engine.ExecContext;
        var results = new Value[Signature.Results.Length];
        RuntimeWasm.CallWithValues(this, context, args, results);
        if (results.Length > 1)
        {
            Value[] returns = context.CompiledFrames.EnsureReturns(results.Length - 1);
            Array.Copy(results, 1, returns, 0, results.Length - 1);
        }
        return results.Length == 0 ? [default] : results;
    }

    /// <summary>
    /// The value stub's first half: a slice of the calling thread's
    /// <see cref="HostCallScratch"/> for the arguments, then the results.
    /// <see cref="CallWithScratch"/> releases it.
    /// </summary>
    public Value[] RentValues(out int start) =>
        Engine.ExecContext.HostScratch.Rent(Signature.Params.Length + Signature.Results.Length, out start);

    /// <summary>
    /// The value stub's second half: calls the function with the arguments
    /// the stub stored at <paramref name="start"/> of <paramref name="buffer"/>,
    /// returns its first result (extra results go to the frames' return
    /// buffer, as compiled code returns them) and releases the slice.
    /// </summary>
    public Value CallWithScratch(Value[] buffer, int start)
    {
        ExecContext context = Engine.ExecContext;
        try
        {
            int parameters = Signature.Params.Length, count = Signature.Results.Length;
            var results = new Span<Value>(buffer, start + parameters, count);
            RuntimeWasm.CallWithValues(this, context, new ReadOnlySpan<Value>(buffer, start, parameters), results);
            if (count == 0) return default;
            if (count > 1) results[1..].CopyTo(context.CompiledFrames.EnsureReturns(count - 1));
            return results[0];
        }
        finally
        {
            context.HostScratch.Release(buffer, start);
        }
    }

    /// <summary>The interpreter (or the embedder, through it) calls compiled code.</summary>
    public void InvokeFromInterpreter(ExecContext context)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new WasmRuntimeException("Runtime call stack exhausted", context.SnapshotCallStack())
            {
                CalleeFuncAddr = Address.Value,
            };
        }
        CompiledFrames frames = context.CompiledFrames;
        int sp = frames.Sp;
        int segments = frames.SegmentCount;
        frames.PushSegment(context.StackHeight, context.InstructionPointer);
        try
        {
            Signature.InterpreterEntry(this, context);
        }
        finally
        {
            frames.Sp = sp;
            frames.PopSegments(segments);
        }
    }

    public override string ToString() => $"WasmCode[{Address.Value} #{FunctionIndex} {Signature} {State}]";
}

/// <summary>
/// What compiled code of one instance reads (V8: WasmTrustedInstanceData):
/// the function table, memories, globals, tables and tags of the instance.
/// </summary>
public sealed class WasmInstanceData : ICompiledModule
{
    public readonly WasmEngine Engine;
    public readonly ModuleInstance Module;
    // Computerwelt: V8Sharp caches the isolate thread's execution context
    // here; a runtime here runs on many threads, so both are the calling
    // thread's (compiled code reads them through these getters).
    [ThreadStatic] static ExecContext? t_context;
    [ThreadStatic] static Wacs.Core.Runtime.WasmRuntime? t_contextRuntime;

    /// <summary>The calling thread's execution context.</summary>
    public ExecContext Context
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var runtime = Engine.Runtime;
            if (ReferenceEquals(t_contextRuntime, runtime)) return t_context!;
            return SlowContext(runtime);
        }
    }

    static ExecContext SlowContext(Wacs.Core.Runtime.WasmRuntime runtime)
    {
        t_context = runtime.GetExecContext();
        t_contextRuntime = runtime;
        // Contexts are kept by managed thread id, which a new thread can
        // reuse: the native stack limit and range are of the thread that found it.
        t_context.CompiledFrames.BindToCurrentThread();
        return t_context;
    }

    /// <summary>The calling thread's compiled frames.</summary>
    public CompiledFrames Frames
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Context.CompiledFrames;
    }

    /// <summary>
    /// The frames of the thread that last declared it runs this instance's code
    /// (<see cref="EnterThread"/>), which a function's prologue takes instead of looking up its
    /// thread's (a thread-static read, through __tls_get_addr on Linux: in kwemu's interpreter,
    /// entered once per interpreted block, it was about 5 % of the time). The prologue believes
    /// them only when its own frame lies on their thread's stack (<see cref="CompiledFrames.StackLow"/>),
    /// and otherwise looks its frames up as before; null: always look up.
    /// </summary>
    public CompiledFrames? ActiveFrames;

    /// <summary>
    /// Declares that the calling thread runs this instance's code from now on (a host whose
    /// threads take turns on one instance, as the kernel's stacks on a CPU do, calls it at each
    /// turn). Only a speed-up: a thread that runs the code without calling it finds its own frames.
    /// </summary>
    public void EnterThread() => ActiveFrames = Frames;

    /// <summary>
    /// The calling thread stops running this instance's code (it is about to end): its frames are
    /// no longer offered, so a thread created later on the same stack addresses cannot take them.
    /// </summary>
    public void LeaveThread() => Interlocked.CompareExchange(ref ActiveFrames, null, Frames);
    public readonly StackGuard StackGuard;
    /// <summary>The module's wire bytes (the compiler decodes function bodies from them).</summary>
    public readonly byte[] WireBytes;
    /// <summary>The functions' entries by function index (V8: the jump table, and the imports' call targets).</summary>
    public readonly Delegate[] Functions;
    public readonly WasmCode[] Code;
    public readonly MemoryInstance[] Memories;

    /// <summary>
    /// Computerwelt: memory 0's mapped address and its size, when it never changes size
    /// (WasmSharedCode.FixedMemory0); 0 otherwise. Compiled code re-reads its cached base
    /// and size from these after a call: two loads of this object rather than a walk through
    /// the memory instance, and a value not kept live across the call.
    /// </summary>
    public readonly nint Memory0Address;

    /// <inheritdoc cref="Memory0Address"/>
    public readonly long Memory0Length;
    public readonly GlobalInstance[] Globals;
    public readonly TableInstance[] Tables;
    public readonly TagAddr[] Tags;
    /// <summary>The interpreter frame an instruction runs with when compiled code delegates it to the interpreter.</summary>
    public readonly Frame InterpreterFrame;
    public readonly int ImportedFunctionCount;
    internal readonly WasmModuleCompiler Compiler;
    /// <summary>The code the instances of the module share.</summary>
    internal readonly WasmSharedCode SharedCode;
    /// <summary>The module was translated from asm.js (its memory is the heap buffer, fixed).</summary>
    internal bool AsmJs;

    double _smallFunctionPercentage = -1;

    /// <summary>
    /// The share of declared functions with bodies under 50 bytes, in percent
    /// (V8: num_small_functions / num_declared_functions, counted by the
    /// module decoder; the inlining budget scales with it).
    /// </summary>
    public double SmallFunctionPercentage
    {
        get
        {
            if (_smallFunctionPercentage < 0)
            {
                const int kSmallFunctionThreshold = 50;
                int declared = 0, small = 0;
                for (int i = ImportedFunctionCount; i < Code.Length; i++)
                {
                    if (Code[i].Function is not FunctionInstance f || f.Module != Module) continue;
                    declared++;
                    if (Baseline.WasmInliningTree.WireByteSize(f) < kSmallFunctionThreshold) small++;
                }
                _smallFunctionPercentage = declared == 0 ? 0 : small * 100.0 / declared;
            }
            return _smallFunctionPercentage;
        }
    }

    readonly Dictionary<FunctionInstance, bool> _hasExceptionHandlers = [];

    /// <summary>Whether a function has exception handlers (try, try_table, catch, delegate, rethrow), which V8Sharp does not inline.</summary>
    internal bool HasExceptionHandlers(FunctionInstance function)
    {
        lock (_hasExceptionHandlers)
        {
            if (_hasExceptionHandlers.TryGetValue(function, out bool result)) return result;
            foreach (uint offset in function.Definition.InstructionOffsets)
            {
                if (WireBytes[offset] is 0x06 or 0x07 or 0x09 or 0x18 or 0x19 or 0x1f)
                {
                    result = true;
                    break;
                }
            }
            _hasExceptionHandlers[function] = result;
            return result;
        }
    }

    internal WasmInstanceData(WasmEngine engine, ModuleInstance module, byte[] wireBytes, WasmModuleCompiler compiler,
        WasmSharedCode sharedCode)
    {
        Engine = engine;
        Module = module;
        WireBytes = wireBytes;
        Compiler = compiler;
        SharedCode = sharedCode;
        StackGuard = engine.StackGuard;
        Store store = engine.Store;
        var funcs = new List<FuncAddr>();
        foreach (FuncAddr a in module.FuncAddrs) funcs.Add(a);
        ImportedFunctionCount = module.Repr.ImportedFunctions.Count;
        Functions = new Delegate[funcs.Count];
        Code = new WasmCode[funcs.Count];
        Memories = new MemoryInstance[module.MemAddrs.Count];
        for (int i = 0; i < Memories.Length; i++) Memories[i] = store[module.MemAddrs[(Wacs.Core.Types.MemIdx)i]];
        if (sharedCode.FixedMemory0 && Memories.Length > 0 && Memories[0].Mapping is { } fixedMapping)
        {
            Memory0Address = fixedMapping.Address;
            Memory0Length = (long)Memories[0].ByteLength;
        }
        Globals = new GlobalInstance[module.GlobalAddrs.Count];
        for (int i = 0; i < Globals.Length; i++) Globals[i] = store[module.GlobalAddrs[(GlobalIdx)i]];
        Tables = new TableInstance[module.TableAddrs.Count];
        for (int i = 0; i < Tables.Length; i++) Tables[i] = store[module.TableAddrs[(TableIdx)i]];
        var tags = new List<TagAddr>();
        foreach (TagAddr t in module.TagAddrs) tags.Add(t);
        Tags = [.. tags];
        InterpreterFrame = new Frame { Module = module };
        // Register this instance's own functions first, so that imports of
        // them (from this instance) find them.
        for (int i = 0; i < funcs.Count; i++)
        {
            if (store[funcs[i]] is FunctionInstance f && f.Module == module)
            {
                var code = new WasmCode(engine, this, f, funcs[i], i);
                engine.RegisterCode(code);
                Code[i] = code;
            }
        }
        for (int i = 0; i < funcs.Count; i++)
        {
            Code[i] ??= engine.GetOrCreateCode(funcs[i]);
            Code[i].AddSlot(Functions, i);
        }
    }

    /// <summary>The compiled code of <paramref name="function"/> (compiled now if needed), or null to interpret it.</summary>
    public ICompiledFunctionCode? GetCode(FunctionInstance function)
    {
        WasmCode? code = Engine.FindCode(function.Address);
        if (code is null || code.Instance != this) return null;
        if (code.State == WasmCodeState.Lazy) code.Compile();
        return code.State == WasmCodeState.Compiled ? code : null;
    }
}

/// <summary>
/// The compiled code of a module that its instances share (V8: the code table
/// of the NativeModule, which every instance of a module uses). A function's
/// method takes its WasmCode, and through it the instance's data, so one
/// method serves every instance; code that depends on its instance
/// (LiftoffCompiler._instanceSpecific) stays with it.
/// </summary>
public sealed class WasmSharedCode
{
    /// <summary>A compiled function: the method and the constants it reads.</summary>
    public sealed record Entry(MethodInfo Method, object[] Constants, int[] DirectCallees, (int Instruction, int Constant)[]? FeedbackSites, bool Frameless);

    readonly ConcurrentDictionary<int, Entry> _functions = new();
    readonly ConcurrentDictionary<int, bool> _notTiered = new();

    /// <summary>
    /// Emit functions as methods of a dynamic assembly, which RyuJIT tiers
    /// (a quick first compile, an optimized one when hot), rather than as
    /// DynamicMethods, which it compiles optimized on the first call
    /// (WasmCodeSpace). Those methods are never unloaded: set it only on
    /// code shared for the lifetime of the module.
    /// </summary>
    public bool TieredJit { get; init; }

    /// <summary>
    /// Computerwelt: bytes memory 0 has at least in every instance this code serves, vouched
    /// for by whoever shares it (0: only what the module declares). The compiler takes it for
    /// granted where it shortens a bounds check (LiftoffCompiler.DeclaredMinimumBytes): kwemu's
    /// compiled blocks import the kernel's memory with a minimum of one page, while every
    /// kernel's memory has the kernel's own declared minimum, tens of MiB. Attaching an instance
    /// whose memory is smaller is refused (ModuleCompiler.Attach).
    /// </summary>
    public long MinimumMemoryBytes { get; init; }

    /// <summary>
    /// Computerwelt, opt-in: memory 0's accesses wrap instead of trapping. Nonzero, a mask
    /// (2^k - 1): an access whose offset and size fit in <see cref="WrapTailBytes"/> goes to
    /// (index &amp; mask) + offset, with no bounds check and no branch. Every such address is
    /// inside memory 0's mapping, which Attach requires to cover mask + 1 + WrapTailBytes
    /// bytes: an access never leaves the region this memory owns, but one past the memory's
    /// end reads or writes another of its bytes (or the unused reservation beyond its end)
    /// instead of trapping. For a memory that never grows (the kernel's: its minimum is its
    /// maximum), so that nothing written beyond its end ever becomes part of it. Other
    /// accesses (larger offsets, bulk operations, other memories) are checked as always.
    /// </summary>
    public long WrapMask { get; init; }

    /// <summary>
    /// Computerwelt: memory 0 never changes size or moves in any instance this code serves:
    /// its maximum is its size, so memory.grow always fails, and its storage is never
    /// replaced. The compiler then reads its base and size once, on entry, rather than again
    /// after every call (a callee may grow a memory that can grow). Attaching an instance
    /// whose memory 0 could grow is refused (ModuleCompiler.Attach). The kernel's memory is
    /// one: its minimum is its maximum. The memory must be mapped (MappedMemory), whose
    /// address never changes.
    /// </summary>
    public bool FixedMemory0 { get; init; }

    /// <summary>The reservation a wrapping memory needs beyond mask + 1: the largest offset plus size that wraps.</summary>
    public const long WrapTailBytes = 1 << 20;

    /// <summary>The mapping a memory of <paramref name="bytes"/> needs to wrap: the next power of two, plus the tail.</summary>
    public static long WrapCapacity(long bytes) => (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)bytes) + WrapTailBytes;

    /// <summary>The mask for a memory of <paramref name="bytes"/> (see <see cref="WrapMask"/>).</summary>
    public static long WrapMaskFor(long bytes) => (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)bytes) - 1;

    /// <summary>Where tiered functions are emitted (a persisted space: WasmCodeImage).</summary>
    internal WasmCodeSpace Space { get; init; } = WasmCodeSpace.Runtime;

    /// <summary>Whether a function is emitted as a tiered method: its code was shared before, or it has not been compiled.</summary>
    internal bool EmitTiered(int functionIndex) => TieredJit && !_notTiered.ContainsKey(functionIndex);

    /// <summary>A function whose code turned out to be its instance's (or bailed out): later instances emit it as a DynamicMethod.</summary>
    internal void NotTiered(int functionIndex) => _notTiered.TryAdd(functionIndex, true);

    public int Count => _functions.Count;

    internal IEnumerable<KeyValuePair<int, Entry>> Entries => _functions;

    // The functions of a code image (WasmCodeImage), resolved to their methods on first use.
    Assembly? _image;
    IReadOnlyDictionary<int, WasmCodeImage.ImageFunction>? _imageFunctions;

    /// <summary>The functions a loaded code image holds (0: none loaded).</summary>
    public int ImageFunctions => _imageFunctions?.Count ?? 0;

    internal void AttachImage(Assembly image, IReadOnlyDictionary<int, WasmCodeImage.ImageFunction> functions)
    {
        _image = image;
        _imageFunctions = functions;
    }

    public Entry? TryGet(int functionIndex)
    {
        if (_functions.TryGetValue(functionIndex, out Entry? e)) return e;
        if (_imageFunctions is { } image && image.TryGetValue(functionIndex, out WasmCodeImage.ImageFunction? f))
        {
            return _functions.GetOrAdd(functionIndex, f.Resolve(_image!));
        }
        return null;
    }

    public void Add(int functionIndex, Entry entry) => _functions.TryAdd(functionIndex, entry);

    /// <summary>Installs every shared function into a new instance.</summary>
    internal void InstallInto(WasmInstanceData data)
    {
        if (_functions.IsEmpty) return;
        foreach (var (index, entry) in _functions)
        {
            WasmCode code = data.Code[index];
            if (code.Instance == data) code.InstallShared(entry);
        }
    }
}
