using System.Text;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>Ports of upstream <c>fs/realfs.rs</c>'s tests, and the containment this port adds.</summary>
public sealed class RealFileSystemTests : IDisposable
{
    private readonly string _top = Directory.CreateTempSubdirectory("cw-realfs-").FullName;

    private string Root => Path.Combine(_top, "root");

    private string Outside => Path.Combine(_top, "outside");

    public RealFileSystemTests()
    {
        Directory.CreateDirectory(Path.Combine(Root, "subdir"));
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Path.Combine(Root, "hello.txt"), "hello world");
        File.WriteAllText(Path.Combine(Root, "subdir", "nested.txt"), "nested content");
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "secret");
    }

    public void Dispose() => Directory.Delete(_top, true);

    private RealFileSystem Fs(RealFileSystemMode mode = RealFileSystemMode.ReadOnly, FsLimits? limits = null) => new(Root, mode, limits);

    private static async Task<FileSystemErrorKind> Fails(Func<Task> op) => (await Assert.ThrowsAsync<FileSystemException>(op)).FsKind;

    [Fact]
    public async Task Reads_files_directories_and_metadata()
    {
        var fs = Fs();
        Assert.Equal("hello world", Encoding.UTF8.GetString(await fs.ReadFileAsync("/hello.txt")));
        Assert.Equal("nested content", Encoding.UTF8.GetString(await fs.ReadFileAsync("/subdir/nested.txt")));
        Assert.Equal(["hello.txt", "subdir"], (await fs.ReadDirectoryAsync("/")).Select(e => e.Name));
        Assert.True((await fs.StatAsync("/subdir")).IsDirectory);
        Assert.Equal(11, (await fs.StatAsync("/hello.txt")).Size);
        Assert.True(await fs.ExistsAsync("/hello.txt"));
        Assert.False(await fs.ExistsAsync("/nope"));
    }

    [Fact]
    public async Task Readonly_rejects_every_change()
    {
        var fs = Fs();
        Assert.Equal(FileSystemErrorKind.ReadOnly, await Fails(async () => await fs.WriteFileAsync("/x", "x"u8.ToArray())));
        Assert.Equal(FileSystemErrorKind.ReadOnly, await Fails(async () => await fs.CreateDirectoryAsync("/d", false)));
        Assert.Equal(FileSystemErrorKind.ReadOnly, await Fails(async () => await fs.RemoveAsync("/hello.txt", false)));
        Assert.Equal(FileSystemErrorKind.ReadOnly, await Fails(async () => await fs.WriteAtAsync("/hello.txt", 0, "x"u8.ToArray())));
        Assert.True(File.Exists(Path.Combine(Root, "hello.txt")));
    }

    [Fact]
    public async Task Readwrite_writes_appends_renames_copies_and_removes()
    {
        var fs = Fs(RealFileSystemMode.ReadWrite);
        await fs.WriteFileAsync("/new.txt", "new"u8.ToArray());
        await fs.AppendFileAsync("/new.txt", "er"u8.ToArray());
        await fs.CreateDirectoryAsync("/a/b", true);
        await fs.RenameAsync("/new.txt", "/a/b/moved.txt");
        await fs.CopyAsync("/a/b/moved.txt", "/copy.txt");
        await fs.WriteAtAsync("/copy.txt", 2, "XY"u8.ToArray());
        await fs.TruncateAsync("/copy.txt", 3);
        Assert.Equal("newer", File.ReadAllText(Path.Combine(Root, "a", "b", "moved.txt")));
        Assert.Equal("neX", File.ReadAllText(Path.Combine(Root, "copy.txt")));
        var buffer = new byte[8];
        Assert.Equal(2, await fs.ReadAtAsync("/a/b/moved.txt", 3, buffer));
        Assert.Equal("er", Encoding.UTF8.GetString(buffer, 0, 2));
        Assert.Equal(FileSystemErrorKind.DirectoryNotEmpty, await Fails(async () => await fs.RemoveAsync("/a", false)));
        await fs.RemoveAsync("/a", true);
        Assert.False(Directory.Exists(Path.Combine(Root, "a")));
    }

    [Theory]
    [InlineData("/../../../etc/passwd")]
    [InlineData("/../../etc/shadow")]
    [InlineData("/subdir/../../etc/passwd")]
    [InlineData("/./../../etc/passwd")]
    [InlineData("/../outside/secret.txt")]
    public async Task Traversal_stays_under_the_root(string path)
    {
        var fs = Fs();
        Assert.Equal(FileSystemErrorKind.NotFound, await Fails(async () => await fs.ReadFileAsync(path)));
    }

    [Fact]
    public async Task Links_out_of_the_root_resolve_inside_it()
    {
        File.CreateSymbolicLink(Path.Combine(Root, "abs"), Outside);
        File.CreateSymbolicLink(Path.Combine(Root, "rel"), "../outside");
        var fs = Fs(RealFileSystemMode.ReadWrite);
        foreach (var path in new[] { "/abs/secret.txt", "/rel/secret.txt" })
        {
            Assert.Equal(FileSystemErrorKind.NotFound, await Fails(async () => await fs.ReadFileAsync(path)));
            await Assert.ThrowsAsync<FileSystemException>(async () => await fs.WriteFileAsync(path.Replace("secret", "pwned", StringComparison.Ordinal), "x"u8.ToArray()));
        }

        Assert.Equal(["secret.txt"], Directory.GetFiles(Outside).Select(Path.GetFileName));

        // A link to the root's own absolute path name lands where the root says it does.
        File.CreateSymbolicLink(Path.Combine(Root, "inside"), "/subdir");
        Assert.Equal("nested content", Encoding.UTF8.GetString(await fs.ReadFileAsync("/inside/nested.txt")));
    }

    [Fact]
    public async Task Symlinks_that_could_escape_are_refused()
    {
        var fs = Fs(RealFileSystemMode.ReadWrite);
        File.CreateSymbolicLink(Path.Combine(Root, "link"), Outside);
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.CreateSymlinkAsync("/etc/passwd", "/a")));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.CreateSymlinkAsync("../../../etc/passwd", "/subdir/b")));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.CreateSymlinkAsync("link/secret.txt", "/c")));
        await fs.CreateSymlinkAsync("subdir/nested.txt", "/ok");
        Assert.Equal("subdir/nested.txt", await fs.ReadSymlinkAsync("/ok"));
        Assert.True((await fs.StatLinkAsync("/ok")).IsSymlink);
        Assert.True((await fs.StatAsync("/ok")).IsFile);
        Assert.Equal("nested content", Encoding.UTF8.GetString(await fs.ReadFileAsync("/ok")));
    }

    [Fact]
    public async Task Writes_through_a_leaf_symlink_are_refused()
    {
        File.CreateSymbolicLink(Path.Combine(Root, "dangling"), Path.Combine(Outside, "newfile.txt"));
        File.CreateSymbolicLink(Path.Combine(Root, "victim-link"), "hello.txt");
        var fs = Fs(RealFileSystemMode.ReadWrite);
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.WriteFileAsync("/dangling", "x"u8.ToArray())));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.AppendFileAsync("/dangling", "x"u8.ToArray())));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.CopyAsync("/hello.txt", "/dangling")));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.WriteFileAsync("/victim-link", "x"u8.ToArray())));
        Assert.False(File.Exists(Path.Combine(Outside, "newfile.txt")));
        Assert.Equal("hello world", File.ReadAllText(Path.Combine(Root, "hello.txt")));
    }

    [Fact]
    public async Task Removing_a_link_never_removes_its_target()
    {
        File.CreateSymbolicLink(Path.Combine(Root, "dir_link"), "subdir");
        File.CreateSymbolicLink(Path.Combine(Root, "escape_link"), Outside);
        var fs = Fs(RealFileSystemMode.ReadWrite);
        await fs.RemoveAsync("/dir_link", true);
        await fs.RemoveAsync("/escape_link", true);
        Assert.True(File.Exists(Path.Combine(Root, "subdir", "nested.txt")));
        Assert.True(File.Exists(Path.Combine(Outside, "secret.txt")));
    }

    [Fact]
    public async Task Limits_are_enforced_not_advisory()
    {
        var fs = Fs(RealFileSystemMode.ReadWrite, RealFileSystem.Unlimited with { MaxFileBytes = 10, MaxDepth = 2 });
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.WriteFileAsync("/big", new byte[11])));
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.WriteAtAsync("/hello.txt", 5, new byte[6])));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.CreateDirectoryAsync("/a/b/c", true)));
        Assert.False(File.Exists(Path.Combine(Root, "big")));
        Assert.False(Directory.Exists(Path.Combine(Root, "a", "b", "c")));
    }

    [Fact]
    public async Task A_host_link_out_of_the_root_cannot_be_moved()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Making a link needs a privilege there.
        }

        var fs = Fs(RealFileSystemMode.ReadWrite);
        File.CreateSymbolicLink(Path.Combine(Root, "abs"), Outside);
        File.CreateSymbolicLink(Path.Combine(Root, "up"), "../outside");
        await fs.CreateDirectoryAsync("/sub2", false);
        await fs.CreateSymlinkAsync("abs/x", "/sub2/through"); // names nothing there
        await fs.CreateSymlinkAsync("nested.txt", "/subdir/fine");

        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.RenameAsync("/abs", "/subdir/abs")));
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.RenameAsync("/up", "/up2")));

        // Harmless where it was made, and through the host's link where it would go.
        Assert.Equal(FileSystemErrorKind.PermissionDenied, await Fails(async () => await fs.RenameAsync("/sub2/through", "/through")));

        await fs.RenameAsync("/subdir/fine", "/subdir/moved");
        Assert.Equal("nested.txt", await fs.ReadSymlinkAsync("/subdir/moved"));
        await fs.RemoveAsync("/abs", false);
        Assert.True(File.Exists(Path.Combine(Outside, "secret.txt")));
    }

    [Fact]
    public async Task A_change_waits_for_an_operation_another_instance_has_begun()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Making a link needs a privilege there.
        }

        // The same directory by another name, as a second session might be given it.
        var alias = Path.Combine(_top, "alias");
        Directory.CreateSymbolicLink(alias, _top);
        var reader = Fs();
        var writer = new RealFileSystem(Path.Combine(alias, "root"), RealFileSystemMode.ReadWrite);

        using var resolved = new ManualResetEventSlim();
        using var carryOn = new ManualResetEventSlim();
        reader.Resolved = () =>
        {
            resolved.Set();
            carryOn.Wait(TimeSpan.FromSeconds(30));
        };

        var read = Task.Run(async () => await reader.ReadFileAsync("/subdir/nested.txt"));
        Assert.True(resolved.Wait(TimeSpan.FromSeconds(30)));

        // Between the check of a path and its use, nothing moves it.
        var move = Task.Run(async () => await writer.RenameAsync("/subdir", "/gone"));
        var first = await Task.WhenAny(move, Task.Delay(TimeSpan.FromMilliseconds(500)));
        carryOn.Set();

        Assert.NotSame(move, first);
        Assert.Equal("nested content", Encoding.UTF8.GetString(await read));
        await move;
        Assert.True(Directory.Exists(Path.Combine(Root, "gone")));
    }

    [Theory]
    [InlineData("NUL")]
    [InlineData("con")]
    [InlineData("Com1.txt")]
    [InlineData("LPT9 .log")]
    [InlineData("COM\u00b9")]
    [InlineData("CONOUT$")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData(".. ")]
    [InlineData("...")]
    public async Task A_name_windows_reads_as_another_is_refused_there(string name)
    {
        Assert.True(RealFileSystem.IsReinterpretedByWindows(name));

        if (OperatingSystem.IsWindows())
        {
            var fs = Fs(RealFileSystemMode.ReadWrite);
            Assert.Equal(FileSystemErrorKind.InvalidArgument, await Fails(async () => await fs.WriteFileAsync(VPath.Root.Join(name), new byte[1])));
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("com10")]
    [InlineData("com")]
    [InlineData(".bashrc")]
    [InlineData("a.nul")]
    [InlineData("console")]
    public void An_ordinary_name_is_not(string name) => Assert.False(RealFileSystem.IsReinterpretedByWindows(name));
}

public sealed class ReadOnlyFileSystemTests
{
    [Fact]
    public async Task Reads_through_and_refuses_every_change()
    {
        var inner = new InMemoryFileSystem();
        await inner.WriteFileAsync("/f", "data"u8.ToArray());
        var fs = new ReadOnlyFileSystem(inner);
        Assert.Equal("data", Encoding.UTF8.GetString(await fs.ReadFileAsync("/f")));
        var buffer = new byte[2];
        Assert.Equal(2, await fs.ReadAtAsync("/f", 2, buffer));
        Assert.Equal("ta", Encoding.UTF8.GetString(buffer));
        var error = await Assert.ThrowsAsync<FileSystemException>(async () => await fs.WriteFileAsync("/f", "x"u8.ToArray()));
        Assert.Equal(FileSystemErrorKind.ReadOnly, error.FsKind);
        await Assert.ThrowsAsync<FileSystemException>(async () => await fs.RemoveAsync("/f", false));
        await Assert.ThrowsAsync<FileSystemException>(async () => await fs.WriteAtAsync("/f", 0, "x"u8.ToArray()));
        Assert.Equal("readonly", fs.BackendKind);
        Assert.Equal("data", Encoding.UTF8.GetString(await inner.ReadFileAsync("/f")));
    }
}

public sealed class InMemoryRandomAccessTests
{
    [Fact]
    public async Task Writes_in_place_grow_with_zeros_and_truncate()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/f", "abc"u8.ToArray());
        await fs.WriteAtAsync("/f", 5, "xy"u8.ToArray());
        Assert.Equal("abc\0\0xy"u8.ToArray(), await fs.ReadFileAsync("/f"));
        await fs.TruncateAsync("/f", 2);
        await fs.TruncateAsync("/f", 4);
        Assert.Equal("ab\0\0"u8.ToArray(), await fs.ReadFileAsync("/f"));
        Assert.Equal(4, fs.GetUsage().TotalBytes);

        // Block by block, as a 9p client writes.
        await fs.WriteFileAsync("/g", ReadOnlyMemory<byte>.Empty);
        var expected = new StringBuilder();
        for (var i = 0; i < 100; i++)
        {
            var block = $"{i,10}";
            await fs.WriteAtAsync("/g", i * 10L, Encoding.ASCII.GetBytes(block));
            expected.Append(block);
        }

        Assert.Equal(expected.ToString(), Encoding.ASCII.GetString(await fs.ReadFileAsync("/g")));
        Assert.Equal(1004, fs.GetUsage().TotalBytes);
    }

    [Fact]
    public async Task Block_writes_respect_the_limits()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxFileBytes = 8, MaxTotalBytes = 11 });
        await fs.WriteFileAsync("/a", new byte[4]);
        await fs.WriteFileAsync("/b", new byte[4]);
        var tooBig = await Assert.ThrowsAsync<FileSystemException>(async () => await fs.WriteAtAsync("/a", 4, new byte[5]));
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, tooBig.FsKind);
        var full = await Assert.ThrowsAsync<FileSystemException>(async () => await fs.TruncateAsync("/a", 8));
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, full.FsKind);
        Assert.Equal(4, (await fs.StatAsync("/a")).Size);

        var buffer = new byte[16];
        Assert.Equal(4, await fs.ReadAtAsync("/a", 0, buffer));
        Assert.Equal(0, await fs.ReadAtAsync("/a", 9, buffer));
        await Assert.ThrowsAsync<FileSystemException>(async () => await fs.WriteAtAsync("/missing", 0, new byte[1]));
    }
}
