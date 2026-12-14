using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// Input nested or chained far past anything a person writes must end as an error in the
/// script, never as a host stack overflow.
/// </summary>
/// <remarks>
/// A stack overflow cannot be caught in .NET: it ends the process, and every tenant with it.
/// Each case here used to do exactly that. The scripts read their payload from a file, the
/// way an attacker would deliver it — <c>$(( $(cat f) ))</c> evaluates whatever the file
/// holds — so nothing here depends on the script text itself being large.
/// </remarks>
public sealed class NestingLimitTests
{
    private const int Deep = 200_000;

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    private static Bash NewShell(ExecutionLimits? limits = null)
    {
        var builder = Bash.CreateBuilder().WithWorkingDirectory("/");
        return (limits is null ? builder : builder.WithLimits(limits)).Build();
    }

    private static async Task<ExecResult> RunWithPayloadAsync(string script, string payload, ExecutionLimits? limits = null)
    {
        var bash = NewShell(limits);
        await bash.FileSystem.WriteFileAsync("/payload", System.Text.Encoding.UTF8.GetBytes(payload));
        return await bash.ExecAsync(script);
    }

    public static TheoryData<string, string, int, string> DeepPayloads => new()
    {
        { "echo $(( $(cat /payload) ))", Repeat("(", Deep) + "1" + Repeat(")", Deep), 1, "expression recursion level exceeded" },
        { "echo $(( $(cat /payload) ))", Repeat("!", Deep) + "1", 1, "expression recursion level exceeded" },
        { "echo $(( $(cat /payload) ))", Repeat("- ", Deep) + "1", 1, "expression recursion level exceeded" },
        { "echo $(( $(cat /payload) ))", Repeat("2**", Deep) + "1", 1, "expression recursion level exceeded" },
        { "echo $(( $(cat /payload) ))", Repeat("1?", Deep) + "1" + Repeat(":1", Deep), 1, "expression recursion level exceeded" },
        { "awk \"BEGIN{print $(cat /payload)}\"", Repeat("(", Deep) + "1" + Repeat(")", Deep), 2, "nested too deeply" },
        { "awk \"BEGIN{print $(cat /payload)}\"", Repeat("!", Deep) + "1", 2, "nested too deeply" },
        { "awk -f /payload", "BEGIN" + Repeat("{", Deep) + Repeat("}", Deep), 2, "nested too deeply" },
        { "awk -f /payload", "BEGIN{x=" + Repeat("1+", Deep) + "1; print x}", 2, "nested too deeply" },
        { "bc < /payload", Repeat("(", Deep) + "1" + Repeat(")", Deep), 1, "nested too deeply" },
        { "expr $(cat /payload)", Repeat("( ", Deep) + "1" + Repeat(" )", Deep), 2, "nested too deeply" },
        { "echo a | sed -f /payload", Repeat("{", Deep) + "p" + Repeat("}", Deep), 2, "nested too deeply" },
        { "jq -n \"$(cat /payload)\"", Repeat("(", Deep) + "1" + Repeat(")", Deep), 3, "nested too deeply" },
        { "jq -n \"$(cat /payload)\"", Repeat("1+", Deep) + "1", 3, "nested too deeply" },
        { "jq -n \"$(cat /payload)\"", Repeat(".a", Deep), 3, "nested too deeply" },
        { "yq . /payload", Repeat("[", Deep) + Repeat("]", Deep), 1, "nested deeper than" },
        { "source /payload", Repeat("{ ", Deep) + "true;" + Repeat(" }", Deep), 2, "AST nesting too deep" },
        { "source /payload", Repeat("if true; then ", Deep) + "true" + Repeat("; fi", Deep), 2, "AST nesting too deep" },
        { "source /payload", "[[ " + Repeat("( ", Deep) + "a" + Repeat(" )", Deep) + " ]]", 2, "AST nesting too deep" },
        { "source /payload", "[[ " + Repeat("! ", Deep) + "a ]]", 2, "AST nesting too deep" },
        { "source /payload", "echo " + Repeat("${x:-", Deep) + "1" + Repeat("}", Deep), 2, "word nested too deeply" },
        { "source /payload", "echo " + Repeat("{a,", Deep) + "b" + Repeat("}", Deep), 1, "max_brace_expansion_work" },
        { "source /payload", "shopt -s extglob; [[ a == " + Repeat("@(", Deep) + "a" + Repeat(")", Deep) + " ]]", 1, "max_extglob_depth" },
    };

    [Theory]
    [MemberData(nameof(DeepPayloads))]
    public async Task Deep_input_is_an_error_in_the_script(string script, string payload, int exitCode, string message)
    {
        var result = await RunWithPayloadAsync(script, payload);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Contains(message, result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ordinary_nesting_still_works()
    {
        var bash = NewShell();

        var result = await bash.ExecAsync(
            "echo $(( ((((1 + 2) * 3) - 4) ** 2) )); "
            + Repeat("{ ", 50) + "echo braces" + Repeat("; }", 50) + "; "
            + "echo ${a:-${b:-${c:-deep}}}; "
            + "echo {a,{b,{c,d}}}; "
            + "awk 'BEGIN{print ((((2))))}'");

        Assert.Equal("25\nbraces\ndeep\na b c d\n2\n", result.Stdout.ToString());
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Jq_values_built_deeper_than_any_reader_allows_are_a_limit()
    {
        var result = await NewShell().ExecAsync(
            "jq -n 'reduce range(200000) as $i (null; [.]) | tojson | length'");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("max_nesting_depth", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Long_flat_chains_run_without_recursing()
    {
        // A line of `:;` and a chain of `&&` a hundred thousand long: lists are walked in a
        // loop, so the length of a script is not a depth on the host stack.
        var limits = new ExecutionLimits { MaxCommands = 1_000_000 };

        var sequence = await NewShell(limits).ExecAsync(Repeat(":; ", 100_000) + "echo done");
        Assert.Equal("done\n", sequence.Stdout.ToString());

        var chain = await NewShell(limits).ExecAsync(Repeat("true && ", 100_000) + "echo chained");
        Assert.Equal("chained\n", chain.Stdout.ToString());
    }

    [Fact]
    public async Task A_long_function_body_runs()
    {
        var limits = new ExecutionLimits { MaxCommands = 1_000_000 };
        var body = string.Concat(Enumerable.Range(0, 50_000).Select(static i => $"  n=$((n + 1))\n"));

        var result = await NewShell(limits).ExecAsync("n=0\nf() {\n" + body + "}\nf\necho $n");

        Assert.Equal("50000\n", result.Stdout.ToString());
    }

    [Theory]
    [InlineData("if false; then echo a; elif true; then echo b; fi", "b\n")]
    [InlineData("if true; then echo a; elif true; then echo b; fi", "a\n")]
    [InlineData("if false; then echo a; elif false; then echo b; else echo c; fi", "c\n")]
    [InlineData("if false; then echo a; elif false; then echo b; elif true; then echo c; fi", "c\n")]
    public async Task Elif_chains_keep_their_first_branch(string script, string expected)
    {
        var result = await NewShell().ExecAsync(script);
        Assert.Equal(expected, result.Stdout.ToString());
    }

    [Fact]
    public async Task A_long_elif_chain_parses_and_runs()
    {
        var chain = "x=4999\nif [ $x = -1 ]; then echo none\n"
            + string.Concat(Enumerable.Range(0, 5000).Select(static i => $"elif [ $x = {i} ]; then echo hit{i}\n"))
            + "fi";

        var result = await NewShell(new ExecutionLimits { MaxCommands = 100_000 }).ExecAsync(chain);

        Assert.Equal("hit4999\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task A_syntax_error_in_eval_is_status_2_and_the_script_continues()
    {
        var result = await NewShell().ExecAsync("eval ')'; echo \"after $?\"");

        Assert.Equal("after 2\n", result.Stdout.ToString());
        Assert.Contains("syntax error", result.Stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_syntax_error_in_a_sourced_file_is_status_2_and_the_script_continues()
    {
        var bash = NewShell();
        await bash.FileSystem.WriteFileAsync("/broken.sh", "echo one; )"u8.ToArray());

        var result = await bash.ExecAsync("source /broken.sh; echo \"after $?\"");

        Assert.Equal("after 2\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task A_syntax_error_in_a_command_substitution_does_not_leave_the_sandbox()
    {
        var result = await NewShell().ExecAsync("x=$(if); echo \"after\"");

        Assert.Equal("after\n", result.Stdout.ToString());
    }

    [Fact]
    public async Task Parsing_a_long_script_is_linear()
    {
        // Counting lines from the start for every command made this quadratic: eighty
        // thousand commands took longer than the shell's whole timeout to parse.
        var bash = NewShell();
        await bash.FileSystem.WriteFileAsync("/long.sh", System.Text.Encoding.UTF8.GetBytes(Repeat("true && ", 80_000) + "true\n"));

        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await bash.ExecAsync("bash -n /long.sh; echo $?");

        Assert.Equal("0\n", result.Stdout.ToString());
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }
}
