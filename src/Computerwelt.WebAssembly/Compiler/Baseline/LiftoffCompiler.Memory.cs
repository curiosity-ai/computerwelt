// LiftoffCompiler::LoadMem, StoreMem, BoundsCheckMem, CurrentMemoryPages,
// MemoryGrow, GlobalGet and GlobalSet (src/wasm/baseline/liftoff-compiler.cc).
//
// V8 relies on guard regions (or an explicit check) and a trap handler for
// out-of-bounds accesses. V8Sharp's linear memory is a managed byte[] (see
// deviations.md): each access compares its end with the memory's size, kept
// with the array in IL locals and re-read after anything that can grow the
// memory (calls, memory.grow), and reads or writes through a managed pointer
// into the array, unaligned (V8's loads and stores are unaligned too).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types.Defs;

using Label = System.Reflection.Emit.Label;

namespace Computerwelt.WebAssembly.Compiler.Baseline;

internal sealed partial class LiftoffCompiler
{
    static readonly MethodInfo s_arrayDataReference = typeof(MemoryMarshal).GetMethods()
        .First(m => m.Name == nameof(MemoryMarshal.GetArrayDataReference) && m.IsGenericMethodDefinition)
        .MakeGenericMethod(typeof(byte));

    bool IsMemory64(int memory) => _data.Memories[memory].Type.Limits.AddressType == AddrType.I64;

    WasmKind AddressKind(int memory) => IsMemory64(memory) ? WasmKind.I64 : WasmKind.I32;

    WasmKind TableAddressKind(int table) =>
        _data.Tables[table].Type.Limits.AddressType == AddrType.I64 ? WasmKind.I64 : WasmKind.I32;

    /// <summary>Reads a memarg: the memory index and the offset.</summary>
    (int Memory, ulong Offset) ReadMemArg()
    {
        uint align = ReadU32();
        int memory = 0;
        if ((align & 0x40) != 0) memory = (int)ReadU32();
        ulong offset = ReadU64();
        return (memory, offset);
    }

    static readonly MethodInfo s_memoryBaseOf = typeof(MemoryInstance).GetMethod(nameof(MemoryInstance.BaseOf))!;

    /// <summary>
    /// Whether a function may keep memory <paramref name="memory"/>'s base and size in locals.
    /// A memory other threads grow may not; Computerwelt: a shared memory that cannot grow
    /// (its maximum is its size, already in storage that never moves) may: an SMP kernel's.
    /// </summary>
    bool MemoryCacheable(int memory)
    {
        MemoryInstance m = _data.Memories[memory];
        var l = m.Type.Limits;
        return !l.Shared || (l.Maximum is long max && max == l.Minimum && max * 65536 <= m.Capacity);
    }

    /// <summary>Loads memory <paramref name="memory"/>'s first byte (a ref: mapped or managed storage).</summary>
    void LoadMemoryBase(int memory)
    {
        _il.Emit(OpCodes.Ldloc, _dataLocal);
        _il.Emit(OpCodes.Ldfld, s_dataMemories);
        _il.Emit(OpCodes.Ldc_I4, memory);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(OpCodes.Call, s_memoryBaseOf);
    }

    /// <summary>Loads memory <paramref name="memory"/>'s size in bytes (an int64).</summary>
    void LoadMemorySize(int memory)
    {
        if (_memSize[memory] is { } cached)
        {
            _il.Emit(OpCodes.Ldloc, cached);
            return;
        }
        _il.Emit(OpCodes.Ldloc, _dataLocal);
        _il.Emit(OpCodes.Ldfld, s_dataMemories);
        _il.Emit(OpCodes.Ldc_I4, memory);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(OpCodes.Call, s_memoryByteLength);
        _il.Emit(OpCodes.Conv_U8);
    }

    /// <summary>
    /// BoundsCheckMem: the index on the IL stack becomes the effective
    /// address in <paramref name="address"/>, checked to have
    /// <paramref name="size"/> bytes in memory.
    /// </summary>
    /// <summary>
    /// The bytes memory <paramref name="memory"/> has at least, by the module's own declaration
    /// (its import's or its definition's minimum): every instance the compiled code serves
    /// has a memory that large or larger (instantiation checks the minimum, and memories
    /// never shrink), whatever this instance's memory is.
    /// </summary>
    long DeclaredMinimumBytes(int memory)
    {
        var repr = _data.Module.Repr;
        var imported = repr.ImportedMems;
        Wacs.Core.Types.MemoryType? type = memory < imported.Count ? imported[memory]
            : memory - imported.Count < repr.Memories.Count ? repr.Memories[memory - imported.Count] : null;
        long pages = type?.Limits.Minimum ?? 0;
        long declared = pages is > 0 and < (1L << 47) ? pages * 65536 : 0;
        // What the code's sharer vouches for (WasmSharedCode.MinimumMemoryBytes; Attach checks it).
        return memory == 0 ? Math.Max(declared, _data.SharedCode.MinimumMemoryBytes) : declared;
    }

    /// <summary>
    /// Whether an access wraps instead of being checked (WasmSharedCode.WrapMask): memory 0, a
    /// memory64, and offset + size inside the reservation's tail. The test cannot overflow: an
    /// offset near 2^64 would otherwise pass it and land before the mapping.
    /// </summary>
    bool Wraps(int memory, ulong offset, int size) =>
        memory == 0 && _data.SharedCode.WrapMask != 0 && IsMemory64(0) &&
        offset <= (ulong)WasmSharedCode.WrapTailBytes && (ulong)size <= (ulong)WasmSharedCode.WrapTailBytes - offset;

    void BoundsCheck(int memory, ulong offset, int size, LocalBuilder address)
    {
        if (Wraps(memory, offset, size) && _data.SharedCode.WrapMask is long mask)
        {
            // Computerwelt, opt-in (WasmSharedCode.WrapMask): (index & mask) + offset, inside the
            // memory's mapping whatever the index (Attach checked the mapping covers it), so no
            // check and no branch: the bounds checks were all of kwemu's mem gap to V8, which
            // checks none (its guard regions).
            _il.Emit(OpCodes.Ldc_I8, mask);
            _il.Emit(OpCodes.And);
            if (offset != 0)
            {
                _il.Emit(OpCodes.Ldc_I8, (long)offset);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Stloc, address);
            return;
        }
        if (IsMemory64(memory) && offset < 1UL << 32 && (long)offset + size - 1 < DeclaredMinimumBytes(memory))
        {
            // Computerwelt: the memory is never smaller than offset + size (its declared
            // minimum), so size - (offset + size - 1) is positive and the index is in bounds
            // exactly if it is below it: one subtraction and one unsigned compare, which
            // RyuJIT can share between the accesses of a method (the size is a local), where
            // the check below has to clamp that difference to 0 at every access.
            Label inBoundsMin = _il.DefineLabel();
            _il.Emit(OpCodes.Stloc, address);
            _il.Emit(OpCodes.Ldloc, address);
            LoadMemorySize(memory);
            _il.Emit(OpCodes.Ldc_I8, (long)offset + size - 1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Blt_Un, inBoundsMin);
            EmitTrap(MessageTemplate.WasmTrapMemOutOfBounds);
            _il.MarkLabel(inBoundsMin);
            if (offset != 0)
            {
                _il.Emit(OpCodes.Ldloc, address);
                _il.Emit(OpCodes.Ldc_I8, (long)offset);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, address);
            }
            return;
        }
        if (IsMemory64(memory) && offset < 1UL << 32)
        {
            // Computerwelt: inline, as the 32-bit check is (the helper call cost the wasm64
            // kernel a factor of two and more), and with one branch, as it is: the index is
            // in bounds if it is below the count of in-bounds indices, size - (offset + size)
            // + 1, taken as 0 when negative (a memory smaller than offset + size), so that
            // index + offset + size never has to be computed and cannot overflow 64 bits.
            // A branch and its trap are two basic blocks, which keeps a function of many
            // accesses under RyuJIT's limits as long as the 32-bit one, and costs RyuJIT
            // no more to compile.
            Label inBounds64 = _il.DefineLabel();
            _il.Emit(OpCodes.Stloc, address);
            _il.Emit(OpCodes.Ldloc, address);
            LoadMemorySize(memory);
            _il.Emit(OpCodes.Ldc_I8, (long)offset + size - 1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4, 63);
            _il.Emit(OpCodes.Shr);
            _il.Emit(OpCodes.Not);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Blt_Un, inBounds64);
            EmitTrap(MessageTemplate.WasmTrapMemOutOfBounds);
            _il.MarkLabel(inBounds64);
            if (offset != 0)
            {
                _il.Emit(OpCodes.Ldloc, address);
                _il.Emit(OpCodes.Ldc_I8, (long)offset);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, address);
            }
            return;
        }
        if (IsMemory64(memory))
        {
            // address + offset may overflow 64 bits: the helper checks.
            _il.Emit(OpCodes.Ldc_I8, (long)offset);
            _il.Emit(OpCodes.Ldc_I4, size);
            LoadMemorySize(memory);
            EmitRuntimeCall(RuntimeWasm.EffectiveAddress64);
            _il.Emit(OpCodes.Stloc, address);
            return;
        }
        // A 32-bit index plus a 32-bit offset fits in 64 bits.
        _il.Emit(OpCodes.Conv_U8);
        if (offset >= 1UL << 32)
        {
            // Out of bounds whatever the index (V8 traps statically).
            _il.Emit(OpCodes.Pop);
            EmitTrap(MessageTemplate.WasmTrapMemOutOfBounds);
            _il.Emit(OpCodes.Ldc_I8, 0L);
            _il.Emit(OpCodes.Stloc, address);
            return;
        }
        if (offset != 0)
        {
            _il.Emit(OpCodes.Ldc_I8, (long)offset);
            _il.Emit(OpCodes.Add);
        }
        _il.Emit(OpCodes.Stloc, address);
        Label inBounds = _il.DefineLabel();
        _il.Emit(OpCodes.Ldloc, address);
        _il.Emit(OpCodes.Ldc_I8, (long)size);
        _il.Emit(OpCodes.Add);
        LoadMemorySize(memory);
        _il.Emit(OpCodes.Ble_Un, inBounds);
        EmitTrap(MessageTemplate.WasmTrapMemOutOfBounds);
        _il.MarkLabel(inBounds);
    }

    // ---- Bounds checks implied by earlier ones ---------------------------------
    //
    // Computerwelt: V8 needs no bounds check with guard regions; this port
    // compares every access with the memory's size. Code that addresses
    // memory from a local it never writes (kwemu's compiled blocks load and
    // store the guest registers at fixed offsets from the cpu pointer) does
    // without most of them: the first access checks the extent of the run
    // of accesses that follows it with nothing observable in between (a
    // trap there is a trap at the first access), and a later access within
    // an extent already checked, by code that ran before it on every path
    // (earlier at the same or an outer block level), is not checked again.
    // Memories never shrink, so a check stays true.

    readonly record struct BoundsFact(int Memory, int Local, long Extent, int Depth);

    readonly List<BoundsFact> _boundsFacts = [];
    /// <summary>Per local, whether the function writes it (null: no checks are elided).</summary>
    bool[]? _localWritten;

    bool[] WrittenLocals()
    {
        var written = new bool[_localKinds.Length];
        foreach (uint offset in _offsets)
        {
            byte op = _bytes[(int)offset];
            if (op is not (0x21 or 0x22)) continue;
            int p = (int)offset + 1;
            uint l = ReadLeb(ref p);
            if (l < written.Length) written[l] = true;
        }
        return written;
    }

    /// <summary>Facts checked inside the block an else, catch or end leaves.</summary>
    void DropBoundsFacts()
    {
        int depth = _control.Count;
        _boundsFacts.RemoveAll(f => f.Depth >= depth);
    }

    /// <summary>The local the address (under <paramref name="under"/> values) is read from, if it is never written; else -1.</summary>
    int KnownBase(int under, int memory, ulong offset)
    {
        if (_localWritten is null || offset >= 1UL << 32) return -1;
        VarState a = _asm.Stack[^(under + 1)];
        if (a.Location != VarState.Loc.Local || _localWritten[(int)a.Value]) return -1;
        return (int)a.Value;
    }

    /// <summary>The bounds check, or the address alone where it is implied.</summary>
    void CheckedAddress(int memory, ulong offset, int size, LocalBuilder address, int baseLocal, bool store)
    {
        // A wrapping access checks nothing, so it neither records a fact nor may use one: an
        // access a fact covers takes index + offset unmasked.
        if (baseLocal < 0 || Wraps(memory, offset, size))
        {
            BoundsCheck(memory, offset, size, address);
            return;
        }
        long extent = (long)offset + size;
        foreach (BoundsFact f in _boundsFacts)
        {
            if (f.Memory == memory && f.Local == baseLocal && f.Extent >= extent)
            {
                _il.Emit(OpCodes.Conv_U8);
                if (offset != 0)
                {
                    _il.Emit(OpCodes.Ldc_I8, (long)offset);
                    _il.Emit(OpCodes.Add);
                }
                _il.Emit(OpCodes.Stloc, address);
                return;
            }
        }
        // A store's effect comes before the accesses after it: it checks only itself.
        long max = store ? extent : RunExtent(memory, baseLocal, extent);
        if (max - (long)offset > int.MaxValue) max = extent;
        BoundsCheck(memory, offset, (int)(max - (long)offset), address);
        _boundsFacts.Add(new BoundsFact(memory, baseLocal, max, _control.Count));
    }

    /// <summary>
    /// The extent the accesses from <paramref name="baseLocal"/> reach in
    /// the run of instructions after this one that have no effect a trap
    /// would hide (pure operations, local writes and loads; a store ends
    /// the run and is its last access).
    /// </summary>
    long RunExtent(int memory, int baseLocal, long extent)
    {
        const int kMaxRun = 256;
        // An i64 local addresses a 32-bit memory through i32.wrap_i64; a memory64 directly.
        bool wide = _localKinds[baseLocal] == WasmKind.I64 && !IsMemory64(memory);
        for (int j = _instIndex + 1, end = Math.Min(_offsets.Length, _instIndex + kMaxRun); j < end; j++)
        {
            int pos = (int)_offsets[j];
            byte op = _bytes[pos];
            if (op is >= 0x28 and <= 0x3e)
            {
                int p = pos + 1;
                uint align = ReadLeb(ref p);
                int m = (align & 0x40) != 0 ? (int)ReadLeb(ref p) : 0;
                ulong offset = ReadLeb64(ref p);
                bool store = op >= 0x36;
                if (m == memory && offset < 1UL << 32 && AddressIsLocal(j, store ? 2 : 1, baseLocal, wide))
                {
                    extent = Math.Max(extent, (long)offset + AccessSize(op));
                }
                if (store) break;
                continue;
            }
            if (!IsPureOp(op)) break;
        }
        return extent;
    }

    /// <summary>Whether the address of access <paramref name="j"/> is local.get of the local (wrapped if it is an i64).</summary>
    bool AddressIsLocal(int j, int operands, int local, bool wide)
    {
        int k = j - 1;
        if (operands == 2)
        {
            // The value: one instruction that pushes without popping.
            if (k < 0 || _bytes[(int)_offsets[k]] is not (0x20 or 0x23 or 0x41 or 0x42 or 0x43 or 0x44)) return false;
            k--;
        }
        if (wide)
        {
            if (k < 1 || _bytes[(int)_offsets[k]] != 0xa7) return false;
            k--;
        }
        if (k < 0 || _bytes[(int)_offsets[k]] != 0x20) return false;
        int p = (int)_offsets[k] + 1;
        return ReadLeb(ref p) == (uint)local;
    }

    static int AccessSize(byte op) => op switch
    {
        0x29 or 0x2b or 0x37 or 0x39 => 8,
        0x28 or 0x2a or 0x34 or 0x35 or 0x36 or 0x38 or 0x3e => 4,
        0x2e or 0x2f or 0x32 or 0x33 or 0x3b or 0x3d => 2,
        _ => 1,
    };

    /// <summary>Operations that cannot trap or have an effect outside the frame.</summary>
    static bool IsPureOp(byte op) => op switch
    {
        0x01 or 0x1a or 0x1b or 0x20 or 0x21 or 0x22 or 0x23 => true,
        >= 0x41 and <= 0x44 => true,
        >= 0x6d and <= 0x70 => false, // i32.div, i32.rem
        >= 0x7f and <= 0x82 => false, // i64.div, i64.rem
        >= 0xa8 and <= 0xab => false, // i32.trunc_f*
        >= 0xae and <= 0xb1 => false, // i64.trunc_f*
        >= 0x45 and <= 0xc4 => true,
        _ => false,
    };

    /// <summary>Pushes a managed pointer to memory[address].</summary>
    void EmitMemoryPointer(int memory, LocalBuilder address)
    {
        if (_memBase[memory] is { } memBase)
        {
            _il.Emit(OpCodes.Ldloc, memBase);
        }
        else
        {
            LoadMemoryBase(memory);
        }
        _il.Emit(OpCodes.Ldloc, address);
        _il.Emit(OpCodes.Conv_I);
        _il.Emit(OpCodes.Add);
    }

    void LoadStore(byte opcode)
    {
        var (memory, offset) = ReadMemArg();
        if (!_reachable) return;
        const WasmKind I = WasmKind.I32, L = WasmKind.I64, F = WasmKind.F32, D = WasmKind.F64;
        (int size, OpCode op, OpCode? extend, WasmKind kind, bool store) = opcode switch
        {
            0x28 => (4, OpCodes.Ldind_I4, (OpCode?)null, I, false),
            0x29 => (8, OpCodes.Ldind_I8, null, L, false),
            0x2a => (4, OpCodes.Ldind_R4, null, F, false),
            0x2b => (8, OpCodes.Ldind_R8, null, D, false),
            0x2c => (1, OpCodes.Ldind_I1, null, I, false),
            0x2d => (1, OpCodes.Ldind_U1, null, I, false),
            0x2e => (2, OpCodes.Ldind_I2, null, I, false),
            0x2f => (2, OpCodes.Ldind_U2, null, I, false),
            0x30 => (1, OpCodes.Ldind_I1, OpCodes.Conv_I8, L, false),
            0x31 => (1, OpCodes.Ldind_U1, OpCodes.Conv_U8, L, false),
            0x32 => (2, OpCodes.Ldind_I2, OpCodes.Conv_I8, L, false),
            0x33 => (2, OpCodes.Ldind_U2, OpCodes.Conv_U8, L, false),
            0x34 => (4, OpCodes.Ldind_I4, OpCodes.Conv_I8, L, false),
            0x35 => (4, OpCodes.Ldind_U4, OpCodes.Conv_U8, L, false),
            0x36 => (4, OpCodes.Stind_I4, null, I, true),
            0x37 => (8, OpCodes.Stind_I8, null, L, true),
            0x38 => (4, OpCodes.Stind_R4, null, F, true),
            0x39 => (8, OpCodes.Stind_R8, null, D, true),
            0x3a => (1, OpCodes.Stind_I1, null, I, true),
            0x3b => (2, OpCodes.Stind_I2, null, I, true),
            0x3c => (1, OpCodes.Stind_I1, OpCodes.Conv_I4, L, true),
            0x3d => (2, OpCodes.Stind_I2, OpCodes.Conv_I4, L, true),
            0x3e => (4, OpCodes.Stind_I4, OpCodes.Conv_I4, L, true),
            _ => throw new LiftoffBailout("memory opcode"),
        };
        LocalBuilder address = _asm.Temp(WasmKind.I64);
        int baseLocal = KnownBase(store ? 1 : 0, memory, offset);
        if (!store)
        {
            _asm.PopToStack(1);
            CheckedAddress(memory, offset, size, address, baseLocal, store);
            EmitMemoryPointer(memory, address);
            _il.Emit(OpCodes.Unaligned, (byte)1);
            _il.Emit(op);
            if (extend is { } e) _il.Emit(e);
            _asm.PushStack(kind);
            return;
        }
        _asm.PopToStack(2);
        LocalBuilder value = _asm.Temp(kind);
        _il.Emit(OpCodes.Stloc, value);
        CheckedAddress(memory, offset, size, address, baseLocal, store);
        EmitMemoryPointer(memory, address);
        _il.Emit(OpCodes.Ldloc, value);
        if (extend is { } x) _il.Emit(x);
        _il.Emit(OpCodes.Unaligned, (byte)1);
        _il.Emit(op);
    }

    void MemorySize(int memory)
    {
        if (!_reachable) return;
        LoadMemorySize(memory);
        _il.Emit(OpCodes.Ldc_I8, 65536L);
        _il.Emit(OpCodes.Div_Un);
        if (IsMemory64(memory))
        {
            _asm.PushStack(WasmKind.I64);
        }
        else
        {
            _il.Emit(OpCodes.Conv_I4);
            _asm.PushStack(WasmKind.I32);
        }
    }

    void MemoryGrow(int memory)
    {
        if (!_reachable) return;
        bool is64 = IsMemory64(memory);
        _asm.PopToStack(1);
        if (!is64) _il.Emit(OpCodes.Conv_U8);
        _il.Emit(OpCodes.Ldc_I4, memory);
        EmitRuntimeCall(RuntimeWasm.MemoryGrow);
        if (!is64) _il.Emit(OpCodes.Conv_I4);
        ReloadMemories();
        _asm.PushStack(is64 ? WasmKind.I64 : WasmKind.I32);
    }

    void MemoryCopy(int dst, int src)
    {
        if (!_reachable) return;
        WasmKind dk = AddressKind(dst), sk = AddressKind(src);
        _asm.PopToStack(3);
        // (d, s, n): n is i64 only if both memories are 64-bit.
        bool n64 = dk == WasmKind.I64 && sk == WasmKind.I64;
        LocalBuilder n = _asm.Temp(WasmKind.I64);
        LocalBuilder s = _asm.Temp(WasmKind.I64);
        _il.Emit(n64 ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
        _il.Emit(OpCodes.Stloc, n);
        _il.Emit(sk == WasmKind.I64 ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
        _il.Emit(OpCodes.Stloc, s);
        if (dk != WasmKind.I64) _il.Emit(OpCodes.Conv_U8);
        _il.Emit(OpCodes.Ldloc, s);
        _il.Emit(OpCodes.Ldloc, n);
        _il.Emit(OpCodes.Ldc_I4, dst);
        _il.Emit(OpCodes.Ldc_I4, src);
        EmitRuntimeCall(RuntimeWasm.MemoryCopy);
    }

    void MemoryFill(int memory)
    {
        if (!_reachable) return;
        WasmKind ak = AddressKind(memory);
        _asm.PopToStack(3);
        LocalBuilder n = _asm.Temp(WasmKind.I64);
        LocalBuilder v = _asm.Temp(WasmKind.I32);
        _il.Emit(ak == WasmKind.I64 ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
        _il.Emit(OpCodes.Stloc, n);
        _il.Emit(OpCodes.Stloc, v);
        if (ak != WasmKind.I64) _il.Emit(OpCodes.Conv_U8);
        _il.Emit(OpCodes.Ldloc, v);
        _il.Emit(OpCodes.Ldloc, n);
        _il.Emit(OpCodes.Ldc_I4, memory);
        EmitRuntimeCall(RuntimeWasm.MemoryFill);
    }

    // ---- Globals -------------------------------------------------------------

    static readonly MethodInfo s_globalValueRef = typeof(GlobalInstance).GetProperty(nameof(GlobalInstance.ValueRef))!.GetMethod!;
    static readonly FieldInfo s_valueData = typeof(Value).GetField(nameof(Value.Data))!;
    static readonly FieldInfo[] s_dataFields =
    [
        typeof(DUnion).GetField(nameof(DUnion.Int32))!, typeof(DUnion).GetField(nameof(DUnion.Int64))!,
        typeof(DUnion).GetField(nameof(DUnion.Float32))!, typeof(DUnion).GetField(nameof(DUnion.Float64))!,
    ];

    bool GlobalIsPlain(int index)
    {
        GlobalInstance g = _data.Globals[index];
        return !g.IsShared && !g.IsThreadLocal;
    }

    void LoadGlobalRef(int index)
    {
        _il.Emit(OpCodes.Ldloc, _dataLocal);
        _il.Emit(OpCodes.Ldfld, s_dataGlobals);
        _il.Emit(OpCodes.Ldc_I4, index);
        _il.Emit(OpCodes.Ldelem_Ref);
        _il.Emit(OpCodes.Call, s_globalValueRef);
    }

    void GlobalGet(int index)
    {
        if (!_reachable) return;
        WasmKind kind = WasmKinds.Of(_data.Globals[index].Type.ContentType);
        if (!GlobalIsPlain(index))
        {
            GenericInstruction([], [kind]);
            return;
        }
        LoadGlobalRef(index);
        if (kind < WasmKind.S128)
        {
            _il.Emit(OpCodes.Ldflda, s_valueData);
            _il.Emit(OpCodes.Ldfld, s_dataFields[(int)kind]);
        }
        else
        {
            _il.Emit(OpCodes.Ldobj, typeof(Value));
            if (kind == WasmKind.S128) WasmValues.EmitFromValue(_il, kind);
        }
        _asm.PushStack(kind);
    }

    void GlobalSet(int index)
    {
        if (!_reachable) return;
        WasmKind kind = WasmKinds.Of(_data.Globals[index].Type.ContentType);
        if (!GlobalIsPlain(index))
        {
            GenericInstruction([kind], []);
            return;
        }
        _asm.PopToStack(1);
        LocalBuilder value = _asm.Temp(kind);
        _il.Emit(OpCodes.Stloc, value);
        LoadGlobalRef(index);
        if (kind < WasmKind.S128)
        {
            _il.Emit(OpCodes.Ldflda, s_valueData);
            _il.Emit(OpCodes.Ldloc, value);
            _il.Emit(OpCodes.Stfld, s_dataFields[(int)kind]);
        }
        else
        {
            _il.Emit(OpCodes.Ldloc, value);
            if (kind == WasmKind.S128) WasmValues.EmitToValue(_il, kind);
            _il.Emit(OpCodes.Stobj, typeof(Value));
        }
    }

    void TableGetSet(bool get, int table)
    {
        WasmKind ak = TableAddressKind(table);
        if (get) GenericInstruction([ak], [WasmKind.Ref]);
        else GenericInstruction([ak, WasmKind.Ref], []);
    }
}
