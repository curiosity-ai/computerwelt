using Wacs.Core.Runtime;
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

/// <summary>The background compiler's route to a dynamic method's handle (an UnsafeAccessor into the runtime) binds.</summary>
public class PrepareDynamicMethodTests
{
    [Fact]
    public void A_dynamic_method_is_prepared_through_its_descriptor()
    {
        var m = new System.Reflection.Emit.DynamicMethod("probe", typeof(int), Type.EmptyTypes);
        var il = m.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_7);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        WasmBackgroundCompiler.Prepare(m);
        Assert.Equal(0, WasmBackgroundCompiler.s_noDescriptor);
        Assert.Equal(7, ((Func<int>)m.CreateDelegate(typeof(Func<int>)))());
    }
}

/// <summary>i64x2.replace_lane 1 with a constant 0 (compiled as lane 0 kept, the rest zeroed): lane 0's bits exactly, lane 1 zero.</summary>
public class ReplaceLaneWithZeroTests
{
    static byte[] Module(long lo, long hi, bool constZero)
    {
        var b = new WasmBuilder();
        byte[] none = [], one = [WasmBuilder.I64];
        byte[] k = [0xfd, 0x0c, .. BitConverter.GetBytes(lo), .. BitConverter.GetBytes(hi)];
        // With a constant 0, and with the 0 from a parameter (not a constant: the general path).
        byte[] zero = constZero ? [0x42, 0x00] : [0x20, 0x00];
        byte[] ps = constZero ? none : one;
        for (int lane = 0; lane < 2; lane++)
            b.Func("lane" + lane, ps, one, [.. k, .. zero, 0xfd, 0x1e, 0x01, 0xfd, 0x1d, (byte)lane]);
        return b.Build();
    }

    [Theory]
    [InlineData(0x7ff0_0000_0000_0001L, 0x1234_5678_9abc_def0L)] // a signalling NaN's bits in lane 0
    [InlineData(-1L, -1L)]
    [InlineData(42L, 0L)]
    public void Lane_zero_is_kept_bit_for_bit_and_lane_one_is_zero(long lo, long hi)
    {
        foreach (bool constZero in new[] { true, false })
        {
            var m = new CompiledModule(Module(lo, hi, constZero));
            Value[] args = constZero ? [] : [new Value(0L)];
            Assert.Equal(lo, m.Call("lane0", args));
            Assert.Equal(0L, m.Call("lane1", args));
        }
    }
}
