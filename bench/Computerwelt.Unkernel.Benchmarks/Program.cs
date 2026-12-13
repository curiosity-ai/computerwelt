// Runs workloads.json on Computerwelt.Unkernel and prints one JSON line per
// measurement, in the same shape node/bench.mjs prints for the original
// unkernel SDK, so the two can be put side by side (compare.sh).
//
//   dotnet run -c Release -- [--kernel path.wasm] [--rounds N] [--interpret] [--no-jit] [--only substring] [--cpus N] [--fork] [--wrap] [--huge-pages]
//
// --cpus N boots the SMP kernel on N CPUs. --fork adds a row per round: a snapshot of the
// machine, then three kernels restored from it, to their first exec (guest memory as a
// copy-on-write view of the snapshot's). COMPUTERWELT_UNKERNEL_MEMORY=array compares the
// managed-array backing of guest memory.
using System.Diagnostics;
using System.Text.Json;
using Computerwelt.Unkernel;

string? kernelPath = null;
int rounds = 3;
bool interpret = false, jit = true, fork = false, wrap = Environment.GetEnvironmentVariable("UNKERNEL_BENCH_WRAP") == "1";
bool hugePages = Environment.GetEnvironmentVariable("UNKERNEL_BENCH_HUGE_PAGES") == "1";
int cpus = 1;
string? only = null;
string workloadsPath = Path.Combine(AppContext.BaseDirectory, "workloads.json");
bool stats = Environment.GetEnvironmentVariable("UNKERNEL_BENCH_STATS") == "1";
// BENCH_WINDOW_LOG=FILE: each workload's start and end, CLOCK_MONOTONIC ns (perf record -k 1's clock), for bench/codegen-compare.
string? windowLog = Environment.GetEnvironmentVariable("BENCH_WINDOW_LOG");
static long MonotonicNs() => (long)(Stopwatch.GetTimestamp() * (1e9 / Stopwatch.Frequency));
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--kernel": kernelPath = args[++i]; break;
        case "--rounds": rounds = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--interpret": interpret = true; break;
        case "--no-jit": jit = false; break;
        case "--only": only = args[++i]; break;
        case "--cpus": cpus = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--wrap": wrap = true; break;
        case "--huge-pages": hugePages = true; break;
        case "--fork": fork = true; break;
        case "--workloads": workloadsPath = Path.GetFullPath(args[++i]); break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

var workloads = JsonSerializer.Deserialize<Workload[]>(File.ReadAllText(workloadsPath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
string engine = (interpret ? "c#-interpreter" : "c#") + (jit ? "" : "-nojit") + (cpus > 1 ? $"-{cpus}cpu" : "")
    + (Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_MEMORY") == "array" ? "-array" : "");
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
    var options = new KernelOptions { Module = module, Cpus = cpus, Compile = !interpret, Jit = jit, MemoryAccess = wrap ? GuestMemoryAccess.Wrapped : GuestMemoryAccess.Checked, HugePages = hugePages, Log = m => { if (m.StartsWith("[jit]", StringComparison.Ordinal)) Console.Error.WriteLine(m); } };
    using var k = new Kernel(options);
    Task<ExitResult> exited = k.BootAsync();
    await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(10) });
    Emit("boot to first exec", round, sw.Elapsed.TotalMilliseconds, $"decode {k.DecodeTime.TotalMilliseconds:0} ms, instantiate {k.InstantiateOnlyTime.TotalMilliseconds:0} ms, to entry {k.InstantiateTime.TotalMilliseconds:0} ms, image {(cpus > 1 ? module.Smp : module)?.CodeImage}");

    foreach (Workload w in workloads)
    {
        if (only is not null && !w.Name.Contains(only, StringComparison.Ordinal)) continue;
        int repeat = Math.Max(1, w.Repeat);
        // inputFile: a host file as the input ($NAME: the file an environment variable names).
        byte[] input = w.InputFile is { } f ? File.ReadAllBytes(f.StartsWith('$') ? Environment.GetEnvironmentVariable(f[1..]) ?? throw new InvalidOperationException($"{f} is not set") : f) : new byte[w.InputBytes];
        var proc = Process.GetCurrentProcess();
        TimeSpan cpu0 = proc.TotalProcessorTime;
        long h0 = k.Stats.HandoffTicks;
        long sw0 = k.Stats.Switches, id0 = k.Stats.Idles, it0 = k.Stats.IdleTicks, y0 = k.Stats.Yields;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        TimeSpan pause = GC.GetTotalPauseDuration();
        long alloc = GC.GetTotalAllocatedBytes();
        sw.Restart();
        long window0 = MonotonicNs();
        GuestExecResult r = null!;
        for (int i = 0; i < repeat; i++)
            r = await k.ExecAsync(w.File, w.Args, new GuestExecOptions { Input = input, MaxBuffer = 64 << 20 });
        double ms = sw.Elapsed.TotalMilliseconds / repeat;
        if (windowLog is not null) File.AppendAllText(windowLog, $"{w.Name}\t{round}\t{window0}\t{MonotonicNs()}\n");
        string? bad = r.ExitCode != 0 ? $"exit {r.Status}: {r.Stderr}"
            : w.Expect is not null && r.Stdout != w.Expect ? $"unexpected output {r.Stdout}"
            : w.OutputBytes > 0 && r.StdoutBytes.Length != w.OutputBytes ? $"{r.StdoutBytes.Length} bytes of output" : null;
        string gc = $"gc {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2}, pause {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:F0} ms, alloc {(GC.GetTotalAllocatedBytes() - alloc) >> 20} MiB";
        if (stats)
            gc += $", switches {(k.Stats.Switches - sw0) / (double)repeat:0.#}, idles {(k.Stats.Idles - id0) / (double)repeat:0.#} ({Stopwatch.GetElapsedTime(0, k.Stats.IdleTicks - it0).TotalMilliseconds / repeat:0.#} ms), yields {(k.Stats.Yields - y0) / (double)repeat:0.#}, handoff {Stopwatch.GetElapsedTime(0, k.Stats.HandoffTicks - h0).TotalMilliseconds / repeat:0.#} ms, cpu {(Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds / repeat:0} ms";
        Emit(w.Name, round, ms, bad ?? (jit ? gc + "; jit: " + k.Jit : gc));
    }
    if (fork && only is null)
    {
        sw.Restart();
        KernelSnapshot snap = await k.SnapshotAsync();
        double snapMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var forks = new Kernel[3];
        var ready = new Task[3];
        for (int i = 0; i < forks.Length; i++)
        {
            forks[i] = new Kernel(options with { Restore = snap, Cpus = 0, Disks = snap.ForkDisks() });
            _ = forks[i].BootAsync();
            ready[i] = forks[i].ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(10) });
        }
        await Task.WhenAll(ready);
        Emit("fork 3 from snapshot", round, sw.Elapsed.TotalMilliseconds, $"snapshot {snapMs:0} ms, {snap.StoredBytes >> 20} MiB stored, rss {Process.GetCurrentProcess().WorkingSet64 >> 20} MiB");
        foreach (Kernel f in forks)
        {
            f.Stop();
            await f.Exited;
            f.Dispose();
        }
    }
    k.Stop();
    await exited;
}
return 0;

sealed record Workload(string Name, string File, string[] Args, int Repeat, int InputBytes, int OutputBytes, string? Expect, string? InputFile = null);
