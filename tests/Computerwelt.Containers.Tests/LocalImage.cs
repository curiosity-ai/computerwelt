using System.Formats.Tar;
using System.Text;
using Computerwelt.Containers.Docker;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// An image made here, so that a container boots with no network: the guest's own busybox (read
/// out of a booted sandbox once) as the only program, served by a <see cref="FakeRegistry"/>.
/// </summary>
static class LocalImage
{
    static readonly Lazy<Task<byte[]>> s_busybox = new(async () =>
    {
        await using LinuxSandbox sandbox = LinuxSandbox.CreateBuilder().Build();
        return await sandbox.ReadFileAsync("/bin/busybox");
    });

    static readonly string[] Applets =
        ["sh", "cat", "echo", "id", "ls", "ln", "mkdir", "readlink", "rm", "sleep", "touch", "true", "env", "head", "wc", "mount"];

    /// <summary>The image's layer: busybox and its applets, a passwd, and what <paramref name="add"/> writes.</summary>
    public static async Task<byte[]> LayerAsync(Action<TarWriter>? add = null)
    {
        byte[] busybox = await s_busybox.Value;
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (string d in new[] { "bin/", "etc/", "home/", "home/app/", "tmp/" }) w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, d) { Mode = (UnixFileMode)0b111_101_101 });
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "bin/busybox") { Mode = (UnixFileMode)0b111_101_101, DataStream = new MemoryStream(busybox) });
            foreach (string a in Applets) w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "bin/" + a) { LinkName = "busybox" });
            File(w, "etc/passwd", "root:x:0:0:root:/root:/bin/sh\napp:x:1000:1000:app:/home/app:/bin/sh\n");
            File(w, "etc/group", "root:x:0:\napp:x:1000:\n");
            add?.Invoke(w);
        }
        return raw.ToArray();
    }

    public static void File(TarWriter w, string name, string content) =>
        w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = (UnixFileMode)0b110_100_100, DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });

    /// <summary>A registry holding the image as <c>local.test/app:1</c>, and a store that pulls through it.</summary>
    public static async Task<(FakeRegistry Registry, ImageStore Store)> StoreAsync(string? config = null, Action<TarWriter>? add = null)
    {
        var registry = new FakeRegistry(await LayerAsync(add), config) { Authority = "local.test", Repository = "app" };
        return (registry, new ImageStore(Directory.CreateTempSubdirectory("local-image-").FullName, new RegistryClient(new HttpClient(registry))));
    }

    public const string Name = "local.test/app:1";

    public static ContainerBuilder Container(ImageStore store) =>
        Containers.Container.Create(Name).WithImageStore(store).WithMemory(256).WithCpus(1).WithLog(_ => { });

    /// <summary>A shell whose <c>docker</c> runs the image.</summary>
    public static (Bash Bash, DockerHost Host) Shell(ImageStore store, Func<DockerOptions, DockerOptions>? options = null, TimeSpan? timeout = null)
    {
        var o = new DockerOptions { AllowedImages = ["local.test/*"], ImageStore = store, Log = _ => { }, MemoryMiB = 256, MaxContainers = 1 };
        DockerHost host = new(options?.Invoke(o) ?? o) { AnonymousVolumeLimits = new FsLimits { MaxTotalBytes = 1_000_000 } };
        return (Bash.CreateBuilder().WithLimits(new ExecutionLimits { Timeout = timeout ?? TimeSpan.FromMinutes(2) }).WithDocker(host).Build(), host);
    }
}

/// <summary>Tests that boot a kernel: one at a time, beside nothing else.</summary>
[CollectionDefinition(nameof(BootedCollection), DisableParallelization = true)]
public class BootedCollection;
