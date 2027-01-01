// What WebGPU the host has, through Silk.NET.WebGPU over wgpu-native (the
// webgpu.h implementation in Rust; on Linux it renders through Vulkan, so a
// server with no GPU needs Mesa's lavapipe). Upstream's guest Vulkan renderer
// (graphics/js/vk-host.ts, vk-exec.ts) replays the guest's Vulkan subset on a
// WebGPU device; this answers whether such a device exists here, and what it
// is, before anything is built on it.
//
// wgpu-native is the host's to install (the NuGet package
// Silk.NET.WebGPU.Native.WGPU carries it for each platform, about 70 MB for
// all of them); this package does not depend on it, and loads it only when
// the host calls Probe.
using System.Runtime.InteropServices;
using Silk.NET.WebGPU;

namespace Computerwelt.Unkernel.Gpu;

/// <summary>A WebGPU adapter as wgpu-native describes it.</summary>
/// <param name="Name">The adapter (e.g. "llvmpipe (LLVM 20.1.2, 256 bits)").</param>
/// <param name="Vendor">Its vendor name.</param>
/// <param name="Driver">The driver's description.</param>
/// <param name="Backend">The native API under it (Vulkan, GL, ...).</param>
/// <param name="Type">Discrete, integrated, CPU, ...</param>
/// <param name="Features">The WebGPU features it has.</param>
public sealed record WebGpuAdapter(string Name, string Vendor, string Driver, string Backend, string Type, IReadOnlyList<string> Features);

/// <summary>Whether the host has a WebGPU adapter (Silk.NET.WebGPU, wgpu-native).</summary>
public static unsafe class WebGpuProbe
{
    /// <summary>The adapter wgpu-native gives, or null and why not (no wgpu-native, no adapter). Host code.</summary>
    public static WebGpuAdapter? Probe(out string why)
    {
        why = "";
        // The library by .NET's own native probing (the app's deps.json: runtimes/<rid>/native), then the system's.
        if (!NativeLibrary.TryLoad("wgpu_native", typeof(WebGpuProbe).Assembly, null, out nint lib) && !NativeLibrary.TryLoad("libwgpu_native.so", out lib))
        {
            why = "no wgpu-native; a host adds the Silk.NET.WebGPU.Native.WGPU package (or installs libwgpu_native)";
            return null;
        }
        var api = new WebGPU(new Silk.NET.Core.Contexts.LamdaNativeContext(name => NativeLibrary.TryGetExport(lib, name, out nint p) ? p : 0));
        using (api)
        {
            var desc = new InstanceDescriptor();
            Instance* instance = api.CreateInstance(&desc);
            if (instance == null)
            {
                why = "wgpuCreateInstance failed";
                return null;
            }
            try
            {
                Adapter* adapter = null;
                string message = "";
                var options = new RequestAdapterOptions { PowerPreference = PowerPreference.HighPerformance };
                // wgpu-native answers before the call returns.
                api.InstanceRequestAdapter(instance, &options, new PfnRequestAdapterCallback((status, a, msg, _) =>
                {
                    if (status == RequestAdapterStatus.Success) adapter = a;
                    else message = $"{status}: {Marshal.PtrToStringUTF8((nint)msg)}";
                }), null);
                if (adapter == null)
                {
                    why = $"no WebGPU adapter ({(message.Length > 0 ? message : "none answered")}); on a server with no GPU, Mesa's lavapipe (mesa-vulkan-drivers) gives one";
                    return null;
                }
                try
                {
                    var p = new AdapterProperties();
                    api.AdapterGetProperties(adapter, &p);
                    nuint n = api.AdapterEnumerateFeatures(adapter, null);
                    var features = new FeatureName[(int)n];
                    if (n > 0)
                    {
                        fixed (FeatureName* f = features) api.AdapterEnumerateFeatures(adapter, f);
                    }
                    static string S(byte* s) => s == null ? "" : Marshal.PtrToStringUTF8((nint)s) ?? "";
                    return new WebGpuAdapter(S(p.Name), S(p.VendorName), S(p.DriverDescription), p.BackendType.ToString(), p.AdapterType.ToString(),
                        [.. features.Select(f => f.ToString())]);
                }
                finally
                {
                    api.AdapterRelease(adapter);
                }
            }
            finally
            {
                api.InstanceRelease(instance);
            }
        }
    }
}
