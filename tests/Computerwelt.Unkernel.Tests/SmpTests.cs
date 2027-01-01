using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

public class SmpModuleTests
{
    [Fact]
    public void BundledKernel_CarriesTheSmpKernel_AsUpstreamDerivesIt()
    {
        KernelModule up = KernelModules.Bundled;
        Assert.True(up.HasSmpPatch);
        Assert.False(up.IsSmp);
        KernelModule smp = up.Smp!;
        Assert.True(smp.IsSmp);
        Assert.True(smp.IsSharedMemory);
        Assert.True(smp.IsMemory64);
        Assert.Same(smp, up.Smp);
        Assert.Same(smp, smp.Smp);
        // What js/core/kpatch.ts smpKernelFromBundle makes of the committed bundle (kernel/unkernel.wasm).
        // A checkout that embeds a fresh local build (artifacts/kernel/unkernel.wasm) has another
        // bundle, so the pin applies only to the committed one.
        const string PinnedBundle = "7e20e42c683ac8833aa6e704ac9fcc181ecb2683d9550f86b64e8aac3bd40759";
        if (Convert.ToHexStringLower(SHA256.HashData(up.WireBytes)) == PinnedBundle)
            Assert.Equal("d02b593aa04e919df132478ee9d31a345baf29036352fe816a68796610dc8edc",
                Convert.ToHexStringLower(SHA256.HashData(smp.WireBytes)));
        Assert.Equal(up.BundledCmdline, smp.BundledCmdline);
    }

    /// <summary>The bundled kernel without its SMP patch: a UP kernel and nothing more.</summary>
    internal static KernelModule WithoutSmpPatch()
    {
        byte[] w = KernelModules.Bundled.WireBytes;
        using var ms = new MemoryStream();
        ms.Write(w, 0, 8);
        foreach (var (id, start, payload, end) in KernelPatch.Sections(w))
        {
            if (id == 0 && KernelPatch.CustomName(w, payload, end).Name == KernelModule.SmpPatchSection) continue;
            ms.Write(w, start, end - start);
        }
        return KernelModule.FromBytes(ms.ToArray());
    }

    static (int Cpus, CpuLimit? Limit, string Log) Offered(KernelOptions options)
    {
        var log = new StringBuilder();
        using var k = new Kernel(options with { Log = m => log.AppendLine(m) });
        k.Instantiate(Stopwatch.StartNew());
        return (k.Stats.Cpus, k.Stats.CpuLimit, log.ToString());
    }

    [Fact]
    public void CpuLimit_SaysWhyTheKernelGotFewerCpus()
    {
        (int cpus, CpuLimit? limit, string log) = Offered(new KernelOptions { Cpus = 20, MemoryMiB = 1024 }); // memory for 16 (CpuLimit_CapsCpusByMemory)
        Assert.Equal(16, cpus);
        Assert.Equal(new CpuLimit(20, CpuLimitReason.Max), limit);
        Assert.Equal("max", limit!.ReasonName);
        Assert.Contains("[host] 20 CPUs asked: the SMP kernel runs on at most 16", log, StringComparison.Ordinal);

        (cpus, limit, log) = Offered(new KernelOptions { Cpus = 2, Module = WithoutSmpPatch() });
        Assert.Equal(1, cpus);
        Assert.Equal("kernel-not-smp", limit!.ReasonName);
        Assert.Contains("[host] this kernel is not SMP: 2 CPUs asked, it runs on one", log, StringComparison.Ordinal);

        (cpus, limit, _) = Offered(new KernelOptions { Cpus = 2, Compile = false });
        Assert.Equal(1, cpus);
        Assert.Equal(CpuLimitReason.Unsupported, limit!.Reason);

        (cpus, limit, _) = Offered(new KernelOptions { Cpus = 1 });
        Assert.Equal(1, cpus);
        Assert.Null(limit);
    }

    /// <summary>
    /// Each CPU past the first takes 12 MiB of guest memory for kwemu's state (more with larger code caches): more CPUs than the
    /// memory holds left the guest kernel out of memory at boot, so they are capped, and said so.
    /// </summary>
    [Fact]
    public void CpuLimit_CapsCpusByMemory()
    {
        (int cpus, CpuLimit? limit, string log) = Offered(new KernelOptions { Cpus = 4, MemoryMiB = 72 });
        Assert.Equal(3, cpus);
        Assert.Equal(new CpuLimit(4, CpuLimitReason.Memory), limit);
        Assert.Equal("memory", limit!.ReasonName);
        Assert.Contains("[host] 4 CPUs asked: 72 MiB of memory holds kwemu's state for 3", log, StringComparison.Ordinal);
        Assert.Equal(1, Kernel.CpusThatFit(48));
        Assert.Equal(2, Kernel.CpusThatFit(64));
        Assert.Equal(4, Kernel.CpusThatFit(84));
        Assert.Equal(16, Kernel.CpusThatFit(228));
        (cpus, limit, log) = Offered(new KernelOptions { Cpus = 4, MemoryMiB = 117, CodeCacheMiB = 24 });
        Assert.Equal(3, cpus);
        Assert.Contains("each CPU past the first takes 27 MiB", log, StringComparison.Ordinal);
    }

    /// <summary>
    /// What may never happen is a file the guest made reaching the host. The host's own backing files are the exception
    /// this pins: on Linux a guest's memory is a file the kernel can page out to, created by this process in
    /// <see cref="Wacs.Core.Runtime.Types.MappedMemory.BackingDirectory"/>, unlinked the moment it is open (nothing in the
    /// folder names it, so nothing can open it), and gone, mapping and handle, once the machine is.
    /// </summary>
    [Fact]
    public void GuestMemory_IsAnEphemeralFileWithNoName_GoneWithTheMachine()
    {
        if (!OperatingSystem.IsLinux() || Wacs.Core.Runtime.Types.MappedMemory.BackingDirectory is not { } dir) return;
        string file = MapAndRelease(dir);
        Assert.Empty(Directory.GetFiles(dir, "*.mem"));
        AssertReleased(file);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string MapAndRelease(string dir)
    {
        string file;
        using (var k = new Kernel(new KernelOptions { MemoryMiB = 64, Log = _ => { } }))
        {
            k.Instantiate(Stopwatch.StartNew());
            Assert.NotNull(k.Mapping);
            string hex = k.Mapping!.Address.ToString("x");
            string line = File.ReadLines("/proc/self/maps").First(l => l.StartsWith(hex + "-", StringComparison.Ordinal));
            Assert.Contains(Path.GetFullPath(dir), line);
            Assert.EndsWith(".mem (deleted)", line);
            file = line[line.IndexOf('/')..^" (deleted)".Length];
            Assert.False(File.Exists(file));
            Assert.Empty(Directory.GetFiles(dir, "*.mem"));
        }
        return file;
    }

    /// <summary>No mapping and no open handle of this process refers to <paramref name="file"/> any more: its blocks are free.</summary>
    internal static void AssertReleased(string file)
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(file, File.ReadAllText("/proc/self/maps"));
        foreach (string fd in Directory.GetFiles("/proc/self/fd"))
        {
            string? target = null;
            try { target = new FileInfo(fd).LinkTarget; } catch (IOException) { }
            Assert.False(target is not null && target.StartsWith(file, StringComparison.Ordinal), $"{fd} still holds {file}");
        }
    }
}

/// <summary>A machine on four CPUs, with a mount, a network route and a host command, shared by <see cref="SmpTests"/>.</summary>
public sealed class SmpMachine : IAsyncLifetime
{
    public InMemoryFileSystem Work { get; } = new();

    public LinuxSandbox Linux { get; private set; } = null!;

    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Log = new();

    sealed class Hello : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("hello " + request.RequestUri!.AbsolutePath) });
    }

    public static LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 22 });

    public async Task InitializeAsync()
    {
        Linux = Builder()
            .WithCpus(4)
            .WithLog(Log.Enqueue)
            .WithMount("/mnt/work", Work)
            .WithNetwork(new Network.NetworkOptions
            {
                AllowedHosts = [],
                HttpRoutes = new Dictionary<string, HttpMessageHandler> { ["api.test"] = new Hello() },
                Policy = i => ValueTask.FromResult<Network.NetPolicyVerdict>(i.Name == "api.test"),
            })
            .WithCommand("hello", async c =>
            {
                await c.Stdout.WriteAsync(Encoding.UTF8.GetBytes($"hello {string.Join(' ', c.Arguments)} from the host\n"));
                return 0;
            })
            .WithBuiltin(CommandSandbox.Greet)
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class SmpTests(SmpMachine machine, ITestOutputHelper output) : IClassFixture<SmpMachine>
{
    LinuxSandbox Linux => machine.Linux;

    async Task<string> Sh(string script, LinuxSandbox? linux = null)
    {
        ExecResult r = await (linux ?? Linux).ExecAsync(script);
        Assert.True(r.ExitCode == 0, $"`{script}` exited {r.ExitCode}: {r.Stderr}\n{string.Join("\n", machine.Log)}");
        return r.Stdout.ToString();
    }

    static long[] UserTimes(string stat) =>
        [.. stat.Split('\n').Where(l => l.StartsWith("cpu", StringComparison.Ordinal) && l.Length > 3 && char.IsDigit(l[3]))
            .Select(l => long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture))];

    [Fact]
    public async Task FourCpus_TheGuestSeesThem()
    {
        Assert.Equal("4\n4\n", await Sh("nproc; grep -c ^processor /proc/cpuinfo"));
        Assert.Equal(4, Linux.Kernel!.Stats.Cpus);
        Assert.Null(Linux.Kernel.Stats.CpuLimit);
        Assert.Equal("0-3\n", await Sh("cat /sys/devices/system/cpu/online"));
    }

    [Fact]
    public async Task ParallelWork_RunsOnSeveralCpus_WithTheJitOnEach()
    {
        const string job = "head -c 20000000 /dev/zero | sha256sum";
        long[] before = UserTimes(await Sh("cat /proc/stat"));
        var sw = Stopwatch.StartNew();
        string sums = await Sh($"for i in 1 2 3 4; do ({job}) & done; wait");
        output.WriteLine($"four jobs: {sw.ElapsedMilliseconds} ms");
        long[] after = UserTimes(await Sh("cat /proc/stat"));
        string[] lines = sums.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Single(lines.Distinct());
        int busy = 0;
        for (int c = 0; c < 4; c++)
        {
            output.WriteLine($"cpu{c}: {after[c] - before[c]} ticks of user time");
            if (after[c] - before[c] >= 10) busy++;
        }
        Assert.True(busy >= 2, "the jobs ran on fewer than two CPUs");
        IReadOnlyList<JitStats> jit = Linux.Kernel!.JitPerCpu;
        Assert.Equal(4, jit.Count);
        Assert.True(jit.Count(j => j.Compiled > 0) >= 2, string.Join("\n", jit));
        Assert.Equal(jit.Sum(j => j.Compiled), Linux.Kernel.Jit.Compiled);
        Assert.Equal(0, Linux.Kernel.Jit.Failed);
    }

    [Fact]
    public async Task Exec_Terminal_Mount_Network_AndCommands_Work()
    {
        ExecResult r = await Linux.ExecAsync("wc -c", Encoding.ASCII.GetBytes(new string('x', 300_000)));
        Assert.Equal("300000\n", r.Stdout.ToString());

        await using (GuestPty pty = await Linux.OpenTerminalAsync())
        {
            await pty.WriteAsync("echo $((6 * 7))\nexit 3\n");
            Assert.Equal(3, (await pty.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60))).ExitCode);
        }

        await Sh("echo from-guest > /mnt/work/g.txt");
        Assert.Equal("from-guest\n", Encoding.UTF8.GetString(await machine.Work.ReadFileAsync("/g.txt")));

        Assert.Equal("hello /x", await Sh("wget -qO- http://api.test/x"));
        Assert.Equal("hello a b from the host\n", await Sh("hello a b"));
        Assert.StartsWith("greet [1]", await Sh("greet 1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASnapshot_RecordsTheCpus_AndForksRunOnAsMany()
    {
        await Sh("echo before > /tmp/s");
        KernelSnapshot snap = await Linux.SnapshotAsync();
        Assert.Equal(4, snap.Cpus);
        Assert.Equal(4, KernelSnapshot.Decode(snap.Encode()).Cpus);
        LinuxSandbox[] forks = await Linux.ForkAsync(2);
        try
        {
            await Sh("echo one > /tmp/s", forks[0]);
            Assert.Equal("4\nbefore\n", await Sh("nproc; cat /tmp/s", forks[1]));
            Assert.Equal("one\n", await Sh("cat /tmp/s", forks[0]));
            Assert.True(forks[0].Kernel!.Restored);
            Assert.Equal(4, forks[0].Kernel!.Stats.Cpus);
        }
        finally
        {
            foreach (LinuxSandbox f in forks) await f.DisposeAsync();
        }
        Assert.Equal("before\n", await Sh("cat /tmp/s"));

        // A restore needs every CPU the snapshot had, and no more.
        await using LinuxSandbox two = SmpMachine.Builder().FromSnapshot(snap).WithCpus(2).WithLog(_ => { }).Build();
        var e = await Assert.ThrowsAnyAsync<Exception>(() => two.StartAsync());
        Assert.Contains("the snapshot has 4 CPUs, this machine has 2", e.ToString(), StringComparison.Ordinal);
    }
}

public class SmpBootTests
{
    [Fact]
    public async Task TwoCpus_Boot_RunAndStop()
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var k = new Kernel(new KernelOptions { Cpus = 2, Log = log.Enqueue });
        Task<ExitResult> exited = k.BootAsync();
        GuestExecResult r = await k.RunAsync("nproc", new GuestExecOptions { Timeout = TimeSpan.FromSeconds(60), ConnectTimeout = TimeSpan.FromSeconds(180) });
        Assert.True(r.ExitCode == 0, r.Stderr + string.Join("\n", log));
        Assert.Equal("2\n", r.Stdout);
        Assert.Equal(2, k.Stats.Cpus);
        // poweroff from the guest ends every CPU's thread.
        _ = k.RunAsync("poweroff -f");
        ExitResult end = await exited.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(ExitKind.Halt, end.Kind);
    }
}
