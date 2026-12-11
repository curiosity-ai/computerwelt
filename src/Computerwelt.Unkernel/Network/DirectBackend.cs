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
/// is resolved here; a name that resolves only to loopback is refused, so allowing a
/// name never hands the guest this host's own services. A literal 127.0.0.1 (the gateway
/// with <see cref="NetworkOptions.HostLoopback"/>, or a <see cref="NetworkOptions.Hosts"/>
/// target) is connected as it is.
/// </remarks>
public sealed class DirectBackend : INetBackend
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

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

    /// <summary>The address to connect to: a literal as it is, a name resolved here (never to loopback only).</summary>
    static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal)) return literal;
        IPAddress[] addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        foreach (IPAddress a in addrs)
        {
            if (!IPAddress.IsLoopback(a)) return a;
        }
        throw new SocketException((int)(addrs.Length == 0 ? SocketError.HostNotFound : SocketError.ConnectionRefused));
    }

    sealed class Connection(DirectBackend owner, INetConnectionEvents ev) : INetConnection, IDisposable
    {
        readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        readonly object _lock = new();
        readonly Queue<ReadOnlyMemory<byte>> _writes = new();
        long _buffered;
        bool _connected, _sending, _ending, _writeDone, _readDone, _closed, _paused;
        TaskCompletionSource? _resume;

        public long Buffered => Interlocked.Read(ref _buffered);

        public async Task StartAsync(NetEndpoint remote)
        {
            try
            {
                using var cts = new CancellationTokenSource(ConnectTimeout);
                IPAddress addr;
                try
                {
                    addr = await ResolveAsync(remote.Host, cts.Token).ConfigureAwait(false);
                    await _socket.ConnectAsync(new IPEndPoint(addr, remote.Port), cts.Token).ConfigureAwait(false);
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
                IPAddress addr = await ResolveAsync(remote.Host, CancellationToken.None).ConfigureAwait(false);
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
