using System.Numerics;

namespace Computerwelt.Emulation.Bash.Interpreter;

/// <summary>A shell pattern as a sequence of items, for <see cref="PatternRun"/> to follow.</summary>
internal sealed class CompiledPattern
{
    /// <summary>
    /// How many extglob groups one match may pass through, nested or in sequence. No pattern
    /// anyone writes comes near this.
    /// </summary>
    private const int MaxExtGlobDepth = 256;

    private CompiledPattern(List<Item> items, string source, bool caseInsensitive)
    {
        Items = items;
        Source = source;
        CaseInsensitive = caseInsensitive;
        FixedLength = items.TrueForAll(static item => item.Kind is ItemKind.Char or ItemKind.Any or ItemKind.Bracket)
            ? items.Count
            : null;
    }

    internal enum ItemKind
    {
        /// <summary>One given character.</summary>
        Char,

        /// <summary><c>?</c>.</summary>
        Any,

        /// <summary><c>[...]</c>.</summary>
        Bracket,

        /// <summary><c>*</c>.</summary>
        Star,

        /// <summary>An extended group.</summary>
        Group,

        /// <summary>A group nothing closes, which matches nothing.</summary>
        Never,
    }

    /// <summary>One item; <see cref="Value"/> is the character, or the group's operator.</summary>
    internal readonly record struct Item(ItemKind Kind, char Value = '\0', int Position = 0, CompiledPattern[]? Alternatives = null);

    public List<Item> Items { get; }

    /// <summary>The length of everything the pattern matches, when that is one length.</summary>
    public int? FixedLength { get; }

    private string Source { get; }

    private bool CaseInsensitive { get; }

    public static CompiledPattern Parse(string pattern, bool caseInsensitive, bool extGlob, int depth = 0)
    {
        HostStack.Ensure();

        var items = new List<Item>();
        var p = 0;

        while (p < pattern.Length)
        {
            var c = pattern[p];

            switch (c)
            {
                // Must precede the plain `?`/`*` cases: `?(a|b)` is an extglob group, not
                // a single-character wildcard followed by a literal parenthesis.
                case '?' or '*' or '+' or '@' or '!' when extGlob && p + 1 < pattern.Length && pattern[p + 1] == '(':
                {
                    if (depth >= MaxExtGlobDepth)
                    {
                        throw new LimitExceededException("max_extglob_depth", MaxExtGlobDepth);
                    }

                    depth++;

                    var close = PatternMatcher.FindGroupEnd(pattern, p + 1);
                    if (close < 0)
                    {
                        items.Add(new Item(ItemKind.Never));
                        return new CompiledPattern(items, pattern, caseInsensitive);
                    }

                    var alternatives = PatternMatcher.SplitAlternatives(pattern[(p + 2)..close]);
                    items.Add(new Item(
                        ItemKind.Group,
                        c,
                        p,
                        [.. alternatives.Select(alternative => Parse(alternative, caseInsensitive, extGlob, depth))]));

                    p = close + 1;
                    continue;
                }

                case '\\' when p + 1 < pattern.Length:
                    items.Add(new Item(ItemKind.Char, pattern[p + 1]));
                    p += 2;
                    continue;

                case '?':
                    items.Add(new Item(ItemKind.Any));
                    p++;
                    continue;

                case '*':
                    if (items.Count == 0 || items[^1].Kind != ItemKind.Star)
                    {
                        items.Add(new Item(ItemKind.Star));
                    }

                    p++;
                    continue;

                case '[':
                {
                    var next = p + 1;

                    // An unterminated `[` is a literal bracket.
                    items.Add(PatternMatcher.MatchesBracket('\0', pattern, p, caseInsensitive, ref next) is null
                        ? new Item(ItemKind.Char, '[')
                        : new Item(ItemKind.Bracket, Position: p));

                    p = next;
                    continue;
                }

                default:
                    items.Add(new Item(ItemKind.Char, c));
                    p++;
                    continue;
            }
        }

        return new CompiledPattern(items, pattern, caseInsensitive);
    }

    /// <summary>True when a one-character item matches <paramref name="c"/>.</summary>
    public bool Matches(in Item item, char c)
    {
        var next = 0;

        return item.Kind switch
        {
            ItemKind.Char => PatternMatcher.CharsEqual(c, item.Value, CaseInsensitive),
            ItemKind.Any => true,
            ItemKind.Bracket => PatternMatcher.MatchesBracket(c, Source, item.Position, CaseInsensitive, ref next) is true,
            _ => false,
        };
    }

    /// <summary>True when a pattern of fixed length matches at <paramref name="start"/>.</summary>
    public bool MatchesAt(string text, int start)
    {
        if (Items.Count > text.Length - start)
        {
            return false;
        }

        for (var i = 0; i < Items.Count; i++)
        {
            if (!Matches(Items[i], text[start + i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The text a pattern of literal characters matches, or null for any other.</summary>
    public string? LiteralText() =>
        CaseInsensitive || Items.Count == 0 || !Items.TrueForAll(static item => item.Kind == ItemKind.Char)
            ? null
            : string.Create(Items.Count, Items, static (span, items) =>
            {
                for (var i = 0; i < span.Length; i++)
                {
                    span[i] = items[i].Value;
                }
            });
}

/// <summary>
/// Follows a pattern through one text as the set of positions it can have reached.
/// </summary>
/// <remarks>
/// An item turns the positions before it into the positions after it, so two ways of reaching the
/// same place are one member of the set and are never explored twice. Forwards, that is where a
/// match from given starts can end; backwards, where a match with given ends can start.
/// </remarks>
internal sealed class PatternRun(string text, ExecutionBudget? budget)
{
    // Sets are handed back and used again: a pattern has many items and a text many matches, and
    // only the part of a set that was touched needs clearing.
    private readonly Stack<PositionSet> _spare = new();
    private long _allocated;

    /// <summary>Where matches starting at <paramref name="start"/> can end.</summary>
    public PositionSet Ends(CompiledPattern pattern, int start)
    {
        var from = Rent();
        from.Add(start);
        return Follow(pattern, from, forward: true);
    }

    /// <summary>Where matches ending at <paramref name="end"/> can start.</summary>
    public PositionSet Starts(CompiledPattern pattern, int end)
    {
        var from = Rent();
        from.Add(end);
        return Follow(pattern, from, forward: false);
    }

    /// <summary>Every position a match can start at, wherever it ends.</summary>
    public PositionSet AllStarts(CompiledPattern pattern)
    {
        var from = Rent();
        from.AddRange(0, text.Length);
        return Follow(pattern, from, forward: false);
    }

    /// <summary>Hands a set back for another step to use.</summary>
    public void Return(PositionSet set)
    {
        set.Clear();
        _spare.Push(set);
    }

    private PositionSet Rent()
    {
        if (_spare.TryPop(out var spare))
        {
            return spare;
        }

        var set = new PositionSet(text.Length + 1);
        _allocated += set.Bytes;
        budget?.CheckAllocation(_allocated);
        return set;
    }

    // Takes ownership of `from`; the caller owns what comes back.
    private PositionSet Follow(CompiledPattern pattern, PositionSet from, bool forward)
    {
        HostStack.Ensure();

        var count = pattern.Items.Count;

        for (var i = 0; i < count && !from.IsEmpty; i++)
        {
            var item = pattern.Items[forward ? i : count - 1 - i];
            var to = Rent();

            switch (item.Kind)
            {
                case CompiledPattern.ItemKind.Star:
                    to.AddRange(forward ? from.First : 0, forward ? text.Length : from.Last);
                    budget?.Poll(to.WordCount);
                    break;

                case CompiledPattern.ItemKind.Group:
                    FollowGroup(item, from, to, forward);
                    break;

                case CompiledPattern.ItemKind.Never:
                    break;

                default:
                    foreach (var position in from)
                    {
                        if (forward && position < text.Length && pattern.Matches(item, text[position]))
                        {
                            to.Add(position + 1);
                        }
                        else if (!forward && position > 0 && pattern.Matches(item, text[position - 1]))
                        {
                            to.Add(position - 1);
                        }

                        budget?.Poll(1);
                    }

                    budget?.Poll(from.WordCount);
                    break;
            }

            Return(from);
            from = to;
        }

        return from;
    }

    private void FollowGroup(CompiledPattern.Item group, PositionSet from, PositionSet to, bool forward)
    {
        var alternatives = group.Alternatives!;

        if (group.Value == '!')
        {
            FollowComplement(alternatives, from, to, forward);
            return;
        }

        // `?(...)` and `*(...)` also allow zero occurrences.
        if (group.Value is '?' or '*')
        {
            to.UnionWith(from);
        }

        if (group.Value is '?' or '@')
        {
            FollowAny(alternatives, from, to, forward);
            return;
        }

        // Repetition: each round starts only from the positions the one before it added, so
        // a position is started from once.
        var frontier = Rent();
        frontier.UnionWith(from);

        while (!frontier.IsEmpty)
        {
            var reached = Rent();
            FollowAny(alternatives, frontier, reached, forward);
            reached.ExceptWith(to);
            to.UnionWith(reached);
            budget?.Poll(reached.WordCount + frontier.WordCount);
            Return(frontier);
            frontier = reached;
        }

        Return(frontier);
    }

    private void FollowAny(CompiledPattern[] alternatives, PositionSet from, PositionSet to, bool forward)
    {
        foreach (var alternative in alternatives)
        {
            var start = Rent();
            start.UnionWith(from);

            var reached = Follow(alternative, start, forward);
            to.UnionWith(reached);
            Return(reached);
        }
    }

    // What `!(...)` matches depends on where it starts, so each start is followed by itself.
    private void FollowComplement(CompiledPattern[] alternatives, PositionSet from, PositionSet to, bool forward)
    {
        foreach (var position in from)
        {
            var start = Rent();
            start.Add(position);

            var excluded = Rent();
            FollowAny(alternatives, start, excluded, forward);

            var allowed = Rent();
            allowed.AddRange(forward ? position : 0, forward ? text.Length : position);
            allowed.ExceptWith(excluded);
            to.UnionWith(allowed);
            budget?.Poll(1 + allowed.WordCount);

            Return(start);
            Return(excluded);
            Return(allowed);
        }
    }
}

/// <summary>A set of positions in a text, one bit each.</summary>
internal sealed class PositionSet(int size)
{
    private readonly ulong[] _words = new ulong[(size + 63) / 64];

    // The words in use, so that a set of a few positions in a long text costs what it holds.
    private int _low = int.MaxValue;
    private int _high = -1;

    /// <summary>What the set takes up.</summary>
    public long Bytes => _words.Length * 8L;

    /// <summary>The words in use.</summary>
    public int WordCount => _high < _low ? 0 : _high - _low + 1;

    public bool IsEmpty => First < 0;

    /// <summary>The first position, or -1.</summary>
    public int First => FirstFrom(0);

    /// <summary>The last position, or -1.</summary>
    public int Last
    {
        get
        {
            for (var word = _high; word >= _low; word--)
            {
                if (_words[word] != 0)
                {
                    return (word * 64) + 63 - BitOperations.LeadingZeroCount(_words[word]);
                }
            }

            return -1;
        }
    }

    /// <summary>The first position at or after <paramref name="from"/>, or -1.</summary>
    public int FirstFrom(int from)
    {
        for (var word = Math.Max(_low, from / 64); word <= _high; word++)
        {
            var bits = _words[word];

            if (word == from / 64)
            {
                bits &= ulong.MaxValue << (from % 64);
            }

            if (bits != 0)
            {
                return (word * 64) + BitOperations.TrailingZeroCount(bits);
            }
        }

        return -1;
    }

    public bool Contains(int position) => (_words[position / 64] & (1UL << (position % 64))) != 0;

    public void Add(int position)
    {
        var word = position / 64;
        _words[word] |= 1UL << (position % 64);
        Touch(word, word);
    }

    /// <summary>Adds every position from <paramref name="first"/> to <paramref name="last"/>.</summary>
    public void AddRange(int first, int last)
    {
        var low = first / 64;
        var high = last / 64;
        var start = ulong.MaxValue << (first % 64);
        var end = ulong.MaxValue >> (63 - (last % 64));

        if (low == high)
        {
            _words[low] |= start & end;
        }
        else
        {
            _words[low] |= start;
            _words.AsSpan(low + 1, high - low - 1).Fill(ulong.MaxValue);
            _words[high] |= end;
        }

        Touch(low, high);
    }

    public void UnionWith(PositionSet other)
    {
        for (var word = other._low; word <= other._high; word++)
        {
            _words[word] |= other._words[word];
        }

        if (other.WordCount > 0)
        {
            Touch(other._low, other._high);
        }
    }

    public void ExceptWith(PositionSet other)
    {
        for (var word = Math.Max(_low, other._low); word <= Math.Min(_high, other._high); word++)
        {
            _words[word] &= ~other._words[word];
        }
    }

    public void Clear()
    {
        if (WordCount > 0)
        {
            _words.AsSpan(_low, WordCount).Clear();
        }

        _low = int.MaxValue;
        _high = -1;
    }

    public Enumerator GetEnumerator() => new(this);

    private void Touch(int low, int high)
    {
        _low = Math.Min(_low, low);
        _high = Math.Max(_high, high);
    }

    /// <summary>Walks the positions in order.</summary>
    public struct Enumerator(PositionSet set)
    {
        private int _word = set._low - 1;
        private ulong _bits;

        public int Current { get; private set; }

        public bool MoveNext()
        {
            while (_bits == 0)
            {
                if (++_word > set._high)
                {
                    return false;
                }

                _bits = set._words[_word];
            }

            Current = (_word * 64) + BitOperations.TrailingZeroCount(_bits);
            _bits &= _bits - 1;
            return true;
        }
    }
}

/// <summary>Finds a pattern's matches in one text, first to last.</summary>
internal sealed class PatternSearch(string text, string pattern, ExecutionBudget? budget, bool caseInsensitive, bool extGlob)
{
    private readonly CompiledPattern _pattern = CompiledPattern.Parse(pattern, caseInsensitive, extGlob);
    private PatternRun? _run;
    private PositionSet? _starts;
    private string? _literal;

    /// <summary>
    /// The first match at or after <paramref name="from"/>, and the longest one there.
    /// </summary>
    public (int Start, int Length)? Find(int from)
    {
        if (_pattern.FixedLength is { } length)
        {
            if ((_literal ??= _pattern.LiteralText() ?? string.Empty).Length > 0)
            {
                var found = from > text.Length ? -1 : text.IndexOf(_literal, from, StringComparison.Ordinal);
                budget?.Poll(found < 0 ? text.Length - from : found - from + 1);
                return found < 0 ? null : (found, length);
            }

            for (var start = from; start <= text.Length - length; start++)
            {
                budget?.Poll(1);

                if (_pattern.MatchesAt(text, start))
                {
                    return (start, length);
                }
            }

            return null;
        }

        // Where a match can start is worked out once, from the end of the text backwards: a
        // start that leads nowhere is never tried, let alone against every end.
        _run ??= new PatternRun(text, budget);
        _starts ??= _run.AllStarts(_pattern);

        var first = _starts.FirstFrom(from);

        if (first < 0)
        {
            return null;
        }

        var ends = _run.Ends(_pattern, first);
        var last = ends.Last;
        _run.Return(ends);
        return (first, last - first);
    }
}
