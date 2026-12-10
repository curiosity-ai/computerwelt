// Runs workloads.json on Computerwelt.Unkernel and prints one JSON line per
// measurement, in the same shape node/bench.mjs prints for the original
// unkernel SDK, so the two can be put side by side (compare.sh).
//
//   dotnet run -c Release -- [--kernel path.wasm] [--rounds N] [--interpret] [--no-jit] [--only substring]
using System.Diagnostics;
using System.Text.Json;
using Computerwelt.Unkernel;

string? kernelPath = null;
int rounds = 3;
bool interpret = false, jit = true;
string? only = null;
bool stats = Environment.GetEnvironmentVariable("UNKERNEL_BENCH_STATS") == "1";
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--kernel": kernelPath = args[++i]; break;
        case "--rounds": rounds = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--interpret": interpret = true; break;
        case "--no-jit": jit = false; break;
        case "--only": only = args[++i]; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

var workloads = JsonSerializer.Deserialize<Workload[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "workloads.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
string engine = (interpret ? "c#-interpreter" : "c#") + (jit ? "" : "-nojit");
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
    using var k = new Kernel(new KernelOptions { Module = module, Compile = !interpret, Jit = jit, Log = m => { if (m.StartsWith("[jit]", StringComparison.Ordinal)) Console.Error.WriteLine(m); } });
    Task<ExitResult> exited = k.BootAsync();
    await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(10) });
    Emit("boot to first exec", round, sw.Elapsed.TotalMilliseconds, $"decode {k.DecodeTime.TotalMilliseconds:0} ms, instantiate {k.InstantiateOnlyTime.TotalMilliseconds:0} ms, to entry {k.InstantiateTime.TotalMilliseconds:0} ms");

    foreach (Workload w in workloads)
    {
        if (only is not null && !w.Name.Contains(only, StringComparison.Ordinal)) continue;
        int repeat = Math.Max(1, w.Repeat);
        byte[] input = new byte[w.InputBytes];
        var proc = Process.GetCurrentProcess();
        TimeSpan cpu0 = proc.TotalProcessorTime;
        long h0 = k.Stats.HandoffTicks;
        long sw0 = k.Stats.Switches, id0 = k.Stats.Idles, it0 = k.Stats.IdleTicks, y0 = k.Stats.Yields;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        TimeSpan pause = GC.GetTotalPauseDuration();
        long alloc = GC.GetTotalAllocatedBytes();
        sw.Restart();
        GuestExecResult r = null!;
        for (int i = 0; i < repeat; i++)
            r = await k.ExecAsync(w.File, w.Args, new GuestExecOptions { Input = input, MaxBuffer = 64 << 20 });
        double ms = sw.Elapsed.TotalMilliseconds / repeat;
        string? bad = r.ExitCode != 0 ? $"exit {r.Status}: {r.Stderr}"
            : w.Expect is not null && r.Stdout != w.Expect ? $"unexpected output {r.Stdout}"
            : w.OutputBytes > 0 && r.StdoutBytes.Length != w.OutputBytes ? $"{r.StdoutBytes.Length} bytes of output" : null;
        string gc = $"gc {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2}, pause {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:F0} ms, alloc {(GC.GetTotalAllocatedBytes() - alloc) >> 20} MiB";
        if (stats)
            gc += $", switches {(k.Stats.Switches - sw0) / (double)repeat:0.#}, idles {(k.Stats.Idles - id0) / (double)repeat:0.#} ({Stopwatch.GetElapsedTime(0, k.Stats.IdleTicks - it0).TotalMilliseconds / repeat:0.#} ms), yields {(k.Stats.Yields - y0) / (double)repeat:0.#}, handoff {Stopwatch.GetElapsedTime(0, k.Stats.HandoffTicks - h0).TotalMilliseconds / repeat:0.#} ms, cpu {(Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / repeat:0} ms";
        Emit(w.Name, round, ms, bad ?? (jit ? gc + "; jit: " + k.Jit : gc));
    }
    k.Stop();
    await exited;
}
return 0;

sealed record Workload(string Name, string File, string[] Args, int Repeat, int InputBytes, int OutputBytes, string? Expect);
