// Compiling C# inside the Linux sandbox: the .NET SDK image run as a container on
// Computerwelt.Unkernel, a console project built with `dotnet build`, and where the time goes.
//
//   dotnet run -c Release -- prepare [--snapshot FILE] [--image REF] [--memory MiB] [--cpus N] [--tmpfs-sdk] [--no-aslr] [--cmd NAME=SCRIPT]...
//       starts the container, creates /src/hello (dotnet new console), restores and builds it
//       once, and saves the container to FILE (default artifacts/dotnet-build.snap).
//   dotnet run -c Release -- run [--snapshot FILE] [--rounds N] [--cmd NAME=SCRIPT]... [--only NAME] [--wrap] [--huge-pages]
//       resumes the snapshot and runs each command, printing one JSON line per command with the
//       wall time and what the guest (/proc/stat, /proc/vmstat), the 9p mounts and this process did.
//
// Each round resumes the snapshot afresh, so every round starts from the same machine.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Computerwelt.Containers;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;
using Memory.Introspect;
using Memory.Introspect.Trace;

string mode = args.Length > 0 ? args[0] : "run";
string snapshotPath = Path.GetFullPath(Path.Combine(FindRepo(), "artifacts", "dotnet-build.snap"));
string image = "mcr.microsoft.com/dotnet/sdk:11.0";
int memory = 8192, cpus = 1, rounds = 1;
bool hugePages = Environment.GetEnvironmentVariable("DOTNET_BUILD_BENCH_HUGE_PAGES") == "1";
var extraEnv = new List<string>();
bool tmpfsSdk = false, noAslr = false, wrap = Environment.GetEnvironmentVariable("DOTNET_BUILD_BENCH_WRAP") == "1", perRequest = Environment.GetEnvironmentVariable("DOTNET_BUILD_BENCH_9P") == "1";
string? only = null, kernelPath = null, profileDir = null;
var commands = new List<(string Name, string Script)>();
for (int i = mode == "linux" ? 2 : 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--snapshot": snapshotPath = Path.GetFullPath(args[++i]); break;
        case "--image": image = args[++i]; break;
        case "--memory": memory = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--cpus": cpus = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--rounds": rounds = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--tmpfs-sdk": tmpfsSdk = true; break;
        case "--no-aslr": noAslr = true; break;
        case "--9p": perRequest = true; break;
        case "--wrap": wrap = true; break;
        case "--huge-pages": hugePages = true; break;
        case "--env": extraEnv.Add(args[++i]); break;
        case "--profile": profileDir = Path.GetFullPath(args[++i]); break;
        case "--only": only = args[++i]; break;
        case "--kernel": kernelPath = args[++i]; break;
        case "--cmd":
            string c = args[++i];
            int eq = c.IndexOf('=', StringComparison.Ordinal);
            commands.Add(eq > 0 ? (c[..eq], c[(eq + 1)..]) : (c, c));
            break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

const string Project = "/src/hello";
// DOTNET_CLI_HOME and the NuGet folders live in the container's writable layer, so the
// snapshot carries the restore and the first-run sentinel.
var env = new Dictionary<string, string>
{
    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
    ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
    ["DOTNET_NOLOGO"] = "1",
    ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
    ["MSBUILDTERMINALLOGGER"] = "off",
};
// prepare --env NAME=VALUE: in the container's environment, so in the MSBuild and compiler servers
// the snapshot keeps (a variable given to a later command reaches only that command's processes).
foreach (string e in extraEnv)
{
    int eq = e.IndexOf('=');
    if (eq <= 0) { Console.Error.WriteLine($"--env {e}: NAME=VALUE"); return 2; }
    env[e[..eq]] = e[(eq + 1)..];
}

if (mode == "linux") return await Linux(args[1]);
if (mode == "prepare") return await Prepare();
if (mode == "run") return await Run();
Console.Error.WriteLine($"unknown mode {mode}: prepare or run");
return 2;

async Task<int> Prepare()
{
    var sw = Stopwatch.StartNew();
    ContainerBuilder b = Container.Create(image).WithMemory(memory).WithWritableLayerSize(memory / 2)
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromHours(1), MaxOutputBytes = 64_000_000 })
        .WithEnvironment(env);
    if (cpus > 1) b.ConfigureSandbox(s => s.WithCpus(cpus));
    if (kernelPath is not null) b.ConfigureSandbox(s => s.WithKernel(KernelModule.FromFile(kernelPath)));
    await using Container c = await b.StartAsync();
    Log($"container started in {sw.Elapsed.TotalSeconds:F1} s");
    if (noAslr)
    {
        // Every process maps its libraries and heaps at the same addresses from run to run, so the
        // aarch64 blocks a build executes are the same bytes in every resumed copy of the machine.
        await Step(c, "no aslr", "echo 0 > /proc/sys/kernel/randomize_va_space && cat /proc/sys/kernel/randomize_va_space");
    }
    await Step(c, "sdk", "dotnet --version");
    if (tmpfsSdk)
    {
        // The SDK copied into the writable layer (guest memory), so no file of it is read over 9p.
        await Step(c, "copy sdk", "set -e; mkdir -p /opt/dotnet; cp -a /usr/share/dotnet/. /opt/dotnet/; ln -sf /opt/dotnet/dotnet /usr/bin/dotnet; du -sh /opt/dotnet");
    }
    await Step(c, "new", $"mkdir -p {Project} && cd {Project} && dotnet new console --no-restore --force && cat *.csproj");
    await Step(c, "restore", $"cd {Project} && dotnet restore");
    await Step(c, "first build", $"cd {Project} && dotnet build --no-restore");
    // Warm the build servers (the MSBuild server and Roslyn's VBCSCompiler), which outlive a build
    // and are in the snapshot still running, their code compiled: a resumed machine builds with them.
    await Step(c, "warm (no-op)", $"cd {Project} && dotnet build --no-restore");
    await Step(c, "warm (edit)", $"cd {Project} && echo '// warm' >> Program.cs && dotnet build --no-restore -clp:PerformanceSummary | grep -E 'Csc|Elapsed|rror'");
    await Step(c, "settle", "sync; ps -e -o pid,etime,args");
    // Round -1: the same commands before the snapshot.
    foreach ((string name, string script) in commands) await Measure(c, -1, name, script);
    sw.Restart();
    ContainerSnapshot snap = await c.SnapshotAsync();
    Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);
    await using (FileStream f = File.Create(snapshotPath)) snap.Encode(f);
    Log($"snapshot: {new FileInfo(snapshotPath).Length >> 20} MiB in {sw.Elapsed.TotalSeconds:F1} s -> {snapshotPath}");
    // --cmd: measured here too, in the machine that took the snapshot (round 0), to set
    // against the same commands in a machine resumed from it.
    foreach ((string name, string script) in commands) await Measure(c, 0, name, script);
    return 0;
}

async Task<int> Run()
{
    if (commands.Count == 0)
    {
        commands.Add(("cli startup", "dotnet --version"));
        commands.Add(("build (no-op)", $"cd {Project} && dotnet build --no-restore -clp:PerformanceSummary"));
        commands.Add(("build (edit)", $"cd {Project} && echo '// {Guid.NewGuid()}' >> Program.cs && dotnet build --no-restore -clp:PerformanceSummary"));
    }
    Stopwatch sw = Stopwatch.StartNew();
    ContainerSnapshot snap;
    await using (FileStream f = File.OpenRead(snapshotPath)) snap = ContainerSnapshot.Decode(f);
    Log($"snapshot read in {sw.Elapsed.TotalSeconds:F1} s ({snap.Kernel.StoredBytes >> 20} MiB stored)");
    var store = new ImageStore();
    for (int round = 1; round <= rounds; round++)
    {
        sw.Restart();
        ContainerBuilder b = Container.Create(image).WithImageStore(store).WithPullPolicy(PullPolicy.Never).FromSnapshot(snap)
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromHours(1), MaxOutputBytes = 64_000_000 });
        if (kernelPath is not null) b.ConfigureSandbox(s => s.WithKernel(KernelModule.FromFile(kernelPath)));
        if (wrap) b.WithMemoryAccess(GuestMemoryAccess.Wrapped);
        if (hugePages) b.WithHugePages();
        await using Container c = await b.StartAsync();
        Emit(new { round, name = "resume", seconds = Math.Round(sw.Elapsed.TotalSeconds, 2) });
        foreach ((string name, string script) in commands)
        {
            if (only is not null && !name.Contains(only, StringComparison.Ordinal)) continue;
            await Measure(c, round, name, script);
        }
    }
    return 0;
}

// The steps of steps.json on LinuxSandbox, as node/dotnet-build.mjs runs them on the original
// unkernel SDK: the image's files (a host directory, args[1]) mounted read-only over 9p.
async Task<int> Linux(string root)
{
    using JsonDocument spec = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "steps.json")));
    string[] envs = [.. spec.RootElement.GetProperty("env").EnumerateArray().Select(e => e.GetString()!)];
    var sw = Stopwatch.StartNew();
    LinuxSandboxBuilder lb = LinuxSandbox.CreateBuilder();
    if (kernelPath is not null) lb.WithKernel(KernelModule.FromFile(kernelPath));
    if (cpus > 1) lb.WithCpus(cpus);
    await using LinuxSandbox s = lb.WithMemory(memory)
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromHours(1), MaxOutputBytes = 64_000_000 })
        .WithMount("/cw/l/0", new RealFileSystem(root, RealFileSystemMode.ReadOnly, RealFileSystem.Unlimited), readOnly: true)
        .Build();
    ExecResult r = await s.RunAsync("/bin/sh", ["-c", spec.RootElement.GetProperty("setup").GetString()!]);
    string engine = "c#" + (kernelPath is null ? "" : "-" + Path.GetFileNameWithoutExtension(kernelPath)) + (cpus > 1 ? $"-{cpus}cpu" : "") + (Environment.GetEnvironmentVariable("COMPUTERWELT_JIT_THREADS") is { } jt ? "-jt" + jt : "");
    Emit(new { engine, name = "boot + setup", seconds = Math.Round(sw.Elapsed.TotalSeconds, 2), exit = r.ExitCode, @out = (r.Stdout.ToString() + r.Stderr.ToString()).Trim() });
    foreach (JsonElement step in spec.RootElement.GetProperty("steps").EnumerateArray())
    {
        string name = step[0].GetString()!, script = step[1].GetString()!;
        sw.Restart();
        r = await s.RunAsync("/bin/chroot", ["/cw/r", "/usr/bin/env", "-i", .. envs, "/bin/sh", "-c", script]);
        string o = string.Join(" | ", (r.Stdout.ToString() + r.Stderr.ToString()).Split('\n').Where(l => l.Contains("Csc", StringComparison.Ordinal) || l.Contains("Time Elapsed", StringComparison.Ordinal) || l.Contains("rror", StringComparison.Ordinal) || (l.Length > 0 && char.IsDigit(l[0]) && l.Contains('.', StringComparison.Ordinal))));
        Emit(new { engine, name, seconds = Math.Round(sw.Elapsed.TotalSeconds, 2), exit = r.ExitCode, @out = o, jit = s.Kernel!.Jit.ToString() });
    }
    return 0;
}

async Task Step(Container c, string name, string script)
{
    var sw = Stopwatch.StartNew();
    ExecResult r = await c.ExecAsync(script);
    Log($"{name}: exit {r.ExitCode} in {sw.Elapsed.TotalSeconds:F1} s\n{Tail(r.Stdout.ToString(), 30)}{Tail(r.Stderr.ToString(), 30)}");
    if (r.ExitCode != 0) throw new InvalidOperationException($"{name} failed");
}

async Task Measure(Container c, int round, string name, string script)
{
    if (name.StartsWith("raw:", StringComparison.Ordinal))
    {
        // As prepare's steps run: the script alone, its output collected by the exec.
        var raw = Stopwatch.StartNew();
        ExecResult rr = await c.ExecAsync(script);
        Emit(new { round, name, seconds = Math.Round(raw.Elapsed.TotalSeconds, 2), exit = rr.ExitCode, tail = Tail(rr.Stdout.ToString() + rr.Stderr.ToString(), 5) });
        return;
    }
    // Guest counters before and after, read in the same exec so the host's gaps are not counted.
    const string Probe = "head -1 /proc/stat; grep -E '^(pgfault|pgmajfault|pgpgin) ' /proc/vmstat | tr '\\n' ' '; echo";
    string wrapped = $"{Probe}; echo @@@; ( {script} ) > /tmp/bench.out 2>&1; echo \"exit=$?\"; echo @@@; {Probe}";
    var mounts = c.Sandbox.Mounts.Values.ToList();
    var before9p = mounts.Select(m => (m.Path, m.Stats, m.RequestStats)).ToList();
    Process self = Process.GetCurrentProcess();
    TimeSpan cpu0 = self.TotalProcessorTime;
    long alloc0 = GC.GetTotalAllocatedBytes();
    int gc0 = GC.CollectionCount(0), gc2 = GC.CollectionCount(2);
    TimeSpan pause0 = GC.GetTotalPauseDuration();
    Kernel k = c.Sandbox.Kernel!;
    JitStats j0 = Copy(k.Jit);
    ulong[]? kw0 = k.Jit.Kwemu;
    long switches0 = k.Stats.Switches, idles0 = k.Stats.Idles, idleTicks0 = k.Stats.IdleTicks, handoff0 = Interlocked.Read(ref k.Stats.HandoffTicks);
    Dictionary<string, double> threads0 = ThreadCpu();
    Profile? profile = profileDir is null ? null : await Profile.StartAsync(profileDir, $"r{round}-{Safe(name)}");
    var sw = Stopwatch.StartNew();
    ExecResult r = await c.ExecAsync(wrapped);
    double wall = sw.Elapsed.TotalSeconds;
    Dictionary<string, double> threads1 = ThreadCpu();
    if (profile is not null) await profile.StopAsync();
    self.Refresh();
    double hostCpu = (self.TotalProcessorTime - cpu0).TotalSeconds;
    string[] parts = r.Stdout.ToString().Split("@@@\n");
    string output = Encoding.UTF8.GetString(await c.ReadFileAsync("/tmp/bench.out"));
    (long[] st0, Dictionary<string, long> vm0) = ParseProbe(parts[0]);
    (long[] st1, Dictionary<string, long> vm1) = ParseProbe(parts.Length > 2 ? parts[2] : "");
    // /proc/stat cpu: user nice system idle iowait irq softirq steal (USER_HZ = 100)
    double J(int i) => (st1.ElementAtOrDefault(i) - st0.ElementAtOrDefault(i)) / 100.0;
    var ninep = new List<object>();
    foreach ((string path, MountStats s0, IReadOnlyList<MountRequestStats> rq0) in before9p)
    {
        Mount m = mounts.First(x => x.Path == path);
        MountStats s1 = m.Stats;
        if (s1.Requests == s0.Requests) continue;
        var byType = m.RequestStats.Select(q =>
        {
            MountRequestStats p = rq0.FirstOrDefault(x => x.Message == q.Message);
            return new { msg = q.Message, n = q.Count - p.Count, ms = Math.Round((q.Latency - p.Latency).TotalMilliseconds), handler_ms = Math.Round((q.Handler - p.Handler).TotalMilliseconds) };
        }).Where(x => x.n > 0).OrderByDescending(x => x.ms).ToList();
        ninep.Add(new { path, requests = s1.Requests - s0.Requests, read_mb = Math.Round((s1.BytesRead - s0.BytesRead) / 1e6, 1), written_mb = Math.Round((s1.BytesWritten - s0.BytesWritten) / 1e6, 1), by_type = perRequest ? byType : byType.Take(5).ToList() });
    }
    string exit = parts.Length > 1 ? parts[1].Trim() : $"exit={r.ExitCode}";
    Emit(new
    {
        round,
        name,
        exit,
        seconds = Math.Round(wall, 2),
        guest = new { user = J(0) + J(1), system = J(2), idle = J(3), iowait = J(4), irq = J(5) + J(6), pgfault = D("pgfault"), pgmajfault = D("pgmajfault"), pgpgin_kb = D("pgpgin") },
        jit = new { compiled = k.Jit.Compiled - j0.Compiled, cache_hits = k.Jit.CacheHits - j0.CacheHits, freed = k.Jit.Freed - j0.Freed, failed = k.Jit.Failed - j0.Failed, live = k.Jit.Live, kib = (k.Jit.Bytes - j0.Bytes) >> 10,
            compile_s = Math.Round(Stopwatch.GetElapsedTime(0, k.Jit.CompileTicks - j0.CompileTicks).TotalSeconds, 2), background = k.Jit.Background - j0.Background,
            background_s = Math.Round(Stopwatch.GetElapsedTime(0, k.Jit.BackgroundTicks - j0.BackgroundTicks).TotalSeconds, 2) },
        // kwemu's own counters, from a kernel built with -Dkwemu-stats (--kernel): as of the
        // command's last compile.
        kwemu = k.Jit.Kwemu is { } kw ? KwemuCounters.Delta(kw, kw0) : null,
        kernel = new { switches = k.Stats.Switches - switches0, idles = k.Stats.Idles - idles0, idle_s = Math.Round(Stopwatch.GetElapsedTime(0, k.Stats.IdleTicks - idleTicks0).TotalSeconds, 2), handoff_s = Math.Round(Stopwatch.GetElapsedTime(0, Interlocked.Read(ref k.Stats.HandoffTicks) - handoff0).TotalSeconds, 2) },
        host = new { cpu = Math.Round(hostCpu, 2), alloc_mb = (GC.GetTotalAllocatedBytes() - alloc0) >> 20, gc0 = GC.CollectionCount(0) - gc0, gc2 = GC.CollectionCount(2) - gc2,
            gc_pause_s = Math.Round((GC.GetTotalPauseDuration() - pause0).TotalSeconds, 2) },
        // This process's CPU by thread name (/proc/self/task), seconds: the kernel's thread,
        // the background compilers, the 9p server, the GC, the thread pool; "wait:" names
        // the time those threads were runnable but waited for a CPU (another load, or too
        // many of this process's own threads at once).
        threads = threads1.Select(t => (t.Key, Cpu: t.Value - threads0.GetValueOrDefault(t.Key))).Where(t => t.Cpu >= 0.05)
            .OrderByDescending(t => t.Cpu).ToDictionary(t => t.Key, t => Math.Round(t.Cpu, 2)),
        ninep,
        tail = Tail(output, 25),
    });
    long D(string k) => vm1.GetValueOrDefault(k) - vm0.GetValueOrDefault(k);
}

// CPU seconds per thread name, from /proc/self/task/*/stat (utime + stime, in clock ticks of 1/100 s).
static Dictionary<string, double> ThreadCpu()
{
    var cpu = new Dictionary<string, double>();
    try
    {
        foreach (string task in Directory.EnumerateDirectories("/proc/self/task"))
        {
            string stat;
            try { stat = File.ReadAllText(Path.Combine(task, "stat")); }
            catch (IOException) { continue; }
            int open = stat.IndexOf('('), close = stat.LastIndexOf(')');
            if (open < 0 || close < open) continue;
            string comm = stat[(open + 1)..close];
            string[] f = stat[(close + 2)..].Split(' ');
            // f[0] is field 3 (state): utime is field 14, stime 15.
            double t = (long.Parse(f[11], CultureInfo.InvariantCulture) + long.Parse(f[12], CultureInfo.InvariantCulture)) / 100.0;
            cpu[comm] = cpu.GetValueOrDefault(comm) + t;
            // schedstat: ns on a CPU, ns waiting for one on the run queue, timeslices.
            try
            {
                string[] ss = File.ReadAllText(Path.Combine(task, "schedstat")).Split(' ');
                cpu["wait:" + comm] = cpu.GetValueOrDefault("wait:" + comm) + long.Parse(ss[1], CultureInfo.InvariantCulture) / 1e9;
            }
            catch (IOException)
            {
                // No schedstat (kernel without CONFIG_SCHED_INFO).
            }
        }
    }
    catch (DirectoryNotFoundException)
    {
        // Not Linux: no breakdown.
    }
    return cpu;
}

static string Safe(string name) => new([.. name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')]);

static JitStats Copy(JitStats s) => new() { Compiled = s.Compiled, CacheHits = s.CacheHits, Freed = s.Freed, Failed = s.Failed, Bytes = s.Bytes, CompileTicks = s.CompileTicks, Background = s.Background, BackgroundTicks = s.BackgroundTicks };

static (long[] Stat, Dictionary<string, long> Vm) ParseProbe(string s)
{
    string[] lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    long[] stat = lines.Length > 0 && lines[0].StartsWith("cpu ", StringComparison.Ordinal)
        ? [.. lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => long.Parse(x, CultureInfo.InvariantCulture))] : [];
    var vm = new Dictionary<string, long>();
    if (lines.Length > 1)
    {
        string[] f = lines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < f.Length; i += 2) vm[f[i]] = long.Parse(f[i + 1], CultureInfo.InvariantCulture);
    }
    return (stat, vm);
}

static string Tail(string s, int lines)
{
    string[] l = s.TrimEnd().Split('\n');
    return l.Length <= lines ? s : string.Join('\n', l[^lines..]) + "\n";
}

static void Emit(object o) => Console.WriteLine(JsonSerializer.Serialize(o));

static void Log(string s) => Console.Error.WriteLine(s);

static string FindRepo()
{
    for (string? d = AppContext.BaseDirectory; d is not null; d = Path.GetDirectoryName(d))
        if (File.Exists(Path.Combine(d, "Computerwelt.slnx"))) return d;
    return Directory.GetCurrentDirectory();
}

/// <summary>
/// --profile: an EventPipe session on this process (Memory.Introspect) for one command: the
/// GC's allocation ticks (one per ~100 KB allocated) with their stacks, and rundown so the IL
/// compiler's dynamic methods have names. Written as DIR/NAME.nettrace, and reported as
/// DIR/NAME.txt: the allocated types and the call stacks they came from.
/// Not the sample profiler: it suspends the runtime ~100 times a second, and the kernel's
/// compiled code runs long stretches between safe points, so every sample stalls the guest
/// (a 36 s build had not finished after 20 minutes). CPU time is `perf` with
/// DOTNET_PerfMapEnabled=1 (README).
/// </summary>
sealed class Profile
{
    readonly string _dir, _name;
    readonly CancellationTokenSource _stop = new();
    readonly Task<TraceResult> _trace;
    readonly MemoryIntrospector _introspector = MemoryIntrospector.Create(new MemoryIntrospectorOptions());

    Profile(string dir, string name)
    {
        _dir = dir;
        _name = name;
        Directory.CreateDirectory(dir);
        // On the thread pool: the collection runs synchronously until the session ends.
        _trace = Task.Run(() => _introspector.CollectTraceAsync(Environment.ProcessId, new TraceCollectionOptions
        {
            Duration = TimeSpan.FromHours(2),
            OutputPath = Path.Combine(dir, name + ".nettrace"),
            ClrEvents = AllocationTracing.RequiredClrEvents,
            ClrEventLevel = AllocationTracing.RequiredClrEventLevel,
            Rundown = true,
        }, _stop.Token));
    }

    public static async Task<Profile> StartAsync(string dir, string name)
    {
        var p = new Profile(dir, name);
        // The session's first events: the trace file exists once it has started.
        string file = Path.Combine(dir, name + ".nettrace");
        for (int i = 0; i < 100 && !(File.Exists(file) && new FileInfo(file).Length > 0) && !p._trace.IsCompleted; i++) await Task.Delay(50);
        return p;
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        TraceResult trace = await _trace;
        using var w = new StreamWriter(Path.Combine(_dir, _name + ".txt"));
        if (!trace.Success)
        {
            await w.WriteLineAsync($"trace failed: {trace.Exception}");
            return;
        }
        await w.WriteLineAsync($"# {_name}: {trace.TraceSizeInBytes >> 20} MiB of trace");
        AllocationReport alloc = trace.TopAllocatedTypes(count: 25, resolveCallStacks: true);
        await w.WriteLineAsync("\n## Allocations");
        AllocationTracing.Write(w, alloc);
        await w.WriteLineAsync();
        AllocationTracing.WriteCallStacks(w, alloc, maxFrames: 14);
        Console.Error.WriteLine($"profile: {Path.Combine(_dir, _name + ".txt")}");
    }
}
