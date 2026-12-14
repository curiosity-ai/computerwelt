using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Tests;

public class LayerArchiveTests
{
    static MemoryStream Layer(params (string Path, string? Content)[] entries)
    {
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach ((string path, string? content) in entries)
            {
                if (content is null)
                {
                    w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, path) { Mode = (UnixFileMode)0b111_101_101 });
                    continue;
                }
                var e = new PaxTarEntry(TarEntryType.RegularFile, path)
                {
                    Mode = (UnixFileMode)0b110_100_100,
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                };
                w.WriteEntry(e);
            }
        }
        var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true)) raw.WriteTo(z);
        gz.Position = 0;
        return gz;
    }

    static async Task<string> Read(IFileSystem fs, string path) =>
        Encoding.UTF8.GetString(await fs.ReadFileAsync(VPath.Parse(path)));

    /// <summary>
    /// The hidden content file counts every byte a layer wrote, replaced files included: a small
    /// layer repeating one large path once grew it without bound while the image stayed small.
    /// </summary>
    [Fact]
    public async Task Rewriting_one_path_cannot_grow_the_content_file_past_its_cap()
    {
        string dir = Directory.CreateTempSubdirectory("layer-cap-").FullName;
        try
        {
            using ImageContentFile contents = ImageContentFile.Create(dir, maxLength: 3 * 1024);
            var fs = new InMemoryFileSystem();
            string big = new('x', 1024);
            var e = await Assert.ThrowsAsync<IOException>(() => LayerArchive.ApplyAsync(Layer([.. Enumerable.Repeat(("f", (string?)big), 8)]), fs, contents, CancellationToken.None));
            Assert.Contains("more than", e.Message, StringComparison.Ordinal);
            Assert.True(contents.Length <= 3 * 1024, contents.Length.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Whiteouts_remove_and_opaque_directories_hide_the_layers_below()
    {
        var fs = new InMemoryFileSystem();
        await LayerArchive.ApplyAsync(Layer(("a/", null), ("a/x", "x"), ("a/y", "y"), ("b/", null), ("b/old", "old")), fs);
        LayerApplyResult top = await LayerArchive.ApplyAsync(Layer(("a/.wh.x", ""), ("b/", null), ("b/.wh..wh..opq", ""), ("b/new", "new")), fs);

        Assert.False(await fs.ExistsAsync(VPath.Parse("/a/x")));
        Assert.Equal("y", await Read(fs, "/a/y"));
        Assert.False(await fs.ExistsAsync(VPath.Parse("/b/old")));
        Assert.Equal("new", await Read(fs, "/b/new"));
        Assert.Equal(2, top.Whiteouts);
    }

    [Fact]
    public async Task An_opaque_marker_keeps_what_the_same_layer_adds()
    {
        var fs = new InMemoryFileSystem();
        await LayerArchive.ApplyAsync(Layer(("d/", null), ("d/old", "old")), fs);
        // The marker after the new file: order inside a layer does not matter.
        await LayerArchive.ApplyAsync(Layer(("d/", null), ("d/new", "new"), ("d/.wh..wh..opq", "")), fs);
        Assert.False(await fs.ExistsAsync(VPath.Parse("/d/old")));
        Assert.Equal("new", await Read(fs, "/d/new"));
    }

    [Fact]
    public async Task Skips_a_path_that_climbs_out()
    {
        var fs = new InMemoryFileSystem();
        LayerApplyResult r = await LayerArchive.ApplyAsync(Layer(("../escape", "x"), ("ok", "ok")), fs);
        Assert.Equal(1, r.Skipped);
        Assert.False(await fs.ExistsAsync(VPath.Parse("/escape")));
        Assert.Equal("ok", await Read(fs, "/ok"));
    }

    [Fact]
    public async Task Reads_owner_ids_in_base_256()
    {
        // GNU tar writes ids that do not fit in octal in base 256; npm tarballs carry them.
        var raw = new MemoryStream();
        using (var w = new TarWriter(raw, TarEntryFormat.Ustar, leaveOpen: true))
        {
            w.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "f") { DataStream = new MemoryStream("hi"u8.ToArray()) });
        }
        byte[] tar = raw.ToArray();
        byte[] big = [0x80, 0, 0, 0, 0x80, 0x2a, 0xd0, 0xbb];
        big.CopyTo(tar, 108);
        big.CopyTo(tar, 116);
        tar.AsSpan(148, 8).Fill((byte)' ');
        int sum = 0;
        foreach (byte b in tar.AsSpan(0, 512)) sum += b;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, 148);

        // Whether TarReader alone accepts such a header depends on the runtime (.NET 11's does, earlier ones overflowed),
        // so what is pinned is ours: the layer applies, through TarHeaderStream, on any of them.
        var fs = new InMemoryFileSystem();
        await LayerArchive.ApplyAsync(new MemoryStream(tar), fs);
        Assert.Equal("hi", await Read(fs, "/f"));
    }
}
