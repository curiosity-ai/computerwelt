using Wacs.Core.Runtime.Types;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// KernelOptions.HugePages: the guest's memory in private anonymous memory with transparent huge
/// pages asked for. The region behaves as a file-backed one does (zeroed, kept mapped while in use),
/// has no copy-on-write views, and a machine booted or restored on it runs as one on a file does.
/// </summary>
public class HugePagesTests
{
    [Fact]
    public void An_anonymous_region_is_zeroed_writable_and_stays_mapped_while_used()
    {
        MappedMemory m = MappedMemory.CreateAnonymous(4 << 20, hugePages: true);
        Assert.True(m.IsAnonymous || !OperatingSystem.IsLinux());
        Span<byte> span = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref m.Base, 4 << 20);
        Assert.True(span.IndexOfAnyExcept((byte)0) < 0);
        span[(3 << 20) + 5] = 42;
        Assert.True(m.AddUser());
        m.Dispose();
        // Disposed with a user: still mapped until the user is gone.
        Assert.Equal(42, span[(3 << 20) + 5]);
        m.RemoveUser();
        Assert.False(m.AddUser());
        if (OperatingSystem.IsLinux())
            Assert.Throws<InvalidOperationException>(() => MappedMemory.CreateAnonymous(1 << 20, hugePages: false).CopyOnWrite());
    }

    [Fact]
    public async Task A_machine_on_huge_pages_boots_snapshots_and_restores_on_them()
    {
        static async Task<string> Sh(LinuxSandbox linux, string script)
        {
            ExecResult r = await linux.ExecAsync(script);
            Assert.True(r.ExitCode == 0, $"`{script}` exited {r.ExitCode}: {r.Stderr}");
            return r.Stdout.ToString();
        }

        KernelSnapshot snap;
        await using (LinuxSandbox linux = SnapshotTests.Builder().WithHugePages().Build())
        {
            await linux.StartAsync();
            Assert.Equal(OperatingSystem.IsLinux(), linux.Kernel!.Mapping!.IsAnonymous);
            await Sh(linux, "echo kept > /tmp/file");
            snap = await linux.SnapshotAsync(new SnapshotOptions { Stop = true });
        }
        await using (LinuxSandbox restored = SnapshotTests.Builder().WithHugePages().FromSnapshot(snap).Build())
        {
            await restored.StartAsync();
            Assert.Equal(OperatingSystem.IsLinux(), restored.Kernel!.Mapping!.IsAnonymous);
            Assert.Equal("kept\n", await Sh(restored, "cat /tmp/file; echo more >> /tmp/file"));
        }
        // The snapshot's own memory was not written by the restore that copied it.
        await using LinuxSandbox again = SnapshotTests.Builder().FromSnapshot(snap).Build();
        await again.StartAsync();
        Assert.Equal("kept\n", await Sh(again, "cat /tmp/file"));
    }
}
