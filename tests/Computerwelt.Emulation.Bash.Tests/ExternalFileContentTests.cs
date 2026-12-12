using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// A file whose bytes stay outside the tree (<see cref="ExternalFileContent"/>) reads as any other, is shared by a copy,
/// and is copied into the tree only by a write, which never reaches the external bytes.
/// </summary>
public sealed class ExternalFileContentTests
{
    private sealed class Bytes(byte[] data) : ExternalFileContent
    {
        public int Reads { get; private set; }

        public override int Length => data.Length;

        public override void Read(long offset, Span<byte> destination)
        {
            Reads++;
            data.AsSpan((int)offset, destination.Length).CopyTo(destination);
        }
    }

    private static readonly byte[] Text = "external bytes"u8.ToArray();

    [Fact]
    public async Task Reads_whole_and_in_part_and_stats_its_length()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteExternalFileAsync("/f", new Bytes(Text));

        Assert.Equal(Text, await fs.ReadFileAsync("/f"));
        var buffer = new byte[5];
        Assert.Equal(5, await fs.ReadAtAsync("/f", 9, buffer));
        Assert.Equal("bytes"u8.ToArray(), buffer);
        Assert.Equal(0, await fs.ReadAtAsync("/f", Text.Length, buffer));
        Assert.Equal(Text.Length, (await fs.StatAsync("/f")).Size);
        Assert.Equal(Text.Length, fs.GetUsage().TotalBytes);
    }

    [Fact]
    public async Task A_copy_shares_the_content_and_a_write_copies_it_in_without_touching_it()
    {
        var content = new Bytes(Text);
        var fs = new InMemoryFileSystem();
        await fs.WriteExternalFileAsync("/a", content);
        await fs.CopyAsync("/a", "/b");

        await fs.WriteAtAsync("/b", 0, "EXTERNAL"u8.ToArray());
        await fs.AppendFileAsync("/a", "!"u8.ToArray());

        Assert.Equal("EXTERNAL bytes"u8.ToArray(), await fs.ReadFileAsync("/b"));
        Assert.Equal("external bytes!"u8.ToArray(), await fs.ReadFileAsync("/a"));
        Assert.Equal("external bytes"u8.ToArray(), Text);
        Assert.Equal(2L * Text.Length + 1, fs.GetUsage().TotalBytes);
    }

    [Fact]
    public async Task Truncating_and_replacing_work_and_keep_the_accounting()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteExternalFileAsync("/f", new Bytes(Text));
        await fs.TruncateAsync("/f", 8);
        Assert.Equal("external"u8.ToArray(), await fs.ReadFileAsync("/f"));

        await fs.WriteExternalFileAsync("/f", new Bytes(Text));
        Assert.Equal(Text, await fs.ReadFileAsync("/f"));
        Assert.Equal(Text.Length, fs.GetUsage().TotalBytes);

        await fs.RemoveAsync("/f", recursive: false);
        Assert.Equal(0, fs.GetUsage().TotalBytes);
        Assert.Equal(0, fs.GetUsage().FileCount);
    }

    [Fact]
    public async Task Is_held_to_the_same_limits()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxFileBytes = 4 });
        await Assert.ThrowsAnyAsync<Exception>(async () => await fs.WriteExternalFileAsync("/f", new Bytes(Text)));
        Assert.False(await fs.ExistsAsync("/f"));
    }
}
