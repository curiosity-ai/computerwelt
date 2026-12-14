using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// Calls that ended in a host exception's message (caught by the VM's translation) now raise
/// CPython's own error and wording, or CPython's answer. Each expectation was taken from CPython 3.13.
/// </summary>
public sealed class CPythonErrorWordingTests
{
    private static string Outcome(string expression)
    {
        var result = new PythonRunner().Run($"""
            import datetime, itertools, re, zoneinfo
            try:
                r = {expression}
                print('OK', r)
            except Exception as e:
                print(type(e).__name__ + ':', e)
            """, "<test>");
        Assert.True(result.Succeeded, result.Traceback);
        return result.Stdout.TrimEnd('\n');
    }

    [Theory]
    [InlineData("datetime.date.fromordinal(2**40)", "OverflowError: signed integer is greater than maximum")]
    [InlineData("datetime.date.fromordinal(-2**40)", "OverflowError: signed integer is less than minimum")]
    [InlineData("datetime.date.fromordinal(0)", "ValueError: ordinal must be >= 1")]
    [InlineData("datetime.date.fromordinal(-5)", "ValueError: ordinal must be >= 1")]
    [InlineData("datetime.date.fromordinal(3652060)", "ValueError: year 10000 is out of range")]
    [InlineData("datetime.date.fromordinal(3652059)", "OK 9999-12-31")]
    [InlineData("datetime.datetime.fromordinal(738000)", "OK 2021-07-29 00:00:00")]
    [InlineData("datetime.datetime.fromordinal(2**40)", "OverflowError: signed integer is greater than maximum")]
    [InlineData("datetime.datetime.fromtimestamp(2**40, zoneinfo.ZoneInfo('Europe/Berlin'))", "ValueError: year 36812 is out of range")]
    [InlineData("datetime.datetime.fromtimestamp(-2**40)", "ValueError: year -32873 is out of range")]
    [InlineData("datetime.datetime.fromtimestamp(1e300)", "OverflowError: timestamp out of range for platform time_t")]
    [InlineData("datetime.datetime(9999, 12, 31, 23, 59, tzinfo=zoneinfo.ZoneInfo('Europe/Berlin')).utcoffset()", "OK 1:00:00")]
    [InlineData("datetime.datetime.max.replace(tzinfo=zoneinfo.ZoneInfo('Europe/Berlin')).astimezone(datetime.timezone.utc)", "OK 9999-12-31 22:59:59.999999+00:00")]
    [InlineData("datetime.datetime(1, 1, 1, tzinfo=zoneinfo.ZoneInfo('Europe/Berlin')).astimezone(datetime.timezone.utc)", "OverflowError: date value out of range")]
    [InlineData("re.split(',', 'a,b,c', maxsplit=2**63)", "OverflowError: Python int too large to convert to C ssize_t")]
    [InlineData("re.split(',', 'a,b,c', maxsplit=2**40)", "OK ['a', 'b', 'c']")]
    [InlineData("re.compile(',').split('a,b,c', 2**31 - 1)", "OK ['a', 'b', 'c']")]
    [InlineData("re.sub(',', ';', 'a,b,c', count=2**40)", "OK a;b;c")]
    [InlineData("list(itertools.permutations([1, 2], 2**63))", "OverflowError: Python int too large to convert to C ssize_t")]
    [InlineData("list(itertools.combinations([1, 2], 2**63))", "OverflowError: Python int too large to convert to C ssize_t")]
    [InlineData("list(itertools.product([1, 2], repeat=2**63))", "OverflowError: Python int too large to convert to C ssize_t")]
    [InlineData("list(itertools.product(range(10), repeat=2**62))", "OverflowError: repeat argument too large")]
    [InlineData("list(itertools.product(range(10), range(10), repeat=2**59))", "OverflowError: repeat argument too large")]
    public void Matches_CPython(string expression, string expected) =>
        Assert.Equal(expected, Outcome(expression));
}
