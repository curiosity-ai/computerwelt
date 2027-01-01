using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>One booted machine with a file system mounted at boot, shared by <see cref="MountTests"/>.</summary>
public sealed class MountedSandbox : IAsyncLifetime
{
    /// <summary>Mounted read-write at /mnt/boot as the guest boots.</summary>
    public InMemoryFileSystem Boot { get; } = new();

    public LinuxSandbox Linux { get; private set; } = null!;

    public List<string> Log { get; } = [];

    public async Task InitializeAsync()
    {
        await Boot.WriteFileAsync("/hello.txt", "hi from the host\n"u8.ToArray());
        Linux = LinuxSandbox.CreateBuilder()
            .WithMount("/mnt/boot", Boot)
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(m =>
            {
                lock (Log) Log.Add(m);
            })
            .Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class MountTests(MountedSandbox fixture, ITestOutputHelper output) : IClassFixture<MountedSandbox>
{
    LinuxSandbox Linux => fixture.Linux;

    async Task<string> Sh(string script, int exit = 0)
    {
        ExecResult r = await Linux.ExecAsync(script);
        Assert.True(r.ExitCode == exit, $"exit {r.ExitCode} (wanted {exit}) for: {script}\nstdout: {r.Stdout}\nstderr: {r.Stderr}");
        return r.Stdout.ToString();
    }

    static string Text(byte[] b) => Encoding.UTF8.GetString(b);

    [Fact]
    public async Task ABootMount_IsThereForTheFirstExec()
    {
        Assert.Equal("hi from the host\n", await Sh("cat /mnt/boot/hello.txt"));
        Assert.Contains("kw9p:fs", await Sh("grep /mnt/boot /proc/mounts"), StringComparison.Ordinal);
        Assert.True(Linux.Mounts["/mnt/boot"].IsMounted);
    }

    [Fact]
    public async Task TheGuest_ListsReadsWritesAndChangesTheHostsFiles()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/dir/sub", true);
        await fs.WriteFileAsync("/dir/a.txt", "alpha\n"u8.ToArray());
        await fs.WriteFileAsync("/dir/sub/b.txt", "beta\n"u8.ToArray());
        Mount m = await Linux.MountAsync("/mnt/ops", fs);
        var changes = new List<MountChange>();
        m.Changed += c =>
        {
            lock (changes) changes.Add(c);
        };

        Assert.Equal("a.txt\nsub\n", await Sh("ls /mnt/ops/dir"));
        Assert.Equal("alpha\nbeta\n", await Sh("cat /mnt/ops/dir/a.txt /mnt/ops/dir/sub/b.txt"));

        await Sh("cd /mnt/ops/dir && echo new > c.txt && echo more >> a.txt && mkdir -p d/e && mv sub/b.txt d/e/b2.txt && rm -r sub"
            + " && ln -s a.txt link && chmod 754 c.txt && printf 0123456789 > f && truncate -s 4 f");

        Assert.Equal("new\n", Text(await fs.ReadFileAsync("/dir/c.txt")));
        Assert.Equal("alpha\nmore\n", Text(await fs.ReadFileAsync("/dir/a.txt")));
        Assert.Equal("beta\n", Text(await fs.ReadFileAsync("/dir/d/e/b2.txt")));
        Assert.False(await fs.ExistsAsync("/dir/sub"));
        Assert.Equal("a.txt", await fs.ReadSymlinkAsync("/dir/link"));
        Assert.Equal(0b111_101_100, (await fs.StatAsync("/dir/c.txt")).Mode & 0x1ff);
        Assert.Equal("0123", Text(await fs.ReadFileAsync("/dir/f")));

        // The guest sees its own changes, and follows the link it made.
        Assert.Equal("alpha\nmore\n", await Sh("cat /mnt/ops/dir/link"));
        Assert.Equal("-rwxr-xr-- 754\n", await Sh("stat -c '%A %a' /mnt/ops/dir/c.txt"));

        // Errors are the guest's errnos.
        Assert.Contains("Directory not empty", (await Linux.ExecAsync("rmdir /mnt/ops/dir/d")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("No such file", (await Linux.ExecAsync("cat /mnt/ops/dir/missing")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("Operation not permitted", (await Linux.ExecAsync("ln /mnt/ops/dir/a.txt /mnt/ops/dir/hard")).Stderr.ToString(), StringComparison.Ordinal);

        lock (changes)
        {
            Assert.Contains(changes, c => c is { Kind: MountChangeKind.Create, Path: "/dir/c.txt" });
            Assert.Contains(changes, c => c is { Kind: MountChangeKind.Rename, Path: "/dir/sub/b.txt", To: "/dir/d/e/b2.txt" });
            Assert.Contains(changes, c => c is { Kind: MountChangeKind.Symlink, Path: "/dir/link", To: "a.txt" });
            Assert.Contains(changes, c => c is { Kind: MountChangeKind.Remove, Path: "/dir/sub" });
        }
        Assert.True(m.Stats.Requests > 0);
        await m.UnmountAsync();
    }

    [Fact]
    public async Task AReadOnlyMount_RefusesEveryChange_EvenRemountedReadWrite()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/keep.txt", "keep\n"u8.ToArray());
        Mount m = await Linux.MountAsync("/mnt/ro", fs, readOnly: true);
        Assert.Equal("keep\n", await Sh("cat /mnt/ro/keep.txt"));
        Assert.Contains("Read-only file system", (await Linux.ExecAsync("echo x > /mnt/ro/new")).Stderr.ToString(), StringComparison.Ordinal);

        // The guest is root: it can lift its own read-only flag. The server still refuses.
        await Sh("mount -o remount,rw /mnt/ro");
        foreach (string change in new[] { "echo x > /mnt/ro/new", "echo x >> /mnt/ro/keep.txt", "rm /mnt/ro/keep.txt", "mkdir /mnt/ro/d",
                     "mv /mnt/ro/keep.txt /mnt/ro/moved", "chmod 600 /mnt/ro/keep.txt", "ln -s keep.txt /mnt/ro/l", "truncate -s 0 /mnt/ro/keep.txt" })
        {
            ExecResult r = await Linux.ExecAsync(change);
            Assert.True(r.ExitCode != 0, change);
            Assert.Contains("Read-only file system", r.Stderr.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(["keep.txt"], (await fs.ReadDirectoryAsync("/")).Select(e => e.Name).Where(n => n != "tmp"));
        Assert.Equal("keep\n", Text(await fs.ReadFileAsync("/keep.txt")));
        Assert.True(m.Stats.Errors > 0);
        await m.UnmountAsync();
    }

    [Fact]
    public async Task ReadOnlyFileSystem_IsReadOnlyThroughAWritableMount()
    {
        var inner = new InMemoryFileSystem();
        await inner.WriteFileAsync("/f", "data"u8.ToArray());
        Mount m = await Linux.MountAsync("/mnt/rofs", new ReadOnlyFileSystem(inner));
        Assert.Equal("data", await Sh("cat /mnt/rofs/f"));
        Assert.Contains("Read-only file system", (await Linux.ExecAsync("echo x > /mnt/rofs/f")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal("data", Text(await inner.ReadFileAsync("/f")));
        await m.UnmountAsync();
    }

    [Fact]
    public async Task AMount_ComesAndGoesAtRuntime()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/x", "x"u8.ToArray());
        Mount m = await Linux.MountAsync("/mnt/runtime/deep", fs);
        Assert.True(m.IsMounted);
        Assert.Same(m, Linux.Mounts["/mnt/runtime/deep"]);
        Assert.Equal("x", await Sh("cat /mnt/runtime/deep/x"));
        MountException busy = await Assert.ThrowsAsync<MountException>(() => Linux.MountAsync("/mnt/runtime/deep", fs));
        Assert.Equal("EBUSY", busy.Code);

        await m.UnmountAsync();
        Assert.False(m.IsMounted);
        Assert.False(Linux.Mounts.ContainsKey("/mnt/runtime/deep"));
        Assert.Equal("", await Sh("grep /mnt/runtime/deep /proc/mounts || true"));
        Assert.Equal("", await Sh("ls /mnt/runtime/deep"));

        // The same path again, another file system.
        var other = new InMemoryFileSystem();
        await other.WriteFileAsync("/y", "y"u8.ToArray());
        Mount again = await Linux.MountAsync("/mnt/runtime/deep", other);
        Assert.Equal("y", await Sh("cat /mnt/runtime/deep/y"));
        await again.UnmountAsync();

        MountException bad = await Assert.ThrowsAsync<MountException>(() => Linux.MountAsync("/mnt/../etc", fs));
        Assert.Equal("EINVAL", bad.Code);
        MountException file = await Assert.ThrowsAsync<MountException>(() => Linux.MountAsync("/etc/passwd", fs));
        Assert.Equal("ENOTDIR", file.Code);
    }

    /// <summary>A mount given before the one it is in is mounted after it, at boot, and so is not hidden by it.</summary>
    [Fact]
    public async Task NestedBootMounts_AreMountedOuterFirst_WhateverTheirOrder()
    {
        InMemoryFileSystem outer = new(), inner = new(), deepest = new();
        await outer.WriteFileAsync("/name", "outer\n"u8.ToArray());
        await inner.WriteFileAsync("/name", "inner\n"u8.ToArray());
        await deepest.WriteFileAsync("/name", "deepest\n"u8.ToArray());
        await using LinuxSandbox linux = LinuxSandbox.CreateBuilder().WithLog(_ => { })
            .WithMount("/mnt/a/b/c", deepest).WithMount("/mnt/a/b", inner).WithMount("/mnt/a", outer).Build();
        await linux.StartAsync();
        ExecResult r = await linux.ExecAsync("cat /mnt/a/name /mnt/a/b/name /mnt/a/b/c/name");
        Assert.Equal("outer\ninner\ndeepest\n", r.Stdout.ToString());
    }

    /// <summary>A mount asked for while a snapshot is in progress waits for it, and a snapshot does not start in the middle of a mount.</summary>
    [Fact]
    public async Task AMount_WaitsForASnapshotInProgress()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/f", "there\n"u8.ToArray());
        await using LinuxSandbox linux = LinuxSandbox.CreateBuilder().WithLog(_ => { }).Build();
        await linux.StartAsync();
        Task<KernelSnapshot> snap = linux.Kernel!.SnapshotAsync();
        Task<Mount> mount = linux.MountAsync("/mnt/late", fs);
        KernelSnapshot s = await snap;
        await mount;
        Assert.Equal("there\n", (await linux.ExecAsync("cat /mnt/late/f")).Stdout.ToString());
        // Taken before the mount: it restores without it.
        await using LinuxSandbox restored = LinuxSandbox.CreateBuilder().WithLog(_ => { }).FromSnapshot(s).Build();
        Assert.Equal(1, (await restored.ExecAsync("grep -q /mnt/late /proc/mounts")).ExitCode);
    }

    [Fact]
    public async Task AnUnmountInTheGuest_EndsTheMount()
    {
        Mount m = await Linux.MountAsync("/mnt/byhand", new InMemoryFileSystem());
        await Sh("umount /mnt/byhand");
        for (int i = 0; i < 200 && m.IsMounted; i++) await Task.Delay(10);
        Assert.False(m.IsMounted);
        await m.UnmountAsync(); // nothing left to do
    }

    [Fact]
    public async Task AHostChange_ShowsInTheGuestWithinTheMetadataTimeout()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/state", "one\n"u8.ToArray());
        Mount m = await Linux.MountAsync("/mnt/live", fs);
        Assert.Equal("one\n", await Sh("cat /mnt/live/state"));
        await fs.WriteFileAsync("/state", "two, longer\n"u8.ToArray());
        await fs.WriteFileAsync("/added", "added\n"u8.ToArray());
        var clock = Stopwatch.StartNew();
        string seen;
        do seen = await Sh("cat /mnt/live/state");
        while (seen != "two, longer\n" && clock.Elapsed < TimeSpan.FromSeconds(10));
        output.WriteLine($"the host's change showed after {clock.ElapsedMilliseconds} ms");
        Assert.Equal("two, longer\n", seen);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
        Assert.Equal("added\n", await Sh("cat /mnt/live/added"));
        await m.UnmountAsync();
    }

    [Fact]
    public async Task TheLimitsOfTheFileSystem_AreErrorsTheGuestSees()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxFileBytes = 1 << 20, MaxTotalBytes = 3 << 20, MaxFiles = 20, MaxDepth = 4 });
        Mount m = await Linux.MountAsync("/mnt/limits", fs);

        ExecResult big = await Linux.ExecAsync("dd if=/dev/zero of=/mnt/limits/big bs=64k count=32");
        Assert.NotEqual(0, big.ExitCode);
        Assert.Contains("File too large", big.Stderr.ToString(), StringComparison.Ordinal);
        Assert.True((await fs.StatAsync("/big")).Size <= 1 << 20);

        ExecResult many = await Linux.ExecAsync("cd /mnt/limits && for i in $(seq 1 40); do echo $i > f$i || exit 1; done");
        Assert.NotEqual(0, many.ExitCode);
        Assert.Contains("No space left on device", many.Stderr.ToString(), StringComparison.Ordinal);

        ExecResult deep = await Linux.ExecAsync("mkdir -p /mnt/limits/a/b/c/d/e");
        Assert.NotEqual(0, deep.ExitCode);
        Assert.Contains("name too long", deep.Stderr.ToString(), StringComparison.Ordinal); // musl: "Filename too long"
        Assert.True(await fs.ExistsAsync("/a/b/c"));
        Assert.False(await fs.ExistsAsync("/a/b/c/d/e"));

        ExecResult name = await Linux.ExecAsync($"touch /mnt/limits/{new string('n', 256)}");
        Assert.Contains("name too long", name.Stderr.ToString(), StringComparison.Ordinal);
        await m.UnmountAsync();
    }

    [Fact]
    public async Task NeitherDotDotNorSymlinks_LeaveTheMountedFileSystem()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/inside", true);
        await fs.WriteFileAsync("/inside/f", "inside\n"u8.ToArray());
        await fs.CreateSymlinkAsync("/inside", "/abs");
        Mount m = await Linux.MountAsync("/mnt/jail/m", fs);
        await Sh("echo guest-only > /tmp/guest-secret");

        // A link's target is resolved by the guest, in the guest: "/inside" is the guest's /inside.
        Assert.Contains("No such file", (await Linux.ExecAsync("cat /mnt/jail/m/abs/f")).Stderr.ToString(), StringComparison.Ordinal);
        // ".." past the mount's root is the guest's own parent directory, not the host's.
        Assert.Equal("m\n", await Sh("ls /mnt/jail/m/.."));
        // A link the guest makes to its own files is a link in the file system, nothing more.
        await Sh("ln -s /tmp/guest-secret /mnt/jail/m/out && ln -s ../../../../etc /mnt/jail/m/inside/up");
        Assert.Equal("/tmp/guest-secret", await fs.ReadSymlinkAsync("/out"));
        await Assert.ThrowsAsync<FileSystemException>(async () => await fs.ReadFileAsync("/out"));
        Assert.Equal("../../../../etc", await fs.ReadSymlinkAsync("/inside/up"));
        // The host's reading of the same link stays in the file system: /inside/../../../../etc is /etc in it.
        await Assert.ThrowsAsync<FileSystemException>(async () => await fs.ReadDirectoryAsync("/inside/up"));
        await m.UnmountAsync();
    }

    [Fact]
    public async Task AHostFolder_IsMountedReadOnlyAndReadWrite_AndCannotBeLeft()
    {
        string top = Directory.CreateTempSubdirectory("cw-mount-").FullName;
        try
        {
            string root = Path.Combine(top, "root");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(top, "secret"), "host secret\n");
            File.WriteAllText(Path.Combine(root, "sub", "file.txt"), "from the host folder\n");
            File.CreateSymbolicLink(Path.Combine(root, "abs-out"), Path.Combine(top, "secret"));
            File.CreateSymbolicLink(Path.Combine(root, "rel-out"), "../secret");

            Mount ro = await Linux.MountAsync("/mnt/host-ro", new RealFileSystem(root), readOnly: true);
            Assert.Equal("from the host folder\n", await Sh("cat /mnt/host-ro/sub/file.txt"));
            Assert.Contains("Read-only file system", (await Linux.ExecAsync("echo x > /mnt/host-ro/new")).Stderr.ToString(), StringComparison.Ordinal);
            // Links out of the folder: the guest resolves them in its own tree, where the host's paths are not.
            foreach (string link in new[] { "abs-out", "rel-out" })
            {
                ExecResult r = await Linux.ExecAsync($"cat /mnt/host-ro/{link}");
                Assert.NotEqual(0, r.ExitCode);
                Assert.DoesNotContain("host secret", r.Stdout.ToString(), StringComparison.Ordinal);
            }
            await ro.UnmountAsync();

            Mount rw = await Linux.MountAsync("/mnt/host-rw", new RealFileSystem(root, RealFileSystemMode.ReadWrite));
            await Sh("cd /mnt/host-rw && echo written > sub/new.txt && echo more >> sub/file.txt && mkdir made && mv sub/new.txt made/ && ln -s new.txt made/link && chmod 700 made");
            Assert.Equal("written\n", File.ReadAllText(Path.Combine(root, "made", "new.txt")));
            Assert.Equal("from the host folder\nmore\n", File.ReadAllText(Path.Combine(root, "sub", "file.txt")));
            Assert.Equal("new.txt", new FileInfo(Path.Combine(root, "made", "link")).LinkTarget);
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(root, "made")));
            // A link that would point out of the folder for the host's other programs is refused.
            ExecResult outLink = await Linux.ExecAsync("ln -s ../secret /mnt/host-rw/escape; ln -s /etc/passwd /mnt/host-rw/escape2");
            Assert.Contains("Permission denied", outLink.Stderr.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(root, "escape")) || new FileInfo(Path.Combine(root, "escape")).LinkTarget is not null);
            // Writing through a link out of the folder lands inside it, or nowhere.
            await Linux.ExecAsync("echo pwned > /mnt/host-rw/abs-out; echo pwned > /mnt/host-rw/rel-out");
            Assert.Equal("host secret\n", File.ReadAllText(Path.Combine(top, "secret")));
            await Sh("rm -r /mnt/host-rw/made");
            Assert.False(Directory.Exists(Path.Combine(root, "made")));
            await rw.UnmountAsync();
        }
        finally
        {
            Directory.Delete(top, true);
        }
    }

    [Fact]
    public async Task OneFileSystem_IsSharedByBashPythonAndTheGuest()
    {
        Bash bash = Bash.CreateBuilder().WithLinux(Linux).Build();
        Mount m = await Linux.MountAsync("/mnt/shared", bash.FileSystem);

        await Sh("mkdir -p /mnt/shared/work && uname -m > /mnt/shared/work/from-linux");
        ExecResult r = await bash.ExecAsync("cat /work/from-linux; echo from-bash > /work/from-bash");
        Assert.Equal("aarch64\n", r.Stdout.ToString());
        Assert.Equal("from-bash\n", await Sh("cat /mnt/shared/work/from-bash"));

        // And within one script: the shell's `linux` command reaches the same tree.
        r = await bash.ExecAsync("echo round > /work/trip; linux sh -c 'tr a-z A-Z < /mnt/shared/work/trip > /mnt/shared/work/trip2'; cat /work/trip2");
        Assert.Equal("ROUND\n", r.Stdout.ToString());
        await m.UnmountAsync();
    }

    [Fact]
    public async Task ALargeFile_MakesTheRoundTripWhole()
    {
        var fs = new InMemoryFileSystem();
        byte[] data = new byte[6 << 20];
        new Random(11).NextBytes(data);
        await fs.WriteFileAsync("/in.bin", data);
        Mount m = await Linux.MountAsync("/mnt/large", fs);

        string sum = Convert.ToHexStringLower(SHA256.HashData(data));
        Assert.Equal(sum, (await Sh("sha256sum /mnt/large/in.bin")).Split(' ')[0]);
        await Sh("cp /mnt/large/in.bin /tmp/copy.bin && cat /tmp/copy.bin > /mnt/large/out.bin && rm /tmp/copy.bin");
        Assert.Equal(data, await fs.ReadFileAsync("/out.bin"));
        await m.UnmountAsync();
    }

    /// <summary>Throughput of a several-MB file each way; run alone (under the bench lock) for numbers that mean anything.</summary>
    [Fact]
    public async Task Throughput_IsReported()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 200 << 20, MaxFileBytes = 100 << 20 });
        const int mb = 16;
        byte[] data = new byte[mb << 20];
        new Random(3).NextBytes(data);
        await fs.WriteFileAsync("/read.bin", data);
        Mount m = await Linux.MountAsync("/mnt/speed", fs);
        await Sh("head -c 1 /mnt/speed/read.bin > /dev/null; dd if=/dev/zero of=/tmp/zero bs=1M count=16 2>/dev/null"); // warm up

        double Rate(TimeSpan t) => mb / t.TotalSeconds;
        var clock = Stopwatch.StartNew();
        await Sh("cat /mnt/speed/read.bin > /dev/null");
        TimeSpan read = clock.Elapsed;
        clock.Restart();
        await Sh("cat /tmp/zero > /mnt/speed/write.bin");
        TimeSpan write = clock.Elapsed;
        clock.Restart();
        await Sh("cat /tmp/zero > /dev/null");
        TimeSpan local = clock.Elapsed;
        output.WriteLine($"9p read {mb} MB: {read.TotalMilliseconds:F0} ms ({Rate(read):F1} MB/s); write: {write.TotalMilliseconds:F0} ms ({Rate(write):F1} MB/s); tmpfs read for scale: {local.TotalMilliseconds:F0} ms");
        Assert.Equal(mb << 20, (await fs.StatAsync("/write.bin")).Size);
        await m.UnmountAsync();
        await Sh("rm /tmp/zero");
    }

    /// <summary>
    /// A mount survives a snapshot and its restore with its open files (mounts.ts): the restore is
    /// given the same file system and serves the saved session on the connection the kernel kept.
    /// </summary>
    [Fact]
    public async Task AMount_SurvivesASnapshotAndItsRestore_WithAnOpenFile()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/kept.txt", "from before\n"u8.ToArray());
        LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(_ => { });

        byte[] encoded;
        string pid;
        await using (LinuxSandbox linux = Builder().WithMount("/mnt/snap", fs).Build())
        {
            await linux.StartAsync();
            // A process holding a file on the mount open for appending, which writes to it when asked (SIGUSR1).
            pid = (await linux.ExecAsync("""
                setsid sh -c 'exec 3>>/mnt/snap/log; echo before >&3; trap "echo after >&3" USR1; while :; do sleep 0.1; done' </dev/null >/dev/null 2>&1 &
                echo $!
                """)).Stdout.ToString().Trim();
            for (int i = 0; i < 50 && !await fs.ExistsAsync("/log"); i++) await Task.Delay(100);
            await linux.ExecAsync("ls /mnt/snap > /dev/null");
            KernelSnapshot snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
            encoded = snap.Encode();
        }
        Assert.Equal("before\n", Text(await fs.ReadFileAsync("/log")));
        KernelSnapshot decoded = KernelSnapshot.Decode(encoded);

        // A restore must be given the mount, read-only as it was.
        Assert.Contains("host file system at /mnt/snap, which this machine is not given",
            (await Assert.ThrowsAsync<SnapshotException>(async () =>
            {
                await using LinuxSandbox bare = Builder().FromSnapshot(decoded).Build();
                await bare.StartAsync();
            })).Message, StringComparison.Ordinal);
        Assert.Contains("host file system at /mnt/snap is not read-only in the snapshot",
            (await Assert.ThrowsAsync<SnapshotException>(async () =>
            {
                await using LinuxSandbox ro = Builder().FromSnapshot(decoded).WithMount("/mnt/snap", fs, readOnly: true).Build();
                await ro.StartAsync();
            })).Message, StringComparison.Ordinal);

        await fs.WriteFileAsync("/changed.txt", "while it was saved\n"u8.ToArray());
        await using LinuxSandbox restored = Builder().FromSnapshot(decoded).WithMount("/mnt/snap", fs).WithMount("/mnt/extra", new InMemoryFileSystem()).Build();
        await restored.StartAsync();
        Assert.True(restored.Kernel!.Restored);
        Assert.True(restored.Mounts["/mnt/snap"].IsMounted);
        Assert.Equal("from before\nwhile it was saved\n", (await restored.ExecAsync("cat /mnt/snap/kept.txt /mnt/snap/changed.txt")).Stdout.ToString());
        Assert.Equal(0, (await restored.ExecAsync("echo restored > /mnt/snap/new.txt")).ExitCode);
        Assert.Equal("restored\n", Text(await fs.ReadFileAsync("/new.txt")));
        // The open file, opened again by path, takes the process's next write.
        await restored.ExecAsync($"kill -USR1 {pid}");
        for (int i = 0; i < 50 && Text(await fs.ReadFileAsync("/log")) != "before\nafter\n"; i++) await Task.Delay(100);
        Assert.Equal("before\nafter\n", Text(await fs.ReadFileAsync("/log")));
        // A mount the snapshot did not have is mounted as at boot.
        Assert.Contains("/mnt/extra", (await restored.ExecAsync("grep kw9p /proc/mounts")).Stdout.ToString(), StringComparison.Ordinal);
        output.WriteLine($"restored mounts: {string.Join(", ", restored.Mounts.Keys)}");
    }

    /// <summary>
    /// A snapshot restores onto a copy of the mounted tree (upstream's <c>inodes: "path"</c>, which
    /// every mount here is): a process whose current directory is on the mount goes on there in the
    /// restored machine, given another file system with the same files, rather than getting ESTALE.
    /// </summary>
    [Fact]
    public async Task AMount_RestoresOntoACopyOfTheTree_WithACurrentDirectoryOnIt()
    {
        var a = new InMemoryFileSystem();
        await a.CreateDirectoryAsync("/sub", false);
        await a.WriteFileAsync("/sub/f.txt", "one\n"u8.ToArray());
        LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(120), MaxOutputBytes = 1 << 20 })
            .WithLog(_ => { });

        KernelSnapshot snap;
        string pid;
        await using (LinuxSandbox linux = Builder().WithMount("/mnt/snap", a).Build())
        {
            await linux.StartAsync();
            // A process in /mnt/snap/sub that lists its current directory into it when asked (SIGUSR1).
            pid = (await linux.ExecAsync("""
                setsid sh -c 'cd /mnt/snap/sub && echo ready > ready; trap "ls . > out 2>&1; echo \$? >> out" USR1; while :; do sleep 0.1; done' </dev/null >/dev/null 2>&1 &
                echo $!
                """)).Stdout.ToString().Trim();
            for (int i = 0; i < 50 && !await a.ExistsAsync("/sub/ready"); i++) await Task.Delay(100);
            Assert.True(await a.ExistsAsync("/sub/ready"));
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }

        // The tree comes back as a copy: another file system, the same paths.
        var b = new InMemoryFileSystem();
        await b.CreateDirectoryAsync("/sub", false);
        await b.WriteFileAsync("/sub/f.txt", await a.ReadFileAsync("/sub/f.txt"));
        await b.WriteFileAsync("/sub/ready", await a.ReadFileAsync("/sub/ready"));
        await using LinuxSandbox restored = Builder().FromSnapshot(KernelSnapshot.Decode(snap.Encode())).WithMount("/mnt/snap", b).Build();
        await restored.StartAsync();
        Assert.True(restored.Kernel!.Restored);
        // Past the guest's 1 s attribute cache, so the kernel asks the copy again.
        await Task.Delay(1500);
        await restored.ExecAsync($"kill -USR1 {pid}");
        for (int i = 0; i < 50 && !(await b.ExistsAsync("/sub/out") && Text(await b.ReadFileAsync("/sub/out")).EndsWith("0\n", StringComparison.Ordinal)); i++)
            await Task.Delay(100);
        Assert.Equal("f.txt\nout\nready\n0\n", Text(await b.ReadFileAsync("/sub/out")));
        Assert.False(await a.ExistsAsync("/sub/out"));
    }
}
