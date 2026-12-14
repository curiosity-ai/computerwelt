// Adapted from gvx src/Gvx.Netbackend/HttpProxy/HttpSession.cs (the same
// organisation's sandbox): one intercepted guest connection.
//
// A session runs two pumps. The request pump parses each request, checks
// that it names the connection's host, decides it, rewrites its head when a
// rule edits headers, and streams its body upstream. The response pump (a
// thread of its own) relays responses in request order. Synthetic responses
// (denials and errors) travel through the same queue, so pipelined requests
// keep their order. Bytes the proxy does not change are relayed unchanged,
// so header order, case and spacing survive.
//
// Differences from gvx: a transparent connection here has one host, the name
// the network's policy allowed it for (the SNI, or the first request's Host
// on plain HTTP), so a request naming another host is answered 421 for HTTP
// as for HTTPS, where gvx dials a new upstream per Host on plain HTTP. The
// explicit proxy's absolute-form mode (SessionOptions.Explicit) is gvx's:
// each request names its authority, which the network's policy decides when
// the session opens an upstream for it. Secrets are resolved per request on
// the host, and their bytes are cleared once written.
using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>An open upstream connection.</summary>
internal sealed class Upstream : IDisposable
{
    public required Stream Stream;
    public required HttpReader Reader;

    /// <summary>The authority this upstream was opened for (the explicit proxy switches upstreams on it).</summary>
    public string Host = "";
    public int Port;
    public bool Tls;
    public Action? CloseWrite;
    public volatile bool Dead;

    public void Dispose()
    {
        try
        {
            Stream.Dispose();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        Reader.Dispose();
    }
}

/// <summary>
/// Opens an upstream for <paramref name="host"/>:<paramref name="port"/>, over TLS when
/// <paramref name="tls"/> (the connection's own unless the session is explicit); returns null,
/// a status (403: the policy refused, 502: the connect failed) and a reason on failure.
/// </summary>
internal delegate Upstream? UpstreamConnector(string host, int port, bool tls, out int status, out string reason);

/// <summary>The fixed parameters of one session.</summary>
internal sealed class SessionOptions
{
    public required CompiledHttpRules Rules;
    public required HttpScheme Scheme;

    /// <summary>The host every request must name (lower case); ignored when <see cref="Explicit"/>.</summary>
    public required byte[] Host;

    /// <summary>The port the guest connected to; ignored when <see cref="Explicit"/>.</summary>
    public required int Port;

    /// <summary>
    /// The explicit proxy's absolute-form mode: every request is <c>http://authority/path</c> or
    /// <c>https://authority/path</c> (busybox wget's way to a proxy: the proxy then speaks TLS
    /// upstream, validated, and rules see scheme https), its authority is the host and port it is
    /// decided and sent for, and
    /// <c>Proxy-Connection</c> and <c>Proxy-Authorization</c> are dropped.
    /// </summary>
    public bool Explicit;

    /// <summary>A reader of the guest's stream that already holds bytes of it, or null.</summary>
    public HttpReader? Reader;

    public required UpstreamConnector Connect;

    /// <summary>Records a decision (audit, stats and log).</summary>
    public required Action<HttpAuditRecord> Record;

    /// <summary>Unexpected failures.</summary>
    public required Action<string> Log;

    /// <summary>The bound on resolving a secret.</summary>
    public TimeSpan SecretTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Sets the guest read deadline (UTC; default clears).</summary>
    public required Action<DateTime> SetReadDeadline;

    /// <summary>Half-closes the guest side.</summary>
    public required Action CloseGuestWrite;
}

/// <summary>One intercepted guest connection.</summary>
internal sealed class HttpSession
{
    const int IdleSeconds = 300;
    const int MaxSecretBytes = 8 << 10;
    /// <summary>Responses queued and not yet relayed; past it the request pump waits, so the guest's pipelined requests wait unread.</summary>
    internal const int MaxQueued = 64;
    internal const string TraceRefusal = "TRACE is not forwarded under a rule that injects a secret: the response would echo it";

    sealed class Pending
    {
        public byte[]? Synthetic;
        public bool CloseAfter;
        public Upstream? Up;
        public bool HeadRequest;
        public bool Upgrade;
        public int UpgradeResult;
    }

    readonly SessionOptions _o;
    readonly Stream _guest;
    readonly HttpReader _reader;
    readonly RequestHead _head;
    readonly Queue<Pending> _queue = new();
    readonly object _mu = new();
    bool _requestsDone;
    bool _aborted;
    int _inFlight;
    int _port;      // the current request's port
    HttpScheme _scheme;  // and scheme
    Upstream? _up;
    readonly List<Upstream> _ups = [];

    public HttpSession(Stream guest, SessionOptions o)
    {
        _guest = guest;
        _o = o;
        _reader = o.Reader ?? new HttpReader(guest, o.Rules.Limits.MaxHeaderBytes + o.Rules.Limits.MaxRequestLine + 16);
        _head = new RequestHead(o.Rules.Limits.MaxHeaders);
        _port = o.Port;
        _scheme = o.Scheme;
    }

    /// <summary>Serves the connection until it ends; closes nothing it does not own.</summary>
    public void Run()
    {
        var t = new Thread(ResponsePump, 256 << 10) { IsBackground = true, Name = "net-http-resp" };
        t.UnsafeStart();
        try
        {
            RequestPump();
        }
        catch (Exception e)
        {
            // Any failure (I/O or a bug) ends this connection only.
            if (!IsIO(e)) _o.Log($"[net] http proxy: {e.GetType().Name}: {e.Message}");
            Abort();
        }
        finally
        {
            lock (_mu)
            {
                _requestsDone = true;
                Monitor.PulseAll(_mu);
            }
        }
        t.Join();
        foreach (Upstream u in _ups) u.Dispose();
        _reader.Dispose();
    }

    static bool IsIO(Exception e) => e is IOException or ObjectDisposedException or InvalidOperationException or System.Security.Authentication.AuthenticationException;

    void Abort()
    {
        lock (_mu)
        {
            _aborted = true;
            Monitor.PulseAll(_mu);
        }
        // Unblock a pump that waits in a read.
        try
        {
            _guest.Dispose();
        }
        catch (Exception e) when (IsIO(e))
        {
        }
        Upstream[] ups;
        lock (_mu) ups = [.. _ups];
        foreach (Upstream u in ups)
        {
            u.Dead = true;
            try
            {
                u.Stream.Dispose();
            }
            catch (Exception e) when (IsIO(e))
            {
            }
        }
    }

    void Enqueue(Pending p)
    {
        lock (_mu)
        {
            // A guest that pipelines requests (deny rules answer at once) and reads nothing waits here.
            while (_inFlight >= MaxQueued && !_aborted) Monitor.Wait(_mu);
            _queue.Enqueue(p);
            _inFlight++;
            Monitor.PulseAll(_mu);
        }
    }

    // Waits until every queued response has been relayed. Returns false when the session aborted.
    bool WaitDrained()
    {
        lock (_mu)
        {
            while (_inFlight > 0 && !_aborted) Monitor.Wait(_mu);
            return !_aborted;
        }
    }

    void EnqueueError(int status, string reason)
    {
        if (status == 403)
        {
            // The network's policy refused the request's endpoint (explicit proxy).
            Audit("deny", status, reason, null, "network");
            Enqueue(new Pending { Synthetic = PolicyRefusal(reason), CloseAfter = true });
            return;
        }
        Audit("error", status, reason, null);
        Enqueue(new Pending { Synthetic = ErrorResponse(status, reason), CloseAfter = true });
    }

    internal static byte[] ErrorResponse(int status, string reason, string policy = "error", string? phrase = null)
    {
        byte[] body = Encoding.UTF8.GetBytes(reason + "\n");
        byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {phrase ?? HttpSyntax.Reason(status)}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nX-Sandbox-Policy: {policy}\r\n\r\n");
        return [.. head, .. body];
    }

    /// <summary>The longest reason the status line of a policy refusal carries after "Forbidden: ".</summary>
    internal const int MaxPhraseReason = 200;

    /// <summary>
    /// The network's policy refused the request's endpoint (explicit proxy): <c>403</c>, the reason
    /// as the body, and also in the status line ("Forbidden: ..."), since clients that report a
    /// failed CONNECT show its status line and never its body. In the status line the reason is
    /// reduced to printable ASCII on one line and cut at <see cref="MaxPhraseReason"/> characters.
    /// </summary>
    internal static byte[] PolicyRefusal(string reason)
    {
        string phrase = PhraseOf(reason);
        return ErrorResponse(403, reason, "deny", phrase.Length == 0 ? null : HttpSyntax.Reason(403) + ": " + phrase);
    }

    /// <summary><paramref name="text"/> as a reason phrase: printable ASCII, whitespace runs as one space, at most <see cref="MaxPhraseReason"/> characters.</summary>
    internal static string PhraseOf(string? text)
    {
        var sb = new StringBuilder();
        bool space = false;
        foreach (char c in text ?? "")
        {
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                space = sb.Length > 0;
                continue;
            }
            if (c < 0x21 || c > 0x7E) continue;
            if (space)
            {
                if (sb.Length + 1 >= MaxPhraseReason) break;
                sb.Append(' ');
                space = false;
            }
            if (sb.Length >= MaxPhraseReason) break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    void Audit(string action, int status, string reason, CompiledHttpRule? rule, string? ruleName = null)
    {
        byte[] buf = _reader.Buffer;
        RequestHead h = _head;
        bool parsed = h.HeadLength != 0;
        string path = parsed ? Encoding.Latin1.GetString(h.Path(buf)[..Math.Min(h.PathLength == 0 && h.Form == TargetForm.Asterisk ? 1 : h.PathLength, 256)]) : "";
        _o.Record(new HttpAuditRecord(
            action,
            _scheme == HttpScheme.Https ? "https" : "http",
            parsed ? Encoding.Latin1.GetString(h.Method(buf)) : "",
            parsed ? Encoding.Latin1.GetString(h.HostSpan) : Encoding.Latin1.GetString(_o.Host),
            _port,
            path,
            ruleName ?? rule?.Name ?? (action == "error" ? "" : "none"),
            status,
            reason));
    }

    void RequestPump()
    {
        bool first = true;
        HttpLimits limits = _o.Rules.Limits;
        while (true)
        {
            _o.SetReadDeadline(DateTime.UtcNow.AddSeconds(first ? limits.HeaderTimeoutSeconds : IdleSeconds));
            first = false;
            _head.HeadLength = 0;
            HeadError e;
            try
            {
                e = HeadParser.ParseRequest(_reader, _head, limits);
            }
            catch (IOException ex) when (ex.InnerException is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut })
            {
                _head.HeadLength = 0;
                if (_reader.Count == 0 && _inFlight == 0) return;   // idle keep-alive: close quietly
                e = new HeadError(408, "request head timed out");
            }
            _o.SetReadDeadline(default);
            if (e.IsError)
            {
                _head.HeadLength = 0;
                EnqueueError(e.Status, e.Reason);
                return;
            }
            if (_head.HeadLength == 0) return;
            if (!HandleRequest()) return;
        }
    }

    // Decides and forwards one parsed request. Returns false when the connection ends.
    bool HandleRequest()
    {
        RequestHead h = _head;
        byte[] buf = _reader.Buffer;
        if (_o.Explicit)
        {
            if (h.Form != TargetForm.Absolute)
            {
                EnqueueError(h.Form == TargetForm.Authority ? 405 : 400, h.Form == TargetForm.Authority
                    ? "CONNECT is accepted only as the first request of a proxy connection" : "a proxy request needs an absolute target");
                return false;
            }
            _scheme = h.HttpsAbsolute ? HttpScheme.Https : HttpScheme.Http;
            _port = h.Port >= 0 ? h.Port : h.HttpsAbsolute ? 443 : 80;
        }
        else
        {
            if (h.Form == TargetForm.Authority)
            {
                EnqueueError(405, "CONNECT is not accepted on an intercepted connection");
                return false;
            }
            if (h.Form == TargetForm.Absolute && h.HttpsAbsolute != (_o.Scheme == HttpScheme.Https))
            {
                EnqueueError(400, "the target scheme differs from the connection");
                return false;
            }
            if (h.Port >= 0 && h.Port != _o.Port)
            {
                EnqueueError(421, "the Host port differs from the connection");
                return false;
            }
            if (!h.HostSpan.SequenceEqual(_o.Host))
            {
                EnqueueError(421, _o.Scheme == HttpScheme.Https ? "the Host differs from the TLS server name" : "the Host differs from the host this connection was allowed for");
                return false;
            }
        }
        var view = new HttpRequestView(_scheme, h.Method(buf), h.HostSpan, _port, h.Path(buf), new HttpHeaderView(buf, h.Headers.AsSpan(0, h.HeaderCount)));
        CompiledHttpRule? rule = _o.Rules.Decide(view);
        if (rule is { Action: HttpRuleAction.Deny })
        {
            Audit("deny", rule.Status, "", rule);
            bool keep = h.Body == BodyKind.None && h.KeepAlive && !h.Websocket;
            _reader.Start = h.HeadLength;
            Enqueue(new Pending { Synthetic = keep ? rule.DenyKeepAlive : rule.DenyClose, CloseAfter = !keep });
            return keep;
        }
        byte[][]? secrets = null;
        if (rule is not null && rule.HasSecrets && h.IsMethod(buf, "TRACE"u8))
        {
            EnqueueError(405, TraceRefusal);
            return false;
        }
        if (rule is not null && rule.HasSecrets)
        {
            secrets = ResolveSecrets(rule, out string? why);
            if (secrets is null)
            {
                EnqueueError(502, why!);
                return false;
            }
        }
        try
        {
            Upstream? up = UpstreamFor();
            if (up is null) return false;
            Audit("allow", 0, "", rule);
            WriteHead(up.Stream, rule, secrets);
            _reader.Start = h.HeadLength;
            var p = new Pending { Up = up, HeadRequest = h.IsMethod(buf, "HEAD"u8), Upgrade = h.Websocket };
            bool keepAlive = h.KeepAlive;
            Enqueue(p);
            switch (h.Body)
            {
                case BodyKind.Length:
                    if (!_reader.CopyTo(up.Stream, h.ContentLength)) throw new IOException("request body ended early");
                    break;
                case BodyKind.Chunked:
                    if (ChunkCopy.Copy(_reader, up.Stream, true, _o.Rules.Limits.MaxHeaderBytes) is { } cerr) throw new IOException(cerr);
                    break;
            }
            up.Stream.Flush();
            if (p.Upgrade)
            {
                lock (_mu)
                {
                    while (p.UpgradeResult == 0 && !_aborted) Monitor.Wait(_mu);
                }
                if (p.UpgradeResult == 1)
                {
                    _o.SetReadDeadline(default);
                    _reader.CopyAllTo(up.Stream);
                    up.Stream.Flush();
                    up.CloseWrite?.Invoke();
                    return false;
                }
            }
            return keepAlive;
        }
        finally
        {
            if (secrets is not null)
            {
                foreach (byte[] s in secrets) CryptographicOperations.ZeroMemory(s);
            }
        }
    }

    // The values of a rule's secret edits (Set, then Add), validated; null and a reason (naming no value) on failure.
    byte[][]? ResolveSecrets(CompiledHttpRule rule, out string? why)
    {
        why = null;
        var list = new List<byte[]>();
        foreach (HttpHeaderEdit e in (HttpHeaderEdit[])[.. rule.Set, .. rule.Add])
        {
            if (e.Secret is null) continue;
            string name = Encoding.ASCII.GetString(e.Name);
            string? v;
            try
            {
                using var cts = new CancellationTokenSource(_o.SecretTimeout);
                Task<string> t = e.Secret.GetAsync(cts.Token).AsTask();
                v = t.Wait(_o.SecretTimeout) ? t.Result : null;
            }
            catch (Exception ex)
            {
                _o.Log($"[net] http proxy: the secret for {name} on rule {rule.Name} failed: {ex.GetBaseException().GetType().Name}");
                v = null;
            }
            byte[]? b = v is null ? null : Encoding.UTF8.GetBytes(v);
            if (b is null || b.Length == 0 || b.Length > MaxSecretBytes || !HttpSyntax.IsFieldValue(b))
            {
                if (b is not null) CryptographicOperations.ZeroMemory(b);
                foreach (byte[] x in list) CryptographicOperations.ZeroMemory(x);
                why = $"the secret for header {name} (rule {rule.Name}) is unavailable or not a valid header value";
                return null;
            }
            list.Add(b);
        }
        return [.. list];
    }

    Upstream? UpstreamFor()
    {
        Upstream? cur = _up;
        string host = _o.Explicit ? Encoding.ASCII.GetString(_head.HostSpan) : "";
        bool tls = _scheme == HttpScheme.Https;
        if (cur is not null && !cur.Dead && cur.Host == host && cur.Port == _port && cur.Tls == tls) return cur;
        if (cur is not null)
        {
            // The upstream said it closes, or the proxy request names another authority:
            // a new one once the old one's responses are relayed.
            if (!WaitDrained()) return null;
            _up = null;
            lock (_mu) _ups.Remove(cur);
            cur.Dispose();
        }
        Upstream? up = _o.Connect(host, _port, tls, out int status, out string reason);
        if (up is null)
        {
            EnqueueError(status, reason);
            return null;
        }
        up.Host = host;
        up.Port = _port;
        up.Tls = tls;
        lock (_mu)
        {
            if (_aborted)
            {
                up.Dispose();
                return null;
            }
            _ups.Add(up);
        }
        _up = up;
        return up;
    }

    // Writes the request head upstream: unchanged when nothing edits it, otherwise rebuilt field by field.
    void WriteHead(Stream dst, CompiledHttpRule? rule, byte[][]? secrets)
    {
        RequestHead h = _head;
        byte[] buf = _reader.Buffer;
        bool edits = rule is not null && rule.Edits;
        bool proxyFields = _o.Explicit;
        if (!edits && !h.StripH2c && h.Form == TargetForm.Origin)
        {
            dst.Write(buf, 0, h.HeadLength);
            return;
        }
        int extra = 64;
        if (rule is not null)
        {
            foreach (HttpHeaderEdit e in rule.Set) extra += (e.Line?.Length ?? e.Lead.Length + MaxSecretBytes) + 2;
            foreach (HttpHeaderEdit e in rule.Add) extra += (e.Line?.Length ?? e.Lead.Length + MaxSecretBytes) + 2;
        }
        byte[] outb = ArrayPool<byte>.Shared.Rent(h.HeadLength + extra);
        int n = 0;
        try
        {
            if (h.Form == TargetForm.Absolute)
            {
                // Origin form upstream: method, path and query, version.
                Copy(buf.AsSpan(h.MethodStart, h.MethodLength + 1), outb, ref n);
                Copy(buf.AsSpan(h.PathStart, h.QueryEnd - h.PathStart), outb, ref n);
                int verStart = h.TargetStart + h.TargetLength;
                int lineEnd = h.HeaderCount > 0 ? h.Headers[0].LineStart : h.HeadLength - 2;
                Copy(buf.AsSpan(verStart, lineEnd - verStart), outb, ref n);
            }
            else
            {
                int lineEnd = h.HeaderCount > 0 ? h.Headers[0].LineStart : h.HeadLength - 2;
                Copy(buf.AsSpan(h.MethodStart, lineEnd - h.MethodStart), outb, ref n);
            }
            ulong setDone = 0;
            for (int i = 0; i < h.HeaderCount; i++)
            {
                ref HeaderRange f = ref h.Headers[i];
                ReadOnlySpan<byte> name = buf.AsSpan(f.NameStart, f.NameLength);
                if (proxyFields && (Ascii.EqualsIgnoreCase(name, "proxy-connection"u8) || Ascii.EqualsIgnoreCase(name, "proxy-authorization"u8))) continue;
                if (h.StripH2c)
                {
                    if (Ascii.EqualsIgnoreCase(name, "upgrade"u8) || Ascii.EqualsIgnoreCase(name, "http2-settings"u8)) continue;
                    if (Ascii.EqualsIgnoreCase(name, "connection"u8))
                    {
                        CopyConnectionWithoutUpgrade(buf, in f, outb, ref n);
                        continue;
                    }
                }
                if (rule is not null)
                {
                    if (Contains(rule.Remove, name)) continue;
                    int k = IndexOf(rule.Set, name);
                    if (k >= 0)
                    {
                        if ((setDone & (1UL << k)) == 0)
                        {
                            setDone |= 1UL << k;
                            WriteEdit(rule.Set[k], SecretAt(rule, rule.Set, k, secrets), outb, ref n);
                        }
                        continue;
                    }
                }
                Copy(buf.AsSpan(f.LineStart, f.LineEnd - f.LineStart), outb, ref n);
            }
            if (rule is not null)
            {
                for (int i = 0; i < rule.Set.Length; i++)
                {
                    if ((setDone & (1UL << i)) == 0) WriteEdit(rule.Set[i], SecretAt(rule, rule.Set, i, secrets), outb, ref n);
                }
                for (int i = 0; i < rule.Add.Length; i++) WriteEdit(rule.Add[i], SecretAt(rule, rule.Add, i, secrets), outb, ref n);
            }
            Copy("\r\n"u8, outb, ref n);
            dst.Write(outb, 0, n);
        }
        finally
        {
            // The head may hold a secret.
            CryptographicOperations.ZeroMemory(outb.AsSpan(0, n));
            ArrayPool<byte>.Shared.Return(outb);
        }
    }

    // The resolved value of edits[i] when it is a secret: secrets are in Set-then-Add order.
    static byte[]? SecretAt(CompiledHttpRule rule, HttpHeaderEdit[] edits, int i, byte[][]? secrets)
    {
        if (edits[i].Secret is null || secrets is null) return null;
        int k = 0;
        foreach (HttpHeaderEdit e in rule.Set)
        {
            if (ReferenceEquals(e, edits[i])) return secrets[k];
            if (e.Secret is not null) k++;
        }
        foreach (HttpHeaderEdit e in rule.Add)
        {
            if (ReferenceEquals(e, edits[i])) return secrets[k];
            if (e.Secret is not null) k++;
        }
        return null;
    }

    static void WriteEdit(HttpHeaderEdit e, byte[]? secret, byte[] outb, ref int n)
    {
        if (e.Line is not null)
        {
            Copy(e.Line, outb, ref n);
            return;
        }
        Copy(e.Lead, outb, ref n);
        Copy(secret, outb, ref n);
        Copy("\r\n"u8, outb, ref n);
    }

    // Copies a Connection field without the h2c upgrade tokens; drops it when none remain.
    static void CopyConnectionWithoutUpgrade(byte[] buf, in HeaderRange f, byte[] outb, ref int n)
    {
        int start = n + (f.ValueStart - f.LineStart);
        int tn = HeadParser.WithoutUpgradeTokens(buf.AsSpan(f.ValueStart, f.ValueLength), outb.AsSpan(start));
        if (tn > 0)
        {
            buf.AsSpan(f.LineStart, f.ValueStart - f.LineStart).CopyTo(outb.AsSpan(n));
            n = start + tn;
            Copy("\r\n"u8, outb, ref n);
        }
    }

    static void Copy(ReadOnlySpan<byte> src, byte[] dst, ref int n)
    {
        src.CopyTo(dst.AsSpan(n));
        n += src.Length;
    }

    static bool Contains(byte[][] names, ReadOnlySpan<byte> name)
    {
        foreach (byte[] x in names)
        {
            if (Ascii.EqualsIgnoreCase(x, name)) return true;
        }
        return false;
    }

    static int IndexOf(HttpHeaderEdit[] edits, ReadOnlySpan<byte> name)
    {
        for (int i = 0; i < edits.Length; i++)
        {
            if (Ascii.EqualsIgnoreCase(edits[i].Name, name)) return i;
        }
        return -1;
    }

    Pending? Next()
    {
        lock (_mu)
        {
            while (_queue.Count == 0 && !_requestsDone && !_aborted) Monitor.Wait(_mu);
            return _aborted || _queue.Count == 0 ? null : _queue.Dequeue();
        }
    }

    void Done()
    {
        lock (_mu)
        {
            _inFlight--;
            Monitor.PulseAll(_mu);
        }
    }

    void SetUpgrade(Pending p, int result)
    {
        lock (_mu)
        {
            p.UpgradeResult = result;
            Monitor.PulseAll(_mu);
        }
    }

    void ResponsePump()
    {
        var rh = new ResponseHead();
        try
        {
            while (true)
            {
                Pending? p = Next();
                if (p is null) break;
                if (p.Synthetic is not null)
                {
                    _guest.Write(p.Synthetic);
                    _guest.Flush();
                    Done();
                    if (p.CloseAfter) break;
                    continue;
                }
                if (!Relay(p, rh)) break;
            }
        }
        catch (Exception e)
        {
            // Any failure (I/O or a bug) ends this connection only.
            if (!IsIO(e)) _o.Log($"[net] http proxy: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            try
            {
                _guest.Flush();
                _o.CloseGuestWrite();
            }
            catch (Exception e) when (IsIO(e))
            {
            }
            Abort();
        }
    }

    // Relays one response (and any 1xx before it). Returns false when the connection ends.
    bool Relay(Pending p, ResponseHead rh)
    {
        Upstream up = p.Up!;
        int limit = _o.Rules.Limits.MaxHeaderBytes;
        bool wrote = false;
        while (true)
        {
            if (!ResponseParser.Parse(up.Reader, rh, p.HeadRequest, limit, out string reason))
            {
                if (p.Upgrade) SetUpgrade(p, 2);
                if (!wrote)
                {
                    Audit("error", 502, reason, null);
                    _guest.Write(ErrorResponse(502, reason));
                }
                return false;
            }
            _guest.Write(up.Reader.Buffer, 0, rh.HeadLength);
            wrote = true;
            up.Reader.Start = rh.HeadLength;
            if (rh.Status == 101)
            {
                if (!p.Upgrade) return false;
                SetUpgrade(p, 1);
                _guest.Flush();
                up.Reader.CopyAllTo(_guest);
                return false;
            }
            if (rh.Status >= 200) break;
            _guest.Flush();
        }
        if (p.Upgrade) SetUpgrade(p, 2);
        switch (rh.Body)
        {
            case BodyKind.Length:
                if (!up.Reader.CopyTo(_guest, rh.ContentLength)) return false;
                break;
            case BodyKind.Chunked:
                if (ChunkCopy.Copy(up.Reader, _guest, false, limit) is not null) return false;
                break;
            case BodyKind.Close:
                up.Reader.CopyAllTo(_guest);
                return false;
        }
        _guest.Flush();
        if (rh.Close) up.Dead = true;
        Done();
        return true;
    }
}

/// <summary>Relays a chunked body verbatim while checking its framing (gvx's ChunkCopy).</summary>
internal static class ChunkCopy
{
    const int MaxChunkLine = 4096;

    /// <summary>Copies one chunked body from r to dst. Returns an error text, or null.</summary>
    public static string? Copy(HttpReader r, Stream dst, bool strictTrailers, int maxTrailerBytes)
    {
        while (true)
        {
            int lf = r.FindLineEnd(MaxChunkLine);
            if (lf < 0) return "malformed chunk size line";
            byte[] buf = r.Buffer;
            if (lf == r.Start || buf[lf - 1] != (byte)'\r' || !HeadParser.TryParseChunkSize(buf.AsSpan(r.Start, lf - 1 - r.Start), out long size))
                return "malformed chunk size line";
            dst.Write(buf, r.Start, lf + 1 - r.Start);
            r.Start = lf + 1;
            if (size == 0) break;
            if (!r.CopyTo(dst, size)) return "chunked body ended early";
            lf = r.FindLineEnd(2);
            if (lf != r.Start + 1 || r.Buffer[r.Start] != (byte)'\r') return "chunk data does not end in CRLF";
            dst.Write("\r\n"u8);
            r.Start = lf + 1;
        }
        int total = 0;
        while (true)
        {
            int lf = r.FindLineEnd(MaxChunkLine);
            if (lf < 0) return "malformed trailer";
            byte[] buf = r.Buffer;
            if (lf == r.Start || buf[lf - 1] != (byte)'\r') return "trailer line does not end in CRLF";
            ReadOnlySpan<byte> line = buf.AsSpan(r.Start, lf - 1 - r.Start);
            total += line.Length + 2;
            if (total > maxTrailerBytes) return "trailers too large";
            if (line.Length != 0 && strictTrailers)
            {
                int colon = line.IndexOf((byte)':');
                if (line[0] == (byte)' ' || line[0] == (byte)'\t' || colon <= 0 || !HttpSyntax.IsToken(line[..colon]) ||
                    !HttpSyntax.IsFieldValue(line[(colon + 1)..].Trim(" \t"u8)))
                    return "invalid trailer field";
            }
            dst.Write(buf, r.Start, lf + 1 - r.Start);
            r.Start = lf + 1;
            if (line.Length == 0) return null;
        }
    }
}
