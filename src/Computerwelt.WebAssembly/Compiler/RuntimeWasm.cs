// The runtime functions and builtins compiled wasm code calls: the parts of
// src/runtime/runtime-wasm.cc (Runtime_ThrowWasmError, Runtime_WasmStackGuard,
// Runtime_WasmMemoryGrow, Runtime_WasmThrow, Runtime_WasmReThrow,
// Runtime_WasmFunctionTableGet...), the builtins of builtins-wasm-gen.cc and
// wasm.tq that Liftoff calls (the conversions with traps, memory.copy and
// memory.fill), and the C fallbacks of src/wasm/wasm-external-refs.cc
// (float rounding, 64-bit division).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

namespace Computerwelt.WebAssembly.Compiler;

public static partial class RuntimeWasm
{
    /// <summary>
    /// The method a helper's method group names, for compiled code to call: bound by the C#
    /// compiler (a typo or an overload is a build error), not looked up by name.
    /// </summary>
    internal static MethodInfo Method(Delegate helper) => helper.Method;

    // ---- Frames, stack and interrupts --------------------------------------------------

    /// <summary>The frames of the current wasm call stack, with this frame at <paramref name="pc"/>.</summary>
    static WasmStackFrame[] SnapshotAt(WasmCode code, int pc, InstructionBase? instruction = null)
    {
        WasmInstanceData data = code.Instance!;
        CompiledFrames frames = data.Frames;
        // Code without a frame gets one for the trap (it is left there: whoever
        // catches the exception restores the frame count it had).
        if (code.Frameless) PushFramelessFrame(code, frames, pc);
        else if (frames.Sp > 0) frames.Pc[frames.Sp - 1] = pc;
        WasmStackFrame[] snapshot = data.Context.SnapshotCallStack();
        if (instruction != null && snapshot.Length > 0)
        {
            WasmStackFrame top = snapshot[0];
            snapshot[0] = new WasmStackFrame(top.FuncAddr, instruction, top.ResumeContinuationAddress, top.Pc, top.Inlined);
        }
        return snapshot;
    }

    /// <summary>
    /// The stack check of a function's prologue (Runtime_WasmStackGuard): the
    /// frame count reached its limit, or the frame was entered at native
    /// stack address <paramref name="address"/> (0: not known) below its
    /// thread's <see cref="CompiledFrames.StackLimit"/>.
    /// TryEnsureSufficientExecutionStack keeps 64 KiB or more in reserve, so
    /// a frame entered up to 16 KiB below an address where it succeeded has
    /// room for the frames of functions of fewer than 1024 locals (the ones
    /// that check this way).
    /// </summary>
    public static void StackCheck(WasmCode code, int sp, nuint address)
    {
        const uint kStackWindow = 16 * 1024;
        WasmInstanceData data = code.Instance!;
        CompiledFrames frames = data.Frames;
        bool room = RuntimeHelpers.TryEnsureSufficientExecutionStack();
        if (room && address > kStackWindow) frames.StackLimit = address - kStackWindow;
        if ((uint)sp >= (uint)frames.Limit || !room)
        {
            // V8 reports the overflow at the entry of the function that
            // could not be entered (WasmRuntimeException.CalleeFuncAddr).
            throw new WasmRuntimeException("Runtime call stack exhausted", data.Context.SnapshotCallStack())
            {
                CalleeFuncAddr = code.Address.Value,
            };
        }
    }

    /// <summary>The interrupt check of loops (Runtime_WasmStackGuard): serves pending interrupts.</summary>
    public static void HandleInterrupts(WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        CompiledFrames frames = data.Frames;
        if (code.Frameless)
        {
            int sp = PushFramelessFrame(code, frames, pc);
            try
            {
                data.StackGuard.HandleInterrupts();
            }
            finally
            {
                frames.Sp = sp;
            }
            return;
        }
        frames.Pc[frames.Sp - 1] = pc;
        data.StackGuard.HandleInterrupts();
    }

    /// <summary>
    /// Records the frame of code that keeps none (LiftoffCompiler.Frameless) at
    /// <paramref name="pc"/>, for a runtime function that reads the frames; returns
    /// the frame count to restore. Its caller's frame is below it, as it would be.
    /// </summary>
    internal static int PushFramelessFrame(WasmCode code, CompiledFrames frames, int pc)
    {
        int sp = frames.Sp;
        // A frameless function enters without the stack check, so its frame can be the one past
        // the limit: the arrays keep a slot for it (MaxFrames + 1), and it never calls anything
        // that keeps a frame, so there is at most one. Using it reports the trap or serves the
        // interrupt where it happened instead of a stack overflow one frame late.
        if ((uint)sp > (uint)CompiledFrames.MaxFrames)
        {
            throw new WasmRuntimeException("Runtime call stack exhausted", code.Instance!.Context.SnapshotCallStack())
            {
                CalleeFuncAddr = code.Address.Value,
            };
        }
        frames.Func[sp] = code.Address.Value;
        frames.Pc[sp] = pc;
        frames.Sp = sp + 1;
        return sp;
    }

    // ---- Traps ----------------------------------------------------------------------

    /// <summary>Runtime_ThrowWasmError: a trap with V8's message.</summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ThrowTrap(int template, WasmCode code, int pc)
    {
        var trap = new WasmTemplateTrapException((MessageTemplate)template, MessageFormatter.TemplateString((MessageTemplate)template))
        {
            WasmFrames = SnapshotAt(code, pc),
        };
        throw trap;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Trap(MessageTemplate template, WasmCode code, int pc) => ThrowTrap((int)template, code, pc);

    // ---- Memory -------------------------------------------------------------------------

    /// <summary>The effective address of a memory64 access, or a trap.</summary>
    public static long EffectiveAddress64(long index, long offset, int size, long memorySize, WasmCode code, int pc)
    {
        ulong ea = (ulong)index + (ulong)offset;
        if (ea < (ulong)index || ea > (ulong)memorySize || (ulong)memorySize - ea < (ulong)size)
        {
            Trap(MessageTemplate.WasmTrapMemOutOfBounds, code, pc);
        }
        return (long)ea;
    }

    /// <summary>Runtime_WasmMemoryGrow: the old size in pages, or -1.</summary>
    public static long MemoryGrow(long delta, int memory, WasmCode code, int pc)
    {
        MemoryInstance mem = code.Instance!.Memories[memory];
        if (delta < 0) return -1;
        try
        {
            return mem.GrowReturningOldSize(delta);
        }
        catch (OutOfMemoryException)
        {
            return -1;
        }
    }

    /// <summary>memory.copy (Liftoff: the MemoryCopy builtin).</summary>
    public static void MemoryCopy(long dst, long src, long n, int dstMemory, int srcMemory, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        MemoryInstance d = data.Memories[dstMemory], s = data.Memories[srcMemory];
        ulong dLen = d.ByteLength, sLen = s.ByteLength;
        if ((ulong)dst > dLen || dLen - (ulong)dst < (ulong)n || (ulong)src > sLen || sLen - (ulong)src < (ulong)n)
        {
            Trap(MessageTemplate.WasmTrapMemOutOfBounds, code, pc);
        }
        if (n == 0) return;
        // Computerwelt: memmove over the storage, mapped or managed (n may pass 2 GiB on a memory64).
        ref byte from = ref Unsafe.Add(ref s.Base, (nint)src), to = ref Unsafe.Add(ref d.Base, (nint)dst);
        if (n <= int.MaxValue)
        {
            MemoryMarshal.CreateReadOnlySpan(ref from, (int)n).CopyTo(MemoryMarshal.CreateSpan(ref to, (int)n));
            return;
        }
        bool backward = (ulong)dst > (ulong)src && ReferenceEquals(s, d);
        for (long done = 0; done < n;)
        {
            int chunk = (int)Math.Min(n - done, 1L << 30);
            long at = backward ? n - done - chunk : done;
            MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref from, (nint)at), chunk)
                .CopyTo(MemoryMarshal.CreateSpan(ref Unsafe.Add(ref to, (nint)at), chunk));
            done += chunk;
        }
    }

    /// <summary>memory.fill (Liftoff: the MemoryFill builtin).</summary>
    public static void MemoryFill(long dst, int value, long n, int memory, WasmCode code, int pc)
    {
        MemoryInstance m = code.Instance!.Memories[memory];
        ulong len = m.ByteLength;
        if ((ulong)dst > len || len - (ulong)dst < (ulong)n)
        {
            Trap(MessageTemplate.WasmTrapMemOutOfBounds, code, pc);
        }
        if (n == 0) return;
        for (long done = 0; done < n;)
        {
            int chunk = (int)Math.Min(n - done, 1L << 30);
            m.Span(dst + done, chunk).Fill((byte)value);
            done += chunk;
        }
    }

    // ---- Calls ---------------------------------------------------------------------------

    /// <summary>
    /// call_indirect through the site's inline cache: the cached target if
    /// the table entry is the function the cache holds (its signature was
    /// checked when it was cached), else the full dispatch, which records the
    /// target as feedback and caches it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Delegate CallIndirectTarget(long index, List<Value> elements, Baseline.WasmCallSite site, WasmCode code, int pc)
    {
        if ((ulong)index < (ulong)elements.Count)
        {
            long ptr = CollectionsMarshal.AsSpan(elements)[(int)index].Data.Ptr;
            if (ptr == site.CachedPtr)
            {
                site.Hits++;
                return site.CachedTarget!.Entry;
            }
            // A megamorphic site into other instances (kwemu's dispatch into its compiled
            // blocks): the table's side array, Wasmtime's funcref array with its type ids. An
            // entry holds while its slot holds the function it was made for, it was checked
            // against the site's canonical type, and its code was not released.
            if (site.Table is { } table)
            {
                CallTarget?[] targets = table.CallTargets;
                if ((ulong)index < (ulong)targets.Length && targets[(int)index] is { } t &&
                    t.Ptr == ptr && ReferenceEquals(t.Type, site.ExpectedType!.Canonical) && !t.Code.Released)
                {
                    return t.Code.Entry;
                }
            }
        }
        return CallIndirectMiss(index, elements, site, code, pc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Delegate CallIndirectMiss(long index, List<Value> elements, Baseline.WasmCallSite site, WasmCode code, int pc)
    {
        // A megamorphic site whose targets are another instance's functions
        // (kwemu's dispatch into its compiled blocks): a function seen with
        // the site's type already needs no type check, and such a target
        // counts for no inlining feedback.
        if ((ulong)index < (ulong)elements.Count && site.ExpectedType is { } seenType)
        {
            long ptr = CollectionsMarshal.AsSpan(elements)[(int)index].Data.Ptr;
            // The same canonical type (iso-recursive equivalence; a subtype goes the slow
            // way). kwemu's blocks are each a module of their own, so a block's type is
            // another DefType at every site that calls it (the kernel's, and with chaining
            // each block's), and one cached type would not do: they share the canonical one.
            if ((ulong)ptr <= int.MaxValue && code.Engine.FindCode(new FuncAddr((int)ptr)) is { DefType: { } actual } known &&
                (ReferenceEquals(known.LastMatchedType, seenType) || ReferenceEquals(actual.Canonical, seenType.Canonical)) && known.Instance != code.Instance)
            {
                site.RecordOther(ptr, known);
                RememberTarget(index, elements, site, ptr, known, seenType.Canonical, code);
                return known.Entry;
            }
        }
        return CallIndirectSlow(index, elements, site, code, pc);
    }

    static Delegate CallIndirectSlow(long index, List<Value> elements, Baseline.WasmCallSite site, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        if ((ulong)index >= (ulong)elements.Count)
        {
            Trap(MessageTemplate.WasmTrapTableOutOfBounds, code, pc);
        }
        Value r = elements[(int)index];
        if (r.IsNullRef)
        {
            Trap(MessageTemplate.WasmTrapNullFunc, code, pc);
        }
        WasmCode target = data.Engine.CodeAt(r.GetFuncAddr(data.Module.Types));
        DefType expected = site.ExpectedType ?? data.Module.Types[(TypeIdx)(uint)site.TypeIndex];
        if (!ReferenceEquals(target.LastMatchedType, expected) && (target.DefType is not { } d || !ReferenceEquals(d.Canonical, expected.Canonical)))
        {
            if (!SignatureCheck.Matches(target.Function, expected, data.Module.Types)) Trap(MessageTemplate.WasmTrapFuncSigMismatch, code, pc);
            target.LastMatchedType = expected;
        }
        site.ExpectedType ??= expected;
        site.Record(r.Data.Ptr, target, data);
        if (target.Instance is { } other && other != data) RememberTarget(index, elements, site, r.Data.Ptr, target, site.ExpectedType.Canonical, code);
        return target.Entry;
    }

    /// <summary>COMPUTERWELT_WASM_NO_CALL_TARGETS=1: no side arrays (for measuring them).</summary>
    static readonly bool s_noCallTargets = Environment.GetEnvironmentVariable("COMPUTERWELT_WASM_NO_CALL_TARGETS") == "1";

    /// <summary>
    /// Records a target of another instance in the side array of the table a site calls
    /// through (<see cref="CallIndirectTarget"/>), finding the table the first time.
    /// </summary>
    static void RememberTarget(long index, List<Value> elements, Baseline.WasmCallSite site, long ptr, WasmCode target, CanonicalType type, WasmCode code)
    {
        if (s_noCallTargets) return;
        TableInstance? table = site.Table;
        if (table is null)
        {
            foreach (TableInstance t in code.Instance!.Tables)
            {
                if (ReferenceEquals(t.Elements, elements)) table = t;
            }
            if (table is null) return;
            site.Table = table;
        }
        CallTarget?[] targets = Volatile.Read(ref table.CallTargets);
        if ((ulong)index >= (ulong)targets.Length)
        {
            lock (table)
            {
                targets = table.CallTargets;
                if ((ulong)index >= (ulong)targets.Length)
                {
                    int length = Math.Max(elements.Count, (int)index + 1);
                    Array.Resize(ref targets, length);
                    Volatile.Write(ref table.CallTargets, targets);
                }
            }
        }
        if (target.Released) return;
        targets[(int)index] = new CallTarget(ptr, target, type);
        target.Remembered(table, (int)index);
        // Released meanwhile: its entry is dropped here, as Release drops the ones it knows of.
        if (target.Released) target.ForgetRemembered();
    }

    /// <summary>
    /// The function address of call_indirect's table entry (speculative
    /// inlining's target check), or -1 if the index is out of bounds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long CallIndirectTargetAddress(long index, List<Value> elements)
    {
        return (ulong)index < (ulong)elements.Count ? CollectionsMarshal.AsSpan(elements)[(int)index].Data.Ptr : -1;
    }

    /// <summary>A function reference's address (a null reference's never names a function).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long FunctionAddressOf(Value function) => function.Data.Ptr;

    /// <summary>call_ref through the site's inline cache (see <see cref="CallIndirectTarget"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Delegate CallRefTarget(Value function, Baseline.WasmCallSite site, WasmCode code, int pc)
    {
        if (function.Data.Ptr == site.CachedPtr)
        {
            site.Hits++;
            return site.CachedTarget!.Entry;
        }
        return CallRefMiss(function, site, code, pc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Delegate CallRefMiss(Value function, Baseline.WasmCallSite site, WasmCode code, int pc)
    {
        if (function.IsNullRef)
        {
            Trap(MessageTemplate.WasmTrapNullDereference, code, pc);
        }
        WasmInstanceData data = code.Instance!;
        WasmCode target = data.Engine.CodeAt(function.GetFuncAddr(data.Module.Types));
        site.Record(function.Data.Ptr, target, data);
        return target.Entry;
    }

    /// <summary>Runtime_WasmTriggerTierUp: the function's tiering budget ran out.</summary>
    public static void TriggerTierUp(WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        data.Frames.Pc[data.Frames.Sp - 1] = pc;
        code.TierUp();
    }

    /// <summary>
    /// Calls a function with <see cref="Value"/>s: a host function directly,
    /// a wasm function in the interpreter (the compiler bailed out on it).
    /// The results are written to <paramref name="results"/> (its length: the
    /// function's result arity).
    /// </summary>
    internal static void CallWithValues(WasmCode code, ExecContext context, ReadOnlySpan<Value> args, Span<Value> results)
    {
        WasmEngine engine = code.Engine;
        // The interpreter's frames are deep on the native stack: check it here,
        // between compiled code and the interpreter.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new WasmRuntimeException("Runtime call stack exhausted", context.SnapshotCallStack())
            {
                CalleeFuncAddr = code.Address.Value,
            };
        }
        if (code.Function is HostFunction host)
        {
            if (host.Span is { } span)
            {
                span(context, args, results);
                return;
            }
            if (host.Raw is { } raw)
            {
                // The array convention: arrays of the call's own, which the host may keep.
                var resultArray = new Value[results.Length];
                raw(context, args.ToArray(), resultArray);
                resultArray.CopyTo(results);
                return;
            }
        }
        try
        {
            engine.Runtime.Invoke(code.Address, args, results);
        }
        catch (UnhandledWasmException e)
        {
            throw new WasmHostException(e.ExnRef);
        }
    }

    // ---- References -----------------------------------------------------------------------

    public static int RefIsNull(Value value) => value.IsNullRef ? 1 : 0;

    public static bool RefIsNullBool(Value value) => value.IsNullRef;

    public static Value RefAsNonNull(Value value, WasmCode code, int pc)
    {
        if (value.IsNullRef) Trap(MessageTemplate.WasmTrapNullDereference, code, pc);
        return value;
    }

    /// <summary>br_on_cast's test: the value matches the target type (constants[k]).</summary>
    public static bool RefMatches(Value value, WasmCode code, int k) =>
        ((ValType)code.Constants[k]).Matches(value, code.Instance!.Module.Types);

    public static Value V128Zero() => new(new V128(0, 0, 0, 0));

    // ---- Instructions run by the interpreter ------------------------------------------------

    /// <summary>
    /// Runs instruction constants[k] in the interpreter, with its operands on
    /// the operand stack (see LiftoffCompiler.Generic.cs).
    /// </summary>
    public static void ExecuteInstruction(int k, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        ExecContext ctx = data.Context;
        var instruction = (InstructionBase)code.Constants[k];
        Frame saved = ctx.Frame;
        ctx.Frame = data.InterpreterFrame;
        try
        {
            instruction.Execute(ctx);
        }
        catch (TrapException e) when (e.WasmFrames == null)
        {
            ctx.Frame = saved;
            e.WasmFrames = SnapshotAt(code, pc, instruction);
            throw;
        }
        catch (WasmRuntimeException e) when (e.WasmFrames == null)
        {
            ctx.Frame = saved;
            e.WasmFrames = SnapshotAt(code, pc, instruction);
            throw;
        }
        finally
        {
            ctx.Frame = saved;
        }
    }

    // ---- Exceptions -------------------------------------------------------------------------

    /// <summary>Runtime_WasmThrow: throws a new exception of tag <paramref name="tag"/>.</summary>
    [DoesNotReturn]
    public static void Throw(Value[] payload, int tag, WasmCode code, int pc)
    {
        WasmInstanceData data = code.Instance!;
        data.Frames.Pc[data.Frames.Sp - 1] = pc;
        var fields = new Stack<Value>(payload.Length);
        for (int i = payload.Length - 1; i >= 0; i--) fields.Push(payload[i]);
        Store store = data.Engine.Store;
        ExnAddr address = store.AllocateExn(data.Tags[tag], fields);
        throw new WasmHostException(new Value(ValType.Exn, store[address]));
    }

    /// <summary>throw_ref: rethrows an exnref (traps on null).</summary>
    [DoesNotReturn]
    public static void ThrowRef(Value exnref, WasmCode code, int pc)
    {
        if (exnref.IsNullRef || exnref.GcRef is not ExnInstance)
        {
            Trap(MessageTemplate.WasmTrapRethrowNull, code, pc);
        }
        throw new WasmHostException(exnref);
    }

    /// <summary>Runtime_WasmReThrow: the legacy rethrow of a caught exception.</summary>
    [DoesNotReturn]
    public static void Rethrow(WasmHostException exception, WasmCode code, int pc) =>
        throw new WasmHostException(exception.ExnRef);

    public static bool ExnTagIs(WasmHostException exception, WasmInstanceData data, int tag) =>
        exception.ExnRef.GcRef is ExnInstance exn && exn.Tag.Equals(data.Tags[tag]);

    /// <summary>Field <paramref name="index"/> of the exception's payload.</summary>
    public static Value ExnField(WasmHostException exception, int index)
    {
        var exn = (ExnInstance)exception.ExnRef.GcRef!;
        int i = 0;
        foreach (Value v in exn.Fields)
        {
            if (i++ == index) return v;
        }
        throw new InvalidOperationException("exception field " + index);
    }

    public static Value ExnRefOf(WasmHostException exception) => exception.ExnRef;

    /// <summary>
    /// The filter of a try or try_table handler: whether it takes
    /// <paramref name="exception"/> (a wasm exception one of its catches
    /// takes, not passed on by a delegate, not thrown by a callee this frame
    /// tail-called).
    /// </summary>
    public static bool HandlerFilter(object exception, WasmCode code, int tagsConstant, int sp, int tryId, bool tailCall)
    {
        if (tailCall || exception is not WasmHostException e || SkipsHandler(e, sp, tryId)) return false;
        WasmInstanceData data = code.Instance!;
        foreach (int tag in (List<int>)code.Constants[tagsConstant])
        {
            if (tag < 0 || ExnTagIs(e, data, tag)) return true;
        }
        return false;
    }

    /// <summary>The filter of a legacy delegate: marks the exception for its target and declines it.</summary>
    public static bool DelegateFilter(object exception, int sp, int targetTryId)
    {
        if (exception is WasmHostException e) MarkDelegated(e, sp, targetTryId);
        return false;
    }

    /// <summary>
    /// Whether a handler (try <paramref name="tryId"/> of the frame at
    /// <paramref name="sp"/>) must pass the exception on: a delegate in this
    /// frame sent it to another try. The target clears the mark.
    /// </summary>
    public static bool SkipsHandler(WasmHostException exception, int sp, int tryId)
    {
        if (exception.DelegateFrame != sp) return false;
        if (exception.DelegateTarget == tryId)
        {
            exception.DelegateFrame = -1;
            return false;
        }
        return true;
    }

    /// <summary>A legacy delegate: marks the exception for the handlers of try <paramref name="targetTryId"/> (-1: the caller).</summary>
    public static void MarkDelegated(WasmHostException exception, int sp, int targetTryId)
    {
        exception.DelegateFrame = sp;
        exception.DelegateTarget = targetTryId;
    }
}

/// <summary>
/// A call_indirect target in a table's side array (<see cref="TableInstance.CallTargets"/>):
/// the function address its slot held, its code, and the canonical type it was checked against.
/// Immutable, so threads reading the array see a whole entry or none.
/// </summary>
public sealed class CallTarget(long ptr, WasmCode code, CanonicalType type)
{
    public readonly long Ptr = ptr;
    public readonly WasmCode Code = code;
    public readonly CanonicalType Type = type;
}
