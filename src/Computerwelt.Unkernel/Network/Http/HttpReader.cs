// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpReader.cs (the same
// organisation's sandbox), for the HTTP interception stage of the guest's
// network (HttpInterceptor.cs): a buffered reader that keeps a message head in one
// contiguous buffer.

using System.Buffers;

namespace Computerwelt.Unkernel.Network;

/// <summary>
/// A pooled read buffer over a stream. Bytes between Start and End are
/// buffered; a parser consumes them by advancing Start. The buffer grows
/// up to a cap so that a whole message head stays contiguous.
/// </summary>
internal sealed class HttpReader : IDisposable
{
    private const int InitialSize = 8 << 10;

    private readonly Stream _src;
    private readonly int _cap;
    private byte[] _buf;

    /// <summary>The first buffered byte.</summary>
    public int Start;

    /// <summary>One past the last buffered byte.</summary>
    public int End;

    /// <summary>A reader of src whose buffer grows to at most cap bytes.</summary>
    public HttpReader(Stream src, int cap)
    {
        _src = src;
        _cap = Math.Max(cap, InitialSize);
        _buf = ArrayPool<byte>.Shared.Rent(InitialSize);
    }

    /// <summary>The underlying buffer.</summary>
    public byte[] Buffer => _buf;

    /// <summary>The buffered bytes.</summary>
    public ReadOnlySpan<byte> Buffered => _buf.AsSpan(Start, End - Start);

    /// <summary>The number of buffered bytes.</summary>
    public int Count => End - Start;

    /// <summary>
    /// Reads more bytes, keeping the buffered ones. Returns false at end of
    /// stream, or when the buffered bytes already fill the cap.
    /// </summary>
    public bool Fill()
    {
        if (End == _buf.Length)
        {
            if (Start > 0)
            {
                Compact();
            }
            else
            {
                if (_buf.Length >= _cap)
                {
                    return false;
                }
                byte[] nb = ArrayPool<byte>.Shared.Rent(Math.Min(_cap, _buf.Length * 2));
                _buf.AsSpan(0, End).CopyTo(nb);
                ArrayPool<byte>.Shared.Return(_buf);
                _buf = nb;
            }
        }
        int n = _src.Read(_buf, End, Math.Min(_buf.Length, _cap) - End);
        if (n <= 0)
        {
            return false;
        }
        End += n;
        return true;
    }

    /// <summary>Moves the buffered bytes to the start of the buffer.</summary>
    public void Compact()
    {
        if (Start == 0)
        {
            return;
        }
        int n = End - Start;
        if (n > 0)
        {
            Array.Copy(_buf, Start, _buf, 0, n);
        }
        Start = 0;
        End = n;
    }

    /// <summary>Drops every buffered byte.</summary>
    public void Clear()
    {
        Start = 0;
        End = 0;
    }

    /// <summary>
    /// Copies exactly n bytes, buffered ones first, to dst. Returns false
    /// when the stream ends early or dst fails.
    /// </summary>
    public bool CopyTo(Stream dst, long n)
    {
        while (n > 0)
        {
            if (End == Start)
            {
                Start = End = 0;
                if (!Fill())
                {
                    return false;
                }
            }
            int m = (int)Math.Min(n, End - Start);
            dst.Write(_buf, Start, m);
            Start += m;
            n -= m;
        }
        return true;
    }

    /// <summary>Copies everything until the end of the stream to dst.</summary>
    public void CopyAllTo(Stream dst)
    {
        while (true)
        {
            if (End > Start)
            {
                dst.Write(_buf, Start, End - Start);
            }
            Start = End = 0;
            if (!Fill())
            {
                return;
            }
        }
    }

    /// <summary>
    /// Finds the next LF at or after from, reading more as needed, and
    /// returns its offset, or -1 when limit bytes past from hold none or
    /// the stream ends first. The caller compacts the buffer before it
    /// parses a head, so Start is 0 and Fill never moves bytes.
    /// </summary>
    public int FindLF(int from, int limit, out bool tooLong)
    {
        tooLong = false;
        int scanned = from;
        while (true)
        {
            int i = _buf.AsSpan(scanned, End - scanned).IndexOf((byte)'\n');
            if (i >= 0)
            {
                int at = scanned + i;
                if (at - from >= limit)
                {
                    tooLong = true;
                    return -1;
                }
                return at;
            }
            if (End - from >= limit)
            {
                tooLong = true;
                return -1;
            }
            scanned = End;
            if (!Fill())
            {
                tooLong = End - Start >= _cap;
                return -1;
            }
        }
    }

    /// <summary>
    /// Finds the next LF at or after Start, reading more as needed, and
    /// returns its offset (Start may move to 0 when the buffer compacts).
    /// Returns -1 when limit bytes hold none or the stream ends first.
    /// </summary>
    public int FindLineEnd(int limit)
    {
        int scanned = Start;
        while (true)
        {
            int i = _buf.AsSpan(scanned, End - scanned).IndexOf((byte)'\n');
            if (i >= 0)
            {
                int at = scanned + i;
                return at - Start >= limit ? -1 : at;
            }
            if (End - Start >= limit)
            {
                return -1;
            }
            int rel = End - Start;
            if (End == _buf.Length && Start > 0)
            {
                Compact();
            }
            scanned = Start + rel;
            if (!Fill())
            {
                return -1;
            }
        }
    }

    public void Dispose()
    {
        byte[] b = _buf;
        _buf = [];
        Start = End = 0;
        if (b.Length != 0)
        {
            ArrayPool<byte>.Shared.Return(b);
        }
    }
}
