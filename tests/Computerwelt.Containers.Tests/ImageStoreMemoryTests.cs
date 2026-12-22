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

    static ContainerImage Image(ImageStore store, string name, params byte[][] layers)
    {
        var list = new List<ImageLayer>();
        foreach (byte[] bytes in layers)
        {
            string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            string path = store.BlobPath(digest);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            list.Add(new ImageLayer(digest, "application/vnd.oci.image.layer.v1.tar", bytes.Length));
        }
        return new ContainerImage(store, ImageReference.Parse("example.test/" + name), list[0].Digest, "sha256:" + name.PadLeft(64, '0'), new ImageConfig(), list);
    }

    static byte[] Tar(IEnumerable<TarEntry> entries)
    {
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Pax, leaveOpen: true))
            foreach (TarEntry e in entries) w.WriteEntry(e);
        return raw.ToArray();
    }

    static PaxTarEntry Entry(TarEntryType type, string name, int size = 0) =>
        size == 0 ? new PaxTarEntry(type, name) : new PaxTarEntry(type, name) { DataStream = new MemoryStream(new byte[size]) };

    [Theory]
    [InlineData("whiteouts")]
    [InlineData("fifos")]
    [InlineData("rewritten")]
    public async Task EntriesThatLeaveNoFile_CountAgainstTheImagesLimit(string kind)
    {
        using ImageStore store = new(Directory.CreateTempSubdirectory("imagestore-memory-").FullName) { RootFileSystemLimits = new FsLimits { MaxFiles = 40 } };
        byte[][] layers = [.. Enumerable.Range(0, 3).Select(l => Tar(Enumerable.Range(0, 30).Select(i => kind switch
        {
            "whiteouts" => Entry(TarEntryType.RegularFile, $"d{l}/.wh.{i}"),
            "fifos" => Entry(TarEntryType.Fifo, $"d{l}/{i}"),
            _ => Entry(TarEntryType.RegularFile, $"same{l}"),
        })))];
        await Assert.ThrowsAsync<InvalidDataException>(() => Image(store, "e", layers).GetRootFileSystemAsync());
    }

    [Fact]
    public async Task BytesOfEntriesThatAreSkipped_CountAgainstTheImagesLimit()
    {
        using ImageStore store = new(Directory.CreateTempSubdirectory("imagestore-memory-").FullName)
        {
            RootFileSystemLimits = new FsLimits { MaxFiles = 10, MaxTotalBytes = 1 << 20, MaxFileBytes = 1 << 20 },
        };
        // "../f" is never placed, so no file system limit sees it: it is still decompressed.
        byte[] layer = Tar([Entry(TarEntryType.RegularFile, "../f", 4 << 20)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Image(store, "b", layer).GetRootFileSystemAsync());
    }

    /// <summary>A layer whose bytes never come, until the read is cancelled.</summary>
    sealed class Stuck : MemoryStream
    {
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously), Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
    }

    [Fact]
    public async Task ABuildNobodyWaitsForAnyMore_IsCancelled_AndTheNextOneStartsAgain()
    {
        var stuck = new Stuck();
        bool block = true;
        ImageStore? made = null;
        using ImageStore store = made = new(Directory.CreateTempSubdirectory("imagestore-memory-").FullName) { OpenLayer = d => block ? stuck : made!.OpenBlob(d) };
        ContainerImage image = Image(store, "a");
        using CancellationTokenSource one = new(), two = new();
        Task<IFileSystem> first = image.GetRootFileSystemAsync(one.Token);
        Task<IFileSystem> second = image.GetRootFileSystemAsync(two.Token);
        await stuck.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await one.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Task.Delay(100);
        Assert.False(stuck.Cancelled.Task.IsCompleted, "the build was cancelled under the caller that still waits for it");

        await two.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await stuck.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        block = false;
        IFileSystem root = await image.GetRootFileSystemAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("a", Encoding.UTF8.GetString(await root.ReadFileAsync("/etc/name")));
    }

    [Fact]
    public void ACacheFolderTheStoreMakes_IsItsOwnersAlone()
    {
        if (OperatingSystem.IsWindows()) return;
        string parent = Directory.CreateTempSubdirectory("imagestore-memory-").FullName;
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        // Images pulled with credentials are in it, and what is under it is as private as it is.
        using var store = new ImageStore(Path.Combine(parent, "new", "images"));
        Assert.Equal(owner, File.GetUnixFileMode(store.Directory));
        // One the host made keeps the mode the host gave it.
        string own = Path.Combine(parent, "own");
        Directory.CreateDirectory(own, owner | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        using var shared = new ImageStore(own);
        Assert.Equal(owner | UnixFileMode.GroupRead | UnixFileMode.GroupExecute, File.GetUnixFileMode(shared.Directory));
    }
}
