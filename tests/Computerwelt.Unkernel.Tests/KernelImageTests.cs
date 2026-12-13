using System.Reflection;
using Computerwelt.WebAssembly.Compiler;

namespace Computerwelt.Unkernel.Tests;

/// <summary>The kernel's code compiled ahead of time (KernelImage, WasmCodeImage).</summary>
public class KernelImageTests
{
    const string Script = "seq 1 20000 | sort -r | md5sum; i=0; while [ $i -lt 3000 ]; do i=$((i+1)); done; echo $i";
    const string Expected = "c7345da82422f5bbfb30e41a05540dc3  -\n3000\n";

    static async Task<(KernelImage.BuildResult Result, byte[] Image)> BuildSmallImage()
    {
        using var output = new MemoryStream();
        KernelImage.BuildResult result = await KernelImage.BuildAsync(KernelModules.Bundled, output, ["true"]);
        return (result, output.ToArray());
    }

    static async Task<string> Run(KernelModule module, int cpus = 1)
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var k = new Kernel(new KernelOptions { Module = module, Cpus = cpus, Log = log.Enqueue });
        Task<ExitResult> exited = k.BootAsync();
        GuestExecResult r;
        try
        {
            await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
            r = await k.RunAsync(Script, options: new GuestExecOptions { Timeout = TimeSpan.FromMinutes(5) });
        }
        catch (GuestProcessException e)
        {
            string[] lines = [.. log];
            throw new InvalidOperationException(string.Join("\n", lines[Math.Max(0, lines.Length - 40)..]), e);
        }
        k.Stop("test");
        await exited;
        Assert.Equal(0, r.ExitCode);
        return r.Stdout;
    }

    [Fact]
    public async Task AKernelOnAnImage_ComputesWhatACompilingOneDoes()
    {
        var (result, bytes) = await BuildSmallImage();
        Assert.True(result.Functions > 1000, result.ToString());
        Assert.Equal(0, result.Unsupported);

        // An IL image (no machine code), loaded on its own: the kernel takes its
        // functions instead of compiling them.
        Assembly image = Assembly.Load(bytes);
        Assert.Equal(KernelImage.AssemblyName, image.GetName().Name);
        var module = KernelModule.FromBytes(KernelModules.Bundled.Bytes.ToArray());
        // Its code takes the kernel's memory to never change size: shared code that does not say so refuses it.
        Assert.Equal(0, WasmCodeImage.Load(image, module.Bytes.Span, new WasmSharedCode { TieredJit = true }, out string? refused));
        Assert.Contains("never change size", refused);
        var shared = new WasmSharedCode { TieredJit = true, FixedMemory0 = true };
        Assert.Equal(result.Functions, WasmCodeImage.Load(image, module.Bytes.Span, shared, out string? reason));
        Assert.Null(reason);
        module.UseSharedCode(shared);

        Assert.Equal(Expected, await Run(module));
        // Most of what the boot ran came from the image.
        Assert.True(shared.Count > result.Functions / 2, $"{shared.Count} of {result.Functions} image functions used");
    }

    [Fact]
    public async Task AnImage_IsRefusedForAnotherModule()
    {
        var (_, bytes) = await BuildSmallImage();
        Assembly image = Assembly.Load(bytes);
        byte[] other = KernelModules.Bundled.Bytes.ToArray();
        other[^1] ^= 1;
        Assert.Equal(0, WasmCodeImage.Load(image, other, new WasmSharedCode(), out string? reason));
        Assert.Contains("another module", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnImageFile_IsCheckedAgainstTheEngine_BeforeItIsLoaded()
    {
        // Loading an image compiled against another build of the engine can end the process
        // (its machine code has the engine in its version bubble), so the file is read first.
        var (_, bytes) = await BuildSmallImage();
        string file = Path.Combine(Path.GetTempPath(), $"cw-image-{Guid.NewGuid():N}.dll");
        try
        {
            File.WriteAllBytes(file, bytes);
            Assert.True(WasmCodeImage.MatchesEngine(file, out string? reason), reason);
            // The engine's id is the manifest's bytes 8..24 (after magic and format): another build's.
            int at = bytes.AsSpan().IndexOf(WasmCodeImage.EngineVersion.ToByteArray());
            Assert.True(at > 0);
            bytes[at] ^= 0xff;
            File.WriteAllBytes(file, bytes);
            Assert.False(WasmCodeImage.MatchesEngine(file, out reason));
            Assert.Contains("another build", reason, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
        Assert.False(WasmCodeImage.MatchesEngine(typeof(KernelImageTests).Assembly.Location, out string? none));
        Assert.Contains("no code image manifest", none, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheBundledKernel_RunsTheImageBuiltForIt()
    {
        // The image KernelImage finds: COMPUTERWELT_UNKERNEL_IMAGE's (the pipeline's), or the one
        // in the output. Without one (build/build-image.sh makes it) there is nothing to check.
        string? setting = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_IMAGE");
        if (setting == "0") return;
        string path = string.IsNullOrEmpty(setting) ? Path.Combine(AppContext.BaseDirectory, KernelImage.AssemblyName + ".dll") : setting;
        if (!File.Exists(path)) return;
        var module = KernelModule.FromBytes(KernelModules.Bundled.Bytes.ToArray());
        Assert.Equal(Expected, await Run(module));
        Assert.Matches("^[0-9]+ functions", module.CodeImage ?? "");
    }

    [Fact]
    public async Task TheSmpKernel_RunsTheImageBuiltForIt()
    {
        // The SMP kernel is another module (the bundle's patch applied), with an image of its own.
        string? setting = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_IMAGE");
        if (setting == "0") return;
        string dir = string.IsNullOrEmpty(setting) ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(setting))!;
        if (!File.Exists(Path.Combine(dir, KernelImage.SmpAssemblyName + ".dll"))) return;
        var bundle = KernelModule.FromBytes(KernelModules.Bundled.Bytes.ToArray());
        KernelModule smp = bundle.Smp!;
        Assert.Equal(KernelImage.SmpAssemblyName, KernelImage.AssemblyNameFor(smp));
        Assert.Equal(Expected, await Run(bundle, cpus: 2));
        Assert.Matches("^[0-9]+ functions", smp.CodeImage ?? "");
    }
}
