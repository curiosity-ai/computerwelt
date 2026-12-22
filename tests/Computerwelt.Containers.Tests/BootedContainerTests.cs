using System.Formats.Tar;
using System.Text;
using Computerwelt.Containers.Docker;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

/// <summary>Containers on a booted kernel from an image made here (<see cref="LocalImage"/>): no network, a few seconds each.</summary>
[Collection(nameof(BootedCollection))]
public class BootedContainerTests
{
    const string Image = LocalImage.Name;
    static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_command_s_first_word_is_never_an_option_of_what_starts_it()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync("""{"architecture":"arm64","os":"linux","config":{"User":"app"}}""");
        await using Container c = await LocalImage.Container(store).StartAsync();
        Assert.Equal("1000", (await c.RunAsync(["/bin/id", "-u"])).Stdout.ToString().Trim());
        // nsenter's -S 0 would run the rest as root.
        ExecResult r = await c.RunAsync(["-S", "0", "/bin/id", "-u"]);
        Assert.InRange(r.ExitCode, 126, 127);
        Assert.Equal("", r.Stdout.ToString());
        Assert.Equal(127, (await c.RunAsync(["no-such-program"])).ExitCode);
    }

    static void Link(TarWriter w, string name, string target) => w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target });

    [Fact]
    public async Task Copies_follow_a_link_within_the_container_s_root()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync(add: w =>
        {
            Link(w, "conf", "/etc");
            Link(w, "secret", "/etc/passwd");
            Link(w, "etc/own/link", "/nowhere");
        });
        await using Container c = await LocalImage.Container(store).StartAsync();

        // The image's links are absolute: outside the container's root they name the machine's own files.
        Assert.StartsWith("root:x:0:0:root:/root:/bin/sh\napp:", Encoding.UTF8.GetString(await c.ReadFileAsync("/secret")), StringComparison.Ordinal);
        await c.WriteFileAsync("/conf/new/one", "1"u8.ToArray(), 0b110_000_000);
        Assert.Equal("1 600", (await c.ExecAsync("echo $(cat /etc/new/one) $(busybox stat -c %a /etc/new/one)")).Stdout.ToString().Trim());

        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/src/d", recursive: true);
        await fs.WriteFileAsync("/src/d/f", "two"u8.ToArray());
        await fs.CreateSymlinkAsync("d/f", "/src/l");
        await c.CopyToAsync(fs, "/src", "/conf/tree");
        Assert.Equal("two two", (await c.ExecAsync("echo $(cat /etc/tree/d/f) $(cat /etc/tree/l)")).Stdout.ToString().Trim());
        Assert.NotEqual(0, (await c.Sandbox.ExecAsync("ls -d /etc/new /etc/tree")).ExitCode);

        await c.ExecAsync("printf nl > '/etc/own/a\nb'");
        await c.CopyFromAsync("/conf/own", fs, "/out");
        Assert.Equal("nl", Encoding.UTF8.GetString(await fs.ReadFileAsync("/out/a\nb")));
        Assert.Equal("/nowhere", await fs.ReadSymlinkAsync("/out/link"));
        await c.CopyFromAsync("/conf/group", fs, "/group");
        Assert.Contains("app:x:1000:", Encoding.UTF8.GetString(await fs.ReadFileAsync("/group")), StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<IOException>(async () => await c.CopyFromAsync("/conf/none", fs, "/none"));
    }

    [Fact]
    public async Task A_volume_is_not_mounted_through_a_link_in_another()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        var outer = new InMemoryFileSystem();
        await outer.CreateSymlinkAsync("/cw", "/in"); // the machine's own directory, seen from outside the container's root
        var e = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using Container _ = await LocalImage.Container(store).WithVolume("/v", outer).WithVolume("/v/in/x", new InMemoryFileSystem()).StartAsync();
        });
        Assert.Contains("symbolic link", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0", "not-a-number", "0")]
    [InlineData("0", "99999999999", "0")]
    public async Task A_group_id_that_is_no_number_is_no_group_id(string user, string gid, string expected)
    {
        (_, ImageStore store) = await LocalImage.StoreAsync(add: w => LocalImage.File(w, "etc/passwd", $"root:x:0:{gid}:root:/root:/bin/sh\n"));
        ContainerImage image = await store.PullAsync(Image);
        (int uid, int g, _) = await Container.ResolveUserAsync([await image.GetRootFileSystemAsync()], image, user, default);
        Assert.Equal((0, int.Parse(expected)), (uid, g));
    }

    [Fact]
    public async Task A_passwd_file_too_large_to_be_one_is_not_read()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync(add: w => LocalImage.File(w, "etc/passwd", new string('\n', 2 << 20)));
        ContainerImage image = await store.PullAsync(Image);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Container.ResolveUserAsync([await image.GetRootFileSystemAsync()], image, "app", default));
        Assert.Contains("/etc/passwd", e.Message, StringComparison.Ordinal);
        Assert.Contains("bytes", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_snapshot_names_the_secret_variables_and_a_restore_must_give_them_again()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        ContainerSnapshot saved;
        await using (Container c = await LocalImage.Container(store).WithEnvironmentVariable("MODE", "test").WithSecretEnvironmentVariable("API_KEY", "sk-first").StartAsync())
        {
            saved = await c.SnapshotAsync();
            Assert.Equal("test sk-first\n", (await c.ExecAsync("echo $MODE $API_KEY")).Stdout.ToString());
        }
        var encoded = new MemoryStream();
        saved.Encode(encoded);
        byte[] bytes = encoded.ToArray();
        int length = BitConverter.ToInt32(bytes, 8);
        string header = Encoding.UTF8.GetString(bytes, 12, length);
        Assert.DoesNotContain("sk-first", header, StringComparison.Ordinal);

        ContainerSnapshot read = ContainerSnapshot.Decode(new MemoryStream(bytes));
        Assert.Equal(["API_KEY"], read.SecretVariables);
        var e = await Assert.ThrowsAsync<ArgumentException>(() => LocalImage.Container(store).FromSnapshot(read).StartAsync());
        Assert.Contains("API_KEY", e.Message, StringComparison.Ordinal);
        await using (Container c = await LocalImage.Container(store).WithSecretEnvironmentVariable("API_KEY", "sk-second").FromSnapshot(read).StartAsync())
            Assert.Equal("test sk-second\n", (await c.ExecAsync("echo $MODE $API_KEY")).Stdout.ToString());

        // One written before variables could be marked: no "secrets", every value in "env".
        var old = System.Text.Json.Nodes.JsonNode.Parse(header)!.AsObject();
        old.Remove("secrets");
        old["env"]!["API_KEY"] = "sk-old";
        byte[] h = Encoding.UTF8.GetBytes(old.ToJsonString());
        ContainerSnapshot before = ContainerSnapshot.Decode(new MemoryStream([.. bytes[..8], .. BitConverter.GetBytes(h.Length), .. h, .. bytes[(12 + length)..]]));
        Assert.Empty(before.SecretVariables);
        await using (Container c = await LocalImage.Container(store).FromSnapshot(before).StartAsync())
            Assert.Equal("test sk-old\n", (await c.ExecAsync("echo $MODE $API_KEY")).Stdout.ToString());
    }

    // ---------------------------------------------------------------- docker in the shell

    [Fact]
    public async Task A_detached_run_whose_input_is_never_read_ends_with_the_shell_s_timeout()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        (Bash bash, DockerHost host) = LocalImage.Shell(store, timeout: TimeSpan.FromSeconds(8));
        await using (host)
        {
            // More than the connection takes in ahead of its reader.
            await bash.FileSystem.WriteFileAsync("/big", new byte[40_000_000]);
            ExecResult r = await bash.ExecAsync($"docker run -d -i {Image} sleep 1000 < /big").AsTask().WaitAsync(Soon);
            Assert.Equal(ExitCodes.Terminated, r.ExitCode); // the shell's own timeout
            Assert.All(host.Containers, c => Assert.Equal(DockerContainerState.Exited, c.State));
            // Its machine was given back: the one this host allows can run again.
            r = await bash.ExecAsync($"docker run --rm {Image} echo again");
            Assert.Equal("again\n", r.Stdout.ToString());
        }
    }

    [Fact]
    public async Task A_detached_run_s_lifetime_starts_before_its_input_is_sent()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        (Bash bash, DockerHost host) = LocalImage.Shell(store, o => o with { MaxLifetime = TimeSpan.FromSeconds(4) }, TimeSpan.FromSeconds(50));
        await using (host)
        {
            await bash.FileSystem.WriteFileAsync("/big", new byte[40_000_000]);
            ExecResult r = await bash.ExecAsync($"docker run -d -i {Image} sleep 1000 < /big").AsTask().WaitAsync(Soon);
            Assert.Equal(125, r.ExitCode);
            Assert.All(host.Containers, c => Assert.Equal(DockerContainerState.Exited, c.State));
        }
    }

    [Fact]
    public async Task What_the_host_configures_wins_over_the_script_s_options()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        (Bash bash, DockerHost host) = LocalImage.Shell(store, o => o with
        {
            ConfigureContainer = b => b.WithUser("app").WithEnvironmentVariable("MODE", "host").WithWorkingDirectory("/home/app").WithNetwork("example.com"),
        });
        await using (host)
        {
            ExecResult r = await bash.ExecAsync($"docker run --rm --network none -u 0 -w /tmp -e MODE=script -e OTHER=script {Image} sh -c 'id -u; pwd; echo $MODE $OTHER; ls /sys/class/net'");
            // And --network none stays none: a script may narrow what the host gives.
            Assert.Equal(["1000", "/home/app", "host script", "lo"], r.Stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    [Fact]
    public async Task A_container_s_anonymous_volumes_share_one_limit()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        (Bash bash, DockerHost host) = LocalImage.Shell(store);
        await using (host)
        {
            // 1 MB for all of them here.
            ExecResult r = await bash.ExecAsync($"docker run --rm -v /a -v /b -v /c {Image} sh -c 'echo x > /a/f; ls /b; for d in a b c; do head -c 450000 /dev/zero > /$d/big && echo ok $d; done'");
            Assert.Equal("ok a\nok b\n", r.Stdout.ToString());
        }
    }

    [Fact]
    public async Task A_run_takes_only_so_many_volumes()
    {
        (_, ImageStore store) = await LocalImage.StoreAsync();
        (Bash bash, DockerHost host) = LocalImage.Shell(store);
        await using (host)
        {
            ExecResult r = await bash.ExecAsync($"docker run --rm {string.Join(' ', Enumerable.Range(0, 100).Select(i => $"-v /v{i}"))} {Image} true");
            Assert.Equal(125, r.ExitCode);
            Assert.Contains("volumes", r.Stderr.ToString(), StringComparison.Ordinal);
        }
    }
}
