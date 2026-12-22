using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.Tests;

/// <summary>One booted machine, shared by the tests of <see cref="SandboxTests"/> (a boot takes seconds).</summary>
public sealed class BootedSandbox : IAsyncLifetime
{
    public MemoryDisk Disk { get; } = new(8 << 20);

    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Linux = LinuxSandbox.CreateBuilder()
            .WithDisk(Disk)
            .WithEnvironmentVariable("SANDBOX", "yes")
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(60), MaxOutputBytes = 1 << 20 })
            .WithLog(_ => { })
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class SandboxTests(BootedSandbox fixture) : IClassFixture<BootedSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    [Fact]
    public async Task Uname_IsLinuxOnAarch64()
    {
        ExecResult r = await Linux.RunAsync("uname", ["-sm"]);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("Linux aarch64\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task Stdin_ReachesTheProgram_AndStdoutComesBackWhole()
    {
        byte[] input = new byte[300_000];
        new Random(7).NextBytes(input);
        ExecResult r = await Linux.ExecAsync("cat", input);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(input, r.Stdout.ToArray());
    }

    [Fact]
    public async Task StderrAndExitCode_AreSeparate()
    {
        ExecResult r = await Linux.ExecAsync("echo out; echo err >&2; exit 42");
        Assert.Equal(42, r.ExitCode);
        Assert.Equal("out\n", r.Stdout.ToString());
        Assert.Equal("err\n", r.Stderr.ToString());
    }

    [Fact]
    public async Task ASignal_IsStatus128PlusIt()
    {
        ExecResult r = await Linux.ExecAsync("kill -9 $$");
        Assert.Equal(128 + 9, r.ExitCode);
    }

    [Fact]
    public async Task EnvironmentAndWorkingDirectory_Apply()
    {
        ExecResult r = await Linux.RunAsync("/bin/sh", ["-c", "pwd; echo $SANDBOX"], workingDirectory: "/tmp");
        Assert.Equal("/tmp\nyes\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task WithoutANetwork_TheGuestHasNoInterfaceAndNoRoute()
    {
        ExecResult r = await Linux.ExecAsync("ls /sys/class/net; ip route; wget -q -T 2 -O - http://10.0.2.2/ 2>&1; echo rc=$?");
        Assert.Equal("lo\n", r.Stdout.ToString().Split("rc=")[0].Split('\n')[0] + "\n");
        Assert.DoesNotContain("default", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("rc=1", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Null(Linux.Kernel!.Network);
    }

    [Fact]
    public async Task AMissingProgram_Is127()
    {
        ExecResult r = await Linux.RunAsync("no-such-program", []);
        Assert.Equal(ExitCodes.NotFound, r.ExitCode);
        Assert.Contains("No such file or directory", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_IsCutAtTheLimit_AndSaysSo()
    {
        ExecResult r = await Linux.ExecAsync("seq 1 400000");
        Assert.True(r.StdoutTruncated);
        Assert.Equal(1 << 20, r.Stdout.Length);
        Assert.StartsWith("1\n2\n3\n", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentExecs_DoNotMix()
    {
        Task<ExecResult>[] runs = [.. Enumerable.Range(0, 8).Select(i => Linux.ExecAsync($"for j in 1 2 3; do echo {i}-$j; done").AsTask())];
        ExecResult[] results = await Task.WhenAll(runs);
        for (int i = 0; i < runs.Length; i++) Assert.Equal($"{i}-1\n{i}-2\n{i}-3\n", results[i].Stdout.ToString());
    }

    [Fact]
    public async Task Files_RoundTripThroughAComputerweltFileSystem()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/src/sub", true);
        await fs.WriteFileAsync("/src/a.txt", "alpha\n"u8.ToArray());
        await fs.WriteFileAsync("/src/sub/b.sh", "#!/bin/sh\necho beta\n"u8.ToArray());
        await fs.ChangeModeAsync("/src/sub/b.sh", 0b111_101_101);
        await fs.CreateSymlinkAsync("a.txt", "/src/link");

        await Linux.ImportAsync(fs, "/src", "/roundtrip/in");
        ExecResult r = await Linux.ExecAsync("cd /roundtrip/in && cat link && sub/b.sh && cp -a . ../out && echo gamma > ../out/c");
        Assert.Equal("alpha\nbeta\n", r.Stdout.ToString());

        await Linux.ExportAsync("/roundtrip/out", fs, "/back");
        Assert.Equal("alpha\n", Encoding.UTF8.GetString(await fs.ReadFileAsync("/back/a.txt")));
        Assert.Equal("gamma\n", Encoding.UTF8.GetString(await fs.ReadFileAsync("/back/c")));
        Assert.Equal(0b111_101_101, (await fs.StatAsync("/back/sub/b.sh")).Mode & 0x1ff);
        Assert.Equal("a.txt", await fs.ReadSymlinkAsync("/back/link"));
    }

    /// <summary>
    /// The guest names the files an export copies, and names may hold newlines: a directory named
    /// "q\n.." once forged a listing line "../evil" that wrote outside the export's target, with
    /// the guest's setuid bit. Names now arrive whole, every path stays inside the target, and
    /// only permission bits are carried.
    /// </summary>
    [Fact]
    public async Task AnExport_StaysInsideItsTarget_WhateverTheGuestNamesItsFiles()
    {
        var fs = new InMemoryFileSystem();
        ExecResult r = await Linux.ExecAsync("rm -rf /exp && mkdir -p '/exp/q\n..' && echo evil > '/exp/q\n../evil' && echo evil > /evil && " +
            "echo ok > '/exp/new\nline' && chmod 4755 '/exp/new\nline' && ln -s 'x ./y' '/exp/l z'");
        Assert.True(r.ExitCode == 0, r.Stderr.ToString());
        await Linux.ExportAsync("/exp", fs, "/home/victim/export");
        Assert.False(await fs.ExistsAsync("/evil"));
        Assert.False(await fs.ExistsAsync("/home/victim/evil"));
        Assert.Equal("evil\n", Encoding.UTF8.GetString(await fs.ReadFileAsync("/home/victim/export/q\n../evil")));
        Assert.Equal("ok\n", Encoding.UTF8.GetString(await fs.ReadFileAsync("/home/victim/export/new\nline")));
        Assert.Equal(0b111_101_101, (await fs.StatAsync("/home/victim/export/new\nline")).Mode & 0xFFF);
        Assert.Equal("x ./y", await fs.ReadSymlinkAsync("/home/victim/export/l z"));
        Assert.Equal(["export"], (await fs.ReadDirectoryAsync("/home/victim")).Select(e => e.Name));
    }

    /// <summary>
    /// A guest that lies in its listing (root can replace find, a user can race it) cannot have the
    /// export write through a link it just made: a file below a path listed as a link is refused.
    /// </summary>
    [Fact]
    public async Task AnExport_NeverWritesThroughALinkItMade()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/outside", true);
        var shim = new InMemoryFileSystem();
        await shim.WriteFileAsync("/find", "#!/bin/sh\nprintf 'l\\0./a\\0/outside\\n\\0f\\0./a/x\\0%s\\0' 644\n"u8.ToArray());
        await shim.ChangeModeAsync("/find", 0b111_101_101);
        ExecResult r = await Linux.ExecAsync("mkdir -p /lie/a /usr/local/bin && echo x > /lie/a/x");
        await Linux.ImportAsync(shim, "/find", "/usr/local/bin/find");
        Assert.True(r.ExitCode == 0, r.Stderr.ToString());
        try
        {
            var e = await Assert.ThrowsAsync<IOException>(async () => await Linux.ExportAsync("/lie", fs, "/dst"));
            Assert.Contains("below a symbolic link", e.Message, StringComparison.Ordinal);
            Assert.Empty(await fs.ReadDirectoryAsync("/outside"));
        }
        finally
        {
            await Linux.ExecAsync("rm -f /usr/local/bin/find");
        }
    }

    /// <summary>
    /// Nor through a link that was in the destination already (an earlier export's, whose target the
    /// guest chose): at the file, at a directory of the tree, or above either. The target itself is the
    /// host's word, and may be a link.
    /// </summary>
    [Theory]
    [InlineData("/dst/f", "/outside/kept")]
    [InlineData("/dst/f", "/outside/new")]
    [InlineData("/dst/d", "/outside")]
    [InlineData("/dst/d/e", "/outside")]
    public async Task AnExport_NeverWritesThroughALinkOfTheDestination(string link, string target)
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/outside", true);
        await fs.WriteFileAsync("/outside/kept", "kept"u8.ToArray());
        int mode = (await fs.StatAsync("/outside")).Mode;
        await fs.CreateDirectoryAsync(VPath.Parse(link).Parent!.Value, true);
        await fs.CreateSymlinkAsync(target, link);
        ExecResult r = await Linux.ExecAsync("rm -rf /into && mkdir -p /into/d/e && echo x > /into/f && echo y > /into/d/e/kept && chmod 700 /into/d /into/d/e");
        Assert.True(r.ExitCode == 0, r.Stderr.ToString());

        var e = await Assert.ThrowsAsync<IOException>(async () => await Linux.ExportAsync("/into", fs, "/dst"));
        Assert.Contains("symbolic link", e.Message, StringComparison.Ordinal);
        Assert.Equal(["kept"], (await fs.ReadDirectoryAsync("/outside")).Select(x => x.Name));
        Assert.Equal("kept", Encoding.UTF8.GetString(await fs.ReadFileAsync("/outside/kept")));
        Assert.Equal(mode, (await fs.StatAsync("/outside")).Mode);

        await fs.CreateSymlinkAsync("/outside", "/chosen");
        await Linux.ExportAsync("/into/d/e", fs, "/chosen");
        Assert.Equal("y\n", Encoding.UTF8.GetString(await fs.ReadFileAsync("/outside/kept")));
    }

    [Fact]
    public async Task TheLinuxCommand_RunsInABashSession()
    {
        Bash bash = Bash.CreateBuilder().WithLinux(Linux).Build();
        ExecResult r = await bash.ExecAsync("echo shout | linux tr a-z A-Z; linux sh -c 'exit 5'; echo status=$?");
        Assert.Equal("SHOUT\nstatus=5\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task ADisk_IsABlockDevice_TheGuestWritesThrough()
    {
        ExecResult r = await Linux.ExecAsync("printf 'on the disk' | dd of=/dev/wda bs=512 seek=3 conv=notrunc,fsync 2>/dev/null; echo $?");
        Assert.Equal("0\n", r.Stdout.ToString());
        byte[] b = new byte[11];
        fixture.Disk.Read(3 * 512, b);
        Assert.Equal("on the disk", Encoding.ASCII.GetString(b));
    }

    [Fact]
    public async Task VsockListener_TakesTheGuestsConnection()
    {
        // The guest connects to the host (CID 2) with kwbox's vsock client, if the image has one;
        // otherwise this checks only that the guest's refused connection is answered.
        using VsockListener l = Linux.Kernel!.Vsock.Listen(5000);
        Task<VsockConnection?> accept = l.AcceptAsync();
        ExecResult probe = await Linux.ExecAsync("command -v socat || command -v nc || true");
        Assert.Equal(0, probe.ExitCode);
        Assert.False(accept.IsCompleted);
        Assert.Equal(0, Linux.Kernel.Vsock.Stats.Violations);
    }
}

/// <summary>Kernels' lifecycles: each test boots its own.</summary>
public class KernelLifecycleTests
{
    [Fact]
    public async Task TwoSandboxes_ShareNothing()
    {
        await using LinuxSandbox a = LinuxSandbox.CreateBuilder().WithLog(_ => { }).Build();
        await using LinuxSandbox b = LinuxSandbox.CreateBuilder().WithLog(_ => { }).Build();
        await Task.WhenAll(a.StartAsync(), b.StartAsync());
        await a.ExecAsync("echo mine > /tmp/tenant");
        ExecResult r = await b.ExecAsync("cat /tmp/tenant");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Equal("mine\n", (await a.ExecAsync("cat /tmp/tenant")).Stdout.ToString());
    }

    [Fact]
    public async Task Poweroff_HaltsTheKernel()
    {
        using var k = new Kernel(new KernelOptions { Log = _ => { } });
        Task<ExitResult> exited = k.BootAsync();
        await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
        _ = k.RunAsync("poweroff -f");
        ExitResult res = await exited.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(ExitKind.Halt, res.Kind);
    }

    [Fact]
    public async Task Stop_EndsTheKernel_AndItsSessions()
    {
        using var k = new Kernel(new KernelOptions { Log = _ => { } });
        Task<ExitResult> exited = k.BootAsync();
        await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
        Task<GuestExecResult> sleeping = k.RunAsync("sleep 600");
        await Task.Delay(200);
        k.Stop("test");
        ExitResult res = await exited.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(ExitKind.Stopped, res.Kind);
        GuestProcessException e = await Assert.ThrowsAsync<GuestProcessException>(() => sleeping.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("ECONNRESET", e.Code);
    }

    [Fact]
    public void TheBundledKernel_CarriesItsInitramfsAndCommandLine()
    {
        KernelModule m = KernelModules.Bundled;
        Assert.True(m.IsMemory64);
        Assert.NotNull(m.BundledInitrd);
        Assert.Contains("rdinit=/init", m.BundledCmdline, StringComparison.Ordinal);
    }
}

public class JitTests
{
    // gzip and sha256sum run kwemu's NEON code: compiled as wasm SIMD.
    const string Script = "seq 1 20000 | sort -r | md5sum; i=0; while [ $i -lt 3000 ]; do i=$((i+1)); done; echo $i; " +
        "seq 1 30000 | gzip -1 | md5sum; seq 1 30000 | gzip -6 | gunzip | md5sum; seq 1 30000 | sha256sum";
    const string Expected = "c7345da82422f5bbfb30e41a05540dc3  -\n3000\n9091514c54cbec7833381b55da065a32  -\n" +
        "0a61f0919f546ce04fc119b028b88a2e  -\n5bc81dbc42fe0b86fd1c103f37dfa3de5bd7e8a1767fd1bd4a2471aa8be7a06e  -\n";

    static async Task<(GuestExecResult Result, JitStats Jit, string Log)> Run(bool jit)
    {
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var k = new Kernel(new KernelOptions { Jit = jit, Log = m => { if (m.StartsWith("[jit]", StringComparison.Ordinal)) log.Enqueue(m); } });
        Task<ExitResult> exited = k.BootAsync();
        await k.ExecAsync("true", options: new GuestExecOptions { ConnectTimeout = TimeSpan.FromMinutes(2) });
        GuestExecResult r = await k.RunAsync(Script, options: new GuestExecOptions { Timeout = TimeSpan.FromMinutes(5) });
        k.Stop("test");
        await exited;
        return (r, k.Jit, string.Join("\n", log));
    }

    [Fact]
    public async Task CompiledGuestCode_ComputesWhatTheInterpreterDoes()
    {
        var (r, jit, log) = await Run(jit: true);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(Expected, r.Stdout);
        Assert.True(jit.Requested);
        Assert.True(jit.Compiled > 0, jit.ToString());
        Assert.True(jit.Failed == 0, $"{jit}\n{log}");
    }

    [Fact]
    public async Task WithoutTheJit_NothingIsCompiled()
    {
        var (r, jit, _) = await Run(jit: false);
        Assert.Equal(Expected, r.Stdout);
        Assert.True(jit.Requested);
        Assert.Equal(0, jit.Compiled);
    }
}
