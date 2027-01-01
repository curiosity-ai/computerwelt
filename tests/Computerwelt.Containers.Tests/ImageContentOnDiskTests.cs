using System.Formats.Tar;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

/// <summary>
/// An image's file contents are written to a file on disk and read through a memory mapping: the built image reads
/// exactly as one built in memory, layers, whiteouts and hard links included, and its bytes are not held in
/// managed memory.
/// </summary>
[Collection(nameof(ImageContentOnDiskTests))]
public class ImageContentOnDiskTests
{
    const int Big = 64 << 20;

    static readonly byte[] BigFile = RandomBytes(Big);

    static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        return bytes;
    }

    static ImageLayer Layer(ImageStore store, Action<TarWriter> write)
    {
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Pax, leaveOpen: true)) write(w);
        byte[] bytes = raw.ToArray();
        string digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        string path = store.BlobPath(digest);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return new ImageLayer(digest, "application/vnd.oci.image.layer.v1.tar", bytes.Length);
    }

    static void Entry(TarWriter w, string name, byte[] content, int mode = 0b110_100_100) =>
        w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { Mode = (UnixFileMode)mode, DataStream = new MemoryStream(content) });

    static ContainerImage Image(ImageStore store, bool big)
    {
        ImageLayer lower = Layer(store, w =>
        {
            Entry(w, "etc/name", "lower"u8.ToArray());
            Entry(w, "etc/gone", "removed by the upper layer"u8.ToArray());
            Entry(w, "usr/bin/tool", "#!/bin/sh\necho tool\n"u8.ToArray(), 0b111_101_101);
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "usr/bin/tool-link") { LinkName = "usr/bin/tool" });
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "usr/bin/alias") { LinkName = "tool" });
            Entry(w, "empty", []);
            if (big) Entry(w, "data/big.bin", BigFile);
        });
        ImageLayer upper = Layer(store, w =>
        {
            Entry(w, "etc/name", "upper"u8.ToArray());
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "etc/.wh.gone"));
        });
        string name = big ? "big" : "small";
        return new ContainerImage(store, ImageReference.Parse("example.test/" + name), "sha256:" + new string('0', 64), "sha256:" + name.PadLeft(64, '0'),
            new ImageConfig(), [lower, upper]);
    }

    static ImageStore Store(bool inMemory = false) =>
        new(Directory.CreateTempSubdirectory("imagestore-disk-").FullName) { IdleImagesKept = 0, KeepImageFilesInMemory = inMemory };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reads_as_the_layers_say_from_disk_or_from_memory(bool inMemory)
    {
        using ImageStore store = Store(inMemory);
        IFileSystem root = await Image(store, big: false).GetRootFileSystemAsync();

        Assert.Equal("upper", Encoding.UTF8.GetString(await root.ReadFileAsync("/etc/name")));
        Assert.False(await root.ExistsAsync("/etc/gone"));
        Assert.Equal("#!/bin/sh\necho tool\n", Encoding.UTF8.GetString(await root.ReadFileAsync("/usr/bin/tool-link")));
        Assert.Equal("#!/bin/sh\necho tool\n", Encoding.UTF8.GetString(await root.ReadFileAsync("/usr/bin/alias")));
        Assert.Equal(0b111_101_101, (await root.StatAsync("/usr/bin/tool")).Mode & 0xFFF);
        Assert.Empty(await root.ReadFileAsync("/empty"));

        var part = new byte[4];
        Assert.Equal(4, await ((IRandomAccessFileSystem)root).ReadAtAsync("/usr/bin/tool", 2, part));
        Assert.Equal("/bin"u8.ToArray(), part);
        await Assert.ThrowsAnyAsync<Exception>(async () => await root.WriteFileAsync("/etc/name", "x"u8.ToArray()));
    }

    [Fact]
    public async Task A_large_file_is_read_back_whole_and_in_blocks()
    {
        using ImageStore store = Store();
        var root = (IRandomAccessFileSystem)await Image(store, big: true).GetRootFileSystemAsync();

        Assert.Equal(BigFile.Length, (await root.StatAsync("/data/big.bin")).Size);
        byte[] whole = await root.ReadFileAsync("/data/big.bin");
        Assert.True(Same(whole, 0, whole.Length));

        var block = new byte[8192];
        foreach (long offset in new long[] { 0, 12345, Big - 8192, Big - 100 })
        {
            int n = await root.ReadAtAsync("/data/big.bin", offset, block);
            Assert.Equal((int)Math.Min(block.Length, Big - offset), n);
            Assert.True(Same(block, offset, n));
        }

        // The content file has no name to find: it is unlinked as soon as it is open (delete-on-close on Windows).
        if (!OperatingSystem.IsWindows()) Assert.Empty(Directory.GetFiles(store.RootsDirectory));
    }

    static bool Same(byte[] read, long offset, int length) => BigFile.AsSpan((int)offset, length).SequenceEqual(read.AsSpan(0, length));

    /// <summary>
    /// The content file is the host's, never the guest's: it has no name from the moment it is open, so nothing can open
    /// it, and once the image is no longer used neither a mapping nor a handle of this process refers to it.
    /// </summary>
    [Fact]
    public async Task The_content_file_has_no_name_and_is_gone_with_the_image()
    {
        if (!OperatingSystem.IsLinux()) return;
        using ImageStore store = Store();
        string file = await BuildAndDropAsync(store);
        Assert.Empty(Directory.GetFiles(store.RootsDirectory));
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(file, System.IO.File.ReadAllText("/proc/self/maps"));
        foreach (string fd in Directory.GetFiles("/proc/self/fd"))
        {
            string? target = null;
            try { target = new FileInfo(fd).LinkTarget; } catch (IOException) { }
            Assert.False(target is not null && target.StartsWith(file, StringComparison.Ordinal), $"{fd} still holds {file}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<string> BuildAndDropAsync(ImageStore store)
    {
        IFileSystem root = await Image(store, big: false).GetRootFileSystemAsync();
        Assert.Equal("upper", Encoding.UTF8.GetString(await root.ReadFileAsync("/etc/name")));
        string line = System.IO.File.ReadLines("/proc/self/maps").First(l => l.Contains(Path.GetFullPath(store.RootsDirectory)) && l.EndsWith(".content (deleted)"));
        return line[line.IndexOf('/')..^" (deleted)".Length];
    }

    /// <summary>
    /// The bytes of every array the image or its store can reach. Counted by walking the objects, not as the growth of
    /// the process's heap: what other tests left behind is released whenever it is, seconds later too.
    /// </summary>
    static async Task<long> ManagedBytesHeldByAsync(ImageStore store)
    {
        IFileSystem root = await Image(store, big: true).GetRootFileSystemAsync();
        return ArrayBytesReachableFrom(store, root);
    }

    static long ArrayBytesReachableFrom(params object[] roots)
    {
        long bytes = 0;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>(roots);
        while (pending.TryPop(out object? o))
        {
            // Reflection's own objects lead to the whole process.
            if (o is string or Pointer or MemberInfo or Assembly or Module) continue;
            Type type = o.GetType();
            if (!type.IsValueType && !seen.Add(o)) continue;
            if (o is Array array)
            {
                Type element = type.GetElementType()!;
                if (element.IsPrimitive) bytes += Buffer.ByteLength(array);
                else if (!element.IsPointer && !element.IsEnum)
                {
                    foreach (object? item in array)
                    {
                        if (item is not null) pending.Push(item);
                    }
                }
                continue;
            }
            for (Type? t = type; t is not null; t = t.BaseType)
            {
                foreach (FieldInfo field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Type f = field.FieldType;
                    if (f.IsPrimitive || f.IsEnum || f.IsPointer || f.IsFunctionPointer || f.IsByRefLike) continue;
                    if (field.GetValue(o) is { } value) pending.Push(value);
                }
            }
        }
        return bytes;
    }

    [Fact]
    public async Task A_built_image_holds_its_tree_in_memory_not_its_bytes()
    {
        using ImageStore onDisk = Store();
        using ImageStore inMemory = Store(inMemory: true);

        long disk = await ManagedBytesHeldByAsync(onDisk);
        long memory = await ManagedBytesHeldByAsync(inMemory);

        Assert.True(memory >= Big, $"in memory: {memory / (1 << 20)} MiB held for a {Big >> 20} MiB image");
        Assert.True(disk < 4 << 20, $"on disk: {disk / (1 << 20)} MiB held for a {Big >> 20} MiB image");
    }
}

/// <summary>These build images of 64 MiB: not beside the tests that boot machines.</summary>
[CollectionDefinition(nameof(ImageContentOnDiskTests), DisableParallelization = true)]
public class ImageContentOnDiskCollection;
