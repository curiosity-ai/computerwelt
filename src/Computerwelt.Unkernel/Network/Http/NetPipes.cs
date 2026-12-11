// Blocking streams over the stack's event-driven connections, for the HTTP
// interception session (HttpSession.cs), whose two pumps run on threads of
// their own as gvx's do (src/Gvx.Netbackend/HttpProxy/HttpStreams.cs is the
// counterpart there, over gvisor's blocking endpoints).
//
// GuestPipe is the guest's side: the stack writes the guest's bytes into it
// (INetConnection, on the loop) and the session reads them; what the session
// writes goes to the guest as OnData, held back while the guest's send queue
// is full (Pause). UpstreamPipe is a connection the session opens through the
// inner backend (INetConnectionEvents): its methods are posted to the loop,
// as the backend contract asks, and its reads pause the backend when the
// session falls behind. Both keep the stack's flow control: a guest's window
// closes while the session has not read, and the guest's queue stops the
// upstream's reads.
using System.Net.Sockets;

namespace Computerwelt.Unkernel.Network;

/// <summary>Chunks of bytes, read in order by one blocking reader.</summary>
internal sealed class PipeQueue
{
    readonly object _lock = new();
    readonly Queue<ReadOnlyMemory<byte>> _chunks = new();
    int _offset;          // consumed bytes of the first chunk
    long _count;
    bool _eof;
    Exception? _error;
    TaskCompletionSource? _waiter;   // an async reader waiting for bytes

    void WakeLocked()
    {
        Monitor.PulseAll(_lock);
        TaskCompletionSource? w = _waiter;
        _waiter = null;
        w?.TrySetResult();
    }

    /// <summary>Bytes queued and not read.</summary>
    public long Count => Interlocked.Read(ref _count);

    public void Add(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_lock)
        {
            if (_eof || _error is not null) return;
            _chunks.Enqueue(data);
            Interlocked.Add(ref _count, data.Length);
            WakeLocked();
        }
    }

    /// <summary>No more bytes: reads return 0 once the queue is empty.</summary>
    public void End()
    {
        lock (_lock)
        {
            _eof = true;
            WakeLocked();
        }
    }

    /// <summary>Reads fail with <paramref name="error"/> (queued bytes are dropped).</summary>
    public void Fail(Exception error)
    {
        lock (_lock)
        {
            _error ??= error;
            _chunks.Clear();
            Interlocked.Exchange(ref _count, 0);
            WakeLocked();
        }
    }

    /// <summary>
    /// Waits for bytes (until <paramref name="deadline"/>, UTC; default: none) and copies
    /// what is there. 0 at the end; an empty buffer waits for data and returns 0.
    /// </summary>
    public int Read(Span<byte> dst, DateTime deadline)
    {
        lock (_lock)
        {
            while (_chunks.Count == 0 && !_eof && _error is null)
            {
                if (deadline == default)
                {
                    Monitor.Wait(_lock);
                    continue;
                }
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !Monitor.Wait(_lock, left) && DateTime.UtcNow >= deadline)
                    throw new IOException("timed out", new SocketException((int)SocketError.TimedOut));
            }
            return Take(dst);
        }
    }

    /// <summary>As <see cref="Read"/>, without blocking a thread while it waits.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> dst, DateTime deadline, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_chunks.Count > 0 || _eof || _error is not null) return Take(dst.Span);
                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }
            if (deadline == default)
            {
                await wait.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }
            TimeSpan left = deadline - DateTime.UtcNow;
            try
            {
                if (left <= TimeSpan.Zero) throw new TimeoutException();
                await wait.WaitAsync(left, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new IOException("timed out", new SocketException((int)SocketError.TimedOut));
            }
        }
    }

    // Copies what is queued (under the lock).
    int Take(Span<byte> dst)
    {
        {
            if (_error is not null) throw _error as IOException ?? new IOException(_error.Message, _error);
            if (dst.IsEmpty || _chunks.Count == 0) return 0;
            int n = 0;
            while (n < dst.Length && _chunks.Count > 0)
            {
                ReadOnlySpan<byte> c = _chunks.Peek().Span[_offset..];
                int k = Math.Min(c.Length, dst.Length - n);
                c[..k].CopyTo(dst[n..]);
                n += k;
                _offset += k;
                if (_offset == _chunks.Peek().Length)
                {
                    _chunks.Dequeue();
                    _offset = 0;
                }
            }
            Interlocked.Add(ref _count, -n);
            return n;
        }
    }
}

/// <summary>A stream over a byte queue for reads, with a pluggable write side.</summary>
internal abstract class PipeStream : Stream
{
    protected readonly PipeQueue In = new();

    /// <summary>The read deadline (UTC); default: none.</summary>
    public DateTime ReadDeadline { get; set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = In.Read(buffer, ReadDeadline);
        if (n > 0) Consumed();
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int n = await In.ReadAsync(buffer, ReadDeadline, cancellationToken).ConfigureAwait(false);
        if (n > 0) Consumed();
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Bytes were read: flow control may open.</summary>
    protected abstract void Consumed();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>
/// The guest's end of an intercepted connection: the stack's <see cref="INetConnection"/>
/// (called on the loop) and the session's stream.
/// </summary>
internal sealed class GuestPipe(INetConnectionEvents ev) : PipeStream, INetConnection
{
    readonly object _lock = new();
    bool _paused, _closed, _ended;

    /// <summary>Called once when the stack destroys the connection (no events follow).</summary>
    public Action? Destroyed { get; set; }

    // --- INetConnection: the guest's bytes, on the loop ---

    void INetConnection.Write(ReadOnlyMemory<byte> data) => In.Add(data);

    void INetConnection.End() => In.End();

    void INetConnection.Destroy()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            Monitor.PulseAll(_lock);
        }
        In.Fail(new IOException("the guest reset the connection"));
        Destroyed?.Invoke();
    }

    void INetConnection.Pause()
    {
        lock (_lock) _paused = true;
    }

    void INetConnection.Resume()
    {
        lock (_lock)
        {
            _paused = false;
            Monitor.PulseAll(_lock);
        }
    }

    long INetConnection.Buffered => In.Count;

    // --- the session's side ---

    protected override void Consumed() => ev.OnDrain();

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty) return;
        lock (_lock)
        {
            while (_paused && !_closed) Monitor.Wait(_lock);
            if (_closed || _ended) throw new IOException("the guest connection is closed");
        }
        ev.OnData(buffer.ToArray());
    }

    /// <summary>Half-closes toward the guest (FIN once queued bytes are sent).</summary>
    public void EndWrite()
    {
        lock (_lock)
        {
            if (_closed || _ended) return;
            _ended = true;
        }
        ev.OnEnd();
    }

    /// <summary>The session is over: a clean close (FIN), or a reset with <paramref name="error"/>.</summary>
    public void Close(Exception? error)
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            Monitor.PulseAll(_lock);
        }
        In.Fail(new IOException("closed"));
        ev.OnClose(error);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Close(null);
        base.Dispose(disposing);
    }
}

/// <summary>A connection the session opened through the inner backend, as a blocking stream.</summary>
internal sealed class UpstreamPipe : PipeStream, INetConnectionEvents
{
    const long High = 1 << 20, Low = 256 << 10;

    readonly NetLoop _loop;
    readonly object _lock = new();
    INetConnection? _conn;
    TaskCompletionSource? _drained;   // an async writer waiting for the backlog to fall
    TaskCompletionSource? _opened;    // OpenAsync waiting for the connection
    bool _connected, _closed, _pausedUp;
    Exception? _error;
    long _pending, _unsent;     // bytes posted to the loop and not yet written; the connection's Buffered

    UpstreamPipe(NetLoop loop) => _loop = loop;

    /// <summary>Opens <paramref name="remote"/> through <paramref name="backend"/> and waits for it; throws <see cref="IOException"/> with the reason.</summary>
    public static UpstreamPipe Open(INetBackend backend, NetLoop loop, NetEndpoint remote, TimeSpan timeout)
    {
        UpstreamPipe p = Start(backend, loop, remote);
        lock (p._lock)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (!p._connected && p._error is null && !p._closed)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                Monitor.Wait(p._lock, left);
            }
            if (p._connected) return p;
        }
        throw p.Failed(remote);
    }

    /// <summary>
    /// <see cref="Open"/> without holding a thread while it connects (for SocketsHttpHandler's
    /// ConnectCallback, whose many concurrent connects would otherwise starve the thread pool).
    /// </summary>
    public static async Task<UpstreamPipe> OpenAsync(INetBackend backend, NetLoop loop, NetEndpoint remote, TimeSpan timeout, CancellationToken ct)
    {
        var p = new UpstreamPipe(loop) { _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        Start(backend, loop, remote, p);
        try
        {
            await p._opened.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
        }
        lock (p._lock)
        {
            if (p._connected) return p;
        }
        ct.ThrowIfCancellationRequested();
        throw p.Failed(remote);
    }

    IOException Failed(NetEndpoint remote)
    {
        Exception? err = _error;
        Dispose();
        return new IOException(err is null ? $"connect {remote}: timed out" : $"connect {remote}: {err.Message}", err);
    }

    static UpstreamPipe Start(INetBackend backend, NetLoop loop, NetEndpoint remote, UpstreamPipe? pipe = null)
    {
        UpstreamPipe p = pipe ?? new UpstreamPipe(loop);
        loop.Post(() =>
        {
            lock (p._lock)
            {
                if (p._closed) return;
            }
            INetConnection c = backend.Connect(remote, p);
            lock (p._lock)
            {
                p._conn = c;
                if (p._closed) c.Destroy();
            }
        });
        return p;
    }

    // --- events from the backend: any thread ---

    void INetConnectionEvents.OnConnect()
    {
        lock (_lock)
        {
            _connected = true;
            Monitor.PulseAll(_lock);
        }
        _opened?.TrySetResult();
    }

    void INetConnectionEvents.OnData(ReadOnlyMemory<byte> data)
    {
        In.Add(data);
        if (In.Count < High) return;
        lock (_lock)
        {
            if (_pausedUp || _closed) return;
            _pausedUp = true;
        }
        _loop.Post(() => _conn?.Pause());
    }

    void INetConnectionEvents.OnEnd() => In.End();

    void INetConnectionEvents.OnDrain() => _loop.Post(Refresh);

    void INetConnectionEvents.OnClose(Exception? error)
    {
        lock (_lock)
        {
            _error ??= error;
            _closed = true;
            WakeWritersLocked();
        }
        _opened?.TrySetResult();
        if (error is null) In.End();
        else In.Fail(new IOException(error.Message, error));
    }

    void Refresh()
    {
        long b = _conn?.Buffered ?? 0;
        lock (_lock)
        {
            _unsent = b;
            WakeWritersLocked();
        }
    }

    void WakeWritersLocked()
    {
        Monitor.PulseAll(_lock);
        TaskCompletionSource? d = _drained;
        _drained = null;
        d?.TrySetResult();
    }

    // --- the session's side ---

    protected override void Consumed()
    {
        if (In.Count > Low) return;
        lock (_lock)
        {
            if (!_pausedUp || _closed) return;
            _pausedUp = false;
        }
        _loop.Post(() => _conn?.Resume());
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty) return;
        Post(buffer.ToArray());
        lock (_lock)
        {
            while (_pending + _unsent > High && !_closed) Monitor.Wait(_lock);
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return;
        Post(buffer.ToArray());
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (_pending + _unsent <= High || _closed) return;
                _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _drained.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    void Post(byte[] copy)
    {
        lock (_lock)
        {
            if (_closed) throw new IOException("the upstream connection is closed" + (_error is null ? "" : ": " + _error.Message));
            _pending += copy.Length;
        }
        _loop.Post(() =>
        {
            INetConnection? c = _conn;
            c?.Write(copy);
            long b = c?.Buffered ?? 0;
            lock (_lock)
            {
                _pending -= copy.Length;
                _unsent = b;
                WakeWritersLocked();
            }
        });
    }

    /// <summary>Half-closes toward the upstream.</summary>
    public void EndWrite() => _loop.Post(() => _conn?.End());

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            bool was;
            lock (_lock)
            {
                was = _closed;
                _closed = true;
                WakeWritersLocked();
            }
            In.Fail(new IOException("closed"));
            if (!was) _loop.Post(() => _conn?.Destroy());
        }
        base.Dispose(disposing);
    }
}

/// <summary>Reads <paramref name="prefix"/> first, then <paramref name="inner"/>; writes go to <paramref name="inner"/>.</summary>
internal sealed class ReplayStream(byte[] prefix, Stream inner) : Stream
{
    int _at;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_at < prefix.Length)
        {
            int n = Math.Min(buffer.Length, prefix.Length - _at);
            prefix.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        return inner.Read(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count)));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        inner.Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        inner.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
