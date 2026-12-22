using System.Diagnostics;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// The commands that walk a tree, over links that lead back into it: what they do with a link, and
/// that they stay within the run's budget.
/// </summary>
public sealed class TreeWalkTests
{
    /// <summary>
    /// A shell over a directory whose two links lead back to it: followed, they double the
    /// entries at every level.
    /// </summary>
    private static async Task<Bash> Tangled(long maxWork = 100_000_000)
    {
        var bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { MaxWorkUnits = maxWork, Timeout = TimeSpan.FromSeconds(3) })
            .Build();
        var made = await bash.ExecAsync("mkdir -p /d/sub; echo needle > /d/sub/f; ln -s /d /d/one; ln -s /d /d/two");
        Assert.Equal(0, made.ExitCode);
        return bash;
    }

    private static async Task<ExecResult> Promptly(Bash bash, string script)
    {
        var clock = Stopwatch.StartNew();

        // A walk that never looks at its budget is stopped here instead, and reported as one.
        using var stop = new CancellationTokenSource();
        var run = Task.Run(async () => await bash.ExecAsync(script, cancellationToken: stop.Token));
        var first = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));
        await stop.CancelAsync();
        Assert.Same(run, first);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
        return await run;
    }

    [Fact]
    public async Task Cp_r_copies_links_as_links()
    {
        var bash = await Tangled();
        var result = await Promptly(bash, "cp -r /d /e; echo $?; readlink /e/one; cat /e/sub/f; cp -r /d /e; echo $?");

        Assert.Equal("0\n/d\nneedle\n0\n", result.Stdout.ToString());
        Assert.Equal(FileType.Symlink, (await bash.FileSystem.StatLinkAsync("/e/two")).Type);
    }

    [Fact]
    public async Task Cp_r_does_not_multiply_a_tree_of_links()
    {
        // Sixteen directories, each with two links to the next: followed, 2^16 directories.
        var bash = Bash.CreateBuilder().Build();
        var fs = bash.FileSystem;

        for (var i = 16; i >= 0; i--)
        {
            await fs.CreateDirectoryAsync($"/d{i}", false);

            if (i < 16)
            {
                await fs.CreateSymlinkAsync($"/d{i + 1}", $"/d{i}/a");
                await fs.CreateSymlinkAsync($"/d{i + 1}", $"/d{i}/b");
            }
        }

        var before = fs.GetUsage().DirectoryCount;
        await Promptly(bash, "cp -r /d0 /copy");

        Assert.Equal(before + 1, fs.GetUsage().DirectoryCount);
    }

    [Fact]
    public async Task Cp_r_replaces_a_file_with_a_link_and_carries_on_past_an_error()
    {
        var bash = Bash.CreateBuilder().Build();
        var result = await Promptly(bash, """
            mkdir -p /s/z /t/s/a; echo x > /s/z/f; ln -s z/f /s/link; ln -s gone /s/a
            echo old > /t/s/link
            cp -r /s /t; echo $?
            readlink /t/s/link; cat /t/s/z/f
            """);

        Assert.Equal("1\nz/f\nx\n", result.Stdout.ToString());
        Assert.Contains("/s/a", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cp_r_into_itself_is_refused()
    {
        var bash = Bash.CreateBuilder().Build();
        var result = await Promptly(bash, "mkdir -p /d/sub; cp -r /d /d/sub; echo $?; ls /d/sub");

        Assert.Equal("1\n", result.Stdout.ToString());
        Assert.Contains("into itself", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chmod_R_leaves_links_alone()
    {
        var bash = await Tangled();
        var result = await Promptly(bash, "echo x > /out; chmod 644 /out; ln -s /out /d/out; ln -s gone /d/gone; chmod -R 700 /d; echo $?; stat -c %a /d/sub/f /out");

        Assert.Equal("0\n700\n644\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task Grep_r_does_not_follow_the_links_it_meets()
    {
        var bash = await Tangled();
        var result = await Promptly(bash, "grep -r needle /d; ln -s /d/sub /named; grep -r needle /named");

        Assert.Equal("/d/sub/f:needle\n/named/f:needle\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task Grep_R_follows_links_within_the_budget()
    {
        var plain = Bash.CreateBuilder().Build();
        var followed = await Promptly(plain, "mkdir /a /b; echo needle > /b/f; ln -s /b /a/l; grep -R needle /a");
        Assert.Equal("/a/l/f:needle\n", followed.Stdout.ToString());

        var result = await Promptly(await Tangled(maxWork: 5_000), "grep -R needle /d");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("max_work_units", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tree_lists_links_without_entering_them()
    {
        var bash = await Tangled();
        var result = await Promptly(bash, "ln -s gone /d/z; tree /d");

        Assert.Equal(
            "/d\n├── one\n├── sub\n│   └── f\n├── two\n└── z\n\n3 directories, 2 files\n",
            result.Stdout.ToString());
    }

    [Fact]
    public async Task Tar_holds_no_more_than_the_file_system_could()
    {
        var fs = new InMemoryFileSystem(new FsLimits { MaxTotalBytes = 10_000 });
        var bash = Bash.CreateBuilder().WithFileSystem(fs).Build();
        await fs.CreateDirectoryAsync("/d", false);
        await fs.WriteFileAsync("/d/f", new byte[4_000]);

        for (var i = 0; i < 5; i++)
        {
            await fs.CreateSymlinkAsync("f", $"/d/l{i}");
        }

        var result = await bash.ExecAsync("tar -cf - /d | wc -c; tar -cf - /d > /dev/null");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("tar:", result.Stderr.ToString(), StringComparison.Ordinal);
    }
}
