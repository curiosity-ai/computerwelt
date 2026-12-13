using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// Containers on a booted kernel, from an image pulled from Docker Hub: they need the network,
/// so they run only with <c>COMPUTERWELT_CONTAINER_TESTS=1</c> (an <c>HTTPS_PROXY</c> is honoured,
/// and <c>COMPUTERWELT_TEST_CA</c> names a PEM file the guest should trust as well).
/// </summary>
public class ContainerTests
{
    static bool Enabled => Environment.GetEnvironmentVariable("COMPUTERWELT_CONTAINER_TESTS") == "1";

    static ContainerBuilder Alpine()
    {
        ContainerBuilder b = Container.Create("alpine:3.22");
        if (Environment.GetEnvironmentVariable("COMPUTERWELT_TEST_CA") is { Length: > 0 } ca) b.WithTrustedCertificates(File.ReadAllText(ca));
        return b;
    }

    [Fact]
    public void Memory_and_cpus_are_checked_when_given()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Container.Create("alpine:3.22").WithMemory(64));
        Assert.Throws<ArgumentOutOfRangeException>(() => Container.Create("alpine:3.22").WithCpus(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Container.Create("alpine:3.22").WithCpus(17));
        Container.Create("alpine:3.22").WithMemory(96).WithCpus(2);
    }

    [Fact]
    public async Task A_container_with_two_cpus_sees_two()
    {
        if (!Enabled) return;
        await using Container c = await Alpine().WithCpus(2).StartAsync();
        ExecResult r = await c.ExecAsync("nproc");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("2", r.Stdout.ToString().Trim());
    }

    [Fact]
    public async Task Runs_a_command_in_the_image_with_its_own_pid_namespace()
    {
        if (!Enabled) return;
        await using Container c = await Alpine().WithEnvironmentVariable("GREETING", "hello").StartAsync();
        ExecResult r = await c.ExecAsync("echo $GREETING; . /etc/os-release; echo $ID; hostname; ps -o pid= | head -1 | tr -d ' '");
        Assert.Equal(0, r.ExitCode);
        string[] lines = r.Stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("hello", lines[0]);
        Assert.Equal("alpine", lines[1]);
        Assert.Equal(c.Hostname, lines[2]);
        Assert.Equal("1", lines[3]);
        Assert.Equal(127, (await c.ExecAsync("no-such-command")).ExitCode);
    }

    [Fact]
    public async Task Writes_go_to_the_container_and_volumes_reach_the_host()
    {
        if (!Enabled) return;
        var volume = new InMemoryFileSystem();
        await using Container c = await Alpine().WithVolume("/data", volume).StartAsync();
        ExecResult r = await c.ExecAsync("echo changed > /etc/motd && echo out > /data/f && cat /etc/motd");
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("changed\n", r.Stdout.ToString());
        Assert.Equal("out\n", Encoding.UTF8.GetString(await volume.ReadFileAsync(VPath.Parse("/f"))));
    }

    [Fact]
    public async Task Runs_as_the_user_it_is_told()
    {
        if (!Enabled) return;
        await using Container c = await Alpine().WithUser("nobody").StartAsync();
        Assert.Equal("65534\n", (await c.ExecAsync("id -u")).Stdout.ToString());
        Assert.Equal("0\n", (await c.ExecAsync("id -u", new ContainerExecOptions { User = "root" })).Stdout.ToString());
    }

    [Fact]
    public async Task A_snapshot_resumes_with_its_writable_layer_and_volumes()
    {
        if (!Enabled) return;
        var volume = new InMemoryFileSystem();
        ContainerSnapshot snap;
        string id;
        await using (Container c = await Alpine().WithVolume("/data", volume).WithEnvironmentVariable("MODE", "saved").StartAsync())
        {
            Assert.Equal(0, (await c.ExecAsync("echo kept > /etc/motd && echo out > /data/f")).ExitCode);
            id = c.Id;
            snap = await c.SnapshotAsync();
        }
        using var encoded = new MemoryStream();
        snap.Encode(encoded);
        encoded.Position = 0;
        ContainerSnapshot decoded = ContainerSnapshot.Decode(encoded);
        Assert.Equal(id, decoded.Id);
        Assert.Equal(["/data"], decoded.VolumePaths);
        for (int i = 0; i < 2; i++)
        {
            await using Container r = await Alpine().WithVolume("/data", volume).FromSnapshot(decoded).StartAsync();
            Assert.Equal(id, r.Id);
            ExecResult x = await r.ExecAsync("cat /etc/motd /data/f; echo $MODE; ps -o pid= | head -1 | tr -d ' '");
            Assert.Equal(0, x.ExitCode);
            Assert.Equal("kept\nout\nsaved\n1\n", x.Stdout.ToString());
            Assert.Equal(0, (await r.ExecAsync("echo changed > /etc/motd")).ExitCode);
        }
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using Container bad = await Alpine().FromSnapshot(decoded).StartAsync();
        });
    }

    [Fact]
    public async Task Its_system_monitor_sees_the_containers_file_systems_and_processes()
    {
        if (!Enabled) return;
        await using Container c = await Alpine().WithVolume("/repo", new InMemoryFileSystem()).StartAsync();
        SystemSample s = await c.CreateSystemMonitor().SampleAsync();
        Assert.Contains(s.Disk.FileSystems, f => f.MountPoint == "/");
        Assert.Contains(s.Disk.FileSystems, f => f.MountPoint == "/repo");
        Assert.DoesNotContain(s.Disk.FileSystems, f => f.MountPoint.StartsWith("/cw/", StringComparison.Ordinal));
        Assert.Contains(s.Processes, p => p.Pid == 1);
    }
}
