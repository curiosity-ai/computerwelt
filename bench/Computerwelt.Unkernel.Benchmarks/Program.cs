// Runs workloads.json on Computerwelt.Unkernel and prints one JSON line per
// measurement, in the same shape node/bench.mjs prints for the original
// unkernel SDK, so the two can be put side by side (compare.sh).
//
//   dotnet run -c Release -- [--kernel path.wasm] [--rounds N] [--interpret] [--filter name-substring]
using System.Diagnostics;
using System.Text.Json;
using Computerwelt.Unkernel;

string? kernelPath = null;
int rounds = 3;
bool interpret = false;
string? filter = null;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--kernel": kernelPath = args[++i]; break;
        case "--rounds": rounds = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--interpret": interpret = true; break;
        case "--filter": filter = args[++i]; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

var workloads = JsonSerializer.Deserialize<Workload[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "workloads.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
string engine = interpret ? "c#-interpreter" : "c#";
void Emit(string name, int round, double ms, string? note = null) =>
    Console.WriteLine(JsonSerializer.Serialize(new { engine, name, round, ms = Math.Round(ms, 1), note }));

var sw = Stopwatch.StartNew();
KernelModule module = kernelPath is null ? KernelModules.Bundled : KernelModule.FromFile(kernelPath);
Emit("load module", 0, sw.Elapsed.TotalMilliseconds);

// Each round boots a fresh kernel: round 1 compiles every function it calls,
// later rounds take the compiled code round 1 left in the module (WasmSharedCode).
for (int round = 1; round <= rounds; round++)
{
    sw.Restart();
    using var k = new Kernel(new KernelOptions { Module = module, Compile = !interpret, Log = _ => { } });
    Task<ExitResult> exited = k.BootAsync();
    await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(10) });
    Emit("boot to first exec", round, sw.Elapsed.TotalMilliseconds, $"instantiate {k.InstantiateTime.TotalMilliseconds:0} ms");

    foreach (Workload w in workloads)
    {
        if (filter is not null && !w.Name.Contains(filter, StringComparison.Ordinal)) continue;
        int repeat = Math.Max(1, w.Repeat);
        byte[] input = new byte[w.InputBytes];
        sw.Restart();
        GuestExecResult r = null!;
        for (int i = 0; i < repeat; i++)
            r = await k.ExecAsync(w.File, w.Args, new GuestExecOptions { Input = input, MaxBuffer = 64 << 20 });
        double ms = sw.Elapsed.TotalMilliseconds / repeat;
        string? bad = r.ExitCode != 0 ? $"exit {r.Status}: {r.Stderr}"
            : w.Expect is not null && r.Stdout != w.Expect ? $"unexpected output {r.Stdout}"
            : w.OutputBytes > 0 && r.StdoutBytes.Length != w.OutputBytes ? $"{r.StdoutBytes.Length} bytes of output" : null;
        Emit(w.Name, round, ms, bad);
    }
    k.Stop();
    await exited;
}
return 0;

sealed record Workload(string Name, string File, string[] Args, int Repeat, int InputBytes, int OutputBytes, string? Expect);
