// Port of js/core/9p.ts: a 9P2000.L file server on vsock, serving
// Computerwelt IFileSystems to the guest.
//
// The guest's kw9p (guest/src/kw9p.c) connects to host CID 2, port 564,
// and mounts 9p with trans=fd on that socket and `aname=NAME`, so the
// kernel's 9p client talks to this server directly. One server listens per
// kernel; each mount is its own export, with an attach name Add() makes up,
// and its own connection: the first connection that attaches to an export
// owns it, and any other gets EBUSY.
//
// Any guest program may connect to port 564, not only root's kw9p, so the
// attach name is the export's only credential until it is attached: Add()
// makes it unguessable (fsN-<128 random bits>, where upstream has fsN), and
// an export stays bound to its first connection after that connection ends,
// so the name (which /proc/mounts shows once it is mounted) never opens it
// again. A program that won the race to attach would make root's mount fail
// with EBUSY, which removes the export (MountTable); the name is visible to
// such a program only in kw9p's argv, for the moment between kw9p's start and
// its mount(2), as no other channel to the guest's kw9p exists. Fids per
// session (P9.MaxFids) and connections waiting to attach (P9.MaxUnattached,
// P9.AttachTimeout) are capped.
//
// As 9p.ts:
// - a request that does not finish within the export's timeout (30 s by
//   default) is answered ETIMEDOUT and logged; what it returns later is
//   dropped. Tflush always goes through: a queued request is dropped, a
//   running one is answered Rflush at once and its late reply dropped.
// - names are UTF-8: one that is not is answered EILSEQ.
// - a fid holds the path it was walked to. Once the guest removes a fid's
//   path or a directory above it (unlink, rmdir, rename over it), the fid is
//   marked and its path operations answer ESTALE, so the guest cannot make
//   the removed name a symlink and reach through the kept fid.
// - a read-only export answers every change with EROFS, whatever flags the
//   guest mounted it with.
//
// Where it differs (deviations, each for a reason):
// - Requests of one connection run one at a time, in arrival order, where
//   9p.ts runs up to 16 at once behind a path gate (removes and renames
//   alone). An IFileSystem is in-process and answers at once, so running
//   them together buys nothing, and in order is the path gate's guarantee
//   for every request rather than for the path operations alone. Up to 32
//   wait parsed; beyond that the connection stops reading, so vsock credit
//   stops the guest's sends, as there.
// - Fids are found by path only: an IFileSystem has no inode numbers, so
//   9p.ts's second lookup by directory identity (Fid.ids) has nothing to
//   key on, and a rename that replaces a name is always a replacement.
// - Timeouts are checked once a second rather than by a timer per request.
using System.Diagnostics;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.NineP;

/// <summary>An export's counters, updated as the guest asks.</summary>
internal sealed class P9Stats
{
    public long Requests, Errors, BytesRead, BytesWritten;

    /// <summary>Requests answered by message type, and the time from their arrival to their answer (Stopwatch ticks).</summary>
    public readonly long[] Answered = new long[256], Ticks = new long[256], HandlerTicks = new long[256];
}

/// <summary>A file system the server offers under a made-up attach name (9p.ts Export).</summary>
internal sealed class P9Export(P9Server server, string name, P9Backend backend, bool readOnly, TimeSpan timeout)
{
    public string Name { get; } = name;
    public P9Backend Backend { get; } = backend;
    public bool ReadOnly { get; } = readOnly;
    public TimeSpan Timeout { get; } = timeout;
    public P9Stats Stats { get; } = new();

    /// <summary>The uid and gid every file shows (an IFileSystem has no owners): 1000, or 0 for the guest's root.</summary>
    public uint Owner { get; init; } = P9.DefaultOwner;

    /// <summary>Only these paths (and below) show as <see cref="Owner"/>, the rest as root's; null: all of them.</summary>
    public IReadOnlyList<string>? OwnerPaths { get; init; }

    /// <summary>The owner <paramref name="path"/> shows.</summary>
    public uint OwnerOf(string path)
    {
        if (OwnerPaths is not { } paths) return Owner;
        foreach (string p in paths) if (P9.Under(path, p)) return Owner;
        return 0;
    }
    public P9Server Server { get; } = server;

    /// <summary>
    /// The connection that attached first; it stays bound after it ends, so the export is never attached again.
    /// Deliberately: once mounted, its name is in the guest's /proc/mounts (source kw9p:NAME), readable by any
    /// guest user, so letting a later connection attach would hand an unmounted export to whoever asks first.
    /// </summary>
    internal P9Connection? Conn;

    public bool Connected { get; private set; }
    public bool Removed { get; private set; }

    /// <summary>Its guest connection attached (true) or ended (false).</summary>
    public Action<bool>? OnConnection;

    /// <summary>What the guest changed through it.</summary>
    public Action<MountChangeKind, string, string?>? OnChange;

    /// <summary>
    /// When set, the one process whose connection may attach: the kw9p the host started (its pid,
    /// as the guest's kwtty reported it). The guest kernel stamps each connection with the process
    /// that opened it, so another process that read the attach name from kw9p's command line (any
    /// guest user can, in /proc) is refused. Null for an export restored with its connection.
    /// </summary>
    internal TaskCompletionSource<uint>? Attacher { get; set; }

    /// <summary>How long an attach waits for the host to learn the pid it expects.</summary>
    internal static readonly TimeSpan AttacherWait = TimeSpan.FromSeconds(30);

    /// <summary>The first attach: binds <paramref name="c"/> to the export, unless another connection was bound first or it was removed.</summary>
    internal bool TryOpen(P9Connection c)
    {
        lock (this)
        {
            if (Removed || Conn is not null) return false;
            Conn = c;
        }
        Opened(c, true);
        return true;
    }

    internal void Opened(P9Connection c, bool open)
    {
        lock (this)
        {
            if (open) Conn = c;
            else if (Conn != c || !Connected) return;
            Connected = open;
        }
        try
        {
            OnConnection?.Invoke(open);
        }
        catch (Exception e)
        {
            Server.Log($"[9p] {Name}: OnConnection threw: {e.Message}");
        }
    }

    internal void Changed(MountChangeKind kind, string path, string? to = null)
    {
        Action<MountChangeKind, string, string?>? h = OnChange;
        if (h is null) return;
        try
        {
            h(kind, path, to);
        }
        catch (Exception e)
        {
            Server.Log($"[9p] {Name}: a change handler threw: {e.Message}");
        }
    }

    /// <summary>Drop it: its connection is reset.</summary>
    public void Remove()
    {
        P9Connection? c;
        lock (this)
        {
            if (Removed) return;
            Removed = true;
            c = Connected ? Conn : null;
        }
        OnConnection = null;
        Server.Forget(this);
        c?.Reset();
    }

    /// <summary>At the snapshot point: why it cannot be saved now (not attached, a request in flight), or null.</summary>
    public string? Busy() => Removed || !Connected || Conn is null ? "not attached" : Conn.Busy();

    /// <summary>At the snapshot point (<see cref="Busy"/> was null): its session and connection (9p.ts saveExport()).</summary>
    public P9ExportSnapshot Save()
    {
        P9Connection c = Conn ?? throw new InvalidOperationException($"9p: {Name} is not attached");
        return new(Name, c.SaveConnection(), c.MSize, c.Session?.Save() ?? []);
    }
}

/// <summary>The 9p server of one kernel: listens on vsock port 564 (9p.ts serve9p()).</summary>
internal sealed class P9Server
{
    readonly Action<string> _log;
    readonly HostWork _work;
    readonly VsockListener _listener;
    readonly Dictionary<string, P9Export> _exports = new(StringComparer.Ordinal);
    readonly HashSet<P9Connection> _conns = [];
    readonly LinkedList<P9Connection> _unattached = new(); // under _conns, oldest first
    bool _closed;

    /// <summary>
    /// Listens on port 564. Throws a <see cref="VsockException"/> EADDRINUSE if the port is taken.
    /// Its connections, and so the exports' calls, are counted in <paramref name="work"/>.
    /// </summary>
    public P9Server(VsockHost vsock, Action<string> log, HostWork? work = null)
    {
        _log = log;
        _work = work ?? new HostWork();
        _listener = vsock.Listen(P9.Port);
        _ = AcceptLoop();
    }

    /// <summary>The number the next export's name gets (fs1, fs2, ...).</summary>
    public int Next { get; set; } = 1;

    internal void Log(string msg) => _log(msg);

    async Task AcceptLoop()
    {
        for (;;)
        {
            VsockConnection? conn = await _listener.AcceptAsync().ConfigureAwait(false);
            if (conn is null) return;
            var c = new P9Connection(this, conn);
            P9Connection? evicted = null;
            lock (_conns)
            {
                if (_closed)
                {
                    conn.Reset();
                    continue;
                }
                _conns.Add(c);
                if (_unattached.Count >= P9.MaxUnattached)
                {
                    // The oldest, but never a kw9p the host started and is waiting for (any guest
                    // user can open connections, and evicting that one would fail the mount).
                    LinkedListNode<P9Connection>? victim = _unattached.First;
                    while (victim is not null && IsExpected(victim.Value.PeerPid)) victim = victim.Next;
                    victim ??= _unattached.First!;
                    evicted = victim.Value;
                    _unattached.Remove(victim);
                    evicted.Pending = null;
                }
                c.Pending = _unattached.AddLast(c);
            }
            if (evicted is not null)
            {
                _log($"[9p] more than {P9.MaxUnattached} connections waiting to attach; resetting the oldest");
                evicted.Reset();
            }
            _ = Task.Delay(P9.AttachTimeout).ContinueWith(_ =>
            {
                bool waiting;
                lock (_conns) waiting = c.Pending is not null;
                if (waiting)
                {
                    _log($"[9p] a connection did not attach within {P9.AttachTimeout.TotalSeconds} s; resetting it");
                    c.Reset();
                }
            }, TaskScheduler.Default);
            if (!_work.TryRun(c.RunAsync, out Task done)) c.Reset();
            _ = done.ContinueWith(_ =>
            {
                lock (_conns)
                {
                    _conns.Remove(c);
                    Attached(c);
                }
            }, TaskScheduler.Default);
        }
    }

    /// <summary>Whether <paramref name="pid"/> is a kw9p the host started for an export it is mounting.</summary>
    bool IsExpected(uint pid)
    {
        if (pid == 0) return false;
        lock (_exports)
            foreach (P9Export e in _exports.Values)
                if (e.Attacher is { Task: { IsCompletedSuccessfully: true } t } && t.Result == pid && !e.Connected) return true;
        return false;
    }

    /// <summary>Connections accepted that have not attached yet.</summary>
    internal int Unattached
    {
        get
        {
            lock (_conns) return _unattached.Count;
        }
    }

    /// <summary><paramref name="c"/> attached (or ended): it no longer counts as waiting.</summary>
    internal void Attached(P9Connection c)
    {
        lock (_conns)
        {
            if (c.Pending is { } n)
            {
                _unattached.Remove(n);
                c.Pending = null;
            }
        }
    }

    /// <summary>
    /// A new export's attach name: fsN, as upstream names them, then 128 random bits, since the name is
    /// all that tells root's kw9p from any other guest program connecting to port 564 first.
    /// </summary>
    static string NewName(int n) =>
        $"fs{n.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{System.Security.Cryptography.RandomNumberGenerator.GetHexString(32, lowercase: true)}";

    /// <summary>The N of a name fsN or fsN-..., or 0.</summary>
    static int Number(string name)
    {
        if (!name.StartsWith("fs", StringComparison.Ordinal)) return 0;
        int dash = name.IndexOf('-', StringComparison.Ordinal);
        ReadOnlySpan<char> digits = dash < 0 ? name.AsSpan(2) : name.AsSpan(2, dash - 2);
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int n) && n < int.MaxValue ? n : 0;
    }

    /// <summary>
    /// A restore, before the kernel runs: serve <paramref name="fs"/> under the saved name on
    /// <paramref name="conn"/> (the connection <see cref="VsockHost.Adopt"/> took over), with the
    /// saved session (9p.ts restoreExport()).
    /// </summary>
    public async Task<P9Export> RestoreExportAsync(IFileSystem fs, bool readOnly, TimeSpan timeout, P9ExportSnapshot saved, VsockConnection conn, uint owner = P9.DefaultOwner, IReadOnlyList<string>? ownerPaths = null)
    {
        P9Export e;
        lock (_exports)
        {
            if (_closed) throw new MountException("ECONNABORTED", "the 9p server is closed");
            if (_exports.ContainsKey(saved.Name)) throw new MountException("EEXIST", $"export {saved.Name} exists");
            e = new P9Export(this, saved.Name, new P9Backend(fs, m => _log("[9p] " + m)), readOnly, timeout) { Owner = owner, OwnerPaths = ownerPaths };
            _exports.Add(e.Name, e);
            Next = Math.Max(Next, Number(saved.Name) + 1);
        }
        var session = new P9Session(e, Math.Max(4096, Math.Min(saved.MSize, P9.MSize)));
        await session.RestoreAsync(saved.Fids).ConfigureAwait(false);
        var c = new P9Connection(this, conn, session);
        lock (_conns) _conns.Add(c);
        e.Opened(c, true);
        c.StartSweeper();
        if (!_work.TryRun(c.RunAsync, out Task done))
        {
            c.Reset();
            throw new MountException("ECONNABORTED", "the kernel was disposed");
        }
        _ = done.ContinueWith(_ =>
        {
            lock (_conns) _conns.Remove(c);
        }, TaskScheduler.Default);
        return e;
    }

    /// <summary>Serves <paramref name="fs"/> (EROFS for every change with <paramref name="readOnly"/>; requests time out after <paramref name="timeout"/>, zero for never).</summary>
    public P9Export Add(IFileSystem fs, bool readOnly, TimeSpan timeout, uint owner = P9.DefaultOwner, IReadOnlyList<string>? ownerPaths = null)
    {
        lock (_exports)
        {
            if (_closed) throw new MountException("ECONNABORTED", "the 9p server is closed");
            var e = new P9Export(this, NewName(Next++), new P9Backend(fs, m => _log("[9p] " + m)), readOnly, timeout) { Owner = owner, OwnerPaths = ownerPaths };
            _exports.Add(e.Name, e);
            return e;
        }
    }

    public P9Export? Get(string name)
    {
        lock (_exports) return _exports.GetValueOrDefault(name);
    }

    internal void Forget(P9Export e)
    {
        lock (_exports)
            if (_exports.TryGetValue(e.Name, out P9Export? x) && x == e) _exports.Remove(e.Name);
    }

    /// <summary>Stops listening, resets every connection and drops every export.</summary>
    public void Close()
    {
        P9Export[] exports;
        P9Connection[] conns;
        lock (_exports)
        {
            if (_closed) return;
            _closed = true;
            exports = [.. _exports.Values];
        }
        _listener.Close();
        foreach (P9Export e in exports) e.Remove();
        lock (_conns) conns = [.. _conns];
        foreach (P9Connection c in conns) c.Reset();
    }
}

/// <summary>One guest connection (one mount): framing, Tversion and the first Tattach, the queue (9p.ts Connection).</summary>
internal sealed class P9Connection
{
    sealed class Request(byte[] frame)
    {
        public readonly byte[] Frame = frame;
        public readonly byte Type = P9.TypeOf(frame);
        public readonly ushort Tag = P9.TagOf(frame);
        public readonly long Arrived = Stopwatch.GetTimestamp();
        public bool Dead;
    }

    readonly P9Server _server;
    readonly VsockConnection _conn;

    /// <summary>The guest process that opened the connection (kwvsock's stamp), 0 when unknown.</summary>
    public uint PeerPid => _conn.PeerPid;
    readonly P9FrameAssembler _asm = new(P9.MSize);
    readonly object _gate = new();
    readonly LinkedList<Request> _queue = new();
    readonly SemaphoreSlim _slots = new(P9.Queue, P9.Queue);
    readonly SemaphoreSlim _items = new(0);
    readonly Queue<Task> _sends = new();
    Request? _current;
    Timer? _sweeper;
    bool _done;

    /// <summary>A connection the guest made; with <paramref name="session"/>, a restored one (attached already).</summary>
    public P9Connection(P9Server server, VsockConnection conn, P9Session? session = null)
    {
        _server = server;
        _conn = conn;
        Session = session;
        if (session is not null) MSize = session.MSize;
    }

    public int MSize { get; private set; } = P9.MSize;

    public P9Session? Session { get; private set; }

    /// <summary>Its place among the server's connections waiting to attach (under the server's lock); null once attached.</summary>
    internal LinkedListNode<P9Connection>? Pending;

    public void Reset() => _conn.Reset();

    /// <summary>At the snapshot point: why it cannot be saved now, or null.</summary>
    public string? Busy()
    {
        lock (_gate)
        {
            if (_done) return "its connection ended";
            if (_current is not null || _queue.Count > 0 || _asm.Buffered > 0) return "a request in flight";
        }
        return _conn.SaveState(out _) is { } why ? "its connection: " + why : null;
    }

    /// <summary>At the snapshot point (<see cref="Busy"/> was null): the vsock connection's ports and counters.</summary>
    public VsockConnSnapshot SaveConnection() =>
        _conn.SaveState(out VsockConnSnapshot? saved) is { } why ? throw new InvalidOperationException($"9p: cannot save the connection ({why})") : saved!;

    /// <summary>Answers ETIMEDOUT past the export's timeout (when it has one).</summary>
    internal void StartSweeper()
    {
        P9Export exp = Session!.Export;
        if (exp.Timeout <= TimeSpan.Zero) return;
        TimeSpan every = TimeSpan.FromMilliseconds(Math.Clamp(exp.Timeout.TotalMilliseconds / 4, 50, 1000));
        lock (_gate) _sweeper = new Timer(_ => Sweep(), null, every, every);
    }

    public async Task RunAsync()
    {
        Task worker = Task.Run(WorkAsync);
        try
        {
            for (;;)
            {
                int n;
                try
                {
                    n = await _conn.ReadAsync(_asm.Room(P9.MSize)).ConfigureAwait(false);
                }
                catch (VsockException)
                {
                    break; // reset (by either side, or the kernel exited)
                }
                if (n == 0) break;
                _asm.Commit(n);
                for (byte[]? f = _asm.Next(); f is not null; f = _asm.Next()) await FrameAsync(f).ConfigureAwait(false);
            }
        }
        catch (InvalidDataException e)
        {
            _server.Log($"[9p] {Session?.Export.Name ?? "connection"}: {e.Message}; resetting");
            _conn.Reset();
        }
        finally
        {
            lock (_gate)
            {
                _done = true;
                _queue.Clear();
                _sweeper?.Dispose();
            }
            _items.Release();
            _conn.Close();
            await worker.ConfigureAwait(false);
            Session?.Destroy();
            Session?.Export.Opened(this, false);
        }
    }

    void Send(byte[] frame)
    {
        // Under _gate: replies go out in the order they are decided.
        if (_done) return;
        P9Stats? s = Session?.Export.Stats;
        if (s is not null)
        {
            byte t = P9.TypeOf(frame);
            if (t == P9.Rlerror) Interlocked.Increment(ref s.Errors);
            else if (t == P9.Tread + 1) Interlocked.Add(ref s.BytesRead, frame.Length - P9.Hdr - 4);
        }
        Task w = _conn.Write(frame);
        if (!w.IsCompleted) _sends.Enqueue(w);
    }

    async Task FrameAsync(byte[] frame)
    {
        byte type = P9.TypeOf(frame);
        ushort tag = P9.TagOf(frame);
        P9Session? session = Session;
        if (session is not null) Interlocked.Increment(ref session.Export.Stats.Requests);
        if (type == P9.Tflush)
        {
            int old = frame.Length >= P9.Hdr + 2 ? frame[P9.Hdr] | (frame[P9.Hdr + 1] << 8) : -1;
            lock (_gate)
            {
                bool dropped = false;
                for (LinkedListNode<Request>? q = _queue.First; q is not null; q = q.Next)
                {
                    if (q.Value.Tag != old) continue;
                    _queue.Remove(q);
                    _slots.Release();
                    dropped = true;
                    break;
                }
                if (!dropped && _current is { } cur && cur.Tag == old) cur.Dead = true;
                Send(new P9Writer(P9.Hdr).Finish(P9.Tflush + 1, tag));
            }
            return;
        }
        if (session is null && type == P9.Tversion)
        {
            byte[] reply;
            try
            {
                var r = new P9Reader(frame);
                MSize = (int)Math.Max(4096, Math.Min(r.U32(), P9.MSize));
                string version = r.Str();
                reply = new P9Writer(32).U32((uint)MSize).Str(version.StartsWith(P9.Version, StringComparison.Ordinal) ? P9.Version : "unknown").Finish(P9.Tversion + 1, tag);
            }
            catch (P9Exception)
            {
                reply = P9.ErrorReply(tag, P9.EPROTO);
            }
            lock (_gate) Send(reply);
            return;
        }
        if (session is null && type == P9.Tattach)
        {
            // The first attach binds the connection to the file system it names.
            P9Export? exp = null;
            try
            {
                var r = new P9Reader(frame);
                r.U32();
                r.U32();
                r.Str();
                exp = _server.Get(r.Str());
            }
            catch (P9Exception)
            {
            }
            if (exp is null || exp.Removed)
            {
                _server.Log("[9p] attach to a file system that is not served");
                lock (_gate) Send(P9.ErrorReply(tag, P9.ENOENT));
                return;
            }
            if (exp.Attacher is { } expected)
            {
                uint want;
                try
                {
                    want = await expected.Task.WaitAsync(P9Export.AttacherWait).ConfigureAwait(false);
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException)
                {
                    want = 0;
                }
                if (want == 0 || _conn.PeerPid != want)
                {
                    _server.Log($"[9p] {exp.Name}: attach from process {_conn.PeerPid} refused (the host started {(want == 0 ? "none" : want.ToString(System.Globalization.CultureInfo.InvariantCulture))})");
                    lock (_gate) Send(P9.ErrorReply(tag, P9.EPERM));
                    return;
                }
            }
            // The session first, as OnConnection may look at it; dropped again if another connection owns the export.
            Session = new P9Session(exp, MSize);
            if (!exp.TryOpen(this))
            {
                Session = null;
                _server.Log($"[9p] {exp.Name}: attach from a second connection refused");
                lock (_gate) Send(P9.ErrorReply(tag, P9.EBUSY));
                return;
            }
            _server.Attached(this);
            Interlocked.Increment(ref exp.Stats.Requests);
            StartSweeper();
        }
        else if (session is null)
        {
            lock (_gate) Send(P9.ErrorReply(tag, type == P9.Tauth ? P9.EOPNOTSUPP : P9.EBADF));
            return;
        }
        // Backpressure: wait for room in the queue; the guest's next sends wait in vsock credit meanwhile.
        await _slots.WaitAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (_done)
            {
                _slots.Release();
                return;
            }
            _queue.AddLast(new Request(frame));
        }
        _items.Release();
    }

    /// <summary>A request past its export's timeout is answered ETIMEDOUT; its own answer, if it comes, is dropped.</summary>
    void Sweep()
    {
        P9Session? session = Session;
        if (session is null) return;
        long limit = (long)(session.Export.Timeout.TotalSeconds * Stopwatch.Frequency);
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            for (LinkedListNode<Request>? q = _queue.First; q is not null;)
            {
                LinkedListNode<Request>? next = q.Next;
                if (now - q.Value.Arrived > limit)
                {
                    _queue.Remove(q);
                    _slots.Release();
                    Send(P9.ErrorReply(q.Value.Tag, P9.ETIMEDOUT));
                }
                q = next;
            }
            if (_current is { Dead: false } cur && now - cur.Arrived > limit)
            {
                cur.Dead = true;
                _server.Log($"[9p] {session.Export.Name}: {P9.MessageName(cur.Type)}: the handler did not answer within {session.Export.Timeout.TotalMilliseconds} ms; the guest gets ETIMEDOUT");
                Send(P9.ErrorReply(cur.Tag, P9.ETIMEDOUT));
            }
        }
    }

    async Task WorkAsync()
    {
        for (;;)
        {
            await _items.WaitAsync().ConfigureAwait(false);
            Request? req;
            Task? wait = null;
            lock (_gate)
            {
                if (_done) return;
                req = _queue.First?.Value;
                if (req is null) continue;
                _queue.RemoveFirst();
                _current = req;
                while (_sends.TryPeek(out Task? t) && t.IsCompleted) _sends.Dequeue();
                if (_sends.Count >= P9.Window) wait = _sends.Peek();
            }
            if (wait is not null)
            {
                try
                {
                    await wait.ConfigureAwait(false);
                }
                catch (VsockException)
                {
                }
            }
            P9Session session = Session!;
            byte[] reply;
            long started = Stopwatch.GetTimestamp();
            try
            {
                P9Writer w = await session.CallAsync(req.Type, req.Frame, () => req.Dead).ConfigureAwait(false);
                reply = w.Finish((byte)(req.Type + 1), req.Tag);
            }
            catch (Exception e)
            {
                reply = P9.ErrorReply(req.Tag, session.Export.Backend.Errno(P9.MessageName(req.Type), e));
            }
            lock (_gate)
            {
                _current = null;
                if (!req.Dead) Send(reply);
            }
            long answered = Stopwatch.GetTimestamp();
            P9Stats st = session.Export.Stats;
            Interlocked.Increment(ref st.Answered[req.Type]);
            Interlocked.Add(ref st.Ticks[req.Type], answered - req.Arrived);
            Interlocked.Add(ref st.HandlerTicks[req.Type], answered - started);
            _slots.Release();
        }
    }
}
