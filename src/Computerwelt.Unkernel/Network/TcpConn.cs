// Port of js/core/net.ts (TcpConn): one guest TCP connection, terminated
// here and bridged to the backend. Runs on the stack's loop; the backend's
// events are posted to it.
namespace Computerwelt.Unkernel.Network;

internal sealed class TcpConn : INetConnectionEvents
{
    enum State { Connecting, SynRcvd, Established, Closed }

    readonly NetStack _stack;
    public readonly (ushort GPort, uint Ip, ushort Port) Key;
    readonly ushort _gport;   // guest port
    readonly uint _ip;        // remote (as seen by the guest)
    readonly ushort _port;
    public readonly uint Irs;
    uint _rcvNxt;
    readonly uint _iss;
    uint _sndUna, _sndNxt;
    readonly int _mss;
    readonly int _sndWscale, _rcvWscale;
    uint _sndWl;              // right edge of the guest's window
    readonly ByteQueue _sendq = new(); // from sndUna: in flight, then unsent
    State _state = State.Connecting;
    bool _remoteEof;          // backend ended: send FIN after the data
    bool _finSent, _guestFin, _paused;
    int _rto = NetStack.RtoMs;
    int _retries;
    Timer? _timer;
    bool _timerArmed;
    int _timerGen;
    long _lastWnd;
    uint _rcvAdv;             // right edge of the receive window advertised to the guest (the furthest one)
    bool _halfOpen = true;    // counted by the stack until the guest completes the handshake
    INetConnection? _handle;

    public TcpConn(NetStack stack, (ushort, uint, ushort) key, in Segment seg)
    {
        _stack = stack;
        Key = key;
        _gport = seg.SPort;
        _ip = key.Item2;
        _port = seg.DPort;
        Irs = seg.Seq;
        _rcvNxt = seg.Seq + 1;
        _iss = (uint)Random.Shared.NextInt64(0, 0x100000000);
        _sndUna = _iss;
        _sndNxt = _iss;  // SYN not sent yet
        _mss = seg.Mss ?? 536;
        _sndWscale = seg.WScale ?? 0;
        _rcvWscale = seg.WScale is not null ? 4 : 0;
        _sndWl = _iss + 1 + seg.Win;
        _rcvAdv = _rcvNxt;    // nothing advertised yet: no room for data
    }

    static bool SeqLt(uint a, uint b) => (int)(a - b) < 0;
    static bool SeqLe(uint a, uint b) => (int)(a - b) <= 0;
    static int SeqDiff(uint a, uint b) => (int)(a - b);

    int RcvWnd()
    {
        long free = Math.Max(0, NetStack.RcvBuf - (_handle?.Buffered ?? 0));
        return (int)Math.Min(free >> _rcvWscale, 0xffff);
    }

    void Send(byte flags, uint seq, int payloadLen = 0, ReadOnlySpan<byte> opts = default)
    {
        int wnd = RcvWnd();
        _lastWnd = (long)wnd << _rcvWscale;
        // The guest may send up to the furthest edge it was ever offered (a window is never
        // shrunk under it); nothing past it is accepted (Input).
        uint edge = _rcvNxt + (uint)_lastWnd;
        if (SeqLt(_rcvAdv, edge)) _rcvAdv = edge;
        _stack.SendTcp(_ip, _port, _gport, _rcvNxt, _sndUna, _sendq, flags, seq, payloadLen, opts, wnd);
    }

    void SendAck() => Send(NetStack.Ack, _sndNxt);

    void SynAck()
    {
        // MSS 1460 (TSO frames from the guest may be larger).
        Span<byte> o = [2, 4, 0x05, 0xb4, 1, 3, 3, (byte)_rcvWscale];
        Send(NetStack.Syn | NetStack.Ack, _iss, 0, _sndWscale != 0 || _rcvWscale != 0 ? o : o[..4]);
        _sndNxt = _iss + 1;
        ArmTimer();
    }

    /// <summary>Send whatever the guest's window allows, then FIN if due.</summary>
    void Flush()
    {
        if (_state != State.Established) return;
        bool sent = false;
        for (;;)
        {
            int off = SeqDiff(_sndNxt, _sndUna);
            long unsent = _sendq.Length - off;
            int room = SeqDiff(_sndWl, _sndNxt);
            if (unsent <= 0 || room <= 0) break;
            int n = (int)Math.Min(Math.Min(unsent, room), _mss);
            Send(NetStack.Ack | NetStack.Psh, _sndNxt, n);
            _sndNxt += (uint)n;
            sent = true;
        }
        if (_remoteEof && !_finSent && SeqDiff(_sndNxt, _sndUna) == _sendq.Length)
        {
            Send(NetStack.Fin | NetStack.Ack, _sndNxt);
            _sndNxt++;
            _finSent = true;
            sent = true;
        }
        if (sent || (_sendq.Length > 0 && SeqDiff(_sndWl, _sndNxt) <= 0)) ArmTimer();
        if (_paused && _sendq.Length < NetStack.SndBufHigh / 2)
        {
            _paused = false;
            _handle?.Resume();
        }
    }

    void ArmTimer()
    {
        if (_timerArmed) return;
        _timerArmed = true;
        Volatile.Write(ref _timerGen, _timerGen + 1);
        _timer ??= new Timer(static s =>
        {
            var c = (TcpConn)s!;
            int gen = Volatile.Read(ref c._timerGen);
            c._stack.Loop.Post(_ => c.TimerFired(gen), null);
        }, this, Timeout.Infinite, Timeout.Infinite);
        _timer.Change(_rto, Timeout.Infinite);
    }

    void ClearTimer()
    {
        if (!_timerArmed) return;
        _timerArmed = false;
        Volatile.Write(ref _timerGen, _timerGen + 1);
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    void TimerFired(int gen)
    {
        // A callback already on its way when the timer was cleared (or re-armed) is stale.
        if (!_timerArmed || gen != _timerGen) return;
        _timerArmed = false;
        OnTimer();
    }

    void OnTimer()
    {
        if (_state == State.Closed) return;
        if (++_retries > NetStack.MaxRetries)
        {
            _stack.Log($"[net] tcp {NetStack.Ip4Str(_ip)}:{_port}: guest unresponsive, resetting");
            Send(NetStack.Rst | NetStack.Ack, _sndNxt);
            Close();
            return;
        }
        _rto = Math.Min(_rto * 2, NetStack.RtoMaxMs);
        if (_state == State.SynRcvd)
        {
            _sndNxt = _iss;
            SynAck();
        }
        else if (SeqDiff(_sndNxt, _sndUna) > 0)
        {
            // Go back N (the link is lossless; this only happens when the guest
            // dropped frames, e.g. under memory pressure).
            _sndNxt = _sndUna;
            _finSent = false;
            Flush();
        }
        else if (_sendq.Length > 0)
        {
            // Zero window probe: an out-of-window segment makes the guest ACK.
            Send(NetStack.Ack, _sndUna - 1);
            ArmTimer();
        }
    }

    public void Connect()
    {
        string? host = _stack.BackendHost(_ip);
        if (host is null)
        {
            // The explicit HTTP proxy, served in this process: nothing else listens on the stack's addresses.
            if (_ip == NetStack.DnsServer && _port == _stack.ProxyPort && _stack.Policy.AcceptProxy(this) is { } proxy)
            {
                _handle = proxy;
                return;
            }
            Refuse(null);
            return;
        }
        _handle = _stack.Backend.Connect(new NetEndpoint(host, _port), this);
    }

    // Backend events: posted to the loop.
    void INetConnectionEvents.OnConnect() => _stack.Loop.Post(static s => ((TcpConn)s!).Connected(), this);
    void INetConnectionEvents.OnData(ReadOnlyMemory<byte> data) => _stack.Loop.Post(_ => Data(data), null);
    void INetConnectionEvents.OnEnd() => _stack.Loop.Post(static s => ((TcpConn)s!).Ended(), this);
    void INetConnectionEvents.OnDrain() => _stack.Loop.Post(static s => ((TcpConn)s!).Drained(), this);
    void INetConnectionEvents.OnClose(Exception? error) => _stack.Loop.Post(_ => Closed(error), null);

    void Connected()
    {
        if (_state != State.Connecting) return;
        _state = State.SynRcvd;
        SynAck();
    }

    void Data(ReadOnlyMemory<byte> u8)
    {
        if (_state == State.Closed) return;
        _sendq.Push(u8);
        if (!_paused && _sendq.Length >= NetStack.SndBufHigh)
        {
            _paused = true;
            _handle!.Pause();
        }
        Flush();
    }

    void Ended()
    {
        if (_state == State.Closed) return;
        _remoteEof = true;
        Flush();
    }

    void Drained()
    {
        if (_state == State.Established && _lastWnd < NetStack.RcvBuf / 2) SendAck();
    }

    void Closed(Exception? err)
    {
        if (_state == State.Closed) return;
        if (_state == State.Connecting)
        {
            Refuse(err);
            return;
        }
        if (err is not null)
        {
            _stack.Log($"[net] tcp {NetStack.Ip4Str(_ip)}:{_port}: {err.Message}");
            Send(NetStack.Rst | NetStack.Ack, _sndNxt);
            Close();
        }
        else
        {
            _remoteEof = true;
            Flush();
        }
    }

    void Refuse(Exception? err)
    {
        if (err is not null) _stack.Log($"[net] tcp connect {NetStack.Ip4Str(_ip)}:{_port}: {err.Message}");
        _stack.SendTcp(_ip, _port, _gport, _rcvNxt, 0, null, NetStack.Rst | NetStack.Ack, 0, 0, default, 0);
        Close();
    }

    public void Close()
    {
        if (_state == State.Closed) return;
        _state = State.Closed;
        LeaveHalfOpen();
        ClearTimer();
        _timer?.Dispose();
        _stack.RemoveTcp(this);
        _handle?.Destroy();
    }

    void LeaveHalfOpen()
    {
        if (!_halfOpen) return;
        _halfOpen = false;
        _stack.HalfOpenDone();
    }

    void MaybeDone()
    {
        if (_guestFin && _finSent && _sndUna == _sndNxt) Close();
    }

    /// <summary>A segment from the guest for this connection.</summary>
    public void Input(in Segment seg, ReadOnlyMemory<byte> payload)
    {
        if ((seg.Flags & NetStack.Rst) != 0)
        {
            Close();
            return;
        }
        if ((seg.Flags & NetStack.Syn) != 0)
        {
            // Retransmitted SYN: answer again once we have something to say.
            if (_state == State.SynRcvd)
            {
                _sndNxt = _iss;
                ClearTimer();
                SynAck();
            }
            return;
        }
        if ((seg.Flags & NetStack.Ack) == 0 || _state == State.Connecting) return;

        // ACK processing.
        uint ack = seg.Ack;
        if (SeqLt(_sndUna, ack) && SeqLe(ack, _sndNxt))
        {
            int n = SeqDiff(ack, _sndUna);
            if (_state == State.SynRcvd)
            {
                _state = State.Established;
                LeaveHalfOpen();
                n--;
            }
            if (_finSent && ack == _sndNxt) n--;
            if (n > 0) _sendq.Drop(n);
            _sndUna = ack;
            _retries = 0;
            _rto = NetStack.RtoMs;
            ClearTimer();
            if (_sndUna != _sndNxt) ArmTimer();
        }
        if (_state == State.SynRcvd) return;
        if (SeqLe(_sndUna, ack)) _sndWl = ack + ((uint)seg.Win << _sndWscale);
        if (_sndUna == _sndNxt) _retries = 0; // answered a window probe

        // Data and FIN, in order only (anything else gets a duplicate ACK).
        int len = payload.Length;
        uint seq = seg.Seq;
        ReadOnlyMemory<byte> data = payload;
        bool fin = (seg.Flags & NetStack.Fin) != 0;
        bool needAck = false;
        if (len > 0 || fin)
        {
            int skip = SeqDiff(_rcvNxt, seq);
            if (skip > 0)
            {
                if (skip >= len + (fin ? 1 : 0))
                {
                    SendAck();
                    return;
                }
                data = data[Math.Min(skip, len)..];
            }
            else if (skip < 0)
            {
                SendAck();
                return;
            }
            // Only what fits the window advertised: the rest (and a FIN after it) is dropped,
            // and the ACK below tells the guest where the window is (a zero-window probe too).
            int room = Math.Max(0, SeqDiff(_rcvAdv, _rcvNxt));
            if (data.Length > room)
            {
                data = data[..room];
                fin = false;
            }
            if (!data.IsEmpty && !_guestFin)
            {
                // A backend that buffers past what the window allows is not keeping flow
                // control: the connection is reset rather than buffering without bound.
                if (_handle!.Buffered + data.Length > NetStack.MaxBuffered)
                {
                    _stack.Log($"[net] tcp {NetStack.Ip4Str(_ip)}:{_port}: more than {NetStack.MaxBuffered} bytes buffered toward the host, resetting");
                    Send(NetStack.Rst | NetStack.Ack, _sndNxt);
                    Close();
                    return;
                }
                _handle.Write(data);
                _rcvNxt += (uint)data.Length;
            }
            if (fin && !_guestFin)
            {
                _guestFin = true;
                _rcvNxt++;
                _handle!.End();
            }
            needAck = true;
        }
        else if (SeqLt(seq, _rcvNxt))
        {
            // No data, below the window: a keepalive or a zero-window probe, which the sender
            // repeats, and then resets the connection, until it is answered (RFC 9293, 3.10.7.4).
            needAck = true;
        }
        uint before = _sndNxt;
        Flush();
        if (needAck && _sndNxt == before) SendAck();
        MaybeDone();
    }
}
