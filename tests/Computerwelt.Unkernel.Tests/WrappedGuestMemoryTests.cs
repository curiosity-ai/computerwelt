using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;

namespace Computerwelt.Unkernel.Tests;

/// <summary>GuestMemoryAccess.Wrapped end to end: a machine whose compiled guest code wraps its accesses boots, runs, snapshots and restores.</summary>
public class WrappedGuestMemoryTests
{
    // Enough of a loop that kwemu compiles its blocks (the code the option changes).
    const string Work = "i=0; s=0; while [ $i -lt 20000 ]; do s=$((s + i * 3)); i=$((i + 1)); done; echo $s";

    [Fact]
    public async Task A_wrapped_machine_runs_snapshots_and_restores()
    {
        KernelSnapshot snap;
        await using (LinuxSandbox first = LinuxSandbox.CreateBuilder().WithMemoryAccess(GuestMemoryAccess.Wrapped).Build())
        {
            ExecResult r = await first.ExecAsync(Work + "; echo kept > /tmp/k");
            Assert.Equal("599970000\n", r.Stdout.ToString());
            Assert.True(first.Kernel!.Jit.Compiled > 0, "no block was compiled");
            snap = await first.SnapshotAsync();
        }
        await using (LinuxSandbox wrapped = LinuxSandbox.CreateBuilder().FromSnapshot(snap).WithMemoryAccess(GuestMemoryAccess.Wrapped).Build())
        {
            Assert.Equal("kept\n599970000\n", (await wrapped.ExecAsync("cat /tmp/k; " + Work)).Stdout.ToString());
        }
        // The same snapshot restored checked: its own cache of compiled blocks, not the wrapped one's.
        await using LinuxSandbox checkedMachine = LinuxSandbox.CreateBuilder().FromSnapshot(snap).Build();
        Assert.Equal("kept\n599970000\n", (await checkedMachine.ExecAsync("cat /tmp/k; " + Work)).Stdout.ToString());
    }

    /// <summary>
    /// The wrap mask reaches the next power of two, all of it allocated on disk up front: a memory
    /// of another size is refused rather than paying for up to twice itself.
    /// </summary>
    [Fact]
    public void A_memory_that_is_not_a_power_of_two_is_refused()
    {
        using var k = new Kernel(new KernelOptions { MemoryMiB = 384, MemoryAccess = GuestMemoryAccess.Wrapped, Log = _ => { } });
        var e = Assert.Throws<ArgumentException>(() => k.Instantiate(System.Diagnostics.Stopwatch.StartNew()));
        Assert.Contains("power-of-two", e.Message, StringComparison.Ordinal);
    }
}
