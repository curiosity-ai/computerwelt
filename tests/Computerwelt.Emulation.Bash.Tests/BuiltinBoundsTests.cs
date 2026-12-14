using System.IO.Compression;
using System.Text;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// What a builtin can be made to hold, loop on or throw is bounded: every case here used to run
/// past the timeout, allocate gigabytes, crash the process or throw a host exception out of
/// <see cref="Bash.ExecAsync(string, CancellationToken)"/>.
/// </summary>
public sealed class BuiltinBoundsTests
{
    private static Bash NewShell() => Bash.CreateBuilder().WithWorkingDirectory("/").Build();

    private static byte[] TarHeader(string name, string sizeOctal)
    {
        var block = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(block, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(block, 100);
        Encoding.ASCII.GetBytes(sizeOctal).CopyTo(block, 124);
        block[156] = (byte)'0';
        return block;
    }

    [Theory]
    [InlineData("37777776000")] // negative once cast to int: looped forever
    [InlineData("17777777777")] // int.MaxValue: a 2 GiB allocation
    [InlineData("12345zz")]     // not octal: a FormatException
    public async Task Tar_refuses_a_member_size_the_archive_cannot_hold(string size)
    {
        var bash = NewShell();
        await bash.FileSystem.WriteFileAsync("/x.tar", (byte[])[.. TarHeader("f", size), .. new byte[1024]]);
        ExecResult r = await bash.ExecAsync("tar -xf /x.tar; echo after=$?");
        Assert.Contains("after=2", r.Stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tar_decompresses_no_more_than_the_file_system_holds()
    {
        var raw = new MemoryStream();
        using (var gz = new GZipStream(raw, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var zeros = new byte[1 << 20];
            for (int i = 0; i < 200; i++) gz.Write(zeros); // 200 MiB of zeros, a few hundred KiB compressed
        }

        var bash = NewShell();
        await bash.FileSystem.WriteFileAsync("/bomb.tgz", raw.ToArray());
        ExecResult r = await bash.ExecAsync("tar -tzf /bomb.tgz");
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("resource limit exceeded", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tar_strips_a_leading_slash_and_refuses_dot_dot()
    {
        var bash = NewShell();
        byte[] Member(string name) => [.. TarHeader(name, "00000000002"), .. Encoding.ASCII.GetBytes("x\n"), .. new byte[510]];
        await bash.FileSystem.WriteFileAsync("/abs.tar", (byte[])[.. Member("/etc/abs"), .. new byte[1024]]);
        await bash.FileSystem.WriteFileAsync("/dot.tar", (byte[])[.. Member("a/../../escape"), .. new byte[1024]]);
        ExecResult r = await bash.ExecAsync("mkdir -p /d && cd /d && tar -xf /abs.tar && cat /d/etc/abs && test ! -e /etc/abs && tar -xf /dot.tar; echo after=$?");
        Assert.Contains("x\nafter=2", r.Stdout.ToString(), StringComparison.Ordinal);
        Assert.False(await bash.FileSystem.ExistsAsync("/escape"));
    }

    [Theory]
    [InlineData("printf '%500000000d' 1")]
    [InlineData("printf '%*d' 2000000000 1")]
    [InlineData("printf '%.99999999999s' x")]
    [InlineData("echo {1..100000000}")]
    [InlineData("x=a; for i in $(seq 40); do x=$x$x; done")]
    public async Task A_huge_value_is_refused_before_it_is_built(string script)
    {
        ExecResult r = await NewShell().ExecAsync(script);
        Assert.NotEqual(0, r.ExitCode);
        Assert.Contains("resource limit exceeded", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A range ending at long.MaxValue used to wrap its counter and never end.</summary>
    [Fact]
    public async Task A_range_up_to_the_largest_integer_ends()
    {
        ExecResult r = await NewShell().ExecAsync("echo {9223372036854775805..9223372036854775807}");
        Assert.Equal("9223372036854775805 9223372036854775806 9223372036854775807\n", r.Stdout.ToString());
    }

    [Fact]
    public async Task Shuf_draws_from_a_huge_range_without_building_it()
    {
        ExecResult r = await NewShell().ExecAsync("shuf -i 1-1000000000 -n 3 | wc -l");
        Assert.Equal("3\n", r.Stdout.ToString().TrimStart());
    }

    [Theory]
    [InlineData("jq -n 'def f: [.,.]|f; 1|f'")]
    [InlineData("yq -n 'def f: [.,.]|f; 1|f'")]
    public async Task A_recursive_jq_filter_ends_at_its_depth(string script)
    {
        ExecResult r = await NewShell().ExecAsync(script);
        Assert.Contains("max_jq_call_depth", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_takes_neither_deep_nesting_nor_a_long_chain_on_the_stack()
    {
        var bash = NewShell();
        string deep = string.Concat(Enumerable.Repeat("\\( ", 20000)) + "-name x" + string.Concat(Enumerable.Repeat(" \\)", 20000));
        await bash.FileSystem.WriteFileAsync("/deep", Encoding.UTF8.GetBytes(deep));
        ExecResult r = await bash.ExecAsync("eval \"find / $(cat /deep)\"");
        Assert.Contains("nested too deeply", r.Stderr.ToString(), StringComparison.Ordinal);
        string chain = string.Concat(Enumerable.Repeat("-name nomatch -o ", 50000)) + "-name deep";
        await bash.FileSystem.WriteFileAsync("/chain", Encoding.UTF8.GetBytes(chain));
        r = await bash.ExecAsync("find / -maxdepth 1 $(cat /chain)");
        Assert.Equal("/deep\n", r.Stdout.ToString());
    }

    [Theory]
    [InlineData("echo '2^100000000' | bc")]
    [InlineData("truncate -s 100G /f")]
    [InlineData("echo x | sed 'w /no/such/dir/f'")]
    public async Task A_builtin_failure_is_its_status_not_a_host_exception(string script)
    {
        ExecResult r = await NewShell().ExecAsync(script + "; echo after=$?");
        Assert.Matches("after=[1-9]", r.Stdout.ToString());
    }

    [Fact]
    public async Task A_growing_sed_loop_ends_at_the_work_limit()
    {
        var bash = Bash.CreateBuilder().WithWorkingDirectory("/").WithLimits(new ExecutionLimits { MaxWorkUnits = 10_000_000 }).Build();
        ExecResult r = await bash.ExecAsync("echo a | sed ':a;s/a/aa/;ba'");
        Assert.Contains("max_work_units", r.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Awk_dynamic_patterns_do_not_grow_the_shared_cache_without_bound()
    {
        var result = await NewShell().ExecAsync("""awk 'BEGIN { for (i = 0; i < 5000; i++) if ("x" ~ ("p" i)) n++; print n + 0 }'""");

        Assert.Equal("0\n", result.Stdout.ToString());
        Assert.True(Computerwelt.Emulation.Bash.Builtins.Awk.AwkRegexes.CachedCount <= Computerwelt.Emulation.Bash.Builtins.Awk.AwkRegexes.MaxCached);
    }

    [Fact]
    public async Task Process_substitution_names_are_numbered_per_session()
    {
        var first = NewShell();
        await first.ExecAsync("for i in 1 2 3 4 5; do cat <(true) >/dev/null; done");

        var second = await NewShell().ExecAsync("echo <(true)");

        Assert.Equal("/tmp/.bashkit-procsub-1\n", second.Stdout.ToString());
    }
}
