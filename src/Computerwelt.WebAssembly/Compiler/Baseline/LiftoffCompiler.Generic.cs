// Instructions compiled code delegates to the interpreter: the GC, SIMD,
// atomic, table and bulk-memory instructions without an IL fast path.
//
// Liftoff calls a builtin or the runtime for complex instructions (struct
// and array allocation, table and bulk-memory operations). V8Sharp calls the
// interpreter's implementation of the instruction itself: the operands go to
// the interpreter's operand stack, the instruction runs with an interpreter
// frame of the instance, and the results come back. The value kinds of
// operands and results come from V8's opcode signatures (wasm-opcodes.h) or,
// for GC instructions, from the types the immediates name.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Reflection;
using System.Runtime.Intrinsics;
using System.Reflection.Emit;
using Wacs.Core.Instructions.GC;
using Wacs.Core.Runtime;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;

using Label = System.Reflection.Emit.Label;

namespace Computerwelt.WebAssembly.Compiler.Baseline;

internal sealed partial class LiftoffCompiler
{
    static readonly MethodInfo s_dataContext = typeof(WasmInstanceData).GetProperty(nameof(WasmInstanceData.Context))!.GetMethod!;
    static readonly FieldInfo s_contextOpStack = typeof(ExecContext).GetField(nameof(ExecContext.OpStack))!;

    static MethodInfo OpStackMethod(string name) => typeof(OpStack).GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;

    static readonly MethodInfo[] s_push =
    [
        OpStackMethod(nameof(OpStack.PushI32)), OpStackMethod(nameof(OpStack.PushI64)),
        OpStackMethod(nameof(OpStack.PushF32)), OpStackMethod(nameof(OpStack.PushF64)),
        OpStackMethod(nameof(OpStack.PushValue)), OpStackMethod(nameof(OpStack.PushValue)),
    ];

    static readonly MethodInfo[] s_pop =
    [
        OpStackMethod(nameof(OpStack.PopI32)), OpStackMethod(nameof(OpStack.PopI64)),
        OpStackMethod(nameof(OpStack.PopF32)), OpStackMethod(nameof(OpStack.PopF64)),
        OpStackMethod(nameof(OpStack.PopAny)), OpStackMethod(nameof(OpStack.PopAny)),
    ];

    void LoadOpStack()
    {
        _il.Emit(OpCodes.Ldloc, _dataLocal);
        _il.Emit(OpCodes.Call, s_dataContext);
        _il.Emit(OpCodes.Ldfld, s_contextOpStack);
    }

    /// <summary>Runs the current instruction in the interpreter.</summary>
    void GenericInstruction(WasmKind[] operands, WasmKind[] results)
    {
        if (!_reachable) return;
        _genericCount++;
        _instanceSpecific = true;
        int k = AddConstant(_instructions[_instIndex]);
        int n = operands.Length;
        _asm.Settle(n);
        int first = _asm.Height - n;
        for (int i = 0; i < n; i++)
        {
            LoadOpStack();
            _asm.LoadSettled(first + i);
            if (operands[i] == WasmKind.S128) WasmValues.EmitToValue(_il, WasmKind.S128);
            _il.Emit(OpCodes.Call, s_push[(int)operands[i]]);
        }
        _asm.Drop(n);
        EmitStorePc();
        _il.Emit(OpCodes.Ldc_I4, k);
        EmitRuntimeCall(nameof(RuntimeWasm.ExecuteInstruction));
        for (int i = results.Length - 1; i >= 0; i--)
        {
            LoadOpStack();
            _il.Emit(OpCodes.Call, s_pop[(int)results[i]]);
            if (results[i] == WasmKind.S128) WasmValues.EmitFromValue(_il, WasmKind.S128);
            _il.Emit(OpCodes.Stloc, _asm.Slot(first + i, results[i]));
        }
        foreach (WasmKind kind in results) _asm.PushSlot(kind);
    }

    static WasmKind KindOfLetter(char c) => c switch
    {
        'i' => WasmKind.I32,
        'l' => WasmKind.I64,
        'f' => WasmKind.F32,
        'd' => WasmKind.F64,
        's' => WasmKind.S128,
        _ => throw new LiftoffBailout("signature " + c),
    };

    /// <summary>The operands and results of a V8 signature string ("i_il").</summary>
    static (WasmKind[] Operands, WasmKind[] Results) ParseSignature(string sig)
    {
        int bar = sig.IndexOf('_');
        string result = sig[..bar], operands = sig[(bar + 1)..];
        WasmKind[] r = result == "v" ? [] : [KindOfLetter(result[0])];
        var o = new WasmKind[operands == "v" ? 0 : operands.Length];
        for (int i = 0; i < o.Length; i++) o[i] = KindOfLetter(operands[i]);
        return (o, r);
    }

    // ---- GC ----------------------------------------------------------------------

    CompositeType TypeAt(uint index) => _module.Types[(TypeIdx)index].Expansion;

    WasmKind[] StructFields(uint type)
    {
        var st = (StructType)TypeAt(type);
        var kinds = new WasmKind[st.FieldTypes.Length];
        for (int i = 0; i < kinds.Length; i++) kinds[i] = WasmKinds.Of(st.FieldTypes[i].StorageType);
        return kinds;
    }

    WasmKind ArrayElement(uint type) => WasmKinds.Of(((ArrayType)TypeAt(type)).ElementType.StorageType);

    void GCOp(uint index)
    {
        const WasmKind I = WasmKind.I32, R = WasmKind.Ref;
        switch (index)
        {
            case 0x00: GenericInstruction(StructFields(ReadU32()), [R]); return;
            case 0x01: ReadU32(); GenericInstruction([], [R]); return;
            case 0x02:
            case 0x03:
            case 0x04:
            {
                uint type = ReadU32();
                uint field = ReadU32();
                GenericInstruction([R], [StructFields(type)[field]]);
                return;
            }
            case 0x05:
            {
                uint type = ReadU32();
                uint field = ReadU32();
                GenericInstruction([R, StructFields(type)[field]], []);
                return;
            }
            case 0x06: GenericInstruction([ArrayElement(ReadU32()), I], [R]); return;
            case 0x07: ReadU32(); GenericInstruction([I], [R]); return;
            case 0x08:
            {
                WasmKind element = ArrayElement(ReadU32());
                uint n = ReadU32();
                var operands = new WasmKind[n];
                Array.Fill(operands, element);
                GenericInstruction(operands, [R]);
                return;
            }
            case 0x09:
            case 0x0a:
                ReadU32();
                ReadU32();
                GenericInstruction([I, I], [R]);
                return;
            case 0x0b:
            case 0x0c:
            case 0x0d:
                GenericInstruction([R, I], [ArrayElement(ReadU32())]);
                return;
            case 0x0e: GenericInstruction([R, I, ArrayElement(ReadU32())], []); return;
            case 0x0f: GenericInstruction([R], [I]); return;
            case 0x10: GenericInstruction([R, I, ArrayElement(ReadU32()), I], []); return;
            case 0x11:
                ReadU32();
                ReadU32();
                GenericInstruction([R, I, R, I, I], []);
                return;
            case 0x12:
            case 0x13:
                ReadU32();
                ReadU32();
                GenericInstruction([R, I, I, I], []);
                return;
            case 0x14:
            case 0x15:
                ReadHeapType();
                GenericInstruction([R], [I]);
                return;
            case 0x16:
            case 0x17:
                ReadHeapType();
                GenericInstruction([R], [R]);
                return;
            case 0x18:
            case 0x19:
            {
                ReadU8();
                int depth = (int)ReadU32();
                ReadHeapType();
                ReadHeapType();
                BrOnCast(depth, onFail: index == 0x19);
                return;
            }
            case 0x1a:
            case 0x1b:
                GenericInstruction([R], [R]);
                return;
            case 0x1c: GenericInstruction([I], [R]); return;
            case 0x1d:
            case 0x1e:
                GenericInstruction([R], [I]);
                return;
        }
        Unsupported("GC opcode 0xfb" + index.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>br_on_cast / br_on_cast_fail: the cast test is the interpreter's.</summary>
    void BrOnCast(int depth, bool onFail)
    {
        if (!_reachable) return;
        Control target = ControlAt(depth);
        ValType targetType = _instructions[_instIndex] switch
        {
            InstBrOnCast b => b.TargetType,
            InstBrOnCastFail f => f.TargetType,
            _ => throw new LiftoffBailout("br_on_cast instruction"),
        };
        int k = AddConstant(targetType);
        _instanceSpecific = true;
        _asm.SpillAll(_asm.Height - 1);
        _asm.LoadSettled(_asm.Height - 1);
        _il.Emit(OpCodes.Ldarg_0);
        _il.Emit(OpCodes.Ldc_I4, k);
        _il.Emit(OpCodes.Call, RuntimeWasm.Method(nameof(RuntimeWasm.RefMatches)));
        Label fallThrough = _il.DefineLabel();
        _il.Emit(onFail ? OpCodes.Brtrue : OpCodes.Brfalse, fallThrough);
        EmitBranchFromSettled(target);
        _il.MarkLabel(fallThrough);
    }

    // ---- SIMD ----------------------------------------------------------------------

    void SimdOp(uint index)
    {
        WasmOpcode opcode = WasmOpcodes.Prefixed(WasmOpcodes.kSimdPrefix, index);
        string name = WasmOpcodes.OpcodeName(opcode);
        int memory = -1;
        ulong offset = 0;
        int lane = -1;
        long immLow = 0, immHigh = 0;
        switch (index)
        {
            case <= 0x0b or 0x5c or 0x5d:
                (memory, offset) = ReadMemArg();
                break;
            case >= 0x54 and <= 0x5b:
                (memory, offset) = ReadMemArg();
                lane = ReadU8();
                break;
            case 0x0c:
            case 0x0d:
                immLow = BitConverter.ToInt64(_bytes, _pos);
                immHigh = BitConverter.ToInt64(_bytes, _pos + 8);
                _pos += 16;
                break;
            case >= 0x15 and <= 0x22:
                lane = ReadU8();
                break;
        }
        if (name.Contains("f16", StringComparison.Ordinal))
        {
            Unsupported("fp16");
        }
        if (!_reachable) return;
        if (TryNativeSimd(index, opcode, memory, offset, lane, immLow, immHigh)) return;
        WasmKind[] operands, results;
        if (index == 0x0c)
        {
            (operands, results) = ([], [WasmKind.S128]);
        }
        else if (WasmOpcodes.Signature(opcode) is { } sig)
        {
            (operands, results) = ParseSignature(sig);
        }
        else if (name.Contains("extract_lane", StringComparison.Ordinal))
        {
            (operands, results) = ([WasmKind.S128], [LaneKind(name)]);
        }
        else if (name.Contains("replace_lane", StringComparison.Ordinal))
        {
            (operands, results) = ([WasmKind.S128, LaneKind(name)], [WasmKind.S128]);
        }
        else
        {
            Unsupported("SIMD opcode " + name);
            return;
        }
        if (memory >= 0 && IsMemory64(memory)) operands[0] = WasmKind.I64;
        GenericInstruction(operands, results);
    }

    static readonly MethodInfo s_simdConst = typeof(WasmSimd).GetMethod(nameof(WasmSimd.Const))!;

    // Computerwelt: lane accesses as Vector128's intrinsics, not WasmSimd's wrappers. RyuJIT
    // expands an intrinsic whatever its inlining budget; a wrapper is inlined only while the
    // budget lasts, and in a large method (kwemu's compiled regions: thousands of
    // instructions) it runs out, leaving a call that passes the vector through memory at
    // every lane extract and replace (kwemu's scalar floating point is lanes of v128).
    static readonly MethodInfo s_vAs = typeof(Vector128).GetMethod(nameof(Vector128.As))!;
    static readonly MethodInfo s_vGetElement = typeof(Vector128).GetMethod(nameof(Vector128.GetElement))!;
    static readonly MethodInfo s_vWithElement = typeof(Vector128).GetMethod(nameof(Vector128.WithElement))!;

    Dictionary<Type, LocalBuilder>? _laneTemps;

    bool LaneIntrinsic(WasmOpcode opcode, int lane)
    {
        (Type element, bool replace, WasmKind kind) = opcode switch
        {
            WasmOpcode.kExprI32x4ExtractLane => (typeof(int), false, WasmKind.I32),
            WasmOpcode.kExprI64x2ExtractLane => (typeof(long), false, WasmKind.I64),
            WasmOpcode.kExprF32x4ExtractLane => (typeof(float), false, WasmKind.F32),
            WasmOpcode.kExprF64x2ExtractLane => (typeof(double), false, WasmKind.F64),
            WasmOpcode.kExprI32x4ReplaceLane => (typeof(int), true, WasmKind.S128),
            WasmOpcode.kExprI64x2ReplaceLane => (typeof(long), true, WasmKind.S128),
            WasmOpcode.kExprF32x4ReplaceLane => (typeof(float), true, WasmKind.S128),
            WasmOpcode.kExprF64x2ReplaceLane => (typeof(double), true, WasmKind.S128),
            _ => (typeof(void), false, WasmKind.I32),
        };
        if (element == typeof(void)) return false;
        if (replace)
        {
            // v, x -> As<byte, T>(v).WithElement(lane, x).As<T, byte>()
            // One temporary per element type for the method (its value lives only here).
            _laneTemps ??= [];
            if (!_laneTemps.TryGetValue(element, out LocalBuilder? x)) _laneTemps[element] = x = _il.DeclareLocal(element);
            _asm.PopToStack(2);
            _il.Emit(OpCodes.Stloc, x);
            _il.Emit(OpCodes.Call, s_vAs.MakeGenericMethod(typeof(byte), element));
            _il.Emit(OpCodes.Ldc_I4, lane);
            _il.Emit(OpCodes.Ldloc, x);
            _il.Emit(OpCodes.Call, s_vWithElement.MakeGenericMethod(element));
            _il.Emit(OpCodes.Call, s_vAs.MakeGenericMethod(element, typeof(byte)));
        }
        else
        {
            _asm.PopToStack(1);
            _il.Emit(OpCodes.Call, s_vAs.MakeGenericMethod(typeof(byte), element));
            _il.Emit(OpCodes.Ldc_I4, lane);
            _il.Emit(OpCodes.Call, s_vGetElement.MakeGenericMethod(element));
        }
        _asm.PushStack(kind);
        return true;
    }

    static MethodInfo? SimdMethod(WasmOpcode opcode)
    {
        string? name = Enum.GetName(opcode);
        return name is null ? null : typeof(WasmSimd).GetMethod(name["kExpr".Length..], BindingFlags.Public | BindingFlags.Static);
    }

    /// <summary>
    /// The SIMD instructions with an IL implementation (WasmSimd.cs): those
    /// whose method exists, loads and stores. Returns false for the others.
    /// </summary>
    bool TryNativeSimd(uint index, WasmOpcode opcode, int memory, ulong offset, int lane, long immLow, long immHigh)
    {
        const WasmKind S = WasmKind.S128;
        switch (index)
        {
            case 0x0c: // v128.const
                _il.Emit(OpCodes.Ldc_I8, immLow);
                _il.Emit(OpCodes.Ldc_I8, immHigh);
                _il.Emit(OpCodes.Call, s_simdConst);
                _asm.PushStack(S);
                return true;
            case 0x0d: // i8x16.shuffle
                _asm.PopToStack(2);
                _il.Emit(OpCodes.Ldc_I8, immLow);
                _il.Emit(OpCodes.Ldc_I8, immHigh);
                _il.Emit(OpCodes.Call, s_simdConst);
                _il.Emit(OpCodes.Call, SimdMethod(opcode)!);
                _asm.PushStack(S);
                return true;
            case 0x00: // v128.load
                SimdLoad(memory, offset, 16, null, null);
                return true;
            case 0x0b: // v128.store
                SimdStore(memory, offset, 16, null, -1);
                return true;
            case >= 0x01 and <= 0x06: // v128.load8x8_s ... load32x2_u
                SimdLoad(memory, offset, 8, OpCodes.Ldind_I8, SimdMethod(opcode));
                return true;
            case 0x07:
                SimdLoad(memory, offset, 1, OpCodes.Ldind_U1, SimdMethod(opcode));
                return true;
            case 0x08:
                SimdLoad(memory, offset, 2, OpCodes.Ldind_U2, SimdMethod(opcode));
                return true;
            case 0x09:
            case 0x5c:
                SimdLoad(memory, offset, 4, OpCodes.Ldind_I4, SimdMethod(opcode));
                return true;
            case 0x0a:
            case 0x5d:
                SimdLoad(memory, offset, 8, OpCodes.Ldind_I8, SimdMethod(opcode));
                return true;
            case >= 0x54 and <= 0x57: // v128.loadN_lane
                return SimdLoadLane(memory, offset, index - 0x54, lane);
            case >= 0x58 and <= 0x5b: // v128.storeN_lane
                return SimdStoreLane(memory, offset, index - 0x58, lane);
        }
        if (lane >= 0 && LaneIntrinsic(opcode, lane)) return true;
        MethodInfo? method = SimdMethod(opcode);
        if (method is null) return false;
        ParameterInfo[] parameters = method.GetParameters();
        int operands = lane >= 0 ? parameters.Length - 1 : parameters.Length;
        _asm.PopToStack(operands);
        if (lane >= 0) _il.Emit(OpCodes.Ldc_I4, lane);
        _il.Emit(OpCodes.Call, method);
        Type ret = method.ReturnType;
        _asm.PushStack(ret == typeof(int) ? WasmKind.I32 : ret == typeof(long) ? WasmKind.I64 :
            ret == typeof(float) ? WasmKind.F32 : ret == typeof(double) ? WasmKind.F64 : S);
        return true;
    }

    static readonly MethodInfo s_extract8 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I8x16ExtractLaneU))!;
    static readonly MethodInfo s_extract16 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I16x8ExtractLaneU))!;
    static readonly MethodInfo s_extract32 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I32x4ExtractLane))!;
    static readonly MethodInfo s_extract64 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I64x2ExtractLane))!;
    static readonly MethodInfo s_replace8 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I8x16ReplaceLane))!;
    static readonly MethodInfo s_replace16 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I16x8ReplaceLane))!;
    static readonly MethodInfo s_replace32 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I32x4ReplaceLane))!;
    static readonly MethodInfo s_replace64 = typeof(WasmSimd).GetMethod(nameof(WasmSimd.I64x2ReplaceLane))!;

    /// <summary>A vector load: <paramref name="size"/> bytes, then <paramref name="convert"/> (none: the whole vector).</summary>
    void SimdLoad(int memory, ulong offset, int size, OpCode? load, MethodInfo? convert)
    {
        LocalBuilder address = _asm.Temp(WasmKind.I64);
        _asm.PopToStack(1);
        BoundsCheck(memory, offset, size, address);
        EmitMemoryPointer(memory, address);
        _il.Emit(OpCodes.Unaligned, (byte)1);
        if (load is { } op)
        {
            _il.Emit(op);
            _il.Emit(OpCodes.Call, convert!);
        }
        else
        {
            _il.Emit(OpCodes.Ldobj, typeof(Vector128<byte>));
        }
        _asm.PushStack(WasmKind.S128);
    }

    void SimdStore(int memory, ulong offset, int size, OpCode? store, int lane)
    {
        LocalBuilder address = _asm.Temp(WasmKind.I64);
        LocalBuilder value = _asm.Temp(WasmKind.S128);
        _asm.PopToStack(2);
        _il.Emit(OpCodes.Stloc, value);
        BoundsCheck(memory, offset, size, address);
        EmitMemoryPointer(memory, address);
        _il.Emit(OpCodes.Ldloc, value);
        _il.Emit(OpCodes.Unaligned, (byte)1);
        _il.Emit(OpCodes.Stobj, typeof(Vector128<byte>));
    }

    bool SimdLoadLane(int memory, ulong offset, uint width, int lane)
    {
        (int size, OpCode load, MethodInfo replace) = width switch
        {
            0 => (1, OpCodes.Ldind_U1, s_replace8),
            1 => (2, OpCodes.Ldind_U2, s_replace16),
            2 => (4, OpCodes.Ldind_I4, s_replace32),
            _ => (8, OpCodes.Ldind_I8, s_replace64),
        };
        LocalBuilder address = _asm.Temp(WasmKind.I64);
        LocalBuilder vector = _asm.Temp(WasmKind.S128);
        _asm.PopToStack(2);
        _il.Emit(OpCodes.Stloc, vector);
        BoundsCheck(memory, offset, size, address);
        _il.Emit(OpCodes.Ldloc, vector);
        EmitMemoryPointer(memory, address);
        _il.Emit(OpCodes.Unaligned, (byte)1);
        _il.Emit(load);
        _il.Emit(OpCodes.Ldc_I4, lane);
        _il.Emit(OpCodes.Call, replace);
        _asm.PushStack(WasmKind.S128);
        return true;
    }

    bool SimdStoreLane(int memory, ulong offset, uint width, int lane)
    {
        (int size, OpCode store, MethodInfo extract) = width switch
        {
            0 => (1, OpCodes.Stind_I1, s_extract8),
            1 => (2, OpCodes.Stind_I2, s_extract16),
            2 => (4, OpCodes.Stind_I4, s_extract32),
            _ => (8, OpCodes.Stind_I8, s_extract64),
        };
        LocalBuilder address = _asm.Temp(WasmKind.I64);
        LocalBuilder vector = _asm.Temp(WasmKind.S128);
        _asm.PopToStack(2);
        _il.Emit(OpCodes.Stloc, vector);
        BoundsCheck(memory, offset, size, address);
        EmitMemoryPointer(memory, address);
        _il.Emit(OpCodes.Ldloc, vector);
        _il.Emit(OpCodes.Ldc_I4, lane);
        _il.Emit(OpCodes.Call, extract);
        _il.Emit(OpCodes.Unaligned, (byte)1);
        _il.Emit(store);
        return true;
    }

    static WasmKind LaneKind(string name) => name[..5] switch
    {
        "i8x16" or "i16x8" or "i32x4" => WasmKind.I32,
        "i64x2" => WasmKind.I64,
        "f32x4" => WasmKind.F32,
        "f64x2" => WasmKind.F64,
        _ => throw new LiftoffBailout("lane " + name),
    };

    // ---- Atomics ---------------------------------------------------------------------
    //
    // LiftoffCompiler::AtomicLoadMem, AtomicStoreMem, AtomicBinop,
    // AtomicCompareExchange, AtomicWait, AtomicNotify and AtomicFence: the
    // bounds check, then the alignment check (an atomic access must be
    // naturally aligned), then the access through RuntimeWasm's atomic
    // helpers (RuntimeWasm.Atomics.cs), or a volatile load inline.

    /// <summary>Per position in a group of seven: the access width and whether the value is an i64.</summary>
    static readonly (int Size, bool Wide)[] s_atomicShapes =
        [(4, false), (8, true), (1, false), (2, false), (1, true), (2, true), (4, true)];

    static readonly string[] s_atomicRmwNames = ["Add", "Sub", "And", "Or", "Xor", "Xchg", "Cmpxchg"];

    void AtomicOp(uint index)
    {
        WasmOpcode opcode = WasmOpcodes.Prefixed(WasmOpcodes.kAtomicPrefix, index);
        if (index == 0x03)
        {
            ReadU8();
            if (!_reachable) return;
            _il.Emit(OpCodes.Call, RuntimeWasm.Method(nameof(RuntimeWasm.AtomicFence)));
            return;
        }
        if (index > 0x4e || (index > 0x02 && index < 0x10)) Unsupported("atomic opcode " + WasmOpcodes.OpcodeName(opcode));
        var (memory, offset) = ReadMemArg();
        if (!_reachable) return;
        const WasmKind I = WasmKind.I32, L = WasmKind.I64;
        LocalBuilder address = _asm.Temp(L);
        switch (index)
        {
            case 0x00: // memory.atomic.notify (address, count) -> woken
            {
                _asm.PopToStack(2);
                LocalBuilder count = _asm.Temp(I);
                _il.Emit(OpCodes.Stloc, count);
                AtomicAddress(memory, offset, 4, address);
                _il.Emit(OpCodes.Ldloc, address);
                _il.Emit(OpCodes.Ldloc, count);
                _il.Emit(OpCodes.Ldc_I4, memory);
                EmitRuntimeCall(nameof(RuntimeWasm.AtomicNotify));
                _asm.PushStack(I);
                return;
            }
            case 0x01: // memory.atomic.wait32 (address, expected, timeout) -> 0 ok, 1 timed out, 2 not equal
            case 0x02: // memory.atomic.wait64
            {
                bool wide = index == 0x02;
                _asm.PopToStack(3);
                LocalBuilder timeout = _asm.Temp(L);
                LocalBuilder expected = _asm.Temp(wide ? L : I);
                _il.Emit(OpCodes.Stloc, timeout);
                _il.Emit(OpCodes.Stloc, expected);
                AtomicAddress(memory, offset, wide ? 8 : 4, address);
                _il.Emit(OpCodes.Ldloc, address);
                _il.Emit(OpCodes.Ldloc, expected);
                _il.Emit(OpCodes.Ldloc, timeout);
                _il.Emit(OpCodes.Ldc_I4, memory);
                EmitRuntimeCall(wide ? nameof(RuntimeWasm.AtomicWait64) : nameof(RuntimeWasm.AtomicWait32));
                // Another thread may have grown a shared memory meanwhile.
                ReloadMemories();
                _asm.PushStack(I);
                return;
            }
        }
        if (index <= 0x16)
        {
            // Loads: a volatile load (acquire; with stores that are exchanges, sequentially consistent).
            (int size, bool wide) = s_atomicShapes[index - 0x10];
            _asm.PopToStack(1);
            AtomicAddress(memory, offset, size, address);
            EmitMemoryPointer(memory, address);
            _il.Emit(OpCodes.Volatile);
            _il.Emit(size switch { 1 => OpCodes.Ldind_U1, 2 => OpCodes.Ldind_U2, 4 => wide ? OpCodes.Ldind_U4 : OpCodes.Ldind_I4, _ => OpCodes.Ldind_I8 });
            if (wide && size < 8) _il.Emit(OpCodes.Conv_U8);
            _asm.PushStack(wide ? L : I);
            return;
        }
        if (index <= 0x1d)
        {
            (int size, bool wide) = s_atomicShapes[index - 0x17];
            _asm.PopToStack(2);
            LocalBuilder value = _asm.Temp(wide ? L : I);
            _il.Emit(OpCodes.Stloc, value);
            AtomicAddress(memory, offset, size, address);
            EmitMemoryPointer(memory, address);
            _il.Emit(OpCodes.Ldloc, value);
            if (wide && size < 8) _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Call, RuntimeWasm.Method("AtomicStore" + (size * 8).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return;
        }
        {
            int group = (int)(index - 0x1e) / 7;
            (int size, bool wide) = s_atomicShapes[(index - 0x1e) % 7];
            bool cmpxchg = group == 6;
            WasmKind kind = wide ? L : I;
            bool narrow = wide && size < 8;
            _asm.PopToStack(cmpxchg ? 3 : 2);
            LocalBuilder value = _asm.Temp(kind);
            _il.Emit(OpCodes.Stloc, value);
            LocalBuilder? expected = null;
            if (cmpxchg)
            {
                expected = _asm.Temp(kind);
                _il.Emit(OpCodes.Stloc, expected);
            }
            AtomicAddress(memory, offset, size, address);
            EmitMemoryPointer(memory, address);
            if (expected is not null)
            {
                _il.Emit(OpCodes.Ldloc, expected);
                if (narrow) _il.Emit(OpCodes.Conv_I4);
            }
            _il.Emit(OpCodes.Ldloc, value);
            if (narrow) _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Call, RuntimeWasm.Method("Atomic" + s_atomicRmwNames[group] + (size * 8).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            // The old value, zero-extended (the helpers of narrow cells return it so).
            if (narrow) _il.Emit(OpCodes.Conv_U8);
            _asm.PushStack(kind);
        }
    }

    /// <summary>The address on the IL stack, checked in bounds and aligned to <paramref name="size"/>, into <paramref name="address"/>.</summary>
    void AtomicAddress(int memory, ulong offset, int size, LocalBuilder address)
    {
        BoundsCheck(memory, offset, size, address);
        if (size == 1) return;
        Label aligned = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, address);
        _il.Emit(OpCodes.Ldc_I8, (long)(size - 1));
        _il.Emit(OpCodes.And);
        _il.Emit(OpCodes.Ldc_I8, 0L);
        _il.Emit(OpCodes.Beq, aligned);
        EmitTrap(MessageTemplate.WasmTrapUnalignedAccess);
        _il.MarkLabel(aligned);
    }
}
