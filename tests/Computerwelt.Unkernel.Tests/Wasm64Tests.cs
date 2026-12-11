using System.Diagnostics;
using System.Text;

namespace Computerwelt.Unkernel.Tests;

/// <summary>Guest memory beyond a managed array's 2 GiB, and beyond a 32-bit memory's 4 GiB.</summary>
public class LargeMemoryTests
{
    static GuestExecOptions Options => new() { Timeout = TimeSpan.FromSeconds(120), ConnectTimeout = TimeSpan.FromSeconds(300) };

    static long MemTotalMiB(string meminfo) =>
        long.Parse(meminfo.Split('\n').First(l => l.StartsWith("MemTotal:", StringComparison.Ordinal))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture) / 1024;

    [Fact]
    public async Task ThreeGiB_OfGuestMemory_TheMappedBackingHoldsIt()
    {
        using var k = new Kernel(new KernelOptions { MemoryMiB = 3072, Log = _ => { } });
        _ = k.BootAsync();
        GuestExecResult r = await k.RunAsync("cat /proc/meminfo; head -c 100000000 /dev/zero > /tmp/big; wc -c < /tmp/big", Options);
        Assert.True(r.ExitCode == 0, r.Stderr);
        Assert.True(MemTotalMiB(r.Stdout) > 2900, r.Stdout);
        Assert.EndsWith("100000000\n", r.Stdout, StringComparison.Ordinal);
        k.Stop();
    }

    /// <summary>
    /// The bundled kernel is the wasm64 one (vmlinux, memory64 and table64): more than 4 GiB of
    /// guest memory, on two CPUs (the SMP kernel from its patch). COMPUTERWELT_UNKERNEL_WASM64
    /// names another wasm64 kernel to run instead: a bundle, or a bare vmlinux with its own
    /// initramfs in COMPUTERWELT_UNKERNEL_WASM64_INITRD and command line in
    /// COMPUTERWELT_UNKERNEL_WASM64_CMDLINE (else the bundled kernel's).
    /// </summary>
    [Fact]
    public async Task TheWasm64Kernel_Boots_WithMoreThan4GiB()
    {
        string? path = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM64");
        KernelModule module = string.IsNullOrEmpty(path) ? KernelModules.Bundled : KernelModule.FromFile(path);
        Assert.True(module.IsMemory64);
        string? initrdPath = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM64_INITRD");
        // A null byte[] would convert to an empty ReadOnlyMemory, not to null: no initrd at all.
        ReadOnlyMemory<byte>? initrd = string.IsNullOrEmpty(initrdPath) ? null : (ReadOnlyMemory<byte>?)File.ReadAllBytes(initrdPath);
        int cpus = module.IsSmp || module.HasSmpPatch ? 2 : 1;
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var k = new Kernel(new KernelOptions
        {
            Module = module,
            Cpus = cpus,
            MemoryMiB = 4608,
            Initrd = initrd ?? module.BundledInitrd ?? KernelModules.Bundled.BundledInitrd,
            Cmdline = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM64_CMDLINE") ?? module.BundledCmdline ?? KernelModules.Bundled.BundledCmdline,
            Log = log.Enqueue,
        });
        _ = k.BootAsync();
        GuestExecResult r;
        try
        {
            r = await k.RunAsync("nproc; cat /proc/meminfo; i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo $i", Options);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException(e.Message + "\n" + string.Join("\n", log), e);
        }
        Assert.True(r.ExitCode == 0, r.Stderr + string.Join("\n", log));
        Assert.StartsWith($"{cpus}\n", r.Stdout, StringComparison.Ordinal);
        Assert.True(MemTotalMiB(r.Stdout) > 4096, r.Stdout);
        Assert.EndsWith("20000\n", r.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, k.Jit.Failed);
        KernelSnapshot snap = await k.SnapshotAsync(new SnapshotOptions { Stop = true });
        Assert.True(snap.Memory64);
        Assert.Equal(cpus, snap.Cpus);
    }

    /// <summary>
    /// A 32-bit kernel (upstream's lowered vmlinux32.wasm, as in its own bundle) still runs when
    /// given (KernelOptions.Module), on one CPU and on two, and is held to 4 GiB of memory.
    /// COMPUTERWELT_UNKERNEL_WASM32 names one: build/build-kernel.sh leaves upstream's bundle in
    /// artifacts/kernel/unkernel32.wasm.
    /// </summary>
    [Fact]
    public async Task A32BitKernel_RunsWhenGiven()
    {
        string? path = Environment.GetEnvironmentVariable("COMPUTERWELT_UNKERNEL_WASM32");
        if (string.IsNullOrEmpty(path)) return;
        KernelModule module = KernelModule.FromFile(path);
        Assert.False(module.IsMemory64);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var big = new Kernel(new KernelOptions { Module = module, MemoryMiB = 4608, Log = _ => { } });
            big.Instantiate(Stopwatch.StartNew());
        });
        foreach (int cpus in (int[])[1, 2])
        {
            using var k = new Kernel(new KernelOptions { Module = module, Cpus = cpus, Log = _ => { } });
            _ = k.BootAsync();
            GuestExecResult r = await k.RunAsync("nproc; seq 1 1000 | md5sum", Options);
            Assert.True(r.ExitCode == 0, r.Stderr);
            Assert.StartsWith($"{cpus}\n", r.Stdout, StringComparison.Ordinal);
            KernelSnapshot snap = await k.SnapshotAsync(new SnapshotOptions { Stop = true });
            Assert.False(snap.Memory64);
        }
    }
}
