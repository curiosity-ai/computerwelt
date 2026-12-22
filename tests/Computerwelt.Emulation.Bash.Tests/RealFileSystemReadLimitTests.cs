using System.Runtime.InteropServices;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// What <see cref="RealFileSystem"/> refuses to read: special files, files past the size
/// limit, and sizes a script chose so that their sum wraps.
/// </summary>
public sealed class RealFileSystemReadLimitTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cw-realfs-limits-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private static async Task<FileSystemErrorKind> Fails(Func<Task> op) =>
        (await Assert.ThrowsAsync<FileSystemException>(op)).FsKind;

    [Fact]
    public async Task A_fifo_under_the_root_is_refused_rather_than_blocking_forever()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.Equal(0, MakeFifo(Path.Combine(_root, "pipe"), Convert.ToUInt32("644", 8)));
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite);

        // Each of these opened the FIFO and waited for a writer that never comes.
        var read = Task.Run(async () => await Fails(async () => await fs.ReadFileAsync("/pipe")));
        var readAt = Task.Run(async () => await Fails(async () => await fs.ReadAtAsync("/pipe", 0, new byte[4])));
        var append = Task.Run(async () => await Fails(async () => await fs.AppendFileAsync("/pipe", "x"u8.ToArray())));

        var all = Task.WhenAll(read, readAt, append);
        Assert.Same(all, await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.All(await all, kind => Assert.Equal(FileSystemErrorKind.InvalidArgument, kind));
    }

    [Fact]
    public async Task A_shell_reading_a_fifo_gets_an_error_not_a_hang()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.Equal(0, MakeFifo(Path.Combine(_root, "pipe"), Convert.ToUInt32("644", 8)));
        var bash = Bash.CreateBuilder().WithFileSystem(new RealFileSystem(_root)).Build();

        var run = bash.ExecAsync("cat /pipe; echo \"status $?\"").AsTask();
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal("status 1\n", (await run).Stdout.ToString());
    }

    [Fact]
    public async Task A_read_is_held_to_the_file_size_limit()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "big"), new byte[4096]);
        var fs = new RealFileSystem(_root, limits: new FsLimits { MaxFileBytes = 1024 });

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.ReadFileAsync("/big")));
    }

    [Fact]
    public async Task A_read_within_the_limit_returns_the_whole_file()
    {
        var content = Enumerable.Range(0, 200_000).Select(static i => (byte)i).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_root, "data"), content);
        var fs = new RealFileSystem(_root, limits: new FsLimits { MaxFileBytes = 1_000_000 });

        Assert.Equal(content, await fs.ReadFileAsync("/data"));
    }

    [Fact]
    public async Task A_write_offset_near_the_end_of_long_cannot_wrap_past_the_size_check()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "f"), [1, 2, 3]);
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite, new FsLimits { MaxFileBytes = 1024 });

        Assert.Equal(
            FileSystemErrorKind.QuotaExceeded,
            await Fails(async () => await fs.WriteAtAsync("/f", long.MaxValue - 1, new byte[16])));
        Assert.Equal(3, new FileInfo(Path.Combine(_root, "f")).Length);
    }

    [Fact]
    public async Task Copying_a_fifo_is_refused_rather_than_blocking_forever()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.Equal(0, MakeFifo(Path.Combine(_root, "pipe"), Convert.ToUInt32("644", 8)));
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite);

        var copy = Task.Run(async () => await Fails(async () => await fs.CopyAsync("/pipe", "/copy")));
        Assert.Same(copy, await Task.WhenAny(copy, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(FileSystemErrorKind.InvalidArgument, await copy);
        Assert.Equal(["pipe"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_copy_is_held_to_the_file_size_limit_whatever_the_host_reports()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "big"), new byte[4096]);
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite, new FsLimits { MaxFileBytes = 1024 });

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.CopyAsync("/big", "/copy")));
        Assert.Equal(["big"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));

        if (OperatingSystem.IsLinux())
        {
            // procfs reports its files as empty, and they are not.
            var proc = new RealFileSystem("/proc/self", limits: new FsLimits { MaxFileBytes = 16 });
            Assert.Equal(0, new FileInfo("/proc/self/status").Length);
            Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await proc.ReadFileAsync("/status")));
        }
    }

    [Fact]
    public async Task A_copy_keeps_the_bytes_and_the_permissions()
    {
        var content = Enumerable.Range(0, 200_000).Select(static i => (byte)i).ToArray();
        var source = Path.Combine(_root, "from");
        await File.WriteAllBytesAsync(source, content);
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite);
        await fs.ChangeModeAsync("/from", Convert.ToInt32("750", 8));

        await fs.CopyAsync("/from", "/to");

        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root, "to")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(File.GetUnixFileMode(source), File.GetUnixFileMode(Path.Combine(_root, "to")));
        }
    }

    [Fact]
    public async Task A_refused_append_leaves_no_file()
    {
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite, new FsLimits { MaxFileBytes = 4 });

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.AppendFileAsync("/new", new byte[5])));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        await fs.AppendFileAsync("/new", new byte[3]);
        Assert.Equal(FileSystemErrorKind.QuotaExceeded, await Fails(async () => await fs.AppendFileAsync("/new", new byte[2])));
        Assert.Equal(3, new FileInfo(Path.Combine(_root, "new")).Length);
    }

    [Fact]
    public async Task Depth_is_counted_where_a_path_lands()
    {
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite, RealFileSystem.Unlimited with { MaxDepth = 3 });
        await fs.CreateDirectoryAsync("/a/b/c", true);
        await fs.CreateDirectoryAsync("/x/y", true);
        await fs.CreateSymlinkAsync("a/b/c", "/l");

        await Fails(async () => await fs.CreateDirectoryAsync("/l/d", false));
        await Fails(async () => await fs.WriteFileAsync("/l/f", new byte[1]));
        await Fails(async () => await fs.RenameAsync("/x/y", "/l/y"));
        await Fails(async () => await fs.RenameAsync("/x", "/a/b/x"));
        Assert.True(Directory.Exists(Path.Combine(_root, "x", "y")));

        await fs.RenameAsync("/x/y", "/a/b/y");
        await fs.RenameAsync("/a", "/z");
        Assert.True(Directory.Exists(Path.Combine(_root, "z", "b", "c")));
    }

    [Fact]
    public async Task A_host_error_does_not_name_the_host_path()
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "f"), [1]);
        var fs = new RealFileSystem(_root, RealFileSystemMode.ReadWrite);

        // Past what any host file system stores: the host's own refusals, which no limit here made.
        foreach (var change in new Func<Task>[]
        {
            async () => await fs.TruncateAsync("/f", long.MaxValue),
            async () => await fs.WriteAtAsync("/f", long.MaxValue - 16, new byte[8]),
        })
        {
            var error = await Assert.ThrowsAsync<FileSystemException>(change);

            Assert.DoesNotContain(_root, error.Message, StringComparison.Ordinal);
            Assert.StartsWith("/f: ", error.Message, StringComparison.Ordinal);
        }
    }
}
