// Port of js/core/net.ts (NetStack) and js/core/net-checksum.ts: the host's
// user-mode network stack ("slirp-lite") behind the guest's kwnet device.
//
// The guest's kwnet device exchanges raw Ethernet frames with the host. This
// stack terminates them: it answers ARP for the virtual subnet, runs a tiny
// DHCP server and DNS server, answers pings to the gateway and DNS address
// (other echo requests get ICMP administratively prohibited), terminates TCP
// connections and forwards UDP flows, bridging each one to a backend
// (INetBackend) behind the policy (NetPolicyBackend).
//
//   10.0.2.0/24   virtual subnet
//   10.0.2.2      gateway (TCP and UDP to it go to the host's loopback
//                 with HostLoopback)
//   10.0.2.3      DNS server (A queries resolved by the backend), and the
//                 explicit HTTP proxy (TCP, HttpInterceptionOptions.ExplicitProxy)
//   10.0.2.15     the guest (handed out by DHCP)
//
// UDP other than DHCP and DNS goes to the backend as flows (guest port,
// remote address and port), each closed after UdpIdle without a datagram
// either way; a destination the backend cannot reach gets ICMP port
// unreachable. Replies come only from the flow's remote address and port.
//
// Not implemented, as upstream: IPv6, IP fragments, ICMP other than echo,
// TCP options beyond MSS and window scale, inbound connections. Not ported:
// the tunnel (Tailscale) and its DNS forwarding, and the backend's ping hook
// (neither built-in backend upstream has one).
//
// Everything here runs on the stack's NetLoop (NetBackend.cs).
using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace Computerwelt.Unkernel.Network;

/// <summary>Counters of a <see cref="NetStack"/> (net.ts NetStats).</summary>
public sealed class NetStats
{
    /// <summary>Frames from the guest.</summary>
    public long Rx;
    /// <summary>Frames to the guest.</summary>
    public long Tx;
    /// <summary>Bytes of the frames from the guest (what it sent).</summary>
    public long RxBytes;
    /// <summary>Bytes of the frames to the guest (what it received).</summary>
    public long TxBytes;
    /// <summary>TCP connections the guest opened.</summary>
    public long TcpOpened;
    /// <summary>UDP flows opened (DHCP and DNS are not flows).</summary>
    public long UdpOpened;
    /// <summary>DNS queries answered.</summary>
    public long Dns;
    /// <summary>Connections, flows and lookups the policy refused.</summary>
    public long Refused;
    /// <summary>Connections taken over by HTTP interception (<see cref="NetworkOptions.HttpInterception"/>).</summary>
    public long HttpConnections;
    /// <summary>Intercepted requests forwarded upstream.</summary>
    public long HttpRequests;
    /// <summary>Intercepted requests a deny rule answered.</summary>
    public long HttpDenied;
    /// <summary>Intercepted requests and connections that failed: a malformed request (4xx), an upstream that failed (502), a refused connection.</summary>
    public long HttpErrors;
}

/// <summary>
/// The host end of the guest's network: terminates the guest's Ethernet frames and
/// bridges TCP, UDP and DNS to a backend, behind the policy.
/// </summary>
public sealed class NetStack
{
    internal const ushort EthArp = 0x0806, EthIp = 0x0800;
    internal const byte ProtoIcmp = 1, ProtoTcp = 6, ProtoUdp = 17;
    internal const byte Fin = 1, Syn = 2, Rst = 4, Psh = 8, Ack = 16;

    /// <summary>The virtual subnet, 10.0.2.0/24.</summary>
    public const uint Subnet = 0x0A000200, Mask = 0xFFFFFF00;
    /// <summary>The gateway, 10.0.2.2.</summary>
    public const uint Gateway = 0x0A000202;
    /// <summary>The DNS server, 10.0.2.3.</summary>
    public const uint DnsServer = 0x0A000203;
    /// <summary>The guest's address, 10.0.2.15.</summary>
    public const uint GuestAddress = 0x0A00020F;

    internal const int RcvBuf = 256 * 1024;      // guest -> backend bytes we accept before closing the window
    internal const int SndBufHigh = 512 * 1024;  // backend -> guest bytes queued before pausing the backend
    internal const int RtoMs = 1000, RtoMaxMs = 8000, MaxRetries = 8;
    /// <summary>
    /// Bytes from the guest a connection's backend may hold before the connection is reset.
    /// The receive window keeps it at <see cref="RcvBuf"/>; this is the backstop for a backend
    /// that reports less than it holds.
    /// </summary>
    internal const int MaxBuffered = 2 * RcvBuf;
    /// <summary>TCP connections at once; a SYN beyond it is reset.</summary>
    internal const int MaxTcp = 1024;
    /// <summary>
    /// TCP connections the guest has not finished opening (each may hold a host socket that is
    /// connecting, or wait for the guest's ACK); a SYN beyond it is reset.
    /// </summary>
    internal const int MaxHalfOpen = 128;
    /// <summary>Name lookups on the host's resolver at once; a query beyond it is answered SERVFAIL.</summary>
    internal const int MaxDnsLookups = 32;
    /// <summary>A UDP flow without a datagram either way for this long is closed.</summary>
    internal static readonly TimeSpan UdpIdle = TimeSpan.FromSeconds(60);
    /// <summary>At most this many UDP flows; a new one closes the least recently used.</summary>
    internal const int UdpMaxFlows = 256;
    /// <summary>Datagrams a backend queues for a UDP flow until it can send them (more are dropped).</summary>
    internal const int UdpQueue = 64;

    static readonly byte[] BroadcastMac = [255, 255, 255, 255, 255, 255];

    readonly Action<byte[]> _output;
    readonly Action<object?> _inputFn;
    readonly Dictionary<(ushort GPort, uint Ip, ushort Port), TcpConn> _tcp = [];
    readonly Dictionary<(ushort GPort, uint Ip, ushort Port), UdpFlow> _udp = [];
    Timer? _udpSweep;
    string? _udpError;
    ushort _ipId = 1;
    bool _closed;
    int _halfOpen;            // TcpConns not yet established (on the loop)
    int _dnsLookups;          // lookups in flight (any thread)
    long _capLogged;          // when a cap was last logged (TickCount64)

    internal NetStack(NetworkOptions options, Action<byte[]> output, Action<string> log)
    {
        Options = options;
        Log = log;
        Loop = new NetLoop(log);
        // The transport, the host's routes over it, and the policy in front of both: always.
        INetBackend inner = options.Backend is { } own ? new HostOwnedBackend(own) : new DirectBackend(options.HttpProxy);
        var routes = new NetRoutes(inner, options, Loop, log);
        Policy = new NetPolicyBackend(routes.IsEmpty ? inner : routes, options, Loop, log, Stats);
        Backend = Policy;
        ProxyPort = options.HttpInterception is { ExplicitProxy: true } http ? http.ExplicitProxyPort : 0;
        _output = output;
        HostLoopback = options.HostLoopback;
        Mtu = options.Mtu;
        Mac = ParseMac(options.Mac);
        GuestMac = Mac;
        _inputFn = f => SafeInput((byte[])f!);
    }

    internal NetworkOptions Options { get; }

    internal Action<string> Log { get; }

    /// <summary>The loop every part of the stack and its backends run on.</summary>
    public NetLoop Loop { get; }

    /// <summary>The backend, policy in front.</summary>
    internal INetBackend Backend { get; }

    /// <summary>The policy backend (<see cref="Backend"/>).</summary>
    internal NetPolicyBackend Policy { get; }

    /// <summary>The explicit HTTP proxy's port on the DNS address (10.0.2.3), or 0 when there is none.</summary>
    internal int ProxyPort { get; }

    internal bool HostLoopback { get; }

    internal int? Mtu { get; }

    /// <summary>The guest's MAC address (6 bytes).</summary>
    public byte[] Mac { get; }

    internal byte[] GuestMac;

    internal static readonly byte[] GatewayMac = [0x52, 0x55, 0x0a, 0x00, 0x02, 0x02];

    /// <summary>Counters.</summary>
    public NetStats Stats { get; } = new();

    internal static byte[] ParseMac(string s)
    {
        string[] parts = s.Split(':');
        if (parts.Length != 6) throw new ArgumentException("a MAC address is six hex bytes separated by colons: " + s, nameof(s));
        var mac = new byte[6];
        for (int i = 0; i < 6; i++) mac[i] = byte.Parse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return mac;
    }

    internal static string Ip4Str(uint n) =>
        string.Create(CultureInfo.InvariantCulture, $"{n >> 24}.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}");

    internal static bool TryIp4(string s, out uint ip)
    {
        ip = 0;
        if (!System.Net.IPAddress.TryParse(s, out System.Net.IPAddress? a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> b = stackalloc byte[4];
        a.TryWriteBytes(b, out _);
        ip = BinaryPrimitives.ReadUInt32BigEndian(b);
        return true;
    }

    /// <summary>A frame from the guest (the kernel's thread): handled on the loop, in order.</summary>
    internal void Send(byte[] frame)
    {
        Interlocked.Increment(ref Stats.Rx);
        Interlocked.Add(ref Stats.RxBytes, frame.Length);
        Loop.Post(_inputFn, frame);
    }

    void SafeInput(byte[] f)
    {
        if (_closed) return;
        try
        {
            Input(f);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or ArgumentException)
        {
            Log("[net] dropped malformed frame: " + e.Message);
        }
    }

    /// <summary>Resets every TCP connection and drops every UDP flow, then closes the backend.</summary>
    internal void Close()
    {
        Loop.Post(() =>
        {
            if (_closed) return;
            _closed = true;
            foreach (TcpConn c in new List<TcpConn>(_tcp.Values)) c.Close();
            foreach (UdpFlow fl in new List<UdpFlow>(_udp.Values)) UdpClose(fl);
            Backend.Close();
        });
    }

    internal void Emit(byte[] frame)
    {
        if (_closed) return;
        Interlocked.Increment(ref Stats.Tx);
        Interlocked.Add(ref Stats.TxBytes, frame.Length);
        _output(frame);
    }

    /// <summary>A connection left the half-open state (established, or closed before it was).</summary>
    internal void HalfOpenDone() => _halfOpen--;

    /// <summary>Logs a cap that was hit, at most every few seconds (a flood would otherwise flood the log too).</summary>
    void LogCap(string what)
    {
        long now = Environment.TickCount64;
        if (now - _capLogged < 5000 && _capLogged != 0) return;
        _capLogged = now;
        Log("[net] " + what);
    }

    internal void RemoveTcp(TcpConn c)
    {
        if (_tcp.TryGetValue(c.Key, out TcpConn? cur) && cur == c) _tcp.Remove(c.Key);
    }

    /// <summary>Where a guest's packet to <paramref name="ip"/> goes on the backend, or null when it stays here.</summary>
    internal string? BackendHost(uint ip) => BackendHostOf(ip, HostLoopback);

    /// <summary>Where an address goes on the backend, or null when it stays in the stack (or nowhere).</summary>
    internal static string? BackendHostOf(uint ip, bool hostLoopback)
    {
        if (ip == Gateway) return hostLoopback ? "127.0.0.1" : null;
        if ((ip & Mask) == Subnet) return null;
        // This host, "any", link-local (instance metadata), multicast, broadcast, reserved: nowhere.
        if (AddressPolicy.Classify(ip) == AddressClass.Denied) return null;
        return Ip4Str(ip);
    }

    void Input(byte[] f)
    {
        if (f.Length < 14) return;
        ushort type = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(12));
        if (type == EthArp) Arp(f);
        else if (type == EthIp) Ipv4(f);
    }

    void Arp(byte[] f)
    {
        if (f.Length < 42 || BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(20)) != 1) return; // requests only
        uint tip = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(38));
        uint sip = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(28));
        if (tip == sip || tip == GuestAddress || (tip & Mask) != Subnet) return;
        GuestMac = f.AsSpan(22, 6).ToArray();
        var r = new byte[42];
        Span<byte> o = r;
        GuestMac.CopyTo(o);
        GatewayMac.CopyTo(o[6..]);
        BinaryPrimitives.WriteUInt16BigEndian(o[12..], EthArp);
        BinaryPrimitives.WriteUInt16BigEndian(o[14..], 1);
        BinaryPrimitives.WriteUInt16BigEndian(o[16..], EthIp);
        r[18] = 6;
        r[19] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(o[20..], 2);
        GatewayMac.CopyTo(o[22..]);
        BinaryPrimitives.WriteUInt32BigEndian(o[28..], tip);
        f.AsSpan(22, 6).CopyTo(o[32..]);
        BinaryPrimitives.WriteUInt32BigEndian(o[38..], sip);
        Emit(r);
    }

    void Ipv4(byte[] f)
    {
        if (f.Length < 34 || f[14] >> 4 != 4) return;
        int ihl = (f[14] & 15) * 4;
        if (ihl < 20) return; // shorter than the header itself: what follows would be read out of it
        int total = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(16));
        byte proto = f[23];
        uint src = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(26)), dst = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(30));
        int l4 = 14 + ihl;
        int end = Math.Min(f.Length, total != 0 ? 14 + total : f.Length);
        if (end < l4) return;
        if ((BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(20)) & 0x3fff) != 0) return; // fragments: unsupported
        GuestMac = f.AsSpan(6, 6).ToArray();
        if (proto == ProtoTcp) TcpInput(f, dst, l4, end);
        else if (proto == ProtoUdp) UdpInput(f, src, dst, l4, end);
        else if (proto == ProtoIcmp) IcmpInput(f, src, dst, l4, end);
    }

    // --- frame builders -----------------------------------------------------

    /// <summary>Ethernet + IPv4 header for a reply to the guest.</summary>
    internal byte[] IpFrame(uint src, uint dst, byte proto, int l4len, byte[]? dstMac = null)
    {
        var f = new byte[34 + l4len];
        Span<byte> s = f;
        (dstMac ?? GuestMac).CopyTo(s);
        GatewayMac.CopyTo(s[6..]);
        f[12] = 0x08;
        f[13] = 0x00;
        f[14] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(s[16..], (ushort)(20 + l4len));
        BinaryPrimitives.WriteUInt16BigEndian(s[18..], ++_ipId);
        BinaryPrimitives.WriteUInt16BigEndian(s[20..], 0x4000); // DF
        f[22] = 64;
        f[23] = proto;
        BinaryPrimitives.WriteUInt32BigEndian(s[26..], src);
        BinaryPrimitives.WriteUInt32BigEndian(s[30..], dst);
        BinaryPrimitives.WriteUInt16BigEndian(s[24..], Fold(Sum16(s.Slice(14, 20))));
        return f;
    }

    /// <summary>The Internet checksum's running sum of big-endian 16-bit words (an odd last byte padded with zero).</summary>
    internal static ulong Sum16(ReadOnlySpan<byte> b, ulong sum = 0)
    {
        int i = 0;
        // 32-bit words: one's complement addition of two 16-bit halves at once.
        for (; i + 4 <= b.Length; i += 4) sum += BinaryPrimitives.ReadUInt32BigEndian(b[i..]);
        if (i + 2 <= b.Length)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(b[i..]);
            i += 2;
        }
        if (i < b.Length) sum += (ulong)b[i] << 8;
        return sum;
    }

    internal static ushort Fold(ulong sum)
    {
        while (sum > 0xffff) sum = (sum & 0xffff) + (sum >> 16);
        return (ushort)(~sum & 0xffff);
    }

    static ushort L4Csum(ReadOnlySpan<byte> f, uint src, uint dst, byte proto, int off, int len)
    {
        ulong s = (src >> 16) + (src & 0xffff) + (dst >> 16) + (dst & 0xffff) + proto + (uint)len;
        return Fold(Sum16(f.Slice(off, len), s));
    }

    internal void SendUdp(uint src, ushort sport, uint dst, ushort dport, ReadOnlySpan<byte> payload, byte[]? dstMac = null)
    {
        byte[] f = IpFrame(src, dst, ProtoUdp, 8 + payload.Length, dstMac);
        Span<byte> s = f;
        BinaryPrimitives.WriteUInt16BigEndian(s[34..], sport);
        BinaryPrimitives.WriteUInt16BigEndian(s[36..], dport);
        BinaryPrimitives.WriteUInt16BigEndian(s[38..], (ushort)(8 + payload.Length));
        payload.CopyTo(s[42..]);
        ushort c = L4Csum(f, src, dst, ProtoUdp, 34, 8 + payload.Length);
        BinaryPrimitives.WriteUInt16BigEndian(s[40..], c == 0 ? (ushort)0xffff : c);
        Emit(f);
    }

    /// <summary>A TCP segment to the guest; its payload comes from <paramref name="sendq"/> at <c>seq - sndUna</c>.</summary>
    internal void SendTcp(uint ip, ushort port, ushort gport, uint rcvNxt, uint sndUna, ByteQueue? sendq, byte flags, uint seq, int payloadLen, ReadOnlySpan<byte> opts, int wnd)
    {
        int hl = 20 + opts.Length;
        byte[] f = IpFrame(ip, GuestAddress, ProtoTcp, hl + payloadLen);
        Span<byte> s = f;
        BinaryPrimitives.WriteUInt16BigEndian(s[34..], port);
        BinaryPrimitives.WriteUInt16BigEndian(s[36..], gport);
        BinaryPrimitives.WriteUInt32BigEndian(s[38..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(s[42..], (flags & Ack) != 0 ? rcvNxt : 0);
        f[46] = (byte)((hl / 4) << 4);
        f[47] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(s[48..], (ushort)wnd);
        opts.CopyTo(s[54..]);
        if (payloadLen > 0) sendq!.CopyTo(s.Slice(34 + hl, payloadLen), (int)(seq - sndUna));
        BinaryPrimitives.WriteUInt16BigEndian(s[50..], L4Csum(f, ip, GuestAddress, ProtoTcp, 34, hl + payloadLen));
        Emit(f);
    }

    // --- ICMP ------------------------------------------------------------------

    void IcmpInput(byte[] f, uint src, uint dst, int l4, int end)
    {
        if (f[l4] != 8 || end - l4 < 8) return; // echo requests only
        if (dst == Gateway || dst == DnsServer)
        {
            EchoReply(f.AsSpan(l4, end - l4), dst, src);
            return;
        }
        if (BackendHost(dst) is null) return;
        // No backend here pings: administratively prohibited.
        IcmpUnreachable(f.AsSpan(14, l4 + 8 - 14), src, Gateway, 13);
    }

    /// <summary>Echo reply from <paramref name="src"/> to <paramref name="dst"/> carrying the request's id, sequence and data.</summary>
    void EchoReply(ReadOnlySpan<byte> msg, uint src, uint dst)
    {
        int len = msg.Length;
        byte[] r = IpFrame(src, dst, ProtoIcmp, len);
        msg.CopyTo(r.AsSpan(34));
        r[34] = 0;
        r[36] = 0;
        r[37] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(36), Fold(Sum16(r.AsSpan(34, len))));
        Emit(r);
    }

    /// <summary>Destination unreachable for a packet from <paramref name="src"/> to <paramref name="dst"/>; <paramref name="quote"/> is its IP header and first 8 bytes.</summary>
    internal void IcmpUnreachable(ReadOnlySpan<byte> quote, uint src, uint dst, byte code)
    {
        byte[] r = IpFrame(dst, src, ProtoIcmp, 8 + quote.Length);
        r[34] = 3;
        r[35] = code;
        quote.CopyTo(r.AsSpan(42));
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(36), Fold(Sum16(r.AsSpan(34, 8 + quote.Length))));
        Emit(r);
    }

    // --- UDP: DHCP, DNS and flows to the backend -------------------------------

    void UdpInput(byte[] f, uint src, uint dst, int l4, int end)
    {
        if (end - l4 < 8) return;
        ushort sport = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4)), dport = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 2));
        int plen = Math.Max(0, Math.Min(end, l4 + BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(l4 + 4))) - (l4 + 8));
        var payload = new ReadOnlyMemory<byte>(f, l4 + 8, plen);
        if (dport == 67)
        {
            Dhcp(payload.Span);
            return;
        }
        if (dport == 53 && (dst == DnsServer || dst == Gateway))
        {
            if (Interlocked.Increment(ref _dnsLookups) > MaxDnsLookups)
            {
                Interlocked.Decrement(ref _dnsLookups);
                LogCap($"dns: more than {MaxDnsLookups} lookups at once, answering SERVFAIL");
                DnsServFail(payload.Span, src, sport, dst);
                return;
            }
            _ = DnsQueryCounted(payload.ToArray(), src, sport, dst);
            return;
        }
        if (dst == 0xffffffff || dst >> 28 == 14) return;
        byte[] quote = f.AsSpan(14, l4 + 8 - 14).ToArray();
        string? host = BackendHost(dst);
        if (host is null)
        {
            IcmpUnreachable(quote, src, dst, 3);
            return;
        }
        UdpForward(quote, sport, dst, dport, host, payload);
    }

    /// <summary>A datagram from guest port <paramref name="sport"/> to <paramref name="dst"/>:<paramref name="dport"/>, through its flow (opened if new).</summary>
    void UdpForward(byte[] quote, ushort sport, uint dst, ushort dport, string host, ReadOnlyMemory<byte> payload)
    {
        if (!_udp.TryGetValue((sport, dst, dport), out UdpFlow? fl))
        {
            fl = UdpOpen(sport, dst, dport, host, quote);
            if (fl is null) return; // the backend refused it at once
        }
        fl.Quote = quote;
        fl.LastActive = Environment.TickCount64;
        fl.Sock!.Send(payload);
    }

    UdpFlow? UdpOpen(ushort gport, uint ip, ushort port, string host, byte[] quote)
    {
        if (_udp.Count >= UdpMaxFlows)
        {
            UdpFlow? oldest = null;
            foreach (UdpFlow x in _udp.Values)
            {
                if (oldest is null || x.LastActive < oldest.LastActive) oldest = x;
            }
            UdpClose(oldest!);
        }
        var flow = new UdpFlow(this, gport, ip, port, quote) { LastActive = Environment.TickCount64 };
        Stats.UdpOpened++;
        _udp[flow.Key] = flow;
        INetDatagramSocket? sock = Backend.Udp(new NetEndpoint(host, port), flow);
        if (sock is null)
        {
            _udp.Remove(flow.Key);
            flow.Closed = true;
            IcmpUnreachable(quote, GuestAddress, ip, 3);
            return null;
        }
        if (flow.Closed) return null;
        flow.Sock = sock;
        _udpSweep ??= new Timer(static s => { var st = (NetStack)s!; st.Loop.Post(static x => ((NetStack)x!).UdpExpire(), st); }, this, UdpIdle / 4, UdpIdle / 4);
        return flow;
    }

    internal void UdpMessage(UdpFlow flow, ReadOnlyMemory<byte> data)
    {
        if (flow.Closed) return;
        _udpError = null;
        flow.LastActive = Environment.TickCount64;
        SendUdp(flow.Ip, flow.Port, GuestAddress, flow.GPort, data.Span);
    }

    internal void UdpClosed(UdpFlow flow, Exception? err)
    {
        if (flow.Closed) return;
        UdpClose(flow);
        if (err is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
        {
            IcmpUnreachable(flow.Quote, GuestAddress, flow.Ip, 3);
        }
        else if (err is not null && err.Message != _udpError)
        {
            _udpError = err.Message;
            Log($"[net] udp {Ip4Str(flow.Ip)}:{flow.Port}: {_udpError}");
        }
    }

    void UdpExpire()
    {
        long old = Environment.TickCount64 - (long)UdpIdle.TotalMilliseconds;
        foreach (UdpFlow fl in new List<UdpFlow>(_udp.Values))
        {
            if (fl.LastActive < old) UdpClose(fl);
        }
    }

    void UdpClose(UdpFlow fl)
    {
        if (fl.Closed) return;
        fl.Closed = true;
        if (_udp.TryGetValue(fl.Key, out UdpFlow? cur) && cur == fl) _udp.Remove(fl.Key);
        fl.Sock?.Close();
        if (_udp.Count == 0 && _udpSweep is not null)
        {
            _udpSweep.Dispose();
            _udpSweep = null;
        }
    }

    void Dhcp(ReadOnlySpan<byte> p)
    {
        if (p.Length < 240 || p[0] != 1) return;
        if (BinaryPrimitives.ReadUInt32BigEndian(p[236..]) != 0x63825363) return;
        int type = 0;
        for (int i = 240; i < p.Length && p[i] != 255;)
        {
            if (p[i] == 0)
            {
                i++;
                continue;
            }
            if (p[i] == 53 && i + 2 < p.Length) type = p[i + 2];
            if (i + 1 >= p.Length) break;
            i += 2 + p[i + 1];
        }
        int reply = type switch { 1 => 2, 3 => 5, 8 => 5, _ => 0 }; // DISCOVER->OFFER, REQUEST->ACK, INFORM->ACK
        if (reply == 0) return;
        var opts = new List<byte> { 53, 1, (byte)reply, 54, 4 };
        Bytes4(opts, Gateway);
        if (type != 8)
        {
            opts.AddRange([51, 4]);
            Bytes4(opts, 86400);
        }
        opts.AddRange([1, 4]);
        Bytes4(opts, Mask);
        opts.AddRange([3, 4]);
        Bytes4(opts, Gateway);
        opts.AddRange([6, 4]);
        Bytes4(opts, DnsServer);
        opts.AddRange([28, 4]);
        Bytes4(opts, Subnet | ~Mask);
        if (Mtu is int mtu) opts.AddRange([26, 2, (byte)(mtu >> 8), (byte)mtu]);
        opts.Add(255);
        var r = new byte[240 + opts.Count];
        Span<byte> rs = r;
        r[0] = 2;
        r[1] = 1;
        r[2] = 6;
        p.Slice(4, 4).CopyTo(rs[4..]);       // xid
        p.Slice(10, 2).CopyTo(rs[10..]);     // flags
        p.Slice(12, 4).CopyTo(rs[12..]);     // ciaddr
        if (type != 8) BinaryPrimitives.WriteUInt32BigEndian(rs[16..], GuestAddress); // yiaddr
        BinaryPrimitives.WriteUInt32BigEndian(rs[20..], Gateway); // siaddr
        p.Slice(28, 16).CopyTo(rs[28..]);    // chaddr
        BinaryPrimitives.WriteUInt32BigEndian(rs[236..], 0x63825363);
        for (int i = 0; i < opts.Count; i++) r[240 + i] = opts[i];
        byte[] chaddr = p.Slice(28, 6).ToArray();
        SendUdp(Gateway, 67, 0xffffffff, 68, r, BroadcastMac);
        if (reply == 5) GuestMac = chaddr;
    }

    static void Bytes4(List<byte> l, uint n)
    {
        l.Add((byte)(n >> 24));
        l.Add((byte)(n >> 16));
        l.Add((byte)(n >> 8));
        l.Add((byte)n);
    }

    async Task DnsQueryCounted(byte[] q, uint src, ushort sport, uint dst)
    {
        try
        {
            await DnsQuery(q, src, sport, dst).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _dnsLookups);
        }
    }

    /// <summary>SERVFAIL for a query (its header and question echoed), without asking anyone.</summary>
    void DnsServFail(ReadOnlySpan<byte> q, uint src, ushort sport, uint dst)
    {
        if (q.Length < 12 || (q[2] & 0x80) != 0) return;
        int i = 12;
        while (i < q.Length && q[i] != 0)
        {
            if ((q[i] & 0xc0) != 0) return;
            i += 1 + q[i];
        }
        int qend = i + 5;
        if (qend > q.Length || BinaryPrimitives.ReadUInt16BigEndian(q[4..]) != 1) return;
        var r = q[..qend].ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2), (ushort)(0x8000 | (q[2] & 1) << 8 | 0x80 | 2));
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(10), 0);
        SendUdp(dst, 53, src, sport, r);
    }

    async Task DnsQuery(byte[] q, uint src, ushort sport, uint dst)
    {
        if (q.Length < 12) return;
        if ((q[2] & 0x80) != 0 || BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(4)) != 1) return; // one question, queries only
        var name = new StringBuilder();
        int i = 12;
        while (i < q.Length && q[i] != 0)
        {
            if ((q[i] & 0xc0) != 0 || i + 1 + q[i] > q.Length) return;
            if (name.Length > 0) name.Append('.');
            name.Append(Encoding.UTF8.GetString(q, i + 1, q[i]));
            i += 1 + q[i];
        }
        if (i + 5 > q.Length) return;
        ushort qtype = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(i + 1)), qclass = BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(i + 3));
        int qend = i + 5;
        Stats.Dns++;
        int rcode = 0;
        var addrs = new List<uint>();
        if (qtype == 1 && qclass == 1)
        {
            string n = name.ToString();
            try
            {
                IReadOnlyList<string> found = await Backend.LookupAsync(n, CancellationToken.None).ConfigureAwait(false);
                foreach (string a in found)
                {
                    if (TryIp4(a, out uint ip)) addrs.Add(ip);
                }
                if (addrs.Count == 0) rcode = 3;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
            {
                rcode = 3;
            }
            catch (Exception e)
            {
                rcode = 2;
                Log($"[net] dns {n}: {e.Message}");
            }
        }
        // Back on the loop (the lookup completed elsewhere). Other types (AAAA, ...): NOERROR without answers.
        var r = new byte[qend + addrs.Count * 16];
        q.AsSpan(0, qend).CopyTo(r);
        Span<byte> rs = r;
        BinaryPrimitives.WriteUInt16BigEndian(rs[2..], (ushort)(0x8000 | (q[2] & 1) << 8 | 0x80 | rcode)); // QR, RD copied, RA
        BinaryPrimitives.WriteUInt16BigEndian(rs[6..], (ushort)addrs.Count);
        BinaryPrimitives.WriteUInt16BigEndian(rs[8..], 0);
        BinaryPrimitives.WriteUInt16BigEndian(rs[10..], 0);
        int o = qend;
        foreach (uint a in addrs)
        {
            BinaryPrimitives.WriteUInt16BigEndian(rs[o..], 0xc00c);
            BinaryPrimitives.WriteUInt16BigEndian(rs[(o + 2)..], 1);
            BinaryPrimitives.WriteUInt16BigEndian(rs[(o + 4)..], 1);
            BinaryPrimitives.WriteUInt32BigEndian(rs[(o + 6)..], 60);
            BinaryPrimitives.WriteUInt16BigEndian(rs[(o + 10)..], 4);
            BinaryPrimitives.WriteUInt32BigEndian(rs[(o + 12)..], a);
            o += 16;
        }
        Loop.Post(_ => SendUdp(dst, 53, src, sport, r), null);
    }

    // --- TCP ---------------------------------------------------------------------

    void TcpInput(byte[] f, uint dst, int l4, int end)
    {
        if (end - l4 < 20) return;
        Span<byte> s = f;
        int hl = (f[l4 + 12] >> 4) * 4;
        if (hl < 20 || hl > end - l4) return; // inside the fixed header, or past the segment's end
        var seg = new Segment
        {
            SPort = BinaryPrimitives.ReadUInt16BigEndian(s[l4..]),
            DPort = BinaryPrimitives.ReadUInt16BigEndian(s[(l4 + 2)..]),
            Seq = BinaryPrimitives.ReadUInt32BigEndian(s[(l4 + 4)..]),
            Ack = BinaryPrimitives.ReadUInt32BigEndian(s[(l4 + 8)..]),
            Flags = f[l4 + 13],
            Win = BinaryPrimitives.ReadUInt16BigEndian(s[(l4 + 14)..]),
        };
        int poff = l4 + hl;
        var payload = new ReadOnlyMemory<byte>(f, poff, end - poff);
        var key = (seg.SPort, dst, seg.DPort);
        _tcp.TryGetValue(key, out TcpConn? c);
        if ((seg.Flags & (Syn | Ack)) == Syn)
        {
            if (c is not null && c.Irs == seg.Seq)
            {
                c.Input(seg, payload);
                return;
            }
            c?.Close();
            if (_tcp.Count >= MaxTcp || _halfOpen >= MaxHalfOpen)
            {
                // Refused like a closed port: the guest's connect fails at once, and nothing is held for it.
                Interlocked.Increment(ref Stats.Refused);
                LogCap(_tcp.Count >= MaxTcp ? $"tcp: {MaxTcp} connections open, refusing more" : $"tcp: {MaxHalfOpen} connections half-open, refusing more");
                SendTcp(dst, seg.DPort, seg.SPort, seg.Seq + 1, 0, null, Rst | Ack, 0, 0, default, 0);
                return;
            }
            for (int i = l4 + 20; i < poff;)
            {
                byte kind = f[i];
                if (kind == 0) break;
                if (kind == 1)
                {
                    i++;
                    continue;
                }
                if (i + 1 >= poff) break;
                if (kind == 2 && i + 3 < poff) seg.Mss = BinaryPrimitives.ReadUInt16BigEndian(s[(i + 2)..]);
                if (kind == 3 && i + 2 < poff) seg.WScale = Math.Min(f[i + 2], (byte)14);
                i += Math.Max(2, (int)f[i + 1]);
            }
            c = new TcpConn(this, key, seg);
            _tcp[key] = c;
            _halfOpen++;
            Stats.TcpOpened++;
            c.Connect();
            return;
        }
        if (c is not null)
        {
            c.Input(seg, payload);
            return;
        }
        if ((seg.Flags & Rst) != 0) return;
        // No such connection: reset.
        if ((seg.Flags & Ack) != 0)
            SendTcp(dst, seg.DPort, seg.SPort, 0, 0, null, Rst, seg.Ack, 0, default, 0);
        else
            SendTcp(dst, seg.DPort, seg.SPort, seg.Seq + (uint)payload.Length + ((seg.Flags & Fin) != 0 ? 1u : 0u), 0, null, Rst | Ack, 0, 0, default, 0);
    }
}

internal struct Segment
{
    public ushort SPort, DPort;
    public uint Seq, Ack;
    public byte Flags;
    public ushort Win;
    public int? Mss, WScale;
}

/// <summary>One UDP flow: a guest port and a remote address and port. Its events come from the backend.</summary>
internal sealed class UdpFlow(NetStack stack, ushort gport, uint ip, ushort port, byte[] quote) : INetDatagramEvents
{
    public readonly ushort GPort = gport;
    public readonly uint Ip = ip;
    public readonly ushort Port = port;
    public (ushort, uint, ushort) Key => (GPort, Ip, Port);
    public INetDatagramSocket? Sock;
    /// <summary>The IP header and first 8 bytes of the last datagram (ICMP errors quote it).</summary>
    public byte[] Quote = quote;
    public long LastActive;
    public bool Closed;

    public void OnMessage(ReadOnlyMemory<byte> data) => stack.Loop.Post(_ => stack.UdpMessage(this, data), null);

    public void OnClose(Exception? error)
    {
        // During Udp() (on the loop, before Sock is set): at once, so UdpOpen sees it.
        if (stack.Loop.IsCurrent && Sock is null) stack.UdpClosed(this, error);
        else stack.Loop.Post(_ => stack.UdpClosed(this, error), null);
    }
}

/// <summary>FIFO of bytes with random-access reads from the front (net.ts ByteQueue).</summary>
internal sealed class ByteQueue
{
    ReadOnlyMemory<byte>[] _chunks = new ReadOnlyMemory<byte>[16];
    int _first, _count;
    /// <summary>Offset into the first chunk.</summary>
    int _head;

    public long Length { get; private set; }

    public void Push(ReadOnlyMemory<byte> m)
    {
        if (m.IsEmpty) return;
        if (_count == _chunks.Length)
        {
            var n = new ReadOnlyMemory<byte>[_chunks.Length * 2];
            for (int i = 0; i < _count; i++) n[i] = _chunks[(_first + i) % _chunks.Length];
            _chunks = n;
            _first = 0;
        }
        _chunks[(_first + _count) % _chunks.Length] = m;
        _count++;
        Length += m.Length;
    }

    public void Drop(long n)
    {
        Length -= n;
        while (n > 0)
        {
            ref ReadOnlyMemory<byte> c = ref _chunks[_first];
            int avail = c.Length - _head;
            if (n < avail)
            {
                _head += (int)n;
                return;
            }
            n -= avail;
            c = default;
            _first = (_first + 1) % _chunks.Length;
            _count--;
            _head = 0;
        }
    }

    public void CopyTo(Span<byte> dst, int offset)
    {
        int i = 0;
        long pos = _head + (long)offset;
        while (pos >= _chunks[(_first + i) % _chunks.Length].Length) pos -= _chunks[(_first + i++) % _chunks.Length].Length;
        while (!dst.IsEmpty)
        {
            ReadOnlySpan<byte> c = _chunks[(_first + i++) % _chunks.Length].Span;
            int take = (int)Math.Min(dst.Length, c.Length - pos);
            c.Slice((int)pos, take).CopyTo(dst);
            dst = dst[take..];
            pos = 0;
        }
    }
}
