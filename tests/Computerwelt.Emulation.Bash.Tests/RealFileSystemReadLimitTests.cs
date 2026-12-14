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
}
