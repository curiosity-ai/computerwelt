// Computerwelt: the kernel's code compiled ahead of time. A process that
// boots its first kernel spends seconds compiling it (the IL compiler over
// the ~3,800 functions a boot runs, then RyuJIT over their IL), against
// V8's ~0.2 s. KernelImage.BuildAsync boots a kernel, runs a training
// workload, and compiles every function that run compiled into an assembly
// of its own (WasmCodeImage), which the package carries precompiled to
// machine code (ReadyToRun). A kernel whose module the image was made from
// runs those functions without compiling them; a function the training did
// not reach is compiled when it is first called, as before.
using System.Diagnostics;
using System.Reflection;
using Computerwelt.WebAssembly.Compiler;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.Unkernel;

/// <summary>Precompiled kernel code (see the file's comment).</summary>
public static class KernelImage
{
    /// <summary>The assembly a code image is saved as, and loaded by.</summary>
    public const string AssemblyName = "Computerwelt.Unkernel.Image";

    /// <summary>
    /// The SMP kernel's code image. The SMP kernel is another module (the bundle's patch
    /// applied: KernelModule.Smp), so it has an image of its own, and its own assembly.
    /// </summary>
    public const string SmpAssemblyName = "Computerwelt.Unkernel.Image.Smp";

    /// <summary>The assembly the code image of <paramref name="module"/> is saved as, and loaded by.</summary>
    public static string AssemblyNameFor(KernelModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        return module.IsSmp ? SmpAssemblyName : AssemblyName;
    }

    /// <summary>What <see cref="BuildAsync"/> made.</summary>
    /// <param name="Functions">Functions in the image.</param>
    /// <param name="Trained">Functions the training compiled.</param>
    /// <param name="Unsupported">Functions left out: their code holds objects of the building process.</param>
    /// <param name="Dependent">Functions left out because they call one of those directly.</param>
    /// <param name="ILBytes">The IL of the image.</param>
    /// <param name="TrainingTime">The training kernels' run.</param>
    /// <param name="CompileTime">Compiling and writing the image.</param>
    public sealed record BuildResult(int Functions, int Trained, int Unsupported, int Dependent, int ILBytes, TimeSpan TrainingTime, TimeSpan CompileTime);

    /// <summary>
    /// The training workload when none is given: a boot, the shell, the
    /// process paths (fork, exec, pipes), and the programs the benchmarks run.
    /// </summary>
    public static IReadOnlyList<string> DefaultTraining { get; } =
    [
        "true",
        "i=0; while [ $i -lt 2000 ]; do i=$((i+1)); done; echo $i",
        "for i in 1 2 3 4 5 6 7 8 9 10; do /bin/true; done",
        "seq 1 20000 | sort -r | md5sum",
        "head -c 1000000 /dev/urandom | gzip -1 | wc -c",
        "head -c 4000000 /dev/zero | cat > /dev/null; ls -la / /proc/self > /dev/null; cat /proc/cpuinfo /proc/meminfo > /dev/null",
        "echo hello > /tmp/a; cp /tmp/a /tmp/b; mv /tmp/b /tmp/c; grep -c hello /tmp/c; rm /tmp/a /tmp/c; mkdir -p /tmp/d/e; rmdir /tmp/d/e /tmp/d",
        "tar -cf - /etc 2>/dev/null | wc -c; find /etc -type f | wc -l; sed -e s/a/b/ /etc/passwd | awk -F: '{print $1}' | sort | uniq | wc -l",
    ];

    /// <summary>
    /// Boots kernels of <paramref name="module"/> (with kwemu's JIT and
    /// without, which run different paths), runs <paramref name="training"/>
    /// (default <see cref="DefaultTraining"/>) in each, and writes the
    /// functions they compiled to <paramref name="output"/> as the assembly
    /// <see cref="AssemblyNameFor"/>. An SMP kernel trains on two CPUs. Its machine code is compiled from it by
    /// crossgen (ReadyToRun); without that, the image still saves the IL
    /// compiler's work and RyuJIT compiles its methods on first call.
    /// </summary>
    public static async Task<BuildResult> BuildAsync(KernelModule module, Stream output, IReadOnlyList<string>? training = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(output);
        training ??= DefaultTraining;

        // The training's kernels share one module of their own: its shared code
        // starts empty (no image), and collects what every kernel compiled.
        var clock = Stopwatch.StartNew();
        var trainingModule = KernelModule.FromBytes(module.WireBytes);
        trainingModule.UseSharedCode(new WasmSharedCode { TieredJit = true, FixedMemory0 = true });
        int cpus = trainingModule.IsSmp ? 2 : 1;
        foreach (bool jit in (bool[])[true, false])
        {
            using var kernel = new Kernel(new KernelOptions { Module = trainingModule, Jit = jit, Cpus = cpus });
            Task<ExitResult> exited = kernel.BootAsync();
            foreach (string script in training)
            {
                GuestExecResult r = await kernel.RunAsync(script, new GuestExecOptions { Timeout = TimeSpan.FromMinutes(10), ConnectTimeout = TimeSpan.FromMinutes(5) }, cancellationToken).ConfigureAwait(false);
                if (r.ExitCode != 0) throw new InvalidOperationException($"the training script failed ({r.ExitCode}): {script}\n{r.Stderr}");
            }
            kernel.Stop("training done");
            await exited.ConfigureAwait(false);
        }
        var trained = new List<int>();
        foreach (var (index, _) in trainingModule.SharedCode.Entries) trained.Add(index);
        trained.Sort();
        TimeSpan trainingTime = clock.Elapsed;

        // The image: the same functions, compiled into a persisted assembly. The
        // instance is made but never run; the compiler reads its module and types.
        clock.Restart();
        var imageModule = KernelModule.FromBytes(module.WireBytes);
        WasmSharedCode builder = WasmCodeImage.CreateBuilder(AssemblyNameFor(module), fixedMemory0: true);
        imageModule.UseSharedCode(builder);
        using (var kernel = new Kernel(new KernelOptions { Module = imageModule, Jit = false }))
        {
            (WasmRuntime runtime, ModuleInstance instance, _) = kernel.Instantiate(Stopwatch.StartNew());
            WasmEngine engine = WasmEngine.Get(runtime);
            foreach (int index in trained) engine.CompileNow(instance.FuncAddrs[(Wacs.Core.Types.FuncIdx)index]);
        }
        WasmCodeImage.SaveResult saved = WasmCodeImage.Save(builder, module.WireBytes, output);
        return new BuildResult(saved.Functions, trained.Count, saved.Unsupported, saved.Dependent, saved.ILBytes, trainingTime, clock.Elapsed);
    }

    /// <summary>
    /// The shared code for a module's kernels: with the functions of the code
    /// image, if there is one and it was made for this module by this build of
    /// the engine. COMPUTERWELT_UNKERNEL_IMAGE=0 turns the image off;
    /// =path loads it from there (and the SMP kernel's from its name in the same folder).
    /// </summary>
    internal static WasmSharedCode SharedCodeFor(KernelModule module, out string status)
    {
        // A kernel's memory never changes size or moves (Kernel.AllocateGuestMemory: its minimum
        // is its maximum, in a mapping) unless COMPUTERWELT_UNKERNEL_MEMORY=array puts it in an array.
        var shared = new WasmSharedCode { TieredJit = true, FixedMemory0 = !Kernel.ArrayMemory };
        string? setting = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_IMAGE");
        if (setting == "0")
        {
            status = "off (COMPUTERWELT_UNKERNEL_IMAGE=0)";
            return shared;
        }
        Assembly? image;
        try
        {
            image = Find(setting, AssemblyNameFor(module));
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            status = "not loaded: " + e.Message;
            return shared;
        }
        catch (ImageMismatchException e)
        {
            status = "not used: " + e.Message;
            return shared;
        }
        if (image is null)
        {
            status = "none";
            return shared;
        }
        int functions = WasmCodeImage.Load(image, module.WireBytes, shared, out string? reason);
        status = functions > 0 ? $"{functions} functions ({image.GetName().Name})" : "not used: " + reason;
        return shared;
    }

    // The image is an assembly of the package, next to this one: an application
    // that took the package lists it among its own (deps.json); one that took the
    // project (this repository's tests) finds it in its output folder.
    //
    // Every file is checked against this build of the engine before it is loaded
    // (WasmCodeImage.MatchesEngine): the image's machine code has the engine in its
    // version bubble, and loading it against another build ends the process.
    static Assembly? Find(string? path, string name)
    {
        if (!string.IsNullOrEmpty(path))
        {
            string full = Path.GetFullPath(path);
            if (name == AssemblyName) return LoadChecked(full);
            string sibling = Path.Combine(Path.GetDirectoryName(full) ?? "", name + ".dll");
            return File.Exists(sibling) ? LoadChecked(sibling) : null;
        }
        foreach (string? dir in (string?[])[Path.GetDirectoryName(typeof(KernelImage).Assembly.Location), AppContext.BaseDirectory])
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string candidate = Path.Combine(dir, name + ".dll");
            if (File.Exists(candidate)) return LoadChecked(candidate);
        }
        // No file to check (a single-file application, say): only an image the application
        // lists among its own assemblies, which it was published with.
        try
        {
            return Assembly.Load(new AssemblyName(name));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    static Assembly LoadChecked(string file) =>
        WasmCodeImage.MatchesEngine(file, out string? reason) ? Assembly.LoadFrom(file) : throw new ImageMismatchException(reason!);

    sealed class ImageMismatchException(string message) : Exception(message);
}
