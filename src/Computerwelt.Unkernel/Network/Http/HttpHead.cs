// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpHead.cs (the same
// organisation's sandbox), for the HTTP interception stage of the guest's
// network (HttpInterceptor.cs): strict request head parsing, and lenient but
// bounded response head parsing.
//
// Requests are parsed security first (RFC 9112 with no leniency): every
// line ends in CRLF, there is no obs-fold, header names are tokens, values
// hold no CR, LF, or NUL, framing is unambiguous, and the target is in a
// canonical form so that path rules cannot be bypassed by dot segments or
// encoded separators. The parser records offsets into the reader's buffer
// and allocates nothing.

using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>How a message body is delimited.</summary>
internal enum BodyKind : byte
{
    None,
    Length,
    Chunked,
    Close,
}

/// <summary>The form of a request target.</summary>
internal enum TargetForm : byte
{
    Origin,
    Absolute,
    Authority,
    Asterisk,
}

/// <summary>A rejected request: the status to answer and a reason for the audit record.</summary>
internal readonly record struct HeadError(int Status, string Reason)
{
    public bool IsError => Status != 0;
}

/// <summary>One parsed request head; the instance is reused for every request of a connection.</summary>
internal sealed class RequestHead
{
    public readonly HeaderRange[] Headers;
    public int HeaderCount;
    public int HeadLength;
    public int MethodStart, MethodLength;
    public int TargetStart, TargetLength;
    public int PathStart, PathLength;
    public int QueryEnd;
    public int VersionMinor;
    public TargetForm Form;
    public BodyKind Body;
    public long ContentLength;
    public readonly byte[] Host = new byte[256];
    public int HostLength;
    public int Port;
    public bool HttpsAbsolute;
    public bool ExpectContinue;
    public bool KeepAlive;
    public bool Websocket;
    public bool StripH2c;
    public int HostIndex;
    public int ConnectionIndexes;

    public RequestHead(int maxHeaders) => Headers = new HeaderRange[maxHeaders];

    public ReadOnlySpan<byte> Method(byte[] buf) => buf.AsSpan(MethodStart, MethodLength);

    public ReadOnlySpan<byte> Path(byte[] buf) => Form == TargetForm.Asterisk ? "*"u8 : buf.AsSpan(PathStart, PathLength);

    public ReadOnlySpan<byte> HostSpan => Host.AsSpan(0, HostLength);

    public bool IsMethod(byte[] buf, ReadOnlySpan<byte> m) => Method(buf).SequenceEqual(m);
}

/// <summary>The parser of request heads.</summary>
internal static class HeadParser
{
    private static readonly HeadError Ok = default;

    /// <summary>
    /// Parses the request head at the start of r's buffer (r.Start is 0).
    /// Returns Ok with head filled, an error, or Ok with HeadLength 0 when
    /// the stream ended cleanly before a request started.
    /// </summary>
    public static HeadError ParseRequest(HttpReader r, RequestHead h, in HttpLimits limits)
    {
        h.HeadLength = 0;
        h.HeaderCount = 0;
        r.Compact();
        int pos = 0;
        // Skip at most two empty lines before the request line (RFC 9112 2.2).
        for (int skipped = 0; ; skipped++)
        {
            if (r.End == pos && !r.Fill())
            {
                return Ok;
            }
            byte[] b0 = r.Buffer;
            if (b0[pos] != (byte)'\r' && b0[pos] != (byte)'\n')
            {
                break;
            }
            if (skipped == 2)
            {
                return new HeadError(400, "empty lines before the request line");
            }
            int lf0 = r.FindLF(pos, 2, out _);
            if (lf0 != pos + 1 || b0[pos] != (byte)'\r')
            {
                return new HeadError(400, "bare CR or LF before the request line");
            }
            pos = lf0 + 1;
        }
        int lf = r.FindLF(pos, limits.MaxRequestLine, out bool tooLong);
        if (lf < 0)
        {
            return tooLong ? new HeadError(414, "request line too long") : new HeadError(400, "truncated request line");
        }
        byte[] buf = r.Buffer;
        if (lf == pos || buf[lf - 1] != (byte)'\r')
        {
            return new HeadError(400, "request line does not end in CRLF");
        }
        HeadError e = ParseRequestLine(buf, pos, lf - 1, h);
        if (e.IsError)
        {
            return e;
        }
        pos = lf + 1;
        int headStart = pos;
        while (true)
        {
            int remaining = limits.MaxHeaderBytes - (pos - headStart);
            lf = r.FindLF(pos, Math.Max(remaining, 1), out tooLong);
            if (lf < 0)
            {
                return tooLong ? new HeadError(431, "header block too large") : new HeadError(400, "truncated header block");
            }
            buf = r.Buffer;
            if (lf == pos || buf[lf - 1] != (byte)'\r')
            {
                return new HeadError(400, "header line does not end in CRLF");
            }
            int lineEnd = lf - 1;
            if (lineEnd == pos)
            {
                pos = lf + 1;
                break;
            }
            if (h.HeaderCount == h.Headers.Length || h.HeaderCount == limits.MaxHeaders)
            {
                return new HeadError(431, "too many header fields");
            }
            e = ParseField(buf, pos, lineEnd, lf + 1, ref h.Headers[h.HeaderCount]);
            if (e.IsError)
            {
                return e;
            }
            h.HeaderCount++;
            pos = lf + 1;
        }
        h.HeadLength = pos;
        return Interpret(buf, h);
    }

    private static HeadError ParseRequestLine(byte[] buf, int start, int end, RequestHead h)
    {
        ReadOnlySpan<byte> line = buf.AsSpan(start, end - start);
        int sp1 = line.IndexOf((byte)' ');
        if (sp1 <= 0)
        {
            return new HeadError(400, "malformed request line");
        }
        int sp2 = line[(sp1 + 1)..].IndexOf((byte)' ');
        if (sp2 <= 0)
        {
            return new HeadError(400, "malformed request line");
        }
        sp2 += sp1 + 1;
        ReadOnlySpan<byte> method = line[..sp1];
        ReadOnlySpan<byte> target = line[(sp1 + 1)..sp2];
        ReadOnlySpan<byte> version = line[(sp2 + 1)..];
        if (!HttpSyntax.IsToken(method))
        {
            return new HeadError(400, "invalid method");
        }
        if (!HttpSyntax.IsTarget(target))
        {
            return new HeadError(400, "invalid request target");
        }
        if (version.SequenceEqual("HTTP/1.1"u8))
        {
            h.VersionMinor = 1;
        }
        else if (version.SequenceEqual("HTTP/1.0"u8))
        {
            h.VersionMinor = 0;
        }
        else
        {
            bool wellFormed = version.Length == 8 && version.StartsWith("HTTP/"u8) && char.IsAsciiDigit((char)version[5]) && version[6] == (byte)'.' && char.IsAsciiDigit((char)version[7]);
            return wellFormed ? new HeadError(505, "unsupported HTTP version") : new HeadError(400, "malformed request line");
        }
        h.MethodStart = start;
        h.MethodLength = sp1;
        h.TargetStart = start + sp1 + 1;
        h.TargetLength = target.Length;
        return Ok;
    }

    private static HeadError ParseField(byte[] buf, int start, int end, int next, ref HeaderRange f)
    {
        ReadOnlySpan<byte> line = buf.AsSpan(start, end - start);
        if (line[0] == (byte)' ' || line[0] == (byte)'\t')
        {
            return new HeadError(400, "obsolete line folding");
        }
        int colon = line.IndexOf((byte)':');
        if (colon <= 0 || !HttpSyntax.IsToken(line[..colon]))
        {
            return new HeadError(400, "invalid header name");
        }
        int vs = colon + 1;
        int ve = line.Length;
        while (vs < ve && (line[vs] == (byte)' ' || line[vs] == (byte)'\t'))
        {
            vs++;
        }
        while (ve > vs && (line[ve - 1] == (byte)' ' || line[ve - 1] == (byte)'\t'))
        {
            ve--;
        }
        if (!HttpSyntax.IsFieldValue(line[vs..ve]))
        {
            return new HeadError(400, "invalid header value");
        }
        f.LineStart = start;
        f.NameStart = start;
        f.NameLength = colon;
        f.ValueStart = start + vs;
        f.ValueLength = ve - vs;
        f.LineEnd = next;
        return Ok;
    }

    // Applies the semantic checks: framing, Host, the target, Expect,
    // Connection, and Upgrade.
    private static HeadError Interpret(byte[] buf, RequestHead h)
    {
        var view = new HttpHeaderView(buf, h.Headers.AsSpan(0, h.HeaderCount));
        h.Body = BodyKind.None;
        h.ContentLength = 0;
        h.ExpectContinue = false;
        h.Websocket = false;
        h.StripH2c = false;
        h.HttpsAbsolute = false;
        bool sawCL = false, sawTE = false, close = false, keepAlive = false, connUpgrade = false;
        int hostIndex = -1;
        for (int i = 0; i < view.Count; i++)
        {
            ReadOnlySpan<byte> name = view.Name(i);
            ReadOnlySpan<byte> value = view.Value(i);
            if (Ascii.EqualsIgnoreCase(name, "content-length"u8))
            {
                if (sawCL)
                {
                    return new HeadError(400, "repeated Content-Length");
                }
                sawCL = true;
                if (!HttpSyntax.TryParseDecimal(value, out long n))
                {
                    return new HeadError(400, "invalid Content-Length");
                }
                h.ContentLength = n;
            }
            else if (Ascii.EqualsIgnoreCase(name, "transfer-encoding"u8))
            {
                if (sawTE)
                {
                    return new HeadError(400, "repeated Transfer-Encoding");
                }
                sawTE = true;
                if (!Ascii.EqualsIgnoreCase(value, "chunked"u8))
                {
                    return new HeadError(501, "unsupported Transfer-Encoding");
                }
            }
            else if (Ascii.EqualsIgnoreCase(name, "host"u8))
            {
                if (hostIndex >= 0)
                {
                    return new HeadError(400, "repeated Host");
                }
                hostIndex = i;
            }
            else if (Ascii.EqualsIgnoreCase(name, "expect"u8))
            {
                if (!Ascii.EqualsIgnoreCase(value, "100-continue"u8) || h.ExpectContinue)
                {
                    return new HeadError(417, "unsupported expectation");
                }
                h.ExpectContinue = true;
            }
            else if (Ascii.EqualsIgnoreCase(name, "connection"u8))
            {
                foreach (Range tr in new TokenList(value))
                {
                    ReadOnlySpan<byte> t = value[tr];
                    close |= Ascii.EqualsIgnoreCase(t, "close"u8);
                    keepAlive |= Ascii.EqualsIgnoreCase(t, "keep-alive"u8);
                    connUpgrade |= Ascii.EqualsIgnoreCase(t, "upgrade"u8);
                }
            }
        }
        if (sawCL && sawTE)
        {
            return new HeadError(400, "both Content-Length and Transfer-Encoding");
        }
        if (sawTE)
        {
            if (h.VersionMinor == 0)
            {
                return new HeadError(400, "Transfer-Encoding in an HTTP/1.0 request");
            }
            h.Body = BodyKind.Chunked;
        }
        else if (sawCL && h.ContentLength > 0)
        {
            h.Body = BodyKind.Length;
        }
        h.KeepAlive = !close && (h.VersionMinor == 1 || keepAlive);
        h.HostIndex = hostIndex;
        if (hostIndex < 0)
        {
            // A CONNECT names its authority in the target, which some clients (Python's
            // http.client before 3.12) do not repeat in a Host field.
            if (!h.IsMethod(buf, "CONNECT"u8))
            {
                return new HeadError(400, "missing Host");
            }
            if (!HttpSyntax.TryParseAuthority(buf.AsSpan(h.TargetStart, h.TargetLength), h.Host, out h.HostLength, out h.Port))
            {
                return new HeadError(400, "invalid CONNECT target");
            }
        }
        else if (!HttpSyntax.TryParseAuthority(view.Value(hostIndex), h.Host, out h.HostLength, out h.Port))
        {
            return new HeadError(400, "invalid Host");
        }
        int ui = view.IndexOf("upgrade"u8);
        if (ui >= 0)
        {
            if (view.IndexOf("upgrade"u8, ui + 1) >= 0 || !connUpgrade)
            {
                return new HeadError(400, "malformed Upgrade");
            }
            ReadOnlySpan<byte> up = view.Value(ui);
            if (Ascii.EqualsIgnoreCase(up, "websocket"u8))
            {
                h.Websocket = true;
            }
            else if (Ascii.EqualsIgnoreCase(up, "h2c"u8))
            {
                h.StripH2c = true;
            }
            else
            {
                return new HeadError(400, "unsupported Upgrade");
            }
        }
        return ParseTarget(buf, h);
    }

    private static HeadError ParseTarget(byte[] buf, RequestHead h)
    {
        ReadOnlySpan<byte> t = buf.AsSpan(h.TargetStart, h.TargetLength);
        bool connect = h.IsMethod(buf, "CONNECT"u8);
        if (connect)
        {
            h.Form = TargetForm.Authority;
            Span<byte> host = stackalloc byte[256];
            if (!HttpSyntax.TryParseAuthority(t, host, out int n, out int port) || port < 0)
            {
                return new HeadError(400, "invalid CONNECT target");
            }
            if (!host[..n].SequenceEqual(h.HostSpan) || port != h.Port && !(h.Port < 0))
            {
                return new HeadError(400, "CONNECT target differs from Host");
            }
            h.Port = port;
            h.PathStart = h.TargetStart;
            h.PathLength = 0;
            return h.Body == BodyKind.None ? Ok : new HeadError(400, "CONNECT with a body");
        }
        if (t.Length == 1 && t[0] == (byte)'*')
        {
            if (!h.IsMethod(buf, "OPTIONS"u8))
            {
                return new HeadError(400, "asterisk target without OPTIONS");
            }
            h.Form = TargetForm.Asterisk;
            return Ok;
        }
        int pathOffset = 0;
        if (t[0] != (byte)'/')
        {
            int schemeLen;
            if (t.Length > 7 && Ascii.EqualsIgnoreCase(t[..7], "http://"u8))
            {
                schemeLen = 7;
            }
            else if (t.Length > 8 && Ascii.EqualsIgnoreCase(t[..8], "https://"u8))
            {
                schemeLen = 8;
                h.HttpsAbsolute = true;
            }
            else
            {
                return new HeadError(400, "invalid request target");
            }
            ReadOnlySpan<byte> rest = t[schemeLen..];
            int slash = rest.IndexOfAny((byte)'/', (byte)'?');
            ReadOnlySpan<byte> authority = slash < 0 ? rest : rest[..slash];
            if (authority.IndexOf((byte)'@') >= 0)
            {
                return new HeadError(400, "userinfo in the request target");
            }
            Span<byte> host = stackalloc byte[256];
            if (!HttpSyntax.TryParseAuthority(authority, host, out int n, out int port))
            {
                return new HeadError(400, "invalid authority in the request target");
            }
            int defPort = h.HttpsAbsolute ? 443 : 80;
            int hp = h.Port < 0 ? defPort : h.Port;
            int tp = port < 0 ? defPort : port;
            if (!host[..n].SequenceEqual(h.HostSpan) || hp != tp)
            {
                return new HeadError(400, "request target authority differs from Host");
            }
            if (slash < 0 || rest[slash] == (byte)'?')
            {
                return new HeadError(400, "absolute target without a path");
            }
            h.Form = TargetForm.Absolute;
            pathOffset = schemeLen + slash;
        }
        else
        {
            h.Form = TargetForm.Origin;
        }
        ReadOnlySpan<byte> pq = t[pathOffset..];
        int q = pq.IndexOf((byte)'?');
        ReadOnlySpan<byte> path = q < 0 ? pq : pq[..q];
        if (!CanonicalPath(path))
        {
            return new HeadError(400, "non-canonical path");
        }
        h.PathStart = h.TargetStart + pathOffset;
        h.PathLength = path.Length;
        h.QueryEnd = h.TargetStart + h.TargetLength;
        return Ok;
    }

    /// <summary>
    /// Whether path is canonical: no dot segments, no empty segments, no
    /// backslash, no percent-encoded '/', '\' or NUL, and no percent-encoded
    /// unreserved character (RFC 3986 2.3: letters, digits, '-', '.', '_', '~',
    /// which an origin decodes, so <c>/%61dmin</c> is <c>/admin</c> there), so
    /// that the path the policy matches is the path the origin serves. A
    /// segment's path parameters (after ';', which servers such as Tomcat strip)
    /// do not hide a dot or empty segment: <c>/x/..;/admin</c> is refused.
    /// </summary>
    internal static bool CanonicalPath(ReadOnlySpan<byte> path)
    {
        if (path.Length == 0 || path[0] != (byte)'/')
        {
            return false;
        }
        if (path.IndexOf((byte)'\\') >= 0 || path.IndexOf("//"u8) >= 0)
        {
            return false;
        }
        for (int i = path.IndexOf((byte)'%'); i >= 0; )
        {
            if (i + 2 >= path.Length || !IsHex(path[i + 1]) || !IsHex(path[i + 2]))
            {
                return false;
            }
            int v = (Hex(path[i + 1]) << 4) | Hex(path[i + 2]);
            if (v is '/' or '\\' or 0 || IsUnreserved(v))
            {
                return false;
            }
            int next = path[(i + 3)..].IndexOf((byte)'%');
            i = next < 0 ? -1 : i + 3 + next;
        }
        int segStart = 1;
        for (int i = 1; i <= path.Length; i++)
        {
            if (i == path.Length || path[i] == (byte)'/')
            {
                ReadOnlySpan<byte> seg = path[segStart..i];
                int semi = seg.IndexOf((byte)';');
                if (semi >= 0)
                {
                    // "..;x", ".;", ";x": a dot or empty segment once the parameters are stripped.
                    seg = seg[..semi];
                    if (seg.IsEmpty)
                    {
                        return false;
                    }
                }
                if (seg.SequenceEqual("."u8) || seg.SequenceEqual(".."u8))
                {
                    return false;
                }
                segStart = i + 1;
            }
        }
        return true;
    }

    private static bool IsUnreserved(int c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '-' or '.' or '_' or '~';

    private static bool IsHex(byte b) => (b >= '0' && b <= '9') || ((b | 0x20) >= 'a' && (b | 0x20) <= 'f');

    private static int Hex(byte b) => b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;

    /// <summary>Parses a chunk-size line (without CRLF): hex digits and optional extensions.</summary>
    public static bool TryParseChunkSize(ReadOnlySpan<byte> line, out long size)
    {
        size = 0;
        int i = 0;
        while (i < line.Length && IsHex(line[i]))
        {
            if (i == 15)
            {
                return false;
            }
            size = (size << 4) | (long)Hex(line[i]);
            i++;
        }
        if (i == 0)
        {
            return false;
        }
        ReadOnlySpan<byte> ext = line[i..];
        if (ext.Length == 0)
        {
            return true;
        }
        // chunk-ext = *( BWS ";" BWS chunk-ext-name [ BWS "=" BWS chunk-ext-val ] ):
        // accept visible ASCII, SP, and HTAB, and require the first non-space byte to be ';'.
        int j = 0;
        while (j < ext.Length && (ext[j] == (byte)' ' || ext[j] == (byte)'\t'))
        {
            j++;
        }
        if (j == ext.Length || ext[j] != (byte)';')
        {
            return false;
        }
        foreach (byte b in ext)
        {
            if (b < 0x20 && b != (byte)'\t' || b == 0x7F)
            {
                return false;
            }
        }
        return true;
    }

    // Iterates the elements of a comma-separated token list.
    private ref struct TokenList(ReadOnlySpan<byte> s)
    {
        private readonly ReadOnlySpan<byte> _s = s;
        private int _pos;
        private Range _cur;

        public readonly TokenList GetEnumerator() => this;

        public readonly Range Current => _cur;

        public bool MoveNext()
        {
            while (_pos < _s.Length)
            {
                int comma = _s[_pos..].IndexOf((byte)',');
                int end = comma < 0 ? _s.Length : _pos + comma;
                int a = _pos, b = end;
                _pos = end + 1;
                while (a < b && (_s[a] == (byte)' ' || _s[a] == (byte)'\t'))
                {
                    a++;
                }
                while (b > a && (_s[b - 1] == (byte)' ' || _s[b - 1] == (byte)'\t'))
                {
                    b--;
                }
                if (a < b)
                {
                    _cur = a..b;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>Whether a Connection value names token.</summary>
    internal static bool HasToken(ReadOnlySpan<byte> value, ReadOnlySpan<byte> token)
    {
        foreach (Range r in new TokenList(value))
        {
            if (Ascii.EqualsIgnoreCase(value[r], token))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Writes value without the h2c upgrade tokens; returns the length.</summary>
    internal static int WithoutUpgradeTokens(ReadOnlySpan<byte> value, Span<byte> dst)
    {
        int n = 0;
        foreach (Range r in new TokenList(value))
        {
            ReadOnlySpan<byte> t = value[r];
            if (Ascii.EqualsIgnoreCase(t, "upgrade"u8) || Ascii.EqualsIgnoreCase(t, "http2-settings"u8))
            {
                continue;
            }
            if (n > 0)
            {
                dst[n++] = (byte)',';
                dst[n++] = (byte)' ';
            }
            t.CopyTo(dst[n..]);
            n += t.Length;
        }
        return n;
    }
}

/// <summary>One parsed response head.</summary>
internal sealed class ResponseHead
{
    public int Status;
    public int HeadLength;
    public BodyKind Body;
    public long ContentLength;
    public bool Close;
}

/// <summary>The parser of response heads.</summary>
internal static class ResponseParser
{
    /// <summary>
    /// Parses the response head at the start of r's buffer. headRequest
    /// marks a response to HEAD. Returns false with a reason on a malformed
    /// or truncated head.
    /// </summary>
    public static bool Parse(HttpReader r, ResponseHead h, bool headRequest, int maxHeaderBytes, out string reason)
    {
        r.Compact();
        reason = "";
        int lf = r.FindLF(0, 4096, out _);
        if (lf < 0)
        {
            reason = r.Count == 0 ? "upstream closed the connection" : "truncated status line";
            return false;
        }
        byte[] buf = r.Buffer;
        if (lf < 13 || buf[lf - 1] != (byte)'\r')
        {
            reason = "malformed status line";
            return false;
        }
        ReadOnlySpan<byte> line = buf.AsSpan(0, lf - 1);
        if (!(line.StartsWith("HTTP/1.1 "u8) || line.StartsWith("HTTP/1.0 "u8)) || !HttpSyntax.TryParseDecimal(line.Slice(9, 3), out long status) ||
            status < 100 || status > 999 || (line.Length > 12 && line[12] != (byte)' '))
        {
            reason = "malformed status line";
            return false;
        }
        bool http10 = line[7] == (byte)'0';
        h.Status = (int)status;
        bool sawCL = false, sawTE = false, chunked = false, close = http10, keepAlive = false;
        long cl = 0;
        int pos = lf + 1;
        while (true)
        {
            lf = r.FindLF(pos, Math.Max(maxHeaderBytes - pos, 1), out _);
            if (lf < 0)
            {
                reason = "truncated or oversized response head";
                return false;
            }
            buf = r.Buffer;
            if (lf == pos || buf[lf - 1] != (byte)'\r')
            {
                reason = "response header line does not end in CRLF";
                return false;
            }
            if (lf - 1 == pos)
            {
                pos = lf + 1;
                break;
            }
            ReadOnlySpan<byte> fl = buf.AsSpan(pos, lf - 1 - pos);
            if (fl[0] == (byte)' ' || fl[0] == (byte)'\t')
            {
                reason = "obsolete line folding in the response";
                return false;
            }
            int colon = fl.IndexOf((byte)':');
            if (colon <= 0 || !HttpSyntax.IsToken(fl[..colon]) || fl.IndexOf((byte)0) >= 0 || fl.IndexOf((byte)'\r') >= 0)
            {
                reason = "invalid response header";
                return false;
            }
            ReadOnlySpan<byte> name = fl[..colon];
            ReadOnlySpan<byte> value = fl[(colon + 1)..].Trim(" \t"u8);
            if (Ascii.EqualsIgnoreCase(name, "content-length"u8))
            {
                if (!HttpSyntax.TryParseDecimal(value, out long n) || (sawCL && n != cl))
                {
                    reason = "invalid Content-Length in the response";
                    return false;
                }
                sawCL = true;
                cl = n;
            }
            else if (Ascii.EqualsIgnoreCase(name, "transfer-encoding"u8))
            {
                sawTE = true;
                int lastComma = value.LastIndexOf((byte)',');
                chunked = Ascii.EqualsIgnoreCase(value[(lastComma + 1)..].Trim(" \t"u8), "chunked"u8);
            }
            else if (Ascii.EqualsIgnoreCase(name, "connection"u8))
            {
                close |= HeadParser.HasToken(value, "close"u8);
                keepAlive |= HeadParser.HasToken(value, "keep-alive"u8);
            }
            pos = lf + 1;
        }
        h.HeadLength = pos;
        if (sawCL && sawTE)
        {
            reason = "response with both Content-Length and Transfer-Encoding";
            return false;
        }
        h.Close = http10 ? !keepAlive : close;
        h.ContentLength = 0;
        if (headRequest || h.Status < 200 || h.Status == 204 || h.Status == 304)
        {
            h.Body = BodyKind.None;
        }
        else if (sawTE)
        {
            h.Body = chunked ? BodyKind.Chunked : BodyKind.Close;
        }
        else if (sawCL)
        {
            h.Body = cl == 0 ? BodyKind.None : BodyKind.Length;
            h.ContentLength = cl;
        }
        else
        {
            h.Body = BodyKind.Close;
        }
        if (h.Body == BodyKind.Close)
        {
            h.Close = true;
        }
        return true;
    }
}
