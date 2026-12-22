using System.Diagnostics;
using Computerwelt.Emulation.Bash;
using Xunit;

namespace Computerwelt.Tests;

/// <summary>
/// The shell's <c>python</c> command against what used to leave the sandbox: a .NET
/// exception reported as <c>python: &lt;host message&gt;</c>, a host stack overflow, a call
/// past the shell's timeout — and the shell's own filesystem as Python writes to it.
/// </summary>
public sealed class SandboxHardeningTests
{
    private static Bash NewSession() =>
        Bash.CreateBuilder()
            .WithWorkingDirectory("/")
            .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(3) })
            .WithPython()
            .Build();

    private static async Task<(int Status, string Stdout, string Stderr)> Python(string program)
    {
        var bash = NewSession();
        await bash.FileSystem.WriteFileAsync(VPath.Parse("/t.py"), System.Text.Encoding.UTF8.GetBytes(program));
        var result = await bash.ExecAsync("python3 /t.py");
        return (result.ExitCode, result.Stdout.ToString(), result.Stderr.ToString());
    }

    [Theory]
    [InlineData("chr(-1)", "ValueError: chr() arg not in range(0x110000)")]
    [InlineData("bytes([256])", "ValueError: bytes must be in range(0, 256)")]
    [InlineData("import re\nre.compile('(?P<n>a)(?P=nope)')", "PatternError: unknown group name 'nope'")]
    [InlineData("import itertools\nlist(itertools.combinations(range(5), -1))", "ValueError: r must be non-negative")]
    [InlineData("t = int\nfor i in range(300000): t = (t,)\nisinstance(1, t)", "RecursionError: maximum recursion depth exceeded")]
    [InlineData("import random\nrandom.randint(1, 0)", "ValueError: empty range in randrange(1, 1)")]
    public async Task A_host_failure_is_a_python_traceback_not_a_host_message(string program, string last)
    {
        var (status, _, stderr) = await Python(program);

        Assert.Equal(1, status);
        Assert.StartsWith("Traceback (most recent call last):", stderr, StringComparison.Ordinal);
        Assert.Equal(last, stderr.TrimEnd('\n').Split('\n')[^1]);
    }

    [Fact]
    public async Task A_quadratic_conversion_finishes_inside_the_shell_timeout()
    {
        var watch = Stopwatch.StartNew();
        var (status, stdout, stderr) = await Python("print(len(hex(10**1000000)), int('f' * 400000, 16).bit_length())");

        Assert.True(status == 0, stderr);
        Assert.Equal("830485 1600000\n", stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"ran {watch.Elapsed}");
    }

    [Fact]
    public async Task A_call_no_instruction_interrupts_ends_at_the_shell_timeout()
    {
        var watch = Stopwatch.StartNew();
        var (status, stdout, _) = await Python("x = (1 << 400000) - 1\nprint(pow(3, x, x - 2))");

        Assert.NotEqual(0, status);
        Assert.Equal(string.Empty, stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"ran {watch.Elapsed}");
    }

    [Fact]
    public async Task Output_past_the_python_limit_ends_the_command()
    {
        var bash = Bash.CreateBuilder().WithPython(new PythonOptions { MaxOutputCharacters = 10_000 }).Build();

        var result = await bash.ExecAsync("python -c \"while True: print('x' * 100)\"");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("output limit exceeded", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_error_that_cannot_describe_itself_is_still_reported_as_python_would()
    {
        var (status, _, stderr) = await Python("class X(Exception):\n    def __str__(s): raise ValueError('b')\nraise X()");

        Assert.Equal(1, status);
        Assert.Equal("X: <exception str() failed>", stderr.TrimEnd('\n').Split('\n')[^1]);
    }

    [Fact]
    public async Task A_path_with_a_nul_never_reaches_the_shell_filesystem()
    {
        var (status, stdout, stderr) = await Python("""
            import os
            try:
                open('/home/a\0b', 'w')
            except ValueError as e:
                print(e)
            print([n for n in os.listdir('/') if '\0' in n])
            """);

        Assert.True(status == 0, stderr);
        Assert.Equal("embedded null byte\n[]\n", stdout);
    }

    [Fact]
    public async Task Writing_past_the_end_of_a_shell_file_zero_fills_the_gap()
    {
        var (status, stdout, stderr) = await Python("""
            f = open('/x', 'wb')
            f.write(b'ab')
            f.seek(4)
            f.write(b'c')
            f.close()
            print(open('/x', 'rb').read())
            """);

        Assert.True(status == 0, stderr);
        Assert.Equal("b'ab\\x00\\x00c'\n", stdout);
    }
}
