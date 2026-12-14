// Port of js/node/net.ts (directBackend): the guest's TCP, UDP and DNS over
// this host's sockets and resolver. The only code in this package that
// touches the real network, and it is reached only through the policy
// (NetPolicyBackend), never on its own.
using System.Net;
using System.Net.Sockets;

namespace Computerwelt.Unkernel.Network;

/// <summary>
/// A backend over this host's sockets and resolver (unkernel's <c>directBackend()</c>).
/// What it can reach is whatever this process can reach, so the stack always puts
/// <see cref="NetworkOptions"/>' policy in front of it.
/// </summary>
/// <remarks>
/// A host name it is asked to connect to (the policy connects by the name it checked)
/// is resolved here, and connected to its first address that is not this host's
/// (0.0.0.0/8, 127/8), link-local (169.254/16: cloud instance metadata), multicast or
/// reserved, so allowing a name never hands the guest this host's own services; for an
/// endpoint allowed only by the <c>*</c> wildcard (<see cref="NetEndpoint.PublicOnly"/>)
/// private addresses are skipped too. A name with no other address is refused. A literal
/// address (the gateway with <see cref="NetworkOptions.HostLoopback"/>, or a
/// <see cref="NetworkOptions.Hosts"/> target) is connected as it is, a public one only for
/// a <see cref="NetEndpoint.PublicOnly"/> endpoint.
/// </remarks>
public sealed class DirectBackend : INetBackend
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    readonly Uri? _proxy;

    /// <summary>A backend over this host's sockets.</summary>
    public DirectBackend() { }

    /// <summary>
    /// A backend that carries TCP connections through the HTTP proxy <paramref name="httpProxy"/>
    /// (<c>CONNECT host:port</c>; null: directly). A name is sent to the proxy as it is, still refused
    /// here when it resolves only to loopback; a literal loopback address is connected directly.
    /// </summary>
    public DirectBackend(Uri? httpProxy)
    {
        if (httpProxy is not null && httpProxy.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException($"{httpProxy}: only an http:// proxy (CONNECT) is supported", nameof(httpProxy));
        _proxy = httpProxy;
    }

    /// <summary>The proxy this host's own HTTPS traffic uses (<c>HTTPS_PROXY</c>, else <c>https_proxy</c>), or null.</summary>
    public static Uri? SystemProxy
    {
        get
        {
            string? v = Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy");
            return !string.IsNullOrWhiteSpace(v) && Uri.TryCreate(v, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttp ? u : null;
        }
    }

    readonly object _lock = new();
    readonly HashSet<IDisposable> _open = [];
    bool _closed;

    /// <inheritdoc/>
    public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
    {
        var c = new Connection(this, events);
        if (!Track(c)) c.Fail(new ObjectDisposedException(nameof(DirectBackend)));
        else _ = c.StartAsync(remote);
        return c;
    }

    /// <inheritdoc/>
    public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events)
    {
        var d = new Datagram(this, events);
        if (!Track(d)) d.Fail(new ObjectDisposedException(nameof(DirectBackend)));
        else _ = d.StartAsync(remote);
        return d;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken)
    {
        IPAddress[] addrs = await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false);
        var list = new List<string>(addrs.Length);
        foreach (IPAddress a in addrs) list.Add(a.ToString());
        return list;
    }

    /// <summary>Destroys every open socket.</summary>
    public void Close()
    {
        IDisposable[] open;
        lock (_lock)
        {
            _closed = true;
            open = [.. _open];
            _open.Clear();
        }
        foreach (IDisposable d in open) d.Dispose();
    }

    bool Track(IDisposable d)
    {
        lock (_lock)
        {
            if (_closed) return false;
            _open.Add(d);
            return true;
        }
    }

    void Untrack(IDisposable d)
    {
        lock (_lock) _open.Remove(d);
    }

    /// <summary>
    /// The address to connect to: a literal as it is (a public one only for a
    /// <see cref="NetEndpoint.PublicOnly"/> endpoint), a name resolved here to its first address
    /// that is neither this host's, link-local nor reserved (<see cref="AddressPolicy"/>), nor
    /// private for a <see cref="NetEndpoint.PublicOnly"/> endpoint.
    /// </summary>
    internal static async Task<IPAddress> ResolveAsync(NetEndpoint remote, CancellationToken ct)
    {
        if (IPAddress.TryParse(remote.Host, out IPAddress? literal))
        {
            if (remote.PublicOnly && AddressPolicy.Classify(literal) != AddressClass.Public) throw new SocketException((int)SocketError.ConnectionRefused);
            return literal;
        }
        IPAddress[] addrs = await Dns.GetHostAddressesAsync(remote.Host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        foreach (IPAddress a in addrs)
        {
            if (Reachable(a, remote.PublicOnly)) return a;
        }
        throw new SocketException((int)(addrs.Length == 0 ? SocketError.HostNotFound : SocketError.ConnectionRefused));
    }

    /// <summary>Whether a name may be connected to <paramref name="a"/>, one of its addresses.</summary>
    internal static bool Reachable(IPAddress a, bool publicOnly) => AddressPolicy.Classify(a) switch
    {
        AddressClass.Public => true,
        AddressClass.Private => !publicOnly,
        _ => false,
    };

    sealed class Connection(DirectBackend owner, INetConnectionEvents ev) : INetConnection, IDisposable
    {
        readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        readonly object _lock = new();
        readonly Queue<ReadOnlyMemory<byte>> _writes = new();
        long _buffered;
        bool _connected, _sending, _ending, _writeDone, _readDone, _closed, _paused;
        TaskCompletionSource? _resume;
        byte[]? _early;

        public long Buffered => Interlocked.Read(ref _buffered);

        /// <summary>Opens a tunnel to <paramref name="remote"/> through the proxy; returns bytes that came after its answer.</summary>
        async Task<byte[]?> ConnectThroughProxyAsync(Uri proxy, NetEndpoint remote, CancellationToken ct)
        {
            await _socket.ConnectAsync(proxy.Host, proxy.Port, ct).ConfigureAwait(false);
            string target = remote.Host.Contains(':', StringComparison.Ordinal) ? $"[{remote.Host}]:{remote.Port}" : $"{remote.Host}:{remote.Port}";
            string auth = "";
            if (!string.IsNullOrEmpty(proxy.UserInfo))
                auth = "Proxy-Authorization: Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(proxy.UserInfo))) + "\r\n";
            byte[] request = System.Text.Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n{auth}\r\n");
            await _socket.SendAsync(request, SocketFlags.None, ct).ConfigureAwait(false);
            var head = new List<byte>(256);
            var buf = new byte[4096];
            for (;;)
            {
                int n = await _socket.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false);
                if (n == 0) throw new SocketException((int)SocketError.ConnectionReset);
                head.AddRange(buf.AsSpan(0, n));
                int end = IndexOfHeadEnd(head);
                if (end < 0)
                {
                    if (head.Count > 16 * 1024) throw new SocketException((int)SocketError.ProtocolNotSupported);
                    continue;
                }
                string status = System.Text.Encoding.ASCII.GetString([.. head.GetRange(0, Math.Min(head.Count, 64))]);
                string[] parts = status.Split(' ', 3);
                if (parts.Length < 2 || !parts[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || parts[1] != "200")
                    throw new SocketException((int)SocketError.ConnectionRefused);
                return head.Count > end ? [.. head.GetRange(end, head.Count - end)] : null;
            }
        }

        static int IndexOfHeadEnd(List<byte> b)
        {
            for (int i = 3; i < b.Count; i++)
                if (b[i - 3] == '\r' && b[i - 2] == '\n' && b[i - 1] == '\r' && b[i] == '\n') return i + 1;
            return -1;
        }

        public async Task StartAsync(NetEndpoint remote)
        {
            try
            {
                using var cts = new CancellationTokenSource(ConnectTimeout);
                IPAddress addr;
                try
                {
                    addr = await ResolveAsync(remote, cts.Token).ConfigureAwait(false);
                    if (owner._proxy is { } proxy && !IPAddress.IsLoopback(addr))
                    {
                        byte[]? early = await ConnectThroughProxyAsync(proxy, remote, cts.Token).ConfigureAwait(false);
                        if (early is not null) _early = early;
                    }
                    else await _socket.ConnectAsync(new IPEndPoint(addr, remote.Port), cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    throw new SocketException((int)SocketError.TimedOut);
                }
                bool pump;
                lock (_lock)
                {
                    if (_closed) return;
                    _connected = true;
                    pump = (_writes.Count > 0 || _ending) && !_sending;
                    if (pump) _sending = true;
                }
                ev.OnConnect();
                if (_early is { Length: > 0 } first) ev.OnData(first);
                if (pump) _ = PumpAsync();
                await ReadAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        async Task ReadAsync()
        {
            var buf = new byte[64 * 1024];
            for (;;)
            {
                Task? wait = null;
                lock (_lock)
                {
                    if (_closed) return;
                    if (_paused) wait = (_resume ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                if (wait is not null)
                {
                    await wait.ConfigureAwait(false);
                    continue;
                }
                int n = await _socket.ReceiveAsync(buf, SocketFlags.None).ConfigureAwait(false);
                if (n == 0)
                {
                    lock (_lock)
                    {
                        if (_closed) return;
                        _readDone = true;
                    }
                    ev.OnEnd();
                    MaybeClosed();
                    return;
                }
                if (Volatile.Read(ref _closed)) return;
                ev.OnData(buf.AsSpan(0, n).ToArray());
            }
        }

        async Task PumpAsync()
        {
            try
            {
                for (;;)
                {
                    ReadOnlyMemory<byte> next;
                    lock (_lock)
                    {
                        if (_closed) return;
                        if (!_writes.TryDequeue(out next))
                        {
                            _sending = false;
                            if (!_ending || _writeDone) return;
                            _writeDone = true;
                        }
                    }
                    if (next.IsEmpty)
                    {
                        // Everything written: half-close.
                        _socket.Shutdown(SocketShutdown.Send);
                        MaybeClosed();
                        return;
                    }
                    while (!next.IsEmpty)
                    {
                        int n = await _socket.SendAsync(next, SocketFlags.None).ConfigureAwait(false);
                        next = next[n..];
                        Interlocked.Add(ref _buffered, -n);
                    }
                    ev.OnDrain();
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        void MaybeClosed()
        {
            lock (_lock)
            {
                if (_closed || !_readDone || !_writeDone) return;
                _closed = true;
            }
            Release();
            ev.OnClose(null);
        }

        public void Fail(Exception e)
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
            }
            Release();
            ev.OnClose(e);
        }

        void Release()
        {
            owner.Untrack(this);
            _socket.Dispose();
            _resume?.TrySetResult();
        }

        public void Write(ReadOnlyMemory<byte> data)
        {
            if (data.IsEmpty) return;
            lock (_lock)
            {
                if (_closed || _ending) return;
                _writes.Enqueue(data);
                Interlocked.Add(ref _buffered, data.Length);
                if (_sending || !_connected) return;
                _sending = true;
            }
            _ = PumpAsync();
        }

        public void End()
        {
            lock (_lock)
            {
                if (_closed || _ending) return;
                _ending = true;
                if (_sending || !_connected) return;
                _sending = true;
            }
            _ = PumpAsync();
        }

        public void Pause()
        {
            lock (_lock) _paused = true;
        }

        public void Resume()
        {
            TaskCompletionSource? r;
            lock (_lock)
            {
                _paused = false;
                r = _resume;
                _resume = null;
            }
            r?.TrySetResult();
        }

        public void Destroy() => Dispose();

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
            }
            Release();
        }
    }

    // One connected socket per flow: the host's kernel picks the source port and
    // drops datagrams from anyone but the flow's remote, and an ICMP port
    // unreachable from it surfaces as ConnectionRefused.
    sealed class Datagram(DirectBackend owner, INetDatagramEvents ev) : INetDatagramSocket, IDisposable
    {
        readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        readonly object _lock = new();
        readonly Queue<ReadOnlyMemory<byte>> _queue = new();
        bool _ready, _closed;

        public async Task StartAsync(NetEndpoint remote)
        {
            try
            {
                IPAddress addr = await ResolveAsync(remote, CancellationToken.None).ConfigureAwait(false);
                if (remote.Port == 0) throw new SocketException((int)SocketError.AddressNotAvailable);
                await _socket.ConnectAsync(new IPEndPoint(addr, remote.Port)).ConfigureAwait(false);
                ReadOnlyMemory<byte>[] queued;
                lock (_lock)
                {
                    if (_closed) return;
                    _ready = true;
                    queued = [.. _queue];
                    _queue.Clear();
                }
                foreach (ReadOnlyMemory<byte> d in queued) SendNow(d);
                var buf = new byte[65536];
                for (;;)
                {
                    int n = await _socket.ReceiveAsync(buf, SocketFlags.None).ConfigureAwait(false);
                    if (Volatile.Read(ref _closed)) return;
                    ev.OnMessage(buf.AsSpan(0, n).ToArray());
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        void SendNow(ReadOnlyMemory<byte> d)
        {
            try
            {
                _socket.Send(d.Span, SocketFlags.None);
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        public void Send(ReadOnlyMemory<byte> data)
        {
            lock (_lock)
            {
                if (_closed) return;
                if (!_ready)
                {
                    if (_queue.Count < NetStack.UdpQueue) _queue.Enqueue(data);
                    return;
                }
            }
            SendNow(data);
        }

        public void Fail(Exception e)
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
            }
            owner.Untrack(this);
            _socket.Dispose();
            ev.OnClose(e);
        }

        public void Close() => Dispose();

        public void Dispose()
        {
            lock (_lock)
            {
                if (_closed) return;
                _closed = true;
            }
            owner.Untrack(this);
            _socket.Dispose();
        }
    }
}
