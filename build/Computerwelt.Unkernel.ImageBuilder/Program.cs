// Writes the kernel's code image: Computerwelt.Unkernel.Image.dll (IL), for
// build/build-image.sh to compile to machine code. --smp writes the SMP
// kernel's (the bundle's patch applied): Computerwelt.Unkernel.Image.Smp.dll.
//
//   dotnet run -c Release --project build/Computerwelt.Unkernel.ImageBuilder -- <output.dll> [--kernel unkernel.wasm] [--smp]
using Computerwelt.Unkernel;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Computerwelt.Unkernel.ImageBuilder <output.dll> [--kernel unkernel.wasm] [--smp]");
    return 2;
}
string output = Path.GetFullPath(args[0]);
KernelModule module = KernelModules.Bundled;
bool smp = false;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--kernel" && i + 1 < args.Length) module = KernelModule.FromFile(args[++i]);
    else if (args[i] == "--smp") smp = true;
}
if (smp)
{
    if (module.Smp is not { } smpModule)
    {
        Console.Error.WriteLine("--smp: this kernel is not SMP and carries no SMP patch");
        return 2;
    }
    module = smpModule;
}

Directory.CreateDirectory(Path.GetDirectoryName(output)!);
string temp = output + ".tmp";
KernelImage.BuildResult result;
using (var stream = File.Create(temp))
{
    result = await KernelImage.BuildAsync(module, stream);
}
File.Move(temp, output, overwrite: true);
Console.WriteLine($"{output}: {result.Functions} functions ({result.Trained} trained, {result.Unsupported} unsupported, {result.Dependent} dependent), " +
    $"{result.ILBytes / 1048576.0:F1} MiB of IL; training {result.TrainingTime.TotalSeconds:F1} s, compile {result.CompileTime.TotalSeconds:F1} s");
return 0;
