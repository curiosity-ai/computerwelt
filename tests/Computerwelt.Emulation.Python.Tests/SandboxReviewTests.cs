using System.Diagnostics;
using Computerwelt.Emulation.Python.HostObjects;
using Computerwelt.Emulation.Python.Runtime;
using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// What a review of the interpreter as a sandbox found, by the limit each program got past.
/// </summary>
/// <remarks>
/// Every defect here failed before its fix. Most of <see cref="NestingRecursion"/>, and
/// <see cref="A_value_that_holds_itself_does_not_convert_for_the_host"/>, did worse: a host
/// stack overflow, which ends the process and every tenant in it.
/// </remarks>
[Collection(TimedCollection.Name)]
public sealed class SandboxReviewTests
{
    private const long Mebibyte = 1024 * 1024;

    private static RunResult Run(string source, ExecutionLimits? limits = null) =>
        new PythonRunner(limits).Run(source, "<test>");

    /// <summary>Asserts a run came back about when its two seconds were up, or before.</summary>
    /// <remarks>The margin is for a loaded machine; before the fixes these took minutes, or hours.</remarks>
    private static T Promptly<T>(Func<T> run)
    {
        var watch = Stopwatch.StartNew();
        var result = run();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"took {watch.Elapsed}");
        return result;
    }

    private static readonly ExecutionLimits TwoSeconds = new()
    {
        Timeout = TimeSpan.FromSeconds(2),
        MaxInstructions = long.MaxValue,
    };

    // ---- Host recursion ----

    public static TheoryData<string> NestingRecursion => new()
    {
        // Each call of `deepcopy` or `dumps` counted its own depth from nothing.
        "import copy\nclass D:\n    def __deepcopy__(s, m): return copy.deepcopy(mk())\ndef mk():\n    x = D()\n    for i in range(190): x = (x,)\n    return x\ncopy.deepcopy(mk())",
        "import json\nclass O: pass\ndef mk():\n    x = O()\n    for i in range(180): x = [x]\n    return x\ndef d(o): return json.loads(json.dumps(mk(), default=d))\njson.dumps(mk(), default=d)",
        "x = len\nfor i in range(60000): x = staticmethod(x)\nx([1])",
        "x = len\nfor i in range(60000): x = staticmethod(x)\nsorted([[1], [2]], key=x)",
        "import types\nx = {}\nfor i in range(60000): x = types.MappingProxyType(x)\nx == {1: 2}",
        "import types\nx = {}\nfor i in range(60000): x = types.MappingProxyType(x)\nlen(x)",
        "import types\nx = {}\nfor i in range(60000): x = types.MappingProxyType(x)\n1 in x",
        "import types\nx = {}\nfor i in range(60000): x = types.MappingProxyType(x)\nstr(x)",
        "x = len\nfor i in range(60000): x = classmethod(x)\nrepr(x)",
        "import pandas as pd\nx = [1]\nfor i in range(20000): x = [x]\npd.Series([x]).to_json()",
        "import pandas as pd\nx = pd.Series([1, 2])\nfor i in range(20000): x = pd.Series([x, 1])\nx + 1",
        "import pandas as pd\nx = pd.Series([1, 2])\nfor i in range(20000): x = pd.Series([x, 1])\n-x",
        "import pandas as pd\nx = pd.Series([1, 2])\nfor i in range(20000): x = pd.Series([x, 1])\nrepr(x)",
        "import re\nre.compile('(a|' * 100000 + ')' * 100000)",
    };

    [Theory]
    [MemberData(nameof(NestingRecursion))]
    public void Nesting_that_host_code_follows_is_charged_to_the_one_recursion_limit(string source)
    {
        var result = Run(source);

        Assert.False(result.Succeeded);
        Assert.Equal("RecursionError", result.ExceptionType);
    }

    [Fact]
    public void Ordinary_nesting_still_works()
    {
        var result = Run("""
            import copy, json, types
            x = [1]
            for i in range(100): x = [x]
            print(copy.deepcopy(x) == x, json.loads(json.dumps(x)) == x)
            print(types.MappingProxyType(types.MappingProxyType({1: 2})) == {1: 2})
            print(staticmethod(staticmethod(len))([1, 2]))
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("True True\nTrue\n2\n", result.Stdout);
    }

    /// <summary>A host object whose methods take whatever the program has.</summary>
    public sealed class Host
    {
        /// <summary>Takes any value.</summary>
        public int Echo(object? value) => value is null ? 0 : 1;

        /// <summary>Takes a table of any values.</summary>
        public int Table(Dictionary<string, object?> value) => value.Count;
    }

    [Theory]
    [InlineData("l = []\nl.append(l)\nhost.echo(l)")]
    [InlineData("d = {}\nd['a'] = d\nhost.table(d)")]
    public void A_value_that_holds_itself_does_not_convert_for_the_host(string source)
    {
        var runner = new PythonRunner();
        runner.Variables["host"] = PyHostObject.Wrap(new Host(), new HostObjectPolicy(static t => t == typeof(Host)));

        var result = runner.Run(source, "<test>");

        Assert.False(result.Succeeded);
        Assert.Equal("RecursionError", result.ExceptionType);
    }

    // ---- Memory ----

    public static TheoryData<string> Holders => new()
    {
        "import numpy as np\ndef mk(i): return np.zeros(250000)",
        "import numpy as np\ndef mk(i): return np.zeros(250000)[1:3]",
        "import pandas as pd, numpy as np\ndef mk(i): return pd.Series(np.zeros(250000))",
        "import pandas as pd, numpy as np\ndef mk(i): return pd.DataFrame({'a': np.zeros(250000)})",
        "def mk(i):\n    def f(): pass\n    f.x = str(i) * 1000000\n    return f",
        "def mk(i):\n    e = ValueError()\n    e.x = str(i) * 1000000\n    return e",
        "def mk(i): return iter([str(i) * 1000000])",
        "def g(x):\n    yield 1\n    yield x\ndef mk(i):\n    r = g(str(i) * 1000000)\n    next(r)\n    return r",
        "import functools\ndef mk(i): return functools.partial(len, str(i) * 1000000)",
        "import io\ndef mk(i): return io.BytesIO(str(i).encode() * 2000000)",
        "import re\ndef mk(i): return re.match('a', 'a' + str(i) * 1000000)",
        "import zlib\ndef mk(i):\n    c = zlib.compressobj()\n    c.compress(str(i).encode() * 2000000)\n    return c",
        "import types\ndef mk(i): return types.SimpleNamespace(a=str(i) * 1000000)",
        "def mk(i): return property(None, None, None, str(i) * 1000000)",

        // Already counted, and to stay so.
        "import io\ndef mk(i): return io.StringIO(str(i) * 1000000)",
        "def mk(i):\n    s = str(i) * 1000000\n    return lambda: s",
        "def mk(i): return (str(i) * 1000000).upper",
    };

    [Theory]
    [MemberData(nameof(Holders))]
    public void Memory_is_counted_whatever_kind_of_object_holds_it(string make)
    {
        var source = make + "\nkept = []\ntry:\n    for i in range(150): kept.append(mk(i))\nexcept BaseException: print('caught')\nprint('kept')";

        var result = Run(source, new ExecutionLimits { MaxMemory = 64 * Mebibyte });

        Assert.False(result.Succeeded);
        Assert.Equal("MemoryError", result.ExceptionType);
        Assert.Equal(string.Empty, result.Stdout);
    }

    [Theory]
    [InlineData("import numpy as np\nx = np.arange(16000000).tolist()")]
    [InlineData("import pandas as pd\npd.date_range('1700-01-01', '2200-01-01', freq='s')")]
    [InlineData("import struct\nstruct.calcsize('16000000b')")]
    public void One_call_that_makes_millions_of_objects_is_stopped_while_it_makes_them(string source)
    {
        var result = Run(source, new ExecutionLimits { MaxMemory = 128 * Mebibyte });

        Assert.Equal("MemoryError", result.ExceptionType);
        Assert.Contains("memory limit exceeded", result.Traceback, StringComparison.Ordinal);
    }

    [Fact]
    public void An_arrays_views_do_not_each_count_its_storage()
    {
        // Sixteen megabytes, seen ten thousand ways.
        var result = Run(
            "import numpy as np\na = np.zeros(2000000)\nviews = [a[i:] for i in range(10000)]\nprint(len(views))",
            new ExecutionLimits { MaxMemory = 64 * Mebibyte });

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("10000\n", result.Stdout);
    }

    // ---- Output ----

    [Theory]
    [InlineData("print('x' * 1000, end='')")]
    [InlineData("sys.stdout.write('x' * 1000)")]
    [InlineData("sys.stderr.write('x' * 1000)")]
    [InlineData("print('x' * 500, end=''); sys.stderr.write('x' * 500)")]
    public void Output_past_the_limit_ends_the_run(string write)
    {
        var limits = new ExecutionLimits { MaxOutputCharacters = 10_000 };
        var result = Run($"import sys\ntry:\n    for i in range(1000): {write}\nexcept BaseException: print('caught')", limits);

        Assert.False(result.Succeeded);
        Assert.Equal("MemoryError", result.ExceptionType);
        Assert.Contains("output limit exceeded", result.Traceback, StringComparison.Ordinal);
        Assert.DoesNotContain("caught", result.Stdout, StringComparison.Ordinal);
        Assert.True(result.Stdout.Length + result.Stderr.Length <= limits.MaxOutputCharacters);
    }

    [Fact]
    public void Output_up_to_the_limit_is_all_there()
    {
        var result = Run("print('x' * 9999)", new ExecutionLimits { MaxOutputCharacters = 10_000 });

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal(10_000, result.Stdout.Length);
    }

    [Fact]
    public void What_a_cell_displays_counts_as_output_and_each_cell_has_the_whole_limit()
    {
        using var session = new PythonRunner(new ExecutionLimits { MaxOutputCharacters = 10_000 }).StartSession();

        var failed = session.Run("from IPython.display import display\nfor i in range(1000): display('x' * 1000)");
        Assert.False(failed.Succeeded);
        Assert.Contains("output limit exceeded", failed.Traceback, StringComparison.Ordinal);

        Assert.True(session.Run("print('x' * 9000)").Succeeded);
        Assert.True(session.Run("print('x' * 9000)").Succeeded);
    }

    [Fact]
    public void Clearing_a_cells_output_gives_its_displays_back()
    {
        using var session = new PythonRunner(new ExecutionLimits { MaxOutputCharacters = 10_000 }).StartSession();

        var result = session.Run("from IPython.display import display, clear_output\nfor i in range(100):\n    clear_output()\n    display('x' * 1000)");

        Assert.True(result.Succeeded, result.Traceback);
    }

    // ---- Time ----

    public static TheoryData<string> LongCalls => new()
    {
        "x = (1 << 400000) - 1\npow(3, x, x - 2)",
        "import re\nre.findall('a*b?c|a', 'a' * 3000000)",
        "import re\nre.sub('a*b?c|a', 'b', 'a' * 3000000)",
        "import re\nfor i in range(1000):\n    try: re.match('(x+x+)+y', 'x' * 60)\n    except re.PatternError: pass",
        "import pandas as pd, numpy as np\npd.DataFrame(np.ones((2000, 1500))).corr()",
        "import pandas as pd, numpy as np\npd.Series(np.arange(200000.0)).rolling(100000).median()",
        "from collections import Counter\nfor i in range(1000): Counter('ab' * 2000000)",
        "import hashlib\nfor i in range(1000): hashlib.pbkdf2_hmac('sha256', b'a', b'b', 500000)",
        "import numpy as np\nfor i in range(10000): np.sort(np.random.rand(2000000))",
        "while True: ('a,' * 1000000).split(',')",
        "import enum\nenum.IntFlag('F', {'a%d' % i: 1 << i for i in range(6000)})\nwhile True: enum.Enum('E', {'a%d' % i: i for i in range(20000)})",
        "import csv\nwhile True: list(csv.reader(['a,b'] * 200000))",
    };

    [Theory]
    [MemberData(nameof(LongCalls))]
    public void The_timeout_holds_when_the_time_goes_in_builtins(string source)
    {
        var result = Promptly(() => Run(source, TwoSeconds));

        Assert.False(result.Succeeded);
        Assert.Equal("TimeoutError", result.ExceptionType);
    }

    [Fact]
    public void Cancellation_holds_when_the_time_goes_in_builtins()
    {
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        using var session = new PythonRunner(TwoSeconds with { Timeout = TimeSpan.FromMinutes(5) }).StartSession();

        var result = Promptly(() => session.Run("import re\nre.findall('a*b?c|a', 'a' * 3000000)", source.Token));

        Assert.False(result.Succeeded);
        Assert.Equal("KeyboardInterrupt", result.ErrorName);
    }

    [Fact]
    public void Common_factors_of_enormous_numbers_are_refused_and_of_large_ones_found()
    {
        var refused = Promptly(() => Run("import math\nx = 3**1000000\ny = 7**700000\nmath.gcd(x, y)"));
        Assert.Equal("OverflowError", refused.ExceptionType);
        Assert.Contains("too large for gcd", refused.Traceback, StringComparison.Ordinal);

        var found = Run("import math\nprint(math.gcd(6**20000, 15**20000) == 3**20000)\nprint(pow(3, 10**100, 7))");
        Assert.True(found.Succeeded, found.Traceback);
        Assert.Equal("True\n4\n", found.Stdout);
    }

    [Fact]
    public void A_match_that_reaches_the_regex_limit_itself_is_still_the_error_a_program_catches()
    {
        var result = Run("import re\ntry: re.match('(x+x+)+y', 'x' * 60)\nexcept re.PatternError: print('caught')");

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("caught\n", result.Stdout);
    }

    [Fact]
    public void A_comparison_that_runs_out_of_time_inside_a_host_sort_cannot_be_caught()
    {
        // Array.Sort wraps what its comparison throws, and the wrapper was translated.
        const string Source = """
            import pandas as pd
            class A:
                def __lt__(s, o):
                    while True: pass
                def __gt__(s, o): return False
            try: pd.Series([A(), A(), A()]).sort_values()
            except BaseException: print('caught')
            """;

        var result = Promptly(() => Run(Source, TwoSeconds with { Timeout = TimeSpan.FromSeconds(1) }));

        Assert.Equal("TimeoutError", result.ExceptionType);
        Assert.Equal(string.Empty, result.Stdout);
    }

    [Theory]
    [InlineData("s = '{:' * 100000 + '}' * 100000\ns.format(*range(10))")]
    [InlineData("'{:{:{}}}'.format(1, 2, 3)")]
    public void Format_specs_nest_as_deep_as_cpythons_and_no_deeper(string source)
    {
        var result = Run(source, new ExecutionLimits { MaxMemory = 64 * Mebibyte });

        Assert.Equal("ValueError", result.ExceptionType);
        Assert.Contains("Max string recursion exceeded", result.Traceback, StringComparison.Ordinal);
        Assert.Equal("  1\n", Run("print('{0:{1}}'.format(1, 3))").Stdout);
    }

    // ---- What reaches the host ----

    private const string Raises = "raise ValueError('b')";
    private const string Loops = "\n        while True: pass";

    [Theory]
    [InlineData("class X(Exception):\n    def __str__(s): " + Raises + "\nraise X()", "X")]
    [InlineData("class X(Exception):\n    def __str__(s): " + Loops + "\nraise X()", "TimeoutError")]
    [InlineData("class X:\n    def __str__(s): " + Loops + "\nraise SystemExit(X())", "TimeoutError")]
    public void Describing_an_error_never_throws_to_the_host(string source, string expected)
    {
        var limits = TwoSeconds with { Timeout = TimeSpan.FromSeconds(1) };

        var result = Promptly(() => Run(source, limits));
        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.ExceptionType);

        using var session = new PythonRunner(limits).StartSession();
        Assert.False(Promptly(() => session.Run(source)).Succeeded);
        Assert.True(session.Run("1 + 1").Succeeded);
    }

    [Theory]
    [InlineData("class X:\n    def __repr__(s): " + Raises + "\nX()", "ValueError")]
    [InlineData("class X:\n    def __repr__(s): " + Loops + "\nX()", "TimeoutError")]
    [InlineData("class X:\n    def _repr_html_(s): " + Loops + "\nX()", "TimeoutError")]
    public void Showing_a_cells_result_never_throws_to_the_host(string source, string expected)
    {
        using var session = new PythonRunner(TwoSeconds with { Timeout = TimeSpan.FromSeconds(1) }).StartSession();

        var result = Promptly(() => session.Run(source));

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.ErrorName);
    }

    [Fact]
    public void Listing_variables_survives_what_they_do_when_shown()
    {
        using var session = new PythonRunner(TwoSeconds with { Timeout = TimeSpan.FromSeconds(1) }).StartSession();
        session.Run("a = 1\nclass X:\n    def __repr__(s):\n        while True: pass\nclass Y:\n    def __repr__(s): raise ValueError('b')\nx = X()\ny = Y()");

        var variables = Promptly(() => session.Variables());

        Assert.Contains(variables, static v => v.Name == "a" && v.Summary == "1");
        Assert.Contains(variables, static v => v.Name == "x");
        Assert.Contains(variables, static v => v.Name == "y");
        Assert.Equal("2", session.Run("a + 1").Outputs[0].Text);
    }

    [Theory]
    [InlineData("    @property\n    def p(s): ran.append(1); return s", "z.p.")]
    [InlineData("    def __getattr__(s, n): ran.append(1); return s", "z.q.")]
    [InlineData("    def __dir__(s): ran.append(1); return ['a']", "z.")]
    public void Completion_runs_nothing_the_program_wrote(string member, string typed)
    {
        using var session = new PythonRunner().StartSession();
        Assert.True(session.Run($"ran = []\nclass Y:\n{member}\nz = Y()").Succeeded);

        session.Complete(typed, typed.Length);

        Assert.Equal("[]", session.Run("ran").Outputs[0].Text);
    }

    // ---- The host's configuration ----

    [Theory]
    [InlineData("localtime")]
    [InlineData("posixrules")]
    public void The_hosts_own_time_zone_is_not_a_key(string key)
    {
        var result = Run($"import zoneinfo\ntry: zoneinfo.ZoneInfo('{key}')\nexcept zoneinfo.ZoneInfoNotFoundError as e: print('no')\nprint('{key}' in zoneinfo.available_timezones())");

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("no\nFalse\n", result.Stdout);
    }
}
