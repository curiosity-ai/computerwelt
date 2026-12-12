using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.Tests;

public class SystemMonitorParseTests
{
    static string Reading(long user, long idle, long cpu0Idle, long ctxt, long shTicks) => $"""
        cpu  {user} 0 0 {idle} 10 0 0 0 0 0
        cpu0 {user / 2} 0 0 {cpu0Idle} 5 0 0 0 0 0
        cpu1 {user / 2} 0 0 {idle - cpu0Idle} 5 0 0 0 0 0
        intr 1 2 3
        ctxt {ctxt}
        procs_running 1
        @@mem
        MemTotal:        2048000 kB
        MemFree:          500000 kB
        MemAvailable:    1500000 kB
        Buffers:           10000 kB
        Cached:           200000 kB
        SReclaimable:      40000 kB
        SwapTotal:             0 kB
        SwapFree:              0 kB
        @@load
        0.50 0.25 0.10 2/45 321
        @@df
        Filesystem           1024-blocks    Used Available Capacity Mounted on
        overlay                  1000000  250000    750000  25% /
        proc                           0       0         0   0% /proc
        /dev/wdb                 2000000  100000   1900000   5% /data
        @@ps
        1 (init) S 0 1 1 0 -1 4194560 100 0 0 0 5 3 0 0 20 0 1 0 1 1000000 100 18446744073709551615
        42 (my (odd) sh) R 1 42 42 0 -1 4194560 100 0 0 0 {shTicks} 0 0 0 20 0 1 0 1 1000000 300 18446744073709551615
        """;

    [Fact]
    public void Parse_ReadsMemoryLoadTasksAndFileSystems()
    {
        GuestReading g = GuestReading.Parse(Reading(100, 1000, 400, 5000, 10));
        MemorySample m = g.Memory();
        Assert.Equal(2048000L * 1024, m.Total);
        Assert.Equal(500000L * 1024, m.Free);
        Assert.Equal(250000L * 1024, m.Cache);
        Assert.Equal(200000L * 1024, m.PageCache);
        Assert.Equal((2048000L - 500000 - 250000) * 1024, m.Used);
        Assert.Equal(1500000L * 1024, m.Available);

        CpuSample c = g.Cpu(null, 0);
        Assert.Equal(0.5, c.Load1);
        Assert.Equal(0.1, c.Load15);
        Assert.Equal(2, c.TasksRunning);
        Assert.Equal(45, c.Tasks);
        Assert.Equal(2, c.PerCpuBusyPercent.Count);
        Assert.Equal(0, c.BusyPercent);

        Assert.Equal(["/", "/data"], g.FileSystems.Select(f => f.MountPoint));
        Assert.Equal(250000L * 1024, g.FileSystems[0].Used);

        IReadOnlyList<ProcessSample> ps = g.Processes(null);
        Assert.Equal(2, ps.Count);
        ProcessSample sh = ps.Single(p => p.Pid == 42);
        Assert.Equal("my (odd) sh", sh.Name);
        Assert.Equal('R', sh.State);
        Assert.Equal(300 * 4096, sh.ResidentBytes);
    }

    [Fact]
    public void Rates_AreTheDifferenceBetweenTwoReadings()
    {
        GuestReading before = GuestReading.Parse(Reading(100, 1000, 400, 5000, 10));
        // 200 jiffies passed over two CPUs: 100 busy (user), 100 idle; cpu0 had 40 of the idle.
        GuestReading after = GuestReading.Parse(Reading(200, 1100, 440, 5400, 60));

        CpuSample c = after.Cpu(before, 2.0);
        Assert.Equal(50, c.BusyPercent, 3);
        Assert.Equal(200, c.SwitchesPerSecond, 3);
        // cpu0: 50 busy + 40 idle (iowait unchanged) -> 55.6%; cpu1: 50 busy + 60 idle -> 45.5%.
        Assert.Equal(50.0 / 90 * 100, c.PerCpuBusyPercent[0], 3);
        Assert.Equal(50.0 / 110 * 100, c.PerCpuBusyPercent[1], 3);

        // sh used 50 jiffies of the 100 one CPU had: half a CPU.
        ProcessSample sh = after.Processes(before)[0];
        Assert.Equal(42, sh.Pid);
        Assert.Equal(50, sh.CpuPercent, 3);
    }
}

public class SystemMonitorTests(BootedSandbox fixture) : IClassFixture<BootedSandbox>
{
    [Fact]
    public async Task TwoSamples_DescribeTheRunningMachine()
    {
        var monitor = new SystemMonitor(fixture.Linux);
        SystemSample first = await monitor.SampleAsync();
        Assert.Equal(TimeSpan.Zero, first.Interval);
        Assert.True(first.Memory.Total > 64 << 20, $"MemTotal {first.Memory.Total}");
        Assert.True(first.Memory.Used > 0);
        Assert.True(first.Cpu.Tasks > 0);
        Assert.Contains(first.Processes, p => p.Pid == 1);
        Assert.Contains(first.Disk.FileSystems, f => f.MountPoint == "/tmp"); // the base root is an initramfs, which df sizes at 0
        Assert.Equal(1, first.Emulator.Cpus);
        Assert.False(string.IsNullOrEmpty(first.Emulator.RunsOn));

        ExecResult busy = await fixture.Linux.ExecAsync("i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; dd if=/dev/zero of=/tmp/monitor bs=64k count=16 2>/dev/null; rm -f /tmp/monitor");
        Assert.Equal(0, busy.ExitCode);

        SystemSample second = await monitor.SampleAsync();
        Assert.True(second.Interval > TimeSpan.Zero);
        Assert.True(second.Cpu.BusyPercent > 0, $"busy {second.Cpu.BusyPercent}");
        Assert.Single(second.Cpu.PerCpuBusyPercent);
        Assert.True(second.Cpu.SwitchesPerSecond > 0);
        Assert.True(second.Emulator.TaskSwitchesPerSecond > 0);
        Assert.InRange(second.Emulator.IdlePercent, 0, 100);
        Assert.Null(second.Network);
    }
}
