using Computerwelt.Emulation.Bash;
using Xunit;

namespace Computerwelt.Tests;

/// <summary>What a Python program is told when the shell's filesystem refuses it: the refusal, not "no such file".</summary>
public sealed class FileSystemErrorTests
{
    private static async Task<string> Python(IFileSystem fileSystem, string source)
    {
        var bash = Emulation.Bash.Bash.CreateBuilder().WithFileSystem(fileSystem).WithPython().Build();
        var result = await bash.ExecAsync($"python - <<'EOF'\nimport os\n{source}\nEOF");
        Assert.Equal(string.Empty, result.Stderr.ToString());
        return result.Stdout.ToString();
    }

    private static string Try(string call) => $"""
        try:
            {call}
            print('done')
        except OSError as e:
            print(type(e).__name__, e)

        """;

    private static async Task<InMemoryFileSystem> Tree()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/d/full", true);
        await fs.CreateDirectoryAsync("/d/empty", true);
        await fs.WriteFileAsync("/d/f", "x"u8.ToArray());
        await fs.WriteFileAsync("/d/full/g", "y"u8.ToArray());
        return fs;
    }

    [Fact]
    public async Task A_read_only_filesystem_says_so()
    {
        var fs = new ReadOnlyFileSystem(await Tree());

        Assert.Equal(
            """
            OSError [Errno 30] Read-only file system: '/d/f'
            OSError [Errno 30] Read-only file system: '/d/empty'
            OSError [Errno 30] Read-only file system: '/d/f'

            """,
            await Python(fs, Try("os.remove('/d/f')") + Try("os.rmdir('/d/empty')") + Try("os.rename('/d/f', '/d/h')")));
    }

    [Fact]
    public async Task A_directory_that_is_not_empty_is_not_missing()
    {
        Assert.Equal(
            """
            OSError [Errno 39] Directory not empty: '/d/full'
            OSError [Errno 39] Directory not empty: '/d/full'
            IsADirectoryError [Errno 21] Is a directory: '/d/full'

            """,
            await Python(await Tree(), Try("os.rmdir('/d/full')") + Try("os.rename('/d/empty', '/d/full')") + Try("open('/d/full').read()")));
    }

    [Fact]
    public async Task Remove_is_for_files_and_rmdir_for_directories()
    {
        var fs = await Tree();
        await fs.CreateSymlinkAsync("empty", "/d/link");

        Assert.Equal(
            """
            IsADirectoryError [Errno 21] Is a directory: '/d/empty'
            NotADirectoryError [Errno 20] Not a directory: '/d/f'
            NotADirectoryError [Errno 20] Not a directory: '/d/link'
            done
            FileNotFoundError [Errno 2] No such file or directory: '/d/none'
            FileNotFoundError [Errno 2] No such file or directory: '/d/none'

            """,
            await Python(fs,
                Try("os.remove('/d/empty')") + Try("os.rmdir('/d/f')") + Try("os.rmdir('/d/link')") + Try("os.remove('/d/link')")
                + Try("os.remove('/d/none')") + Try("os.rmdir('/d/none')")));

        Assert.True(await fs.ExistsAsync("/d/empty"));
        Assert.True(await fs.ExistsAsync("/d/f"));
    }

    [Fact]
    public async Task A_missing_source_or_a_loop_of_links_is_named_for_what_it_is()
    {
        var fs = await Tree();
        await fs.CreateSymlinkAsync("loop", "/d/loop");

        Assert.Equal(
            """
            FileNotFoundError [Errno 2] No such file or directory: '/d/none'
            OSError [Errno 40] Too many levels of symbolic links: '/d/loop/x'

            """,
            await Python(fs, Try("os.rename('/d/none', '/d/x')") + Try("os.remove('/d/loop/x')")));
    }
}
