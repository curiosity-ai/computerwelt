using System.Formats.Tar;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// The images' files built in memory are kept while a container uses them and, once none does,
/// only for the <see cref="ImageStore.IdleImagesKept"/> most recently used: a long-lived host that
/// runs containers of many images must not keep every image it ever ran.
/// </summary>
public class ImageStoreMemoryTests
{
    static ContainerImage Image(ImageStore store, string name)
    {
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Pax, leaveOpen: true))
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "etc/name")
            {
                Mode = (UnixFileMode)0b110_100_100,
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(name)),
            });
        }
        byte[] bytes = raw.ToArray();
        string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        string path = store.BlobPath(digest);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return new ContainerImage(store, ImageReference.Parse("example.test/" + name), digest, "sha256:" + name.PadLeft(64, '0'), new ImageConfig(),
            [new ImageLayer(digest, "application/vnd.oci.image.layer.v1.tar", bytes.Length)]);
    }

    // Kept out of line so no local of the caller's frame keeps the file system reachable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference<IFileSystem>> BuildAndDropAsync(ContainerImage image) =>
        new(await image.GetRootFileSystemAsync());

    /// <summary>Whether the file system is freed: at once, or once the thread that built it lets go.</summary>
    /// <remarks>
    /// The caller may be running inside the return of the build that made it, whose frames still hold
    /// it, so between two looks the thread is given up. One that the store keeps never goes.
    /// </remarks>
    static async Task<bool> CollectedAsync(WeakReference<IFileSystem> weak)
    {
        for (int i = 0; i < 50; i++)
        {
            Collect();
            if (!IsAlive(weak)) return true;
            await Task.Delay(20);
        }
        return false;
    }

    static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    // Out of line: what the look returns would otherwise be held by the frame that waits for it to go.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool IsAlive(WeakReference<IFileSystem> weak) => weak.TryGetTarget(out _);

    static ImageStore Store(int kept) => new(Directory.CreateTempSubdirectory("imagestore-memory-").FullName) { IdleImagesKept = kept };

    [Fact]
    public async Task AnImageNoContainerUses_IsFreedOnceOthersAreUsedAfterIt()
    {
        using ImageStore store = Store(kept: 1);
        ContainerImage a = Image(store, "a"), b = Image(store, "b"), c = Image(store, "c");

        WeakReference<IFileSystem> first = await BuildAndDropAsync(a);
        await BuildAndDropAsync(b);
        await BuildAndDropAsync(c);

        Assert.True(await CollectedAsync(first), "an idle image past IdleImagesKept is still held");
    }

    [Fact]
    public async Task TheMostRecentlyUsedIdleImage_IsKeptAndReused()
    {
        using ImageStore store = Store(kept: 1);
        ContainerImage a = Image(store, "a");

        WeakReference<IFileSystem> weak = await BuildAndDropAsync(a);
        Assert.False(await CollectedAsync(weak));
        weak.TryGetTarget(out IFileSystem? kept);
        Assert.Same(kept, await a.GetRootFileSystemAsync());
    }

    [Fact]
    public async Task AnImageInUse_IsSharedAndNeverRebuilt_HoweverManyOthersRunAfterIt()
    {
        using ImageStore store = Store(kept: 0);
        ContainerImage a = Image(store, "a");
        IFileSystem running = await a.GetRootFileSystemAsync();

        for (int i = 0; i < 4; i++) await BuildAndDropAsync(Image(store, "other" + i));
        await CollectedAsync(new WeakReference<IFileSystem>(running));

        Assert.Same(running, await a.GetRootFileSystemAsync());
        Assert.Equal("a", Encoding.UTF8.GetString(await running.ReadFileAsync("/etc/name")));
    }

    [Fact]
    public async Task AFreedImage_IsBuiltAgainFromItsLayers()
    {
        using ImageStore store = Store(kept: 0);
        ContainerImage a = Image(store, "a");

        WeakReference<IFileSystem> weak = await BuildAndDropAsync(a);
        Assert.True(await CollectedAsync(weak));

        IFileSystem again = await a.GetRootFileSystemAsync();
        Assert.Equal("a", Encoding.UTF8.GetString(await again.ReadFileAsync("/etc/name")));
    }
}
