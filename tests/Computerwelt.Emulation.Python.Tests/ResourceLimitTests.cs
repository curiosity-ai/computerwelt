using System.Diagnostics;
using Computerwelt.Emulation.Python.Runtime;
using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// The limits a program cannot get round: nesting depth (in source and in data), wall-clock
/// time inside long builtins, and memory.
/// </summary>
/// <remarks>
/// Every program here used to end the host process — a stack overflow, which .NET cannot
/// catch — or to run past its timeout, or to exhaust the host's memory.
/// </remarks>
[Collection(TimedCollection.Name)]
public sealed class ResourceLimitTests
{
    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static RunResult Run(string source, ExecutionLimits? limits = null, CancellationToken cancellationToken = default) =>
        new PythonRunner(limits).Run(source, "<test>", cancellationToken);

    // ---- nesting in source ----

    public static TheoryData<string> DeepSources => new()
    {
        "x = " + Repeat("(", 200_000) + "1" + Repeat(")", 200_000),
        "x = " + Repeat("[", 200_000) + Repeat("]", 200_000),
        "x = " + Repeat("not ", 200_000) + "1",
        "x = " + Repeat("-", 200_000) + "1",
        "x = " + Repeat("1 + ", 200_000) + "1",
        "x = " + Repeat("lambda: ", 200_000) + "1",
        "x = abs" + Repeat("(", 100_000) + "1" + Repeat(")", 100_000),
        "x = y" + Repeat(".a", 200_000),
    };

    [Theory]
    [MemberData(nameof(DeepSources))]
    public void Deeply_nested_source_is_a_syntax_error(string source)
    {
        var result = Run(source);

        Assert.False(result.Succeeded);
        Assert.Equal("SyntaxError", result.ExceptionType);
        Assert.Equal("Source is too deeply nested", result.SyntaxError!.Message);
    }

    [Fact]
    public void Eval_of_deeply_nested_source_raises_a_syntax_error_the_program_can_catch()
    {
        var result = Run("""
            try:
                eval("(" * 200000 + "1" + ")" * 200000)
            except SyntaxError as e:
                print("caught", e)
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Contains("caught", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void Nesting_within_upstreams_limit_parses()
    {
        var result = Run("x = " + Repeat("(", 150) + "1" + Repeat(")", 150) + "\nprint(x + " + Repeat("1 + ", 150) + "1)");

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("152\n", result.Stdout);
    }

    // ---- nesting in data ----

    [Theory]
    [InlineData("x = []\nfor _ in range(10**6): x = [x]\ny = []\nfor _ in range(10**6): y = [y]\nprint(x == y)")]
    [InlineData("x = []\nfor _ in range(10**6): x = [x]\ny = []\nfor _ in range(10**6): y = [y]\nprint(x < y)")]
    [InlineData("x = ()\nfor _ in range(10**6): x = (x,)\nprint(hash(x))")]
    [InlineData("g = iter([1])\nfor _ in range(10**6): g = map(abs, g)\nprint(list(g))")]
    [InlineData("g = iter([1])\nfor _ in range(10**6): g = zip(g)\nprint(list(g))")]
    public void Walking_deeply_nested_data_raises_recursion_error(string source)
    {
        var result = Run(source);

        Assert.False(result.Succeeded);
        Assert.Equal("RecursionError", result.ExceptionType);
    }

    [Fact]
    public void A_recursion_error_from_nested_data_can_be_caught()
    {
        var result = Run("""
            x = ()
            for _ in range(10**6): x = (x,)
            try:
                hash(x)
            except RecursionError:
                print("caught")
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("caught\n", result.Stdout);
    }

    [Fact]
    public void The_repr_of_deeply_nested_data_is_elided_as_upstream_does()
    {
        var result = Run("x = []\nfor _ in range(10**6): x = [x]\nr = repr(x)\nprint(r[:3], '[...]' in r)");

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("[[[ True\n", result.Stdout);
    }

    [Fact]
    public void A_deep_frozenset_is_hashed_once()
    {
        var result = Run("y = frozenset({1})\nfor _ in range(10000): y = frozenset({y})\nprint(isinstance(hash(y), int))");

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("True\n", result.Stdout);
    }

    // ---- time ----

    [Fact]
    public void The_timeout_reaches_inside_a_long_sort()
    {
        var watch = Stopwatch.StartNew();
        var result = Run(
            """
            x = list(range(2 * 10**6, 0, -1))
            try:
                for i in range(40): y = sorted(x)
            except BaseException:
                print("caught")
            """,
            new ExecutionLimits { Timeout = TimeSpan.FromSeconds(1) });

        Assert.False(result.Succeeded);
        Assert.Equal("TimeoutError", result.ExceptionType);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"ran {watch.Elapsed}");
    }

    [Fact]
    public void Cancellation_reaches_inside_a_long_sort()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            Run("x = list(range(2 * 10**6, 0, -1))\nfor i in range(40): y = sorted(x)", cancellationToken: cancel.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"ran {watch.Elapsed}");
    }

    [Fact]
    public void Bit_length_of_a_large_number_is_immediate()
    {
        var watch = Stopwatch.StartNew();
        var result = Run("print(((1 << 1000000) - 1).bit_length())");

        Assert.Equal("1000000\n", result.Stdout);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"ran {watch.Elapsed}");
    }

    // ---- memory ----

    private static readonly ExecutionLimits SmallMemory = new() { MaxMemory = 64L * 1024 * 1024 };

    [Fact]
    public void The_default_memory_limit_is_256_mib() =>
        Assert.Equal(256L * 1024 * 1024, ExecutionLimits.Default.MaxMemory);

    [Theory]
    [InlineData("x = []\nwhile True: x.append('a' * 1000000)")]
    [InlineData("d = {}\ni = 0\nwhile True:\n    d[i] = 'x' * 1000\n    i += 1")]
    [InlineData("x = 'a' * 50000000")]
    [InlineData("x = [0] * 50000000")]
    [InlineData("x = list(range(10**9))")]
    [InlineData("s = ' ' * 1000\nwhile True: s = s + s")]
    [InlineData("x = 3\nfor i in range(40): x = x * x")]
    [InlineData("x = 'ab'.ljust(10**9)")]
    [InlineData("x = '{:>100000000}'.format(1)")]
    [InlineData("x = ''.join(['a' * 1000000] * 100)")]
    public void Running_out_of_memory_is_a_memory_error_the_program_cannot_catch(string body)
    {
        var source = "try:\n" + string.Join('\n', body.Split('\n').Select(static line => "    " + line))
            + "\nexcept BaseException:\n    print('caught')";

        var result = Run(source, SmallMemory);

        Assert.False(result.Succeeded);
        Assert.Equal("MemoryError", result.ExceptionType);
        Assert.Equal(string.Empty, result.Stdout);
    }

    [Fact]
    public void Garbage_made_inside_a_builtin_is_not_charged_as_memory_held()
    {
        // Each call makes a few kilobytes and drops them: hundreds of megabytes go through
        // these builtins, and the program never holds more than a few of them at once.
        var result = Run(
            """
            print(max(range(10**5), key=lambda i: len(str(i) * 1000)))
            print(sum(map(lambda i: len(str(i) * 1000), range(10**5))))
            print(len(sorted(range(10**5), key=lambda i: len(str(i) * 1000))))
            """,
            SmallMemory with { MaxMemory = 32L * 1024 * 1024 });

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("10000\n488890000\n100000\n", result.Stdout);
    }

    [Fact]
    public void A_program_within_the_limit_runs()
    {
        var result = Run("x = [str(i) for i in range(100000)]\nprint(len(x), len(''.join(x)))", SmallMemory);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("100000 488890\n", result.Stdout);
    }

    [Fact]
    public void Without_a_memory_limit_nothing_is_measured()
    {
        var result = Run("x = 'a' * 50000000\nprint(len(x))", new ExecutionLimits { MaxMemory = null });

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("50000000\n", result.Stdout);
    }

    [Fact]
    public void A_session_cell_that_runs_out_of_memory_leaves_the_session_usable()
    {
        using var session = new PythonRunner(SmallMemory).StartSession();

        var failed = session.Run("x = []\nwhile True: x.append('a' * 1000000)");
        Assert.Equal("MemoryError", failed.ErrorName);

        session.Run("x = None");
        var next = session.Run("print(1 + 1)");
        Assert.Null(next.ErrorName);
    }
}
