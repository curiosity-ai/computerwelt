using System.Diagnostics;
using Computerwelt.Emulation.Bash;
using Xunit;

namespace Computerwelt.Tests;

/// <summary>
/// The shell's <c>python</c> command under the limits that used to end the host instead:
/// the shell's timeout inside a long builtin, the memory limit, and source nested deeply
/// enough to overflow the host stack.
/// </summary>
public sealed class ResourceLimitTests
{
    private static Bash NewSession(ExecutionLimits? limits = null)
    {
        var builder = Bash.CreateBuilder().WithWorkingDirectory("/").WithPython();
        return (limits is null ? builder : builder.WithLimits(limits)).Build();
    }

    [Fact]
    public async Task The_shell_timeout_reaches_inside_a_long_python_builtin()
    {
        var watch = Stopwatch.StartNew();

        var result = await NewSession(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(2) }).ExecAsync(
            "python3 -c 'x=list(range(2*10**6,0,-1))\nfor i in range(40): y=sorted(x)'");

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"ran {watch.Elapsed}");
    }

    [Fact]
    public async Task A_timeout_command_reaches_inside_a_long_python_builtin()
    {
        var watch = Stopwatch.StartNew();

        var result = await NewSession().ExecAsync(
            "timeout 1 python3 -c 'x=list(range(2*10**6,0,-1))\nfor i in range(40): y=sorted(x)'; echo \"status $?\"");

        Assert.Equal("status 124\n", result.Stdout.ToString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"ran {watch.Elapsed}");
    }

    [Fact]
    public async Task Python_running_out_of_memory_fails_the_command_and_the_script_carries_on()
    {
        var result = await NewSession().ExecAsync(
            "python3 -c 'x=[]\nwhile True: x.append(\"a\"*1000000)'; echo \"status $?\"");

        Assert.Equal("status 1\n", result.Stdout.ToString());
        Assert.Contains("MemoryError", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_python_memory_limit_is_configurable()
    {
        var bash = Bash.CreateBuilder().WithPython(new PythonOptions { MaxMemory = 16L * 1024 * 1024 }).Build();

        var result = await bash.ExecAsync("python3 -c 'x = \"a\" * 20000000'; echo \"status $?\"");

        Assert.Equal("status 1\n", result.Stdout.ToString());
        Assert.Contains("MemoryError", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deeply_nested_python_source_is_a_syntax_error_not_a_crash()
    {
        var bash = NewSession();
        await bash.FileSystem.WriteFileAsync(
            "/deep.py",
            System.Text.Encoding.UTF8.GetBytes("x = " + new string('(', 200_000) + "1" + new string(')', 200_000)));

        var result = await bash.ExecAsync("python3 /deep.py; echo \"status $?\"");

        Assert.Equal("status 1\n", result.Stdout.ToString());
        Assert.Contains("Source is too deeply nested", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repr_of_deeply_nested_data_does_not_crash_the_host()
    {
        var result = await NewSession().ExecAsync(
            "python3 -c 'x=[]\nfor i in range(10**6): x=[x]\nprint(len(repr(x)) > 0)'");

        Assert.Equal("True\n", result.Stdout.ToString());
    }
}
