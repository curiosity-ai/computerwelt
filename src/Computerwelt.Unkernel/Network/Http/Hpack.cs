// HPACK (RFC 7541) for the HTTP/2 side of HTTP interception (Http2Session.cs):
// the guest's request headers are decoded here, and the responses' encoded.
//
// The decoder is the attack surface, so it is bounded on every axis: the
// dynamic table never exceeds the size this end advertised (and a size update
// above it is a COMPRESSION_ERROR), every integer and string length is checked
// against the bytes left, Huffman decoding rejects the EOS symbol, padding
// longer than 7 bits and padding that is not all ones, and the decoded header
// list is counted as RFC 9113 counts it (name + value + 32 per field) while it
// is decoded, so a block of indexed references to one large entry (an "HPACK
// bomb") costs a counter, not memory. A list over the limit is still decoded
// to its end without being kept, because the table state must stay in step
// with the peer's; the stream is then answered 431.
//
// The encoder never indexes: every response field is a literal without
// indexing (name by static index where one exists), so the guest's table size
// setting needs no tracking and nothing a response carried is kept here.
//
// The Huffman code and the static table are RFC 7541 appendices B and A
// (taken from Go's golang.org/x/net/http2/hpack tables).
using System.Buffers;

namespace Computerwelt.Unkernel.Network;

/// <summary>An HPACK decoding failure: a connection error (COMPRESSION_ERROR).</summary>
internal sealed class HpackException(string message) : Exception(message);

/// <summary>The decoded fields of one header block, in one buffer.</summary>
internal sealed class HpackFields : IDisposable
{
    public byte[] Buffer = ArrayPool<byte>.Shared.Rent(4096);
    public int Length;
    public HeaderRange[] Ranges = new HeaderRange[32];
    public int Count;

    /// <summary>RFC 9113 6.5.2's size of the list: name + value + 32 per field, kept or not.</summary>
    public long ListSize;

    /// <summary>Fields decoded, kept or not.</summary>
    public int FieldCount;

    /// <summary>The list went over a limit: fields after that are not kept.</summary>
    public bool Overflow;

    public void Clear()
    {
        Length = 0;
        Count = 0;
        ListSize = 0;
        FieldCount = 0;
        Overflow = false;
    }

    public ReadOnlySpan<byte> Name(int i) => Buffer.AsSpan(Ranges[i].NameStart, Ranges[i].NameLength);

    public ReadOnlySpan<byte> Value(int i) => Buffer.AsSpan(Ranges[i].ValueStart, Ranges[i].ValueLength);

    /// <summary>Room for <paramref name="n"/> more bytes.</summary>
    public Span<byte> Reserve(int n)
    {
        if (Length + n > Buffer.Length)
        {
            byte[] nb = ArrayPool<byte>.Shared.Rent(Math.Max(Buffer.Length * 2, Length + n));
            Buffer.AsSpan(0, Length).CopyTo(nb);
            ArrayPool<byte>.Shared.Return(Buffer);
            Buffer = nb;
        }
        return Buffer.AsSpan(Length, n);
    }

    public void AddRange(int nameStart, int nameLength, int valueStart, int valueLength)
    {
        if (Count == Ranges.Length) Array.Resize(ref Ranges, Ranges.Length * 2);
        Ranges[Count++] = new HeaderRange { NameStart = nameStart, NameLength = nameLength, ValueStart = valueStart, ValueLength = valueLength, LineStart = nameStart, LineEnd = valueStart + valueLength };
    }

    public void Dispose()
    {
        byte[] b = Buffer;
        Buffer = [];
        if (b.Length != 0) ArrayPool<byte>.Shared.Return(b);
    }
}

/// <summary>The HPACK decoder of one connection (its dynamic table).</summary>
internal sealed class HpackDecoder
{
    readonly int _maxTableSize;
    readonly List<(byte[] Name, byte[] Value)> _table = [];   // newest last
    int _tableSize;
    int _capacity;

    /// <summary>A decoder whose table holds at most <paramref name="maxTableSize"/> bytes (the size this end advertises).</summary>
    public HpackDecoder(int maxTableSize)
    {
        _maxTableSize = maxTableSize;
        _capacity = maxTableSize;
    }

    /// <summary>The dynamic table's size now (RFC 7541 4.1).</summary>
    public int TableSize => _tableSize;

    /// <summary>
    /// Decodes one complete header block into <paramref name="into"/>, keeping at most
    /// <paramref name="maxFields"/> fields and <paramref name="maxListSize"/> bytes of list
    /// (then <see cref="HpackFields.Overflow"/>). Throws <see cref="HpackException"/> on a malformed block.
    /// </summary>
    public void Decode(ReadOnlySpan<byte> block, HpackFields into, int maxFields, int maxListSize)
    {
        into.Clear();
        int p = 0;
        bool fieldSeen = false;
        while (p < block.Length)
        {
            byte b = block[p];
            if ((b & 0x80) != 0)
            {
                // Indexed field.
                int index = ReadInt(block, ref p, 7);
                if (index == 0) throw new HpackException("index 0");
                (byte[] n, byte[] v) = Entry(index);
                Emit(into, n, v, maxFields, maxListSize);
                fieldSeen = true;
            }
            else if ((b & 0xE0) == 0x20)
            {
                // Dynamic table size update: only before the first field.
                if (fieldSeen) throw new HpackException("a table size update after a field");
                int size = ReadInt(block, ref p, 5);
                if (size > _maxTableSize) throw new HpackException("a table size update above the advertised size");
                _capacity = size;
                Evict(0);
            }
            else
            {
                // Literal: with incremental indexing (01), without (0000), never indexed (0001).
                bool index = (b & 0xC0) == 0x40;
                int nameIndex = ReadInt(block, ref p, index ? 6 : 4);
                int nameStart = into.Length;
                if (nameIndex != 0)
                {
                    ReadOnlySpan<byte> n = Entry(nameIndex).Name;
                    n.CopyTo(into.Reserve(n.Length));
                    into.Length += n.Length;
                }
                else
                {
                    ReadString(block, ref p, into);
                }
                int nameLength = into.Length - nameStart;
                int valueStart = into.Length;
                ReadString(block, ref p, into);
                int valueLength = into.Length - valueStart;
                ReadOnlySpan<byte> name = into.Buffer.AsSpan(nameStart, nameLength), value = into.Buffer.AsSpan(valueStart, valueLength);
                if (index) Insert(name, value);
                into.Length = nameStart;
                Emit(into, into.Buffer.AsSpan(nameStart, nameLength), into.Buffer.AsSpan(valueStart, valueLength), maxFields, maxListSize);
                fieldSeen = true;
            }
        }
    }

    static void Emit(HpackFields into, ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, int maxFields, int maxListSize)
    {
        into.FieldCount++;
        into.ListSize += name.Length + value.Length + 32;
        if (into.Overflow || into.FieldCount > maxFields || into.ListSize > maxListSize)
        {
            into.Overflow = true;
            return;
        }
        int start = into.Length;
        // A literal's name and value already sit at start: the copies are then moves in place (CopyTo is overlap-safe).
        Span<byte> dst = into.Reserve(name.Length + value.Length);
        name.CopyTo(dst);
        value.CopyTo(dst[name.Length..]);
        into.Length = start + name.Length + value.Length;
        into.AddRange(start, name.Length, start + name.Length, value.Length);
    }

    (byte[] Name, byte[] Value) Entry(int index)
    {
        if (index <= StaticCount) return (s_staticNames[index - 1], s_staticValues[index - 1]);
        int d = index - StaticCount;
        if (d > _table.Count) throw new HpackException("an index past the dynamic table");
        return _table[^d];
    }

    void Insert(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        int size = name.Length + value.Length + 32;
        if (size > _capacity)
        {
            // RFC 7541 4.4: an entry larger than the table empties it.
            _table.Clear();
            _tableSize = 0;
            return;
        }
        Evict(size);
        _table.Add((name.ToArray(), value.ToArray()));
        _tableSize += size;
    }

    void Evict(int room)
    {
        int drop = 0;
        while (_tableSize + room > _capacity && drop < _table.Count)
        {
            (byte[] n, byte[] v) = _table[drop++];
            _tableSize -= n.Length + v.Length + 32;
        }
        if (drop > 0) _table.RemoveRange(0, drop);
    }

    /// <summary>An HPACK integer with an <paramref name="prefix"/>-bit prefix, at most 2^24 (more is an attack, not a header).</summary>
    internal static int ReadInt(ReadOnlySpan<byte> b, ref int p, int prefix)
    {
        if (p >= b.Length) throw new HpackException("truncated integer");
        int max = (1 << prefix) - 1;
        int v = b[p++] & max;
        if (v < max) return v;
        int shift = 0;
        while (true)
        {
            if (p >= b.Length) throw new HpackException("truncated integer");
            byte x = b[p++];
            v += (x & 0x7F) << shift;
            shift += 7;
            if (v > 1 << 24 || shift > 28) throw new HpackException("integer too large");
            if ((x & 0x80) == 0) return v;
        }
    }

    /// <summary>A string literal, appended to <paramref name="into"/>'s buffer.</summary>
    static void ReadString(ReadOnlySpan<byte> b, ref int p, HpackFields into)
    {
        if (p >= b.Length) throw new HpackException("truncated string");
        bool huffman = (b[p] & 0x80) != 0;
        int len = ReadInt(b, ref p, 7);
        if (len > b.Length - p) throw new HpackException("a string longer than its block");
        ReadOnlySpan<byte> s = b.Slice(p, len);
        p += len;
        if (!huffman)
        {
            s.CopyTo(into.Reserve(len));
            into.Length += len;
            return;
        }
        // The shortest code is 5 bits.
        int n = Huffman.Decode(s, into.Reserve(len * 8 / 5 + 1));
        into.Length += n;
    }

    const int StaticCount = 61;
    static readonly byte[][] s_staticNames = new byte[StaticCount][];
    static readonly byte[][] s_staticValues = new byte[StaticCount][];

    static HpackDecoder()
    {
        for (int i = 0; i < StaticCount; i++)
        {
            s_staticNames[i] = System.Text.Encoding.ASCII.GetBytes(Hpack.Static[i].Name);
            s_staticValues[i] = System.Text.Encoding.ASCII.GetBytes(Hpack.Static[i].Value);
        }
    }
}

/// <summary>The HPACK encoder: literal fields without indexing, never Huffman-coded.</summary>
internal static class HpackEncoder
{
    /// <summary>Writes <c>:status</c>: indexed when the static table has it.</summary>
    public static void WriteStatus(int status, ArrayBufferWriter<byte> w)
    {
        int idx = status switch { 200 => 8, 204 => 9, 206 => 10, 304 => 11, 400 => 12, 404 => 13, 500 => 14, _ => 0 };
        if (idx != 0)
        {
            w.GetSpan(1)[0] = (byte)(0x80 | idx);
            w.Advance(1);
            return;
        }
        // Literal without indexing, name index 8 (:status).
        Span<byte> d = w.GetSpan(5);
        d[0] = 0x08;
        d[1] = 3;
        d[2] = (byte)('0' + status / 100);
        d[3] = (byte)('0' + status / 10 % 10);
        d[4] = (byte)('0' + status % 10);
        w.Advance(5);
    }

    /// <summary>Writes a field (the name in lower case already) as a literal without indexing.</summary>
    public static void WriteField(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, ArrayBufferWriter<byte> w)
    {
        int idx = Hpack.StaticNameIndex(name);
        if (idx != 0)
        {
            WriteInt(idx, 4, 0x00, w);
        }
        else
        {
            WriteInt(0, 4, 0x00, w);
            WriteInt(name.Length, 7, 0x00, w);
            name.CopyTo(w.GetSpan(name.Length));
            w.Advance(name.Length);
        }
        WriteInt(value.Length, 7, 0x00, w);
        value.CopyTo(w.GetSpan(value.Length));
        w.Advance(value.Length);
    }

    public static void WriteInt(int v, int prefix, byte flags, IBufferWriter<byte> w)
    {
        Span<byte> d = w.GetSpan(6);
        int max = (1 << prefix) - 1;
        if (v < max)
        {
            d[0] = (byte)(flags | v);
            w.Advance(1);
            return;
        }
        d[0] = (byte)(flags | max);
        int n = 1;
        v -= max;
        while (v >= 0x80)
        {
            d[n++] = (byte)(v & 0x7F | 0x80);
            v >>= 7;
        }
        d[n++] = (byte)v;
        w.Advance(n);
    }
}

/// <summary>The tables of RFC 7541.</summary>
internal static class Hpack
{
    public static (string Name, string Value)[] Static => s_static;

    static readonly Dictionary<string, int> s_nameIndex = new(StringComparer.Ordinal);

    // Runs after the field initialisers, so the tables below are set.
    static Hpack()
    {
        for (int i = 0; i < s_static.Length; i++) s_nameIndex.TryAdd(s_static[i].Name, i + 1);
    }

    /// <summary>The static index of a name (lower case), or 0.</summary>
    public static int StaticNameIndex(ReadOnlySpan<byte> name)
    {
        if (name.Length > 27) return 0;
        Span<char> c = stackalloc char[name.Length];
        for (int i = 0; i < name.Length; i++) c[i] = (char)name[i];
        return s_nameIndex.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(c, out int idx) ? idx : 0;
    }

    internal static readonly uint[] s_codes =
    [
        0x1ff8, 0x7fffd8, 0xfffffe2, 0xfffffe3, 0xfffffe4, 0xfffffe5, 0xfffffe6, 0xfffffe7,
        0xfffffe8, 0xffffea, 0x3ffffffc, 0xfffffe9, 0xfffffea, 0x3ffffffd, 0xfffffeb, 0xfffffec,
        0xfffffed, 0xfffffee, 0xfffffef, 0xffffff0, 0xffffff1, 0xffffff2, 0x3ffffffe, 0xffffff3,
        0xffffff4, 0xffffff5, 0xffffff6, 0xffffff7, 0xffffff8, 0xffffff9, 0xffffffa, 0xffffffb,
        0x14, 0x3f8, 0x3f9, 0xffa, 0x1ff9, 0x15, 0xf8, 0x7fa,
        0x3fa, 0x3fb, 0xf9, 0x7fb, 0xfa, 0x16, 0x17, 0x18,
        0x0, 0x1, 0x2, 0x19, 0x1a, 0x1b, 0x1c, 0x1d,
        0x1e, 0x1f, 0x5c, 0xfb, 0x7ffc, 0x20, 0xffb, 0x3fc,
        0x1ffa, 0x21, 0x5d, 0x5e, 0x5f, 0x60, 0x61, 0x62,
        0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a,
        0x6b, 0x6c, 0x6d, 0x6e, 0x6f, 0x70, 0x71, 0x72,
        0xfc, 0x73, 0xfd, 0x1ffb, 0x7fff0, 0x1ffc, 0x3ffc, 0x22,
        0x7ffd, 0x3, 0x23, 0x4, 0x24, 0x5, 0x25, 0x26,
        0x27, 0x6, 0x74, 0x75, 0x28, 0x29, 0x2a, 0x7,
        0x2b, 0x76, 0x2c, 0x8, 0x9, 0x2d, 0x77, 0x78,
        0x79, 0x7a, 0x7b, 0x7ffe, 0x7fc, 0x3ffd, 0x1ffd, 0xffffffc,
        0xfffe6, 0x3fffd2, 0xfffe7, 0xfffe8, 0x3fffd3, 0x3fffd4, 0x3fffd5, 0x7fffd9,
        0x3fffd6, 0x7fffda, 0x7fffdb, 0x7fffdc, 0x7fffdd, 0x7fffde, 0xffffeb, 0x7fffdf,
        0xffffec, 0xffffed, 0x3fffd7, 0x7fffe0, 0xffffee, 0x7fffe1, 0x7fffe2, 0x7fffe3,
        0x7fffe4, 0x1fffdc, 0x3fffd8, 0x7fffe5, 0x3fffd9, 0x7fffe6, 0x7fffe7, 0xffffef,
        0x3fffda, 0x1fffdd, 0xfffe9, 0x3fffdb, 0x3fffdc, 0x7fffe8, 0x7fffe9, 0x1fffde,
        0x7fffea, 0x3fffdd, 0x3fffde, 0xfffff0, 0x1fffdf, 0x3fffdf, 0x7fffeb, 0x7fffec,
        0x1fffe0, 0x1fffe1, 0x3fffe0, 0x1fffe2, 0x7fffed, 0x3fffe1, 0x7fffee, 0x7fffef,
        0xfffea, 0x3fffe2, 0x3fffe3, 0x3fffe4, 0x7ffff0, 0x3fffe5, 0x3fffe6, 0x7ffff1,
        0x3ffffe0, 0x3ffffe1, 0xfffeb, 0x7fff1, 0x3fffe7, 0x7ffff2, 0x3fffe8, 0x1ffffec,
        0x3ffffe2, 0x3ffffe3, 0x3ffffe4, 0x7ffffde, 0x7ffffdf, 0x3ffffe5, 0xfffff1, 0x1ffffed,
        0x7fff2, 0x1fffe3, 0x3ffffe6, 0x7ffffe0, 0x7ffffe1, 0x3ffffe7, 0x7ffffe2, 0xfffff2,
        0x1fffe4, 0x1fffe5, 0x3ffffe8, 0x3ffffe9, 0xffffffd, 0x7ffffe3, 0x7ffffe4, 0x7ffffe5,
        0xfffec, 0xfffff3, 0xfffed, 0x1fffe6, 0x3fffe9, 0x1fffe7, 0x1fffe8, 0x7ffff3,
        0x3fffea, 0x3fffeb, 0x1ffffee, 0x1ffffef, 0xfffff4, 0xfffff5, 0x3ffffea, 0x7ffff4,
        0x3ffffeb, 0x7ffffe6, 0x3ffffec, 0x3ffffed, 0x7ffffe7, 0x7ffffe8, 0x7ffffe9, 0x7ffffea,
        0x7ffffeb, 0xffffffe, 0x7ffffec, 0x7ffffed, 0x7ffffee, 0x7ffffef, 0x7fffff0, 0x3ffffee,
    ];

    internal static readonly byte[] s_lengths =
    [
        13, 23, 28, 28, 28, 28, 28, 28, 28, 24, 30, 28, 28, 30, 28, 28,
        28, 28, 28, 28, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 28,
        6, 10, 10, 12, 13, 6, 8, 11, 10, 10, 8, 11, 8, 6, 6, 6,
        5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 7, 8, 15, 6, 12, 10,
        13, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
        7, 7, 7, 7, 7, 7, 7, 7, 8, 7, 8, 13, 19, 13, 14, 6,
        15, 5, 6, 5, 6, 5, 6, 6, 6, 5, 7, 7, 6, 6, 6, 5,
        6, 7, 6, 5, 5, 6, 7, 7, 7, 7, 7, 15, 11, 14, 13, 28,
        20, 22, 20, 20, 22, 22, 22, 23, 22, 23, 23, 23, 23, 23, 24, 23,
        24, 24, 22, 23, 24, 23, 23, 23, 23, 21, 22, 23, 22, 23, 23, 24,
        22, 21, 20, 22, 22, 23, 23, 21, 23, 22, 22, 24, 21, 22, 23, 23,
        21, 21, 22, 21, 23, 22, 23, 23, 20, 22, 22, 22, 23, 22, 22, 23,
        26, 26, 20, 19, 22, 23, 22, 25, 26, 26, 26, 27, 27, 26, 24, 25,
        19, 21, 26, 27, 27, 26, 27, 24, 21, 21, 26, 26, 28, 27, 27, 27,
        20, 24, 20, 21, 22, 21, 21, 23, 22, 22, 25, 25, 24, 24, 26, 23,
        26, 27, 26, 26, 27, 27, 27, 27, 27, 28, 27, 27, 27, 27, 27, 26,
    ];

    static readonly (string Name, string Value)[] s_static =
    [
        (":authority", ""),
        (":method", "GET"),
        (":method", "POST"),
        (":path", "/"),
        (":path", "/index.html"),
        (":scheme", "http"),
        (":scheme", "https"),
        (":status", "200"),
        (":status", "204"),
        (":status", "206"),
        (":status", "304"),
        (":status", "400"),
        (":status", "404"),
        (":status", "500"),
        ("accept-charset", ""),
        ("accept-encoding", "gzip, deflate"),
        ("accept-language", ""),
        ("accept-ranges", ""),
        ("accept", ""),
        ("access-control-allow-origin", ""),
        ("age", ""),
        ("allow", ""),
        ("authorization", ""),
        ("cache-control", ""),
        ("content-disposition", ""),
        ("content-encoding", ""),
        ("content-language", ""),
        ("content-length", ""),
        ("content-location", ""),
        ("content-range", ""),
        ("content-type", ""),
        ("cookie", ""),
        ("date", ""),
        ("etag", ""),
        ("expect", ""),
        ("expires", ""),
        ("from", ""),
        ("host", ""),
        ("if-match", ""),
        ("if-modified-since", ""),
        ("if-none-match", ""),
        ("if-range", ""),
        ("if-unmodified-since", ""),
        ("last-modified", ""),
        ("link", ""),
        ("location", ""),
        ("max-forwards", ""),
        ("proxy-authenticate", ""),
        ("proxy-authorization", ""),
        ("range", ""),
        ("referer", ""),
        ("refresh", ""),
        ("retry-after", ""),
        ("server", ""),
        ("set-cookie", ""),
        ("strict-transport-security", ""),
        ("transfer-encoding", ""),
        ("user-agent", ""),
        ("vary", ""),
        ("via", ""),
        ("www-authenticate", ""),
    ];

}

/// <summary>The Huffman code of RFC 7541 appendix B.</summary>
internal static class Huffman
{
    // A binary tree: node i's children at 2i and 2i+1; a value >= 0x10000 is a leaf (symbol + 0x10000), 0 is absent.
    static readonly int[] s_tree = Build();

    static int[] Build()
    {
        var t = new int[2 * 512];
        int next = 1;
        for (int sym = 0; sym < 256; sym++)
        {
            uint code = Hpack.s_codes[sym];
            int len = Hpack.s_lengths[sym];
            int node = 0;
            for (int i = len - 1; i >= 0; i--)
            {
                int bit = (int)(code >> i) & 1;
                int slot = 2 * node + bit;
                if (i == 0)
                {
                    t[slot] = 0x10000 + sym;
                }
                else
                {
                    if (t[slot] == 0) t[slot] = next++;
                    node = t[slot];
                }
            }
        }
        return t;
    }

    /// <summary>Decodes <paramref name="src"/> into <paramref name="dst"/>; throws <see cref="HpackException"/> on an invalid code or padding.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int[] t = s_tree;
        int node = 0, n = 0, pending = 0;
        bool allOnes = true;
        foreach (byte b in src)
        {
            for (int i = 7; i >= 0; i--)
            {
                int bit = (b >> i) & 1;
                int next = t[2 * node + bit];
                if (next == 0) throw new HpackException("an invalid Huffman code (EOS)");
                pending++;
                allOnes &= bit == 1;
                if (next >= 0x10000)
                {
                    dst[n++] = (byte)(next - 0x10000);
                    node = 0;
                    pending = 0;
                    allOnes = true;
                }
                else
                {
                    node = next;
                }
            }
        }
        if (pending > 7 || !allOnes) throw new HpackException("invalid Huffman padding");
        return n;
    }

    /// <summary>Encodes (tests only: the encoder here never Huffman-codes).</summary>
    internal static byte[] Encode(ReadOnlySpan<byte> src)
    {
        var o = new List<byte>();
        ulong acc = 0;
        int bits = 0;
        foreach (byte s in src)
        {
            acc = (acc << Hpack.s_lengths[s]) | Hpack.s_codes[s];
            bits += Hpack.s_lengths[s];
            while (bits >= 8)
            {
                bits -= 8;
                o.Add((byte)(acc >> bits));
            }
        }
        if (bits > 0) o.Add((byte)((acc << (8 - bits)) | (0xFFu >> bits)));
        return [.. o];
    }
}
