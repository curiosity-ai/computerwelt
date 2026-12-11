// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpGlob.cs (the same
// organisation's sandbox), for the HTTP interception stage of the guest's
// network (HttpInterceptor.cs): bounded path globs.
//
// A glob has literal bytes, "*" (any run of bytes without '/'), and "**"
// (any run of bytes). Matching walks the pattern tokens over a reachability
// set of path offsets, so it takes O(len(path) * tokens) time with no
// backtracking. Patterns hold at most MaxStars stars and MaxLength bytes.

using System.Buffers;

namespace Computerwelt.Unkernel.Network;

/// <summary>A compiled path glob.</summary>
internal sealed class HttpGlob
{
    /// <summary>The longest pattern a policy may hold.</summary>
    public const int MaxLength = 1024;

    /// <summary>The most stars ("*" or "**") a pattern may hold.</summary>
    public const int MaxStars = 16;

    private enum Kind : byte
    {
        Literal,
        Star,
        DoubleStar,
    }

    private readonly Kind[] _kinds;
    private readonly byte[][] _literals;

    private HttpGlob(Kind[] kinds, byte[][] literals)
    {
        _kinds = kinds;
        _literals = literals;
    }

    /// <summary>Compiles pattern, or returns an error text.</summary>
    public static string? TryCompile(ReadOnlySpan<byte> pattern, out HttpGlob? glob)
    {
        glob = null;
        if (pattern.Length == 0 || pattern[0] != (byte)'/')
        {
            return "glob must start with \"/\"";
        }
        if (pattern.Length > MaxLength)
        {
            return $"glob is longer than {MaxLength} bytes";
        }
        var kinds = new List<Kind>();
        var lits = new List<byte[]>();
        int stars = 0;
        int i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == (byte)'*')
            {
                Kind k = Kind.Star;
                i++;
                if (i < pattern.Length && pattern[i] == (byte)'*')
                {
                    k = Kind.DoubleStar;
                    i++;
                }
                if (i < pattern.Length && pattern[i] == (byte)'*')
                {
                    return "glob has more than two stars in a row";
                }
                if (++stars > MaxStars)
                {
                    return $"glob has more than {MaxStars} stars";
                }
                kinds.Add(k);
                lits.Add([]);
                continue;
            }
            int j = i;
            while (j < pattern.Length && pattern[j] != (byte)'*')
            {
                j++;
            }
            kinds.Add(Kind.Literal);
            lits.Add(pattern[i..j].ToArray());
            i = j;
        }
        glob = new HttpGlob([.. kinds], [.. lits]);
        return null;
    }

    /// <summary>Reports whether path matches the whole pattern.</summary>
    public bool Match(ReadOnlySpan<byte> path)
    {
        int n = path.Length + 1;
        bool[]? rented = null;
        Span<bool> buf = n * 2 <= 2048 ? stackalloc bool[n * 2] : (rented = ArrayPool<bool>.Shared.Rent(n * 2)).AsSpan(0, n * 2);
        try
        {
            Span<bool> cur = buf[..n];
            Span<bool> next = buf[n..];
            cur.Clear();
            cur[0] = true;
            for (int t = 0; t < _kinds.Length; t++)
            {
                next.Clear();
                bool any = false;
                switch (_kinds[t])
                {
                    case Kind.Literal:
                    {
                        ReadOnlySpan<byte> lit = _literals[t];
                        for (int p = 0; p + lit.Length < n; p++)
                        {
                            if (cur[p] && path.Slice(p, lit.Length).SequenceEqual(lit))
                            {
                                next[p + lit.Length] = true;
                                any = true;
                            }
                        }
                        break;
                    }
                    case Kind.Star:
                    {
                        bool run = false;
                        for (int p = 0; p < n; p++)
                        {
                            if (cur[p])
                            {
                                run = true;
                            }
                            else if (p > 0 && path[p - 1] == (byte)'/')
                            {
                                // A star never consumes '/'.
                                run = false;
                            }
                            if (run)
                            {
                                next[p] = true;
                                any = true;
                            }
                        }
                        break;
                    }
                    default:
                    {
                        bool run = false;
                        for (int p = 0; p < n; p++)
                        {
                            run |= cur[p];
                            if (run)
                            {
                                next[p] = true;
                                any = true;
                            }
                        }
                        break;
                    }
                }
                if (!any)
                {
                    return false;
                }
                Span<bool> tmp = cur;
                cur = next;
                next = tmp;
            }
            return cur[n - 1];
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<bool>.Shared.Return(rented);
            }
        }
    }
}
