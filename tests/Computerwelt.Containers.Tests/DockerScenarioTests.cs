using Computerwelt.Containers.Docker;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// <c>docker</c> in a shell, starting real containers from an image pulled from Docker Hub: they need
/// the network, so they run only with <c>COMPUTERWELT_CONTAINER_TESTS=1</c>.
/// </summary>
public class DockerScenarioTests
{
    static bool Enabled => Environment.GetEnvironmentVariable("COMPUTERWELT_CONTAINER_TESTS") == "1";

    const string Image = "alpine:3.22";

    static (Bash Bash, DockerHost Host) Shell(int maxContainers = 2, TimeSpan? timeout = null)
    {
        DockerHost host = new(new DockerOptions { AllowedImages = ["alpine:*"], MaxContainers = maxContainers, MemoryMiB = 512 });
        Bash bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { Timeout = timeout ?? TimeSpan.FromMinutes(3) })
            .WithDocker(host)
            .Build();
        return (bash, host);
    }

    [Fact]
    public async Task Run_shares_the_shell_s_files_through_a_volume()
    {
        if (!Enabled) return;
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync($"""
            mkdir -p /work && cd /work
            echo 'hello from bash' > in.txt
            docker run --rm -v .:/src -w /src -e WHO=container {Image} sh -c 'cat in.txt; echo "written by $WHO" > out.txt; mkdir -p d && echo x > d/f'
            echo "rc=$?"
            cat /work/out.txt /work/d/f
            docker ps -aq | wc -l
            """);
        Assert.Equal("hello from bash\nrc=0\nwritten by container\nx\n0\n", r.Stdout.ToString());
        Assert.Empty(host.Containers);
    }

    [Fact]
    public async Task Run_reports_the_program_s_exit_code_and_stdin()
    {
        if (!Enabled) return;
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync($"""
            docker run --rm {Image} sh -c 'echo out; echo err >&2; exit 3'; echo "rc=$?"
            docker run --rm {Image} no-such-program 2>/dev/null; echo "rc=$?"
            echo piped | docker run --rm -i {Image} cat
            docker run --name kept {Image} echo remembered >/dev/null
            docker logs kept; docker wait kept; docker rm kept
            """);
        Assert.Equal("out\nrc=3\nrc=127\npiped\nremembered\n0\nkept\n", r.Stdout.ToString());
        Assert.Contains("err", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Containers);
    }

    [Fact]
    public async Task A_detached_container_takes_exec_cp_logs_stop_and_rm()
    {
        if (!Enabled) return;
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync($$"""
            id=$(docker run -d --name svc {{Image}} sh -c 'echo started; trap "echo bye; exit 0" TERM; while :; do sleep 1; done')
            echo "${#id}"
            [ "$(docker ps -q)" = "${id:0:12}" ] && echo listed
            docker exec svc cat /etc/alpine-release | cut -d. -f1-2
            docker exec -e X=1 -w /tmp svc sh -c 'echo $X $(pwd)'
            echo payload > /p.txt
            docker cp /p.txt svc:/root/p.txt
            docker exec svc sh -c 'tr a-z A-Z < /root/p.txt > /root/q.txt'
            docker cp svc:/root/q.txt /q.txt && cat /q.txt
            for i in 1 2 3 4 5 6 7 8 9 10; do docker logs svc | grep -q started && break; sleep 1; done
            docker logs svc
            docker stop -t 20 svc
            docker wait svc
            docker ps -q | wc -l
            docker exec svc true 2>/dev/null; echo "exec after stop: $?"
            docker rm svc
            """);
        Assert.Equal("64\nlisted\n3.22\n1 /tmp\nPAYLOAD\nstarted\nsvc\n0\n0\nexec after stop: 1\nsvc\n", r.Stdout.ToString().Replace("started\nbye\n", "started\n", StringComparison.Ordinal));
        Assert.Empty(host.Containers);
    }

    [Fact]
    public async Task The_host_s_container_cap_is_enforced()
    {
        if (!Enabled) return;
        (Bash bash, DockerHost host) = Shell(maxContainers: 1);
        await using var _ = host;
        ExecResult r = await bash.ExecAsync($"""
            docker run -d --name one {Image} sleep 300 > /dev/null
            docker run --rm {Image} true; echo "rc=$?"
            docker rm -f one
            docker run --rm {Image} echo room again
            """);
        Assert.Equal("rc=125\none\nroom again\n", r.Stdout.ToString());
        Assert.Contains("at most 1 container", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_container_counts_against_the_shell_s_timeout()
    {
        if (!Enabled) return;
        (Bash bash, DockerHost host) = Shell(timeout: TimeSpan.FromSeconds(25));
        await using var _ = host;
        ExecResult? r = null;
        Exception? error = null;
        try
        {
            r = await bash.ExecAsync($"docker run --name slow {Image} sleep 600; echo not-reached");
        }
        catch (ShellException e)
        {
            error = e;
        }
        if (error is null)
        {
            Assert.DoesNotContain("not-reached", r!.Stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("timed out", r.Stderr.ToString(), StringComparison.Ordinal);
        }
        Assert.All(host.Containers, c => Assert.Equal(DockerContainerState.Exited, c.State));
    }
}
