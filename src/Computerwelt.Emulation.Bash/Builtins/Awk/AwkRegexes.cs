using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Computerwelt.Emulation.Bash.Builtins.Awk;

/// <summary>
/// Compiles AWK's extended regular expressions into .NET regexes.
/// </summary>
/// <remarks>
/// <para>
/// EREs are close to .NET syntax, so the translation only has to fix the places where they
/// genuinely differ: POSIX character classes (<c>[[:digit:]]</c>) have no .NET equivalent,
/// and a few metacharacters that are literal in an ERE would otherwise be interpreted.
/// </para>
/// <para>
/// Patterns are cached because AWK re-evaluates the same literal once per input record, and
/// every match runs under a timeout so a pathological pattern cannot hang the sandbox.
/// </para>
/// </remarks>
internal static class AwkRegexes
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // The cache is shared by every session in the process, and a program can build a new
    // pattern per record ("x" ~ ("p" i)). Bounded, and cleared when full (as the glob cache
    // is), so no tenant can grow it outside every limit; long patterns are not kept at all.
    internal const int MaxCached = 1024;
    private const int MaxCachedPattern = 1024;

    /// <summary>The number of patterns cached now (for tests).</summary>
    internal static int CachedCount => Cache.Count;

    /// <summary>Gets, compiling if needed, the regex for an ERE pattern.</summary>
    public static Regex Get(string pattern)
    {
        if (Cache.TryGetValue(pattern, out var known))
        {
            return known;
        }

        var compiled = Compile(pattern);
        if (pattern.Length <= MaxCachedPattern)
        {
            if (Cache.Count >= MaxCached)
            {
                Cache.Clear();
            }

            Cache.TryAdd(pattern, compiled);
        }

        return compiled;
    }

    private static Regex Compile(string p)
    {
        try
        {
            return new Regex(Translate(p), RegexOptions.None, MatchTimeout);
        }
        catch (ArgumentException)
        {
            // An invalid ERE matches nothing rather than aborting the program, which is
            // what gawk does for a dynamic pattern built at runtime.
            return new Regex(Regex.Escape(p), RegexOptions.None, MatchTimeout);
        }
    }

    /// <summary>
    /// The error a match that ran out of time ends the program with: calling it "no match" would
    /// be a wrong answer.
    /// </summary>
    public static AwkRuntimeException TimedOut() => new("awk: regular expression took too long to match");

    /// <summary>True when <paramref name="pattern"/> matches anywhere in <paramref name="text"/>.</summary>
    public static bool IsMatch(string text, string pattern)
    {
        try
        {
            return Get(pattern).IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            throw TimedOut();
        }
    }

    /// <summary>Rewrites an ERE into .NET regex syntax.</summary>
    private static string Translate(string pattern) => PosixRegex.TranslateExtended(pattern);
}
