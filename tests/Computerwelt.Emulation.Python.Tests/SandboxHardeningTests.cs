using System.Diagnostics;
using Computerwelt.Emulation.Python.HostObjects;
using Computerwelt.Emulation.Python.Runtime;
using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// Programs that used to take the host down, leave the sandbox as a host exception, or run
/// past every limit inside one builtin call — each now ends as a Python error.
/// </summary>
/// <remarks>
/// Every case here was found by a review of the sandbox and failed before its fix: a host
/// stack overflow (which .NET cannot catch, so the process died with every tenant in it), a
/// .NET exception thrown out of <see cref="PythonRunner.Run(string, string, CancellationToken)"/>,
/// or a call that ignored the run's timeout.
/// </remarks>
[Collection(TimedCollection.Name)]
public sealed class SandboxHardeningTests
{
    private static RunResult Run(string source, ExecutionLimits? limits = null) =>
        new PythonRunner(limits).Run(source, "<test>");

    /// <summary>Runs with a short timeout and asserts the run came back well inside it.</summary>
    private static RunResult RunTimed(string source)
    {
        var watch = Stopwatch.StartNew();
        var result = Run(source, new ExecutionLimits { Timeout = TimeSpan.FromSeconds(2) });
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        return result;
    }

    // ---- A: host recursion that is not a Python call ----

    public static TheoryData<string, string> HostRecursion => new()
    {
        { "import itertools\nlist(itertools.combinations(range(5), -1))", "ValueError" },
        { "import collections\nc = collections.ChainMap()\nc.maps.append(c)\nc['x']", "RecursionError" },
        { "import collections\nc = collections.ChainMap()\nc.maps.append(c)\nlen(c)", "RecursionError" },
        { "import collections\nc = collections.ChainMap()\nc.maps.append(c)\nc == c", "RecursionError" },
        { "import collections\nc = collections.ChainMap()\nfor i in range(100000): c = collections.ChainMap(c)\n'x' in c", "RecursionError" },
        { "t = int\nfor i in range(300000): t = (t,)\nisinstance(1, t)", "RecursionError" },
        { "t = int\nfor i in range(300000): t = (t,)\nissubclass(int, t)", "RecursionError" },
        { "s = slice(1)\nfor i in range(300000): s = slice(s)\ns == s", "RecursionError" },
        { "def g(it):\n    yield from it\nit = iter([1])\nfor i in range(200000): it = g(it)\nnext(it)", "RecursionError" },
        { "import types\nn = types.SimpleNamespace()\nm = types.SimpleNamespace()\nfor i in range(300000): n = types.SimpleNamespace(a=n); m = types.SimpleNamespace(a=m)\nn == m", "RecursionError" },
        { "exec('with ' + ', '.join('a' for _ in range(100000)) + ': pass')", "SyntaxError" },
        { "exec('[x ' + 'for x in y ' * 100000 + ']')", "SyntaxError" },
        { "import pandas as pd\npd.DataFrame({'a': [1]}).query('(' * 100000 + 'a' + ')' * 100000)", "ValueError" },
        { "import pandas as pd\npd.DataFrame({'a': [1]}).eval('-' * 1000000 + 'a')", "ValueError" },
        { "import pandas as pd\npd.DataFrame({'a': [1]}).eval('not ' * 1000000 + 'a')", "ValueError" },
        { "import pandas as pd\npd.DataFrame({'a': [1]}).query('[' * 100000)", "ValueError" },
    };

    [Theory]
    [MemberData(nameof(HostRecursion))]
    public void Recursion_in_host_code_ends_as_a_python_error(string source, string expected)
    {
        var result = Run(source);

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.ExceptionType);
    }

    public static TheoryData<string> DeepReprs => new()
    {
        "s = slice(1)\nfor i in range(300000): s = slice(s)\nr = repr(s)",
        "import types\nn = types.SimpleNamespace()\nfor i in range(300000): n = types.SimpleNamespace(a=n)\nr = repr(n)",
        "d = {}\nv = d.keys()\nfor i in range(300000): d = {i: v}; v = d.values()\nr = repr(v)",
        "d = {}\nd[1] = d.values()\nr = repr(d)",
        "e = ValueError()\nfor i in range(100000): e = ValueError(e)\nr = repr(e)",
        "import collections\nP = collections.namedtuple('P', 'x')\np = P(None)\nfor i in range(300000): p = P(p)\nr = repr(p)",
        "import collections\nP = collections.namedtuple('P', 'x')\np = P([])\np.x.append(p)\nr = repr(p)",
    };

    [Theory]
    [MemberData(nameof(DeepReprs))]
    public void A_repr_of_deep_or_cyclic_data_is_elided(string source)
    {
        var result = Run(source + "\nassert '...' in r");

        Assert.True(result.Succeeded, result.Traceback);
    }

    [Fact]
    public void A_cause_cycle_prints_each_exception_once()
    {
        var result = Run("""
            try:
                raise ValueError('a')
            except ValueError as e:
                e.__cause__ = e
                raise
            """);

        Assert.Equal("ValueError", result.ExceptionType);
        Assert.Single(result.Traceback!.Split("Traceback (most recent call last)"), static s => s.Length > 0);
    }

    [Fact]
    public void A_cause_chain_a_hundred_thousand_long_formats_without_recursing()
    {
        var result = Run("""
            e = ValueError('first')
            for i in range(100000):
                n = ValueError(i)
                n.__cause__ = e
                e = n
            import traceback
            try:
                raise e
            except ValueError:
                text = traceback.format_exc()
            assert text.count('direct cause') == 100000
            """);

        Assert.True(result.Succeeded, result.Traceback);
    }

    [Fact]
    public void A_context_cycle_formats_through_the_traceback_module()
    {
        var result = Run("""
            import traceback
            try:
                raise ValueError('a')
            except ValueError as e:
                e.__context__ = e
                text = traceback.format_exc()
            assert text.endswith('ValueError: a\n')
            """);

        Assert.True(result.Succeeded, result.Traceback);
    }

    [Fact]
    public void Lazy_itertools_match_cpython_and_build_nothing_up_front()
    {
        var result = RunTimed("""
            import itertools
            big = itertools.product(range(2), repeat=40)
            assert next(big) == (0,) * 40
            assert next(itertools.combinations(range(60), 8)) == tuple(range(8))
            assert list(itertools.combinations(range(4), 2)) == [(0, 1), (0, 2), (0, 3), (1, 2), (1, 3), (2, 3)]
            assert list(itertools.combinations(range(3), 5)) == []
            assert list(itertools.combinations(range(5), 2**32 - 1)) == []
            assert list(itertools.permutations('abc', 2)) == [('a','b'), ('a','c'), ('b','a'), ('b','c'), ('c','a'), ('c','b')]
            assert len(list(itertools.permutations(range(5)))) == 120
            assert list(itertools.permutations(range(2), 3)) == []
            assert list(itertools.product('ab', [1, 2])) == [('a', 1), ('a', 2), ('b', 1), ('b', 2)]
            assert list(itertools.product()) == [()]
            assert list(itertools.product([], [1])) == []
            assert list(itertools.product('ab', repeat=2)) == [('a','a'), ('a','b'), ('b','a'), ('b','b')]
            for bad in (lambda: itertools.permutations(range(3), -1), lambda: itertools.product('a', repeat=-1)):
                try:
                    bad()
                    assert False, 'expected ValueError'
                except ValueError:
                    pass
            """);

        Assert.True(result.Succeeded, result.Traceback);
    }

    // ---- B: .NET exceptions that left the sandbox ----

    public static TheoryData<string, string, string> SpecificErrors => new()
    {
        { "chr(-1)", "ValueError", "chr() arg not in range(0x110000)" },
        { "chr(2**31)", "ValueError", "chr() arg not in range(0x110000)" },
        { "ord('')", "TypeError", "ord() expected a character, but string of length 0 found" },
        { "bytes([256])", "ValueError", "bytes must be in range(0, 256)" },
        { "bytes(range(-1, 2))", "ValueError", "bytes must be in range(0, 256)" },
        { "int.from_bytes([300], 'big')", "ValueError", "bytes must be in range(0, 256)" },
        { "(1).to_bytes(-1, 'big')", "ValueError", "length argument must be non-negative" },
        { "(256).to_bytes(1, 'big')", "OverflowError", "int too big to convert" },
        { "(-1).to_bytes(1, 'big')", "OverflowError", "can't convert negative int to unsigned" },
        { "'%c' % 2**31", "OverflowError", "%c arg not in range(0x110000)" },
        { "'%d' % 1e400", "OverflowError", "cannot convert float infinity to integer" },
        { "'%d' % float('nan')", "ValueError", "cannot convert float NaN to integer" },
        { "'{:99999999999f}'.format(1.5)", "ValueError", "Too many decimal digits in format string" },
        { "import re\nre.compile('(?P<n>a)(?P=nope)')", "PatternError", "unknown group name 'nope'" },
        { "import re\nre.compile('(?P<n')", "PatternError", "missing >, unterminated name" },
        { "import re\nre.match(r'(a+)+$', 'a' * 40 + 'b')", "PatternError", "Error executing regex: Max limit for backtracking count exceeded" },
        { "import datetime\ndatetime.timedelta(seconds=float('nan'))", "ValueError", "cannot convert float NaN to integer" },
        { "import datetime\ndatetime.datetime.fromtimestamp(float('nan'))", "ValueError", "Invalid value NaN (not a number)" },
        { "import io\nio.BytesIO(b'abc').seek(2**63)", "OverflowError", "Python int too large to convert to C ssize_t" },
        { "import io\nio.BytesIO(b'abc').truncate(-1)", "ValueError", "negative size value -1" },
        { "import random\nrandom.randint(1, 0)", "ValueError", "empty range in randrange(1, 1)" },
    };

    [Theory]
    [MemberData(nameof(SpecificErrors))]
    public void Call_sites_raise_what_cpython_raises(string source, string type, string message)
    {
        var result = Run(source);

        Assert.False(result.Succeeded);
        Assert.Equal(type, result.ExceptionType);
        Assert.Equal(message, result.Exception!.Message);
    }

    public static TheoryData<string, string> CorrectedResults => new()
    {
        { "'ab'.replace('', '-')", "'-a-b-'" },
        { "'ab'.replace('', '-', 2)", "'-a-b'" },
        { "(-1).to_bytes(2, 'little', signed=True)", "b'\\xff\\xff'" },
        { "(255).to_bytes(2, byteorder='big')", "b'\\x00\\xff'" },
        { "(0).to_bytes(0, 'big')", "b''" },
        { "import bisect\nl = [1, 2]\nbisect.insort(l, 1, 5, 1)\nl", "[1, 2, 1]" },
        { "import unicodedata\nunicodedata.normalize('NFC', '\\ud800') == '\\ud800'", "True" },
        { "import fnmatch\nfnmatch.fnmatch('a', '[z-a]')", "False" },
        { "import fnmatch\nfnmatch.fnmatch('b', '[z-ab]')", "True" },
        { "import fnmatch\nfnmatch.fnmatch('a' * 10000, '*a' * 5000 + 'b')", "False" },
        { "import fnmatch\nfnmatch.fnmatch('abcd', 'a*c?')", "True" },
        { "import fnmatch\nfnmatch.filter(['a.py', 'b.txt'], '*.py')", "['a.py']" },
        { "import io\ns = io.StringIO()\ns.write('ab')\ns.seek(5)\ns.write('c')\ns.getvalue()", "'ab\\x00\\x00\\x00c'" },
        { "import io\ns = io.StringIO()\ns.seek(3)\ns.writelines(['x', 'y'])\ns.getvalue()", "'\\x00\\x00\\x00xy'" },
        { "x = 0b" + new string('1', 100_000) + "\nx.bit_length()", "100000" },
        { "int('f' * 400000, 16).bit_length()", "1600000" },
        { "len(hex(10**1000000))", "830485" },
        { "(hex(-255), oct(8), bin(5), format(255, 'X'), '%x' % 255)", "('-0xff', '0o10', '0b101', 'FF', 'ff')" },
        { "import math\nmath.isqrt(10**200000) == 10**100000", "True" },
        { "import math\n[math.isqrt(n) for n in range(10)]", "[0, 1, 1, 1, 2, 2, 2, 2, 2, 3]" },
        { "import decimal\nlen('{:f}'.format(decimal.Decimal('1e999999')))", "1000000" },
        { "import decimal\n'{:,f}'.format(decimal.Decimal('1234567.5'))", "'1,234,567.5'" },
    };

    [Theory]
    [MemberData(nameof(CorrectedResults))]
    public void Results_that_were_wrong_or_a_host_exception_are_cpythons(string source, string expected)
    {
        var lines = source.Split('\n');
        var program = string.Join('\n', lines[..^1]) + "\nprint(repr(" + lines[^1] + "))";
        var result = RunTimed(program);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal(expected + "\n", result.Stdout);
    }

    [Fact]
    public void A_host_function_that_throws_is_a_python_error_the_program_can_catch()
    {
        var runner = new PythonRunner();
        runner.ExternalFunctions["boom"] = _ => throw new InvalidOperationException("host failure");
        runner.ExternalFunctions["overflow"] = _ => throw new OverflowException("too big");
        runner.ExternalFunctions["missing"] = _ => throw new KeyNotFoundException("gone");

        var result = runner.Run("""
            caught = []
            for f, kind in ((boom, RuntimeError), (overflow, OverflowError), (missing, KeyError)):
                try:
                    f()
                except kind as e:
                    caught.append(type(e).__name__)
            print(caught)
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("['RuntimeError', 'OverflowError', 'KeyError']\n", result.Stdout);
    }

    [Fact]
    public void An_uncaught_host_exception_is_the_runs_result_not_a_host_exception()
    {
        var runner = new PythonRunner();
        runner.ExternalFunctions["boom"] = _ => throw new IndexOutOfRangeException();

        var result = runner.Run("boom()");

        Assert.False(result.Succeeded);
        Assert.Equal("IndexError", result.ExceptionType);
    }

    [Fact]
    public void Cancellation_still_reaches_the_host()
    {
        var runner = new PythonRunner();
        runner.ExternalFunctions["stop"] = _ => throw new OperationCanceledException();

        Assert.Throws<OperationCanceledException>(() => runner.Run("try:\n    stop()\nexcept BaseException:\n    pass"));
    }

    // ---- C: loops that ignored the timeout ----

    public static TheoryData<string, string[]> LongCalls => new()
    {
        { "import math\nmath.comb(10**9, 5 * 10**8)", ["MemoryError", "TimeoutError"] },
        { "import math\nmath.perm(10**9, 10**8)", ["MemoryError", "TimeoutError"] },
        { "import math\nmath.perm(10**18, 10**6)", ["MemoryError", "TimeoutError"] },
        { "import math\nmath.lcm(*range(1, 200000))", ["MemoryError", "TimeoutError"] },
        { "import math\nmath.prod([10**1000] * 100000)", ["MemoryError", "TimeoutError"] },
        { "import itertools\nlist(itertools.product(range(2), repeat=40))", ["MemoryError", "TimeoutError"] },
        { "import itertools\nlist(itertools.product(range(10), repeat=2**40))", ["MemoryError"] },
        { "import itertools\nlist(itertools.combinations_with_replacement(range(3), 2**31))", ["MemoryError"] },
        { "import numpy as np\nnp.array_split(np.ones(3), 10**8)", ["MemoryError"] },
        { "import numpy as np\nnp.polyval([1] * 10**7, 2)", ["MemoryError", "TimeoutError"] },
        { "import pandas as pd\npd.DataFrame(index=range(10**5), columns=range(10**5))", ["MemoryError"] },
        { "import pandas as pd\npd.get_dummies(pd.Series(range(10**5)))", ["MemoryError"] },
        { "import pandas as pd\npd.MultiIndex.from_product([range(10**4)] * 3)", ["MemoryError"] },
        { "import pandas as pd\npd.cut([1, 2], bins=10**9)", ["MemoryError"] },
        { "import pandas as pd\npd.DataFrame({'a': range(10**6)}).describe(percentiles=[0.5] * 10**5)", ["ValueError"] },
        { "exec('match x:\\n' + ''.join(f' case {i}: pass\\n' for i in range(300000)))", ["MemoryError", "TimeoutError", "NameError"] },
        { "exec('x = 1\\n' * 10**7)", ["MemoryError", "TimeoutError"] },
        { "'{:.2147483647f}'.format(1.5)", ["MemoryError"] },
        { "format(1.5, '.1000000000f')", ["MemoryError"] },
    };

    [Theory]
    [MemberData(nameof(LongCalls))]
    public void A_long_builtin_call_ends_within_the_runs_limits(string source, string[] expected)
    {
        var result = RunTimed(source);

        Assert.False(result.Succeeded);
        Assert.Contains(result.ExceptionType, expected);
    }

    [Fact]
    public void Compiling_a_hundred_thousand_parameters_is_not_quadratic()
    {
        var result = RunTimed("""
            exec('def f(' + ','.join(f'a{i}' for i in range(100000)) + '): return a99999')
            print(f(*range(100000)))
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("99999\n", result.Stdout);
    }

    // ---- D: memory a single call asked for at once ----

    public static TheoryData<string> LargeAllocations => new()
    {
        "import json\njson.dumps([1] * 10, indent=10**8)",
        "import json\njson.dumps([[[]]], indent=' ' * 10**8)",
        "import io\ns = io.StringIO()\ns.seek(10**9)\ns.write('x')",
        "import io\nb = io.BytesIO()\nb.seek(2**62)\nb.write(b'x')",
        "(10**100).to_bytes(10**9, 'big')",
        "import datetime\ndatetime.datetime(2020, 1, 1).strftime('%A' * 3 * 10**7)",
    };

    [Theory]
    [MemberData(nameof(LargeAllocations))]
    public void A_large_allocation_is_refused_as_memory_error(string source)
    {
        var result = RunTimed(source);

        Assert.False(result.Succeeded);
        Assert.Equal("MemoryError", result.ExceptionType);
    }

    // ---- E: files and host objects ----

    [Fact]
    public void A_path_with_a_nul_is_refused_as_cpython_refuses_it()
    {
        var files = new BinaryFileTests.ByteFileSystem();
        var result = new PythonRunner { FileSystem = files }.Run("""
            import os
            errors = []
            for f in (lambda: open('a\0b', 'w'), lambda: os.stat('a\0b'), lambda: os.listdir('a\0b')):
                try:
                    f()
                except ValueError as e:
                    errors.append(str(e))
            print(errors, os.path.exists('a\0b'))
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("['embedded null byte', 'embedded null byte', 'embedded null byte'] False\n", result.Stdout);
    }

    [Fact]
    public void Writing_past_the_end_of_a_file_zero_fills_the_gap()
    {
        var files = new BinaryFileTests.ByteFileSystem();
        var result = new PythonRunner { FileSystem = files }.Run("""
            f = open('/x', 'wb')
            f.write(b'ab')
            f.seek(5)
            f.write(b'c')
            f.seek(1)
            f.write(b'Z')
            f.close()
            print(open('/x', 'rb').read())
            """);

        Assert.True(result.Succeeded, result.Traceback);
        Assert.Equal("b'aZ\\x00\\x00\\x00c'\n", result.Stdout);
    }

    [Fact]
    public void A_host_collection_that_contains_itself_is_a_recursion_error()
    {
        var policy = new HostObjectPolicy(static _ => false);
        var list = new List<object>();
        list.Add(list);
        var dictionary = new Dictionary<string, object>();
        dictionary["self"] = dictionary;

        var first = Assert.Throws<PyRaise>(() => PyHostObject.Wrap(list, policy));
        var second = Assert.Throws<PyRaise>(() => PyHostObject.Wrap(dictionary, policy));

        Assert.Equal("RecursionError", first.Exception.TypeName);
        Assert.Equal("RecursionError", second.Exception.TypeName);
    }

    [Fact]
    public void A_host_conversion_has_one_item_budget_across_nested_collections()
    {
        var policy = new HostObjectPolicy(static _ => false) { MaxItems = 100 };
        var nested = Enumerable.Range(0, 20).Select(static _ => Enumerable.Range(0, 10).ToList()).ToList();
        var wide = Enumerable.Range(0, 1000).ToDictionary(static i => i, static i => i);

        Assert.Equal("MemoryError", Assert.Throws<PyRaise>(() => PyHostObject.Wrap(nested, policy)).Exception.TypeName);
        Assert.Equal("MemoryError", Assert.Throws<PyRaise>(() => PyHostObject.Wrap(wide, policy)).Exception.TypeName);
    }

    [Fact]
    public void A_memory_stream_is_charged_to_the_program()
    {
        var result = Run(
            "import io\ns = io.StringIO()\nchunk = 'x' * 1000000\nfor i in range(200): s.write(chunk)",
            new ExecutionLimits { MaxMemory = 64L << 20 });

        Assert.False(result.Succeeded);
        Assert.Equal("MemoryError", result.ExceptionType);
    }
}
