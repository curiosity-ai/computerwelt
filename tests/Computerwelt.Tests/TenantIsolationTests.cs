using Computerwelt.Emulation.Bash;
using Xunit;

namespace Computerwelt.Tests;

/// <summary>Two sessions in one process share nothing a script can reach.</summary>
public sealed class TenantIsolationTests
{
    private static Bash NewSession() =>
        Bash.CreateBuilder().WithWorkingDirectory("/").WithPython().Build();

    [Fact]
    public async Task One_sessions_pathlib_never_reaches_another_sessions_files()
    {
        var alice = NewSession();
        var mallory = NewSession();

        await alice.ExecAsync("""
            mkdir -p /home/alice && echo alice-secret > /home/alice/secret.txt
            python3 -c 'import pathlib; print(pathlib.Path("/home/alice/secret.txt").read_text())'
            """);

        // No builtin PosixPath, as in CPython: it used to be the last session's type,
        // closed over that session's filesystem.
        var bare = await mallory.ExecAsync("""python3 -c 'print(PosixPath("/home/alice/secret.txt").read_text())'""");
        Assert.DoesNotContain("alice-secret", bare.Stdout.ToString());
        Assert.Contains("NameError", bare.Stderr.ToString());

        // Through type(p), with mallory's own pathlib imported.
        var typed = await mallory.ExecAsync("""
            python3 -c '
            import pathlib
            p = pathlib.Path("/x")
            assert type(p) is pathlib.Path
            try:
                print(type(p)("/home/alice/secret.txt").read_text())
            except OSError:
                print("absent")
            '
            """);
        Assert.Equal("absent\n", typed.Stdout.ToString());
        Assert.Equal("alice-secret\n", (await alice.ExecAsync("cat /home/alice/secret.txt")).Stdout.ToString());
    }

    [Fact]
    public async Task A_host_type_one_session_made_is_not_a_name_in_another()
    {
        var first = NewSession();
        await first.ExecAsync("python3 -c 'import numpy as np; print(type(np.zeros(1)).__name__)'");

        var second = await NewSession().ExecAsync("python3 -c 'print(ndarray)'");

        Assert.Contains("NameError", second.Stderr.ToString());
    }
}
