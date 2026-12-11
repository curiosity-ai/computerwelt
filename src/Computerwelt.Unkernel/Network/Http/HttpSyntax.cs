// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpSyntax.cs (the same
// organisation's sandbox), for the HTTP interception stage of the guest's
// network (HttpInterceptor.cs): byte classes of RFC 9110 and RFC 9112.

namespace Computerwelt.Unkernel.Network;

/// <summary>Byte classes of HTTP/1.1 syntax.</summary>
internal static class HttpSyntax
{
    // 1: tchar. 2: field-vchar or obs-text (VCHAR and 0x80-0xFF). 4: target
    // byte (VCHAR without '#'; obs-text is rejected in targets). 8: host
    // byte of a reg-name or literal (letters, digits, '-', '.', '_', ':', '[', ']').
    private static readonly byte[] s_class = BuildClasses();

    private static byte[] BuildClasses()
    {
        var c = new byte[256];
        const string tchar = "!#$%&'*+-.^_`|~";
        for (int b = 0; b < 256; b++)
        {
            bool alnum = (b >= '0' && b <= '9') || (b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z');
            if (alnum || tchar.Contains((char)b, StringComparison.Ordinal))
            {
                c[b] |= 1;
            }
            if ((b > 0x20 && b < 0x7F) || b >= 0x80)
            {
                c[b] |= 2;
            }
            if (b > 0x20 && b < 0x7F && b != '#')
            {
                c[b] |= 4;
            }
            if (alnum || b == '-' || b == '.' || b == '_' || b == ':' || b == '[' || b == ']')
            {
                c[b] |= 8;
            }
        }
        return c;
    }

    /// <summary>Whether b is a tchar.</summary>
    public static bool IsTChar(byte b) => (s_class[b] & 1) != 0;

    /// <summary>Whether s is a non-empty token.</summary>
    public static bool IsToken(ReadOnlySpan<byte> s)
    {
        if (s.Length == 0)
        {
            return false;
        }
        foreach (byte b in s)
        {
            if ((s_class[b] & 1) == 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether s is a field value: field-vchar, obs-text, SP, and HTAB, with
    /// no leading or trailing whitespace. NUL, CR, and LF are never allowed.
    /// </summary>
    public static bool IsFieldValue(ReadOnlySpan<byte> s)
    {
        foreach (byte b in s)
        {
            if ((s_class[b] & 2) == 0 && b != (byte)' ' && b != (byte)'\t')
            {
                return false;
            }
        }
        return s.Length == 0 || (s[0] != (byte)' ' && s[0] != (byte)'\t' && s[^1] != (byte)' ' && s[^1] != (byte)'\t');
    }

    /// <summary>Whether every byte of s may appear in a request target.</summary>
    public static bool IsTarget(ReadOnlySpan<byte> s)
    {
        foreach (byte b in s)
        {
            if ((s_class[b] & 4) == 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether every byte of s may appear in a host.</summary>
    public static bool IsHostBytes(ReadOnlySpan<byte> s)
    {
        foreach (byte b in s)
        {
            if ((s_class[b] & 8) == 0)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Splits an authority (host or host:port, IPv6 literals in brackets)
    /// into a lower-case host without brackets, written to hostOut, and a
    /// port (-1 when absent). It accepts reg-names of letters, digits, '-',
    /// '.', and '_' without a trailing dot, IPv4 literals, and IPv6
    /// literals; it rejects userinfo, zones, and empty or oversized parts.
    /// </summary>
    public static bool TryParseAuthority(ReadOnlySpan<byte> authority, Span<byte> hostOut, out int hostLength, out int port)
    {
        hostLength = 0;
        port = -1;
        if (authority.Length == 0 || authority.Length > 261 || !IsHostBytes(authority))
        {
            return false;
        }
        ReadOnlySpan<byte> host;
        ReadOnlySpan<byte> rest;
        bool ipv6 = false;
        if (authority[0] == (byte)'[')
        {
            int close = authority.IndexOf((byte)']');
            if (close < 0)
            {
                return false;
            }
            host = authority[1..close];
            rest = authority[(close + 1)..];
            ipv6 = true;
            if (!System.Net.IPAddress.TryParse(System.Text.Encoding.ASCII.GetString(host), out System.Net.IPAddress? a) ||
                a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return false;
            }
        }
        else
        {
            int colon = authority.IndexOf((byte)':');
            host = colon < 0 ? authority : authority[..colon];
            rest = colon < 0 ? default : authority[colon..];
            if (host.IndexOfAny((byte)'[', (byte)']') >= 0)
            {
                return false;
            }
        }
        if (rest.Length > 0)
        {
            if (rest[0] != (byte)':' || rest.Length < 2 || rest.Length > 6)
            {
                return false;
            }
            int p = 0;
            foreach (byte b in rest[1..])
            {
                if (b < (byte)'0' || b > (byte)'9')
                {
                    return false;
                }
                p = p * 10 + (b - '0');
            }
            if (p == 0 || p > 65535)
            {
                return false;
            }
            port = p;
        }
        if (host.Length == 0 || host.Length > 253 || host.Length > hostOut.Length)
        {
            return false;
        }
        if (!ipv6)
        {
            if (host[^1] == (byte)'.' || host[0] == (byte)'.' || host.IndexOf(".."u8) >= 0 || host.IndexOf((byte)':') >= 0)
            {
                return false;
            }
        }
        for (int i = 0; i < host.Length; i++)
        {
            byte b = host[i];
            hostOut[i] = b >= (byte)'A' && b <= (byte)'Z' ? (byte)(b | 0x20) : b;
        }
        hostLength = host.Length;
        return true;
    }

    /// <summary>Parses a non-negative decimal of at most 18 digits (no sign, no spaces).</summary>
    public static bool TryParseDecimal(ReadOnlySpan<byte> s, out long value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 18)
        {
            return false;
        }
        foreach (byte b in s)
        {
            if (b < (byte)'0' || b > (byte)'9')
            {
                return false;
            }
            value = value * 10 + (b - '0');
        }
        return true;
    }

    /// <summary>The reason phrase of a status code that deny responses use.</summary>
    public static string Reason(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        407 => "Proxy Authentication Required",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Content Too Large",
        414 => "URI Too Long",
        417 => "Expectation Failed",
        421 => "Misdirected Request",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        451 => "Unavailable For Legal Reasons",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        505 => "HTTP Version Not Supported",
        _ => "Error",
    };
}
