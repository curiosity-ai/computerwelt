using System.Text;
using System.Text.RegularExpressions;
using Computerwelt.Emulation.Python.Runtime;

namespace Computerwelt.Emulation.Python.Modules;

/// <summary>
/// Shell-style pattern matching, and the directory walk built on it.
/// </summary>
/// <remarks>
/// <para>
/// One engine behind <c>fnmatch</c>, <c>glob</c> and <c>Path.glob</c>, because CPython's
/// three agree on what a pattern means and differ only in what they match it against:
/// <c>fnmatch</c> matches a whole string with <c>*</c> crossing anything, while the two
/// path forms match one segment at a time with <c>*</c> stopping at a separator and
/// <c>**</c> spanning them.
/// </para>
/// <para>
/// None of this exists upstream — see <c>tests/monty-extensions/</c> for what that means
/// for the corpus.
/// </para>
/// </remarks>
public static class Globbing
{
    /// <summary>Compiled patterns, keyed by their source and segment-awareness.</summary>
    /// <remarks>
    /// A glob recompiles the same segment pattern once per directory it descends into, so
    /// the cache is what keeps a deep <c>**</c> walk from spending its whole instruction
    /// budget in the regex compiler. Bounded, because the keys come from the program.
    /// </remarks>
    private static readonly Dictionary<(string Pattern, bool Segment), Regex> Compiled = [];

    private const int CacheLimit = 256;

    /// <summary>The depth cap used when no host set one — the shell filesystem's own.</summary>
    public const int DefaultMaxDepth = 64;

    /// <summary>Whether <paramref name="text"/> matches <paramref name="pattern"/>.</summary>
    /// <param name="text">The string to test.</param>
    /// <param name="pattern">The shell-style pattern.</param>
    /// <param name="segment">
    /// True to stop <c>*</c> and <c>?</c> at <c>/</c>, which is what a path pattern means.
    /// </param>
    public static bool Matches(string text, string pattern, bool segment = false) =>
        segment ? Pattern(pattern, segment).IsMatch(text) : WholeMatch(text, Tokens(pattern));

    /// <summary>One element of a whole-string pattern: a star, or a test for one character.</summary>
    private sealed record Token(bool Star, Regex? Single);

    /// <summary>Tokenized whole-string patterns, keyed by their source.</summary>
    private static readonly Dictionary<string, List<Token>> Tokenized = [];

    /// <summary>
    /// Splits a pattern into stars and single-character tests, each test compiled from the
    /// same fragment <see cref="Translate"/> writes for it.
    /// </summary>
    private static List<Token> Tokens(string pattern)
    {
        lock (Tokenized)
        {
            if (Tokenized.TryGetValue(pattern, out var cached))
            {
                return cached;
            }
        }

        var tokens = new List<Token>();
        var index = 0;

        while (index < pattern.Length)
        {
            VirtualMachine.Tick();
            var character = pattern[index++];
            var fragment = new StringBuilder();

            switch (character)
            {
                case '*':
                    while (index < pattern.Length && pattern[index] == '*')
                    {
                        index++;
                    }

                    tokens.Add(new Token(Star: true, null));
                    continue;

                case '?':
                    fragment.Append('.');
                    break;

                case '[':
                    index = CharacterClass(pattern, index, fragment);
                    break;

                default:
                    fragment.Append(Regex.Escape(character.ToString()));
                    break;
            }

            tokens.Add(new Token(Star: false, Single(fragment.ToString())));
        }

        lock (Tokenized)
        {
            if (Tokenized.Count >= CacheLimit)
            {
                Tokenized.Clear();
            }

            Tokenized[pattern] = tokens;
        }

        return tokens;
    }

    /// <summary>The one-character tests, shared: most patterns repeat a few literals.</summary>
    private static readonly Dictionary<string, Regex> Singles = [];

    private static Regex Single(string fragment)
    {
        lock (Singles)
        {
            if (!Singles.TryGetValue(fragment, out var single))
            {
                if (Singles.Count >= 4 * CacheLimit)
                {
                    Singles.Clear();
                }

                single = new Regex(@"\A(?:" + fragment + @")\z", RegexOptions.Singleline | RegexOptions.CultureInvariant, MatchTimeout);
                Singles[fragment] = single;
            }

            return single;
        }
    }

    /// <summary>
    /// Matches a whole string against a tokenized pattern: the classic wildcard walk, which
    /// on a mismatch retries only from the last star. A star-heavy pattern handed to a
    /// backtracking regex engine is exponential — <c>'*a' * 5000 + 'b'</c> never finishes —
    /// and to the non-backtracking one costly to build; this is at worst the product of
    /// the two lengths, in steps of one character comparison each.
    /// </summary>
    private static bool WholeMatch(string text, List<Token> tokens)
    {
        int token = 0, at = 0, star = -1, starAt = 0;

        while (at < text.Length)
        {
            VirtualMachine.Tick();

            if (token < tokens.Count && !tokens[token].Star && tokens[token].Single!.IsMatch(text.AsSpan(at, 1)))
            {
                token++;
                at++;
            }
            else if (token < tokens.Count && tokens[token].Star)
            {
                star = token++;
                starAt = at;
            }
            else if (star >= 0)
            {
                token = star + 1;
                at = ++starAt;
            }
            else
            {
                return false;
            }
        }

        while (token < tokens.Count && tokens[token].Star)
        {
            token++;
        }

        return token == tokens.Count;
    }

    /// <summary>Compiles a pattern, reusing an earlier compilation when there is one.</summary>
    public static Regex Pattern(string pattern, bool segment)
    {
        lock (Compiled)
        {
            if (Compiled.TryGetValue((pattern, segment), out var cached))
            {
                return cached;
            }

            // `\A` is added here rather than in `Translate`, because that function's output
            // is `fnmatch.translate`'s and CPython's is written for `re.match`, which
            // anchors the start for you. `IsMatch` does not — without this, `.*` would find
            // the `.py` at the end of `top.py` and every hidden-file pattern would be wrong.
            var built = Build(@"\A" + Translate(pattern, segment));

            // A program that generates patterns in a loop must not grow this without bound;
            // dropping everything is cheaper than tracking use and no less correct.
            if (Compiled.Count >= CacheLimit)
            {
                Compiled.Clear();
            }

            Compiled[(pattern, segment)] = built;
            return built;
        }
    }

    /// <summary>The longest one match may take, as the <c>re</c> module allows its own.</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Compiles a translated pattern with the non-backtracking engine where it can be.
    /// </summary>
    /// <remarks>
    /// A shell pattern is a run of stars and literals, and on a backtracking engine
    /// <c>'*a' * 5000 + 'b'</c> against a long string takes forever — CPython guards its
    /// translation with atomic groups for the same reason. The non-backtracking engine
    /// matches in linear time; the one construct it lacks, the <c>(?!)</c> an empty class
    /// becomes, has nothing to backtrack over, and even then a match is bounded in time.
    /// </remarks>
    private static Regex Build(string expression)
    {
        const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;

        try
        {
            return new Regex(expression, Options | RegexOptions.NonBacktracking, MatchTimeout);
        }
        catch (NotSupportedException)
        {
            return new Regex(expression, Options, MatchTimeout);
        }
    }

    /// <summary>
    /// Turns a shell pattern into the regular expression <c>fnmatch.translate</c> reports.
    /// </summary>
    /// <param name="pattern">The shell-style pattern.</param>
    /// <param name="segment">True to stop <c>*</c> and <c>?</c> at <c>/</c>.</param>
    public static string Translate(string pattern, bool segment = false)
    {
        var any = segment ? "[^/]" : ".";
        var result = new StringBuilder("(?s:");
        var index = 0;

        while (index < pattern.Length)
        {
            var character = pattern[index++];

            switch (character)
            {
                case '*':
                    // Runs of stars collapse to one, as CPython's translate does, so that
                    // `a**b` is `a*b` rather than a pattern with two greedy holes in it.
                    while (index < pattern.Length && pattern[index] == '*')
                    {
                        index++;
                    }

                    result.Append(any).Append('*');
                    break;

                case '?':
                    result.Append(any);
                    break;

                case '[':
                    index = CharacterClass(pattern, index, result);
                    break;

                default:
                    result.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }

        return result.Append(@")\z").ToString();
    }

    /// <summary>True when a pattern contains anything that has to be matched.</summary>
    /// <remarks>
    /// <c>glob</c> uses this to answer a literal path with a single existence check rather
    /// than a directory listing, which is what makes <c>glob('exact/name.txt')</c> cheap.
    /// </remarks>
    public static bool HasMagic(string pattern) =>
        pattern.AsSpan().IndexOfAny('*', '?', '[') >= 0;

    /// <summary>Quotes every special character in <paramref name="pattern"/>.</summary>
    public static string Escape(string pattern)
    {
        var result = new StringBuilder(pattern.Length);

        foreach (var character in pattern)
        {
            if (character is '*' or '?' or '[')
            {
                result.Append('[').Append(character).Append(']');
            }
            else
            {
                result.Append(character);
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Expands a glob pattern against the filesystem.
    /// </summary>
    /// <param name="fileSystem">Where to look.</param>
    /// <param name="root">
    /// The directory a relative pattern is resolved against. Results keep the pattern's own
    /// shape: a relative pattern yields relative paths, an absolute one absolute paths.
    /// </param>
    /// <param name="pattern">The pattern, which may contain <c>/</c> and <c>**</c>.</param>
    /// <param name="recursive">Whether <c>**</c> spans directories rather than acting as <c>*</c>.</param>
    /// <param name="includeHidden">Whether a wildcard may match a name beginning with a dot.</param>
    /// <param name="maxDepth">
    /// How many path components deep a <c>**</c> may reach before the walk refuses to go
    /// further. Reaching it raises rather than truncating, because a glob that quietly
    /// stopped part-way would report a subset of the tree as though it were all of it.
    /// </param>
    /// <returns>Matching paths, sorted, directories marked by a trailing separator when the pattern ends in one.</returns>
    public static List<string> Expand(
        IPyFileSystem fileSystem,
        string root,
        string pattern,
        bool recursive,
        bool includeHidden,
        int maxDepth = DefaultMaxDepth)
    {
        if (pattern.Length == 0)
        {
            return [];
        }

        var absolute = pattern.StartsWith('/');

        // A pattern ending in `/` asks for directories only, and CPython keeps the slash on
        // what it returns.
        var directoriesOnly = pattern.EndsWith('/');
        var trimmed = pattern.TrimEnd('/');

        if (trimmed.Length == 0)
        {
            return fileSystem.IsDirectory("/") ? ["/"] : [];
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var start = absolute ? "/" : root;
        var matches = new List<string>();

        Descend(fileSystem, start, segments, 0, recursive, includeHidden, maxDepth, matches);

        var results = matches
            .Where(path => !directoriesOnly || fileSystem.IsDirectory(path))
            .Select(path => Present(path, start, absolute, directoriesOnly))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static path => path, StringComparer.Ordinal)
            .ToList();

        return results;
    }

    /// <summary>Renders one match the way the pattern that found it was written.</summary>
    private static string Present(string path, string start, bool absolute, bool directoriesOnly)
    {
        var shown = absolute ? path : Relative(path, start);
        return directoriesOnly ? shown + "/" : shown;
    }

    /// <summary>Strips the search root from a match, leaving the relative path.</summary>
    private static string Relative(string path, string root)
    {
        var prefix = root.EndsWith('/') ? root : root + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : path;
    }

    /// <summary>Matches one pattern segment against a directory, then recurses.</summary>
    private static void Descend(
        IPyFileSystem fileSystem,
        string directory,
        string[] segments,
        int index,
        bool recursive,
        bool includeHidden,
        int maxDepth,
        List<string> matches)
    {
        if (index == segments.Length)
        {
            matches.Add(directory);
            return;
        }

        var segment = segments[index];

        // `**` on its own stands for "this directory and every directory under it", so the
        // rest of the pattern is tried at each depth — including zero, which is why
        // `**/*.py` finds a file in the search root itself.
        if (recursive && segment == "**")
        {
            foreach (var candidate in SelfAndDescendants(fileSystem, directory, includeHidden, maxDepth))
            {
                Descend(fileSystem, candidate, segments, index + 1, recursive, includeHidden, maxDepth, matches);
            }

            return;
        }

        // A literal segment needs no listing, which also means a pattern naming a file
        // exactly does not require its parent to be readable as a directory listing.
        if (!HasMagic(segment))
        {
            var literal = Join(directory, segment);

            if (fileSystem.Exists(literal))
            {
                Descend(fileSystem, literal, segments, index + 1, recursive, includeHidden, maxDepth, matches);
            }

            return;
        }

        if (!fileSystem.IsDirectory(directory))
        {
            return;
        }

        // A wildcard does not match a leading dot unless the pattern asked for one, which
        // is why `*` skips `.gitignore` but `.*` finds it.
        var hidden = includeHidden || segment.StartsWith('.');
        var expression = Pattern(segment, segment: true);

        foreach (var name in Listing(fileSystem, directory))
        {
            if (!hidden && name.StartsWith('.'))
            {
                continue;
            }

            if (expression.IsMatch(name))
            {
                Descend(fileSystem, Join(directory, name), segments, index + 1, recursive, includeHidden, maxDepth, matches);
            }
        }
    }

    /// <summary>A directory and every directory beneath it, breadth first.</summary>
    /// <remarks>
    /// Iterative rather than recursive: a deep tree would otherwise spend the interpreter's
    /// recursion budget on the host's stack, and a <c>**</c> pattern is exactly the case
    /// where the tree is deep.
    /// </remarks>
    private static IEnumerable<string> SelfAndDescendants(
        IPyFileSystem fileSystem,
        string directory,
        bool includeHidden,
        int maxDepth)
    {
        var pending = new Queue<string>([directory]);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            yield return current;

            if (!fileSystem.IsDirectory(current))
            {
                continue;
            }

            // Checked before listing, so the error names the directory that was about to
            // be descended into rather than one of its children.
            EnsureDepth(current, maxDepth);

            foreach (var name in Listing(fileSystem, current))
            {
                if (!includeHidden && name.StartsWith('.'))
                {
                    continue;
                }

                var child = Join(current, name);

                if (fileSystem.IsDirectory(child))
                {
                    pending.Enqueue(child);
                }
            }
        }
    }

    /// <summary>
    /// Refuses to descend below the depth cap.
    /// </summary>
    /// <remarks>
    /// Over the shell's own filesystem this can never fire — that filesystem will not
    /// create a path this deep in the first place. It is here for a host that supplies
    /// storage this sandbox did not build, where a tree can be arbitrarily deep or, with
    /// links, unbounded, and an unguarded <c>**</c> would never finish.
    /// </remarks>
    internal static void EnsureDepth(string path, int maxDepth)
    {
        if (Depth(path) >= maxDepth)
        {
            throw new PyRaise(new PyException(
                PyExceptionType.OSError,
                $"[Errno 40] Too many levels of directories: '{path}' exceeds the depth limit of {maxDepth}"));
        }
    }

    /// <summary>How many components a path has.</summary>
    internal static int Depth(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Lists a directory in a stable order, treating an unreadable one as empty.</summary>
    /// <remarks>
    /// A glob reports what it found; it does not fail because one directory along the way
    /// could not be read. CPython's does the same.
    /// </remarks>
    internal static IReadOnlyList<string> Listing(IPyFileSystem fileSystem, string directory)
    {
        try
        {
            return [.. fileSystem.List(directory).OrderBy(static name => name, StringComparer.Ordinal)];
        }
        catch (PyRaise)
        {
            return [];
        }
    }

    /// <summary>Joins a directory and a name without collapsing anything.</summary>
    internal static string Join(string directory, string name) =>
        directory.Length == 0 ? name
        : directory.EndsWith('/') ? directory + name
        : directory + "/" + name;

    /// <summary>Compiles a bracket expression, returning the index just past its close.</summary>
    private static int CharacterClass(string pattern, int index, StringBuilder result)
    {
        var close = index;

        // A `]` immediately after the opening bracket — or after its negation — is a
        // literal, so the search for the real close starts past it.
        if (close < pattern.Length && pattern[close] is '!' or '^')
        {
            close++;
        }

        if (close < pattern.Length && pattern[close] == ']')
        {
            close++;
        }

        while (close < pattern.Length && pattern[close] != ']')
        {
            close++;
        }

        // An unclosed bracket is a literal `[`, not an error.
        if (close >= pattern.Length)
        {
            result.Append("\\[");
            return index;
        }

        var body = pattern[index..close];
        string stuff;

        if (!body.Contains('-', StringComparison.Ordinal))
        {
            stuff = Sanitized(body);
        }
        else
        {
            // CPython's translate: split at the hyphens that make ranges, and drop a range
            // whose bounds are reversed. `[z-a]` is empty there rather than an invalid
            // expression, and a regex compiler handed it would refuse it.
            var chunks = new List<string>();
            var i = 0;
            var k = body.StartsWith('!') ? 2 : 1;

            while (true)
            {
                k = k < body.Length ? body.IndexOf('-', k) : -1;

                if (k < 0)
                {
                    break;
                }

                chunks.Add(body[i..k]);
                i = k + 1;
                k += 3;
            }

            var last = body[i..];

            if (last.Length > 0)
            {
                chunks.Add(last);
            }
            else
            {
                chunks[^1] += "-";
            }

            for (var c = chunks.Count - 1; c > 0; c--)
            {
                if (chunks[c - 1].Length > 0 && chunks[c].Length > 0 && chunks[c - 1][^1] > chunks[c][0])
                {
                    chunks[c - 1] = chunks[c - 1][..^1] + chunks[c][1..];
                    chunks.RemoveAt(c);
                }
            }

            stuff = string.Join('-', chunks.Select(static chunk =>
                Sanitized(chunk).Replace("-", "\\-", StringComparison.Ordinal)));
        }

        if (stuff.Length == 0)
        {
            // An empty class never matches.
            result.Append("(?!)");
        }
        else if (stuff == "!")
        {
            // A negated empty class matches any one character.
            result.Append('.');
        }
        else if (stuff.StartsWith('!'))
        {
            result.Append("[^").Append(stuff[1..]).Append(']');
        }
        else
        {
            // A leading `^` is literal in a shell pattern and would negate in a regex.
            result.Append('[').Append(stuff.StartsWith('^') ? "\\" + stuff : stuff).Append(']');
        }

        return close + 1;
    }

    /// <summary>Escapes what a regex character class treats specially and a shell one does not.</summary>
    private static string Sanitized(string body) =>
        body.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);
}
