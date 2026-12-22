using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// The limits of <see cref="InMemoryFileSystem"/> on the routes around a plain write: renames,
/// paths through links, links and directories themselves, and block writes.
/// </summary>
public sealed class FileSystemLimitTests
{
    private static async Task<FileSystemErrorKind> Fails(Func<Task> op) =>
        (await Assert.ThrowsAsync<FileSystemException>(op)).FsKind;

    private static byte[] Bytes(int count) => new byte[count];

    // --- Renames and the quota ------------------------------------------------------------

    [Fact]
    public async Task A_file_renamed_onto_itself_stays_counted()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 100, MaxFiles = 2 });
        await fs.CreateDirectoryAsync("/d", false);
        await fs.WriteFileAsync("/d/f", Bytes(80));
        await fs.CreateSymlinkAsync("d", "/l");
        var before = fs.GetUsage();

        await fs.RenameAsync("/d/f", "/d/f");
        await fs.RenameAsync("/d/f", "/l/f"); // the same file, by another path

        Assert.Equal(before, fs.GetUsage());
        Assert.Equal(80, (await fs.StatAsync("/d/f")).Size);
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.AppendFileAsync("/d/f", Bytes(30))));
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.WriteFileAsync("/g", Bytes(1))));
    }

    [Fact]
    public async Task Mv_onto_itself_does_not_free_quota()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 100 });
        await fs.WriteFileAsync("/f", Bytes(80));
        var bash = Bash.CreateBuilder().WithFileSystem(fs).Build();

        await bash.ExecAsync("for i in 1 2 3; do mv /f /f; done");

        Assert.Equal(80, fs.GetUsage().TotalBytes);
        Assert.True(await fs.ExistsAsync("/f"));
    }

    [Fact]
    public async Task A_directory_does_not_move_into_itself_by_way_of_a_link()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/a/b", true);
        await fs.WriteFileAsync("/a/f", Bytes(5));
        await fs.CreateSymlinkAsync("/a", "/l");
        var before = fs.GetUsage();

        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.RenameAsync("/a", "/l/x")));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.RenameAsync("/a", "/l/b/x")));

        Assert.True(await fs.ExistsAsync("/a/f"));
        Assert.Equal(before, fs.GetUsage());
    }

    // --- Depth ------------------------------------------------------------------------------

    [Fact]
    public async Task A_rename_cannot_take_a_tree_past_the_depth_limit()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxDepth = 3 });
        await fs.CreateDirectoryAsync("/a/b", true);
        await fs.CreateDirectoryAsync("/x/y", true);

        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.RenameAsync("/x", "/a/b/x")));
        Assert.True(await fs.ExistsAsync("/x/y"));
        Assert.False(await fs.ExistsAsync("/a/b/x"));

        // What fits still moves, a tree already at the limit included.
        await fs.RenameAsync("/x/y", "/a/b/y");
        await fs.RenameAsync("/a", "/z");
        Assert.True(await fs.ExistsAsync("/z/b/y"));
    }

    [Fact]
    public async Task A_rename_through_a_link_counts_where_it_lands()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxDepth = 3 });
        await fs.CreateDirectoryAsync("/a/b/c", true);
        await fs.CreateSymlinkAsync("/a/b/c", "/l");
        await fs.WriteFileAsync("/f", Bytes(1));

        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.RenameAsync("/f", "/l/f")));
        Assert.True(await fs.ExistsAsync("/f"));
    }

    [Fact]
    public async Task Creating_through_a_link_counts_the_depth_of_the_real_directory()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxDepth = 3 });
        await fs.CreateDirectoryAsync("/a/b/c", true);
        await fs.CreateSymlinkAsync("/a/b/c", "/l");
        await fs.WriteFileAsync("/f", Bytes(1));

        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.CreateDirectoryAsync("/l/d", false)));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.CreateDirectoryAsync("/l/d", true)));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.WriteFileAsync("/l/f", Bytes(1))));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.AppendFileAsync("/l/f", Bytes(1))));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.CopyAsync("/f", "/l/f")));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.CreateSymlinkAsync("x", "/l/s")));
        Assert.Empty(await fs.ReadDirectoryAsync("/a/b/c"));
    }

    [Fact]
    public async Task A_rename_checks_the_length_of_the_new_name()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxNameLength = 8 });
        await fs.WriteFileAsync("/f", Bytes(1));

        await Fails(async () => await fs.RenameAsync("/f", "/" + new string('n', 9)));
        Assert.True(await fs.ExistsAsync("/f"));
    }

    [Fact]
    public async Task Removing_a_deep_tree_does_not_recurse_on_the_host_stack()
    {
        const int levels = 20_000;
        var fs = new InMemoryFileSystem(new FsLimits { MaxDepth = int.MaxValue, MaxDirectories = int.MaxValue });
        await fs.CreateDirectoryAsync(string.Concat(Enumerable.Repeat("/d", levels)), true);
        Assert.Equal(levels + 2, fs.GetUsage().DirectoryCount);

        // A small stack, so that a walk recursing once per level could not finish here.
        Exception? failure = null;
        var thread = new Thread(
            () => failure = Record.Exception(() => fs.RemoveAsync("/d", recursive: true).AsTask().GetAwaiter().GetResult()),
            maxStackSize: 256 * 1024);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Equal(2, fs.GetUsage().DirectoryCount);
    }

    // --- Directories and links ----------------------------------------------------------------

    [Fact]
    public async Task Directories_are_limited()
    {
        // `/` and `/tmp` are two of the four.
        var fs = new InMemoryFileSystem(new FsLimits { MaxDirectories = 4 });
        await fs.CreateDirectoryAsync("/a", false);
        await fs.CreateDirectoryAsync("/a/b", false);

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.CreateDirectoryAsync("/c", false)));
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.CreateDirectoryAsync("/c/d", true)));
        await fs.CreateDirectoryAsync("/a/b", true); // nothing to make

        await fs.RemoveAsync("/a", true);
        await fs.CreateDirectoryAsync("/c/d", true);
        Assert.Equal(4, fs.GetUsage().DirectoryCount);
    }

    [Fact]
    public void The_default_directory_limit_is_upstreams() => Assert.Equal(10_000, FsLimits.Default.MaxDirectories);

    [Fact]
    public async Task Links_count_as_files_and_their_targets_as_bytes()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxFiles = 2, MaxTotalBytes = 20 });
        await fs.CreateSymlinkAsync("0123456789", "/a");
        Assert.Equal(new FsUsage(10, 1, 2), fs.GetUsage());

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.CreateSymlinkAsync("0123456789a", "/b")));
        await fs.CreateSymlinkAsync("é", "/b"); // two bytes of UTF-8
        Assert.Equal(12, fs.GetUsage().TotalBytes);
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.CreateSymlinkAsync("x", "/c")));

        await fs.RenameAsync("/a", "/b"); // replaces a link
        Assert.Equal(new FsUsage(10, 1, 2), fs.GetUsage());
        await fs.RemoveAsync("/b", false);
        Assert.Equal(new FsUsage(0, 0, 2), fs.GetUsage());
    }

    [Fact]
    public async Task A_link_target_is_no_longer_than_a_path()
    {
        var fs = new InMemoryFileSystem();
        await Fails(async () => await fs.CreateSymlinkAsync(new string('x', 4097), "/l"));
        Assert.Equal(new FsUsage(0, 0, 2), fs.GetUsage());
        await fs.CreateSymlinkAsync(new string('x', 4096), "/l");
    }

    // --- Block writes -------------------------------------------------------------------------

    [Fact]
    public async Task A_truncated_file_gives_its_memory_back()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 1 << 20, MaxFileBytes = 1 << 20 });

        for (var i = 0; i < 8; i++)
        {
            await fs.WriteFileAsync($"/f{i}", ReadOnlyMemory<byte>.Empty);
            await fs.TruncateAsync($"/f{i}", 1 << 20);
            await fs.TruncateAsync($"/f{i}", 0);
        }

        Assert.Equal(0, fs.GetUsage().TotalBytes);
        Assert.Equal(0, fs.RetainedBytes);

        // Cut to a part of itself, the file keeps what is left and grows again as zeros.
        await fs.WriteAtAsync("/f0", 0, Enumerable.Repeat((byte)7, 1000).ToArray());
        await fs.TruncateAsync("/f0", 3);
        Assert.True(fs.RetainedBytes < 1000);
        await fs.TruncateAsync("/f0", 5);
        Assert.Equal([7, 7, 7, 0, 0], await fs.ReadFileAsync("/f0"));
    }

    [Fact]
    public async Task A_write_offset_near_the_end_of_long_cannot_wrap_past_the_size_check()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/f", new byte[] { 1, 2, 3 });

        Assert.Equal(
            FileSystemErrorKind.QuotaExceeded,
            await Fails(async () => await fs.WriteAtAsync("/f", long.MaxValue - 1, Bytes(16))));
        Assert.Equal([1, 2, 3], await fs.ReadFileAsync("/f"));
    }
}
