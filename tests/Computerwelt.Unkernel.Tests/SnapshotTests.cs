using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Computerwelt.Emulation.Bash;
using Xunit.Abstractions;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A booted machine with a disk, shared by the tests of <see cref="SnapshotTests"/>; it runs on after their snapshots.</summary>
public sealed class SnapshotMachine : IAsyncLifetime
{
    public MemoryDisk Disk { get; } = new(Encoding.ASCII.GetBytes("base-content".PadRight(4096, '.')));

    public LinuxSandbox Linux { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Linux = SnapshotTests.Builder().WithDisk(Disk).Build();
        await Linux.StartAsync();
    }

    public Task DisposeAsync() => Linux.DisposeAsync().AsTask();
}

public class SnapshotTests(SnapshotMachine machine, ITestOutputHelper output) : IClassFixture<SnapshotMachine>
{
    internal static LinuxSandboxBuilder Builder() => LinuxSandbox.CreateBuilder()
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(60), MaxOutputBytes = 1 << 20 })
        .WithLog(_ => { });

    static async Task<string> Sh(LinuxSandbox linux, string script)
    {
        ExecResult r = await linux.ExecAsync(script);
        Assert.True(r.ExitCode == 0, $"`{script}` exited {r.ExitCode}: {r.Stderr}");
        return r.Stdout.ToString();
    }

    /// <summary>A snapshot of the shared machine, which runs on.</summary>
    Task<KernelSnapshot> Snap(SnapshotOptions? options = null) => machine.Linux.SnapshotAsync(options);

    [Fact]
    public async Task SaveAndRestore_KeepsFilesAndALongLivedProcess_ThroughTheEncoding()
    {
        byte[] encoded;
        double savedUptime;
        var boot = Stopwatch.StartNew();
        await using (LinuxSandbox linux = Builder().Build())
        {
            await linux.StartAsync();
            output.WriteLine($"boot to the first exec: {boot.ElapsedMilliseconds} ms");
            await Sh(linux, "echo saved > /tmp/file");
            // A process that keeps a shell variable and prints it when asked (SIGUSR1).
            await Sh(linux, """
                setsid sh -c 'v=$$-alive; trap "echo \$v > /tmp/answer" USR1; while :; do sleep 0.1; done' </dev/null >/dev/null 2>&1 &
                echo $! > /tmp/pid
                """);
            savedUptime = Uptime(await Sh(linux, "cat /proc/uptime"));
            var sw = Stopwatch.StartNew();
            KernelSnapshot snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
            output.WriteLine($"snapshot: {sw.ElapsedMilliseconds} ms; memory {snap.MemoryBytes >> 20} MiB, stored {snap.StoredBytes / 1048576.0:F1} MiB, free {snap.FreeBytes >> 20} MiB");
            Assert.Equal(ExitKind.Stopped, (await linux.Kernel!.Exited).Kind);
            encoded = snap.Encode();
            output.WriteLine($"encoded: {encoded.Length / 1048576.0:F1} MiB");
        }

        var restore = Stopwatch.StartNew();
        KernelSnapshot decoded = KernelSnapshot.Decode(encoded);
        await using LinuxSandbox restored = Builder().FromSnapshot(decoded).Build();
        await restored.StartAsync();
        output.WriteLine($"decode and restore to the first exec: {restore.ElapsedMilliseconds} ms");
        Assert.True(restored.Kernel!.Restored);
        // The compiled blocks are not put back unless asked (restoreCompiledCode).
        Assert.Equal(0, restored.Kernel.Jit.Restored);
        Assert.Equal("saved\n", await Sh(restored, "cat /tmp/file"));
        string pid = (await Sh(restored, "cat /tmp/pid")).Trim();
        Assert.Equal($"{pid}-alive\n", await Sh(restored, $"kill -USR1 {pid}; for i in $(seq 25); do [ -s /tmp/answer ] && break; sleep 0.2; done; cat /tmp/answer"));
        // The guest's clock carried on from the snapshot.
        double uptime = Uptime(await Sh(restored, "cat /proc/uptime"));
        Assert.True(uptime >= savedUptime, $"uptime {uptime} s after a snapshot at {savedUptime} s");
    }

    [Fact]
    public async Task ADetachableTerminal_SurvivesTheRestore_AndIsTakenOverByAttach()
    {
        KernelSnapshot snap;
        string id;
        await using (LinuxSandbox linux = Builder().Build())
        {
            GuestPty sh = await linux.OpenTerminalAsync("sh", [], new GuestPtyOptions { Detachable = true, DetachTimeout = TimeSpan.FromSeconds(60), Columns = 100, Rows = 30 });
            id = sh.SessionId!;
            await sh.WriteAsync("x=kept; echo set-$x\n");
            await ReadUntil(sh, "set-kept\r\n");
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }
        TtySessionSnapshot saved = Assert.Single(snap.Ttys);
        Assert.Equal((id, 100, 30), (saved.Id, saved.Columns, saved.Rows));
        KernelSnapshot decoded = KernelSnapshot.Decode(snap.Encode());
        Assert.Equal(saved, Assert.Single(decoded.Ttys));

        await using LinuxSandbox restored = Builder().FromSnapshot(decoded).Build();
        await using GuestPty again = await restored.AttachTerminalAsync(decoded.Ttys[0]);
        Assert.Equal(saved.Pid, again.Pid);
        await again.WriteAsync("echo $x-after-restore\n");
        await ReadUntil(again, "kept-after-restore\r\n");
    }

    static async Task<string> ReadUntil(GuestPty pty, string text)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var seen = new StringBuilder();
        var buf = new byte[4096];
        while (!seen.ToString().Contains(text, StringComparison.Ordinal))
        {
            int n;
            try
            {
                n = await pty.ReadAsync(buf, cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"no \"{text}\" in: {seen}");
            }
            if (n == 0) throw new EndOfStreamException($"the pty ended before \"{text}\": {seen}");
            seen.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return seen.ToString();
    }

    /// <summary>
    /// Between this host and unkernel's own Node SDK (the same kernel build):
    /// with COMPUTERWELT_UNKERNEL_XHOST set to a directory, restores
    /// <c>node.snap</c> there (a snapshot the Node host encoded, whose guest
    /// wrote /tmp/xhost) and writes <c>dotnet.snap</c> for the Node host to
    /// restore. Without it the test does nothing: it needs Node and the SDK.
    /// </summary>
    [Fact]
    public async Task ASnapshotOfTheNodeHost_RestoresHere_AndOneOfOursIsWrittenForIt()
    {
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_XHOST") is not { Length: > 0 } dir) return;
        byte[] fromNode = await File.ReadAllBytesAsync(Path.Combine(dir, "node.snap"));
        KernelSnapshot snap = KernelSnapshot.Decode(fromNode);
        Assert.Equal(fromNode, snap.Encode());
        await using (LinuxSandbox restored = Builder().FromSnapshot(snap).Build())
        {
            Assert.Equal("from-node\n", await Sh(restored, "cat /tmp/xhost"));
            await Sh(restored, "echo from-dotnet > /tmp/xhost");
            KernelSnapshot ours = await restored.SnapshotAsync(new SnapshotOptions { Stop = true });
            await File.WriteAllBytesAsync(Path.Combine(dir, "dotnet.snap"), ours.Encode());
        }
    }

    [Fact]
    public async Task ARestore_KeepsTheCompiledBlocks_SoAHotLoopIsNotCompiledAgain()
    {
        const string Hot = "i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo $i";
        KernelSnapshot snap;
        await using (LinuxSandbox linux = Builder().Build())
        {
            await linux.StartAsync();
            await Sh(linux, Hot);
            long before = linux.Kernel!.Jit.Compiled;
            Assert.Equal("20000\n", await Sh(linux, Hot));
            output.WriteLine($"the loop again in the machine that ran it: {linux.Kernel.Jit.Compiled - before} compiles");
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }
        Assert.True(snap.JitModules > 0);
        await using LinuxSandbox restored = Builder().FromSnapshot(snap, restoreCompiledCode: true).Build();
        await restored.StartAsync();
        Assert.Equal(snap.JitModules, restored.Kernel!.Jit.Restored);
        long installed = restored.Kernel!.Jit.Compiled;
        Assert.Equal("20000\n", await Sh(restored, Hot));
        long again = restored.Kernel.Jit.Compiled - installed;
        output.WriteLine($"after the restore: {snap.JitModules} modules put back, the loop compiled {again} blocks");
        // kwemu kept its slots: the loop's blocks were compiled before the snapshot.
        Assert.True(again < snap.JitModules / 4, $"{again} compiles after a restore of {snap.JitModules} modules");
    }

    static double Uptime(string procUptime) =>
        double.Parse(procUptime.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Encoding_RoundTripsByteForByte_InUpstreamsFormat()
    {
        KernelSnapshot snap = await Snap();
        byte[] a = snap.Encode();
        Assert.Equal(snap.EncodedLength, a.Length);
        KernelSnapshot back = KernelSnapshot.Decode(a);
        Assert.Equal(a, back.Encode());
        using (var ms = new MemoryStream(a)) Assert.Equal(a, KernelSnapshot.Decode(ms).Encode());

        Assert.Equal("KWSNAP1\n"u8.ToArray(), a[..8]);
        int hlen = (int)BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(8));
        string header = Encoding.UTF8.GetString(a, 12, hlen);
        Assert.StartsWith("{\"version\":1,\"fingerprint\":\"Linux version ", header, StringComparison.Ordinal);
        Assert.Contains("\"cpus\":1,\"memory64\":true,\"memoryBytes\":268435456,", header, StringComparison.Ordinal);
        Assert.Contains("\"disks\":[{\"name\":\"a memory disk\",\"identity\":\"memory ", header, StringComparison.Ordinal);
        Assert.Contains("\"devices\":{\"vsock\":{\"guestCid\":3,\"rxMax\":", header, StringComparison.Ordinal);
        Assert.Equal(snap.Fingerprint, machine.Linux.Kernel!.Fingerprint);
        Assert.Equal(snap.StoredBytes, back.StoredBytes);
        Assert.Equal(snap.MonotonicMs, back.MonotonicMs);
        Assert.Equal(snap.Disks, back.Disks);
        // kwemu's compiled modules, after the memory (a section upstream's decoder skips).
        Assert.True(snap.JitModules > 0, "the booted machine compiled no block");
        Assert.Equal(snap.JitModules, back.JitModules);
        Assert.Contains("\"jitBytes\":", header, StringComparison.Ordinal);
        Assert.False(back.HasDiskContent);
        Assert.Throws<SnapshotException>(() => back.ForkDisks());
        Assert.Throws<SnapshotException>(() => KernelSnapshot.Decode("KWSNAP2\n\0\0\0\0"u8));
    }

    static string Refusal(KernelSnapshot snap, KernelOptions options)
    {
        using var k = new Kernel(options with { Restore = snap, Log = _ => { } });
        try
        {
            _ = k.BootAsync();
        }
        catch (SnapshotException e)
        {
            return e.Message;
        }
        throw new Xunit.Sdk.XunitException("the restore was not refused");
    }

    /// <summary>The snapshot with its header's <paramref name="from"/> replaced by <paramref name="to"/> (as long).</summary>
    static KernelSnapshot Patched(KernelSnapshot snap, string from, string to)
    {
        Assert.Equal(from.Length, to.Length);
        byte[] a = snap.Encode();
        int hlen = (int)BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(8));
        string header = Encoding.UTF8.GetString(a, 12, hlen);
        Assert.Contains(from, header, StringComparison.Ordinal);
        Encoding.UTF8.GetBytes(header.Replace(from, to, StringComparison.Ordinal)).CopyTo(a, 12);
        return KernelSnapshot.Decode(a);
    }

    [Fact]
    public async Task Restore_RefusesAMachineThatDoesNotMatch_WithTheReason()
    {
        KernelSnapshot snap = await Snap();
        IReadOnlyList<IBlockDevice> disks = snap.ForkDisks();

        Assert.Equal("snapshot: disk wda (a memory disk) is not the disk of the snapshot (a memory disk)",
            Refusal(snap, new KernelOptions { Disks = [new MemoryDisk(4096)] }));
        Assert.Equal("snapshot: disk wda (a memory disk) is missing: the snapshot has 1 disk(s), 0 given",
            Refusal(snap, new KernelOptions()));
        Assert.Equal("snapshot: disk wdb was not in the snapshot: it has 1 disk(s), 2 given",
            Refusal(snap, new KernelOptions { Disks = [.. disks, new MemoryDisk(4096)] }));
        Assert.Equal("snapshot: the snapshot has a vsock device, which this machine is not given",
            Refusal(snap, new KernelOptions { Disks = disks, Vsock = false }));
        Assert.Equal("snapshot: the snapshot has 2 CPUs, this machine has 1",
            Refusal(Patched(snap, "\"cpus\":1", "\"cpus\":2"), new KernelOptions { Disks = disks }));
        Assert.StartsWith("snapshot: saved by another kernel build (\"Linux versioN",
            Refusal(Patched(snap, "Linux version", "Linux versioN"), new KernelOptions { Disks = snap.ForkDisks() }), StringComparison.Ordinal);

        // The shared machine's own disk, written after the snapshot (at its end, which the guest does not use).
        machine.Disk.Write(machine.Disk.Size - 512, new byte[512]);
        Assert.Matches(@"^snapshot: disk wda \(a memory disk\) was written after the snapshot \(generation \d+, the snapshot has \d+\)$",
            Refusal(snap, new KernelOptions { Disks = [machine.Disk] }));
        // A fork's disk, once written, is a disk of its own.
        disks[0].Write(0, new byte[512]);
        Assert.Contains("is not the disk of the snapshot", Refusal(snap, new KernelOptions { Disks = disks }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fork_StartsMachinesThatDivergeIndependently()
    {
        await Sh(machine.Linux, "echo parent > /tmp/who");
        var sw = Stopwatch.StartNew();
        LinuxSandbox[] forks = await machine.Linux.ForkAsync(3);
        try
        {
            await Task.WhenAll(forks.Select(f => f.StartAsync()));
            output.WriteLine($"snapshot and 3 forks to their first exec: {sw.ElapsedMilliseconds} ms");
            for (int i = 0; i < forks.Length; i++)
            {
                Assert.Equal("parent\n", await Sh(forks[i], $"cat /tmp/who; echo fork{i} > /tmp/who"));
                // Each fork's disk is its own copy-on-write layer over the snapshot's.
                await Sh(forks[i], $"printf fork{i} | dd of=/dev/wda bs=5 count=1 conv=notrunc 2>/dev/null; sync");
            }
            for (int i = 0; i < forks.Length; i++)
            {
                Assert.Equal($"fork{i}\n", await Sh(forks[i], "cat /tmp/who"));
                Assert.Equal($"fork{i}content", await Sh(forks[i], "dd if=/dev/wda bs=12 count=1 2>/dev/null"));
                Assert.True(forks[i].Kernel!.Restored);
            }
            Assert.Equal("parent\n", await Sh(machine.Linux, "cat /tmp/who"));
            Assert.Equal("base-content"u8.ToArray(), Read(machine.Disk, 0, 12));
        }
        finally
        {
            foreach (LinuxSandbox f in forks) await f.DisposeAsync();
        }
    }

    /// <summary>
    /// Machines of one snapshot start with one random state between them: the kernel reseeds when it
    /// resumes (random-let-arch-wasm-reseed-when-it-resumes-a-snapshot.patch), so what each then reads is its own.
    /// </summary>
    [Fact]
    public async Task MachinesOfOneSnapshot_HaveRandomNumbersOfTheirOwn()
    {
        const string script = "head -c 32 /dev/urandom | od -An -v -tx1 | tr -d ' \\n'; echo; cat /proc/sys/kernel/random/uuid";
        await Sh(machine.Linux, script); // the saved state is one that was read from
        KernelSnapshot snap = await Snap();
        var seen = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            await using LinuxSandbox m = Builder().FromSnapshot(snap).Build();
            seen.AddRange((await Sh(m, script)).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        seen.AddRange((await Sh(machine.Linux, script)).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        output.WriteLine(string.Join("\n", seen));
        Assert.Equal(6, seen.Count);
        Assert.All(seen.Where((_, i) => i % 2 == 0), hex => Assert.Matches("^[0-9a-f]{64}$", hex));
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    static byte[] Read(IBlockDevice d, long offset, int n)
    {
        byte[] b = new byte[n];
        d.Read(offset, b);
        return b;
    }

    [Fact]
    public async Task AFailedCommit_KeepsTheMachineRunning()
    {
        SnapshotCommitException failed = await Assert.ThrowsAsync<SnapshotCommitException>(() => Snap(new SnapshotOptions
        {
            Commit = (_, _) => throw new IOException("disk full"),
        }));
        Assert.Equal("snapshot: not committed (disk full); the kernel runs on", failed.Message);
        Assert.False(failed.TimedOut);
        Assert.Equal("up\n", await Sh(machine.Linux, "echo up"));

        bool cancelled = false;
        SnapshotCommitException late = await Assert.ThrowsAsync<SnapshotCommitException>(() => Snap(new SnapshotOptions
        {
            CommitTimeout = TimeSpan.FromMilliseconds(200),
            Commit = async (_, ct) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }
            },
        }));
        Assert.True(late.TimedOut);
        Assert.Contains("the commit did not finish within 200 ms", late.Message, StringComparison.Ordinal);
        Assert.Equal("up\n", await Sh(machine.Linux, "echo up"));
        for (int i = 0; i < 50 && !cancelled; i++) await Task.Delay(10);
        Assert.True(cancelled);

        // A hold that lets it go on.
        KernelSnapshot? held = null;
        KernelSnapshot snap = await Snap(new SnapshotOptions
        {
            Commit = (_, _) => Task.CompletedTask,
            Hold = (s, _) =>
            {
                held = s;
                return Task.FromResult(SnapshotHoldDecision.Continue);
            },
        });
        Assert.Same(snap, held);
        Assert.Equal("up\n", await Sh(machine.Linux, "echo up"));
        Assert.Null(machine.Linux.Kernel!.Result);
    }

    [Fact]
    public async Task ACommit_StopsTheMachineOnlyOnceStored_AndItResumesWithItsOwnDisk()
    {
        var disk = new MemoryDisk(1 << 20);
        byte[]? stored = null;
        await using (LinuxSandbox linux = Builder().WithDisk(disk).Build())
        {
            await Sh(linux, "printf committed | dd of=/dev/wda conv=notrunc 2>/dev/null; sync; echo mem > /tmp/m");
            await linux.SnapshotAsync(new SnapshotOptions
            {
                Commit = async (s, ct) =>
                {
                    await Task.Yield();
                    Assert.Null(linux.Kernel!.Result); // still at its consistent point
                    stored = s.Encode();
                },
            });
            ExitResult exit = await linux.Kernel!.Exited;
            Assert.Equal(ExitKind.Stopped, exit.Kind);
            Assert.Equal("stopped after a snapshot", exit.Reason);
        }
        Assert.NotNull(stored);
        // A decoded snapshot has no disk content: give it the machine's own disk, unchanged since.
        await using LinuxSandbox restored = Builder().FromSnapshot(KernelSnapshot.Decode(stored)).WithDisk(disk).Build();
        Assert.Equal("mem\ncommitted", await Sh(restored, "cat /tmp/m; dd if=/dev/wda bs=9 count=1 2>/dev/null"));
    }

    [Fact]
    public async Task ASnapshot_IsRefusedWhenItCannotBeTaken()
    {
        Task<KernelSnapshot> first = machine.Linux.SnapshotAsync();
        Task<KernelSnapshot> second = machine.Linux.SnapshotAsync();
        Assert.Equal("snapshot: one is in progress", (await Assert.ThrowsAsync<SnapshotException>(() => second)).Message);
        try
        {
            await first;
        }
        catch (SnapshotException e) when (e.InFlight)
        {
        }

        using var never = new Kernel(new KernelOptions { Log = _ => { } });
        Assert.Equal("snapshot: the kernel is not running", (await Assert.ThrowsAsync<SnapshotException>(() => never.SnapshotAsync())).Message);

        await using LinuxSandbox writable = Builder().WithDisk(new OpaqueDisk()).Build();
        Assert.Equal("snapshot: disk wda: it does not support snapshots",
            (await Assert.ThrowsAsync<SnapshotException>(() => writable.SnapshotAsync())).Message);
    }

    /// <summary>A disk that knows nothing of snapshots.</summary>
    sealed class OpaqueDisk : IBlockDevice
    {
        readonly MemoryDisk _d = new(1 << 20);

        public long Size => _d.Size;

        public bool ReadOnly => false;

        public void Read(long offset, Span<byte> destination) => _d.Read(offset, destination);

        public void Write(long offset, ReadOnlySpan<byte> source) => _d.Write(offset, source);

        public void Flush()
        {
        }
    }
}

/// <summary>The parts of snapshots that need no kernel.</summary>
public class SnapshotPartsTests
{
    [Fact]
    public void Capture_LeavesOutFreePages_AndZeroChunks()
    {
        static GuestMemory NewMemory() => new(new Wacs.Core.Runtime.Types.MemoryInstance(
            new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, 4, 4))));
        GuestMemory guest = NewMemory();
        Span<byte> mem = guest.Span(0, 4 * 65536);
        mem[10] = 1;                    // chunk 0, page 0: used
        mem[65536 + 4096 * 3] = 2;      // chunk 1, page 3: free
        mem[2 * 65536 + 4096 * 5] = 3;  // chunk 2, page 5: used, page 6 free
        mem[2 * 65536 + 4096 * 6] = 4;
        byte[] free = new byte[8];      // 64 pages
        free[2] = 0xff; free[3] = 0xff; // chunk 1 wholly free
        free[4] = 1 << 6;               // page 38 = chunk 2, page 6
        SnapshotMemory s = SnapshotMemory.Capture(guest, free, 64, out long freeBytes);
        Assert.Equal(17 * 4096, freeBytes);
        Assert.Equal(2, s.UsedChunks);
        Assert.True(s.IsUsed(0));
        Assert.False(s.IsUsed(1));
        Assert.Equal(3, s.ChunkSpan(2)[4096 * 5]);
        Assert.Equal(0, s.ChunkSpan(2)[4096 * 6]);

        GuestMemory restored = NewMemory();
        Span<byte> dst = restored.Span(0, 4 * 65536);
        dst.Fill(9);
        s.RestoreInto(restored, 3 * 65536);
        Assert.Equal(1, dst[10]);
        Assert.Equal(0, dst[65536 + 4096 * 3]);
        Assert.Equal(0, dst[2 * 65536 + 4096 * 6]);
        Assert.Equal(9, dst[3 * 65536]); // above the instance's used end: left as it is
    }

    [Fact]
    public void SnapshotMemory_IsAnEphemeralFileWithNoName_GoneWithTheSnapshot()
    {
        if (OperatingSystem.IsWindows()) return;
        string dir = Wacs.Core.Runtime.Types.MappedMemory.ScratchDirectory;
        string file = MakeAndDropSnapshot(dir);
        Assert.Empty(Directory.GetFiles(dir, "*.snapshot"));
        SmpModuleTests.AssertReleased(file);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static string MakeAndDropSnapshot(string dir)
    {
        var snapshot = new SnapshotMemory(4 * 65536);
        snapshot.Set(2, Enumerable.Repeat((byte)5, 65536).ToArray());
        Assert.Empty(Directory.GetFiles(dir, "*.snapshot"));
        Assert.Equal(5, snapshot.ChunkSpan(2)[100]);
        Assert.Equal(0, snapshot.ChunkSpan(1)[100]);
        using var fork = snapshot.Region.CopyOnWrite();
        // This snapshot's own mapping: other tests' snapshots, in this process too, are held as long as they like.
        string at = snapshot.Region.Address.ToString("x") + "-";
        string line = File.ReadLines("/proc/self/maps").First(l => l.StartsWith(at, StringComparison.Ordinal));
        Assert.Contains(Path.GetFullPath(dir), line);
        Assert.EndsWith(".snapshot (deleted)", line);
        return line[line.IndexOf('/')..^" (deleted)".Length];
    }

    [Fact]
    public void ATemplate_ForksCopyOnWrite()
    {
        var mem = new SnapshotMemory(4 * 65536);
        byte[] chunk = new byte[65536];
        chunk[7] = 7;
        mem.Set(1, chunk);
        // The snapshot's own region is the template: never written once made.
        var template = mem.Region;
        using var a = template.CopyOnWrite();
        using var b = template.CopyOnWrite();
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, 4, 4));
        var ga = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type, a));
        var gb = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type, b));
        Assert.Equal(7, ga.Span(65536 + 7, 1)[0]);
        ga.Span(65536 + 7, 1)[0] = 8;
        gb.SetU32(0, 0xdeadbeef);
        Assert.Equal(8, ga.Span(65536 + 7, 1)[0]);
        Assert.Equal(7, gb.Span(65536 + 7, 1)[0]);
        Assert.Equal(0u, ga.U32(0));
        Assert.Equal(7, System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref template.Base, 4 * 65536)[65536 + 7]);
        Assert.Throws<ArgumentOutOfRangeException>(() => ga.Span(4 * 65536 - 2, 4));
    }

    [Fact]
    public void ACowDisk_KeepsItsSealedContent_AndCountsGenerations()
    {
        var cow = new CowDisk(new MemoryDisk(new byte[8192], readOnly: true));
        cow.Write(0, "one!"u8);
        DiskSnapshotSeal seal = cow.SnapshotSeal();
        Assert.Equal(1, seal.State.Gen);
        cow.Write(0, "two!"u8);
        Assert.Equal(2, cow.SnapshotState().Gen);
        Assert.Equal(seal.State.Identity, cow.SnapshotState().Identity);
        byte[] b = new byte[4];
        seal.Content!.Read(0, b);
        Assert.Equal("one!"u8.ToArray(), b);
        Assert.True(seal.Content.ReadOnly);

        var mem = new MemoryDisk(4096);
        mem.Write(0, "aaaa"u8);
        DiskSnapshotSeal ms = mem.SnapshotSeal();
        mem.Write(0, "bbbb"u8);
        ms.Content!.Read(0, b);
        Assert.Equal("aaaa"u8.ToArray(), b);
    }

    [Fact]
    public void DiskMismatch_SaysWhyAStampDiffers()
    {
        var saved = new DiskSnapshotState("img", "file-ro size=512", 0, "size=512 mtime=1");
        var disk = new StateDisk(saved with { Stamp = "size=512 mtime=2" });
        Assert.Equal("disk wda (img) was changed by another program after the snapshot (size=512 mtime=1, now size=512 mtime=2)",
            SnapshotChecks.DiskMismatch([saved], [disk]));
        Assert.Null(SnapshotChecks.DiskMismatch([saved], [new StateDisk(saved)]));
    }

    sealed class StateDisk(DiskSnapshotState state) : ISnapshotDisk
    {
        public long Size => 512;

        public bool ReadOnly => true;

        public void Read(long offset, Span<byte> destination) => destination.Clear();

        public void Write(long offset, ReadOnlySpan<byte> source)
        {
        }

        public void Flush()
        {
        }

        public DiskSnapshotState SnapshotState() => state;

        public DiskSnapshotSeal SnapshotSeal() => new(state, this);
    }
}
