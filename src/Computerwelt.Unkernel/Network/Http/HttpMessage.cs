// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpMessage.cs (the same
// organisation's sandbox), for the HTTP interception stage of the guest's
// network (HttpInterceptor.cs): views of a parsed request that the header rules match;
// they borrow the connection buffer, so matching allocates nothing.

using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>The offsets of one header field inside a header block.</summary>
internal struct HeaderRange
{
    /// <summary>Offset of the field name.</summary>
    public int NameStart;

    /// <summary>Length of the field name.</summary>
    public int NameLength;

    /// <summary>Offset of the field value, without surrounding whitespace.</summary>
    public int ValueStart;

    /// <summary>Length of the field value.</summary>
    public int ValueLength;

    /// <summary>Offset of the first byte of the field line.</summary>
    public int LineStart;

    /// <summary>Offset just past the CRLF that ends the field line.</summary>
    public int LineEnd;
}

/// <summary>The header fields of one message, in wire order.</summary>
internal readonly ref struct HttpHeaderView
{
    private readonly ReadOnlySpan<byte> _block;
    private readonly ReadOnlySpan<HeaderRange> _ranges;

    /// <summary>A view of ranges inside block.</summary>
    public HttpHeaderView(ReadOnlySpan<byte> block, ReadOnlySpan<HeaderRange> ranges)
    {
        _block = block;
        _ranges = ranges;
    }

    /// <summary>The number of fields.</summary>
    public int Count => _ranges.Length;

    /// <summary>The name of field i, as sent.</summary>
    public ReadOnlySpan<byte> Name(int i) => _block.Slice(_ranges[i].NameStart, _ranges[i].NameLength);

    /// <summary>The value of field i, without surrounding whitespace.</summary>
    public ReadOnlySpan<byte> Value(int i) => _block.Slice(_ranges[i].ValueStart, _ranges[i].ValueLength);

    /// <summary>The index of the first field named name (ASCII case-insensitive) at or after start, or -1.</summary>
    public int IndexOf(ReadOnlySpan<byte> name, int start = 0)
    {
        for (int i = start; i < _ranges.Length; i++)
        {
            if (Ascii.EqualsIgnoreCase(Name(i), name))
            {
                return i;
            }
        }
        return -1;
    }
}

/// <summary>Request schemes that rules match.</summary>
internal enum HttpScheme : byte
{
    /// <summary>No scheme constraint (rules only).</summary>
    Any = 0,

    /// <summary>Plain HTTP.</summary>
    Http = 1,

    /// <summary>HTTP inside intercepted TLS.</summary>
    Https = 2,
}

/// <summary>The parts of a request that rules match.</summary>
internal readonly ref struct HttpRequestView
{
    /// <summary>The request's scheme.</summary>
    public readonly HttpScheme Scheme;

    /// <summary>The method token, as sent.</summary>
    public readonly ReadOnlySpan<byte> Method;

    /// <summary>The host in lower case: a DNS name, an IPv4 literal, or an IPv6 literal without brackets.</summary>
    public readonly ReadOnlySpan<byte> Host;

    /// <summary>The destination port.</summary>
    public readonly int Port;

    /// <summary>The path of the target without the query.</summary>
    public readonly ReadOnlySpan<byte> Path;

    /// <summary>The header fields.</summary>
    public readonly HttpHeaderView Headers;

    /// <summary>A view of one request.</summary>
    public HttpRequestView(HttpScheme scheme, ReadOnlySpan<byte> method, ReadOnlySpan<byte> host, int port, ReadOnlySpan<byte> path, HttpHeaderView headers)
    {
        Scheme = scheme;
        Method = method;
        Host = host;
        Port = port;
        Path = path;
        Headers = headers;
    }
}
