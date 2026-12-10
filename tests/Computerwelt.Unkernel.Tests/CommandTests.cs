using System.Diagnostics;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Emulation.Bash.Builtins;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>One booted machine with host commands registered at boot, shared by <see cref="CommandTests"/>.</summary>
public sealed class CommandSandbox : IAsyncLifetime
{
    public const long MaxOutput = 1 << 20;

    /// <summary>Mounted read-write at /mnt/work.</summary>
    public InMemoryFileSystem Work { get; } = new();

    /// <summary>Mounted read-only at /mnt/ro.</summary>
    public InMemoryFileSystem ReadOnly { get; } = new();

    public LinuxSandbox Linux { get; private set; } = null!;

    /// <summary>Completed when the guest process running <c>block</c> was gone.</summary>
    public TaskCompletionSource<bool> BlockCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource BlockStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static readonly ExecutionLimits Limits = new() { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = MaxOutput };

    /// <summary>One <see cref="DelegateBuiltin"/> instance, registered with Bash and with the guest alike.</summary>
    public static readonly DelegateBuiltin Greet = new("greet", (ctx, _) => ValueTask.FromResult(ExecResult.Ok(
        $"greet [{string.Join(',', ctx.Arguments)}] name={ctx.Environment.GetValueOrDefault("NAME", "?")} stdin={ctx.StdinText.Length}\n")));

    public static LinuxSandboxBuilder WithCommands(LinuxSandboxBuilder b, CommandSandbox? s = null) => b
        .WithCommand("hello", async c =>
        {
            await c.Stdout.WriteAsync(Encoding.UTF8.GetBytes($"hello {string.Join(' ', c.Arguments)} from the host\n"));
            return 0;
        })
        .WithCommand("upper", async c =>
        {
            var buf = new byte[4096];
            int n;
            while ((n = await c.Stdin.ReadAsync(buf, c.CancellationToken)) > 0)
            {
                for (int i = 0; i < n; i++) buf[i] = (byte)char.ToUpperInvariant((char)buf[i]);
                await c.Stdout.WriteAsync(buf.AsMemory(0, n), c.CancellationToken);
            }
            return 0;
        })
        .WithCommand("fail", c => ValueTask.FromResult<HostCommandResult>(int.Parse(c.Arguments.Count > 0 ? c.Arguments[0] : "3", System.Globalization.CultureInfo.InvariantCulture)))
        .WithCommand("warn", async c =>
        {
            await c.Stderr.WriteAsync("careful\n"u8.ToArray());
            await c.Stdout.WriteAsync("done\n"u8.ToArray());
            return 0;
        })
        .WithCommand("boom", _ => throw new InvalidOperationException("it went wrong"))
        .WithCommand("term", _ => ValueTask.FromResult(HostCommandResult.Killed("SIGTERM")))
        .WithCommand("whoami-host", async c =>
        {
            string text = $"cwd={c.WorkingDirectory} uid={c.Uid} pid>0={c.Pid > 0} tty={c.StdinIsTerminal}{c.StdoutIsTerminal} X={(c.Environment.TryGetValue("X", out string? x) ? x : "-")}\n";
            await c.Stdout.WriteAsync(Encoding.UTF8.GetBytes(text));
            return 0;
        })
        .WithCommand("block", async c =>
        {
            s?.BlockStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, c.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                s?.BlockCancelled.TrySetResult(true);
                throw;
            }
            return 0;
        })
        .WithBuiltin(new JqBuiltin())
        .WithBuiltin(Greet)
        .WithBuiltin("hostcat", async (ctx, ct) =>
        {
            var sb = new StringBuilder();
            foreach (string a in ctx.Arguments) sb.Append(await ctx.ReadTextAsync(a, ct));
            return ExecResult.Ok(sb.ToString());
        })
        .WithBuiltin("hostwrite", async (ctx, ct) =>
        {
            await ctx.WriteTextAsync(ctx.Arguments[0], ctx.StdinText, ct);
            return ExecResult.Success;
        })
        .WithBuiltin("hostls", async (ctx, ct) =>
        {
            var names = new List<string>();
            foreach (DirectoryEntry e in await ctx.FileSystem.ReadDirectoryAsync(ctx.ResolvePath(ctx.Arguments.Count > 0 ? ctx.Arguments[0] : "."), ct)) names.Add(e.Name);
            names.Sort(StringComparer.Ordinal);
            return ExecResult.Ok(string.Join(' ', names) + "\n");
        })
        .WithBuiltin("flood", ctx => ExecResult.Ok(StreamData.FromBytes(new byte[2 * MaxOutput])))
        .WithBuiltin("hooked", ctx =>
        {
            _ = ctx.Hooks;
            return ExecResult.Success;
        })
        .WithCommand("slow", HostCommands.FromBuiltin(new DelegateBuiltin("slow", async (ctx, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return ExecResult.Success;
        }), new ExecutionLimits { Timeout = TimeSpan.FromSeconds(1) }))
        .WithBuiltin("withheld", ctx => ExecResult.Success)
        .WithoutBuiltin("withheld");

    public async Task InitializeAsync()
    {
        await Work.CreateDirectoryAsync("/dir", true);
        await Work.WriteFileAsync("/dir/data.json", """{"a":{"b":[1,2,3]},"name":"work"}"""u8.ToArray());
        await ReadOnly.WriteFileAsync("/r.txt", "read only\n"u8.ToArray());
        Linux = WithCommands(LinuxSandbox.CreateBuilder(), this)
            .WithMount("/mnt/work", Work)
            .WithMount("/mnt/ro", ReadOnly, readOnly: true)
            .WithLimits(Limits)
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class CommandTests(CommandSandbox fixture, ITestOutputHelper output) : IClassFixture<CommandSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    async Task<ExecResult> Run(string script, string stdin = "")
    {
        ExecResult r = await Linux.ExecAsync(script, Encoding.UTF8.GetBytes(stdin));
        output.WriteLine($"$ {script}\n[{r.ExitCode}] {r.Stdout}{r.Stderr}");
        return r;
    }

    async Task<string> Sh(string script, int exit = 0, string stdin = "")
    {
        ExecResult r = await Run(script, stdin);
        Assert.True(r.ExitCode == exit, $"exit {r.ExitCode} (wanted {exit}) for: {script}\nstdout: {r.Stdout}\nstderr: {r.Stderr}");
        return r.Stdout.ToString();
    }

    [Fact]
    public async Task ADelegateCommand_GetsItsArguments_AndWritesStdout()
    {
        Assert.Equal("hello big world from the host\n", await Sh("hello big world"));
        Assert.Equal("/run/kw/bin/hello\n", await Sh("command -v hello"));
        Assert.Equal("cwd=/tmp uid=0 pid>0=True tty=FalseFalse X=42\n", await Sh("cd /tmp && X=42 whoami-host"));
    }

    [Fact]
    public async Task Stdin_IsPipedThroughAHostCommand()
    {
        Assert.Equal("HI\n", await Sh("echo hi | upper"));
        Assert.Equal("FROM THE EXEC\n", await Sh("upper", stdin: "from the exec\n"));
        // More than one frame of stdin, read as it goes.
        Assert.Equal("200000 0\n", await Sh("a=$(head -c 200000 /dev/zero | tr '\\0' a | upper | wc -c); b=$(head -c 200000 /dev/zero | tr '\\0' a | upper | tr -d A | wc -c); echo $a $b"));
    }

    [Fact]
    public async Task ExitStatus_Stderr_Exceptions_AndSignals_ReachTheGuestProcess()
    {
        Assert.Equal("3 7\n", await Sh("fail; a=$?; fail 7; echo $a $?"));
        ExecResult r = await Run("warn");
        Assert.Equal(("done\n", "careful\n", 0), (r.Stdout.ToString(), r.Stderr.ToString(), r.ExitCode));
        r = await Run("boom");
        Assert.Equal((1, "boom: it went wrong\n"), (r.ExitCode, r.Stderr.ToString()));
        Assert.Equal("143\n", await Sh("term; echo $?"));
    }

    [Fact]
    public async Task KillingTheGuestProcess_CancelsTheHandler()
    {
        Task<ExecResult> run = Linux.ExecAsync("block & p=$!; sleep 1; kill $p; wait $p; echo $?").AsTask();
        await fixture.BlockStarted.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(await fixture.BlockCancelled.Task.WaitAsync(TimeSpan.FromSeconds(60)));
        ExecResult r = await run;
        Assert.Equal("143\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task HostCommands_WorkInsideAGuestScriptPipeline()
    {
        await Linux.WriteFileAsync("/tmp/p.sh", Encoding.UTF8.GetBytes("""
            #!/bin/sh
            set -e
            for w in b a c; do hello "$w"; done | upper | sort | grep -c HOST
            printf '{"n":%s}\n' 1 2 3 | jq -c '.n * 10' | jq -s add
            """), 0b111_101_101);
        Assert.Equal("3\n60\n", await Sh("/tmp/p.sh"));
    }

    [Fact]
    public async Task ABashBuiltin_RunsInTheGuest_WithTheSameOutputAsUnderBash()
    {
        Bash bash = Bash.CreateBuilder().WithFileSystem(fixture.Work).WithBuiltin(CommandSandbox.Greet).Build();
        foreach ((string script, string stdin) in new[]
        {
            ("jq -c '.a.b | map(. * 2)'", """{"a":{"b":[1,2,3]}}"""),
            ("jq -r '.[] | \"\\(.k)=\\(.v)\"'", """[{"k":"x","v":1},{"k":"y","v":"two"}]"""),
            ("jq -n '[range(5)] | add'", ""),
            ("jq .missing.thing --bad-flag", ""),
            ("greet one 'two three'", "abc"),
        })
        {
            ExecResult want = await bash.ExecAsync(stdin.Length > 0 ? $"printf '%s' '{stdin}' | {script}" : script);
            ExecResult got = await Run(stdin.Length > 0 ? $"printf '%s' '{stdin}' | {script}" : script + " </dev/null");
            Assert.Equal((want.Stdout.ToString(), want.ExitCode), (got.Stdout.ToString(), got.ExitCode));
            Assert.Equal(want.Stderr.ToString(), got.Stderr.ToString());
        }
        // A file operand, relative to the guest's directory in a mount, through the same IFileSystem.
        ExecResult wantFile = await bash.ExecAsync("cd /dir && jq -r .name data.json");
        Assert.Equal(wantFile.Stdout.ToString(), await Sh("cd /mnt/work/dir && jq -r .name data.json"));
        Assert.Equal("greet [] name=env stdin=0\n", await Sh("NAME=env greet </dev/null"));
    }

    [Fact]
    public async Task TheBuiltinsFileSystem_IsTheGuestsOwn_AtTheGuestsWorkingDirectory()
    {
        // The guest's root is the host's: the base image, as the guest reads it.
        Assert.NotNull(Linux.RootFileSystem);
        string passwd = await Sh("cat /etc/passwd");
        Assert.Equal(passwd, await Sh("hostcat /etc/passwd"));
        Assert.Equal(passwd, await Sh("cd /etc && hostcat passwd"));
        Assert.Equal(passwd, await Sh("cd /mnt/work && hostcat ../../etc/passwd"));
        Assert.Equal((await Sh("ls / | tr '\\n' ' '")).TrimEnd() + "\n", await Sh("hostls /"));
        // What a guest process wrote a moment ago, where it wrote it, relative to its cwd.
        Assert.Equal("from the guest\n", await Sh("cd /root && echo 'from the guest' > g.txt && hostcat g.txt"));
        Assert.Equal("from the guest\n", Encoding.UTF8.GetString(await Linux.RootFileSystem!.ReadFileAsync("/root/g.txt")));
        // Kernel views are not files of the host: empty directories.
        Assert.Equal("\n", await Sh("hostls /proc"));
        // Mounts keep their place, and read-only where they are.
        Assert.Equal("read only\nread only\n", await Sh("cd /mnt/ro && hostcat r.txt /mnt/ro/r.txt"));
        Assert.Equal((await Sh("ls /mnt/work | tr '\\n' ' '")).TrimEnd() + "\n", await Sh("hostls /mnt/work"));
        Assert.Equal("written by the host\n", await Sh("cd /mnt/work/dir && echo 'written by the host' | hostwrite out.txt && cat /mnt/work/dir/out.txt"));
        Assert.Equal("written by the host\n", Encoding.UTF8.GetString(await fixture.Work.ReadFileAsync("/dir/out.txt")));
        ExecResult r = await Run("echo x | hostwrite /mnt/ro/new.txt");
        Assert.Contains("Read-only file system", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.False(await fixture.ReadOnly.ExistsAsync("/new.txt"));
    }

    [Fact]
    public async Task AFileTheCommandWrote_IsWhatTheGuestReadsNext()
    {
        // The guest has the old file's name, size and pages cached; the command rewrites it and
        // exits; the next guest command reads it at once (the caches were dropped before EXIT).
        Assert.Equal("v1\nversion two, longer\n", await Sh("echo v1 > /tmp/c.txt; cat /tmp/c.txt; echo 'version two, longer' | hostwrite /tmp/c.txt; cat /tmp/c.txt"));
        Assert.Equal("new\n", await Sh("ls /tmp/n.txt 2>/dev/null; echo new | hostwrite /tmp/n.txt; cat /tmp/n.txt"));
        Assert.Equal("short\n", await Sh("cd /tmp && cat c.txt >/dev/null; echo short | hostwrite c.txt && cat c.txt"));
        var sw = Stopwatch.StartNew();
        await Sh("for i in $(seq 20); do echo $i | hostwrite /tmp/w.txt; done");
        double write = sw.Elapsed.TotalMilliseconds / 20;
        sw.Restart();
        await Sh("for i in $(seq 20); do hostcat /tmp/w.txt >/dev/null; done");
        double read = sw.Elapsed.TotalMilliseconds / 20;
        output.WriteLine($"a builtin that writes: {write:F1} ms a call (the guest's caches dropped); one that reads: {read:F1} ms");
    }

    [Fact]
    public async Task Limits_AreEnforcedOnTheHostSide_AndSaySo()
    {
        ExecResult r = await Run("flood | wc -c");
        Assert.Equal(CommandSandbox.MaxOutput.ToString(System.Globalization.CultureInfo.InvariantCulture), r.Stdout.ToString().Trim());
        Assert.Contains($"flood: output truncated at {CommandSandbox.MaxOutput} bytes (MaxOutputBytes)", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("1\n", await Sh("flood >/dev/null 2>&1; echo $?"));
        r = await Run("head -c 1100000 /dev/zero | greet");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("greet: standard input is longer than 1048576 bytes (MaxOutputBytes)", r.Stderr.ToString(), StringComparison.Ordinal);
        r = await Run("slow");
        Assert.Equal((124, "slow: timed out after 1s\n"), (r.ExitCode, r.Stderr.ToString()));
        // No shell to call back into.
        r = await Run("hooked");
        Assert.Equal((1, "hooked: shell hooks are not available in this context\n"), (r.ExitCode, r.Stderr.ToString()));
    }

    [Fact]
    public async Task TheGuest_RunsOnlyWhatTheHostRegistered()
    {
        // Withheld, as BashBuilder.WithoutBuiltin.
        Assert.DoesNotContain("withheld", Linux.Commands);
        // A link the guest makes itself, or a name it asks for directly, runs nothing.
        ExecResult r = await Run("kwbox cmd sync hello upper evil && evil");
        Assert.Equal((127, "evil: the host does not provide this command\n"), (r.ExitCode, r.Stderr.ToString()));
        r = await Run("kwbox cmd run nothere x");
        Assert.Equal(127, r.ExitCode);
        Assert.False(Linux.Kernel!.Commands.ContainsKey("evil"));
        // Put the guest's links back as the host has them.
        await Linux.AddCommandAsync("tmp-resync", (_ => ValueTask.FromResult(HostCommandResult.Success)));
        await Linux.RemoveCommandAsync("tmp-resync");
        Assert.NotEqual(0, (await Run("command -v evil")).ExitCode);
    }

    [Fact]
    public async Task Commands_CanBeAddedAndRemovedAtRunTime()
    {
        Assert.Equal(127, (await Run("late")).ExitCode);
        await Linux.AddBuiltinAsync(new DelegateBuiltin("late", ctx => ExecResult.Ok("late and live\n")));
        Assert.Contains("late", Linux.Commands);
        Assert.Equal("late and live\n", await Sh("late"));
        await Linux.RemoveCommandAsync("late");
        Assert.DoesNotContain("late", Linux.Commands);
        Assert.NotEqual(0, (await Run("command -v late")).ExitCode);
        Assert.Equal(127, (await Run("late")).ExitCode);
        await Assert.ThrowsAsync<HostCommandException>(() => Linux.AddCommandAsync("bad name", _ => ValueTask.FromResult(HostCommandResult.Success)));
        Assert.Throws<HostCommandException>(() => LinuxSandbox.CreateBuilder().WithBuiltin("kwbox", ctx => ExecResult.Success));
    }

    [Fact]
    public async Task OnATerminal_TheCommandSeesIt_AndABuiltinDoesNotWaitForStdin()
    {
        await using GuestPty sh = await Linux.OpenTerminalAsync("sh", null, new GuestPtyOptions { Columns = 100, Rows = 30 });
        await sh.WriteAsync("whoami-host; greet t; echo do''ne\n");
        string seen = await ReadUntil(sh, "done");
        Assert.Contains("tty=TrueTrue", seen, StringComparison.Ordinal);
        Assert.Contains("greet [t] name=? stdin=0", seen, StringComparison.Ordinal);
    }

    static async Task<string> ReadUntil(GuestPty pty, string text)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var seen = new StringBuilder();
        var buf = new byte[4096];
        while (!seen.ToString().Contains(text, StringComparison.Ordinal))
        {
            int n = await pty.ReadAsync(buf, cts.Token);
            if (n == 0) throw new EndOfStreamException($"the pty ended before \"{text}\": {seen}");
            seen.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return seen.ToString();
    }

    [Fact]
    public async Task RoundTrip_OfATrivialHostCommand()
    {
        await Sh("hello warm");
        var sw = Stopwatch.StartNew();
        string text = await Sh("for i in $(seq 100); do hello; done | wc -l");
        sw.Stop();
        Assert.Equal("100", text.Trim());
        var sw2 = Stopwatch.StartNew();
        await Sh("for i in $(seq 100); do /bin/true; done");
        sw2.Stop();
        output.WriteLine($"100 host commands: {sw.Elapsed.TotalMilliseconds:F0} ms ({sw.Elapsed.TotalMilliseconds / 100:F2} ms each); 100 /bin/true: {sw2.Elapsed.TotalMilliseconds:F0} ms");
    }
}

/// <summary>Commands are host state: a restore gets them from the builder again.</summary>
public class CommandSnapshotTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ARestoredMachine_RunsTheCommandsItsBuilderRegisters()
    {
        KernelSnapshot snap;
        await using (LinuxSandbox first = LinuxSandbox.CreateBuilder()
            .WithBuiltin("old", ctx => ExecResult.Ok("old\n"))
            .WithBuiltin("same", ctx => ExecResult.Ok("same, first\n"))
            .Build())
        {
            Assert.Equal("old\nsame, first\n", (await first.ExecAsync("old; same; echo kept > /root/k.txt")).Stdout.ToString());
            snap = await first.SnapshotAsync();
            // A fork carries this sandbox's commands as they are now.
            await first.AddBuiltinAsync(new DelegateBuiltin("added", ctx => ExecResult.Ok("added\n")));
            LinuxSandbox[] forks = first.Fork(snap, 1);
            await using LinuxSandbox fork = forks[0];
            Assert.Equal("added\nold\nkept\n", (await fork.ExecAsync("added; old; cat /root/k.txt; echo fork > /root/k.txt")).Stdout.ToString());
            Assert.True(snap.HasRootFileSystem);
            Assert.NotSame(first.RootFileSystem, fork.RootFileSystem);
            Assert.Equal("kept\n", (await first.ExecAsync("cat /root/k.txt")).Stdout.ToString());
        }

        await using LinuxSandbox restored = LinuxSandbox.CreateBuilder()
            .FromSnapshot(snap)
            .WithBuiltin("same", ctx => ExecResult.Ok("same, restored\n"))
            .WithBuiltin("fresh", ctx => ExecResult.Ok($"fresh {ctx.Arguments[0]}\n"))
            .WithBuiltin("rk", async (ctx, ct) => ExecResult.Ok(await ctx.ReadTextAsync("k.txt", ct)))
            .Build();
        ExecResult r = await restored.ExecAsync("same; fresh x; command -v old; old");
        output.WriteLine($"{r.Stdout}{r.Stderr}");
        Assert.Equal("same, restored\nfresh x\n", r.Stdout.ToString());
        // The restored machine's root is a copy of the snapshot's, which its builtins see.
        Assert.Equal("kept\n", (await restored.ExecAsync("cd /root && rk")).Stdout.ToString());

        // Decoded, the snapshot has no copy of the root: the restore must be given one.
        await using LinuxSandbox decoded = LinuxSandbox.CreateBuilder().FromSnapshot(KernelSnapshot.Decode(snap.Encode()))
            .WithBuiltin("same", ctx => ExecResult.Success).Build();
        SnapshotException e = await Assert.ThrowsAsync<SnapshotException>(() => decoded.StartAsync());
        Assert.Contains("the snapshot carries no copy of it", e.Message, StringComparison.Ordinal);
        Assert.Equal(127, r.ExitCode);
    }
}

/// <summary>The guest's root on a host file system (GuestRoot.cs), without a kernel.</summary>
public class GuestRootTests
{
    [Fact]
    public async Task TheBaseImage_SeedsAFileSystem_AsTheGuestUnpacksIt()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 1L << 28, MaxFileBytes = 1L << 28, MaxFiles = 100_000 });
        await GuestRoot.SeedAsync(fs, KernelModules.Bundled.BundledInitrd!.Value, default);
        Assert.Equal("busybox", await fs.ReadSymlinkAsync("/bin/sh"));
        Assert.True((await fs.StatAsync("/init")).Mode == 0b111_101_101);
        Assert.True((await fs.StatAsync("/bin/busybox")).Size > 100_000);
        Assert.Contains(await fs.ReadDirectoryAsync("/"), e => e.Name == "proc" && e.IsDirectory);
        InMemoryFileSystem copy = GuestRoot.Copy(fs);
        Assert.Equal(await fs.ReadFileAsync("/init"), await copy.ReadFileAsync("/init"));
        Assert.Equal(fs.GetUsage(), copy.GetUsage());
    }
}

/// <summary>What a host root costs against the initramfs root: numbers for the README (run under the bench lock).</summary>
public class GuestRootCostTests(ITestOutputHelper output)
{
    [Fact]
    public async Task HostRoot_Costs()
    {
        foreach (bool hostRoot in new[] { false, true, false, true })
        {
            LinuxSandboxBuilder b = LinuxSandbox.CreateBuilder().WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120) });
            if (hostRoot) b = b.WithRootFileSystem();
            await using LinuxSandbox l = b.Build();
            var sw = Stopwatch.StartNew();
            await l.StartAsync();
            double boot = sw.Elapsed.TotalMilliseconds;
            async Task<double> Time(string script)
            {
                await l.ExecAsync(script);
                var t = Stopwatch.StartNew();
                ExecResult r = await l.ExecAsync(script);
                Assert.True(r.ExitCode == 0, r.Stderr.ToString());
                return t.Elapsed.TotalMilliseconds;
            }
            double execs = await Time("for i in $(seq 100); do /bin/true; done");
            double write = await Time("dd if=/dev/zero of=/tmp/big bs=64k count=256 2>/dev/null");
            double read = await Time("cat /tmp/big > /dev/null");
            double small = await Time("for i in $(seq 100); do echo $i > /tmp/s$i; done; cat /tmp/s* > /dev/null; rm /tmp/s*");
            string drop = "";
            if (hostRoot)
            {
                var t = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++) await l.Kernel!.DropGuestCachesAsync();
                drop = $", drop caches {t.Elapsed.TotalMilliseconds / 10:F1} ms";
            }
            output.WriteLine($"{(hostRoot ? "host root     " : "initramfs root")}: boot {boot:F0} ms, 100 execs {execs:F0} ms, 16 MiB write {16 / (write / 1000):F0} MB/s, read {16 / (read / 1000):F0} MB/s, 100 small files {small:F0} ms{drop}");
        }
    }
}
