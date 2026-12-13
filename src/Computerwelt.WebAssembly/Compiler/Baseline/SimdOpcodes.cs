// What the IL compiler needs to know about each SIMD opcode, by opcode: built once, from the
// opcode table and WasmSimd's methods, so that compiling an instruction looks its opcode up
// rather than parsing its name or its signature string, or reflecting over WasmSimd.
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Reflection;

namespace Computerwelt.WebAssembly.Compiler.Baseline;

internal static class SimdOpcodes
{
    /// <summary>One SIMD opcode: its WasmSimd method (null: none) and, where fixed, its operands and results.</summary>
    internal sealed record Info(MethodInfo? Method, WasmKind[]? Operands, WasmKind[]? Results);

    static readonly FrozenDictionary<WasmOpcode, Info> s_info = Build();

    static FrozenDictionary<WasmOpcode, Info> Build()
    {
        var info = new Dictionary<WasmOpcode, Info>();
        foreach (WasmOpcode opcode in Enum.GetValues<WasmOpcode>())
        {
            int value = (int)opcode;
            if (value >> 8 != WasmOpcodes.kSimdPrefix && value >> 12 != WasmOpcodes.kSimdPrefix) continue;
            if (info.ContainsKey(opcode)) continue;
            // WasmSimd names each method after V8's opcode (kExprF64x2Add: F64x2Add).
            string name = Enum.GetName(opcode)!["kExpr".Length..];
            MethodInfo? method = typeof(WasmSimd).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
            (WasmKind[]? operands, WasmKind[]? results) = LaneKind(opcode) is { } lane
                ? IsReplaceLane(opcode) ? ([WasmKind.S128, lane], [WasmKind.S128]) : ([WasmKind.S128], [lane])
                : opcode == WasmOpcode.kExprS128Const ? ([], [WasmKind.S128])
                : WasmOpcodes.Signature(opcode) is { } sig ? ParseSignature(sig) : (null, null);
            info[opcode] = new Info(method, operands, results);
        }
        return info.ToFrozenDictionary();
    }

    public static Info? Get(WasmOpcode opcode) => s_info.GetValueOrDefault(opcode);

    /// <summary>The half-precision instructions (V8's 0xfd120 to 0xfd14f), which the compiler leaves alone.</summary>
    public static bool IsFp16(WasmOpcode opcode) => opcode is >= WasmOpcode.kExprF16x8Splat and <= WasmOpcode.kExprF16x8Qfms;

    /// <summary>The scalar kind of an extract_lane's result or a replace_lane's operand; null for other opcodes.</summary>
    public static WasmKind? LaneKind(WasmOpcode opcode) => opcode switch
    {
        WasmOpcode.kExprI8x16ExtractLaneS or WasmOpcode.kExprI8x16ExtractLaneU or WasmOpcode.kExprI8x16ReplaceLane or
        WasmOpcode.kExprI16x8ExtractLaneS or WasmOpcode.kExprI16x8ExtractLaneU or WasmOpcode.kExprI16x8ReplaceLane or
        WasmOpcode.kExprI32x4ExtractLane or WasmOpcode.kExprI32x4ReplaceLane => WasmKind.I32,
        WasmOpcode.kExprI64x2ExtractLane or WasmOpcode.kExprI64x2ReplaceLane => WasmKind.I64,
        WasmOpcode.kExprF32x4ExtractLane or WasmOpcode.kExprF32x4ReplaceLane => WasmKind.F32,
        WasmOpcode.kExprF64x2ExtractLane or WasmOpcode.kExprF64x2ReplaceLane => WasmKind.F64,
        _ => null,
    };

    public static bool IsReplaceLane(WasmOpcode opcode) => opcode is
        WasmOpcode.kExprI8x16ReplaceLane or WasmOpcode.kExprI16x8ReplaceLane or WasmOpcode.kExprI32x4ReplaceLane or
        WasmOpcode.kExprI64x2ReplaceLane or WasmOpcode.kExprF32x4ReplaceLane or WasmOpcode.kExprF64x2ReplaceLane;

    /// <summary>The operands and results of a V8 signature string ("i_il"), at table build only.</summary>
    static (WasmKind[] Operands, WasmKind[] Results) ParseSignature(string sig)
    {
        int bar = sig.IndexOf('_');
        string result = sig[..bar], operands = sig[(bar + 1)..];
        WasmKind[] r = result == "v" ? [] : [KindOfLetter(result[0])];
        var o = new WasmKind[operands == "v" ? 0 : operands.Length];
        for (int i = 0; i < o.Length; i++) o[i] = KindOfLetter(operands[i]);
        return (o, r);
    }

    static WasmKind KindOfLetter(char c) => c switch
    {
        'i' => WasmKind.I32,
        'l' => WasmKind.I64,
        'f' => WasmKind.F32,
        'd' => WasmKind.F64,
        's' => WasmKind.S128,
        _ => throw new InvalidOperationException("signature letter " + c),
    };
}
