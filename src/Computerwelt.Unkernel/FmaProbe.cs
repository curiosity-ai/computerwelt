// Whether this engine's compiled relaxed_madd / relaxed_nmadd are fused (one rounding): what
// js/core/jit.ts's jitFma and upstream's test/kwemu-jit-host.mjs fusedFma ask before offering
// kwemu caps bit 6, with the same probe module.
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using WasmModule = Wacs.Core.Module;

namespace Computerwelt.Unkernel;

internal static class FmaProbe
{
    /// <summary>Computed once, compiling the probe as kwemu's modules are compiled.</summary>
    public static bool Fused => s_fused.Value;

    static readonly Lazy<bool> s_fused = new(Probe);

    // f64x2/f32x4 relaxed_madd and relaxed_nmadd of three scalars splatted, lane 0 out:
    // exports a (f64 madd), b (f64 nmadd), c (f32 madd), d (f32 nmadd).
    static byte[] Body(byte type, byte op)
    {
        byte splat = type == 0x7c ? (byte)0x14 : (byte)0x13, lane = type == 0x7c ? (byte)0x21 : (byte)0x1f;
        byte[] b = [0, 0x20, 0, 0xfd, splat, 0x20, 1, 0xfd, splat, 0x20, 2, 0xfd, splat, 0xfd, op, 2, 0xfd, lane, 0, 0x0b];
        return [(byte)b.Length, .. b];
    }

    internal static byte[] Module() =>
    [
        0, 97, 115, 109, 1, 0, 0, 0, 1, 15, 2, 0x60, 3, 0x7c, 0x7c, 0x7c, 1, 0x7c, 0x60, 3, 0x7d, 0x7d, 0x7d, 1, 0x7d,
        3, 5, 4, 0, 0, 1, 1, 7, 17, 4, 1, 97, 0, 0, 1, 98, 0, 1, 1, 99, 0, 2, 1, 100, 0, 3,
        10, 85, 4, .. Body(0x7c, 0x87), .. Body(0x7c, 0x88), .. Body(0x7d, 0x85), .. Body(0x7d, 0x86),
    ];

    static bool Probe()
    {
        try
        {
            byte[] wasm = Module();
            var runtime = new WasmRuntime();
            WasmModule module = BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true);
            ModuleInstance instance = runtime.InstantiateModule(module, [], new RuntimeOptions());
            WasmEngine engine = WasmEngine.Get(runtime);
            engine.Attach(instance, wasm);
            var f = new Dictionary<string, FuncAddr>();
            foreach (ExportInstance e in instance.Exports)
            {
                if (e.Value is not ExternalValue.Function fn) continue;
                if (!engine.CompileNow(fn.Address)) return false;
                f[e.Name] = fn.Address;
            }
            double D(string n, double p, double q, double r) => runtime.Invoke(f[n], [new Value(p), new Value(q), new Value(r)])[0].Data.Float64;
            float S(string n, float p, float q, float r) => runtime.Invoke(f[n], [new Value(p), new Value(q), new Value(r)])[0].Data.Float32;
            double x = 1 + Math.Pow(2, -27), y = 1 + Math.Pow(2, -26);
            float fx = 1 + MathF.Pow(2, -12), fy = 1 + MathF.Pow(2, -11);
            return D("a", x, x, -y) == Math.Pow(2, -54) && D("b", x, x, y) == -Math.Pow(2, -54)
                && S("c", fx, fx, -fy) == MathF.Pow(2, -24) && S("d", fx, fx, fy) == -MathF.Pow(2, -24);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }
}
