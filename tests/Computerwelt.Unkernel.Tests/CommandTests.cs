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
            string text = $"cwd={c.WorkingDirectory} uid={(await c.GetUserAsync(c.CancellationToken)).Uid} pid>0={c.Pid > 0} tty={c.StdinIsTerminal}{c.StdoutIsTerminal} X={(c.Environment.TryGetValue("X", out string? x) ? x : "-")}\n";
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
        .WithBuiltin("fsops", FsOps)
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

    /// <summary><c>fsops VERB ARGS</c>: one IFileSystem operation of the command's file system per verb.</summary>
    static async ValueTask<ExecResult> FsOps(BuiltinContext ctx, CancellationToken ct)
    {
        IFileSystem fs = ctx.FileSystem;
        IReadOnlyList<string> a = ctx.Arguments;
        VPath P(int i) => ctx.ResolvePath(a[i]);
        var sb = new StringBuilder();
        switch (a[0])
        {
            case "stat":
                for (int i = 1; i < a.Count; i++)
                {
                    bool dir = a[i].StartsWith("dir:", StringComparison.Ordinal);
                    string name = dir ? a[i][4..] : a[i];
                    FileMetadata m = await fs.StatLinkAsync(ctx.ResolvePath(name), ct);
                    sb.Append(name).Append(' ').Append(m.Type);
                    if (m.IsFile) sb.Append(' ').Append(m.Size).Append(' ').Append(Convert.ToString(m.Mode, 8));
                    if (m.IsSymlink) sb.Append(' ').Append(await fs.ReadSymlinkAsync(ctx.ResolvePath(name), ct));
                    sb.Append('\n');
                }
                break;
            case "ls":
                var names = new List<string>();
                foreach (DirectoryEntry e in await fs.ReadDirectoryAsync(P(1), ct)) names.Add(e.Name + ":" + e.Type);
                names.Sort(StringComparer.Ordinal);
                sb.Append(string.Join(' ', names)).Append('\n');
                break;
            case "mkdir": await fs.CreateDirectoryAsync(P(1), true, ct); break;
            case "mkdir1": await fs.CreateDirectoryAsync(P(1), false, ct); break;
            case "mv": await fs.RenameAsync(P(1), P(2), ct); break;
            case "rm": await fs.RemoveAsync(P(1), false, ct); break;
            case "rmr": await fs.RemoveAsync(P(1), true, ct); break;
            case "ln": await fs.CreateSymlinkAsync(a[1], P(2), ct); break;
            case "chmod": await fs.ChangeModeAsync(P(2), Convert.ToInt32(a[1], 8), ct); break;
            case "touch": await fs.SetModifiedTimeAsync(P(1), new DateTimeOffset(2001, 2, 3, 4, 5, 6, TimeSpan.Zero), ct); break;
            case "cp": await fs.CopyAsync(P(1), P(2), ct); break;
            case "sha": sb.Append(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await fs.ReadFileAsync(P(1), ct)))).Append('\n'); break;
            case "rewrite": await fs.WriteFileAsync(P(2), await fs.ReadFileAsync(P(1), ct), ct); break;
            case "patch": await ((IRandomAccessFileSystem)fs).WriteAtAsync(P(1), long.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(a[3]), ct); break;
            case "trunc": await ((IRandomAccessFileSystem)fs).TruncateAsync(P(1), long.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture), ct); break;
            default: return ExecResult.Usage("fsops", "fsops: unknown verb " + a[0]);
        }
        return ExecResult.Ok(sb.ToString());
    }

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
        // The root stays in guest memory: the builtin reaches it through the guest.
        Assert.Null(Linux.RootFileSystem);
        string passwd = await Sh("cat /etc/passwd");
        Assert.Equal(passwd, await Sh("hostcat /etc/passwd"));
        Assert.Equal(passwd, await Sh("cd /etc && hostcat passwd"));
        Assert.Equal(passwd, await Sh("cd /mnt/work && hostcat ../../etc/passwd"));
        Assert.Equal((await Sh("ls / | tr '\\n' ' '")).TrimEnd() + "\n", await Sh("hostls /"));
        // What a guest process wrote a moment ago, where it wrote it, relative to its cwd.
        Assert.Equal("from the guest\n", await Sh("cd /root && echo 'from the guest' > g.txt && hostcat g.txt"));
        // The guest's own kernel views, as the process sees them.
        Assert.Equal("1\n", await Sh("hostcat /proc/self/status >/dev/null && hostls /proc | tr ' ' '\\n' | grep -c '^1$'"));
        Assert.Contains("Name:", await Sh("hostcat /proc/1/status"), StringComparison.Ordinal);
        // Mounts are where the guest has them, read-only where they are.
        Assert.Equal("read only\nread only\n", await Sh("cd /mnt/ro && hostcat r.txt /mnt/ro/r.txt"));
        Assert.Equal((await Sh("ls /mnt/work | tr '\\n' ' '")).TrimEnd() + "\n", await Sh("hostls /mnt/work"));
        Assert.Equal("written by the host\n", await Sh("cd /mnt/work/dir && echo 'written by the host' | hostwrite out.txt && cat /mnt/work/dir/out.txt"));
        Assert.Equal("written by the host\n", Encoding.UTF8.GetString(await fixture.Work.ReadFileAsync("/dir/out.txt")));
        ExecResult r = await Run("echo x | hostwrite /mnt/ro/new.txt");
        Assert.Contains("Read-only file system", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.False(await fixture.ReadOnly.ExistsAsync("/new.txt"));
        // Absent, a directory, and a builtin that walks a tree.
        r = await Run("hostcat /no/such/file");
        Assert.Equal((1, "hostcat: /no/such/file: No such file or directory\n"), (r.ExitCode, r.Stderr.ToString()));
        Assert.Contains("Is a directory", (await Run("hostcat /etc")).Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileTheCommandWrote_IsWhatTheGuestReadsNext()
    {
        // The guest has the old file's name, size and pages cached; the command rewrites it
        // through the guest kernel itself, so the next guest command reads it with no cache to drop.
        Assert.Equal("v1\nversion two, longer\n", await Sh("echo v1 > /tmp/c.txt; cat /tmp/c.txt; echo 'version two, longer' | hostwrite /tmp/c.txt; cat /tmp/c.txt"));
        Assert.Equal("new\n", await Sh("ls /tmp/n.txt 2>/dev/null; echo new | hostwrite /tmp/n.txt; cat /tmp/n.txt"));
        Assert.Equal("short\n", await Sh("cd /tmp && cat c.txt >/dev/null; echo short | hostwrite c.txt && cat c.txt"));
        // And the other way: a file the guest changed while a server sat idle.
        Assert.Equal("a\nb\n", await Sh("echo a > /tmp/t.txt; hostcat /tmp/t.txt; echo b > /tmp/t.txt; hostcat /tmp/t.txt"));
        var sw = Stopwatch.StartNew();
        await Sh("for i in $(seq 20); do echo $i | hostwrite /tmp/w.txt; done");
        double write = sw.Elapsed.TotalMilliseconds / 20;
        sw.Restart();
        await Sh("for i in $(seq 20); do hostcat /tmp/w.txt >/dev/null; done");
        double read = sw.Elapsed.TotalMilliseconds / 20;
        output.WriteLine($"a builtin that writes: {write:F1} ms a call; one that reads: {read:F1} ms");
    }

    [Fact]
    public async Task TheGuestFileSystem_StatsListsRenamesRemovesAndLinks()
    {
        await Sh("rm -rf /tmp/ops && mkdir -p /tmp/ops/sub && printf 12345 > /tmp/ops/five && ln -s five /tmp/ops/link && mkfifo /tmp/ops/pipe");
        string text = await Sh("cd /tmp/ops && fsops stat five link dir:sub pipe");
        Assert.Equal("five File 5 644\nlink Symlink five\nsub Directory\npipe Fifo\n", text);
        Assert.Equal("five:File link:Symlink pipe:Fifo sub:Directory\n", await Sh("fsops ls /tmp/ops"));
        // mkdir -p, rename, unlink, rmdir -r, symlink, chmod, mtime: then the guest looks.
        await Sh("cd /tmp/ops && fsops mkdir a/b/c && fsops mv five a/b/c/moved && fsops rm link && fsops ln ../moved a/b/l && fsops chmod 600 a/b/c/moved && fsops touch a/b/c/moved");
        Assert.Equal("a/b/c/moved 600 12345 2001\n../moved\n",
            await Sh("cd /tmp/ops && echo a/b/c/moved $(stat -c %a a/b/c/moved) $(cat a/b/c/moved) $(date -r a/b/c/moved +%Y); readlink a/b/l"));
        Assert.False((await Run("test -e /tmp/ops/five || test -L /tmp/ops/link")).ExitCode == 0);
        await Sh("fsops rmr /tmp/ops/a");
        Assert.Equal("pipe sub\n", await Sh("ls /tmp/ops | tr '\\n' ' ' | sed 's/ $//'; echo"));
        ExecResult r = await Run("fsops rm /tmp/ops");
        Assert.Contains("Directory not empty", r.Stderr.ToString(), StringComparison.Ordinal);
        r = await Run("fsops mkdir1 /tmp/ops/sub");
        Assert.Contains("File exists", r.Stderr.ToString(), StringComparison.Ordinal);
        // Part of a file, in place.
        Assert.Equal("hello there\n", await Sh("printf 'hello world\\n' > /tmp/ra && fsops patch /tmp/ra 6 there && cat /tmp/ra"));
        Assert.Equal("hel\n", await Sh("fsops trunc /tmp/ra 3 && cat /tmp/ra; echo"));
    }

    [Fact]
    public async Task ABinaryFile_RoundTripsThroughTheGuestFileSystem()
    {
        // Several MiB of every byte value, made by the guest, copied and hashed by the host.
        string guest = await Sh("head -c 6000000 /dev/urandom > /tmp/bin.dat && sha256sum /tmp/bin.dat | cut -d' ' -f1");
        Assert.Equal(guest, await Sh("fsops sha /tmp/bin.dat"));
        await Sh("fsops cp /tmp/bin.dat /tmp/bin2.dat");
        Assert.Equal(guest, await Sh("sha256sum /tmp/bin2.dat | cut -d' ' -f1"));
        // Written by the host in one call, read by the guest.
        Assert.Equal("6000000 " + guest, await Sh("fsops rewrite /tmp/bin.dat /tmp/bin3.dat && echo $(stat -c %s /tmp/bin3.dat) $(sha256sum /tmp/bin3.dat | cut -d' ' -f1)"));
    }

    [Fact]
    public async Task ACommand_HasTheInvokingUsersAccess_AndNoMore()
    {
        await Sh("id alice >/dev/null 2>&1 || adduser -D -H -u 1000 alice; addgroup team 2>/dev/null; addgroup alice team 2>/dev/null; " +
            "echo secret > /root/secret && chmod 600 /root/secret; echo shared > /tmp/shared && chgrp team /tmp/shared && chmod 640 /tmp/shared; " +
            "mkdir -p /tmp/home-a && chown alice /tmp/home-a; true");
        // Root-only: refused to alice's command, as to alice.
        ExecResult r = await Run("su alice -c 'hostcat /root/secret'");
        Assert.Equal((1, "hostcat: /root/secret: Permission denied\n"), (r.ExitCode, r.Stderr.ToString()));
        Assert.Equal("secret\n", await Sh("hostcat /root/secret"));
        // Her writes are hers, under her umask; where she may not write, neither may it.
        Assert.Equal("600 alice\n", await Sh("su alice -c 'cd /tmp/home-a && umask 077 && echo x | hostwrite mine.txt' && stat -c '%a %U' /tmp/home-a/mine.txt"));
        r = await Run("su alice -c 'echo x | hostwrite /etc/evil'");
        Assert.Contains("/etc/evil: Permission denied", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(0, (await Run("test -e /etc/evil")).ExitCode);
        // Supplementary groups are not carried: less than the process has, never more.
        Assert.Equal("shared\n", await Sh("su alice -c 'cat /tmp/shared'"));
        Assert.Contains("Permission denied", (await Run("su alice -c 'hostcat /tmp/shared'")).Stderr.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A process in a pid namespace knows only its own number there: it is the kernel's stamp that names it.</summary>
    [Fact]
    public async Task AHostCommand_RunsFromAPidNamespace()
    {
        Assert.Equal("secret-ns\n", await Sh("echo secret-ns > /root/ns-file && chmod 600 /root/ns-file && unshare -p -f sh -c 'hostcat /root/ns-file'"));
    }

    /// <summary>
    /// A command runs as the process the guest kernel says opened its connection, whatever pid it
    /// claims: a user who hand-builds the request and names a root daemon's pid (one that runs
    /// kwbox too, which once passed every check) is served as herself, not as root.
    /// </summary>
    [Fact]
    public async Task AForgedPid_IsIgnored()
    {
        await Sh("id alice >/dev/null 2>&1 || adduser -D -H -u 1000 alice; echo secret > /root/secret && chmod 600 /root/secret; true");
        string pidText = (await Sh("for p in /proc/[0-9]*; do case \"$(readlink $p/exe)\" in */usr/bin/kwbox) " +
            "[ \"$(awk '/^Uid:/{print $5}' $p/status)\" = 0 ] && echo ${p#/proc/};; esac; done | grep -vx 1 | head -1")).Trim();
        Assert.True(uint.TryParse(pidText, out uint pid), $"no root kwbox process found: '{pidText}'");
        var start = new byte[21];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(start, 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(8), pid);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(12), 1000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(start.AsSpan(16), 1000);
        start[20] = (byte)'/';
        byte[] frames = [.. Kwtty.Frame(HostCommandTable.Arg, "hostcat"u8), .. Kwtty.Frame(HostCommandTable.Arg, "/root/secret"u8), .. Kwtty.Frame(HostCommandTable.Start, start)];
        ExecResult r = await Linux.ExecAsync("cat > /tmp/forged; chmod 644 /tmp/forged; su alice -c '(cat /tmp/forged; sleep 2) | kwbox vsock connect 1020'", frames);
        output.WriteLine($"[{r.ExitCode}] {r.Stdout}{r.Stderr}");
        string said = r.Stdout.ToString() + r.Stderr.ToString();
        Assert.DoesNotContain("secret", said.Replace("/root/secret", "", StringComparison.Ordinal), StringComparison.Ordinal);
        // The claim is ignored: the command runs as the process that opened the connection, alice's.
        Assert.Contains("Permission denied", said, StringComparison.Ordinal);
    }

    /// <summary>
    /// Who a command runs as is the guest kernel's word about the process that opened the connection,
    /// not what its request says: a user who writes 0 there is not told to the handler as root.
    /// </summary>
    [Fact]
    public async Task AForgedUid_IsNotTheUser()
    {
        await Sh("id alice >/dev/null 2>&1 || adduser -D -H -u 1000 alice; true");
        var start = new byte[21]; // uid and gid (at 12 and 16) 0
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(start, 1);
        start[20] = (byte)'/';
        byte[] frames = [.. Kwtty.Frame(HostCommandTable.Arg, "whoami-host"u8), .. Kwtty.Frame(HostCommandTable.Start, start)];
        ExecResult r = await Linux.ExecAsync("cat > /tmp/forged-uid; chmod 644 /tmp/forged-uid; su alice -c '(cat /tmp/forged-uid; sleep 2) | kwbox vsock connect 1020'", frames);
        Assert.Contains("uid=1000 ", r.Stdout.ToString(), StringComparison.Ordinal);
        // The same for a command run as meant to be.
        Assert.Contains("uid=1000 ", await Sh("su alice -c whoami-host"), StringComparison.Ordinal);
        Assert.Contains("uid=0 ", await Sh("whoami-host"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandInAChroot_SeesTheChroot()
    {
        // kwbox and kwwasi bound into a jail: the command's paths are the jail's.
        await Sh("""
            J=/tmp/jail; mountpoint -q $J/bin/hostcat && exit 0
            mkdir -p $J/bin $J/etc $J/dev $J/usr/lib/kw; echo inside > $J/etc/where; echo outside > /etc/where
            touch $J/bin/hostcat $J/usr/lib/kw/kwwasi $J/dev/null
            mount --bind /usr/bin/kwbox $J/bin/hostcat; mount --bind /dev/null $J/dev/null
            """);
        // Without kwwasi in the jail there is no server: refused, not served from outside.
        ExecResult r = await Run("chroot /tmp/jail /bin/hostcat /etc/where");
        Assert.Contains("the guest file system", r.Stderr.ToString(), StringComparison.Ordinal);
        await Sh("mountpoint -q /tmp/jail/usr/lib/kw/kwwasi || mount --bind /usr/bin/kwbox /tmp/jail/usr/lib/kw/kwwasi");
        Assert.Equal("inside\n", await Sh("chroot /tmp/jail /bin/hostcat /etc/where"));
        r = await Run("chroot /tmp/jail /bin/hostcat ../../etc/passwd");
        Assert.Contains("No such file", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("outside\n", await Sh("hostcat /etc/where"));
    }

    [Fact]
    public async Task Jq_ReadsAGuestFile()
    {
        Assert.Equal("[2,4,6]\n", await Sh("""cd /tmp && echo '{"a":{"b":[1,2,3]}}' > q.json && jq -c '.a.b | map(. * 2)' q.json"""));
        Assert.Equal("3\n", await Sh("jq '.a.b | length' /tmp/q.json"));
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

/// <summary>The opt-in host root (<see cref="LinuxSandboxBuilder.WithRootFileSystem"/>) with the same commands.</summary>
public sealed class HostRootCommandSandbox : IAsyncLifetime
{
    public InMemoryFileSystem Work { get; } = new();

    public InMemoryFileSystem ReadOnly { get; } = new();

    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await ReadOnly.WriteFileAsync("/r.txt", "read only\n"u8.ToArray());
        Linux = CommandSandbox.WithCommands(LinuxSandbox.CreateBuilder())
            .WithRootFileSystem()
            .WithMount("/mnt/work", Work)
            .WithMount("/mnt/ro", ReadOnly, readOnly: true)
            .WithLimits(CommandSandbox.Limits)
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class HostRootCommandTests(HostRootCommandSandbox fixture, ITestOutputHelper output) : IClassFixture<HostRootCommandSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    async Task<ExecResult> Run(string script)
    {
        ExecResult r = await Linux.ExecAsync(script);
        output.WriteLine($"$ {script}\n[{r.ExitCode}] {r.Stdout}{r.Stderr}");
        return r;
    }

    async Task<string> Sh(string script)
    {
        ExecResult r = await Run(script);
        Assert.True(r.ExitCode == 0, $"exit {r.ExitCode} for: {script}\nstdout: {r.Stdout}\nstderr: {r.Stderr}");
        return r.Stdout.ToString();
    }

    /// <summary>
    /// The host root's own view is root's in init's namespaces: another user's command is served by
    /// the guest as that user (it once read and wrote the whole root with no permission check).
    /// </summary>
    [Fact]
    public async Task AnotherUsersCommand_HasThatUsersAccess_UnderAHostRoot()
    {
        await Sh("id alice >/dev/null 2>&1 || adduser -D -H -u 1000 alice; echo secret > /root/hr-secret && chmod 600 /root/hr-secret; true");
        Assert.Equal("secret\n", await Sh("hostcat /root/hr-secret"));
        ExecResult r = await Run("su alice -c 'hostcat /root/hr-secret'");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("Permission denied", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Permission denied", (await Run("su alice -c 'echo x | hostwrite /etc/hr-evil'")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.NotEqual(0, (await Run("test -e /etc/hr-evil")).ExitCode);
    }

    [Fact]
    public async Task TheBuiltinsFileSystem_IsTheHostRoot_AtTheGuestsWorkingDirectory()
    {
        // The guest's root is the host's: the base image, as the guest reads it.
        Assert.NotNull(Linux.RootFileSystem);
        string passwd = await Sh("cat /etc/passwd");
        Assert.Equal(passwd, await Sh("hostcat /etc/passwd"));
        Assert.Equal(passwd, await Sh("cd /etc && hostcat passwd"));
        Assert.Equal(passwd, await Sh("cd /mnt/work && hostcat ../../etc/passwd"));
        Assert.Equal((await Sh("ls / | tr '\\n' ' '")).TrimEnd() + "\n", await Sh("hostls /"));
        Assert.Equal("from the guest\n", await Sh("cd /root && echo 'from the guest' > g.txt && hostcat g.txt"));
        Assert.Equal("from the guest\n", Encoding.UTF8.GetString(await Linux.RootFileSystem!.ReadFileAsync("/root/g.txt")));
        // Kernel views are not files of the host: empty directories.
        Assert.Equal("\n", await Sh("hostls /proc"));
        Assert.Equal("read only\nread only\n", await Sh("cd /mnt/ro && hostcat r.txt /mnt/ro/r.txt"));
        Assert.Equal("written by the host\n", await Sh("mkdir -p /mnt/work/dir && cd /mnt/work/dir && echo 'written by the host' | hostwrite out.txt && cat /mnt/work/dir/out.txt"));
        Assert.Equal("written by the host\n", Encoding.UTF8.GetString(await fixture.Work.ReadFileAsync("/dir/out.txt")));
        ExecResult r = await Run("echo x | hostwrite /mnt/ro/new.txt");
        Assert.Contains("Read-only file system", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.False(await fixture.ReadOnly.ExistsAsync("/new.txt"));
    }

    [Fact]
    public async Task AFileTheCommandWrote_IsWhatTheGuestReadsNext_AfterTheCachesAreDropped()
    {
        // The guest has the old file's name, size and pages cached; the command rewrites it on
        // the host and exits; the next guest command reads it at once (the caches were dropped before EXIT).
        Assert.Equal("v1\nversion two, longer\n", await Sh("echo v1 > /tmp/c.txt; cat /tmp/c.txt; echo 'version two, longer' | hostwrite /tmp/c.txt; cat /tmp/c.txt"));
        Assert.Equal("new\n", await Sh("ls /tmp/n.txt 2>/dev/null; echo new | hostwrite /tmp/n.txt; cat /tmp/n.txt"));
        Assert.Equal("short\n", await Sh("cd /tmp && cat c.txt >/dev/null; echo short | hostwrite c.txt && cat c.txt"));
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
            .WithBuiltin("rk", async (ctx, ct) => ExecResult.Ok(await ctx.ReadTextAsync("k.txt", ct)))
            .Build())
        {
            // A file server left idle by a command, across the snapshot point.
            Assert.Equal("old\nsame, first\nkept\n", (await first.ExecAsync("old; same; echo kept > /root/k.txt; cd /root && rk")).Stdout.ToString());
            snap = await first.SnapshotAsync();
            Assert.False(snap.HasRootFileSystem);
            // A fork carries this sandbox's commands as they are now, and the guest's files in its memory.
            await first.AddBuiltinAsync(new DelegateBuiltin("added", ctx => ExecResult.Ok("added\n")));
            LinuxSandbox[] forks = first.Fork(snap, 1);
            await using LinuxSandbox fork = forks[0];
            Assert.Equal("added\nold\nkept\nkept\n", (await fork.ExecAsync("added; old; cat /root/k.txt; cd /root && rk; echo fork > /root/k.txt")).Stdout.ToString());
            Assert.Equal("kept\nkept\n", (await first.ExecAsync("cat /root/k.txt; cd /root && rk")).Stdout.ToString());
        }

        await using LinuxSandbox restored = LinuxSandbox.CreateBuilder()
            .FromSnapshot(KernelSnapshot.Decode(snap.Encode()))
            .WithBuiltin("same", ctx => ExecResult.Ok("same, restored\n"))
            .WithBuiltin("fresh", ctx => ExecResult.Ok($"fresh {ctx.Arguments[0]}\n"))
            .WithBuiltin("rk", async (ctx, ct) => ExecResult.Ok(await ctx.ReadTextAsync("k.txt", ct)))
            .Build();
        ExecResult r = await restored.ExecAsync("same; fresh x; cd /root && rk; command -v old; old");
        output.WriteLine($"{r.Stdout}{r.Stderr}");
        // Even decoded: the guest's files are its memory, which the snapshot carries.
        Assert.Equal("same, restored\nfresh x\nkept\n", r.Stdout.ToString());
        Assert.Equal(127, r.ExitCode);
    }

    [Fact]
    public async Task ARestoredMachine_WithAHostRoot_GetsACopyOfIt()
    {
        KernelSnapshot snap;
        await using (LinuxSandbox first = LinuxSandbox.CreateBuilder()
            .WithRootFileSystem()
            .WithBuiltin("old", ctx => ExecResult.Ok("old\n"))
            .Build())
        {
            Assert.Equal("old\n", (await first.ExecAsync("old; echo kept > /root/k.txt")).Stdout.ToString());
            snap = await first.SnapshotAsync();
            LinuxSandbox[] forks = first.Fork(snap, 1);
            await using LinuxSandbox fork = forks[0];
            Assert.Equal("old\nkept\n", (await fork.ExecAsync("old; cat /root/k.txt; echo fork > /root/k.txt")).Stdout.ToString());
            Assert.True(snap.HasRootFileSystem);
            Assert.NotSame(first.RootFileSystem, fork.RootFileSystem);
            Assert.Equal("kept\n", (await first.ExecAsync("cat /root/k.txt")).Stdout.ToString());
        }

        await using LinuxSandbox restored = LinuxSandbox.CreateBuilder()
            .FromSnapshot(snap)
            .WithBuiltin("rk", async (ctx, ct) => ExecResult.Ok(await ctx.ReadTextAsync("k.txt", ct)))
            .Build();
        // The restored machine's root is a copy of the snapshot's, which its builtins see.
        Assert.Equal("kept\n", (await restored.ExecAsync("cd /root && rk")).Stdout.ToString());
        Assert.NotNull(restored.RootFileSystem);

        // Decoded, the snapshot has no copy of the root: the restore must be given one.
        await using LinuxSandbox decoded = LinuxSandbox.CreateBuilder().FromSnapshot(KernelSnapshot.Decode(snap.Encode()))
            .WithBuiltin("same", ctx => ExecResult.Success).Build();
        SnapshotException e = await Assert.ThrowsAsync<SnapshotException>(() => decoded.StartAsync());
        Assert.Contains("the snapshot carries no copy of it", e.Message, StringComparison.Ordinal);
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

/// <summary>
/// What builtins cost with the root in guest memory (the guest file system) against the opt-in
/// host root: numbers for the README (run under the bench lock). The first sandbox of the
/// process is a warm-up and is not reported.
/// </summary>
public class GuestRootCostTests(ITestOutputHelper output)
{
    static LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(300), MaxOutputBytes = 1 << 20 })
        .WithBuiltin("nop", ctx => ExecResult.Success)
        .WithBuiltin("rd", async (ctx, ct) => ExecResult.Ok(await ctx.FileSystem.ReadFileAsync(ctx.ResolvePath(ctx.Arguments[0]), ct)))
        .WithBuiltin("wr", async (ctx, ct) =>
        {
            await ctx.FileSystem.WriteFileAsync(ctx.ResolvePath(ctx.Arguments[0]), "some text\n"u8.ToArray(), ct);
            return ExecResult.Success;
        })
        .WithBuiltin("big", async (ctx, ct) =>
        {
            byte[] data = await ctx.FileSystem.ReadFileAsync(ctx.ResolvePath(ctx.Arguments[0]), ct);
            await ctx.FileSystem.WriteFileAsync(ctx.ResolvePath(ctx.Arguments[1]), data, ct);
            return ExecResult.Success;
        })
        .WithBuiltin("small", async (ctx, ct) =>
        {
            IFileSystem fs = ctx.FileSystem;
            await fs.CreateDirectoryAsync(VPath.Parse("/tmp/sm"), true, ct);
            for (int i = 0; i < 100; i++) await fs.WriteFileAsync(VPath.Parse($"/tmp/sm/f{i}"), Encoding.ASCII.GetBytes(i + "\n"), ct);
            foreach (DirectoryEntry e in await fs.ReadDirectoryAsync(VPath.Parse("/tmp/sm"), ct)) await fs.ReadFileAsync(VPath.Parse("/tmp/sm/" + e.Name), ct);
            await fs.RemoveAsync(VPath.Parse("/tmp/sm"), true, ct);
            return ExecResult.Success;
        });

    [Fact]
    public async Task GuestFileSystem_AgainstTheHostRoot_Costs()
    {
        await using (LinuxSandbox warm = Builder().Build())
        {
            await warm.StartAsync();
            await warm.ExecAsync("echo x > /tmp/x; rd /tmp/x; wr /tmp/y");
        }
        foreach (bool hostRoot in new[] { false, true, false, true })
        {
            LinuxSandboxBuilder b = Builder();
            if (hostRoot) b = b.WithRootFileSystem();
            await using LinuxSandbox l = b.Build();
            var sw = Stopwatch.StartNew();
            await l.StartAsync();
            double boot = sw.Elapsed.TotalMilliseconds;
            async Task<double> Time(string script)
            {
                ExecResult r0 = await l.ExecAsync(script);
                Assert.True(r0.ExitCode == 0, r0.Stderr.ToString());
                var t = Stopwatch.StartNew();
                ExecResult r = await l.ExecAsync(script);
                Assert.True(r.ExitCode == 0, r.Stderr.ToString());
                return t.Elapsed.TotalMilliseconds;
            }
            await l.ExecAsync("echo small > /tmp/one; dd if=/dev/urandom of=/tmp/big bs=64k count=256 2>/dev/null");
            double execs = await Time("for i in $(seq 100); do /bin/true; done");
            double nop = await Time("for i in $(seq 100); do nop; done") / 100;
            double rd = await Time("for i in $(seq 100); do rd /tmp/one >/dev/null; done") / 100;
            double wr = await Time("for i in $(seq 100); do wr /tmp/two; done") / 100;
            double big = await Time("big /tmp/big /tmp/big2");
            double small = await Time("small");
            double gw = await Time("dd if=/dev/zero of=/tmp/gz bs=64k count=256 2>/dev/null");
            double gsmall = await Time("for i in $(seq 100); do echo $i > /tmp/s$i; done; cat /tmp/s* > /dev/null; rm /tmp/s*");
            string servers = hostRoot ? "" : $", file servers started {l.Kernel!.GuestFileServers.Started}";
            output.WriteLine($"{(hostRoot ? "host root  " : "guest files")}: boot {boot:F0} ms, command round trip {nop:F1} ms, read one small file {rd:F1} ms, " +
                $"write one {wr:F1} ms, 16 MiB read + write {big:F0} ms ({32 / (big / 1000):F0} MB/s), 100 small files {small:F0} ms; " +
                $"in the guest: 100 execs {execs:F0} ms, 16 MiB write {16 / (gw / 1000):F0} MB/s, 100 small files {gsmall:F0} ms{servers}");
        }
    }
}
