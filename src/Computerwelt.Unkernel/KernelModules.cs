using System.Reflection;

namespace Computerwelt.Unkernel;

/// <summary>The kernel this package carries.</summary>
public static class KernelModules
{
    const string ResourceName = "Computerwelt.Unkernel.unkernel.wasm";
    static readonly Lazy<KernelModule> s_bundled = new(LoadBundled);

    /// <summary>
    /// The bundled kernel: unkernel.wasm (the wasm64 UP kernel with the base
    /// initramfs, its command line, the data disk template and the patch to the
    /// SMP kernel), embedded in this assembly at build time.
    /// </summary>
    public static KernelModule Bundled => s_bundled.Value;

    static KernelModule LoadBundled()
    {
        string? overridePath = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM");
        if (!string.IsNullOrEmpty(overridePath)) return KernelModule.FromFile(overridePath);
        using Stream? s = typeof(KernelModules).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("this build of Computerwelt.Unkernel carries no kernel (unkernel.wasm was not embedded); set COMPUTERWELT_UNKERNEL_WASM or pass KernelOptions.Module");
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return KernelModule.FromBundle(bytes);
    }
}
