using System.Diagnostics;
using Computerwelt.Emulation.Bash.Interpreter;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// The limits hold whichever way a script goes: every case here once ended the process, ran past
/// the timeout, allocated gigabytes, or threw out of <see cref="Bash.ExecAsync(string, CancellationToken)"/>.
/// </summary>
/// <remarks>Many of these keep a core or the memory busy, so they run after the rest, not beside them.</remarks>
[Collection(nameof(SandboxLimitTests))]
public sealed class SandboxLimitTests
{
    private const long Memory = 32 * 1024 * 1024;

    // A cap on the test itself, well over the script's own limit.
    private static readonly TimeSpan Overrun = TimeSpan.FromSeconds(20);

    private static Bash NewShell(double seconds = 5, long? memory = Memory) => Bash.CreateBuilder()
        .WithWorkingDirectory("/")
        .WithLimits(new ExecutionLimits { Timeout = TimeSpan.FromSeconds(seconds), MaxMemory = memory })
        .Build();

    private static async Task<ExecResult> RunAsync(string script, double seconds = 5, long? memory = Memory)
    {
        var run = Task.Run(async () => await NewShell(seconds, memory).ExecAsync(script));
        return await run.WaitAsync(Overrun);
    }

    private static string Out(ExecResult result) => result.Stdout.ToString();

    private static string Err(ExecResult result) => result.Stderr.ToString();

    // ---- namerefs ----

    [Theory]
    [InlineData("declare -n a=b; declare -n b=a; echo \"[$a]\"; echo after", "[]\nafter\n")]
    [InlineData("declare -n a=b b=c c=a; echo \"[$a]\"; echo after", "[]\nafter\n")]
    [InlineData("declare -n a=a; echo \"[${a}]\"; echo after", "[]\nafter\n")]
    [InlineData("declare -n a=b; declare -n b=a; a=1; echo after", "after\n")]
    [InlineData("declare -n a=b; declare -n b=a; unset a; echo after", "after\n")]
    [InlineData("declare -n a=b; declare -n b=a; echo $((a + 1)); (( a = 2 )); a[1]=3; echo after", "1\nafter\n")]
    [InlineData("f() { local -n q=$1; echo \"$q\"; }; q=5; f q", "5\n")]
    [InlineData("declare -n r=x; r=7; echo $x; x=8; echo $r", "7\n8\n")]
    public async Task A_nameref_that_leads_to_itself_ends(string script, string expected)
    {
        var result = await RunAsync(script);
        Assert.Equal(expected, Out(result));
    }

    // ---- nested commands ----

    [Theory]
    [InlineData("command ", "true")]
    [InlineData("timeout 9 ", "true")]
    [InlineData("exec ", "true")]
    public async Task Commands_that_run_commands_nest_no_deeper_than_the_limit(string prefix, string last)
    {
        // Short enough not to overflow the stack where the limit is missing.
        var result = await RunAsync(string.Concat(Enumerable.Repeat(prefix, 200)) + last);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("max_nesting_depth", Err(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Xargs_nests_no_deeper_than_the_limit()
    {
        // Each passes its input's one word on as the command the next one runs.
        var script = "f() { echo f | xargs -I{} command {}; }; echo 'echo a | xargs -I{} sh /s' > /s; sh /s";
        Assert.Contains("max_nesting_depth", Err(await RunAsync(script)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_exec_nests_no_deeper_than_the_limit()
    {
        var script = "echo 'find /s -exec sh /s \\;' > /s; sh /s";
        Assert.Contains("max_nesting_depth", Err(await RunAsync(script)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_chain_of_conditions_is_not_a_deep_one()
    {
        var chain = string.Join(" && ", Enumerable.Repeat("a", 20_000));
        var result = await RunAsync($"[[ {chain} ]] && echo yes; [[ {chain} && '' ]] || echo no");
        Assert.Equal("yes\nno\n", Out(result));
    }

    [Theory]
    [InlineData("-a")]
    [InlineData("-o")]
    public async Task Test_joins_a_long_list_without_copying_it_every_time(string op)
    {
        var list = string.Join($" {op} ", Enumerable.Repeat(op == "-a" ? "a" : "''", 10_000));
        var result = await RunAsync($"[ {list} ]; echo $?");
        Assert.Equal(op == "-a" ? "0\n" : "1\n", Out(result));
    }

    [Theory]
    [InlineData("[ a -a '' -o b ]", 0)]
    [InlineData("[ '' -o 1 -eq 2 ]", 1)]
    [InlineData("[ a -a 1 -eq 1 -a 2 -eq 1 ]", 1)]
    [InlineData("[ 1 -eq 1 -a 2 -gt 1 ]", 0)]
    [InlineData("[ ! a -o b ]", 1)]
    public async Task Test_keeps_the_precedence_of_its_operators(string script, int expected) =>
        Assert.Equal(expected, (await RunAsync(script)).ExitCode);

    // ---- parsing ----

    [Theory]
    [InlineData("cat <(echo '(')", "(\n")]
    [InlineData("cat <(echo '$((')", "$((\n")]
    [InlineData("cat <(echo '$(')", "$(\n")]
    [InlineData("echo '<(a'", "<(a\n")]
    [InlineData("diff <(echo a) <(echo \"(\") > /dev/null; echo $?", "1\n")]
    public async Task A_quoted_bracket_in_a_process_substitution_ends(string script, string expected) =>
        Assert.Equal(expected, Out(await RunAsync(script)));

    [Fact]
    public async Task Parsing_stops_at_its_own_timeout()
    {
        var bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { ParserTimeout = TimeSpan.Zero, Timeout = TimeSpan.FromSeconds(30) })
            .Build();

        var result = await bash.ExecAsync(string.Concat(Enumerable.Repeat("echo a;", 5000)));
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("parsing timed out", Err(result), StringComparison.Ordinal);
        Assert.Equal(string.Empty, Out(result));
    }

    // ---- patterns ----

    [Theory]
    [InlineData("[[ $x == *a*a*a*a*a*a*a*a*b ]] || echo no", "no\n")]
    [InlineData("[[ $x == *a*a*a*a*a*a*a*a*a ]] && echo yes", "yes\n")]
    [InlineData("y=${x//a*b/z}; echo ${#y}", "20000\n")]
    [InlineData("y=${x%%b}; z=${x##*b}; echo ${#y} ${#z}", "20000 20000\n")]
    [InlineData("shopt -s extglob; [[ ${x:0:2000} == +(+(a))b ]] || echo no", "no\n")]
    [InlineData("case $x in *a*a*a*a*a*a*b) echo yes;; *) echo no;; esac", "no\n")]
    public async Task Matching_a_pattern_does_not_go_back_on_itself(string script, string expected) =>
        Assert.Equal(expected, Out(await RunAsync("x=$(printf 'a%.0s' {1..10000}); x=$x$x; " + script)));

    [Theory]
    [InlineData("${x/*/z}", "z")]
    [InlineData("${x/b*d/_}", "a_e")]
    [InlineData("${x%c*}", "ab")]
    [InlineData("${x#*b}", "cde")]
    [InlineData("${x//[bd]/-}", "a-c-e")]
    [InlineData("${x/#ab/_}", "_cde")]
    [InlineData("${x/%de/_}", "abc_")]
    [InlineData("${x//?/x}", "xxxxx")]
    [InlineData("${x//@(b|bc|bcd)/_}", "a_e")]
    [InlineData("${x%%+([c-e])}", "ab")]
    [InlineData("${x/!(z)/_}", "_")]
    public async Task Matching_finds_what_bash_does(string expansion, string expected) =>
        Assert.Equal(expected + "\n", Out(await RunAsync($"shopt -s extglob; x=abcde; echo \"{expansion}\"")));

    [Fact]
    public async Task A_brace_range_that_ends_beyond_the_last_character_ends()
    {
        var result = await RunAsync("echo {a..c} {c..a..2}; echo {z..a..32768} | wc -c");
        Assert.StartsWith("a b c c a\n", Out(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_product_of_braces_is_counted_as_it_is_made()
    {
        var result = await RunAsync("echo {a{1..9000}}{b{1..9000}} | wc -c");
        Assert.Contains("resource limit exceeded", Err(result), StringComparison.Ordinal);
    }

    // ---- memory ----

    [Theory]
    [InlineData("x=$(printf '%01000000d' 0); for i in {1..3000}; do a[i]=$x$i; done")]
    [InlineData("x=$(printf '%01000000d' 0); for i in {1..3000}; do declare v$i=$x$i; done")]
    [InlineData("printf '%01000000d' 0 > f; for i in {1..100}; do read -r v$i < f; done")]
    [InlineData("x=aaaaaaaa; while :; do x=$x$x; done")]
    [InlineData("f() { local x=$1$1; f $x; }; f aaaaaaaa")]
    [InlineData("b=$(printf 'echo hello world; %.0s' {1..5000}); for i in {1..3000}; do eval \"f$i() { $b }\"; done")]
    [InlineData("yes a | head -2000000 > f; mapfile m < f")]
    [InlineData("echo | awk '{ x = \"aaaaaaaa\"; for (;;) x = x x }'")]
    [InlineData("echo | awk '{ $2000000000 = 1 }'")]
    [InlineData("echo a | awk '{ NF = 2000000000 }'")]
    [InlineData("awk 'BEGIN { x = sprintf(\"%9000s\", \"\"); for (;;) a[i++] = x i }'")]
    [InlineData("echo abc | sed ':a;H;G;ba'")]
    [InlineData("jq -n '\"aaaaaaaa\" * 300000000 | length'")]
    [InlineData("jq -n '[range(100000000)] | length'")]
    [InlineData("jq -n 'reduce range(1000) as $i (\"aaaa\"; . + .) | length'")]
    [InlineData("jq -n '.[2000000000] = 1 | length'")]
    [InlineData("jq -n 'reduce range(60) as $i (1; [., .])'")]
    [InlineData("jq -n 'reduce range(60) as $i (1; [., .]) | flatten | length'")]
    [InlineData("yq -n '[range(100000000)] | length'")]
    [InlineData("seq 1.$(printf '%0100000d' 0) 3000 | wc -c")]
    [InlineData("numfmt --padding=2000000000 1")]
    [InlineData("echo a | nl -w 2000000000")]
    [InlineData("echo a | tr a '[b*2000000000]'")]
    [InlineData("yes a | head -2000000 | sort | wc -l")]
    [InlineData("yes a | head -100000 | tr -d '\\n' | xargs -I{} echo $(printf '{}%.0s' {1..5000})")]
    public async Task Memory_a_script_asks_for_is_bounded(string script)
    {
        var result = await RunAsync(script + "; echo survived", seconds: 15);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("resource limit exceeded", Err(result), StringComparison.Ordinal);
        Assert.DoesNotContain("survived", Out(result), StringComparison.Ordinal);
        Assert.DoesNotContain("memory exhausted", Err(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x=$(printf '%01000000d' 0); for i in {1..200}; do y=$x$i; done; echo ok")]
    [InlineData("for i in {1..200}; do x=$(printf '%01000000d' 0); unset x; done; echo ok")]
    [InlineData("f() { local x=$(printf '%01000000d' 0); }; for i in {1..200}; do f; done; echo ok")]
    [InlineData("printf '%01000000d' 0 > f; for i in {1..200}; do cat f > g; done; echo ok")]
    [InlineData("for i in {1..200}; do a=($(printf 'a %.0s' {1..5000})); done; echo ok")]
    [InlineData("awk 'BEGIN { for (i = 0; i < 200; i++) x = sprintf(\"%9999s\", i) sprintf(\"%9999s\", i); print \"ok\" }'")]
    [InlineData("x=$(jq -n 'reduce range(100000) as $i (\"\"; \"x\\($i)\")'); echo ok")]
    public async Task Memory_given_back_is_not_held_against_a_script(string script)
    {
        // Each allocates several times the limit over its life and holds little at any one time.
        var result = await RunAsync(script, seconds: 30);
        Assert.Equal(string.Empty, Err(result));
        Assert.Equal("ok\n", Out(result));
    }

    [Fact]
    public async Task Memory_can_be_left_unlimited()
    {
        var result = await RunAsync("x=$(printf '%09000000d' 0); y=$x$x; z=$y$x; echo ${#z}", memory: null);
        Assert.Equal("27000000\n", Out(result));
    }

    [Fact]
    public async Task Output_is_cut_at_its_limit_as_it_is_produced()
    {
        var bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { MaxOutputBytes = 1000, MaxMemory = 4_000_000, MaxLoopIterations = 100_000 })
            .Build();

        // Eight times the memory limit goes by.
        var result = await bash.ExecAsync("x=$(printf '%0100000d' 0); for i in {1..330}; do echo $x; done");
        Assert.True(result.StdoutTruncated);
        Assert.Equal(1000, result.Stdout.Length);
    }

    // ---- the clock ----

    [Theory]
    [InlineData("grep -E '(a+)+c'", "grep", 2)]
    [InlineData("sed -E 's/(a+)+c/x/'", "sed", 2)]
    [InlineData("rg '(a+)+c'", "rg", 2)]
    [InlineData("awk '/(a+)+c/ { print }'", "awk", 2)]
    public async Task A_regular_expression_out_of_time_is_an_error(string command, string name, int status)
    {
        // Sixty lines at a second each, where a timeout was taken for "no match".
        var line = new string('a', 40) + "b\\n";
        var result = await RunAsync($"printf '{string.Concat(Enumerable.Repeat(line, 60))}' | {command}; echo $?", seconds: 10);
        Assert.Equal($"{status}\n", Out(result));
        Assert.Contains($"{name}: regular expression took too long to match", Err(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("jq -n 'last(range(1e12))'")]
    [InlineData("jq -n '(reduce range(60) as $i (1; [., .])) == (reduce range(60) as $i (1; [., .]))'")]
    [InlineData("x=$(printf '%.0sx\\n' {1..9000}); for i in 1 2 3; do x=$x$'\\n'$x; done; echo \"$x\" > a; sed 's/$/y/' a > b; diff a b > /dev/null")]
    [InlineData("while :; do while :; do break; done; done")]
    public async Task Work_inside_one_command_stops_at_the_timeout(string script)
    {
        var clock = Stopwatch.StartNew();
        var result = await RunAsync(script, seconds: 1, memory: null);
        Assert.NotEqual(0, result.ExitCode);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10);
    }

    [Fact]
    public async Task Bc_raises_to_a_large_power_at_once()
    {
        var sums = string.Join('+', Enumerable.Repeat("1^2147483647", 200));
        Assert.Equal("200\n1024\n.125\n", Out(await RunAsync($"echo '{sums}; 2^10; scale=3; 2^-3' | bc")).Replace("0.125", ".125", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timeout_waits_for_the_command_it_ends()
    {
        // `timeout` returned at once and left the command running, past the end of the run.
        var bash = NewShell(seconds: 20);
        var result = await bash.ExecAsync(
            "timeout 100d sh -c 'sleep 0.3; echo late > /late'; echo $?; cat /late; timeout 0.1 sleep 9; echo $?");

        Assert.Equal("0\nlate\n124\n", Out(result));

        result = await bash.ExecAsync("timeout 0.2 sh -c 'sleep 0.5; echo leaked > /leaked'; echo $?");
        Assert.Equal("124\n", Out(result));
        await Task.Delay(600);
        Assert.False(await bash.FileSystem.ExistsAsync(VPath.Parse("/leaked")));
    }

    [Theory]
    [InlineData("while :; do :; done")]
    [InlineData("sleep 30")]
    [InlineData("timeout 30 sleep 30")]
    [InlineData("jq -n 'last(range(1e12))'")]
    [InlineData("eval 'while :; do :; done'")]
    public async Task The_host_can_cancel_anything(string script)
    {
        var bash = Bash.CreateBuilder()
            .WithLimits(new ExecutionLimits { MaxLoopIterations = int.MaxValue, MaxTotalLoopIterations = int.MaxValue, MaxCommands = int.MaxValue })
            .Build();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var token = cancellation.Token;

        // A cancellation leaves as the exception, or ends the run as cancelled; never as success.
        try
        {
            var result = await Task.Run(async () => await bash.ExecAsync(script, token), CancellationToken.None).WaitAsync(Overrun);
            Assert.NotEqual(0, result.ExitCode);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---- errors ----

    [Theory]
    [InlineData("readonly a=1; for a in 5; do :; done; echo after", "after\n")]
    [InlineData("readonly a=1; (( a = 8 )); echo after $a", "after 1\n")]
    [InlineData("[[ 1 -eq 1x ]]; echo after", "after\n")]
    [InlineData("x=abc; echo ${x:1:2147483647}", "bc\n")]
    [InlineData("a=(a b c); echo ${a[@]:1:2147483647}", "b c\n")]
    [InlineData("echo \"[${99999999999}]\"", "[]\n")]
    [InlineData("echo a 2147483648>&1", "a 2147483648\n")]
    [InlineData("echo $((0x)) $((0xffffffffffffffffffff))", "0 -1\n")]
    [InlineData("echo $((-9223372036854775808 / -1)) $((-9223372036854775808 % -1))", "-9223372036854775808 0\n")]
    [InlineData("echo $'\\UFFFFFFFF' > /dev/null; echo after", "after\n")]
    [InlineData("printf '\\Ud800' > /dev/null; echo after", "after\n")]
    [InlineData("rm >(cat); echo after", "after\n")]
    [InlineData("rm -rf /tmp; echo x > /tmp; cat <(echo hi); echo after", "after\n")]
    [InlineData("echo abc | od -tx0; echo $?; echo abc | od -tx9; echo $?", "1\n1\n")]
    [InlineData("echo abc | xxd -c 0; echo $?", "1\n")]
    [InlineData("echo abcd | xxd -p -c 2147483647", "616263640a\n")]
    [InlineData("jq -n '[55296] | implode | length'", "1\n")]
    [InlineData("awk 'BEGIN { printf \"%c\", 55296; print \"after\" }'", "after\n")]
    public async Task An_error_is_the_commands_own_and_the_script_goes_on(string script, string expected) =>
        Assert.Equal(expected, Out(await RunAsync(script)));

    [Theory]
    [InlineData("echo $((0xg)); echo after")]
    [InlineData("x=; echo ${x:?gone}; echo after")]
    [InlineData("set -u; echo $nope; echo after")]
    public async Task An_expansion_error_ends_the_shell_as_bash_does(string script)
    {
        var result = await RunAsync(script);
        Assert.Equal(string.Empty, Out(result));
        Assert.NotEqual(0, result.ExitCode);
        Assert.StartsWith("bash: ", Err(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_only_filesystem_refuses_a_process_substitution_with_an_error()
    {
        var bash = Bash.CreateBuilder().WithFileSystem(new ReadOnlyFileSystem(new InMemoryFileSystem())).Build();
        var result = await bash.ExecAsync("cat <(echo a); echo b > >(cat); echo after");
        Assert.EndsWith("after\n", Out(result), StringComparison.Ordinal);
        Assert.NotEqual(string.Empty, Err(result));
    }

    [Fact]
    public async Task Too_much_input_is_an_error_result()
    {
        var bash = Bash.CreateBuilder().WithLimits(new ExecutionLimits { MaxInputBytes = 10 }).Build();
        var result = await bash.ExecAsync("echo 0123456789");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("max_input_bytes", Err(result), StringComparison.Ordinal);
    }

    // ---- readonly ----

    [Theory]
    [InlineData("mapfile a <<< hi")]
    [InlineData("read a <<< hi")]
    [InlineData("read -a a <<< hi")]
    [InlineData("printf -v a hi")]
    [InlineData("declare a=hi")]
    [InlineData("declare +r a")]
    [InlineData("export a=hi")]
    [InlineData("readonly a=hi")]
    [InlineData("unset a")]
    [InlineData("unset 'a[0]'")]
    [InlineData("f() { local a=hi; return $?; }; f")]
    [InlineData("f() { a=hi declare a=ho; }; f")]
    public async Task A_readonly_variable_stays_as_it_is(string script)
    {
        var result = await RunAsync($"readonly a=1; {script}; echo $? $a");
        Assert.Equal("1 1\n", Out(result));
        Assert.Contains("readonly variable", Err(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a[0]=5")]
    [InlineData("a=(5)")]
    [InlineData("a+=(5)")]
    [InlineData("(( a[0] = 5 ))")]
    [InlineData("(( a++ ))")]
    [InlineData(": ${a[1]:=5}")]
    public async Task A_readonly_array_stays_as_it_is(string script)
    {
        var bash = NewShell();
        var result = await bash.ExecAsync($"a=(1); readonly a; {script}");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("1\n", Out(await bash.ExecAsync("echo \"${a[@]}\"")));
    }

    [Fact]
    public async Task Declaring_a_variable_readonly_still_sets_it() =>
        Assert.Equal("5 6 3\n", Out(await RunAsync(
            "declare -r x=5; f() { local -r y=6; echo -n \"$x $y \"; }; f; readonly z=3; export z; echo $z")));

    // ---- globbing ----

    [Fact]
    public async Task A_recursive_glob_charges_every_directory_it_walks()
    {
        var bash = Bash.CreateBuilder().WithLimits(new ExecutionLimits { MaxWorkUnits = 2000 }).Build();
        await bash.ExecAsync("mkdir -p /d/a/b/c/d/e/f/g/h");
        var result = await bash.ExecAsync("shopt -s globstar; for i in {1..1000}; do : /d/**; done");
        Assert.Contains("max_work_units", Err(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_recursive_glob_too_deep_for_the_stack_is_a_limit()
    {
        var bash = Bash.CreateBuilder()
            .WithFileSystem(new EndlessFileSystem())
            .WithLimits(new ExecutionLimits { MaxGlobMatches = int.MaxValue, MaxMemory = null })
            .Build();

        ExecResult? result = null;
        var thread = new Thread(() => result = bash.ExecAsync("shopt -s globstar; echo /**").AsTask().GetAwaiter().GetResult(), 1 << 20);
        thread.Start();
        Assert.True(thread.Join(Overrun));
        Assert.Contains("resource limit exceeded", Err(result!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_way_through_a_repeated_globstar_counts()
    {
        var result = await RunAsync("mkdir -p /d/a/b/c/d/e/f/g/h/i/j/k/l/m/n/o/p/q; shopt -s globstar; echo /d/**/**/**/**/**/** | wc -c");
        Assert.Contains("max_glob_matches", Err(result), StringComparison.Ordinal);
    }

    // ---- binary data ----

    [Fact]
    public async Task Bytes_go_through_loops_and_lists_unchanged()
    {
        byte[] once = [0xff, 0xfe, 0x00, 0x80];
        var bash = Bash.CreateBuilder().WithBuiltin("raw", (_, _) => new ValueTask<ExecResult>(ExecResult.Ok(once))).Build();
        var result = await bash.ExecAsync("{ raw; raw; }; for i in 1 2; do raw; done; raw && raw");
        Assert.Equal(Enumerable.Repeat(once, 6).SelectMany(static b => b).ToArray(), result.Stdout.ToArray());
    }

    /// <summary>A host's file system in which every directory holds another.</summary>
    private sealed class EndlessFileSystem : IFileSystem
    {
        private static readonly FileMetadata Directory = new() { Type = FileType.Directory, Mode = 0b111_101_101 };

        public string BackendKind => "endless";

        public FsLimits Limits => FsLimits.Default;

        public FsUsage GetUsage() => default;

        public ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default) =>
            new([new DirectoryEntry("d", FileType.Directory)]);

        public ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default) => new(Directory);

        public ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default) => new(Directory);

        public ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default) => new(true);

        public ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => default;

        public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => default;

        public ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default) => default;

        public ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default) => default;

        public ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default) => default;

        public ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default) => default;

        public ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default) => default;

        public ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default) => default;

        public ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default) => default;
    }
}

/// <summary>Runs <see cref="SandboxLimitTests"/> alone.</summary>
[CollectionDefinition(nameof(SandboxLimitTests), DisableParallelization = true)]
public sealed class SandboxLimitCollection;
