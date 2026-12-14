// HTTP/2 (RFC 9113) for the guest side of HTTP interception: one intercepted
// TLS connection whose guest chose h2 in ALPN (HttpInterceptionOptions.Http2).
// gvx has no HTTP/2; this is new, and written against the RFC and the known
// attacks on HTTP/2 servers.
//
// Shape: the session's thread reads frames and does everything a frame asks
// that needs no waiting (HPACK decoding, validation, flow-control accounting);
// a second thread writes frames, coalescing what is queued into few TLS
// writes; each request stream is an async task that decides the request with
// the same rules as HTTP/1.1 (CompiledHttpRules, on HPACK-decoded fields) and
// sends it upstream through an HttpMessageInvoker over SocketsHttpHandler,
// whose every connection is opened through the network's inner backend (so
// Hosts, RouteTo and DirectBackend's loopback rule apply as on the HTTP/1.1
// path), validated against the same roots, HTTP/2 when the origin offers it
// in ALPN and HTTP/1.1 when it does not.
//
// One host per connection, as for HTTP/1.1: a stream whose :authority (or
// Host) is not the TLS server name, or names another port, is answered 421
// on that stream; the connection goes on.
//
// Limits, and the attacks they answer:
// - Concurrent streams (SETTINGS_MAX_CONCURRENT_STREAMS) count running
//   stream tasks, not protocol state: a stream the guest reset holds its slot
//   until its upstream request has ended, so open-and-reset (CVE-2023-44487,
//   "rapid reset") cannot pile up upstream work. A stream over the limit is
//   refused (REFUSED_STREAM).
// - Frames that cost work and carry nothing (PING, SETTINGS, PRIORITY,
//   RST_STREAM from the guest, empty DATA and CONTINUATION, unknown types,
//   refused streams) spend tokens of a bucket (1000, refilled at 200 a
//   second); an empty bucket is GOAWAY ENHANCE_YOUR_CALM (CVE-2019-9512 ping
//   flood, 9515 settings flood, 9518 empty frames, rapid reset again).
// - Frames this end must answer queue at most 4096 deep before the guest
//   reads (CVE-2019-9512/9515: a peer that sends but never reads).
// - A header block (HEADERS and its CONTINUATIONs) is at most twice
//   Limits.MaxHeaderBytes compressed and 256 frames, else GOAWAY
//   ENHANCE_YOUR_CALM (CVE-2024-27316 and kin, "CONTINUATION flood"); the
//   decoded list is bounded by Limits.MaxHeaderBytes and MaxHeaders (431),
//   advertised as SETTINGS_MAX_HEADER_LIST_SIZE; HPACK's table is 4096 bytes
//   (Hpack.cs: the "HPACK bomb", CVE-2016-6581).
// - Receive windows: 256 KiB a stream, 1 MiB the connection, given back as
//   the upstream reads, so request bodies buffered here are bounded by the
//   connection window. A frame past a window is FLOW_CONTROL_ERROR.
// - Send side: response DATA waits for the guest's windows, and for at most
//   1 MiB queued to the writer, so a guest that does not read (or opens huge
//   windows and then stops) holds the upstream back rather than this
//   process's memory (CVE-2019-9517, "internal data buffering").
// - Frames over 16384 bytes (SETTINGS_MAX_FRAME_SIZE) are FRAME_SIZE_ERROR;
//   stream ids must rise; PUSH_PROMISE from a client, a CONTINUATION out of
//   place, a zero WINDOW_UPDATE, a window past 2^31-1 are protocol errors.
// - Idle: a connection with no stream for 300 s gets GOAWAY; the preface and
//   first SETTINGS must arrive within Limits.HeaderTimeout.
//
// Not served: server push, CONNECT and extended CONNECT (RFC 8441, so no
// WebSocket over HTTP/2: the guest falls back to HTTP/1.1, where it is
// relayed), and request trailers (a stream that sends them is reset).
// Priorities are accepted and ignored, as RFC 9113 allows.
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>A connection error: GOAWAY with this code.</summary>
internal sealed class Http2Error(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>The fixed parameters of one HTTP/2 session.</summary>
internal sealed class Http2Options
{
    public required CompiledHttpRules Rules;

    /// <summary>The host every stream must name (lower case): the TLS server name.</summary>
    public required string Host;

    /// <summary>The port the guest connected to.</summary>
    public required int Port;

    public required int MaxStreams;

    /// <summary>The upstream: a handler whose connections go through the inner backend.</summary>
    public required HttpMessageInvoker Upstream;

    public required Action<HttpAuditRecord> Record;
    public required Action<string> Log;
    public required TimeSpan SecretTimeout;
    public required Action<DateTime> SetReadDeadline;
    public required Action CloseGuestWrite;
}

/// <summary>One HTTP/2 guest connection.</summary>
internal sealed class Http2Session
{
    // Frame types, flags, settings and error codes (RFC 9113 6, 7).
    internal const byte Data = 0, Headers = 1, Priority = 2, RstStream = 3, Settings = 4, PushPromise = 5, Ping = 6, GoAway = 7, WindowUpdate = 8, Continuation = 9;
    internal const byte EndStream = 0x1, Ack = 0x1, EndHeaders = 0x4, Padded = 0x8, PriorityFlag = 0x20;
    internal const int NoError = 0, ProtocolError = 1, InternalError = 2, FlowControlError = 3, StreamClosed = 5, FrameSizeError = 6,
        RefusedStream = 7, Cancel = 8, CompressionError = 9, EnhanceYourCalm = 11;

    internal const int MaxFrame = 16384;
    internal const int StreamWindow = 256 << 10;
    internal const int ConnectionWindow = 1 << 20;
    internal const int HeaderTableSize = 4096;
    internal const int MaxQueuedFrames = 4096;
    internal const long MaxQueuedBytes = 1 << 20;
    internal const int MaxHeaderFrames = 256;
    internal const double Burst = 1000, Refill = 200;
    const int IdleSeconds = 300;
    const int MaxSecretBytes = 8 << 10;
    static readonly byte[] s_preface = "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8.ToArray();

    sealed class Stream2
    {
        public required int Id;
        public required CancellationTokenSource Cts;
        public RequestBody? Body;
        public int RecvWindow = StreamWindow;
        public int RecvUnacked;
        public long SendWindow;
        public bool EndStreamRemote;
        public bool Done;       // the task ended: data for it is dropped
        public bool Reset;      // a RST_STREAM went either way
        public long Declared = -1;
        public long Received;
    }

    /// <summary>A request as validated: its fields copied out of the decoder's buffer.</summary>
    sealed class Request
    {
        public required byte[] Buf;
        public required HeaderRange[] Fields;   // regular fields, then a synthetic host when none was sent
        public int Count;
        public string Method = "";
        public string Authority = "";
        public int PathStart, PathLength, QueryEnd;
        public int Status;        // nonzero: answer it here with this
        public string Reason = "";
    }

    readonly Stream _guest;
    readonly Http2Options _o;
    readonly HpackDecoder _hpack = new(HeaderTableSize);
    readonly HpackFields _fields = new();
    readonly object _mu = new();
    readonly Dictionary<int, Stream2> _streams = [];
    readonly CancellationTokenSource _cts = new();
    readonly HttpLimits _limits;
    int _lastStreamId;
    int _running;
    long _connSendWindow = 65535;
    int _peerInitialWindow = 65535;
    int _connRecvWindow = 65535;
    int _connUnacked;
    bool _peerGoAway;
    int _reader;
    TaskCompletionSource _windowChanged = NewSignal();

    // The writer.
    readonly object _outLock = new();
    readonly Queue<(byte[] Buf, int Length, bool Pooled)> _out = new();
    long _outBytes;
    bool _writerStop;
    Exception? _writeError;

    // The header block being assembled.
    byte[] _hb = ArrayPool<byte>.Shared.Rent(4096);
    int _hbLen, _hbStream, _hbFrames;
    bool _hbEndStream, _hbBadPriority;

    // The calm bucket.
    double _tokens = Burst;
    long _tokensAt = Environment.TickCount64;

    public Http2Session(Stream guest, Http2Options o)
    {
        _guest = guest;
        _o = o;
        _limits = o.Rules.Limits;
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Serves the connection until it ends; closes nothing it does not own.</summary>
    public void Run()
    {
        var writer = new Thread(WriterLoop, 256 << 10) { IsBackground = true, Name = "net-http2-write" };
        writer.UnsafeStart();
        try
        {
            Serve();
        }
        catch (Http2Error e)
        {
            Error($"HTTP/2 connection error {e.Code}: {e.Message}");
            QueueGoAway(e.Code, e.Message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            if (e is IOException { InnerException: System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut } })
                QueueGoAway(NoError, "idle");
        }
        catch (Exception e)
        {
            // A bug ends this connection only.
            _o.Log($"[net] http2: {e.GetType().Name}: {e.Message}");
            QueueGoAway(InternalError, "");
        }
        finally
        {
            Shutdown(writer);
        }
    }

    void Shutdown(Thread writer)
    {
        _cts.Cancel();
        Stream2[] all;
        lock (_mu) all = [.. _streams.Values];
        foreach (Stream2 st in all) st.Body?.Fail(new IOException("the connection ended"));
        // Stream tasks end promptly once cancelled; wait a bounded time so their last frames are queued.
        DateTime until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _running) > 0 && DateTime.UtcNow < until) Thread.Sleep(5);
        lock (_outLock)
        {
            _writerStop = true;
            Monitor.PulseAll(_outLock);
        }
        writer.Join(TimeSpan.FromSeconds(10));
        try
        {
            _o.CloseGuestWrite();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or AggregateException)
        {
        }
        lock (_outLock)
        {
            while (_out.TryDequeue(out var f))
            {
                if (f.Pooled) ArrayPool<byte>.Shared.Return(f.Buf);
            }
        }
        _fields.Dispose();
        ArrayPool<byte>.Shared.Return(_hb);
        _hb = [];
    }

    void Error(string reason) => _o.Record(new HttpAuditRecord("error", "https", "", _o.Host, _o.Port, "", "", 0, reason));

    // --- reading ---------------------------------------------------------------

    void Serve()
    {
        _reader = Environment.CurrentManagedThreadId;
        _o.SetReadDeadline(DateTime.UtcNow.AddSeconds(_limits.HeaderTimeoutSeconds));
        Span<byte> pre = stackalloc byte[24];
        _guest.ReadExactly(pre);
        if (!pre.SequenceEqual(s_preface)) throw new Http2Error(ProtocolError, "not the HTTP/2 connection preface");
        // Our settings, and the connection window raised to ConnectionWindow.
        byte[] settings = new byte[9 + 5 * 6 + 9 + 4];
        int n = FrameHeader(settings, 5 * 6, Settings, 0, 0);
        n = Setting(settings, n, 1, HeaderTableSize);
        n = Setting(settings, n, 2, 0);
        n = Setting(settings, n, 3, (uint)_o.MaxStreams);
        n = Setting(settings, n, 4, StreamWindow);
        n = Setting(settings, n, 6, (uint)_limits.MaxHeaderBytes);
        n += FrameHeader(settings.AsSpan(n), 4, WindowUpdate, 0, 0);
        BinaryPrimitives.WriteUInt32BigEndian(settings.AsSpan(n), ConnectionWindow - 65535);
        _connRecvWindow = ConnectionWindow;
        Enqueue(settings, settings.Length, false, control: false);

        byte[] payload = ArrayPool<byte>.Shared.Rent(MaxFrame);
        try
        {
            Span<byte> head = stackalloc byte[9];
            bool first = true;
            while (true)
            {
                if (!first) _o.SetReadDeadline(Volatile.Read(ref _running) == 0 && _hbStream == 0 ? DateTime.UtcNow.AddSeconds(IdleSeconds) : default);
                int got = ReadAtLeast(head);
                if (got == 0) return;
                int len = (head[0] << 16) | (head[1] << 8) | head[2];
                byte type = head[3], flags = head[4];
                int sid = (int)(BinaryPrimitives.ReadUInt32BigEndian(head[5..]) & 0x7FFFFFFF);
                if (len > MaxFrame) throw new Http2Error(FrameSizeError, $"a frame of {len} bytes (SETTINGS_MAX_FRAME_SIZE is {MaxFrame})");
                _guest.ReadExactly(payload.AsSpan(0, len));
                if (first)
                {
                    if (type != Settings || (flags & Ack) != 0) throw new Http2Error(ProtocolError, "the first frame is not SETTINGS");
                    first = false;
                }
                if (_hbStream != 0 && (type != Continuation || sid != _hbStream)) throw new Http2Error(ProtocolError, "a frame inside a header block");
                Dispatch(type, flags, sid, payload.AsSpan(0, len));
                if (_writeError is not null) throw new IOException("writing to the guest failed", _writeError);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    // A frame header: 0 at a clean end before it, else the 9 bytes.
    int ReadAtLeast(Span<byte> head)
    {
        int got = 0;
        while (got < head.Length)
        {
            int k = _guest.Read(head[got..]);
            if (k == 0)
            {
                if (got == 0) return 0;
                throw new EndOfStreamException("the guest closed inside a frame");
            }
            got += k;
        }
        return got;
    }

    void Dispatch(byte type, byte flags, int sid, ReadOnlySpan<byte> p)
    {
        switch (type)
        {
            case Data:
                OnData(flags, sid, p);
                break;
            case Headers:
                OnHeaders(flags, sid, p);
                break;
            case Continuation:
                if (_hbStream == 0) throw new Http2Error(ProtocolError, "CONTINUATION without HEADERS");
                if (p.Length == 0) Spend(1);
                Append(p);
                if ((flags & EndHeaders) != 0) CompleteHeaders();
                break;
            case Priority:
                if (sid == 0) throw new Http2Error(ProtocolError, "PRIORITY on stream 0");
                Spend(1);
                if (p.Length != 5) ResetStream(sid, FrameSizeError);
                else if ((int)(BinaryPrimitives.ReadUInt32BigEndian(p) & 0x7FFFFFFF) == sid) ResetStream(sid, ProtocolError);
                break;
            case RstStream:
                if (p.Length != 4) throw new Http2Error(FrameSizeError, "RST_STREAM of the wrong size");
                if (sid == 0 || sid > _lastStreamId) throw new Http2Error(ProtocolError, "RST_STREAM on an idle stream");
                Spend(1);
                OnReset(sid);
                break;
            case Settings:
                OnSettings(flags, sid, p);
                break;
            case PushPromise:
                throw new Http2Error(ProtocolError, "PUSH_PROMISE from a client");
            case Ping:
                if (sid != 0) throw new Http2Error(ProtocolError, "PING on a stream");
                if (p.Length != 8) throw new Http2Error(FrameSizeError, "PING of the wrong size");
                Spend(1);
                if ((flags & Ack) == 0)
                {
                    byte[] f = new byte[17];
                    FrameHeader(f, 8, Ping, Ack, 0);
                    p.CopyTo(f.AsSpan(9));
                    Enqueue(f, f.Length, false, control: true);
                }
                break;
            case GoAway:
                if (sid != 0) throw new Http2Error(ProtocolError, "GOAWAY on a stream");
                if (p.Length < 8) throw new Http2Error(FrameSizeError, "GOAWAY too short");
                _peerGoAway = true;
                break;
            case WindowUpdate:
                OnWindowUpdate(sid, p);
                break;
            default:
                // Unknown frame types are ignored (RFC 9113 5.5), at a price.
                Spend(1);
                break;
        }
    }

    /// <summary>Spends calm tokens; none left is a connection error.</summary>
    void Spend(double n)
    {
        long now = Environment.TickCount64;
        _tokens = Math.Min(Burst, _tokens + (now - _tokensAt) * Refill / 1000);
        _tokensAt = now;
        _tokens -= n;
        if (_tokens < 0) throw new Http2Error(EnhanceYourCalm, "too many control frames, resets or empty frames");
    }

    void OnSettings(byte flags, int sid, ReadOnlySpan<byte> p)
    {
        if (sid != 0) throw new Http2Error(ProtocolError, "SETTINGS on a stream");
        if ((flags & Ack) != 0)
        {
            if (p.Length != 0) throw new Http2Error(FrameSizeError, "a SETTINGS ACK with a payload");
            return;
        }
        if (p.Length % 6 != 0) throw new Http2Error(FrameSizeError, "SETTINGS of the wrong size");
        Spend(1);
        for (int i = 0; i < p.Length; i += 6)
        {
            int id = BinaryPrimitives.ReadUInt16BigEndian(p[i..]);
            uint v = BinaryPrimitives.ReadUInt32BigEndian(p[(i + 2)..]);
            switch (id)
            {
                case 2:
                    if (v > 1) throw new Http2Error(ProtocolError, "SETTINGS_ENABLE_PUSH above 1");
                    break;
                case 4:
                    if (v > int.MaxValue) throw new Http2Error(FlowControlError, "SETTINGS_INITIAL_WINDOW_SIZE above 2^31-1");
                    lock (_mu)
                    {
                        long delta = (long)v - _peerInitialWindow;
                        foreach (Stream2 st in _streams.Values)
                        {
                            st.SendWindow += delta;
                            if (st.SendWindow > int.MaxValue) throw new Http2Error(FlowControlError, "a stream window above 2^31-1");
                        }
                        _peerInitialWindow = (int)v;
                        SignalLocked();
                    }
                    break;
                case 5:
                    if (v < MaxFrame || v > 0xFFFFFF) throw new Http2Error(ProtocolError, "SETTINGS_MAX_FRAME_SIZE out of range");
                    // Frames sent here stay at 16384 whatever the guest allows.
                    break;
            }
        }
        byte[] ack = new byte[9];
        FrameHeader(ack, 0, Settings, Ack, 0);
        Enqueue(ack, 9, false, control: true);
    }

    void OnWindowUpdate(int sid, ReadOnlySpan<byte> p)
    {
        if (p.Length != 4) throw new Http2Error(FrameSizeError, "WINDOW_UPDATE of the wrong size");
        int inc = (int)(BinaryPrimitives.ReadUInt32BigEndian(p) & 0x7FFFFFFF);
        lock (_mu)
        {
            if (sid == 0)
            {
                if (inc == 0) throw new Http2Error(ProtocolError, "a zero WINDOW_UPDATE");
                _connSendWindow += inc;
                if (_connSendWindow > int.MaxValue) throw new Http2Error(FlowControlError, "the connection window above 2^31-1");
                SignalLocked();
                return;
            }
            if (!_streams.TryGetValue(sid, out Stream2? st))
            {
                if (sid > _lastStreamId) throw new Http2Error(ProtocolError, "WINDOW_UPDATE on an idle stream");
                return;
            }
            if (inc == 0)
            {
                ResetLocked(st, ProtocolError);
                return;
            }
            st.SendWindow += inc;
            if (st.SendWindow > int.MaxValue)
            {
                ResetLocked(st, FlowControlError);
                return;
            }
            SignalLocked();
        }
    }

    void OnReset(int sid)
    {
        lock (_mu)
        {
            if (!_streams.TryGetValue(sid, out Stream2? st)) return;
            st.Reset = true;
            st.EndStreamRemote = true;
            st.Cts.Cancel();
            st.Body?.Fail(new IOException("the guest reset the stream"));
            SignalLocked();
        }
    }

    void OnData(byte flags, int sid, ReadOnlySpan<byte> p)
    {
        if (sid == 0) throw new Http2Error(ProtocolError, "DATA on stream 0");
        ReadOnlySpan<byte> data = Unpad(flags, p);
        int len = p.Length;
        lock (_mu)
        {
            if (len > _connRecvWindow) throw new Http2Error(FlowControlError, "DATA past the connection window");
            _connRecvWindow -= len;
            if (!_streams.TryGetValue(sid, out Stream2? st) || st.EndStreamRemote)
            {
                if (sid > _lastStreamId) throw new Http2Error(ProtocolError, "DATA on an idle stream");
                GiveBackLocked(null, len);
                if (st is not null && !st.Reset) ResetLocked(st, StreamClosed);
                return;
            }
            if (len > st.RecvWindow)
            {
                GiveBackLocked(null, len);
                ResetLocked(st, FlowControlError);
                return;
            }
            st.RecvWindow -= len;
            if (data.Length == 0 && (flags & EndStream) == 0) Spend(1);
            // Padding is given back at once; data when the upstream has read it.
            GiveBackLocked(st, len - data.Length);
            st.Received += data.Length;
            if (st.Declared >= 0 && (st.Received > st.Declared || (flags & EndStream) != 0 && st.Received != st.Declared))
            {
                GiveBackLocked(null, data.Length);
                ResetLocked(st, ProtocolError);
                return;
            }
            if (st.Body is null || st.Done) GiveBackLocked(st, data.Length);
            else if (data.Length > 0) st.Body.Add(data.ToArray());
            if ((flags & EndStream) != 0)
            {
                st.EndStreamRemote = true;
                st.Body?.End();
            }
        }
    }

    static ReadOnlySpan<byte> Unpad(byte flags, ReadOnlySpan<byte> p)
    {
        if ((flags & Padded) == 0) return p;
        if (p.Length < 1 || p[0] >= p.Length) throw new Http2Error(ProtocolError, "padding past the frame");
        return p[1..^p[0]];
    }

    void OnHeaders(byte flags, int sid, ReadOnlySpan<byte> p)
    {
        if (sid == 0) throw new Http2Error(ProtocolError, "HEADERS on stream 0");
        ReadOnlySpan<byte> frag = Unpad(flags, p);
        _hbBadPriority = false;
        if ((flags & PriorityFlag) != 0)
        {
            if (frag.Length < 5) throw new Http2Error(FrameSizeError, "HEADERS too short for its priority");
            _hbBadPriority = (int)(BinaryPrimitives.ReadUInt32BigEndian(frag) & 0x7FFFFFFF) == sid;
            frag = frag[5..];
        }
        _hbStream = sid;
        _hbEndStream = (flags & EndStream) != 0;
        _hbLen = 0;
        _hbFrames = 0;
        Append(frag);
        if ((flags & EndHeaders) != 0) CompleteHeaders();
    }

    void Append(ReadOnlySpan<byte> frag)
    {
        if (++_hbFrames > MaxHeaderFrames) throw new Http2Error(EnhanceYourCalm, $"a header block of more than {MaxHeaderFrames} frames");
        if (_hbLen + frag.Length > 2 * _limits.MaxHeaderBytes) throw new Http2Error(EnhanceYourCalm, "a header block too large to decode");
        if (_hbLen + frag.Length > _hb.Length)
        {
            byte[] nb = ArrayPool<byte>.Shared.Rent(Math.Max(_hb.Length * 2, _hbLen + frag.Length));
            _hb.AsSpan(0, _hbLen).CopyTo(nb);
            ArrayPool<byte>.Shared.Return(_hb);
            _hb = nb;
        }
        frag.CopyTo(_hb.AsSpan(_hbLen));
        _hbLen += frag.Length;
    }

    void CompleteHeaders()
    {
        int sid = _hbStream;
        _hbStream = 0;
        try
        {
            // Pseudo-header fields are not in MaxHeaders: room for the four.
            _hpack.Decode(_hb.AsSpan(0, _hbLen), _fields, _limits.MaxHeaders + 4, _limits.MaxHeaderBytes);
        }
        catch (HpackException e)
        {
            throw new Http2Error(CompressionError, e.Message);
        }
        if ((sid & 1) == 0) throw new Http2Error(ProtocolError, "a client stream with an even id");
        if (sid <= _lastStreamId)
        {
            lock (_mu)
            {
                // Trailers of an open request: not forwarded, so the stream is reset rather than cut short quietly.
                if (_streams.TryGetValue(sid, out Stream2? open) && !open.EndStreamRemote)
                {
                    if (!_hbEndStream) throw new Http2Error(ProtocolError, "a second HEADERS without END_STREAM");
                    open.EndStreamRemote = true;
                    open.Body?.Fail(new IOException("request trailers are not forwarded"));
                    ResetLocked(open, InternalError);
                    _o.Log($"[net] http2: stream {sid} sent request trailers, which are not forwarded: reset");
                }
            }
            return;
        }
        _lastStreamId = sid;
        if (_peerGoAway)
        {
            ResetStream(sid, RefusedStream);
            return;
        }
        if (_hbBadPriority)
        {
            ResetStream(sid, ProtocolError);
            return;
        }
        if (Volatile.Read(ref _running) >= _o.MaxStreams)
        {
            Spend(1);
            ResetStream(sid, RefusedStream);
            return;
        }
        Request? rq = Validate(out string? malformed);
        if (rq is null)
        {
            Error($"HTTP/2 stream {sid}: malformed request: {malformed}");
            ResetStream(sid, ProtocolError);
            return;
        }
        var st = new Stream2 { Id = sid, Cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token), EndStreamRemote = _hbEndStream };
        if (rq.Status == 0 && FindDeclared(rq) is long cl)
        {
            st.Declared = cl;
            if (_hbEndStream && cl != 0)
            {
                Error($"HTTP/2 stream {sid}: malformed request: content-length without the body");
                ResetStream(sid, ProtocolError);
                return;
            }
        }
        if (!_hbEndStream) st.Body = new RequestBody(this, st);
        lock (_mu)
        {
            st.SendWindow = _peerInitialWindow;
            _streams[sid] = st;
        }
        Interlocked.Increment(ref _running);
        _ = Task.Run(() => ServeStream(st, rq));
    }

    static long? FindDeclared(Request rq)
    {
        for (int i = 0; i < rq.Count; i++)
        {
            if (rq.Buf.AsSpan(rq.Fields[i].NameStart, rq.Fields[i].NameLength).SequenceEqual("content-length"u8))
            {
                HttpSyntax.TryParseDecimal(rq.Buf.AsSpan(rq.Fields[i].ValueStart, rq.Fields[i].ValueLength), out long v);
                return v;
            }
        }
        return null;
    }

    /// <summary>
    /// Checks the decoded fields (RFC 9113 8.1.1, 8.2, 8.3): null and a reason when malformed (a
    /// stream error), else the request, with a status to answer when it is refused here.
    /// </summary>
    Request? Validate(out string? malformed)
    {
        malformed = null;
        HpackFields f = _fields;
        // Room for the copy, and a synthetic "host" field (its value is one of the fields').
        byte[] buf = new byte[2 * f.Length + 4];
        f.Buffer.AsSpan(0, f.Length).CopyTo(buf);
        var rq = new Request { Buf = buf, Fields = new HeaderRange[f.Count + 1] };
        if (f.Overflow)
        {
            rq.Status = 431;
            rq.Reason = "header list too large";
            return rq;
        }
        int method = -1, scheme = -1, path = -1, authority = -1, host = -1;
        bool regular = false, sawLength = false;
        for (int i = 0; i < f.Count; i++)
        {
            ReadOnlySpan<byte> name = f.Name(i), value = f.Value(i);
            if (name.Length > 0 && name[0] == (byte)':')
            {
                if (regular) return Malformed(out malformed, "a pseudo-header after a regular field");
                ref int slot = ref method;
                if (name.SequenceEqual(":method"u8)) slot = ref method;
                else if (name.SequenceEqual(":scheme"u8)) slot = ref scheme;
                else if (name.SequenceEqual(":path"u8)) slot = ref path;
                else if (name.SequenceEqual(":authority"u8)) slot = ref authority;
                else return Malformed(out malformed, "an unknown pseudo-header");
                if (slot >= 0) return Malformed(out malformed, "a repeated pseudo-header");
                slot = i;
                continue;
            }
            regular = true;
            if (!HttpSyntax.IsToken(name) || name.IndexOfAnyInRange((byte)'A', (byte)'Z') >= 0) return Malformed(out malformed, "an invalid field name");
            if (!HttpSyntax.IsFieldValue(value)) return Malformed(out malformed, "an invalid field value");
            if (name.SequenceEqual("connection"u8) || name.SequenceEqual("keep-alive"u8) || name.SequenceEqual("proxy-connection"u8) ||
                name.SequenceEqual("transfer-encoding"u8) || name.SequenceEqual("upgrade"u8))
                return Malformed(out malformed, "a connection-specific field");
            if (name.SequenceEqual("te"u8) && !value.SequenceEqual("trailers"u8)) return Malformed(out malformed, "te other than trailers");
            if (name.SequenceEqual("content-length"u8))
            {
                if (sawLength || !HttpSyntax.TryParseDecimal(value, out _)) return Malformed(out malformed, "an invalid or repeated content-length");
                sawLength = true;
            }
            if (name.SequenceEqual("host"u8))
            {
                if (host >= 0) return Malformed(out malformed, "a repeated host");
                host = i;
            }
            rq.Fields[rq.Count++] = f.Ranges[i];
        }
        if (method < 0) return Malformed(out malformed, "no :method");
        rq.Method = Encoding.ASCII.GetString(f.Value(method));
        if (!HttpSyntax.IsToken(f.Value(method))) return Malformed(out malformed, "an invalid :method");
        if (rq.Method == "CONNECT")
        {
            rq.Status = 405;
            rq.Reason = "CONNECT is not served over HTTP/2";
            return rq;
        }
        if (scheme < 0 || path < 0 || f.Value(path).Length == 0) return Malformed(out malformed, "no :scheme or :path");
        ReadOnlySpan<byte> target = f.Value(path);
        if (!f.Value(scheme).SequenceEqual("https"u8)) return Refuse(rq, 400, "the scheme differs from the connection");
        if (target.Length > _limits.MaxRequestLine) return Refuse(rq, 414, "request target too long");
        if (!HttpSyntax.IsTarget(target)) return Refuse(rq, 400, "invalid request target");
        if (target.SequenceEqual("*"u8))
        {
            if (rq.Method != "OPTIONS") return Refuse(rq, 400, "asterisk target without OPTIONS");
        }
        else
        {
            int q = target.IndexOf((byte)'?');
            ReadOnlySpan<byte> p = q < 0 ? target : target[..q];
            if (!HeadParser.CanonicalPath(p)) return Refuse(rq, 400, "non-canonical path");
        }
        rq.PathStart = f.Ranges[path].ValueStart;
        int qi = target.IndexOf((byte)'?');
        rq.PathLength = qi < 0 ? target.Length : qi;
        rq.QueryEnd = rq.PathStart + target.Length;
        ReadOnlySpan<byte> auth = authority >= 0 ? f.Value(authority) : host >= 0 ? f.Value(host) : default;
        if (auth.Length == 0) return Refuse(rq, 400, "missing :authority");
        if (authority >= 0 && host >= 0 && !f.Value(host).SequenceEqual(f.Value(authority))) return Refuse(rq, 400, "host differs from :authority");
        Span<byte> hn = stackalloc byte[256];
        if (!HttpSyntax.TryParseAuthority(auth, hn, out int hl, out int port)) return Refuse(rq, 400, "invalid :authority");
        rq.Authority = Encoding.ASCII.GetString(auth);
        if (!hn[..hl].SequenceEqual(Encoding.ASCII.GetBytes(_o.Host))) return Refuse(rq, 421, "the :authority differs from the TLS server name");
        if (port >= 0 && port != _o.Port) return Refuse(rq, 421, "the :authority port differs from the connection");
        if (host < 0)
        {
            // Rules that look at Host see the authority, as on HTTP/1.1.
            int at = f.Length;
            "host"u8.CopyTo(buf.AsSpan(at));
            auth.CopyTo(buf.AsSpan(at + 4));
            rq.Fields[rq.Count++] = new HeaderRange { NameStart = at, NameLength = 4, ValueStart = at + 4, ValueLength = auth.Length };
        }
        return rq;
    }

    static Request? Malformed(out string? malformed, string reason)
    {
        malformed = reason;
        return null;
    }

    static Request Refuse(Request rq, int status, string reason)
    {
        rq.Status = status;
        rq.Reason = reason;
        return rq;
    }

    // --- one stream ------------------------------------------------------------

    async Task ServeStream(Stream2 st, Request rq)
    {
        bool headersSent = false;
        CancellationToken ct = st.Cts.Token;
        string path = rq.PathLength == 0 ? "" : Encoding.Latin1.GetString(rq.Buf.AsSpan(rq.PathStart, Math.Min(rq.PathLength, 256)));
        string authHost = _o.Host;
        try
        {
            if (rq.Status != 0)
            {
                Audit("error", rq, path, "", rq.Status, rq.Reason);
                await Respond(st, rq.Status, Encoding.ASCII.GetBytes(rq.Reason + "\n"), "error", ct).ConfigureAwait(false);
                return;
            }
            var view = new HttpRequestView(HttpScheme.Https, Encoding.ASCII.GetBytes(rq.Method), Encoding.ASCII.GetBytes(_o.Host), _o.Port,
                rq.Buf.AsSpan(rq.PathStart, rq.PathLength), new HttpHeaderView(rq.Buf, rq.Fields.AsSpan(0, rq.Count)));
            CompiledHttpRule? rule = _o.Rules.Decide(view);
            if (rule is { Action: HttpRuleAction.Deny })
            {
                Audit("deny", rq, path, rule.Name, rule.Status, "");
                await Respond(st, rule.Status, rule.DenyBody, "deny", ct).ConfigureAwait(false);
                return;
            }
            string?[]? secrets = null;
            if (rule is not null && rule.HasSecrets && rq.Method == "TRACE")
            {
                Audit("error", rq, path, "", 405, HttpSession.TraceRefusal);
                await Respond(st, 405, Encoding.ASCII.GetBytes(HttpSession.TraceRefusal + "\n"), "error", ct).ConfigureAwait(false);
                return;
            }
            if (rule is not null && rule.HasSecrets)
            {
                (secrets, string? why) = await ResolveSecrets(rule).ConfigureAwait(false);
                if (secrets is null)
                {
                    Audit("error", rq, path, "", 502, why!);
                    await Respond(st, 502, Encoding.ASCII.GetBytes(why + "\n"), "error", ct).ConfigureAwait(false);
                    return;
                }
            }
            Audit("allow", rq, path, rule?.Name ?? "none", 0, "");
            using HttpRequestMessage req = BuildRequest(st, rq, rule, secrets);
            HttpResponseMessage resp;
            try
            {
                resp = await _o.Upstream.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                string reason = "upstream " + Describe(e);
                Audit("error", rq, path, "", 502, reason);
                await Respond(st, 502, Encoding.ASCII.GetBytes(reason + "\n"), "error", ct).ConfigureAwait(false);
                return;
            }
            using (resp)
            {
                bool noBody = rq.Method == "HEAD" || resp.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified;
                var w = new ArrayBufferWriter<byte>(512);
                HpackEncoder.WriteStatus((int)resp.StatusCode, w);
                WriteFields(resp.Headers.NonValidated, w);
                WriteFields(resp.Content.Headers.NonValidated, w);
                await SendHeaders(st, w.WrittenMemory, noBody, ct).ConfigureAwait(false);
                headersSent = true;
                if (noBody) return;
                Stream body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                byte[] chunk = ArrayPool<byte>.Shared.Rent(MaxFrame);
                try
                {
                    int n;
                    while ((n = await body.ReadAsync(chunk.AsMemory(0, MaxFrame), ct).ConfigureAwait(false)) > 0)
                        await SendData(st, chunk.AsMemory(0, n), false, ct).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
                var trailers = new ArrayBufferWriter<byte>(64);
                WriteFields(resp.TrailingHeaders.NonValidated, trailers);
                if (trailers.WrittenCount > 0) await SendHeaders(st, trailers.WrittenMemory, true, ct).ConfigureAwait(false);
                else await SendData(st, ReadOnlyMemory<byte>.Empty, true, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Reset by the guest, or the connection ended.
        }
        catch (Exception e)
        {
            // An upstream that failed mid-response, or a bug: this stream only.
            if (e is not (IOException or HttpRequestException or ObjectDisposedException)) _o.Log($"[net] http2: stream {st.Id}: {e.GetType().Name}: {e.Message}");
            if (!headersSent)
            {
                try
                {
                    await Respond(st, 502, Encoding.ASCII.GetBytes("upstream failed\n"), "error", ct).ConfigureAwait(false);
                }
                catch (Exception x) when (x is OperationCanceledException or IOException)
                {
                }
            }
            else
            {
                ResetStream(st.Id, InternalError);
            }
        }
        finally
        {
            Finish(st);
        }
    }

    void Finish(Stream2 st)
    {
        lock (_mu)
        {
            st.Done = true;
            // The guest still sends a body nobody reads: stop it (RFC 9113 8.1).
            if (!st.EndStreamRemote && !st.Reset) ResetLocked(st, NoError);
            int pending = st.Body?.Drop() ?? 0;
            GiveBackLocked(null, pending);
            _streams.Remove(st.Id);
            st.Cts.Dispose();
        }
        Interlocked.Decrement(ref _running);
    }

    static string Describe(HttpRequestException e)
    {
        string m = e.Message;
        for (Exception? x = e.InnerException; x is not null; x = x.InnerException) m += ": " + x.Message;
        return m;
    }

    void Audit(string action, Request rq, string path, string rule, int status, string reason) =>
        _o.Record(new HttpAuditRecord(action, "https", rq.Method, _o.Host, _o.Port, path, rule, status, reason));

    async Task<(string?[]?, string?)> ResolveSecrets(CompiledHttpRule rule)
    {
        var list = new List<string?>();
        foreach (HttpHeaderEdit e in (HttpHeaderEdit[])[.. rule.Set, .. rule.Add])
        {
            if (e.Secret is null)
            {
                list.Add(null);
                continue;
            }
            string name = Encoding.ASCII.GetString(e.Name);
            string? v;
            try
            {
                using var cts = new CancellationTokenSource(_o.SecretTimeout);
                v = await e.Secret.GetAsync(cts.Token).AsTask().WaitAsync(_o.SecretTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _o.Log($"[net] http2: the secret for {name} on rule {rule.Name} failed: {ex.GetBaseException().GetType().Name}");
                v = null;
            }
            byte[]? b = v is null ? null : Encoding.UTF8.GetBytes(v);
            if (b is null || b.Length == 0 || b.Length > MaxSecretBytes || !HttpSyntax.IsFieldValue(b))
            {
                if (b is not null) CryptographicOperations.ZeroMemory(b);
                return (null, $"the secret for header {name} (rule {rule.Name}) is unavailable or not a valid header value");
            }
            // The header encoding is Latin-1, byte for byte: the secret's UTF-8 bytes go out as they are.
            list.Add(Encoding.Latin1.GetString(b));
            CryptographicOperations.ZeroMemory(b);
        }
        return ([.. list], null);
    }

    static readonly HashSet<string> s_contentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow", "content-disposition", "content-encoding", "content-language", "content-length", "content-location", "content-md5",
        "content-range", "content-type", "expires", "last-modified",
    };

    // The upstream request: the guest's fields with the rule's edits, as HTTP/1.1 does them.
    HttpRequestMessage BuildRequest(Stream2 st, Request rq, CompiledHttpRule? rule, string?[]? secrets)
    {
        string pq = Encoding.Latin1.GetString(rq.Buf.AsSpan(rq.PathStart, rq.QueryEnd - rq.PathStart));
        string authority = _o.Port == 443 ? _o.Host : _o.Host + ":" + _o.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var uri = new Uri("https://" + authority + (pq == "*" ? "/" : pq), new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        var req = new HttpRequestMessage(new HttpMethod(rq.Method), uri)
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (st.Body is not null) req.Content = new StreamContent(st.Body, MaxFrame);
        req.Headers.Host = rq.Authority;
        var fields = new List<(string Name, string Value)>(rq.Count + 4);
        ulong setDone = 0;
        string? cookie = null;
        for (int i = 0; i < rq.Count; i++)
        {
            ReadOnlySpan<byte> name = rq.Buf.AsSpan(rq.Fields[i].NameStart, rq.Fields[i].NameLength);
            if (name.SequenceEqual("host"u8) || name.SequenceEqual("te"u8)) continue;
            if (rule is not null)
            {
                if (Contains(rule.Remove, name)) continue;
                int k = IndexOf(rule.Set, name);
                if (k >= 0)
                {
                    if ((setDone & (1UL << k)) == 0)
                    {
                        setDone |= 1UL << k;
                        fields.Add(EditField(rule, rule.Set, k, secrets));
                    }
                    continue;
                }
            }
            string value = Encoding.Latin1.GetString(rq.Buf.AsSpan(rq.Fields[i].ValueStart, rq.Fields[i].ValueLength));
            if (name.SequenceEqual("cookie"u8))
            {
                // RFC 9113 8.2.3: split cookies are joined for HTTP/1.1.
                cookie = cookie is null ? value : cookie + "; " + value;
                continue;
            }
            fields.Add((Encoding.ASCII.GetString(name), value));
        }
        if (cookie is not null) fields.Add(("cookie", cookie));
        if (rule is not null)
        {
            for (int i = 0; i < rule.Set.Length; i++)
            {
                if ((setDone & (1UL << i)) == 0) fields.Add(EditField(rule, rule.Set, i, secrets));
            }
            for (int i = 0; i < rule.Add.Length; i++) fields.Add(EditField(rule, rule.Add, i, secrets));
        }
        foreach ((string name, string value) in fields)
        {
            if (s_contentHeaders.Contains(name))
            {
                req.Content ??= new ByteArrayContent([]);
                if (string.Equals(name, "content-length", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long cl)) req.Content.Headers.ContentLength = cl;
                }
                else
                {
                    req.Content.Headers.TryAddWithoutValidation(name, value);
                }
                continue;
            }
            req.Headers.TryAddWithoutValidation(name, value);
        }
        return req;
    }

    static (string, string) EditField(CompiledHttpRule rule, HttpHeaderEdit[] edits, int i, string?[]? secrets)
    {
        HttpHeaderEdit e = edits[i];
        string name = Encoding.ASCII.GetString(e.Name);
        if (e.Line is not null) return (name, Encoding.Latin1.GetString(e.Line.AsSpan(e.Name.Length + 2, e.Line.Length - e.Name.Length - 4)));
        int k = ReferenceEquals(edits, rule.Set) ? i : rule.Set.Length + i;
        return (name, Encoding.Latin1.GetString(e.Lead.AsSpan(e.Name.Length + 2)) + secrets![k]);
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

    // Response fields: names in lower case, connection-specific ones dropped (RFC 9113 8.2.2).
    static void WriteFields(HttpHeadersNonValidated headers, ArrayBufferWriter<byte> w)
    {
        Span<byte> nb = stackalloc byte[256];
        foreach (KeyValuePair<string, HeaderStringValues> h in headers)
        {
            string name = h.Key;
            if (name.Length > nb.Length) continue;
            if (name.Equals("connection", StringComparison.OrdinalIgnoreCase) || name.Equals("keep-alive", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase) || name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("upgrade", StringComparison.OrdinalIgnoreCase))
                continue;
            for (int i = 0; i < name.Length; i++) nb[i] = (byte)char.ToLowerInvariant(name[i]);
            ReadOnlySpan<byte> n = nb[..name.Length];
            if (!HttpSyntax.IsToken(n)) continue;
            foreach (string v in h.Value)
            {
                byte[] vb = Encoding.Latin1.GetBytes(v);
                if (HttpSyntax.IsFieldValue(vb)) HpackEncoder.WriteField(n, vb, w);
            }
        }
    }

    async Task Respond(Stream2 st, int status, byte[] body, string policy, CancellationToken ct)
    {
        var w = new ArrayBufferWriter<byte>(128);
        HpackEncoder.WriteStatus(status, w);
        HpackEncoder.WriteField("content-type"u8, "text/plain; charset=utf-8"u8, w);
        HpackEncoder.WriteField("content-length"u8, Encoding.ASCII.GetBytes(body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)), w);
        HpackEncoder.WriteField("x-sandbox-policy"u8, Encoding.ASCII.GetBytes(policy), w);
        await SendHeaders(st, w.WrittenMemory, body.Length == 0, ct).ConfigureAwait(false);
        if (body.Length > 0) await SendData(st, body, true, ct).ConfigureAwait(false);
    }

    // --- writing ---------------------------------------------------------------

    async Task SendHeaders(Stream2 st, ReadOnlyMemory<byte> block, bool endStream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] buf = HeaderFrames(st, block.Span, endStream, out int n);
        // Counted against the writer's queue like DATA: a guest that does not read stops its streams here.
        await WaitForQueueRoom(ct).ConfigureAwait(false);
        Enqueue(buf, n, false, control: false);
    }

    static byte[] HeaderFrames(Stream2 st, ReadOnlySpan<byte> block, bool endStream, out int n)
    {
        // HEADERS and its CONTINUATIONs go as one unit, so nothing interleaves.
        int frames = Math.Max(1, (block.Length + MaxFrame - 1) / MaxFrame);
        byte[] buf = new byte[block.Length + 9 * frames];
        int at = 0;
        n = 0;
        for (int i = 0; i < frames; i++)
        {
            int len = Math.Min(MaxFrame, block.Length - at);
            byte flags = (byte)((i == frames - 1 ? EndHeaders : 0) | (i == 0 && endStream ? EndStream : 0));
            n += FrameHeader(buf.AsSpan(n), len, i == 0 ? Headers : Continuation, flags, st.Id);
            block.Slice(at, len).CopyTo(buf.AsSpan(n));
            n += len;
            at += len;
        }
        return buf;
    }

    /// <summary>Waits until the writer's queue is under <see cref="MaxQueuedBytes"/>.</summary>
    async ValueTask WaitForQueueRoom(CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_mu)
            {
                ct.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _outBytes) < MaxQueuedBytes) return;
                wait = _windowChanged.Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    async Task SendData(Stream2 st, ReadOnlyMemory<byte> data, bool endStream, CancellationToken ct)
    {
        if (data.IsEmpty)
        {
            if (!endStream) return;
            byte[] f = new byte[9];
            FrameHeader(f, 0, Data, EndStream, st.Id);
            Enqueue(f, 9, false, control: false);
            return;
        }
        while (!data.IsEmpty)
        {
            int n = await Reserve(st, data.Length, ct).ConfigureAwait(false);
            byte[] f = ArrayPool<byte>.Shared.Rent(9 + n);
            bool last = n == data.Length;
            FrameHeader(f, n, Data, (byte)(last && endStream ? EndStream : 0), st.Id);
            data.Span[..n].CopyTo(f.AsSpan(9));
            Enqueue(f, 9 + n, true, control: false);
            data = data[n..];
        }
    }

    /// <summary>Waits for room in both windows and the writer's queue; takes up to <paramref name="want"/> bytes of it.</summary>
    async ValueTask<int> Reserve(Stream2 st, int want, CancellationToken ct)
    {
        while (true)
        {
            Task wait;
            lock (_mu)
            {
                ct.ThrowIfCancellationRequested();
                long n = Math.Min(Math.Min(_connSendWindow, st.SendWindow), Math.Min(want, MaxFrame));
                if (n > 0 && Interlocked.Read(ref _outBytes) < MaxQueuedBytes)
                {
                    _connSendWindow -= n;
                    st.SendWindow -= n;
                    return (int)n;
                }
                wait = _windowChanged.Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    void SignalLocked()
    {
        TaskCompletionSource t = _windowChanged;
        _windowChanged = NewSignal();
        t.TrySetResult();
    }

    void ResetStream(int sid, int code)
    {
        lock (_mu)
        {
            if (_streams.TryGetValue(sid, out Stream2? st))
            {
                ResetLocked(st, code);
                return;
            }
        }
        QueueReset(sid, code);
    }

    void ResetLocked(Stream2 st, int code)
    {
        if (st.Reset) return;
        st.Reset = true;
        st.EndStreamRemote = true;
        st.Cts.Cancel();
        st.Body?.Fail(new IOException("the stream was reset"));
        QueueReset(st.Id, code);
        SignalLocked();
    }

    void QueueReset(int sid, int code)
    {
        byte[] f = new byte[13];
        FrameHeader(f, 4, RstStream, 0, sid);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(9), (uint)code);
        Enqueue(f, 13, false, control: true);
    }

    void QueueGoAway(int code, string debug)
    {
        byte[] d = Encoding.ASCII.GetBytes(debug.Length > 128 ? debug[..128] : debug);
        byte[] f = new byte[17 + d.Length];
        FrameHeader(f, 8 + d.Length, GoAway, 0, 0);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(9), (uint)_lastStreamId);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(13), (uint)code);
        d.CopyTo(f.AsSpan(17));
        try
        {
            Enqueue(f, f.Length, false, control: false);
        }
        catch (Http2Error)
        {
        }
    }

    /// <summary>Gives back receive window: <paramref name="st"/>'s and the connection's (st null: the connection's only).</summary>
    void GiveBackLocked(Stream2? st, int n)
    {
        if (n <= 0) return;
        _connUnacked += n;
        if (_connUnacked >= ConnectionWindow / 4)
        {
            QueueWindowUpdate(0, _connUnacked);
            _connRecvWindow += _connUnacked;
            _connUnacked = 0;
        }
        if (st is null || st.EndStreamRemote) return;
        st.RecvUnacked += n;
        if (st.RecvUnacked >= StreamWindow / 4)
        {
            QueueWindowUpdate(st.Id, st.RecvUnacked);
            st.RecvWindow += st.RecvUnacked;
            st.RecvUnacked = 0;
        }
    }

    void QueueWindowUpdate(int sid, int inc)
    {
        byte[] f = new byte[13];
        FrameHeader(f, 4, WindowUpdate, 0, sid);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(9), (uint)inc);
        Enqueue(f, 13, false, control: false);
    }

    /// <summary>The upstream read <paramref name="n"/> bytes of a request body.</summary>
    void Consumed(Stream2 st, int n)
    {
        lock (_mu) GiveBackLocked(st, n);
    }

    void Enqueue(byte[] buf, int length, bool pooled, bool control)
    {
        lock (_outLock)
        {
            if (_writerStop)
            {
                if (pooled) ArrayPool<byte>.Shared.Return(buf);
                return;
            }
            // Answers the guest asked for, queued faster than it reads them (on the reader's thread
            // only: a stream task's own reset is not the guest's doing, and must not throw there).
            if (control && _out.Count >= MaxQueuedFrames && Environment.CurrentManagedThreadId == _reader) throw new Http2Error(EnhanceYourCalm, "the guest does not read the frames it asks for");
            _out.Enqueue((buf, length, pooled));
            Interlocked.Add(ref _outBytes, length);
            Monitor.Pulse(_outLock);
        }
    }

    void WriterLoop()
    {
        byte[] batch = new byte[64 << 10];
        var taken = new List<(byte[] Buf, int Length, bool Pooled)>();
        try
        {
            while (true)
            {
                taken.Clear();
                lock (_outLock)
                {
                    while (_out.Count == 0 && !_writerStop) Monitor.Wait(_outLock);
                    if (_out.Count == 0) break;
                    while (_out.TryDequeue(out var f)) taken.Add(f);
                }
                int n = 0;
                long bytes = 0;
                foreach ((byte[] buf, int length, bool pooled) in taken)
                {
                    if (n + length > batch.Length)
                    {
                        _guest.Write(batch, 0, n);
                        n = 0;
                    }
                    if (length > batch.Length) _guest.Write(buf, 0, length);
                    else
                    {
                        buf.AsSpan(0, length).CopyTo(batch.AsSpan(n));
                        n += length;
                    }
                    bytes += length;
                    if (pooled) ArrayPool<byte>.Shared.Return(buf);
                }
                if (n > 0) _guest.Write(batch, 0, n);
                _guest.Flush();
                Interlocked.Add(ref _outBytes, -bytes);
                lock (_mu) SignalLocked();
            }
        }
        catch (Exception e)
        {
            // The guest cannot be written to: end the connection (the reader sees it, or its read fails).
            _writeError = e;
            _cts.Cancel();
            lock (_outLock)
            {
                _writerStop = true;
            }
            try
            {
                _guest.Dispose();
            }
            catch (Exception x) when (x is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    internal static int FrameHeader(Span<byte> f, int length, byte type, byte flags, int sid)
    {
        f[0] = (byte)(length >> 16);
        f[1] = (byte)(length >> 8);
        f[2] = (byte)length;
        f[3] = type;
        f[4] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(f[5..], (uint)sid & 0x7FFFFFFF);
        return 9;
    }

    static int Setting(Span<byte> f, int at, ushort id, uint value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(f[at..], id);
        BinaryPrimitives.WriteUInt32BigEndian(f[(at + 2)..], value);
        return at + 6;
    }

    /// <summary>A request body: DATA the reader queued, read by the upstream, its window given back as it is read.</summary>
    sealed class RequestBody(Http2Session s, Stream2 st) : Stream
    {
        readonly PipeQueue _q = new();

        public void Add(byte[] data) => _q.Add(data);

        public void End() => _q.End();

        public void Fail(Exception e) => _q.Fail(e);

        /// <summary>Drops what is queued; returns how many bytes that was.</summary>
        public int Drop()
        {
            int n = (int)_q.Count;
            _q.Fail(new IOException("the stream ended"));
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = _q.Read(buffer, default);
            if (n > 0) s.Consumed(st, n);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _q.ReadAsync(buffer, default, cancellationToken).ConfigureAwait(false);
            if (n > 0) s.Consumed(st, n);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
