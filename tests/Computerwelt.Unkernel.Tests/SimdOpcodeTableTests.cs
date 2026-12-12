using Computerwelt.WebAssembly.Compiler;
using Computerwelt.WebAssembly.Compiler.Baseline;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// The IL compiler's SIMD table (SimdOpcodes), keyed by opcode, against what the compiler
/// derived from each opcode's name and signature string before: the same answer for every one.
/// </summary>
public class SimdOpcodeTableTests
{
    static IEnumerable<WasmOpcode> Simd() => Enum.GetValues<WasmOpcode>().Distinct()
        .Where(o => (int)o >> 8 == WasmOpcodes.kSimdPrefix || (int)o >> 12 == WasmOpcodes.kSimdPrefix);

    [Fact]
    public void Fp16_is_the_opcodes_whose_name_says_f16()
    {
        foreach (WasmOpcode o in Simd())
        {
            Assert.True(SimdOpcodes.IsFp16(o) == WasmOpcodes.OpcodeName(o).Contains("f16", StringComparison.Ordinal), o.ToString());
        }
    }

    [Fact]
    public void Lane_kinds_follow_the_names()
    {
        foreach (WasmOpcode o in Simd())
        {
            string name = WasmOpcodes.OpcodeName(o);
            bool lane = (name.Contains("extract_lane", StringComparison.Ordinal) || name.Contains("replace_lane", StringComparison.Ordinal)) && !name.StartsWith("f16", StringComparison.Ordinal);
            Assert.True(lane == SimdOpcodes.LaneKind(o).HasValue, name);
            if (!lane) continue;
            WasmKind expected = name[..5] switch
            {
                "i8x16" or "i16x8" or "i32x4" => WasmKind.I32,
                "i64x2" => WasmKind.I64,
                "f32x4" => WasmKind.F32,
                _ => WasmKind.F64,
            };
            Assert.Equal(expected, SimdOpcodes.LaneKind(o));
            Assert.Equal(name.Contains("replace_lane", StringComparison.Ordinal), SimdOpcodes.IsReplaceLane(o));
        }
    }

    [Fact]
    public void Every_simd_opcode_but_fp16_has_a_shape_and_the_arithmetic_a_method()
    {
        foreach (WasmOpcode o in Simd())
        {
            if (SimdOpcodes.IsFp16(o)) continue;
            SimdOpcodes.Info? info = SimdOpcodes.Get(o);
            Assert.NotNull(info);
            Assert.True(info!.Operands is not null && info.Results is not null, o.ToString());
        }
        Assert.NotNull(SimdOpcodes.Get(WasmOpcode.kExprF64x2Add)!.Method);
        Assert.NotNull(SimdOpcodes.Get(WasmOpcode.kExprF64x2Qfma)!.Method);
        Assert.Equal([WasmKind.S128, WasmKind.S128, WasmKind.S128], SimdOpcodes.Get(WasmOpcode.kExprF64x2Qfma)!.Operands);
    }
}
