// Port of js/core/vsock.ts: the host's end of kwvsock (net/vmw_vsock/kwvsock.c),
// virtio-vsock's packet protocol between the guest (CID 3) and the host (CID 2).
//
// VsockDevice is the kernel's end, a packet pipe through four imports that
// never suspend. VsockHost speaks the protocol: connections, credit-based flow
// control, orderly shutdown and reset, exactly as vsock.ts does.
//
// Threads. vsock.ts runs on one event loop; here the kernel's packets arrive
// on the kernel's thread and the API is called from any thread, so one lock
// (VsockHost._gate) guards every connection, and every task the API hands out
// completes asynchronously (never inline under the lock). Timers are
// System.Threading.Timer, whose callbacks take the same lock.
using System.Buffers.Binary;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel;

/// <summary>A vsock failure, with the errno-style code vsock.ts uses (ECONNREFUSED, ECONNRESET, EPIPE, ...).</summary>
public sealed class VsockException(string code, string message) : IOException(message)
{
    /// <summary>The errno name: ECONNREFUSED, ECONNRESET, ECONNABORTED, EPIPE, ETIMEDOUT, EADDRINUSE, EINVAL.</summary>
    public string Code { get; } = code;
}

/// <summary>A connection a snapshot keeps: its ports and credit counters (vsock.ts VsockConnSnapshot).</summary>
internal sealed record VsockConnSnapshot(uint LocalPort, uint RemotePort, uint RxCnt, uint FwdCnt, uint SentFwd, uint PeerBufAlloc, uint PeerFwdCnt, uint TxCnt);

/// <summary>Counters of the host's end of vsock.</summary>
public sealed class VsockStats
{
    /// <summary>Connections open now.</summary>
    public int Open;
    /// <summary>Connections the guest made to a listener.</summary>
    public long Accepted;
    /// <summary>Connections the host made.</summary>
    public long Connected;
    /// <summary>Connection requests refused (either way).</summary>
    public long Refused;
    /// <summary>Established connections that ended in a reset.</summary>
    public long Resets;
    /// <summary>Payload bytes from the guest.</summary>
    public long BytesIn;
    /// <summary>Payload bytes to the guest.</summary>
    public long BytesOut;
    /// <summary>Packets that broke the protocol.</summary>
    public long Violations;
}

internal static class VsockProtocol
{
    public const int HeaderSize = 44;
    public const uint HostCid = 2;
    public const uint GuestCid = 3;
    public const ushort TypeStream = 1;
    public const ushort OpRequest = 1, OpResponse = 2, OpRst = 3, OpShutdown = 4, OpRw = 5, OpCreditUpdate = 6, OpCreditRequest = 7;
    public const uint ShutdownRcv = 1, ShutdownSend = 2;
    public const int Eagain = 11, Enodev = 19, Einval = 22;
    /// <summary>The largest payload a packet from the guest may carry: the credit the host gives a connection (BufferSize), past which it is a violation anyway.</summary>
    public const int MaxPacketPayload = 256 * 1024;
    /// <summary>
    /// The most bytes the host keeps queued for the guest on one connection (written, not yet sent for want of
    /// the guest's credit). Host writers that answer the guest without waiting for their writes (GL and Vulkan
    /// replies, kwtty frames) would otherwise grow the queue for as long as a guest program asks and never
    /// reads; past it the connection is reset.
    /// </summary>
    public const long MaxQueuedBytes = 64L * 1024 * 1024;
    public const uint FirstHostPort = 49152;
    public const int CloseTimeoutMs = 8000;
    public const int CreditRetryMs = 500;
    public const int Backlog = 128;

    public readonly record struct Header(ulong SrcCid, ulong DstCid, uint SrcPort, uint DstPort, uint Len, ushort Type, ushort Op, uint Flags, uint BufAlloc, uint FwdCnt);

    public static Header Decode(ReadOnlySpan<byte> p) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(p),
        BinaryPrimitives.ReadUInt64LittleEndian(p[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[16..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[20..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[24..]),
        BinaryPrimitives.ReadUInt16LittleEndian(p[28..]),
        BinaryPrimitives.ReadUInt16LittleEndian(p[30..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[32..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[36..]),
        BinaryPrimitives.ReadUInt32LittleEndian(p[40..]));

    public static byte[] Encode(in Header h, ReadOnlySpan<byte> payload)
    {
        var pkt = new byte[HeaderSize + payload.Length];
        Span<byte> p = pkt;
        BinaryPrimitives.WriteUInt64LittleEndian(p, h.SrcCid);
        BinaryPrimitives.WriteUInt64LittleEndian(p[8..], h.DstCid);
        BinaryPrimitives.WriteUInt32LittleEndian(p[16..], h.SrcPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p[20..], h.DstPort);
        BinaryPrimitives.WriteUInt32LittleEndian(p[24..], (uint)payload.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(p[28..], h.Type);
        BinaryPrimitives.WriteUInt16LittleEndian(p[30..], h.Op);
        BinaryPrimitives.WriteUInt32LittleEndian(p[32..], h.Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(p[36..], h.BufAlloc);
        BinaryPrimitives.WriteUInt32LittleEndian(p[40..], h.FwdCnt);
        payload.CopyTo(p[HeaderSize..]);
        return pkt;
    }
}

/// <summary>The kernel's end: packets in both directions through wasm_driver_vsock_*.</summary>
internal sealed class VsockDevice(Kernel k, bool enabled)
{
    readonly Queue<byte[]> _queue = new();
    bool _closed;

    public bool Enabled => enabled;

    /// <summary>Did the kernel ask (wasm_driver_vsock_init)?</summary>
    public bool Probed { get; private set; }

    public VsockHost Host { get; } = new(k.Log);

    /// <summary>Queues a packet for the guest and raises the IRQ.</summary>
    public void Deliver(byte[] pkt)
    {
        lock (_queue)
        {
            if (!enabled || _closed) return;
            _queue.Enqueue(pkt);
        }
        k.RaiseIrq(Kernel.IrqVsock);
    }

    static long Ptr(in Value v) => v.Type == Wacs.Core.Types.Defs.ValType.I64 ? v.Data.Int64 : (uint)v.Data.Int32;

    public void Register(HostImports imports)
    {
        Host.Attach(this);
        imports.Add("unkernel", "wasm_driver_vsock_init", (a, r) =>
        {
            Probed = true;
            if (!enabled)
            {
                r[0] = new Value(-VsockProtocol.Enodev);
                return;
            }
            _guestCid = (uint)a[0].Data.Int32;
            _rxMax = (uint)a[1].Data.Int32;
            Host.DeviceReady(_guestCid, _rxMax);
            r[0] = new Value(0);
        });
        imports.Add("unkernel", "wasm_driver_vsock_send", (a, r) =>
        {
            long hdr = Ptr(a[0]), data = Ptr(a[1]);
            int n = a[2].Data.Int32;
            // The length is the kernel's: the header and payload must be in its memory (and the payload no
            // larger than a packet can be) before a buffer of that size is made.
            ReadOnlySpan<byte> head = k.Memory.Span(hdr, VsockProtocol.HeaderSize);
            if (n < 0 || n > VsockProtocol.MaxPacketPayload)
            {
                r[0] = new Value(-VsockProtocol.Einval);
                return;
            }
            ReadOnlySpan<byte> payload = n > 0 ? k.Memory.Span(data, n) : default;
            var pkt = new byte[VsockProtocol.HeaderSize + n];
            head.CopyTo(pkt);
            payload.CopyTo(pkt.AsSpan(VsockProtocol.HeaderSize));
            Host.Receive(pkt);
            r[0] = new Value(0);
        });
        // After a restore the kernel resets every connected socket but those Keep names.
        imports.Add("unkernel", "wasm_driver_vsock_keep", (a, r) =>
            r[0] = new Value(Keep is { } keep && keep.Contains(((uint)a[0].Data.Int32, (uint)a[1].Data.Int32)) ? 1 : 0));
        imports.Add("unkernel", "wasm_driver_vsock_rx_len", (_, r) =>
        {
            lock (_queue) r[0] = new Value(_queue.TryPeek(out byte[]? p) ? p.Length : 0);
        });
        imports.Add("unkernel", "wasm_driver_vsock_recv", (a, r) =>
        {
            long buf = Ptr(a[0]);
            int max = a[1].Data.Int32;
            if (max < 0)
            {
                r[0] = new Value(-VsockProtocol.Einval);
                return;
            }
            byte[]? pkt;
            lock (_queue)
            {
                if (!_queue.TryDequeue(out pkt))
                {
                    r[0] = new Value(0);
                    return;
                }
            }
            if (buf != 0) pkt.AsSpan(0, Math.Min(pkt.Length, max)).CopyTo(k.Memory.Span(buf, Math.Min(pkt.Length, max)));
            r[0] = new Value(pkt.Length);
        });
    }

    uint _guestCid, _rxMax;

    /// <summary>
    /// Connections (guest port, host port) the kernel keeps after a restore;
    /// it resets every other connected socket (wasm_driver_vsock_keep, asked
    /// by kwvsock's park restore notifier). Set before the kernel runs, by a
    /// host component that restores its connections (host file systems,
    /// Kernel.OnRestore); null resets them all.
    /// </summary>
    public HashSet<(uint GuestPort, uint HostPort)>? Keep { get; set; }

    /// <summary>
    /// Saved with the device at the snapshot point (upstream's onSave: the
    /// host file systems' sessions), as the snapshot's <c>vsock.mounts</c>.
    /// </summary>
    public Func<System.Text.Json.Nodes.JsonNode?>? OnSave { get; set; }

    /// <summary>Why the host's end cannot be saved at the snapshot point (a request in flight), or "".</summary>
    public Func<string>? HostBusy { get; set; }

    /// <summary>At the snapshot point: what keeps it from being saved now ("vsock packets", a host's request), or "".</summary>
    public string Blocker()
    {
        lock (_queue)
        {
            if (_queue.Count > 0) return "vsock packets";
        }
        return HostBusy?.Invoke() ?? "";
    }

    /// <summary>The state a snapshot keeps (VsockSnapshot), or null if the kernel had not started the driver.</summary>
    public System.Text.Json.Nodes.JsonObject? SaveState()
    {
        if (!Probed) return null;
        var o = new System.Text.Json.Nodes.JsonObject { ["guestCid"] = _guestCid, ["rxMax"] = _rxMax };
        if (OnSave?.Invoke() is { } mounts) o["mounts"] = mounts;
        return o;
    }

    /// <summary>
    /// A restored snapshot: the kernel does not call init again, so take the
    /// saved values, as init would. The kernel resets every connected socket
    /// that <see cref="Keep"/> does not name, and a packet for an old
    /// connection gets an RST from the host.
    /// </summary>
    public void RestoreState(System.Text.Json.Nodes.JsonObject s)
    {
        Probed = true;
        _guestCid = s["guestCid"] is System.Text.Json.Nodes.JsonValue c && c.TryGetValue(out uint cid) ? cid : VsockProtocol.GuestCid;
        _rxMax = s["rxMax"] is System.Text.Json.Nodes.JsonValue m && m.TryGetValue(out uint max) ? max : 0;
        Host.DeviceReady(_guestCid, _rxMax);
    }

    /// <summary>The kernel exited: drop what is queued, end every connection.</summary>
    public void Close()
    {
        lock (_queue)
        {
            _closed = true;
            _queue.Clear();
        }
        Host.Shutdown("the kernel exited");
    }
}

/// <summary>
/// The host's end of vsock (CID 2): connect to a port the guest listens on,
/// or listen for the guest's connections.
/// </summary>
public sealed class VsockHost
{
    internal readonly object _gate = new();
    readonly Dictionary<(uint Local, uint Remote), VsockConnection> _conns = [];
    readonly Dictionary<uint, VsockListener> _listeners = [];
    readonly Dictionary<uint, List<Action>> _knocks = [];
    readonly Action<string> _log;
    VsockDevice? _device;
    readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    uint _nextPort = VsockProtocol.FirstHostPort;
    string? _down;

    internal VsockHost(Action<string> log) => _log = log;

    /// <summary>The guest's CID (3 until the kernel's driver starts).</summary>
    public ulong GuestCid { get; private set; } = VsockProtocol.GuestCid;

    /// <summary>The credit each connection gives the guest (256 KiB).</summary>
    public uint BufferSize { get; } = 256 * 1024;

    /// <summary>Payload per packet to the guest.</summary>
    public int MaxPayload { get; private set; } = 16384;

    /// <summary>Counters.</summary>
    public VsockStats Stats { get; } = new();

    /// <summary>Completes once the kernel's vsock driver has started.</summary>
    public Task Ready => _ready.Task;

    internal void Attach(VsockDevice device) => _device = device;

    internal void Log(string msg) => _log(msg);

    internal void DeviceReady(uint guestCid, uint rxMax)
    {
        lock (_gate)
        {
            GuestCid = guestCid;
            if (rxMax > VsockProtocol.HeaderSize) MaxPayload = (int)Math.Min(rxMax - VsockProtocol.HeaderSize, 65536);
        }
        _ready.TrySetResult();
    }

    internal void SendPacket(byte[] pkt)
    {
        if (_down is null) _device?.Deliver(pkt);
    }

    internal void Forget(VsockConnection c)
    {
        if (_conns.TryGetValue(c.Key, out VsockConnection? cur) && cur == c)
        {
            _conns.Remove(c.Key);
            Stats.Open = _conns.Count;
        }
    }

    internal void Unlisten(VsockListener l)
    {
        if (_listeners.TryGetValue(l.Port, out VsockListener? cur) && cur == l) _listeners.Remove(l.Port);
    }

    static void Check(uint port)
    {
        if (port == uint.MaxValue) throw new VsockException("EINVAL", $"vsock port {port}: not a port (0 to 2^32 - 2)");
    }

    /// <summary>Listens on host port <paramref name="port"/> for the guest's connections.</summary>
    public VsockListener Listen(uint port)
    {
        Check(port);
        lock (_gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            if (_listeners.ContainsKey(port)) throw new VsockException("EADDRINUSE", $"vsock port {port} is already listening");
            var l = new VsockListener(this, port);
            _listeners[port] = l;
            return l;
        }
    }

    /// <summary>
    /// Calls <paramref name="onKnock"/> each time a guest program asks to
    /// connect to host port <paramref name="port"/> while no host listener has
    /// it (the request is refused all the same). A guest server knocks on the
    /// port it has just started to listen on (kwtty serve), so a host waiting
    /// to connect can try again at once. Dispose the result to unsubscribe.
    /// The callback runs on the kernel's thread: it must only signal.
    /// </summary>
    public IDisposable OnKnock(uint port, Action onKnock)
    {
        Check(port);
        ArgumentNullException.ThrowIfNull(onKnock);
        lock (_gate)
        {
            if (!_knocks.TryGetValue(port, out List<Action>? list)) _knocks[port] = list = [];
            list.Add(onKnock);
        }
        return new KnockSubscription(this, port, onKnock);
    }

    sealed class KnockSubscription(VsockHost host, uint port, Action onKnock) : IDisposable
    {
        int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (host._gate)
            {
                if (host._knocks.TryGetValue(port, out List<Action>? list) && list.Remove(onKnock) && list.Count == 0) host._knocks.Remove(port);
            }
        }
    }

    /// <summary>
    /// A restore: takes over an established connection a snapshot kept
    /// (vsock.ts adopt(); the host file systems' 9p sessions), with its
    /// credit counters, before the kernel runs.
    /// </summary>
    internal VsockConnection Adopt(VsockConnSnapshot s)
    {
        lock (_gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            var c = new VsockConnection(this, s.LocalPort, s.RemotePort, VsockConnection.State.Established);
            if (_conns.ContainsKey(c.Key)) throw new VsockException("EADDRINUSE", $"vsock connection {s.LocalPort}:{s.RemotePort} exists");
            c.LoadState(s);
            _conns[c.Key] = c;
            Stats.Open = _conns.Count;
            return c;
        }
    }

    /// <summary>
    /// Connects to guest port <paramref name="port"/>. Throws a
    /// <see cref="VsockException"/>: ECONNREFUSED (nothing listens),
    /// ETIMEDOUT, ECONNABORTED (the kernel exited).
    /// </summary>
    public async Task<VsockConnection> ConnectAsync(uint port, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Check(port);
        VsockConnection conn;
        lock (_gate)
        {
            if (_down is not null) throw new VsockException("ECONNABORTED", _down);
            uint local = _nextPort;
            while (_listeners.ContainsKey(local) || _conns.ContainsKey((local, port))) local = local >= 0xfffffffe ? VsockProtocol.FirstHostPort : local + 1;
            _nextPort = local >= 0xfffffffe ? VsockProtocol.FirstHostPort : local + 1;
            conn = new VsockConnection(this, local, port, VsockConnection.State.Connecting);
            _conns[conn.Key] = conn;
            Stats.Open = _conns.Count;
            SendPacket(VsockProtocol.Encode(conn.Header(VsockProtocol.OpRequest), default));
        }
        TimeSpan t = timeout ?? TimeSpan.FromSeconds(10);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(t);
        try
        {
            await conn.Established.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            conn.Reset();
            if (cancellationToken.IsCancellationRequested) throw;
            throw new VsockException("ETIMEDOUT", $"vsock connect to port {port}: no answer from the guest in {(long)t.TotalMilliseconds} ms");
        }
        catch (VsockException e) when (e.Code == "ECONNREFUSED")
        {
            Interlocked.Increment(ref Stats.Refused);
            throw;
        }
        Interlocked.Increment(ref Stats.Connected);
        return conn;
    }

    void Refuse(in VsockProtocol.Header h)
    {
        if (h.Op == VsockProtocol.OpRst) return;
        SendPacket(VsockProtocol.Encode(new VsockProtocol.Header(VsockProtocol.HostCid, h.SrcCid, h.DstPort, h.SrcPort, 0, h.Type, VsockProtocol.OpRst, 0, 0, 0), default));
    }

    /// <summary>A packet from the guest (on the kernel's thread).</summary>
    internal void Receive(byte[] pkt)
    {
        lock (_gate)
        {
            if (_down is not null || pkt.Length < VsockProtocol.HeaderSize) return;
            VsockProtocol.Header h = VsockProtocol.Decode(pkt);
            if (h.DstCid != VsockProtocol.HostCid || h.Len != pkt.Length - VsockProtocol.HeaderSize)
            {
                Stats.Violations++;
                return;
            }
            if (h.Type != VsockProtocol.TypeStream)
            {
                Stats.Violations++;
                Refuse(h);
                return;
            }
            if (_conns.TryGetValue((h.DstPort, h.SrcPort), out VsockConnection? conn))
            {
                if (h.Op == VsockProtocol.OpRequest) conn.Reset();
                else conn.Receive(h, pkt);
                return;
            }
            if (h.Op != VsockProtocol.OpRequest)
            {
                Refuse(h);
                return;
            }
            if (!_listeners.TryGetValue(h.DstPort, out VsockListener? l) || l.Full)
            {
                Stats.Refused++;
                Refuse(h);
                if (l is null && _knocks.TryGetValue(h.DstPort, out List<Action>? knocks))
                {
                    foreach (Action knock in knocks.ToArray())
                    {
                        try
                        {
                            knock();
                        }
                        catch (Exception e) when (e is not OutOfMemoryException)
                        {
                            _log($"[vsock] knock handler on port {h.DstPort} threw: {e.Message}");
                        }
                    }
                }
                return;
            }
            var c = new VsockConnection(this, h.DstPort, h.SrcPort, VsockConnection.State.Established) { PeerPid = h.Flags };
            _conns[c.Key] = c;
            Stats.Open = _conns.Count;
            Stats.Accepted++;
            c.Receive(h with { Op = VsockProtocol.OpCreditUpdate }, pkt);
            SendPacket(VsockProtocol.Encode(c.Header(VsockProtocol.OpResponse), default));
            l.Offer(c);
        }
    }

    /// <summary>The kernel exited: every connection ends (ECONNABORTED), listeners stop.</summary>
    internal void Shutdown(string reason)
    {
        lock (_gate)
        {
            if (_down is not null) return;
            _down = reason;
            foreach (VsockConnection c in _conns.Values.ToArray()) c.Abort(reason);
            _conns.Clear();
            Stats.Open = 0;
            foreach (VsockListener l in _listeners.Values.ToArray()) l.Close();
        }
        _ready.TrySetException(new VsockException("ECONNABORTED", reason));
    }
}

/// <summary>A listening host port: <see cref="AcceptAsync"/> yields the guest's connections.</summary>
public sealed class VsockListener : IDisposable
{
    readonly VsockHost _host;
    readonly Queue<VsockConnection> _queue = new();
    readonly Queue<TaskCompletionSource<VsockConnection?>> _waiters = new();
    bool _closed;

    internal VsockListener(VsockHost host, uint port)
    {
        _host = host;
        Port = port;
    }

    /// <summary>The host port.</summary>
    public uint Port { get; }

    internal bool Full => _waiters.Count == 0 && _queue.Count >= VsockProtocol.Backlog;

    internal void Offer(VsockConnection c)
    {
        if (_waiters.TryDequeue(out TaskCompletionSource<VsockConnection?>? w)) w.TrySetResult(c);
        else _queue.Enqueue(c);
    }

    /// <summary>The next connection, or null once the listener (or the kernel) is closed.</summary>
    public Task<VsockConnection?> AcceptAsync()
    {
        lock (_host._gate)
        {
            if (_queue.TryDequeue(out VsockConnection? c)) return Task.FromResult<VsockConnection?>(c);
            if (_closed) return Task.FromResult<VsockConnection?>(null);
            var w = new TaskCompletionSource<VsockConnection?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(w);
            return w.Task;
        }
    }

    /// <summary>Stops listening; queued connections are reset.</summary>
    public void Close()
    {
        lock (_host._gate)
        {
            if (_closed) return;
            _closed = true;
            _host.Unlisten(this);
            foreach (VsockConnection c in _queue) c.Reset();
            _queue.Clear();
            while (_waiters.TryDequeue(out TaskCompletionSource<VsockConnection?>? w)) w.TrySetResult(null);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => Close();
}

/// <summary>
/// One vsock stream. Reads take what the guest sent (0 at its end of
/// stream); writes complete once their bytes are sent, as the guest's credit
/// allows. <see cref="ShutdownWrite"/> is the half-close; <see cref="Close"/>
/// ends both directions in order; <see cref="Reset"/> aborts.
/// </summary>
public sealed class VsockConnection : IDisposable
{
    internal enum State { Connecting, Established, Closing, Closed }

    sealed class TxItem(byte[] data, TaskCompletionSource done)
    {
        public readonly byte[] Data = data;
        public int At;
        public readonly TaskCompletionSource Done = done;
    }

    readonly VsockHost _host;
    readonly object _gate;
    internal State _state;
    readonly TaskCompletionSource _established = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Receiving.
    readonly Queue<ArraySegment<byte>> _rx = new(); // payloads, in the packets they came in
    int _rxHeadAt;
    long _rxBytes;
    uint _rxCnt, _fwdCnt, _sentFwd;
    TaskCompletionSource? _readWaiter;
    bool _readDone, _readCancelled, _peerShutSend;
    // Sending.
    uint _peerBufAlloc, _peerFwdCnt, _txCnt;
    readonly Queue<TxItem> _tx = new();
    long _txQueued; // bytes in _tx not sent yet
    bool _peerShutRcv, _closeWanted, _creditAsked;
    uint _shutSent;
    Timer? _creditTimer, _closeTimer;
    VsockException? _resetErr;

    internal VsockConnection(VsockHost host, uint localPort, uint remotePort, State state)
    {
        _host = host;
        _gate = host._gate;
        LocalPort = localPort;
        RemotePort = remotePort;
        _state = state;
    }

    /// <summary>The host's port.</summary>
    public uint LocalPort { get; }

    /// <summary>The guest's port.</summary>
    public uint RemotePort { get; }

    /// <summary>
    /// For a connection the guest opened: the process that opened it, as the guest kernel stamps
    /// the request (its tgid in the initial pid namespace; kwvsock-stamp-the-connecting-process.patch).
    /// 0 when unknown: a connection the host opened, or a kernel without the stamp.
    /// </summary>
    public uint PeerPid { get; internal init; }

    /// <summary>Completes once the connection is gone: true after an orderly close, false after a reset.</summary>
    public Task<bool> Closed => _closed.Task;

    internal Task Established => _established.Task;

    internal (uint, uint) Key => (LocalPort, RemotePort);

    internal VsockProtocol.Header Header(ushort op, uint flags = 0)
    {
        _sentFwd = _fwdCnt;
        return new(VsockProtocol.HostCid, _host.GuestCid, LocalPort, RemotePort, 0, VsockProtocol.TypeStream, op, flags, _host.BufferSize, _fwdCnt);
    }

    void Send(ushort op, uint flags = 0, ReadOnlySpan<byte> payload = default) =>
        _host.SendPacket(VsockProtocol.Encode(Header(op, flags), payload));

    /// <summary>A packet from the guest on this connection (under the lock).</summary>
    internal void Receive(in VsockProtocol.Header h, byte[] pkt)
    {
        long before = Credit();
        _peerBufAlloc = h.BufAlloc;
        _peerFwdCnt = h.FwdCnt;
        switch (h.Op)
        {
            case VsockProtocol.OpResponse:
                if (_state == State.Connecting)
                {
                    _state = State.Established;
                    _established.TrySetResult();
                }
                else Violation("an unexpected RESPONSE");
                break;
            case VsockProtocol.OpRw:
                if (h.Len > 0) Data(new ArraySegment<byte>(pkt, VsockProtocol.HeaderSize, (int)h.Len));
                break;
            case VsockProtocol.OpShutdown:
                if ((h.Flags & VsockProtocol.ShutdownSend) != 0)
                {
                    _peerShutSend = true;
                    Pump();
                }
                if ((h.Flags & VsockProtocol.ShutdownRcv) != 0 && !_peerShutRcv)
                {
                    _peerShutRcv = true;
                    FailWrites(new VsockException("EPIPE", "the guest shut down its receiving side"));
                }
                // Both sides of the guest are shut: answer with RST, as Linux does.
                if (_peerShutSend && _peerShutRcv)
                {
                    Send(VsockProtocol.OpRst);
                    End(false);
                }
                break;
            case VsockProtocol.OpRst:
                if (_state == State.Connecting)
                {
                    _established.TrySetException(new VsockException("ECONNREFUSED", $"vsock connect to port {RemotePort}: refused by the guest"));
                    End(true, true);
                }
                else End(!(_peerShutSend && (_shutSent & VsockProtocol.ShutdownSend) != 0 || _state == State.Closing), true);
                return;
            case VsockProtocol.OpCreditRequest:
                Send(VsockProtocol.OpCreditUpdate);
                break;
            case VsockProtocol.OpCreditUpdate:
                break;
            default:
                Violation($"op {h.Op}");
                return;
        }
        // Every packet carries the guest's credit. Ask again only once it grew
        // (an unchanged answer to CREDIT_REQUEST must not start a ping-pong).
        if (Credit() > before) StallDone();
        Flush();
    }

    /// <summary>Bytes the guest can take now.</summary>
    long Credit() => (long)_peerBufAlloc - unchecked(_txCnt - _peerFwdCnt);

    void StallDone()
    {
        _creditAsked = false;
        _creditTimer?.Dispose();
        _creditTimer = null;
    }

    void Violation(string what)
    {
        _host.Stats.Violations++;
        _host.Log($"[vsock] port {LocalPort}<-{RemotePort}: {what}; resetting");
        ResetLocked();
    }

    void Data(ArraySegment<byte> bytes)
    {
        if (_state is not (State.Established or State.Closing)) return;
        if (_rxBytes + bytes.Count > _host.BufferSize)
        {
            Violation($"{bytes.Count} bytes beyond the credit given");
            return;
        }
        _rxCnt = unchecked(_rxCnt + (uint)bytes.Count);
        _host.Stats.BytesIn += bytes.Count;
        if (_readCancelled || _readDone)
        {
            Consume(bytes.Count);
            return;
        }
        _rx.Enqueue(bytes);
        _rxBytes += bytes.Count;
        Pump();
    }

    /// <summary>Wakes a waiting reader; ends the stream when the guest sends no more.</summary>
    void Pump()
    {
        if (_readDone) return;
        if (_rx.Count == 0 && (_peerShutSend || _state == State.Closed))
        {
            _readDone = true;
            MaybeFinish();
        }
        TaskCompletionSource? w = _readWaiter;
        _readWaiter = null;
        w?.TrySetResult();
    }

    /// <summary>The reader took <paramref name="n"/> bytes: more credit for the guest, told when its view runs low.</summary>
    void Consume(int n)
    {
        _fwdCnt = unchecked(_fwdCnt + (uint)n);
        if (_state != State.Established) return;
        // The guest's window is the smaller of our buffer and its own (see vsock.ts, 2026-11-14).
        long buf = Math.Min(_host.BufferSize, _peerBufAlloc == 0 ? _host.BufferSize : _peerBufAlloc);
        long peerFree = buf - unchecked(_rxCnt - _sentFwd);
        if (peerFree < buf / 2 && _fwdCnt != _sentFwd) Send(VsockProtocol.OpCreditUpdate);
    }

    /// <summary>
    /// Reads what the guest sent into <paramref name="buffer"/>: the count, or
    /// 0 once the guest shut down its sending side (or the connection closed).
    /// Throws a <see cref="VsockException"/> after a reset.
    /// </summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (;;)
        {
            Task wait;
            lock (_gate)
            {
                if (_rx.Count > 0)
                {
                    int n = 0;
                    Span<byte> dst = buffer.Span;
                    while (n < dst.Length && _rx.TryPeek(out ArraySegment<byte> chunk))
                    {
                        int take = Math.Min(chunk.Count - _rxHeadAt, dst.Length - n);
                        chunk.AsSpan(_rxHeadAt, take).CopyTo(dst[n..]);
                        n += take;
                        _rxHeadAt += take;
                        if (_rxHeadAt == chunk.Count)
                        {
                            _rx.Dequeue();
                            _rxHeadAt = 0;
                        }
                    }
                    _rxBytes -= n;
                    Consume(n);
                    if (_rx.Count == 0 && (_peerShutSend || _state == State.Closed)) Pump();
                    return n;
                }
                if (_resetErr is not null && !_peerShutSend) throw _resetErr;
                if (_readDone || _peerShutSend || _state == State.Closed)
                {
                    Pump();
                    return 0;
                }
                if (buffer.Length == 0) return 0;
                _readWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _readWaiter.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Bytes written and not yet sent (waiting for the guest's credit); at most <see cref="VsockProtocol.MaxQueuedBytes"/>.</summary>
    internal long QueuedBytes
    {
        get
        {
            lock (_gate) return _txQueued;
        }
    }

    /// <summary>
    /// Host writers that queue a lot at once (a program's stdin) wait for their earlier writes once this much
    /// is queued, rather than reach <see cref="VsockProtocol.MaxQueuedBytes"/>.
    /// </summary>
    internal const long PaceBytes = 8L * 1024 * 1024;

    /// <summary>Sends <paramref name="data"/>; completes once all of it is sent (the guest's credit permitting).</summary>
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        Task done = Write(data.IsEmpty ? [] : data.ToArray());
        return cancellationToken.CanBeCanceled && !done.IsCompleted ? done.WaitAsync(cancellationToken) : done;
    }

    /// <summary><see cref="WriteAsync"/> of a buffer the caller hands over (no copy is taken).</summary>
    internal Task Write(byte[] data)
    {
        lock (_gate)
        {
            if (_resetErr is not null) return Task.FromException(_resetErr);
            if (_peerShutRcv) return Task.FromException(new VsockException("EPIPE", "the guest shut down its receiving side"));
            if (_state == State.Closed || (_shutSent & VsockProtocol.ShutdownSend) != 0 || _closeWanted)
                return Task.FromException(new VsockException("EPIPE", "the connection is closed"));
            if (data.Length == 0) return Task.CompletedTask;
            // A guest that never reads must not make the host hold its answers without bound. One write
            // into an empty queue is the caller's own buffer, whatever its size; more beyond the cap reset.
            if (_txQueued > 0 && _txQueued + data.Length > VsockProtocol.MaxQueuedBytes)
            {
                _host.Log($"[vsock] port {LocalPort}<-{RemotePort}: more than {VsockProtocol.MaxQueuedBytes} bytes queued for a guest that does not read; resetting");
                ResetLocked();
                return Task.FromException(_resetErr ?? new VsockException("ECONNRESET", "the connection was reset"));
            }
            var item = new TxItem(data, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _tx.Enqueue(item);
            _txQueued += data.Length;
            Flush();
            return item.Done.Task;
        }
    }

    /// <summary>Sends what the guest's credit allows (under the lock).</summary>
    void Flush()
    {
        if (_state != State.Established) return;
        while (_tx.TryPeek(out TxItem? item))
        {
            long credit = Credit();
            if (credit <= 0)
            {
                // Linux sends an update by itself as its reader frees space; ask
                // once, and again every CREDIT_RETRY_MS while still stalled.
                if (!_creditAsked)
                {
                    _creditAsked = true;
                    Send(VsockProtocol.OpCreditRequest);
                    _creditTimer = new Timer(_ =>
                    {
                        lock (_gate)
                        {
                            _creditAsked = false;
                            _creditTimer?.Dispose();
                            _creditTimer = null;
                            Flush();
                        }
                    }, null, VsockProtocol.CreditRetryMs, Timeout.Infinite);
                }
                return;
            }
            int n = (int)Math.Min(Math.Min(credit, _host.MaxPayload), item.Data.Length - item.At);
            Send(VsockProtocol.OpRw, 0, item.Data.AsSpan(item.At, n));
            _txCnt = unchecked(_txCnt + (uint)n);
            _host.Stats.BytesOut += n;
            _txQueued -= n;
            item.At += n;
            if (item.At == item.Data.Length)
            {
                _tx.Dequeue();
                item.Done.TrySetResult();
            }
        }
        if (_closeWanted) ShutdownLocked(VsockProtocol.ShutdownRcv | VsockProtocol.ShutdownSend);
    }

    void FailWrites(VsockException e)
    {
        while (_tx.TryDequeue(out TxItem? t)) t.Done.TrySetException(e);
        _txQueued = 0;
    }

    /// <summary>Half-close: the guest reads end of file once what was written is out.</summary>
    public void ShutdownWrite()
    {
        lock (_gate) ShutdownLocked(VsockProtocol.ShutdownSend);
    }

    /// <summary>Stops reading: what the guest sends from now on is dropped, and the guest is told.</summary>
    public void ShutdownRead()
    {
        lock (_gate)
        {
            _readCancelled = true;
            _readDone = true;
            Consume((int)_rxBytes);
            _rx.Clear();
            _rxHeadAt = 0;
            _rxBytes = 0;
            ShutdownLocked(VsockProtocol.ShutdownRcv);
        }
    }

    void ShutdownLocked(uint flags)
    {
        if (_state == State.Closed) return;
        if (_state == State.Connecting)
        {
            ResetLocked();
            return;
        }
        if ((flags & VsockProtocol.ShutdownSend) != 0 && _tx.Count > 0)
        {
            _closeWanted = true; // Flush() comes back here
            return;
        }
        uint add = flags & ~_shutSent;
        if (add == 0) return;
        _shutSent |= add;
        Send(VsockProtocol.OpShutdown, _shutSent);
        MaybeFinish();
    }

    /// <summary>Both directions done: shut both down, and wait (a while) for the guest's RST.</summary>
    void MaybeFinish()
    {
        if (_state != State.Established) return;
        bool sending = (_shutSent & VsockProtocol.ShutdownSend) == 0 && !_peerShutRcv;
        if (sending || !_readDone) return;
        if (_shutSent != (VsockProtocol.ShutdownRcv | VsockProtocol.ShutdownSend))
        {
            _shutSent = VsockProtocol.ShutdownRcv | VsockProtocol.ShutdownSend;
            Send(VsockProtocol.OpShutdown, _shutSent);
        }
        _state = State.Closing;
        _closeTimer = new Timer(_ =>
        {
            lock (_gate)
                if (_state == State.Closing) ResetLocked();
        }, null, VsockProtocol.CloseTimeoutMs, Timeout.Infinite);
    }

    /// <summary>Ends the connection in order: stops reading, sends what was written, then shuts both sides down.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_state == State.Closed) return;
            if (!_readDone)
            {
                _readDone = true;
                _readCancelled = true;
                Consume((int)_rxBytes);
                _rx.Clear();
                _rxHeadAt = 0;
                _rxBytes = 0;
                Pump();
            }
            _closeWanted = true;
            Flush();
            if (_tx.Count == 0) ShutdownLocked(VsockProtocol.ShutdownRcv | VsockProtocol.ShutdownSend);
        }
    }

    /// <summary>Aborts the connection (RST).</summary>
    public void Reset()
    {
        lock (_gate) ResetLocked();
    }

    void ResetLocked()
    {
        if (_state == State.Closed) return;
        Send(VsockProtocol.OpRst);
        if (_state == State.Connecting) _established.TrySetException(new VsockException("ECONNABORTED", "connect aborted"));
        End(true);
    }

    /// <summary>At the snapshot point: its ports and credit counters (vsock.ts saveState()), or why it cannot be saved.</summary>
    internal string? SaveState(out VsockConnSnapshot? saved)
    {
        lock (_gate)
        {
            saved = null;
            if (_state != State.Established) return $"the connection is {_state.ToString().ToLowerInvariant()}";
            if (_rx.Count > 0 || _tx.Count > 0) return "data on the way";
            if (_shutSent != 0 || _peerShutSend || _peerShutRcv || _closeWanted) return "a shutdown on the way";
            saved = new VsockConnSnapshot(LocalPort, RemotePort, _rxCnt, _fwdCnt, _sentFwd, _peerBufAlloc, _peerFwdCnt, _txCnt);
            return null;
        }
    }

    /// <summary>A restore: take the saved counters (the connection is established, nothing on the way).</summary>
    internal void LoadState(VsockConnSnapshot s)
    {
        _rxCnt = s.RxCnt;
        _fwdCnt = s.FwdCnt;
        _sentFwd = s.SentFwd;
        _peerBufAlloc = s.PeerBufAlloc;
        _peerFwdCnt = s.PeerFwdCnt;
        _txCnt = s.TxCnt;
        _established.TrySetResult();
    }

    internal void Abort(string reason)
    {
        if (_state == State.Closed) return;
        var e = new VsockException("ECONNABORTED", reason);
        if (_state == State.Connecting) _established.TrySetException(e);
        End(true, true, e);
    }

    /// <summary>The connection is gone: as a reset (data not read yet is still delivered first), or after an orderly close.</summary>
    void End(bool reset, bool byPeer = false, VsockException? err = null)
    {
        if (_state == State.Closed) return;
        bool wasEstablished = _state != State.Connecting;
        _state = State.Closed;
        _closeTimer?.Dispose();
        _closeTimer = null;
        StallDone();
        _host.Forget(this);
        if (reset && wasEstablished) _host.Stats.Resets++;
        if (reset) _resetErr = err ?? new VsockException("ECONNRESET", byPeer ? "the guest reset the connection" : "the connection was reset");
        FailWrites(_resetErr ?? new VsockException("EPIPE", "the connection is closed"));
        if (!_peerShutSend && !reset) _peerShutSend = true; // an orderly end: EOF after the data
        if (reset && !byPeer)
        {
            _rx.Clear();
            _rxHeadAt = 0;
            _rxBytes = 0;
        }
        TaskCompletionSource? w = _readWaiter;
        _readWaiter = null;
        w?.TrySetResult();
        _established.TrySetException(_resetErr ?? new VsockException("ECONNABORTED", "the connection closed"));
        _closed.TrySetResult(!reset);
    }

    /// <summary>A <see cref="Stream"/> over this connection; disposing it closes the connection.</summary>
    public Stream AsStream() => new VsockStream(this);

    /// <inheritdoc/>
    public void Dispose() => Close();

    sealed class VsockStream(VsockConnection c) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => c.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => c.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => c.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => c.WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => new(c.WriteAsync(buffer, cancellationToken));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => c.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) c.Close();
            base.Dispose(disposing);
        }
    }
}
