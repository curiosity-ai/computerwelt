namespace Computerwelt.Emulation.Bash.Interpreter;

/// <summary>
/// Matches shell patterns (globs), the same syntax used by <c>case</c>, <c>[[ == ]]</c>,
/// <c>${v#pat}</c> and pathname expansion.
/// </summary>
/// <remarks>
/// <para>
/// Shell patterns are not regular expressions and translating to one is a trap: a pattern
/// is arbitrary user text, so any character can appear raw, and <c>[</c> without a closing
/// bracket is a literal. A direct matcher avoids an escaping layer that would have to be
/// exactly right in both directions.
/// </para>
/// <para>
/// Both the text and the pattern are the script's, so nothing here backtracks: a pattern without
/// extended groups is matched by returning to its last <c>*</c> alone, and everything else by
/// following the set of positions the pattern can have reached (<see cref="CompiledPattern"/>),
/// which visits each position once per pattern item however many ways lead to it. What work is
/// left is reported to the execution's budget, so a long one ends at the timeout.
/// </para>
/// <para>
/// The matcher is also used for the <c>#</c>/<c>%</c>/<c>/</c> parameter operators, which
/// need shortest and longest <i>prefix</i> and <i>suffix</i> matches rather than a whole
/// string match — hence <see cref="MatchPrefix(string, string, bool, bool, bool)"/> and
/// <see cref="MatchSuffix(string, string, bool, bool, bool)"/>.
/// </para>
/// </remarks>
public static class PatternMatcher
{
    /// <summary>True when <paramref name="text"/> matches <paramref name="pattern"/> entirely.</summary>
    public static bool IsMatch(string text, string pattern, bool caseInsensitive = false, bool extGlob = false) =>
        IsMatch(text, pattern, null, caseInsensitive, extGlob);

    /// <summary>
    /// Length of the prefix of <paramref name="text"/> matching <paramref name="pattern"/>,
    /// or -1 when there is none. Used by <c>${v#pat}</c> and <c>${v##pat}</c>.
    /// </summary>
    public static int MatchPrefix(string text, string pattern, bool longest, bool caseInsensitive = false, bool extGlob = false) =>
        MatchPrefix(text, pattern, longest, null, caseInsensitive, extGlob);

    /// <summary>
    /// Start index of the suffix of <paramref name="text"/> matching
    /// <paramref name="pattern"/>, or -1 when there is none. Used by <c>${v%pat}</c>.
    /// </summary>
    public static int MatchSuffix(string text, string pattern, bool longest, bool caseInsensitive = false, bool extGlob = false) =>
        MatchSuffix(text, pattern, longest, null, caseInsensitive, extGlob);

    /// <summary>
    /// Finds the first substring matching <paramref name="pattern"/>, preferring the
    /// longest match at the earliest position. Used by <c>${v/pat/rep}</c>.
    /// </summary>
    public static (int Start, int Length)? FindSubstring(string text, string pattern, int from, bool caseInsensitive = false, bool extGlob = false) =>
        new PatternSearch(text, pattern, null, caseInsensitive, extGlob).Find(from);

    /// <summary>As the public form, within <paramref name="budget"/>.</summary>
    internal static bool IsMatch(string text, string pattern, ExecutionBudget? budget, bool caseInsensitive, bool extGlob)
    {
        if (!extGlob || !HasExtGlobGroup(pattern))
        {
            return IsSimpleMatch(text, pattern, budget, caseInsensitive);
        }

        var compiled = CompiledPattern.Parse(pattern, caseInsensitive, extGlob);
        return new PatternRun(text, budget).Ends(compiled, 0).Contains(text.Length);
    }

    /// <summary>As the public form, within <paramref name="budget"/>.</summary>
    internal static int MatchPrefix(string text, string pattern, bool longest, ExecutionBudget? budget, bool caseInsensitive, bool extGlob)
    {
        var compiled = CompiledPattern.Parse(pattern, caseInsensitive, extGlob);

        if (compiled.FixedLength is { } length)
        {
            return compiled.MatchesAt(text, 0) ? length : -1;
        }

        var ends = new PatternRun(text, budget).Ends(compiled, 0);
        return longest ? ends.Last : ends.First;
    }

    /// <summary>As the public form, within <paramref name="budget"/>.</summary>
    internal static int MatchSuffix(string text, string pattern, bool longest, ExecutionBudget? budget, bool caseInsensitive, bool extGlob)
    {
        var compiled = CompiledPattern.Parse(pattern, caseInsensitive, extGlob);

        if (compiled.FixedLength is { } length)
        {
            return length <= text.Length && compiled.MatchesAt(text, text.Length - length) ? text.Length - length : -1;
        }

        var starts = new PatternRun(text, budget).Starts(compiled, text.Length);
        return longest ? starts.First : starts.Last;
    }

    /// <summary>
    /// Matches a pattern that has no extended group. When a character fails, only the last
    /// <c>*</c> need take one more: whatever an earlier one could take instead, the last can too.
    /// </summary>
    private static bool IsSimpleMatch(string text, string pattern, ExecutionBudget? budget, bool caseInsensitive)
    {
        var t = 0;
        var p = 0;
        var afterStar = -1;
        var starEnd = 0;

        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                p++;
                afterStar = p;
                starEnd = t;

                if (p == pattern.Length)
                {
                    return true;
                }

                continue;
            }

            if (p < pattern.Length && MatchesOne(text[t], pattern, p, caseInsensitive, out var next))
            {
                t++;
                p = next;
                continue;
            }

            if (afterStar < 0)
            {
                return false;
            }

            budget?.Poll(t - starEnd + 1);
            t = ++starEnd;
            p = afterStar;
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Matches one character against the pattern item at <paramref name="p"/>, which is not a <c>*</c>.</summary>
    private static bool MatchesOne(char c, string pattern, int p, bool caseInsensitive, out int next)
    {
        next = p + 1;

        switch (pattern[p])
        {
            case '\\' when p + 1 < pattern.Length:
                next = p + 2;
                return CharsEqual(c, pattern[p + 1], caseInsensitive);

            case '?':
                return true;

            case '[' when MatchesBracket(c, pattern, p, caseInsensitive, ref next) is { } matched:
                return matched;

            default:
                return CharsEqual(c, pattern[p], caseInsensitive);
        }
    }

    /// <summary>True when an extended group may be in the pattern.</summary>
    private static bool HasExtGlobGroup(string pattern)
    {
        for (var open = pattern.IndexOf('('); open >= 0; open = pattern.IndexOf('(', open + 1))
        {
            if (open > 0 && pattern[open - 1] is '?' or '*' or '+' or '@' or '!')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="pattern"/> contains an unquoted metacharacter, and so
    /// needs globbing at all. Avoids a filesystem walk for ordinary filenames.
    /// </summary>
    public static bool HasMetacharacters(string pattern, bool extGlob = false)
    {
        for (var i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '\\':
                    i++;
                    break;
                case '*' or '?' or '[':
                    return true;
                case '+' or '@' or '!' when extGlob && i + 1 < pattern.Length && pattern[i + 1] == '(':
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Matches one character against the bracket expression at <paramref name="p"/>, or answers
    /// <see langword="null"/> when nothing closes it and the <c>[</c> is a literal.
    /// </summary>
    internal static bool? MatchesBracket(char c, string pattern, int p, bool caseInsensitive, ref int next)
    {
        var i = p + 1;

        var negated = false;
        if (i < pattern.Length && (pattern[i] == '!' || pattern[i] == '^'))
        {
            negated = true;
            i++;
        }

        // A `]` immediately after the opening bracket is a literal member.
        var first = true;
        var matched = false;

        while (i < pattern.Length && (pattern[i] != ']' || first))
        {
            first = false;

            // POSIX character classes: [[:alpha:]]
            if (pattern[i] == '[' && i + 1 < pattern.Length && pattern[i + 1] == ':')
            {
                var close = pattern.IndexOf(":]", i + 2, StringComparison.Ordinal);
                if (close > 0)
                {
                    matched |= MatchesClass(c, pattern[(i + 2)..close]);
                    i = close + 2;
                    continue;
                }
            }

            var low = pattern[i];
            if (low == '\\' && i + 1 < pattern.Length)
            {
                low = pattern[++i];
            }

            if (i + 2 < pattern.Length && pattern[i + 1] == '-' && pattern[i + 2] != ']')
            {
                matched |= InRange(c, low, pattern[i + 2], caseInsensitive);
                i += 3;
                continue;
            }

            matched |= CharsEqual(c, low, caseInsensitive);
            i++;
        }

        if (i >= pattern.Length)
        {
            return null; // unterminated
        }

        next = i + 1;
        return matched != negated;
    }

    internal static int FindGroupEnd(string pattern, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '\\':
                    i++;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }

    internal static List<string> SplitAlternatives(string body)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;

        for (var i = 0; i < body.Length; i++)
        {
            switch (body[i])
            {
                case '\\':
                    i++;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case '|' when depth == 0:
                    result.Add(body[start..i]);
                    start = i + 1;
                    break;
            }
        }

        result.Add(body[start..]);
        return result;
    }

    internal static bool CharsEqual(char a, char b, bool caseInsensitive) =>
        caseInsensitive
            ? char.ToLowerInvariant(a) == char.ToLowerInvariant(b)
            : a == b;

    private static bool InRange(char c, char low, char high, bool caseInsensitive)
    {
        if (c >= low && c <= high)
        {
            return true;
        }

        if (!caseInsensitive)
        {
            return false;
        }

        var lower = char.ToLowerInvariant(c);
        var upper = char.ToUpperInvariant(c);
        return (lower >= low && lower <= high) || (upper >= low && upper <= high);
    }

    private static bool MatchesClass(char c, string className) => className switch
    {
        "alpha" => char.IsLetter(c),
        "digit" => char.IsDigit(c),
        "alnum" => char.IsLetterOrDigit(c),
        "space" => char.IsWhiteSpace(c),
        "upper" => char.IsUpper(c),
        "lower" => char.IsLower(c),
        "punct" => char.IsPunctuation(c) || char.IsSymbol(c),
        "print" => !char.IsControl(c),
        "graph" => !char.IsControl(c) && !char.IsWhiteSpace(c),
        "cntrl" => char.IsControl(c),
        "xdigit" => Uri.IsHexDigit(c),
        "blank" => c is ' ' or '\t',
        "word" => char.IsLetterOrDigit(c) || c == '_',
        _ => false,
    };
}
