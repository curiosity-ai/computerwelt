using System.Text;
using Computerwelt.Containers.Docker;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// The <c>docker</c> command's parsing and refusals, and the volume view it mounts: none of these
/// starts a container, so they run everywhere.
/// </summary>
public class DockerCommandTests
{
    static (Bash Bash, DockerHost Host) Shell(DockerOptions? options = null, string? storeDirectory = null)
    {
        options ??= new DockerOptions();
        // An empty store of its own, so nothing here can reach a registry or a cache it did not make.
        options = options with { ImageStore = options.ImageStore ?? new ImageStore(storeDirectory ?? Directory.CreateTempSubdirectory("docker-test-").FullName) };
        DockerHost host = new(options);
        return (Bash.CreateBuilder().WithDocker(host).Build(), host);
    }

    [Fact]
    public async Task Without_arguments_it_prints_its_usage()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker");
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Usage:  docker COMMAND", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("run --help", (await bash.ExecAsync("docker run --help")).Stdout.ToString().Replace("docker run [OPTIONS]", "run --help", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_command_is_docker_s_error()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker frobnicate");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("'frobnicate' is not a docker command", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docker build .", "images are built by the host")]
    [InlineData("docker push alpine", "cannot publish")]
    [InlineData("docker login", "credentials belong to the host")]
    [InlineData("docker network ls", "network is the host's")]
    [InlineData("docker volume create x", "directories of this shell's file system")]
    [InlineData("docker rmi alpine", "image cache belongs to the host")]
    [InlineData("docker image rm alpine", "not available")]
    public async Task Commands_that_would_widen_the_sandbox_are_refused_by_name(string script, string reason)
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync(script);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains(reason, r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docker run --privileged alpine true", "never privileged")]
    [InlineData("docker run -p 8080:80 alpine true", "publish no ports")]
    [InlineData("docker run --publish=80 alpine true", "publish no ports")]
    [InlineData("docker run --mount type=bind,src=/,dst=/x alpine true", "-v DIR:PATH")]
    [InlineData("docker run --cap-add ALL alpine true", "capabilities are fixed")]
    [InlineData("docker run --device /dev/sda alpine true", "no host devices")]
    [InlineData("docker run --pid host alpine true", "namespaces of its own")]
    [InlineData("docker -H tcp://1.2.3.4:2375 ps", "no docker socket")]
    [InlineData("docker --host unix:///var/run/docker.sock ps", "no docker socket")]
    [InlineData("docker exec --privileged x true", "never privileged")]
    public async Task Options_that_would_widen_a_container_are_refused_by_name(string script, string reason)
    {
        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["*"] });
        await using var _ = host;
        ExecResult r = await bash.ExecAsync(script);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains(reason, r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Containers);
    }

    [Fact]
    public async Task Unknown_flags_are_usage_errors_with_docker_s_exit_code()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker run --frobnicate alpine");
        Assert.Equal(125, r.ExitCode);
        Assert.Contains("unknown flag: --frobnicate", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("See 'docker run --help'", r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(125, (await bash.ExecAsync("docker run")).ExitCode);
        Assert.Equal(125, (await bash.ExecAsync("docker ps -z")).ExitCode);
    }

    [Fact]
    public async Task With_no_allowlist_no_image_runs_or_pulls()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker run alpine echo hi");
        Assert.Equal(125, r.ExitCode);
        Assert.Contains("image 'alpine' is not allowed", r.Stderr.ToString(), StringComparison.Ordinal);
        r = await bash.ExecAsync("docker pull alpine");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("not allowed", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_allowlist_matches_the_name_as_typed_short_or_canonical()
    {
        await using DockerHost host = new(new DockerOptions { AllowedImages = ["alpine:*", "docker.io/library/python:3.1?", "ghcr.io/acme/*"] });
        bool Allowed(string typed) => host.IsAllowed(ImageReference.Parse(typed));
        Assert.True(Allowed("alpine:3.22"));
        Assert.True(Allowed("docker.io/library/alpine:3.22"));
        Assert.True(Allowed("alpine")); // alpine:latest, in its short form
        Assert.True(Allowed("alpine:latest"));
        Assert.True(Allowed("ghcr.io/acme/tool:1"));
        Assert.False(Allowed("ghcr.io/other/tool:1"));
        Assert.False(Allowed("python:3.12")); // '?' is not a wildcard: only '*' is
        Assert.False(Allowed("evil.example/alpine:3.22"));
    }

    [Theory]
    // A pattern that names no registry means Docker Hub, as a reference that names none does.
    [InlineData("*/tool:*", "evil.example/tool:1", false)]
    [InlineData("*:3.22", "evil.example/alpine:3.22", false)]
    [InlineData("acme/*", "evil.example/acme/tool:1", false)]
    [InlineData("acme/*", "acme/tool:1", true)]
    [InlineData("acme/*", "acme/a/b:1", true)]
    // An official image's name does not reach a user's repository that starts with it.
    [InlineData("alpine*", "alpine:3.22", true)]
    [InlineData("alpine*", "alpine-evil/tool:1", false)]
    // A registry in the pattern is that registry, whatever its case; its wildcard stays in the host.
    [InlineData("ghcr.io/*", "ghcr.io/acme/tool:1", true)]
    [InlineData("ghcr.io/*", "GHCR.IO/acme/tool:1", true)]
    [InlineData("GHCR.io/acme/*", "ghcr.io/acme/tool:1", true)]
    [InlineData("*.example.com/app:*", "r.example.com/app:1", true)]
    [InlineData("*.example.com/app:*", "evil.example/x.example.com/app:1", false)]
    [InlineData("*.example.com/app:*", "r.example.com:5000/app:1", false)]
    [InlineData("index.docker.io/library/alpine:*", "alpine:3.22", true)]
    // A tag's wildcard stays in the tag: a digest names any image of the repository.
    [InlineData("alpine:3.*", "alpine:3.22", true)]
    [InlineData("alpine:3.*", "alpine:3.1@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    [InlineData("alpine:*", "alpine:3.1@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("alpine@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "alpine@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("alpine@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "alpine:3.22", false)]
    // No tag is latest, as in a reference.
    [InlineData("alpine", "alpine", true)]
    [InlineData("alpine", "alpine:3.22", false)]
    [InlineData("*", "evil.example/anything:1", true)]
    public async Task An_allowlist_pattern_is_read_as_a_reference(string pattern, string typed, bool allowed)
    {
        await using DockerHost host = new(new DockerOptions { AllowedImages = [pattern] });
        Assert.Equal(allowed, host.IsAllowed(ImageReference.Parse(typed)));
    }

    [Fact]
    public async Task An_image_a_tenant_s_credentials_pulled_is_not_run_or_listed_by_a_shell_without_them()
    {
        var registry = new FakeRegistry { Authority = "registry.test", Repository = "team/app", Mode = FakeRegistry.AuthMode.Basic, Users = { ["alice"] = "pw" } };
        using var client = new RegistryClient(new HttpClient(registry));
        using ImageStore store = new(Directory.CreateTempSubdirectory("docker-test-").FullName, client);
        ContainerImage image = await store.PullAsync("registry.test/team/app:1", new ImagePullOptions { Credentials = _ => new RegistryCredentials("alice", "pw") });

        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["registry.test/*"], ImageStore = store });
        await using var _ = host;
        foreach (string name in new[] { "registry.test/team/app:1", "registry.test/team/app@" + image.ManifestDigest })
        {
            ExecResult r = await bash.ExecAsync($"docker run --pull never {name} true");
            Assert.Equal(125, r.ExitCode);
            Assert.Contains("No such image", r.Stderr.ToString(), StringComparison.Ordinal);
            // And with a pull: the store's own client is what the registry refuses.
            r = await bash.ExecAsync($"docker run {name} true");
            Assert.Equal(125, r.ExitCode);
            Assert.Contains("Error response from daemon: registry.test/team/app", r.Stderr.ToString(), StringComparison.Ordinal);
        }
        Assert.DoesNotContain("registry.test", (await bash.ExecAsync("docker images")).Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_so_many_exited_containers_are_kept_and_no_running_one_is_dropped()
    {
        await using DockerHost host = new(new DockerOptions { MaxExitedContainers = 2 });
        DockerContainer[] all = [.. Enumerable.Range(0, 5).Select(i => new DockerContainer($"{i}", $"c{i}", "alpine", ["true"], 1024))];
        foreach (DockerContainer c in all) host.Add(c);
        Assert.Equal(5, host.Containers.Count);
        for (int i = 1; i < 5; i++) await host.StopAsync(all[i], 0);
        // The oldest exited ones went; the first still runs.
        Assert.Equal(["c0", "c3", "c4"], host.Containers.Select(c => c.Name));
    }

    [Fact]
    public async Task Pull_never_runs_only_stored_images()
    {
        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["*"], PullPolicy = PullPolicy.Never });
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker run alpine:3.22 true");
        Assert.Equal(125, r.ExitCode);
        Assert.Contains("No such image", r.Stderr.ToString(), StringComparison.Ordinal);
        r = await bash.ExecAsync("docker run --pull always alpine:3.22 true");
        Assert.Equal(125, r.ExitCode);
        Assert.Contains("only images it already has", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docker run -m 8g alpine true", "at most 1024m")]
    [InlineData("docker run -m 1m alpine true", "Minimum memory")]
    [InlineData("docker run -m 80m alpine true", "Minimum memory")]
    [InlineData("docker run --network host alpine true", "only 'none' and 'default'")]
    [InlineData("docker run --platform linux/amd64 alpine true", "linux/arm64")]
    [InlineData("docker run --name 'bad name' alpine true", "Invalid container name")]
    [InlineData("docker run -v myvolume:/data alpine true", "named volumes are not offered")]
    [InlineData("docker run -v /work:data alpine true", "invalid volume specification")]
    [InlineData("docker run -v /work:/data:rx alpine true", "invalid mode")]
    [InlineData("docker run -e 'A B=1' alpine true", "invalid environment variable")]
    public async Task Run_checks_its_options_before_starting_anything(string script, string message)
    {
        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["*"], PullPolicy = PullPolicy.Never });
        await using var _ = host;
        ExecResult r = await bash.ExecAsync(script);
        Assert.Equal(125, r.ExitCode);
        Assert.Contains(message, r.Stderr.ToString(), StringComparison.Ordinal);
        Assert.Empty(host.Containers);
    }

    /// <summary>A registry that cannot be reached (or answers nonsense) is the command's error, never a host exception out of the shell.</summary>
    [Fact]
    public async Task A_failing_registry_is_an_error_exit_not_an_exception()
    {
        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["*"] });
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("docker pull localhost:1/x/y; echo after=$?");
        Assert.Contains("after=1", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("Error", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_volume_of_a_file_is_refused()
    {
        (Bash bash, DockerHost host) = Shell(new DockerOptions { AllowedImages = ["*"], PullPolicy = PullPolicy.Never });
        await using var _ = host;
        ExecResult r = await bash.ExecAsync("echo x > /f; docker run -v /f:/f alpine true");
        Assert.Equal(125, r.ExitCode);
        Assert.Contains("only directories can be bound", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_on_containers_that_do_not_exist_say_so()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        foreach (string script in new[] { "docker exec nope true", "docker logs nope", "docker stop nope", "docker rm nope", "docker wait nope", "docker cp nope:/etc/hosts /x" })
        {
            ExecResult r = await bash.ExecAsync(script);
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("No such container: nope", r.Stderr.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal("CONTAINER ID   IMAGE   COMMAND   CREATED   STATUS   PORTS   NAMES\n", (await bash.ExecAsync("docker ps -a")).Stdout.ToString());
        Assert.Equal("", (await bash.ExecAsync("docker ps -q")).Stdout.ToString());
        Assert.Equal("REPOSITORY   TAG   IMAGE ID   SIZE\n", (await bash.ExecAsync("docker images")).Stdout.ToString());
    }

    [Fact]
    public async Task Cp_needs_exactly_one_container_side()
    {
        (Bash bash, DockerHost host) = Shell();
        await using var _ = host;
        Assert.Contains("must specify at least one container", (await bash.ExecAsync("docker cp /a /b")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("between containers", (await bash.ExecAsync("docker cp a:/x b:/y")).Stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("tar stream", (await bash.ExecAsync("docker cp - a:/y")).Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_serves_one_session()
    {
        (Bash first, DockerHost host) = Shell();
        await using var _ = host;
        Bash second = Bash.CreateBuilder().WithDocker(host).Build();
        Assert.Equal(0, (await first.ExecAsync("docker ps")).ExitCode);
        ExecResult r = await second.ExecAsync("docker ps");
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("serves another session", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_disposed_host_refuses()
    {
        (Bash bash, DockerHost host) = Shell();
        await host.DisposeAsync();
        // An error exit, not a host exception leaving the shell.
        ExecResult r = await bash.ExecAsync("docker ps");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("disposed", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("512m", 512)]
    [InlineData("512M", 512)]
    [InlineData("1g", 1024)]
    [InlineData("1.5g", 1536)]
    [InlineData("1048576", 1)]
    [InlineData("2048k", 2)]
    [InlineData("100mb", 100)]
    public void Memory_sizes_read_as_docker_reads_them(string text, int mib) => Assert.Equal(mib, DockerCommand.ParseMemory(text));

    [Theory]
    [InlineData("")]
    [InlineData("lots")]
    [InlineData("-1g")]
    [InlineData("0")]
    public void Not_memory_sizes(string text) => Assert.Null(DockerCommand.ParseMemory(text));

    [Fact]
    public void Options_parse_in_docker_s_spellings()
    {
        DockerCommand.OptionSpec spec = new(["detach", "rm", "interactive", "tty"], ["env", "name", "volume"],
            new() { ['d'] = "detach", ['i'] = "interactive", ['t'] = "tty", ['e'] = "env", ['v'] = "volume" });
        DockerCommand.Parsed p = spec.Parse(["-dit", "-eA=1", "-e", "B=2", "--env=C=3", "--name", "x", "--rm", "img", "cmd", "-e", "D"], interspersed: false);
        Assert.True(p.Has("detach") && p.Has("interactive") && p.Has("tty") && p.Has("rm"));
        Assert.Equal(["A=1", "B=2", "C=3"], p.All("env"));
        Assert.Equal("x", p.Last("name"));
        Assert.Equal(["img", "cmd", "-e", "D"], p.Positionals);
        DockerCommand.Parsed q = spec.Parse(["a", "-d", "b"], interspersed: true);
        Assert.True(q.Has("detach"));
        Assert.Equal(["a", "b"], q.Positionals);
    }
}

/// <summary>The directory view a volume mounts: everything it reaches stays under its root.</summary>
public class SubtreeFileSystemTests
{
    static async Task<(InMemoryFileSystem Fs, SubtreeFileSystem View)> Fixture()
    {
        InMemoryFileSystem fs = new();
        await fs.CreateDirectoryAsync(VPath.Parse("/work/sub"), recursive: true);
        await fs.WriteFileAsync(VPath.Parse("/work/a.txt"), "in"u8.ToArray());
        await fs.WriteFileAsync(VPath.Parse("/secret"), "out"u8.ToArray());
        await fs.WriteFileAsync(VPath.Parse("/work/secret"), "decoy"u8.ToArray());
        return (fs, new SubtreeFileSystem(fs, VPath.Parse("/work")));
    }

    static async Task<string> Read(IFileSystem fs, string path) => Encoding.UTF8.GetString(await fs.ReadFileAsync(VPath.Parse(path)));

    [Fact]
    public async Task Paths_are_relative_to_its_root()
    {
        (InMemoryFileSystem fs, SubtreeFileSystem view) = await Fixture();
        Assert.Equal("in", await Read(view, "/a.txt"));
        await view.WriteFileAsync(VPath.Parse("/sub/b.txt"), "new"u8.ToArray());
        Assert.Equal("new", await Read(fs, "/work/sub/b.txt"));
        Assert.Equal(["a.txt", "secret", "sub"], (await view.ReadDirectoryAsync(VPath.Parse("/"))).Select(e => e.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Dot_dot_stops_at_its_root()
    {
        (_, SubtreeFileSystem view) = await Fixture();
        Assert.Equal("decoy", await Read(view, "/../secret"));
        Assert.Equal("decoy", await Read(view, "/sub/../../../secret"));
    }

    [Fact]
    public async Task Symlinks_resolve_inside_its_root()
    {
        (InMemoryFileSystem fs, SubtreeFileSystem view) = await Fixture();
        // Links written by the shell itself, pointing out of the directory by every route.
        await fs.CreateSymlinkAsync("/secret", VPath.Parse("/work/abs"));
        await fs.CreateSymlinkAsync("../secret", VPath.Parse("/work/rel"));
        await fs.CreateSymlinkAsync("../../secret", VPath.Parse("/work/sub/deep"));
        await fs.CreateSymlinkAsync("/", VPath.Parse("/work/root"));
        Assert.Equal("decoy", await Read(view, "/abs"));
        Assert.Equal("decoy", await Read(view, "/rel"));
        Assert.Equal("decoy", await Read(view, "/sub/deep"));
        Assert.Equal("decoy", await Read(view, "/root/secret"));
        Assert.Equal("in", await Read(view, "/root/a.txt"));
        // A link the container writes is stored as written, and still resolves inside.
        await view.CreateSymlinkAsync("/secret", VPath.Parse("/mine"));
        Assert.Equal("/secret", (await fs.ReadSymlinkAsync(VPath.Parse("/work/mine"))).ToString());
        Assert.Equal("decoy", await Read(view, "/mine"));
    }

    [Fact]
    public async Task A_symlink_loop_is_an_error_not_a_hang()
    {
        (InMemoryFileSystem fs, SubtreeFileSystem view) = await Fixture();
        await fs.CreateSymlinkAsync("b", VPath.Parse("/work/a"));
        await fs.CreateSymlinkAsync("a", VPath.Parse("/work/b"));
        await Assert.ThrowsAsync<FileSystemException>(async () => await view.ReadFileAsync(VPath.Parse("/a")));
    }

    [Fact]
    public async Task Its_root_cannot_be_removed_or_renamed()
    {
        (InMemoryFileSystem fs, SubtreeFileSystem view) = await Fixture();
        await Assert.ThrowsAsync<FileSystemException>(async () => await view.RemoveAsync(VPath.Parse("/"), recursive: true));
        await Assert.ThrowsAsync<FileSystemException>(async () => await view.RenameAsync(VPath.Parse("/"), VPath.Parse("/x")));
        Assert.True(await fs.ExistsAsync(VPath.Parse("/work/a.txt")));
    }

    [Fact]
    public async Task Removing_a_link_removes_the_link_not_its_target()
    {
        (InMemoryFileSystem fs, SubtreeFileSystem view) = await Fixture();
        await fs.CreateSymlinkAsync("/a.txt", VPath.Parse("/work/link"));
        await view.RemoveAsync(VPath.Parse("/link"), recursive: false);
        Assert.False(await fs.ExistsAsync(VPath.Parse("/work/link")));
        Assert.True(await fs.ExistsAsync(VPath.Parse("/work/a.txt")));
    }
}
