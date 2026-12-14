// Port of js/core/net-fetch.ts (fetchRoutes), with the host's own name
// mapping beside it: a backend wrapper that answers chosen host names here.
//
// A routed name resolves to a reserved address of 198.51.100.0/24
// (TEST-NET-2: outside the guest's 10.0.2.0/24, and passed through by
// NetStack.BackendHost()). For a NetworkOptions.Hosts name, a connection or
// UDP flow to it goes to the host's target, the guest's port kept. For a
// NetworkOptions.HttpRoutes name, a connection to it on port 80 is served
// here by a minimal HTTP/1.1 server (GET and HEAD, keep-alive with
// pipelining, answered strictly in order) whose requests go to the route's
// HttpMessageHandler; on another port it goes to the inner backend by name.
// Everything else goes to the inner backend.
//
// The policy sits in front of this (NetPolicyBackend), so a routed name is
// reachable only when the policy allows it.
//
// Deviation: upstream fetches up to four pipelined requests of a string route
// at once (PREFETCH). Routes here are handlers, answered one at a time.
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Computerwelt.Unkernel.Network;

internal sealed class NetRoutes : INetBackend
{
    const uint RouteBase = (198u << 24) | (51u << 16) | (100u << 8);
    const int MaxRoutes = 254;
    const int MaxHead = 16 * 1024;
    /// <summary>Pipelined requests parsed ahead of the one being answered; past it the rest wait unparsed (and close the guest's window).</summary>
    internal const int MaxPipelined = 32;

    sealed record Route(string Name, string Ip, string? Target, HttpMessageInvoker? Handler);

    readonly INetBackend _inner;
    readonly NetLoop _loop;
    readonly Action<string> _log;
    readonly Dictionary<string, Route> _byName = new(StringComparer.Ordinal);
    readonly Dictionary<string, Route> _byIp = new(StringComparer.Ordinal);
    readonly HashSet<HttpServer> _servers = [];

    public NetRoutes(INetBackend inner, NetworkOptions o, NetLoop loop, Action<string> log)
    {
        _inner = inner;
        _loop = loop;
        _log = log;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string n in o.Hosts.Keys) names.Add(Norm(n));
        foreach (string n in o.HttpRoutes.Keys) names.Add(Norm(n));
        if (names.Count > MaxRoutes) throw new ArgumentException($"at most {MaxRoutes} Hosts and HttpRoutes names", nameof(o));
        string? target = null;
        HttpMessageHandler? handler = null;
        foreach (string name in names)
        {
            target = null;
            handler = null;
            foreach (KeyValuePair<string, string> kv in o.Hosts)
            {
                if (Norm(kv.Key) == name) target = kv.Value;
            }
            foreach (KeyValuePair<string, HttpMessageHandler> kv in o.HttpRoutes)
            {
                if (Norm(kv.Key) == name) handler = kv.Value;
            }
            var r = new Route(name, NetStack.Ip4Str(RouteBase + (uint)_byName.Count + 1), target,
                handler is null ? null : new HttpMessageInvoker(handler, disposeHandler: false));
            _byName[r.Name] = r;
            _byIp[r.Ip] = r;
        }
    }

    public bool IsEmpty => _byName.Count == 0;

    static string Norm(string s) => s.Trim().ToLowerInvariant().TrimEnd('.');

    Route? Find(string host) => _byIp.GetValueOrDefault(host) ?? _byName.GetValueOrDefault(Norm(host));

    public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
    {
        Route? r = Find(remote.Host);
        if (r is null) return _inner.Connect(remote, events);
        if (r.Handler is not null && remote.Port == 80)
        {
            var s = new HttpServer(this, r, events);
            _servers.Add(s);
            return s;
        }
        // A Hosts name: the host's target. An HTTP route on another port (https): the real host, by name.
        return _inner.Connect(new NetEndpoint(r.Target ?? r.Name, remote.Port), events);
    }

    public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events)
    {
        Route? r = Find(remote.Host);
        if (r is null) return _inner.Udp(remote, events);
        if (r.Target is not null) return _inner.Udp(new NetEndpoint(r.Target, remote.Port), events);
        return null; // UDP to an HTTP route: port unreachable
    }

    public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken)
    {
        if (_byName.TryGetValue(Norm(name), out Route? r)) return Task.FromResult<IReadOnlyList<string>>([r.Ip]);
        return _inner.LookupAsync(name, cancellationToken);
    }

    public void Close()
    {
        foreach (HttpServer s in new List<HttpServer>(_servers)) s.Abort();
        _inner.Close();
    }

    // --- the HTTP/1.1 server of one connection ---------------------------------

    static readonly string[] CopyHeaders = ["Content-Range", "ETag", "Last-Modified", "Accept-Ranges", "Content-Type"];
    static readonly HashSet<string> HopHeaders = new(StringComparer.Ordinal) { "host", "connection", "keep-alive", "transfer-encoding", "content-length", "upgrade", "proxy-connection", "te" };

    static string Reason(int status) => status switch
    {
        200 => "OK", 204 => "No Content", 206 => "Partial Content", 301 => "Moved Permanently", 302 => "Found", 304 => "Not Modified",
        400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 416 => "Range Not Satisfiable",
        431 => "Request Header Fields Too Large", 500 => "Internal Server Error", 502 => "Bad Gateway", 503 => "Service Unavailable",
        _ => "",
    };

    sealed record Req(string Method, string Path, List<(string Name, string Value)> Headers, bool Close, int Status = 0);

    static Req ParseHead(string head)
    {
        string[] lines = head.Split("\r\n");
        string[] first = lines[0].Split(' ');
        string method = first.Length > 0 ? first[0] : "", target = first.Length > 1 ? first[1] : "", version = first.Length > 2 ? first[2] : "";
        Req Bad(int status) => new(method, "/", [], true, status);
        if (first.Length > 3 || version is not ("HTTP/1.0" or "HTTP/1.1")) return Bad(400);
        var headers = new List<(string, string)>();
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':', StringComparison.Ordinal);
            if (c <= 0) return Bad(400);
            headers.Add((lines[i][..c].Trim().ToLowerInvariant(), lines[i][(c + 1)..].Trim()));
        }
        string? Get(string n)
        {
            foreach ((string k, string v) in headers)
            {
                if (k == n) return v;
            }
            return null;
        }
        string conn = Get("connection") ?? "";
        bool close = version == "HTTP/1.0"
            ? !conn.Contains("keep-alive", StringComparison.OrdinalIgnoreCase)
            : System.Text.RegularExpressions.Regex.IsMatch(conn, @"\bclose\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (method is not ("GET" or "HEAD")) return Bad(405);
        if (Get("transfer-encoding") is not null) return Bad(400);
        if (Get("content-length") is { } cl && (!long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out long len) || len > 0)) return Bad(400);
        // Absolute form (a proxy request): keep the path.
        string path = target;
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            int slash = target.IndexOf('/', target.IndexOf("//", StringComparison.Ordinal) + 2);
            path = slash < 0 ? "/" : target[slash..];
        }
        if (!path.StartsWith('/')) return Bad(400);
        return new Req(method, path, headers, close);
    }

    sealed class HttpServer : INetConnection
    {
        readonly NetRoutes _o;
        readonly Route _route;
        readonly INetConnectionEvents _ev;
        readonly object _lock = new();
        readonly StringBuilder _text = new();   // unparsed request bytes (latin1)
        readonly Queue<Req> _queue = new();
        readonly CancellationTokenSource _cts = new();
        bool _guestEnded, _closing, _dead, _running, _paused;
        TaskCompletionSource? _wake;

        public HttpServer(NetRoutes o, Route route, INetConnectionEvents ev)
        {
            _o = o;
            _route = route;
            _ev = ev;
            o._loop.Post(_ => { if (!_dead) _ev.OnConnect(); }, null);
        }

        // Unparsed bytes: requests past MaxPipelined wait here, so the guest's window closes on them.
        public long Buffered
        {
            get
            {
                lock (_lock) return _text.Length;
            }
        }

        void Emit(byte[] b)
        {
            if (!Volatile.Read(ref _dead) && b.Length > 0) _ev.OnData(b);
        }

        void Emit(string s) => Emit(Encoding.Latin1.GetBytes(s));

        bool Kill()
        {
            TaskCompletionSource? w;
            lock (_lock)
            {
                if (_dead) return false;
                _dead = true;
                w = _wake;
                _wake = null;
            }
            _cts.Cancel();
            w?.TrySetResult();
            _o._loop.Post(_ => _o._servers.Remove(this), null);
            return true;
        }

        void Finish(Exception? err)
        {
            if (!Kill()) return;
            if (err is null) _ev.OnEnd();
            _ev.OnClose(err);
        }

        public void Abort() => Finish(new IOException("backend closed"));

        /// <summary>Parses what it can (under the lock); true when bytes were taken.</summary>
        bool Parse()
        {
            int before = _text.Length;
            while (!_closing && _queue.Count < MaxPipelined)
            {
                int lead = 0;
                while (lead + 1 < _text.Length && _text[lead] == '\r' && _text[lead + 1] == '\n') lead += 2;
                _text.Remove(0, lead);
                string t = _text.ToString(0, Math.Min(_text.Length, MaxHead + 4));   // a head ends within MaxHead, or is refused
                int i = t.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (i < 0)
                {
                    if (t.Length > MaxHead)
                    {
                        _queue.Enqueue(new Req("GET", "/", [], true, 431));
                        _closing = true;
                    }
                    break;
                }
                Req req = ParseHead(t[..i]);
                _text.Remove(0, i + 4);
                _queue.Enqueue(req);
                if (req.Close) _closing = true;
            }
            if (_closing) _text.Clear();
            return _text.Length < before;
        }

        void Schedule()
        {
            // Called under the lock.
            if (_running) return;
            _running = true;
            _ = Task.Run(RunAsync);
        }

        async Task RunAsync()
        {
            for (;;)
            {
                Req? req;
                bool finish = false;
                bool drained = false;
                lock (_lock)
                {
                    if (_dead) return;
                    if (_queue.TryDequeue(out req))
                    {
                        // Room in the queue: requests held back unparsed come in, and the window opens.
                        drained = _text.Length > 0 && Parse();
                    }
                    else
                    {
                        _running = false;
                        finish = _closing || _guestEnded;
                    }
                }
                if (drained) _ev.OnDrain();
                if (req is null)
                {
                    if (finish) Finish(null);
                    return;
                }
                await AnswerAsync(req).ConfigureAwait(false);
            }
        }

        void Simple(Req req, int status, string? body = null)
        {
            byte[] b = Encoding.UTF8.GetBytes(body ?? $"{status} {Reason(status)}\n");
            Emit($"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: text/plain\r\nContent-Length: {b.Length}\r\n" +
                $"Connection: {(req.Close ? "close" : "keep-alive")}\r\n\r\n");
            if (req.Method != "HEAD") Emit(b);
        }

        async Task AnswerAsync(Req req)
        {
            if (req.Status != 0)
            {
                Simple(req, req.Status);
                return;
            }
            HttpResponseMessage res;
            try
            {
                using var msg = new HttpRequestMessage(new HttpMethod(req.Method), new Uri("http://" + _route.Name + req.Path));
                foreach ((string k, string v) in req.Headers)
                {
                    if (!HopHeaders.Contains(k)) msg.Headers.TryAddWithoutValidation(k, v);
                }
                res = await _route.Handler!.SendAsync(msg, _cts.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (Volatile.Read(ref _dead)) return;
                _o._log($"[net] http://{_route.Name}{req.Path}: {e.Message}");
                Simple(req, 503, $"fetch failed: {e.Message}\n");
                return;
            }
            using (res)
            {
                if (Volatile.Read(ref _dead)) return;
                int status = (int)res.StatusCode;
                long? len = res.Content.Headers.ContentLength;
                bool coded = res.Content.Headers.ContentEncoding.Count > 0;
                bool noBody = req.Method == "HEAD" || status is 204 or 304 || status < 200;
                bool chunked = !noBody && (len is null || coded);
                var head = new StringBuilder();
                head.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {res.ReasonPhrase ?? Reason(status)}\r\n");
                if (len is not null && !coded && status is not (204 or 304)) head.Append(CultureInfo.InvariantCulture, $"Content-Length: {len}\r\n");
                else if (chunked) head.Append("Transfer-Encoding: chunked\r\n");
                foreach (string h in CopyHeaders)
                {
                    if (res.Headers.TryGetValues(h, out IEnumerable<string>? vs) || res.Content.Headers.TryGetValues(h, out vs))
                        head.Append(h).Append(": ").Append(string.Join(", ", vs)).Append("\r\n");
                }
                head.Append("Connection: ").Append(req.Close ? "close" : "keep-alive").Append("\r\n\r\n");
                Emit(head.ToString());
                if (noBody)
                {
                    if (chunked) Emit("0\r\n\r\n");
                    return;
                }
                try
                {
                    using Stream body = await res.Content.ReadAsStreamAsync(_cts.Token).ConfigureAwait(false);
                    var buf = new byte[64 * 1024];
                    for (;;)
                    {
                        Task? wait = null;
                        lock (_lock)
                        {
                            if (_dead) return;
                            if (_paused) wait = (_wake ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                        }
                        if (wait is not null)
                        {
                            await wait.ConfigureAwait(false);
                            continue;
                        }
                        int n = await body.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        if (!chunked)
                        {
                            Emit(buf.AsSpan(0, n).ToArray());
                            continue;
                        }
                        byte[] pre = Encoding.Latin1.GetBytes(n.ToString("x", CultureInfo.InvariantCulture) + "\r\n");
                        var b = new byte[pre.Length + n + 2];
                        pre.CopyTo(b, 0);
                        buf.AsSpan(0, n).CopyTo(b.AsSpan(pre.Length));
                        b[^2] = 13;
                        b[^1] = 10;
                        Emit(b);
                    }
                    if (chunked) Emit("0\r\n\r\n");
                }
                catch (Exception e)
                {
                    if (Volatile.Read(ref _dead)) return;
                    _o._log($"[net] http://{_route.Name}{req.Path}: {e.Message}");
                    Finish(e);
                }
            }
        }

        public void Write(ReadOnlyMemory<byte> data)
        {
            lock (_lock)
            {
                if (_dead || _closing) return;
                _text.Append(Encoding.Latin1.GetString(data.Span));
                Parse();
                Schedule();
            }
        }

        public void End()
        {
            lock (_lock)
            {
                if (_dead) return;
                _guestEnded = true;
                Schedule();
            }
        }

        public void Destroy() => Kill();

        public void Pause()
        {
            lock (_lock) _paused = true;
        }

        public void Resume()
        {
            TaskCompletionSource? w;
            lock (_lock)
            {
                _paused = false;
                w = _wake;
                _wake = null;
            }
            w?.TrySetResult();
        }
    }

    internal static Exception Refused() => new SocketException((int)SocketError.ConnectionRefused);
}
