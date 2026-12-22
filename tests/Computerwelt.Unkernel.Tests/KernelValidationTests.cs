using System.Diagnostics;
using System.Reflection;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Wacs.Core.Validation;
using static Computerwelt.Unkernel.Tests.WasmBuilder;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A kernel module the host gives is validated, once; the one the package carries is not. What code is compiled for is checked where it is used.</summary>
public class KernelValidationTests
{
    /// <summary>A module that imports a memory64 of 32 MiB, andone function that says it returns an i64: its constant is of <paramref name="constant"/> (0x41: an i32).</summary>
    static byte[] Returning(byte constant)
    {
        var b = new WasmBuilder().ImportMemory(5, 512, 512);
        b.Func("f", [], [I64], [constant, 0x07]);
        return b.Build();
    }

    static void Instantiate(KernelModule module, bool? skip = null)
    {
        var options = new KernelOptions { Module = module, MemoryMiB = 32, Log = _ => { } };
        if (skip is { } s) options = options with { SkipValidation = s };
        using var k = new Kernel(options);
        k.Instantiate(Stopwatch.StartNew());
    }

    [Fact]
    public void AHostsModule_IsValidated_ByDefault()
    {
        byte[] invalid = Returning(0x41);
        Assert.Throws<ValidationException>(() => Instantiate(KernelModule.FromBytes(invalid)));
        // Asked not to, the host vouches for it.
        Instantiate(KernelModule.FromBytes(invalid), skip: true);
    }

    [Fact]
    public void AModule_IsValidatedOnce()
    {
        KernelModule module = KernelModule.FromBytes(Returning(0x42));
        Assert.False(module.Validated);
        Instantiate(module);
        Assert.True(module.Validated);
        Instantiate(module);
        Assert.Equal(1, module.Validations);
    }

    [Fact]
    public void TheBundledKernels_AreTakenAsTheyAre()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM"))) return;
        foreach (KernelModule m in new[] { KernelModules.Bundled, KernelModules.Bundled.Smp! })
        {
            Assert.True(m.Validated);
            Assert.Equal(0, m.Validations);
        }
    }

    /// <summary>The kernels the package carries are valid all the same: skipping it saves time, and hides nothing.</summary>
    [Fact]
    public void TheBundledKernels_AreValid()
    {
        foreach (KernelModule m in new[] { KernelModules.Bundled, KernelModules.Bundled.Smp! })
            m.Decode().ValidateAndThrow(new RuntimeAttributes());
    }

    static ModuleInstance Instance(WasmRuntime runtime, byte[] wasm)
    {
        var limits = new Limits(AddrType.I64, 512, 512);
        var memory = runtime.AddMemory(new MemoryInstance(new MemoryType(limits), MappedMemory.Create(512 * 65536)));
        return runtime.InstantiateModule(BinaryModuleParser.ParseWasm(wasm, lazyFunctionBodies: true), [memory], new RuntimeOptions());
    }

    [Fact]
    public void AnImage_IsRefusedWhereTheMemoryItWasCompiledForDiffers()
    {
        byte[] wasm = Returning(0x42);
        const long mask = (1 << 26) - 1, minimum = 1 << 20;
        WasmSharedCode builder = WasmCodeImage.CreateBuilder("Computerwelt.Test.Image", minimumMemoryBytes: minimum, wrapMask: mask);
        var output = new MemoryStream();
        WasmCodeImage.Save(builder, wasm, output);
        Assembly image = Assembly.Load(output.ToArray());

        string? Load(long min, long wrap)
        {
            WasmCodeImage.Load(image, wasm, new WasmSharedCode { TieredJit = true, MinimumMemoryBytes = min, WrapMask = wrap }, out string? reason);
            return reason;
        }
        Assert.Null(Load(minimum, mask));
        Assert.Null(Load(2 * minimum, mask));
        Assert.Contains("smaller", Load(0, mask));
        Assert.Contains("wrap", Load(minimum, 0));
        Assert.Contains("wrap", Load(minimum, 2 * mask + 1));
    }

    [Fact]
    public void AnInstance_IsNotCompiledFromAnotherModulesBytes()
    {
        byte[] wasm = Returning(0x42);
        byte[] other = [.. wasm];
        other[^2] ^= 1;
        var runtime = new WasmRuntime();
        ModuleInstance instance = Instance(runtime, wasm);
        WasmEngine engine = WasmEngine.Get(runtime);
        Assert.Throws<ArgumentException>(() => engine.Attach(instance, other));
        engine.Attach(instance, [.. wasm]); // equal bytes are the same module's
    }
}
