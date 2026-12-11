// Writes the kernel's code image: Computerwelt.Unkernel.Image.dll (IL), for
// build/build-image.sh to compile to machine code.
//
//   dotnet run -c Release --project build/Computerwelt.Unkernel.ImageBuilder -- <output.dll> [--kernel unkernel.wasm]
using Computerwelt.Unkernel;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: Computerwelt.Unkernel.ImageBuilder <output.dll> [--kernel unkernel.wasm]");
    return 2;
}
string output = Path.GetFullPath(args[0]);
KernelModule module = KernelModules.Bundled;
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--kernel" && i + 1 < args.Length) module = KernelModule.FromFile(args[++i]);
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
