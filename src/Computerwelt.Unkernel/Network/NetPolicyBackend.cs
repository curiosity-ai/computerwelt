// Port of js/core/net-policy.ts (policyBackend, sniffTls, sniffHttp): a
// backend wrapper that asks the policy before each guest connection reaches
// the inner backend, with the server name sniffed from the first bytes on
// chosen ports: the SNI of a TLS ClientHello (443) or the Host of an
// HTTP/1.x request (80).
//
// A sniffed port is accepted at once (the guest's SYN is answered before the
// inner backend is asked), its bytes are held until the name is known (or
// the byte cap or the timeout hits), then the policy decides, and the inner
// connection gets the held bytes. A refusal there becomes a reset. Other
// ports wait for no bytes (the server may speak first): the policy decides
// at connect time, and a refusal is a refusal. UDP flows reach the policy
// too, without a name.
//
// Deviation: upstream passes every lookup through. Here a name lookup is a
// request like any other (NetTransport.Dns): a name the policy does not allow
// is NXDOMAIN and never reaches the host's resolver, which would otherwise
// carry whatever the guest encodes in a name out of the sandbox.
//
// With NetworkOptions.HttpInterception, an allowed connection on a sniffed
// port goes to the HttpInterceptor (Http/) instead of the inner backend: the
// proxy terminates it and opens its own upstream through the inner backend.
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Computerwelt.Unkernel.Network;

/// <summary>The result of sniffing: <see cref="Protocol"/> null when the bytes are not that protocol.</summary>
internal readonly record struct Sniffed(SniffProtocol? Protocol = null, string? Name = null);

internal sealed partial class NetPolicyBackend : INetBackend
{
    /// <summary>Addresses whose looked-up name is remembered (the most recent ones).</summary>
    const int MaxNames = 4096;
    /// <summary>TLS records carry at most 2^14 bytes of plaintext (RFC 8446 5.1); some slack for old stacks.</summary>
    const int MaxRecord = 16384 + 2048;

    readonly INetBackend _inner;
    readonly NetLoop _loop;
    readonly Action<string> _log;
    readonly NetStats _stats;
    readonly HostAllowList _allow;
    readonly Func<NetPolicyInfo, ValueTask<NetPolicyVerdict>>? _policy;
    readonly IReadOnlyDictionary<int, SniffProtocol> _sniff;
    readonly int _maxBytes;
    readonly TimeSpan _timeout;
    readonly bool _byName;
    readonly bool _hostLoopback;
    // address -> the name last looked up for it, in insertion order (oldest first)
    readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    readonly LinkedList<string> _nameOrder = new();
    readonly HashSet<Action> _waiting = [];   // each undecided connection's abort
    readonly HttpInterceptor? _intercept;     // HTTP interception of the sniffed ports, when configured

    public NetPolicyBackend(INetBackend inner, NetworkOptions o, NetLoop loop, Action<string> log, NetStats stats)
    {
        _inner = inner;
        _loop = loop;
        _log = log;
        _stats = stats;
        _allow = new HostAllowList(o.AllowedHosts);
        _policy = o.Policy;
        _sniff = o.Sniff;
        _maxBytes = o.SniffMaxBytes;
        _timeout = o.SniffTimeout;
        _byName = o.ConnectByName;
        _hostLoopback = o.HostLoopback;
        if (o.HttpInterception is { } http) _intercept = new HttpInterceptor(http, loop, log, stats);
    }

    /// <summary>The HTTP interception stage, when the network has one.</summary>
    internal HttpInterceptor? Interceptor => _intercept;

    static string Describe(NetPolicyInfo i) =>
        i.Transport == NetTransport.Dns ? "dns " + i.Host
        : $"{(i.Transport == NetTransport.Tcp ? "tcp" : "udp")} {i.Host}:{i.Port}{(i.Name is { } n && n != i.Host ? " (" + n + ")" : i.DnsName is { } d ? " (" + d + ")" : "")}{(i.ViaProxy ? " via the proxy" : "")}";

    /// <summary>A guest connection to the explicit HTTP proxy (on the loop): its end, or null when the interceptor refuses it.</summary>
    internal INetConnection? AcceptProxy(INetConnectionEvents ev) => _intercept is { ExplicitProxy: true } http ? http.OpenProxy(this, _inner, ev) : null;

    /// <summary>
    /// Where a proxy request for <paramref name="host"/> (lower case, as the request named it)
    /// and <paramref name="port"/> goes, as the policy decides it for a connection there:
    /// null with a reason when refused (the verdict's <see cref="NetPolicyVerdict.Reason"/> when
    /// the policy gave one). Blocks (a session thread asks).
    /// </summary>
    internal NetEndpoint? ProxyTarget(string host, int port, SniffProtocol? protocol, out string reason)
    {
        NetPolicyInfo info;
        if (GuestAddress(host, out string? why) is { } literal)
        {
            if (literal.Length == 0)
            {
                Interlocked.Increment(ref _stats.Refused);
                _log($"[net] refused tcp {host}:{port} via the proxy: {why}");
                reason = why!;
                return null;
            }
            info = new NetPolicyInfo { Transport = NetTransport.Tcp, Host = literal, Port = port, DnsName = DnsNameOf(literal), Protocol = protocol, ViaProxy = true };
        }
        else if (NormHost(host) is { } n)
        {
            info = new NetPolicyInfo { Transport = NetTransport.Tcp, Host = n, Port = port, Name = n, Protocol = protocol, ViaProxy = true };
        }
        else
        {
            Interlocked.Increment(ref _stats.Refused);
            reason = "not a host name";
            return null;
        }
        NetPolicyVerdict v = AskAsync(info).GetAwaiter().GetResult();
        NetEndpoint? t = Target(info, v);
        reason = t is not null ? ""
            : !v.Allowed && !string.IsNullOrWhiteSpace(v.Reason) ? v.Reason
            : $"{host}:{port} is not allowed by the network policy";
        return t;
    }

    /// <summary>The verdict: the allow list, then the policy; a throw refuses.</summary>
    async Task<NetPolicyVerdict> AskAsync(NetPolicyInfo info)
    {
        if (_allow.Allows(info, _byName)) return NetPolicyVerdict.Allow;
        if (_policy is null) return NetPolicyVerdict.Refuse;
        try
        {
            return await _policy(info).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _log($"[net] policy for {Describe(info)} failed: {e.Message}");
            return NetPolicyVerdict.Refuse;
        }
    }

    /// <summary>Asks, and runs <paramref name="then"/> with the verdict on the loop (always later, as upstream's promise).</summary>
    void Ask(NetPolicyInfo info, Action<NetPolicyVerdict> then)
    {
        Task<NetPolicyVerdict> t = AskAsync(info);
        if (t.IsCompleted)
        {
            NetPolicyVerdict v = t.Result;
            _loop.Post(_ => then(v), null);
            return;
        }
        t.ContinueWith(x => { NetPolicyVerdict v = x.Result; _loop.Post(_ => then(v), null); }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Where an allowed connection goes, or null for a refusal.</summary>
    NetEndpoint? Target(NetPolicyInfo info, NetPolicyVerdict v)
    {
        if (!v.Allowed)
        {
            Interlocked.Increment(ref _stats.Refused);
            _log("[net] refused " + Describe(info));
            return null;
        }
        string host = _byName && info.Name is { } n ? n : info.Host;
        if (v.Host is null && host == info.Name && GuestAddress(host, out string? why) is { } literal)
        {
            // A name the guest wrote that is an address ("127.0.0.1", "127.1", "2130706433"):
            // the backend would connect it as a literal, so it gets the stack's address rules,
            // as if the guest had dialled it (loopback, the guest's subnet and the like are refused).
            if (literal.Length == 0)
            {
                Interlocked.Increment(ref _stats.Refused);
                _log($"[net] refused {Describe(info)}: {why}");
                return null;
            }
            host = literal;
        }
        return new NetEndpoint(v.Host ?? host, v.Port ?? info.Port);
    }

    /// <summary>
    /// Null when <paramref name="name"/> is not an IP address in any form .NET parses; else where
    /// the stack sends that address ("" with <paramref name="why"/> when nowhere).
    /// </summary>
    internal string? GuestAddress(string name, out string? why)
    {
        why = null;
        if (!System.Net.IPAddress.TryParse(name, out System.Net.IPAddress? a)) return null;
        if (a.AddressFamily != AddressFamily.InterNetwork)
        {
            why = "IPv6 is not routed";
            return "";
        }
        uint ip = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(a.GetAddressBytes());
        string? h = NetStack.BackendHostOf(ip, _hostLoopback);
        if (h is null) why = $"{NetStack.Ip4Str(ip)} is not routed from the guest";
        return h ?? "";
    }

    internal static Exception RefusedError() => new SocketException((int)SocketError.ConnectionRefused);

    string? DnsNameOf(string host)
    {
        lock (_names) return _names.GetValueOrDefault(host);
    }

    public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events) =>
        new Gated(this, remote, events, _sniff.TryGetValue(remote.Port, out SniffProtocol p) ? p : null);

    public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => new GatedUdp(this, remote, events);

    public async Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken)
    {
        string? n = NormHost(name);
        var info = new NetPolicyInfo { Transport = NetTransport.Dns, Host = name, Name = n };
        if (n is null || !(await AskAsync(info).ConfigureAwait(false)).Allowed)
        {
            Interlocked.Increment(ref _stats.Refused);
            _log("[net] refused " + Describe(info));
            throw new SocketException((int)SocketError.HostNotFound);
        }
        IReadOnlyList<string> ips = await _inner.LookupAsync(name, cancellationToken).ConfigureAwait(false);
        lock (_names)
        {
            foreach (string ip in ips)
            {
                if (ip == n) continue;
                if (_names.Remove(ip)) _nameOrder.Remove(ip);
                _names[ip] = n;
                _nameOrder.AddLast(ip);
                if (_names.Count > MaxNames)
                {
                    _names.Remove(_nameOrder.First!.Value);
                    _nameOrder.RemoveFirst();
                }
            }
        }
        return ips;
    }

    /// <summary>Drops every connection waiting for a verdict and closes the inner backend (on the loop).</summary>
    public void Close()
    {
        foreach (Action abort in new List<Action>(_waiting)) abort();
        _inner.Close();
    }

    // --- sniffing --------------------------------------------------------------

    internal static string? NormHost(string s)
    {
        string n = s.ToLowerInvariant();
        if (n.EndsWith('.')) n = n[..^1];
        if (n.Length == 0 || n.Length > 253) return null;
        bool labelStart = true;
        foreach (char c in n)
        {
            if (c == '.')
            {
                if (labelStart) return null;
                labelStart = true;
                continue;
            }
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-')) return null;
            labelStart = false;
        }
        return labelStart ? null : n;
    }

    /// <summary>The SNI host_name of a ClientHello body (after the handshake header).</summary>
    static string? ClientHelloName(ReadOnlySpan<byte> h)
    {
        int U16(ReadOnlySpan<byte> b, int i) => (b[i] << 8) | b[i + 1];
        int p = 2 + 32;                                   // legacy_version, random
        if (p + 1 > h.Length) return null;
        p += 1 + h[p];                                    // legacy_session_id
        if (p + 2 > h.Length) return null;
        p += 2 + U16(h, p);                               // cipher_suites
        if (p + 1 > h.Length) return null;
        p += 1 + h[p];                                    // legacy_compression_methods
        if (p + 2 > h.Length) return null;
        int end = Math.Min(h.Length, p + 2 + U16(h, p));
        p += 2;
        while (p + 4 <= end)
        {
            int type = U16(h, p), len = U16(h, p + 2);
            p += 4;
            if (p + len > end) return null;
            if (type == 0)
            {
                // server_name: a list of (type, name)
                if (len < 2) return null;
                int listEnd = Math.Min(p + len, p + 2 + U16(h, p));
                for (int q = p + 2; q + 3 <= listEnd;)
                {
                    int nameType = h[q], n = U16(h, q + 1);
                    q += 3;
                    if (q + n > listEnd) return null;
                    if (nameType == 0) return NormHost(Encoding.Latin1.GetString(h.Slice(q, n)));
                    q += n;
                }
                return null;
            }
            p += len;
        }
        return null;
    }

    /// <summary>
    /// Sniff a TLS ClientHello from the start of a stream: null while more bytes are needed,
    /// else the protocol (TLS when the bytes begin with handshake records) and the SNI
    /// host_name if there is one. The ClientHello may span records and need not end a record.
    /// </summary>
    internal static Sniffed? SniffTls(ReadOnlySpan<byte> b)
    {
        var hs = new List<byte>();
        int off = 0;
        bool other = false;
        // Handshake records (type 22, version 3.x), up to the first other one
        // (a ChangeCipherSpec or early data may follow the ClientHello).
        while (off < b.Length)
        {
            int avail = b.Length - off;
            int len = avail >= 5 ? (b[off + 3] << 8) | b[off + 4] : -1;
            if (b[off] != 22 || (avail > 1 && b[off + 1] != 3) || len == 0 || len > MaxRecord)
            {
                if (off == 0) return new Sniffed();
                other = true;
                break;
            }
            if (len < 0) break;
            int bodyEnd = Math.Min(off + 5 + len, b.Length);
            foreach (byte x in b[(off + 5)..bodyEnd]) hs.Add(x);
            off += 5 + len;
        }
        Sniffed? more = other ? new Sniffed(SniffProtocol.Tls) : null;
        if (hs.Count < 4) return more;
        if (hs[0] != 1) return new Sniffed(SniffProtocol.Tls);   // not a ClientHello
        int msgLen = (hs[1] << 16) | (hs[2] << 8) | hs[3];
        if (hs.Count < 4 + msgLen) return more;
        byte[] body = hs.GetRange(4, msgLen).ToArray();
        return new Sniffed(SniffProtocol.Tls, ClientHelloName(body));
    }

    [GeneratedRegex(@"^[A-Z]{1,20} \S+ HTTP/1\.[01]\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequestLine();

    [GeneratedRegex(@"^[A-Z]{0,20}(?: \S*(?: \S*)?)?\r?\z", RegexOptions.CultureInvariant)]
    private static partial Regex RequestPrefix();

    [GeneratedRegex(@"^host:[ \t]*(.*?)[ \t]*\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HostHeader();

    [GeneratedRegex(@":\d*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PortSuffix();

    /// <summary>
    /// Sniff an HTTP/1.x request head from the start of a stream: null while more bytes are
    /// needed, else the protocol (HTTP when it begins with a request line) and the Host
    /// header's name, without its port.
    /// </summary>
    internal static Sniffed? SniffHttp(ReadOnlySpan<byte> b)
    {
        string text = Encoding.Latin1.GetString(b);
        string[] lines = text.Split('\n');
        int complete = lines.Length - 1;                  // the last piece has no newline yet
        if (complete == 0) return RequestPrefix().IsMatch(text) ? null : new Sniffed();
        if (!RequestLine().IsMatch(lines[0].TrimEnd('\r'))) return new Sniffed();
        for (int i = 1; i < complete; i++)
        {
            string line = lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
            if (line.Length == 0) return new Sniffed(SniffProtocol.Http);   // end of the head, no Host
            Match m = HostHeader().Match(line);
            if (!m.Success) continue;
            string v = m.Groups[1].Value;
            string host;
            if (v.StartsWith('['))
            {
                int close = v.IndexOf(']', StringComparison.Ordinal);
                host = close < 0 ? v[1..^1] : v[1..close];
            }
            else
            {
                host = PortSuffix().Replace(v, "");
            }
            return new Sniffed(SniffProtocol.Http, NormHost(host));
        }
        return null;
    }

    // --- one TCP connection ---------------------------------------------------

    sealed class Gated : INetConnection, INetConnectionEvents
    {
        enum St { Sniff, Wait, Open, Dead }

        readonly NetPolicyBackend _o;
        readonly INetConnectionEvents _ev;
        readonly SniffProtocol? _proto;
        readonly bool _early;
        readonly Action _abort;
        NetPolicyInfo _info;
        St _state;
        List<ReadOnlyMemory<byte>> _held = [];
        long _heldBytes;
        bool _ended, _paused;
        INetConnection? _conn;
        Timer? _timer;

        public Gated(NetPolicyBackend o, NetEndpoint addr, INetConnectionEvents ev, SniffProtocol? proto)
        {
            _o = o;
            _ev = ev;
            _proto = proto;
            _early = proto is not null;
            _info = new NetPolicyInfo { Transport = NetTransport.Tcp, Host = addr.Host, Port = addr.Port, DnsName = o.DnsNameOf(addr.Host) };
            _state = _early ? St.Sniff : St.Wait;
            _abort = Abort;
            o._waiting.Add(_abort);
            if (_early)
            {
                o._loop.Post(_ => { if (_state != St.Dead) _ev.OnConnect(); }, null);
                _timer = new Timer(_ => o._loop.Post(_ => { if (_state == St.Sniff) Decide(Sniff(true)!.Value); }, null),
                    null, o._timeout, Timeout.InfiniteTimeSpan);
            }
            else
            {
                Decide(new Sniffed());
            }
        }

        void Kill()
        {
            _state = St.Dead;
            _timer?.Dispose();
            _o._waiting.Remove(_abort);
            _held = [];
            _heldBytes = 0;
        }

        void Abort()
        {
            if (_state == St.Dead) return;
            INetConnection? c = _conn;
            Kill();
            c?.Destroy();
            _ev.OnClose(new IOException("backend closed"));
        }

        /// <summary>The sniff so far, or the unfinished one (cap, timeout, guest FIN).</summary>
        Sniffed? Sniff(bool final)
        {
            var b = new byte[Math.Min(_heldBytes, _o._maxBytes)];
            int at = 0;
            foreach (ReadOnlyMemory<byte> m in _held)
            {
                if (at == b.Length) break;
                int n = Math.Min(m.Length, b.Length - at);
                m.Span[..n].CopyTo(b.AsSpan(at));
                at += n;
            }
            Sniffed? s = _proto == SniffProtocol.Tls ? SniffTls(b) : SniffHttp(b);
            if (s is not null || !(final || _heldBytes >= _o._maxBytes)) return s;
            return _heldBytes > 0 ? new Sniffed(_proto) : new Sniffed();
        }

        void Decide(Sniffed s)
        {
            _state = St.Wait;
            _timer?.Dispose();
            _info = _info with { Protocol = s.Protocol, Name = s.Name };
            _o.Ask(_info, v =>
            {
                if (_state == St.Dead) return;
                NetEndpoint? t = _o.Target(_info, v);
                if (t is null)
                {
                    Kill();
                    _ev.OnClose(RefusedError());
                    return;
                }
                if (_o._intercept is { } http && _proto is { } proto)
                {
                    // Intercepted: the guest's end is served here, the upstream is opened by the session.
                    INetConnection? c = http.Open(_info, proto, t.Value, _o._inner, this);
                    if (c is null)
                    {
                        Kill();
                        _ev.OnClose(RefusedError());
                        return;
                    }
                    _conn = c;
                    return;
                }
                _conn = _o._inner.Connect(t.Value, this);
            });
        }

        // The inner connection's events: posted to the loop.
        void INetConnectionEvents.OnConnect() => _o._loop.Post(_ =>
        {
            // Posted, so after Connect returned and _conn was set.
            if (_conn is not null && _state == St.Wait) Opened();
        }, null);

        void INetConnectionEvents.OnData(ReadOnlyMemory<byte> data) => _o._loop.Post(_ => { if (_state == St.Open) _ev.OnData(data); }, null);
        void INetConnectionEvents.OnEnd() => _o._loop.Post(_ => { if (_state == St.Open) _ev.OnEnd(); }, null);
        void INetConnectionEvents.OnDrain() => _o._loop.Post(_ => { if (_state == St.Open) _ev.OnDrain(); }, null);

        void INetConnectionEvents.OnClose(Exception? err) => _o._loop.Post(_ =>
        {
            if (_state == St.Dead) return;
            bool wasOpen = _state == St.Open;
            Kill();
            // Accepted already: a failed connect must reach the guest as a reset.
            _ev.OnClose(!wasOpen && _early && err is null ? RefusedError() : err);
        }, null);

        void Opened()
        {
            _state = St.Open;
            _o._waiting.Remove(_abort);
            INetConnection c = _conn!;
            if (_paused) c.Pause();
            List<ReadOnlyMemory<byte>> replay = _held;
            long had = _heldBytes;
            _held = [];
            _heldBytes = 0;
            foreach (ReadOnlyMemory<byte> b in replay)
            {
                if (_state != St.Open) return;
                c.Write(b);
            }
            if (_state != St.Open) return;
            if (_ended) c.End();
            if (!_early) _ev.OnConnect();
            else if (had > 0) _ev.OnDrain();             // the held bytes left this layer's buffer
        }

        public void Write(ReadOnlyMemory<byte> data)
        {
            if (_state == St.Dead) return;
            if (_state == St.Open)
            {
                _conn!.Write(data);
                return;
            }
            _held.Add(data);
            _heldBytes += data.Length;
            if (_state != St.Sniff) return;
            if (Sniff(false) is { } s) Decide(s);
        }

        public void End()
        {
            if (_state == St.Dead) return;
            if (_state == St.Open)
            {
                _conn!.End();
                return;
            }
            _ended = true;
            if (_state == St.Sniff) Decide(Sniff(true)!.Value);
        }

        public void Destroy()
        {
            if (_state == St.Dead) return;
            INetConnection? c = _conn;
            Kill();
            c?.Destroy();
        }

        public void Pause()
        {
            _paused = true;
            if (_state == St.Open) _conn!.Pause();
        }

        public void Resume()
        {
            _paused = false;
            if (_state == St.Open) _conn!.Resume();
        }

        public long Buffered => _heldBytes + (_state == St.Open ? _conn!.Buffered : 0);
    }

    // --- one UDP flow --------------------------------------------------------

    sealed class GatedUdp : INetDatagramSocket, INetDatagramEvents
    {
        readonly NetPolicyBackend _o;
        readonly INetDatagramEvents _ev;
        readonly Action _abort;
        readonly Queue<ReadOnlyMemory<byte>> _queue = new();
        INetDatagramSocket? _sock;
        bool _dead;

        public GatedUdp(NetPolicyBackend o, NetEndpoint addr, INetDatagramEvents ev)
        {
            _o = o;
            _ev = ev;
            _abort = () => Finish(new IOException("backend closed"));
            o._waiting.Add(_abort);
            var info = new NetPolicyInfo { Transport = NetTransport.Udp, Host = addr.Host, Port = addr.Port, DnsName = o.DnsNameOf(addr.Host) };
            o.Ask(info, v =>
            {
                if (_dead) return;
                NetEndpoint? t = o.Target(info, v);
                if (t is null)
                {
                    Finish(RefusedError());
                    return;
                }
                o._waiting.Remove(_abort);
                INetDatagramSocket? s = o._inner.Udp(t.Value, this);
                if (s is null)
                {
                    Finish(RefusedError());
                    return;
                }
                if (_dead) return;
                _sock = s;
                while (_queue.TryDequeue(out ReadOnlyMemory<byte> d)) s.Send(d);
            });
        }

        void Finish(Exception? err)
        {
            if (_dead) return;
            _dead = true;
            _o._waiting.Remove(_abort);
            _ev.OnClose(err);
        }

        void INetDatagramEvents.OnMessage(ReadOnlyMemory<byte> data) => _o._loop.Post(_ => { if (!_dead) _ev.OnMessage(data); }, null);
        void INetDatagramEvents.OnClose(Exception? error) => _o._loop.Post(_ => Finish(error), null);

        public void Send(ReadOnlyMemory<byte> data)
        {
            if (_dead) return;
            if (_sock is not null) _sock.Send(data);
            else if (_queue.Count < NetStack.UdpQueue) _queue.Enqueue(data);
        }

        public void Close()
        {
            if (_dead) return;
            _dead = true;
            _o._waiting.Remove(_abort);
            _sock?.Close();
        }
    }
}
