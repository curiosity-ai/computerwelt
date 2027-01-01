// Port of the sessions half of js/core/tty.ts: spawnPty, attachPty and
// spawnSubprocess, the Session pump behind them (Pty and Subprocess),
// encodeTtyOpen / encodeTtyAttach / encodeTtyResize, ttyStartFailure and
// ttySessions. The guest side is guest/src/kwtty.c (kwbox tty serve).
//
// Upstream's outputs are web pull streams; here they are Streams and
// IAsyncEnumerables over the same pull pump: the connection is read while
// a reader waits (or someone waits for the end), so vsock credit follows
// what is read and a program nobody reads blocks, as upstream. Two
// deliberate differences, both in the shape .NET callers expect:
//   - frames other than output (EXIT) are taken as they arrive, so the end
//     is known before the last output is read; the output still delivers
//     every byte that came before EXIT, then ends.
//   - the CancellationToken of a spawn kills the program (SIGKILL) for the
//     session's lifetime, where upstream's AbortSignal only aborts opening
//     (except in exec()).
// The default-user probe of distro images (watchDefaultUser) and CONNECT
// (connectGuest) are not ported: the base shell's sessions are root's.
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Computerwelt.Unkernel;

/// <summary>How a session ended (tty.ts PtyEnd).</summary>
public enum TtyEndKind
{
    /// <summary>The program exited with <see cref="TtyEnd.ExitCode"/>.</summary>
    Exited,

    /// <summary>A signal killed the program (<see cref="TtyEnd.Signal"/>).</summary>
    Signaled,

    /// <summary>The host closed the session (a hangup).</summary>
    Closed,

    /// <summary>The connection ended without EXIT: the kernel exited, or another attach took the session over.</summary>
    Lost,
}

/// <summary>How a session ended.</summary>
public sealed record TtyEnd(TtyEndKind Kind, int? ExitCode = null, int? Signal = null, bool CoreDumped = false)
{
    internal static readonly TtyEnd Closed = new(TtyEndKind.Closed);
    internal static readonly TtyEnd Lost = new(TtyEndKind.Lost);

    /// <summary>The shell's view: the exit code, 128 + the signal, or null when the program's end is not known (closed, lost).</summary>
    public int? Status => Kind switch
    {
        TtyEndKind.Exited => ExitCode,
        TtyEndKind.Signaled => 128 + Signal,
        _ => null,
    };

    /// <summary>The signal's name (KILL, INT, ...), when a signal ended the program.</summary>
    public string? SignalName => Signal is int s && s >= 1 && s <= Kwtty.Signals.Length ? Kwtty.Signals[s - 1] : null;
}

/// <summary>What spawning a program takes, on a pty or on pipes (tty.ts SpawnOptions).</summary>
public record GuestSpawnOptions
{
    /// <summary>The working directory. Default the user's home.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Environment variables over the defaults (HOME, USER, LOGNAME, SHELL, PATH, and TERM on a pty).</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>The guest user, a name or a uid. Default the guest's default user (root on the base shell).</summary>
    public string? User { get; init; }

    /// <summary>How long to wait for the guest's server and the program's start. Default 30 s.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most bytes each output (the pty's, or stdout and stderr each) may
    /// deliver; past it the program gets SIGKILL and the session fails with
    /// ENOBUFS once the bytes up to the limit are read. Default none.
    /// </summary>
    public long? MaxOutputBytes { get; init; }

    /// <summary>The longest the session may run; past it the program gets SIGKILL and the session fails with ETIMEDOUT. Default none.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The guest server's vsock port. Default 1022.</summary>
    public uint Port { get; init; } = Kwtty.Port;
}

/// <summary>What spawning a program on a pty takes (tty.ts PtyOptions).</summary>
public sealed record GuestPtyOptions : GuestSpawnOptions
{
    /// <summary>Columns. Default 80.</summary>
    public int Columns { get; init; } = 80;

    /// <summary>Rows. Default 24.</summary>
    public int Rows { get; init; } = 24;

    /// <summary>Width in pixels, 0 when unknown.</summary>
    public int XPixel { get; init; }

    /// <summary>Height in pixels, 0 when unknown.</summary>
    public int YPixel { get; init; }

    /// <summary>TERM (printable ASCII, 1 to 64 bytes). Default xterm-256color.</summary>
    public string? Term { get; init; }

    /// <summary>
    /// A session that survives its connection being reset (kwtty's DETACH):
    /// the guest keeps the program and its pty for <see cref="DetachTimeout"/>,
    /// and an attach with <see cref="GuestPty.SessionId"/> takes it over. A
    /// guest without the feature opens an ordinary session (no SessionId).
    /// </summary>
    public bool Detachable { get; init; }

    /// <summary>How long a detached session waits for an attach, in the guest's monotonic time. Default 60 s.</summary>
    public TimeSpan? DetachTimeout { get; init; }
}

/// <summary>What attaching to a detachable session takes (tty.ts AttachOptions).</summary>
public sealed record GuestAttachOptions
{
    /// <summary>Columns now. Default the snapshot's, else 80; the program gets SIGWINCH if it differs from the pty's.</summary>
    public int? Columns { get; init; }

    /// <summary>Rows now. Default the snapshot's, else 24.</summary>
    public int? Rows { get; init; }

    /// <summary>Width in pixels, 0 when unknown.</summary>
    public int XPixel { get; init; }

    /// <summary>Height in pixels, 0 when unknown.</summary>
    public int YPixel { get; init; }

    /// <summary>Send the session's recent output first (the last 64 KiB, for a fresh terminal). Default true.</summary>
    public bool Replay { get; init; } = true;

    /// <summary>How long to wait for the guest's server and the takeover. Default 30 s.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>As <see cref="GuestSpawnOptions.MaxOutputBytes"/>, from the attach on.</summary>
    public long? MaxOutputBytes { get; init; }

    /// <summary>As <see cref="GuestSpawnOptions.Timeout"/>, from the attach on.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The guest server's vsock port. Default 1022.</summary>
    public uint Port { get; init; } = Kwtty.Port;
}

/// <summary>
/// A detachable session as a snapshot records it (tty.ts TtySessionSnapshot,
/// KernelSnapshot.ttys): what an attach needs.
/// </summary>
public sealed record TtySessionSnapshot(string Id, int Pid, int Pts, int Columns, int Rows);

/// <summary>
/// One kwtty session: a program in the guest, its outputs, and its end.
/// <see cref="GuestPty"/> and <see cref="GuestSubprocess"/> build on it.
/// </summary>
public abstract class GuestSession : IAsyncDisposable, IDisposable
{
    /// <summary>One output of the session: the payloads of one frame type, queued until read.</summary>
    internal sealed class OutputQueue(string name)
    {
        readonly Queue<byte[]> _q = new();
        int _headAt;
        public readonly string Name = name;
        public long Delivered;
        public bool Discard, Waiting;
        public TaskCompletionSource? Waiter;

        public bool IsEmpty => _q.Count == 0;

        public void Enqueue(byte[] b) => _q.Enqueue(b);

        public int Read(Span<byte> dst)
        {
            int n = 0;
            while (n < dst.Length && _q.TryPeek(out byte[]? chunk))
            {
                int take = Math.Min(chunk.Length - _headAt, dst.Length - n);
                chunk.AsSpan(_headAt, take).CopyTo(dst[n..]);
                n += take;
                _headAt += take;
                if (_headAt == chunk.Length)
                {
                    _q.Dequeue();
                    _headAt = 0;
                }
            }
            return n;
        }

        public ReadOnlyMemory<byte> Take()
        {
            byte[] chunk = _q.Dequeue();
            ReadOnlyMemory<byte> m = chunk.AsMemory(_headAt);
            _headAt = 0;
            return m;
        }

        public void Clear()
        {
            _q.Clear();
            _headAt = 0;
        }

        public void Wake()
        {
            TaskCompletionSource? w = Waiter;
            Waiter = null;
            w?.TrySetResult();
        }
    }

    readonly VsockConnection _conn;
    readonly Kwtty.FrameParser _parser;
    readonly object _lock = new();
    readonly SemaphoreSlim _sendGate = new(1, 1);
    readonly OutputQueue _stdout;
    readonly OutputQueue? _stderr;
    readonly TaskCompletionSource<TtyEnd> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly long _maxOutput;
    readonly byte[] _buf = new byte[64 * 1024];
    bool _done, _pumping;
    int _exitWaiters;
    GuestProcessException? _failure;
    Timer? _timer;
    CancellationTokenRegistration _ctReg;

    internal GuestSession(VsockConnection conn, Kwtty.FrameParser parser, Kwtty.OpenedInfo opened, bool pipes, long? maxOutput)
    {
        _conn = conn;
        _parser = parser;
        Pid = opened.Pid;
        Version = opened.Version;
        Features = opened.Features;
        _stdout = new OutputQueue(pipes ? "stdout" : "the pty's output");
        _stderr = pipes ? new OutputQueue("stderr") : null;
        _maxOutput = maxOutput ?? long.MaxValue;
        _ = _ended.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Arms the timeout and the cancellation, once the session is fully built (either may end it at once).</summary>
    internal T Start<T>(TimeSpan? timeout, CancellationToken ct) where T : GuestSession
    {
        if (timeout is TimeSpan t)
        {
            lock (_lock)
            {
                if (!_done)
                    _timer = new Timer(static s => ((GuestSession)s!).Fail(new GuestProcessException("ETIMEDOUT", "kwtty: the session ran past its timeout; the program got SIGKILL")),
                        this, t, System.Threading.Timeout.InfiniteTimeSpan);
            }
        }
        if (ct.CanBeCanceled)
        {
            CancellationTokenRegistration reg = ct.UnsafeRegister(static s => ((GuestSession)s!).Fail(new GuestProcessException("ABORTED", "kwtty: the session was cancelled; the program got SIGKILL")), this);
            lock (_lock)
            {
                if (_done) reg.Unregister();
                else _ctReg = reg;
            }
        }
        return (T)this;
    }

    /// <summary>The program's pid in the guest.</summary>
    public int Pid { get; }

    /// <summary>The protocol version both sides agreed on.</summary>
    public int Version { get; }

    /// <summary>The guest's feature bits (<see cref="Kwtty.FeaturePipes"/>, ...).</summary>
    public uint Features { get; }

    /// <summary>How the session ended, once it has; null while it runs (or when it failed).</summary>
    public TtyEnd? End { get; private set; }

    /// <summary>The exit code once the program exited, else null.</summary>
    public int? ExitCode => End is { Kind: TtyEndKind.Exited } e ? e.ExitCode : null;

    /// <summary>Whether the session is over (ended, closed, lost or failed).</summary>
    public bool HasEnded
    {
        get
        {
            lock (_lock) return _done;
        }
    }

    internal OutputQueue Stdout => _stdout;

    internal OutputQueue? StderrOutput => _stderr;

    /// <summary>
    /// Waits for the program's end, reading the connection meanwhile (output
    /// nobody reads is held until it is). Throws the
    /// <see cref="GuestProcessException"/> the session failed with (ENOBUFS,
    /// ETIMEDOUT, ABORTED, EREMOTE, EPROTO).
    /// </summary>
    public async Task<TtyEnd> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        bool start;
        lock (_lock)
        {
            _exitWaiters++;
            start = StartPump();
        }
        if (start) _ = PumpAsync();
        try
        {
            return await _ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock) _exitWaiters--;
        }
    }

    /// <summary>
    /// Reads output into <paramref name="buffer"/>: the count, or 0 once the
    /// session ended and everything before its end was read. Throws the
    /// session's failure after the bytes that came before it.
    /// </summary>
    internal async ValueTask<int> ReadAsync(OutputQueue o, Memory<byte> buffer, CancellationToken ct)
    {
        for (;;)
        {
            Task wait;
            bool start;
            lock (_lock)
            {
                if (!o.IsEmpty) return o.Read(buffer.Span);
                if (_done) return _failure is null ? 0 : throw _failure;
                if (buffer.Length == 0) return 0;
                (wait, start) = Want(o);
            }
            if (start) _ = PumpAsync();
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The next chunk of output, as it came; empty once the session ended.</summary>
    internal async ValueTask<ReadOnlyMemory<byte>> ReadChunkAsync(OutputQueue o, CancellationToken ct)
    {
        for (;;)
        {
            Task wait;
            bool start;
            lock (_lock)
            {
                if (!o.IsEmpty) return o.Take();
                if (_done) return _failure is null ? ReadOnlyMemory<byte>.Empty : throw _failure;
                (wait, start) = Want(o);
            }
            if (start) _ = PumpAsync();
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(OutputQueue o, [EnumeratorCancellation] CancellationToken ct)
    {
        for (;;)
        {
            ReadOnlyMemory<byte> chunk = await ReadChunkAsync(o, ct).ConfigureAwait(false);
            if (chunk.IsEmpty) yield break;
            yield return chunk;
        }
    }

    /// <summary>Drops what is queued and what comes for <paramref name="o"/>; the session is still read to its end.</summary>
    internal void DiscardOutput(OutputQueue o)
    {
        lock (_lock)
        {
            o.Discard = true;
            o.Clear();
            o.Wake();
        }
    }

    (Task, bool) Want(OutputQueue o)
    {
        o.Waiting = true;
        o.Waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (o.Waiter.Task, StartPump());
    }

    /// <summary>Under the lock: whether the caller starts the pump (once the lock is released).</summary>
    bool StartPump()
    {
        if (_pumping || _done) return false;
        _pumping = true;
        return true;
    }

    bool Wanted() => _exitWaiters > 0 || _stdout.Waiting || _stderr is { Waiting: true };

    /// <summary>Reads the connection while someone waits for output or for the end.</summary>
    async Task PumpAsync()
    {
        try
        {
            for (;;)
            {
                lock (_lock)
                {
                    while (!_done && _parser.Next(out byte type, out byte flags, out ReadOnlyMemory<byte> p)) Frame(type, flags, p.Span);
                    if (_done || !Wanted())
                    {
                        _pumping = false;
                        return;
                    }
                }
                int n;
                try
                {
                    n = await _conn.ReadAsync(_buf, CancellationToken.None).ConfigureAwait(false);
                }
                catch (VsockException)
                {
                    n = 0;
                }
                if (n == 0)
                {
                    lock (_lock)
                    {
                        Finish(TtyEnd.Lost, null);
                        _pumping = false;
                    }
                    return;
                }
                _parser.Push(_buf.AsSpan(0, n));
            }
        }
        catch (GuestProcessException e)
        {
            lock (_lock)
            {
                Finish(null, e);
                _pumping = false;
            }
        }
    }

    /// <summary>A frame from the guest (under the lock).</summary>
    void Frame(byte type, byte flags, ReadOnlySpan<byte> p)
    {
        OutputQueue? o = type == Kwtty.Data ? _stdout : type == Kwtty.Stderr ? _stderr : null;
        if (o is not null)
        {
            Deliver(o, p);
            return;
        }
        switch (type)
        {
            case Kwtty.Exit:
            {
                if (p.Length < 3) throw new GuestProcessException("EPROTO", $"kwtty: an EXIT frame of {p.Length} bytes");
                TtyEnd end = p[0] switch
                {
                    0 => new TtyEnd(TtyEndKind.Exited, ExitCode: p[1]),
                    1 => new TtyEnd(TtyEndKind.Signaled, Signal: p[1], CoreDumped: p[2] == 1),
                    _ => throw new GuestProcessException("EPROTO", $"kwtty: EXIT with how {p[0]}"),
                };
                Finish(end, null);
                return;
            }
            case Kwtty.Error:
                Finish(null, new GuestProcessException("EREMOTE", "kwtty: " + Encoding.UTF8.GetString(p)));
                return;
            case Kwtty.Opened:
                throw new GuestProcessException("EPROTO", "kwtty: a second OPENED");
            default:
                if ((flags & Kwtty.FlagCritical) != 0) throw new GuestProcessException("EPROTO", $"kwtty: an unknown critical frame (type {type})");
                return;
        }
    }

    void Deliver(OutputQueue o, ReadOnlySpan<byte> p)
    {
        if (p.IsEmpty || o.Discard) return;
        long room = _maxOutput - o.Delivered;
        if (p.Length > room)
        {
            if (room > 0) o.Enqueue(p[..(int)room].ToArray());
            o.Delivered = _maxOutput;
            Fail(new GuestProcessException("ENOBUFS", $"kwtty: {o.Name} went over MaxOutputBytes ({_maxOutput} bytes); the program got SIGKILL"));
            return;
        }
        o.Delivered += p.Length;
        o.Enqueue(p.ToArray());
        o.Waiting = false;
        o.Wake();
    }

    /// <summary>A limit was reached or the caller cancelled: SIGKILL, and the session fails with <paramref name="e"/>.</summary>
    void Fail(GuestProcessException e)
    {
        lock (_lock)
        {
            if (_done) return;
            _ = _conn.Write(Kwtty.Frame(Kwtty.SignalFrame, "KILL"u8, Kwtty.FlagCritical));
            Finish(null, e);
        }
    }

    /// <summary>The session is over: settle the end, end the outputs, and hang up (under the lock).</summary>
    void Finish(TtyEnd? end, GuestProcessException? failure)
    {
        if (_done) return;
        _done = true;
        End = end;
        _failure = failure;
        _stdout.Wake();
        _stderr?.Wake();
        _timer?.Dispose();
        _ctReg.Unregister();
        _conn.Close();
        OnFinished();
        if (failure is not null) _ended.TrySetException(failure);
        else _ended.TrySetResult(end!);
    }

    /// <summary>Called once, under the lock, when the session is over.</summary>
    private protected virtual void OnFinished()
    {
    }

    private protected void Send(byte[] frame)
    {
        lock (_lock)
            if (!_done) _ = _conn.Write(frame);
    }

    /// <summary>DATA frames of at most 4096 bytes; completes once they are sent.</summary>
    private protected async Task SendDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        // One writer at a time, so that two writes' bytes do not interleave when one of them is paced.
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int i = 0;
            do
            {
                Task last = Task.CompletedTask;
                lock (_lock)
                {
                    if (_done) throw new GuestProcessException("EPIPE", "kwtty: the session has ended");
                    // Paced: the connection holds at most VsockProtocol.MaxQueuedBytes for the guest.
                    // At least one frame each round, which the round then waits for.
                    for (int start = i; i < data.Length && (i == start || _conn.QueuedBytes < VsockConnection.PaceBytes); i += Kwtty.MaxWrite)
                        last = _conn.Write(Kwtty.Frame(Kwtty.Data, data.Span.Slice(i, Math.Min(Kwtty.MaxWrite, data.Length - i))));
                }
                try
                {
                    await last.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (VsockException e)
                {
                    throw new GuestProcessException("EPIPE", $"kwtty: {(HasEnded ? "the session has ended" : "the connection failed")}", e);
                }
            }
            while (i < data.Length);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private protected void SendSignal(string signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        string name = signal.StartsWith("SIG", StringComparison.Ordinal) ? signal[3..] : signal;
        if (Array.IndexOf(Kwtty.Signals, name) < 0) throw new ArgumentOutOfRangeException(nameof(signal), signal, $"kwtty: unknown signal \"{signal}\"");
        Send(Kwtty.Frame(Kwtty.SignalFrame, Encoding.ASCII.GetBytes(name), Kwtty.FlagCritical));
    }

    /// <summary>Hangs up (the program gets SIGHUP) and closes the connection both ways; completes once it is gone.</summary>
    public async Task CloseAsync()
    {
        lock (_lock) Finish(TtyEnd.Closed, null);
        await _conn.Closed.ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return new ValueTask(CloseAsync());
    }

    /// <summary>Hangs up without waiting for the connection to close.</summary>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        lock (_lock) Finish(TtyEnd.Closed, null);
    }

    /// <summary>A Stream over one output, and, for a pty or stdin, the input.</summary>
    private protected sealed class SessionStream(GuestSession s, OutputQueue? read, Func<ReadOnlyMemory<byte>, CancellationToken, Task>? write, Action? close) : Stream
    {
        public override bool CanRead => read is not null;
        public override bool CanWrite => write is not null;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            read is null ? throw new NotSupportedException() : s.ReadAsync(read, buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            write is null ? throw new NotSupportedException() : new(write(buffer, cancellationToken));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) close?.Invoke();
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// A program on a pseudo-terminal in the guest (tty.ts Pty, in the
/// node-pty shape): type into it, read what it prints, resize it, signal it.
/// </summary>
/// <remarks>
/// Keep reading the output (<see cref="Output"/>, <see cref="ReadAsync"/> or
/// <see cref="ReadAllAsync"/>): vsock credit follows what is read, and the
/// program blocks once the window is full.
/// </remarks>
public sealed class GuestPty : GuestSession
{
    readonly VsockHost _vsock;
    Stream? _stream;

    internal GuestPty(VsockHost vsock, VsockConnection conn, Kwtty.FrameParser parser, Kwtty.OpenedInfo opened, int cols, int rows, string? sessionId,
        long? maxOutput)
        : base(conn, parser, opened, false, maxOutput)
    {
        _vsock = vsock;
        Pts = (int)opened.Pts;
        ReplayBytes = opened.ReplayBytes;
        Columns = cols;
        Rows = rows;
        SessionId = sessionId;
        if (sessionId is not null) Kwtty.Detachables(vsock).Add(this);
    }

    /// <summary>The pty's number: the program's terminal is /dev/pts/<see cref="Pts"/>.</summary>
    public int Pts { get; }

    /// <summary>
    /// On an attach, how many bytes at the start of the output are the session's history replayed
    /// (what came before this attach); null for a new session, and on a guest that does not tell.
    /// </summary>
    public int? ReplayBytes { get; }

    /// <summary>Columns, as last set.</summary>
    public int Columns { get; private set; }

    /// <summary>Rows, as last set.</summary>
    public int Rows { get; private set; }

    /// <summary>The id an attach takes: set for a detachable session on a guest that has the feature, and for an attached one.</summary>
    public string? SessionId { get; }

    /// <summary>The terminal as a Stream: reads are the output, writes are typed in. Disposing it closes the session.</summary>
    public Stream Output => _stream ??= new SessionStream(this, Stdout, SendDataAsync, Dispose);

    /// <summary>Reads output into <paramref name="buffer"/>: the count, or 0 at the end.</summary>
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ReadAsync(Stdout, buffer, cancellationToken);

    /// <summary>The output, chunk by chunk as it comes, to the end.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAllAsync(CancellationToken cancellationToken = default) => ReadAllAsync(Stdout, cancellationToken);

    /// <summary>Types <paramref name="data"/> into the pty (DATA frames of at most 4096 bytes); completes once sent.</summary>
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => SendDataAsync(data, cancellationToken);

    /// <summary>Types <paramref name="text"/>, as UTF-8.</summary>
    public Task WriteAsync(string text, CancellationToken cancellationToken = default) => SendDataAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    /// <summary>Sets the window size (the foreground process gets SIGWINCH). Ordered with writes.</summary>
    public void Resize(int columns, int rows, int xPixel = 0, int yPixel = 0)
    {
        byte[] frame = Kwtty.Frame(Kwtty.Resize, Kwtty.EncodeSize(columns, rows, xPixel, yPixel));
        Columns = columns;
        Rows = rows;
        Send(frame);
    }

    /// <summary>Sends a signal to the program ("SIGINT" or "INT"; default SIGHUP). Ordered with writes; a no-op once the session ended.</summary>
    public void Kill(string signal = "SIGHUP") => SendSignal(signal);

    /// <summary>The session as a snapshot records it, while it is live and detachable.</summary>
    internal TtySessionSnapshot? Snapshot() => SessionId is null || HasEnded ? null : new(SessionId, Pid, Pts, Columns, Rows);

    private protected override void OnFinished()
    {
        if (SessionId is not null) Kwtty.Detachables(_vsock).Remove(this);
    }
}

/// <summary>A program on pipes in the guest (tty.ts Subprocess): stdin written as it goes, stdout and stderr streamed apart.</summary>
/// <remarks>
/// stdout and stderr come over one connection: the connection is read while
/// either is read, and output for the other is held until it is. Read both,
/// or discard the one you do not want.
/// </remarks>
public sealed class GuestSubprocess : GuestSession
{
    Stream? _stdin, _stdout, _stderr;
    int _eofSent;

    internal GuestSubprocess(VsockConnection conn, Kwtty.FrameParser parser, Kwtty.OpenedInfo opened, long? maxOutput)
        : base(conn, parser, opened, true, maxOutput)
    {
    }

    /// <summary>stdin, write-only; disposing it sends EOF.</summary>
    public Stream StandardInput => _stdin ??= new SessionStream(this, null, SendDataAsync, CloseStandardInput);

    /// <summary>stdout, read-only.</summary>
    public Stream StandardOutput => _stdout ??= new SessionStream(this, Stdout, null, DiscardStandardOutput);

    /// <summary>stderr, read-only.</summary>
    public Stream StandardError => _stderr ??= new SessionStream(this, StderrOutput, null, DiscardStandardError);

    /// <summary>Writes <paramref name="data"/> to stdin; completes once sent. Fails with EPIPE after the session ended.</summary>
    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => SendDataAsync(data, cancellationToken);

    /// <summary>Writes <paramref name="text"/> to stdin, as UTF-8.</summary>
    public Task WriteAsync(string text, CancellationToken cancellationToken = default) => SendDataAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    /// <summary>Closes stdin (EOF, after the writes before it): the program reads end of file.</summary>
    public void CloseStandardInput()
    {
        if (Interlocked.Exchange(ref _eofSent, 1) == 0) Send(Kwtty.Frame(Kwtty.Eof, default));
    }

    /// <summary>stdout, chunk by chunk as it comes, to the end.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadStandardOutputAsync(CancellationToken cancellationToken = default) => ReadAllAsync(Stdout, cancellationToken);

    /// <summary>stderr, chunk by chunk as it comes, to the end.</summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadStandardErrorAsync(CancellationToken cancellationToken = default) => ReadAllAsync(StderrOutput!, cancellationToken);

    /// <summary>Drops stdout, from now on (tty.ts: cancelling the stream).</summary>
    public void DiscardStandardOutput() => DiscardOutput(Stdout);

    /// <summary>Drops stderr, from now on.</summary>
    public void DiscardStandardError() => DiscardOutput(StderrOutput!);

    /// <summary>Sends a signal to the program ("SIGINT" or "INT"; default SIGTERM). A no-op once the session ended.</summary>
    public void Kill(string signal = "SIGTERM") => SendSignal(signal);
}

public static partial class Kwtty
{
    internal const byte OptDetach = 8, OptAttach = 9, OptReplay = 10;

    /// <summary>OPENED feature bit: the guest has PIPES, EOF and STDERR.</summary>
    public const uint FeaturePipes = 1;

    /// <summary>OPENED feature bit: the guest has CONNECT.</summary>
    public const uint FeatureConnect = 2;

    /// <summary>OPENED feature bit: the guest has USER.</summary>
    public const uint FeatureUser = 4;

    /// <summary>OPENED feature bit: the guest has DETACH, ATTACH and REPLAY.</summary>
    public const uint FeatureDetach = 8;

    /// <summary>How long a detached session waits for an attach unless told otherwise (kwtty.c DETACH_MS).</summary>
    public static readonly TimeSpan DefaultDetachTimeout = TimeSpan.FromSeconds(60);

    const string DefaultTerm = "xterm-256color";
    const int ErrorMax = 255;

    internal readonly record struct OpenedInfo(int Version, uint Features, int Pid, uint Pts, int? ReplayBytes = null);

    static readonly ConditionalWeakTable<VsockHost, DetachableSet> s_detachables = new();

    /// <summary>The live detachable sessions of one kernel.</summary>
    internal sealed class DetachableSet
    {
        readonly HashSet<GuestPty> _set = [];

        public void Add(GuestPty p)
        {
            lock (_set) _set.Add(p);
        }

        public void Remove(GuestPty p)
        {
            lock (_set) _set.Remove(p);
        }

        public List<TtySessionSnapshot> Snapshot()
        {
            var list = new List<TtySessionSnapshot>();
            lock (_set)
                foreach (GuestPty p in _set)
                    if (p.Snapshot() is TtySessionSnapshot s) list.Add(s);
            return list;
        }
    }

    internal static DetachableSet Detachables(VsockHost vsock) => s_detachables.GetOrCreateValue(vsock);

    /// <summary>
    /// The detachable sessions open on <paramref name="vsock"/> now, as a
    /// snapshot records them (tty.ts ttySessions(), KernelSnapshot.ttys): the
    /// hook for snapshots to carry them.
    /// </summary>
    internal static IReadOnlyList<TtySessionSnapshot> DetachableSessions(VsockHost vsock) =>
        s_detachables.TryGetValue(vsock, out DetachableSet? set) ? set.Snapshot() : [];

    static ushort U16(int v, string what) =>
        v is >= 0 and <= 0xffff ? (ushort)v : throw new ArgumentOutOfRangeException(what, v, $"kwtty: {what} {v} is not an integer from 0 to 65535");

    /// <summary>RESIZE's payload, and the size in OPEN: rows first, as in struct winsize.</summary>
    internal static byte[] EncodeSize(int cols, int rows, int xPixel, int yPixel)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(b, U16(rows, "rows"));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), U16(cols, "cols"));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), U16(xPixel, "xpixel"));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), U16(yPixel, "ypixel"));
        return b;
    }

    sealed class OpenWriter
    {
        readonly MemoryStream _b = new();

        public OpenWriter(byte[] size)
        {
            Span<byte> v = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(v, Version);
            _b.Write(v);
            _b.Write(size);
        }

        public void Opt(byte tag, ReadOnlySpan<byte> value)
        {
            _b.WriteByte(tag);
            _b.WriteByte((byte)(value.Length & 0xff));
            _b.WriteByte((byte)(value.Length >> 8));
            _b.Write(value);
        }

        public byte[] ToArray() =>
            _b.Length > MaxPayload ? throw new ArgumentException($"kwtty: the OPEN frame would be {_b.Length} bytes (at most {MaxPayload}); pass less environment") : _b.ToArray();
    }

    /// <summary>
    /// OPEN's payload (encodeTtyOpen): max_version, the size, then TERM, one
    /// ENV per entry, ARG (the program, then its arguments; none: a login
    /// shell), CWD, PIPES, USER and DETACH. TERM goes on a pty, and with
    /// pipes only when given.
    /// </summary>
    internal static byte[] EncodeOpen(string? file, IReadOnlyList<string> args, byte[] size, string? term, IReadOnlyDictionary<string, string>? env, string? cwd,
        bool pipes, string? user, (string Id, TimeSpan? Timeout)? detach)
    {
        var w = new OpenWriter(size);
        term ??= pipes ? null : DefaultTerm;
        if (term is not null)
        {
            if (term.Length is < 1 or > 64 || !IsPrintableAscii(term)) throw new ArgumentException($"kwtty: TERM \"{term}\" is not 1 to 64 printable ASCII characters");
            w.Opt(OptTerm, Encoding.ASCII.GetBytes(term));
        }
        if (env is not null)
            foreach ((string k, string v) in env)
            {
                if (k.Length == 0 || k.Contains('=') || k.Contains('\0') || v.Contains('\0'))
                    throw new ArgumentException($"kwtty: environment variable \"{k}\": a name must be non-empty without \"=\", and neither may contain NUL");
                byte[] kv = Encoding.UTF8.GetBytes(k + "=" + v);
                if (kv.Length > MaxPayload) throw new ArgumentException($"kwtty: environment variable {k} is too long");
                w.Opt(OptEnv, kv);
            }
        if (file is not null)
        {
            if (file.Length == 0) throw new ArgumentException("kwtty: the program name is empty");
            w.Opt(OptArg | OptCritical, Encoding.UTF8.GetBytes(Check(file, "argument")));
            foreach (string a in args) w.Opt(OptArg | OptCritical, Encoding.UTF8.GetBytes(Check(a, "argument")));
        }
        else if (args.Count > 0) throw new ArgumentException("kwtty: args without a program (file)");
        if (cwd is not null)
        {
            if (cwd.Length == 0) throw new ArgumentException("kwtty: cwd is empty");
            w.Opt(OptCwd | OptCritical, Encoding.UTF8.GetBytes(Check(cwd, "cwd")));
        }
        if (pipes) w.Opt(OptPipes | OptCritical, default);
        string u = user ?? "";
        if (u.Length > 64 || u.Contains(':') || u.Contains('\n') || u.Contains('\0') || (user is not null && u.Length == 0))
            throw new ArgumentException($"kwtty: user \"{user}\" is not a uid or a name of 1 to 64 characters without \":\", newline or NUL");
        // A guest from before USER runs every session as root: it may ignore a request for root or for its default.
        w.Opt((byte)(OptUser | (u is "" or "root" or "0" ? 0 : OptCritical)), Encoding.UTF8.GetBytes(u));
        if (detach is { } d)
        {
            (string id, TimeSpan? timeout) = d;
            if (pipes) throw new ArgumentException("kwtty: only a session on a pty can be detachable");
            double ms = timeout?.TotalMilliseconds ?? 0;
            if (ms is < 0 or > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(detach), timeout, "kwtty: DetachTimeout is not 0 to 2^32 - 1 ms");
            byte[] idb = SessionIdBytes(id);
            var v = new byte[4 + idb.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(v, (uint)Math.Ceiling(ms));
            idb.CopyTo(v, 4);
            w.Opt(OptDetach, v); // not critical: a guest without it opens an ordinary session
        }
        return w.ToArray();
    }

    /// <summary>ATTACH's OPEN payload (encodeTtyAttach): max_version, the size, ATTACH (critical) and REPLAY.</summary>
    internal static byte[] EncodeAttach(string id, byte[] size, bool replay)
    {
        var w = new OpenWriter(size);
        w.Opt(OptAttach | OptCritical, SessionIdBytes(id));
        if (replay) w.Opt(OptReplay, default);
        return w.ToArray();
    }

    static bool IsPrintableAscii(string s)
    {
        foreach (char c in s)
            if (c is < '\x20' or > '\x7e') return false;
        return true;
    }

    static byte[] SessionIdBytes(string id)
    {
        bool ok = id is { Length: >= 1 and <= 64 };
        if (ok)
            foreach (char c in id)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) ok = false;
        return ok ? Encoding.ASCII.GetBytes(id) : throw new ArgumentException($"kwtty: session id \"{id}\" is not 1 to 64 of A-Z a-z 0-9 . _ -");
    }

    /// <summary>128 random bits as 32 hex digits: a session id nobody can guess.</summary>
    static string NewSessionId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>strerror() texts (musl and glibc) of the errors exec, chdir and becoming a user give, to their errno names.</summary>
    static readonly Dictionary<string, string> s_strerror = new(StringComparer.Ordinal)
    {
        ["Argument list too long"] = "E2BIG",
        ["Permission denied"] = "EACCES",
        ["Resource temporarily unavailable"] = "EAGAIN",
        ["Bad address"] = "EFAULT",
        ["Invalid argument"] = "EINVAL",
        ["I/O error"] = "EIO",
        ["Input/output error"] = "EIO",
        ["Is a directory"] = "EISDIR",
        ["Accessing a corrupted shared library"] = "ELIBBAD",
        ["Symbolic link loop"] = "ELOOP",
        ["Too many levels of symbolic links"] = "ELOOP",
        ["No file descriptors available"] = "EMFILE",
        ["Too many open files"] = "EMFILE",
        ["Filename too long"] = "ENAMETOOLONG",
        ["File name too long"] = "ENAMETOOLONG",
        ["Too many open files in system"] = "ENFILE",
        ["No such file or directory"] = "ENOENT",
        ["Exec format error"] = "ENOEXEC",
        ["Out of memory"] = "ENOMEM",
        ["Cannot allocate memory"] = "ENOMEM",
        ["Not a directory"] = "ENOTDIR",
        ["Operation not permitted"] = "EPERM",
        ["Stale file handle"] = "ESTALE",
        ["Stale NFS file handle"] = "ESTALE",
        ["Text file busy"] = "ETXTBSY",
    };

    /// <summary>
    /// Which start failure a guest ERROR message is (ttyStartFailure: "exec
    /// FILE: STRERROR", "chdir DIR: STRERROR", "no user NAME", "cannot become
    /// NAME: STRERROR"), and its errno name where the text is a known one.
    /// </summary>
    internal static (string Stage, string? GuestCode)? StartFailure(string text, bool truncated = false)
    {
        if (text.StartsWith("no user ", StringComparison.Ordinal)) return ("user", null);
        foreach ((string prefix, string stage) in (ReadOnlySpan<(string, string)>)[("exec ", "exec"), ("chdir ", "chdir"), ("cannot become ", "user")])
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int at = text.LastIndexOf(": ", StringComparison.Ordinal);
            if (at < prefix.Length) return truncated ? (stage, null) : null;
            string? code = truncated ? null : s_strerror.GetValueOrDefault(text[(at + 2)..]);
            return (stage, code);
        }
        return null;
    }

    static GuestProcessException RemoteError(ReadOnlySpan<byte> payload)
    {
        string text = Encoding.UTF8.GetString(payload);
        (string Stage, string? GuestCode)? start = StartFailure(text, payload.Length >= ErrorMax);
        return new GuestProcessException("EREMOTE", "kwtty: " + text) { Stage = start?.Stage, GuestCode = start?.GuestCode };
    }

    static async Task<OpenedInfo> ReadOpenedInfo(VsockConnection conn, FrameParser parser, byte[] buf, CancellationToken ct)
    {
        for (;;)
        {
            while (parser.Next(out byte type, out byte flags, out ReadOnlyMemory<byte> p))
            {
                if (type == Opened)
                {
                    if (p.Length < OpenedSize) throw new GuestProcessException("EPROTO", $"kwtty: an OPENED frame of {p.Length} bytes");
                    ReadOnlySpan<byte> s = p.Span;
                    ushort version = BinaryPrimitives.ReadUInt16LittleEndian(s);
                    if (version is < 1 or > Version) throw new GuestProcessException("EPROTO", $"kwtty: the guest chose version {version} (this client speaks 1 to {Version})");
                    return new(version, BinaryPrimitives.ReadUInt32LittleEndian(s[2..]), (int)BinaryPrimitives.ReadUInt32LittleEndian(s[6..]), BinaryPrimitives.ReadUInt32LittleEndian(s[10..]),
                        // On ATTACH only, and not from a guest from before it.
                        s.Length >= OpenedSize + 4 ? (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(s[OpenedSize..]), int.MaxValue) : null);
                }
                if (type == Error) throw RemoteError(p.Span);
                if (type is Data or Exit || (flags & FlagCritical) != 0)
                    throw new GuestProcessException("EPROTO", $"kwtty: frame type {type} before OPENED");
            }
            int n;
            try
            {
                n = await conn.ReadAsync(buf, ct).ConfigureAwait(false);
            }
            catch (VsockException e)
            {
                throw new GuestProcessException("ECONNRESET", "kwtty: the connection was reset before OPENED", e);
            }
            if (n == 0) throw new GuestProcessException("ECONNRESET", "kwtty: the guest closed the connection before OPENED");
            parser.Push(buf.AsSpan(0, n));
        }
    }

    /// <summary>Connects (retrying while the guest's server is not up yet), sends OPEN, and waits for OPENED (openSession).</summary>
    static async Task<(VsockConnection Conn, FrameParser Parser, OpenedInfo Opened)> OpenSessionAsync(VsockHost vsock, byte[] payload, uint port, TimeSpan timeout, CancellationToken ct)
    {
        byte[] open = Frame(Open, payload);
        DateTime deadline = DateTime.UtcNow + timeout;
        VsockConnection conn = await ConnectRetry(vsock, port, deadline, ct).ConfigureAwait(false);
        var parser = new FrameParser();
        try
        {
            _ = conn.Write(open);
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(Max(deadline - DateTime.UtcNow, TimeSpan.FromMilliseconds(1)));
            try
            {
                OpenedInfo info = await ReadOpenedInfo(conn, parser, new byte[16 * 1024], openCts.Token).ConfigureAwait(false);
                return (conn, parser, info);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw TimedOut(port);
            }
        }
        catch
        {
            conn.Reset();
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="file"/> with <paramref name="args"/> on a new pty
    /// in the guest (no file: the user's login shell) (spawnPty). Throws a
    /// <see cref="GuestProcessException"/>: EREMOTE with the guest's message
    /// (a failed exec or chdir: <see cref="GuestProcessException.Stage"/>),
    /// ETIMEDOUT, EPROTO, ECONNRESET, ECONNABORTED. <paramref name="cancellationToken"/>
    /// aborts the opening, and afterwards kills the program.
    /// </summary>
    public static async Task<GuestPty> SpawnPtyAsync(VsockHost vsock, string? file = null, IReadOnlyList<string>? args = null, GuestPtyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vsock);
        options ??= new GuestPtyOptions();
        (string, TimeSpan?)? detach = options.Detachable ? (NewSessionId(), options.DetachTimeout) : null;
        byte[] payload = EncodeOpen(file, args ?? [], EncodeSize(options.Columns, options.Rows, options.XPixel, options.YPixel), options.Term, options.Environment,
            options.WorkingDirectory, false, options.User, detach);
        (VsockConnection conn, FrameParser parser, OpenedInfo opened) = await OpenSessionAsync(vsock, payload, options.Port, options.ConnectTimeout, cancellationToken).ConfigureAwait(false);
        // A guest without DETACH ignored the option: an ordinary session.
        string? id = detach is (string sid, _) && (opened.Features & FeatureDetach) != 0 ? sid : null;
        return new GuestPty(vsock, conn, parser, opened, options.Columns, options.Rows, id, options.MaxOutputBytes).Start<GuestPty>(options.Timeout, cancellationToken);
    }

    /// <summary>
    /// Takes over a detachable session by its id (attachPty): the same
    /// program, pid and pty; with <see cref="GuestAttachOptions.Replay"/> its
    /// output starts with the session's recent output. A connection that still
    /// had the session is closed (its <see cref="GuestPty"/> ends <see cref="TtyEndKind.Lost"/>).
    /// Throws ENOENT when there is no such session (never spawned, ended, or
    /// hung up after its detach timeout) or the guest cannot reattach.
    /// </summary>
    public static Task<GuestPty> AttachPtyAsync(VsockHost vsock, string sessionId, GuestAttachOptions? options = null, CancellationToken cancellationToken = default) =>
        AttachAsync(vsock, sessionId, null, options, cancellationToken);

    /// <summary>Takes over a detachable session as a snapshot recorded it, at its saved size unless the options give one.</summary>
    public static Task<GuestPty> AttachPtyAsync(VsockHost vsock, TtySessionSnapshot session, GuestAttachOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return AttachAsync(vsock, session.Id, session, options, cancellationToken);
    }

    static async Task<GuestPty> AttachAsync(VsockHost vsock, string id, TtySessionSnapshot? saved, GuestAttachOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vsock);
        options ??= new GuestAttachOptions();
        int cols = options.Columns ?? saved?.Columns ?? 80, rows = options.Rows ?? saved?.Rows ?? 24;
        byte[] payload = EncodeAttach(id, EncodeSize(cols, rows, options.XPixel, options.YPixel), options.Replay);
        (VsockConnection, FrameParser, OpenedInfo) s;
        try
        {
            s = await OpenSessionAsync(vsock, payload, options.Port, options.ConnectTimeout, ct).ConfigureAwait(false);
        }
        catch (GuestProcessException e) when (e.Code == "EREMOTE" && e.Message.StartsWith("kwtty: ENOENT:", StringComparison.Ordinal))
        {
            throw new GuestProcessException("ENOENT", e.Message, e);
        }
        catch (GuestProcessException e) when (e.Code == "EREMOTE" && e.Message == "kwtty: unknown critical OPEN option")
        {
            throw new GuestProcessException("ENOENT", "kwtty: the guest's kwtty cannot reattach sessions (it is older than ATTACH)", e);
        }
        return new GuestPty(vsock, s.Item1, s.Item2, s.Item3, cols, rows, id, options.MaxOutputBytes).Start<GuestPty>(options.Timeout, ct);
    }

    /// <summary>
    /// Runs <paramref name="file"/> with <paramref name="args"/> on pipes
    /// (spawnSubprocess; no file: the user's login shell, reading stdin):
    /// stdin is written as it goes, stdout and stderr stream apart. Throws as
    /// <see cref="SpawnPtyAsync"/>.
    /// </summary>
    public static async Task<GuestSubprocess> SpawnSubprocessAsync(VsockHost vsock, string? file, IReadOnlyList<string>? args = null, GuestSpawnOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(vsock);
        options ??= new GuestSpawnOptions();
        if (options is GuestPtyOptions { Detachable: true }) throw new ArgumentException("kwtty: only a session on a pty can be detachable");
        byte[] payload = EncodeOpen(file, args ?? [], new byte[8], (options as GuestPtyOptions)?.Term, options.Environment, options.WorkingDirectory, true, options.User, null);
        (VsockConnection conn, FrameParser parser, OpenedInfo opened) = await OpenSessionAsync(vsock, payload, options.Port, options.ConnectTimeout, cancellationToken).ConfigureAwait(false);
        return new GuestSubprocess(conn, parser, opened, options.MaxOutputBytes).Start<GuestSubprocess>(options.Timeout, cancellationToken);
    }
}
