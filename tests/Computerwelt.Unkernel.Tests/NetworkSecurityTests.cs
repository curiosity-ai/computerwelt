// What an untrusted guest can make the host's network stack do, without booting one: raw
// frames into a NetStack over a fake backend (flow control, connection and lookup caps),
// the address rules, the sniffers fed a byte at a time, the HTTP path rules, and the
// queues of the HTTP/2 session and the in-process HTTP routes.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Computerwelt.Unkernel.Network;

namespace Computerwelt.Unkernel.Tests;

/// <summary>A backend that connects nothing: it records what it was asked and what it was given.</summary>
internal sealed class FakeBackend : INetBackend
{
    /// <summary>Report connections up as soon as they are asked for (else never).</summary>
    public bool ConnectAtOnce = true;

    /// <summary>What a connection reports as <see cref="INetConnection.Buffered"/>; default: every byte written (it never sends).</summary>
    public Func<FakeConn, long>? BufferedOf;

    public readonly List<FakeConn> Conns = [];
    public int Lookups;

    public int ConnCount
    {
        get
        {
            lock (Conns) return Conns.Count;
        }
    }

    public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
    {
        var c = new FakeConn(this, remote);
        lock (Conns) Conns.Add(c);
        if (ConnectAtOnce) events.OnConnect();
        return c;
    }

    public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => null;

    // A resolver that never answers.
    public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Lookups);
        return new TaskCompletionSource<IReadOnlyList<string>>().Task;
    }

    public void Close() { }
}

internal sealed class FakeConn(FakeBackend owner, NetEndpoint remote) : INetConnection
{
    public readonly NetEndpoint Remote = remote;
    public long Written;
    public volatile bool Destroyed;

    public void Write(ReadOnlyMemory<byte> data) => Interlocked.Add(ref Written, data.Length);
    public void End() { }
    public void Destroy() => Destroyed = true;
    public void Pause() { }
    public void Resume() { }
    public long Buffered => owner.BufferedOf?.Invoke(this) ?? Interlocked.Read(ref Written);
}

/// <summary>A NetStack fed raw frames as the guest's kernel would, its answers parsed.</summary>
internal sealed class StackRig
{
    public const uint Remote = 0x5DB8D70E;     // 93.184.215.14
    public readonly NetStack Stack;
    public readonly FakeBackend Backend = new();
    public readonly List<string> Log = [];
    public readonly ConcurrentDictionary<ushort, uint> SynAcks = new();   // guest port -> the stack's ISS
    public readonly ConcurrentDictionary<ushort, int> Resets = new();     // guest port -> RSTs sent to it
    public readonly ConcurrentDictionary<ushort, uint> LastAck = new();   // guest port -> the last ACK number
    public readonly ConcurrentQueue<byte[]> Udp = new();

    public StackRig(NetworkOptions? options = null)
    {
        NetworkOptions o = (options ?? new NetworkOptions { AllowedHosts = ["93.184.215.14"] }) with { Backend = Backend };
        Stack = new NetStack(o, Output, m => { lock (Log) Log.Add(m); });
    }

    void Output(byte[] f)
    {
        if (f.Length < 34) return;
        if (f[23] == NetStack.ProtoUdp)
        {
            Udp.Enqueue(f);
            return;
        }
        if (f[23] != NetStack.ProtoTcp || f.Length < 54) return;
        ushort gport = BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(36));
        byte flags = f[47];
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(38)), ack = BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(42));
        if ((flags & (NetStack.Syn | NetStack.Ack)) == (NetStack.Syn | NetStack.Ack)) SynAcks[gport] = seq;
        if ((flags & NetStack.Rst) != 0) Resets.AddOrUpdate(gport, 1, (_, n) => n + 1);
        else if ((flags & NetStack.Ack) != 0) LastAck[gport] = ack;
    }

    public static byte[] Tcp(ushort sport, uint dst, ushort dport, uint seq, uint ack, byte flags, ushort win, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> opts = default)
    {
        int hl = 20 + opts.Length;
        var f = new byte[14 + 20 + hl + payload.Length];
        f[12] = 8;
        f[14] = 0x45;
        int total = 20 + hl + payload.Length;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(16), (ushort)(total > 65535 ? 0 : total));
        f[22] = 64;
        f[23] = NetStack.ProtoTcp;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(26), NetStack.GuestAddress);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(30), dst);
        const int t = 34;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(t), sport);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(t + 2), dport);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(t + 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(t + 8), ack);
        f[t + 12] = (byte)((hl / 4) << 4);
        f[t + 13] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(t + 14), win);
        opts.CopyTo(f.AsSpan(t + 20));
        payload.CopyTo(f.AsSpan(t + hl));
        return f;
    }

    public static byte[] Udp4(ushort sport, uint dst, ushort dport, ReadOnlySpan<byte> payload)
    {
        var f = new byte[14 + 20 + 8 + payload.Length];
        f[12] = 8;
        f[14] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(16), (ushort)(28 + payload.Length));
        f[22] = 64;
        f[23] = NetStack.ProtoUdp;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(26), NetStack.GuestAddress);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(30), dst);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(34), sport);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(36), dport);
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(38), (ushort)(8 + payload.Length));
        payload.CopyTo(f.AsSpan(42));
        return f;
    }

    public void Send(byte[] frame) => Stack.Send(frame);

    /// <summary>Waits until everything posted to the loop so far (and what that posted) has run.</summary>
    public async Task Settle()
    {
        for (int i = 0; i < 4; i++)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Stack.Loop.Post(() => done.SetResult());
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    public static async Task Until(Func<bool> condition, string what, int seconds = 30)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail("timed out waiting for " + what);
            await Task.Delay(10);
        }
    }

    // Window scale 7 offered: the stack answers with its own (4), so its window can reach 256 KiB.
    static readonly byte[] WScale = [1, 3, 3, 7];

    /// <summary>Opens a connection from guest port <paramref name="sport"/> (ISS <paramref name="iss"/>); returns the stack's ISS.</summary>
    public async Task<uint> Open(ushort sport, uint iss, ushort port = 5000)
    {
        Send(Tcp(sport, Remote, port, iss, 0, NetStack.Syn, 65535, default, WScale));
        await Until(() => SynAcks.ContainsKey(sport), "the SYN-ACK");
        uint s = SynAcks[sport];
        Send(Tcp(sport, Remote, port, iss + 1, s + 1, NetStack.Ack, 65535, default));
        await Settle();
        return s;
    }
}

public class TcpFlowControlTests
{
    [Fact]
    public async Task DataPastTheAdvertisedWindow_IsDropped_NotBuffered()
    {
        var rig = new StackRig();
        const uint iss = 1000;
        uint s = await rig.Open(40000, iss);
        // The backend never sends a byte on: a guest that ignores the window sends 6 MB anyway.
        byte[] chunk = new byte[30000];
        uint seq = iss + 1;
        for (int i = 0; i < 200; i++)
        {
            rig.Send(StackRig.Tcp(40000, StackRig.Remote, 5000, seq, s + 1, NetStack.Ack | NetStack.Psh, 65535, chunk));
            seq += (uint)chunk.Length;
        }
        await rig.Settle();
        FakeConn c = Assert.Single(rig.Backend.Conns);
        Assert.InRange(c.Written, 1, NetStack.RcvBuf);
        // What was taken is what was acknowledged: the guest knows to send the rest again.
        Assert.Equal(iss + 1 + (uint)c.Written, rig.LastAck[40000]);
        Assert.False(c.Destroyed);
    }

    [Fact]
    public async Task AZeroWindowProbe_IsAnsweredWithoutTakingTheByte()
    {
        var rig = new StackRig();
        const uint iss = 5;
        uint s = await rig.Open(40001, iss);
        uint seq = iss + 1;
        byte[] chunk = new byte[64 * 1024];
        for (int i = 0; i < 4; i++)
        {
            rig.Send(StackRig.Tcp(40001, StackRig.Remote, 5000, seq, s + 1, NetStack.Ack, 65535, chunk));
            seq += (uint)chunk.Length;
        }
        await rig.Settle();
        FakeConn c = Assert.Single(rig.Backend.Conns);
        Assert.Equal(NetStack.RcvBuf, c.Written);
        rig.Send(StackRig.Tcp(40001, StackRig.Remote, 5000, seq, s + 1, NetStack.Ack | NetStack.Fin, 65535, "x"u8));
        await rig.Settle();
        Assert.Equal(NetStack.RcvBuf, c.Written);
        Assert.Equal(seq, rig.LastAck[40001]);   // neither the byte nor the FIN after it
    }

    /// <summary>A keepalive or zero-window probe: no data, one byte below the window. The guest resets a connection that never answers it.</summary>
    [Fact]
    public async Task AKeepaliveProbe_IsAcknowledged()
    {
        var rig = new StackRig();
        const uint iss = 500;
        uint s = await rig.Open(40003, iss);
        rig.LastAck.Clear();
        rig.Send(StackRig.Tcp(40003, StackRig.Remote, 5000, iss + 1, s + 1, NetStack.Ack, 65535, default));
        await rig.Settle();
        Assert.Empty(rig.LastAck);              // a plain ACK in the window is not answered
        rig.Send(StackRig.Tcp(40003, StackRig.Remote, 5000, iss, s + 1, NetStack.Ack, 65535, default));
        await rig.Settle();
        Assert.Equal(iss + 1, rig.LastAck[40003]);
        Assert.False(rig.Resets.ContainsKey(40003));
    }

    [Fact]
    public async Task ABackendHoldingPastTheCap_ResetsTheConnection()
    {
        var rig = new StackRig();
        // A backend that holds far more than it was given (or than it says it was).
        rig.Backend.BufferedOf = c => Interlocked.Read(ref c.Written) > 0 ? NetStack.MaxBuffered : 0;
        const uint iss = 77;
        uint s = await rig.Open(40002, iss);
        rig.Send(StackRig.Tcp(40002, StackRig.Remote, 5000, iss + 1, s + 1, NetStack.Ack, 65535, new byte[1000]));
        rig.Send(StackRig.Tcp(40002, StackRig.Remote, 5000, iss + 1001, s + 1, NetStack.Ack, 65535, new byte[1000]));
        await rig.Settle();
        FakeConn c = Assert.Single(rig.Backend.Conns);
        Assert.Equal(1000, c.Written);
        Assert.True(c.Destroyed);
        Assert.True(rig.Resets.ContainsKey(40002));
        lock (rig.Log) Assert.Contains(rig.Log, l => l.Contains("buffered toward the host", StringComparison.Ordinal));
    }
}

/// <summary>Header lengths that do not fit their packet: the packet is dropped, and what follows still works.</summary>
public class MalformedHeaderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(4)]    // 16 bytes: the TCP header would begin inside the IPv4 one
    public async Task AnIpv4HeaderShorterThan20Bytes_IsDropped(byte ihl)
    {
        var rig = new StackRig();
        byte[] syn = StackRig.Tcp(40100, StackRig.Remote, 5000, 1, 0, NetStack.Syn, 65535, default);
        syn[14] = (byte)(0x40 | ihl);
        rig.Send(syn);
        await rig.Settle();
        Assert.Equal(0, rig.Backend.ConnCount);
        Assert.Equal(0, rig.Stack.Stats.Tx);
        await rig.Open(40101, 1);
        Assert.Equal(1, rig.Backend.ConnCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]    // 16 bytes: shorter than a TCP header
    [InlineData(6)]    // 24 bytes: past the end of a 20-byte segment
    public async Task ATcpDataOffsetOutsideTheSegment_IsDropped(byte words)
    {
        var rig = new StackRig();
        byte[] syn = StackRig.Tcp(40110, StackRig.Remote, 5000, 1, 0, NetStack.Syn, 65535, default);
        syn[34 + 12] = (byte)(words << 4);
        rig.Send(syn);
        await rig.Settle();
        Assert.Equal(0, rig.Backend.ConnCount);
        Assert.Equal(0, rig.Stack.Stats.Tx);
        await rig.Open(40111, 1);
        Assert.Equal(1, rig.Backend.ConnCount);
    }

    [Fact]
    public async Task HeaderBytesAreNeverTakenAsPayload()
    {
        var rig = new StackRig();
        uint s = await rig.Open(40120, 1);
        byte[] data = StackRig.Tcp(40120, StackRig.Remote, 5000, 2, s + 1, NetStack.Ack, 65535, "x"u8);
        data[34 + 12] = 4 << 4;
        rig.Send(data);
        await rig.Settle();
        Assert.Equal(0, Assert.Single(rig.Backend.Conns).Written);
    }
}

public class TcpConnectionCapTests
{
    [Fact]
    public async Task HalfOpenConnections_AreCapped_AndAClosedOneFreesItsSlot()
    {
        var rig = new StackRig();
        rig.Backend.ConnectAtOnce = false;   // every connect stays pending, as to a host that never answers
        for (ushort p = 1024; p < 1024 + 300; p++) rig.Send(StackRig.Tcp(p, StackRig.Remote, 5000, 7, 0, NetStack.Syn, 65535, default));
        await StackRig.Until(() => rig.Backend.ConnCount == NetStack.MaxHalfOpen && rig.Resets.Count == 300 - NetStack.MaxHalfOpen, "the cap");
        await rig.Settle();
        Assert.Equal(NetStack.MaxHalfOpen, rig.Backend.ConnCount);
        Assert.Equal(300 - NetStack.MaxHalfOpen, rig.Resets.Count);
        Assert.Equal(300 - NetStack.MaxHalfOpen, rig.Stack.Stats.Refused);

        // The guest gives one up: its slot is free again.
        rig.Send(StackRig.Tcp(1024, StackRig.Remote, 5000, 8, 0, NetStack.Rst, 0, default));
        rig.Send(StackRig.Tcp(60000, StackRig.Remote, 5000, 7, 0, NetStack.Syn, 65535, default));
        await StackRig.Until(() => rig.Backend.ConnCount == NetStack.MaxHalfOpen + 1, "the next connect");
        Assert.True(rig.Backend.Conns[0].Destroyed);
    }

    [Fact]
    public async Task Connections_AreCapped()
    {
        var rig = new StackRig();
        int opened = 0;
        for (int batch = 0; batch < 11; batch++)
        {
            var ports = new List<ushort>();
            for (int i = 0; i < 100; i++) ports.Add((ushort)(2000 + batch * 100 + i));
            foreach (ushort p in ports) rig.Send(StackRig.Tcp(p, StackRig.Remote, 5000, 7, 0, NetStack.Syn, 65535, default));
            await StackRig.Until(() => ports.TrueForAll(p => rig.SynAcks.ContainsKey(p) || rig.Resets.ContainsKey(p)), "the answers");
            foreach (ushort p in ports)
            {
                if (!rig.SynAcks.TryGetValue(p, out uint s)) continue;
                rig.Send(StackRig.Tcp(p, StackRig.Remote, 5000, 8, s + 1, NetStack.Ack, 65535, default));
                opened++;
            }
            await rig.Settle();
        }
        Assert.Equal(NetStack.MaxTcp, opened);
        Assert.Equal(NetStack.MaxTcp, rig.Backend.ConnCount);
        Assert.Equal(1100 - NetStack.MaxTcp, rig.Resets.Count);
    }

    [Fact]
    public async Task ASniffedPort_HoldsNoMoreThanItsCap_AndSniffsEachByteOnce()
    {
        // Nothing allowed: a request head that never ends, a byte a segment, is decided at the cap.
        var rig = new StackRig(new NetworkOptions { SniffMaxBytes = 16 * 1024 });
        const uint iss = 1;
        rig.Send(StackRig.Tcp(41000, StackRig.Remote, 80, iss, 0, NetStack.Syn, 65535, default, [1, 3, 3, 7]));
        await StackRig.Until(() => rig.SynAcks.ContainsKey(41000), "the SYN-ACK");
        uint s = rig.SynAcks[41000];
        rig.Send(StackRig.Tcp(41000, StackRig.Remote, 80, iss + 1, s + 1, NetStack.Ack, 65535, default));
        byte[] head = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n" + string.Concat(Enumerable.Repeat("X: y\r\n", 4000)));
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < head.Length && !rig.Resets.ContainsKey(41000); i++)
            rig.Send(StackRig.Tcp(41000, StackRig.Remote, 80, iss + 1 + (uint)i, s + 1, NetStack.Ack, 65535, head.AsSpan(i, 1)));
        await StackRig.Until(() => rig.Resets.ContainsKey(41000), "the refusal");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"{sw.Elapsed}");
        Assert.Equal(0, rig.Backend.ConnCount);
    }
}

public class DnsCapTests
{
    static byte[] Query(ushort id, string name)
    {
        var q = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (string label in name.Split('.'))
        {
            q.Add((byte)label.Length);
            q.AddRange(Encoding.ASCII.GetBytes(label));
        }
        q.AddRange([0, 0, 1, 0, 1]);
        return [.. q];
    }

    [Fact]
    public async Task LookupsInFlight_AreCapped_AndTheRestAreServFail()
    {
        var rig = new StackRig(new NetworkOptions { AllowedHosts = ["*"] });
        for (int i = 0; i < 40; i++) rig.Send(StackRig.Udp4((ushort)(30000 + i), NetStack.DnsServer, 53, Query((ushort)i, $"n{i}.example.org")));
        await StackRig.Until(() => rig.Udp.Count == 40 - NetStack.MaxDnsLookups, "the SERVFAILs");
        await rig.Settle();
        Assert.Equal(NetStack.MaxDnsLookups, rig.Backend.Lookups);
        foreach (byte[] f in rig.Udp)
        {
            Assert.Equal(53, BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(34)));
            Assert.Equal(2, f[42 + 3] & 0xF);                                     // SERVFAIL
            Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(42 + 6)));   // no answers
        }
    }
}

public class AddressPolicyTests
{
    [Theory]
    [InlineData("0.0.0.0", "Denied")]
    [InlineData("0.1.2.3", "Denied")]
    [InlineData("127.0.0.1", "Denied")]
    [InlineData("127.255.0.9", "Denied")]
    [InlineData("169.254.169.254", "Denied")]
    [InlineData("198.18.0.1", "Denied")]
    [InlineData("192.0.0.170", "Denied")]
    [InlineData("224.0.0.1", "Denied")]
    [InlineData("240.0.0.1", "Denied")]
    [InlineData("255.255.255.255", "Denied")]
    [InlineData("::", "Denied")]
    [InlineData("::1", "Denied")]
    [InlineData("::127.0.0.1", "Denied")]
    [InlineData("::ffff:127.0.0.1", "Denied")]
    [InlineData("::ffff:0.0.0.0", "Denied")]
    [InlineData("::ffff:169.254.169.254", "Denied")]
    [InlineData("64:ff9b::7f00:1", "Denied")]
    [InlineData("fe80::1", "Denied")]
    [InlineData("ff02::1", "Denied")]
    [InlineData("10.0.0.1", "Private")]
    [InlineData("172.16.0.1", "Private")]
    [InlineData("172.31.255.255", "Private")]
    [InlineData("192.168.1.1", "Private")]
    [InlineData("100.64.0.1", "Private")]
    [InlineData("100.127.255.254", "Private")]
    [InlineData("::ffff:10.1.2.3", "Private")]
    [InlineData("fd00::1", "Private")]
    [InlineData("fc00::1", "Private")]
    [InlineData("172.32.0.1", "Public")]
    [InlineData("100.128.0.1", "Public")]
    [InlineData("93.184.215.14", "Public")]
    [InlineData("192.0.2.1", "Denied")]
    [InlineData("198.51.100.1", "Denied")]
    [InlineData("203.0.113.255", "Denied")]
    [InlineData("198.51.101.1", "Public")]
    [InlineData("2606:2800:220:1::1", "Public")]
    public void Classify(string address, string expected) => Assert.Equal(expected, AddressPolicy.Classify(IPAddress.Parse(address)).ToString());

    [Theory]
    [InlineData(0x00000000u)]
    [InlineData(0x7F000001u)]
    [InlineData(0xA9FEA9FEu)]   // 169.254.169.254
    [InlineData(0xE0000001u)]
    [InlineData(0xFFFFFFFFu)]
    public void TheGuestCannotDial_ThisHost_LinkLocal_OrReservedSpace(uint ip) => Assert.Null(NetStack.BackendHostOf(ip, hostLoopback: true));

    [Fact]
    public async Task DirectBackend_NeverResolvesANameToThisHost_AndHonoursPublicOnly()
    {
        // localhost resolves to loopback only: refused, whatever allowed it.
        SocketException e = await Assert.ThrowsAsync<SocketException>(() => DirectBackend.ResolveAsync(new NetEndpoint("localhost", 80), default));
        Assert.Equal(SocketError.ConnectionRefused, e.SocketErrorCode);
        Assert.False(DirectBackend.Reachable(IPAddress.Any, publicOnly: false));
        Assert.False(DirectBackend.Reachable(IPAddress.Parse("169.254.169.254"), publicOnly: false));
        Assert.True(DirectBackend.Reachable(IPAddress.Parse("10.1.2.3"), publicOnly: false));
        Assert.False(DirectBackend.Reachable(IPAddress.Parse("10.1.2.3"), publicOnly: true));
        Assert.True(DirectBackend.Reachable(IPAddress.Parse("93.184.215.14"), publicOnly: true));
        // A literal the host chose goes as it is; one the wildcard let through must be public.
        Assert.Equal(IPAddress.Loopback, await DirectBackend.ResolveAsync(new NetEndpoint("127.0.0.1", 80), default));
        await Assert.ThrowsAsync<SocketException>(() => DirectBackend.ResolveAsync(new NetEndpoint("0.0.0.0", 80) { PublicOnly = true }, default));
        await Assert.ThrowsAsync<SocketException>(() => DirectBackend.ResolveAsync(new NetEndpoint("192.168.0.1", 80) { PublicOnly = true }, default));
    }

    [Fact]
    public async Task DirectBackend_RefusesToConnectANameThatIsOnlyThisHost()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try
        {
            var b = new DirectBackend();
            var ev = new ConnEvents();
            b.Connect(new NetEndpoint("localhost", ((IPEndPoint)l.LocalEndpoint).Port), ev);
            Exception? err = await ev.Closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.IsType<SocketException>(err);
            Assert.False(l.Pending());
        }
        finally
        {
            l.Stop();
        }
    }

    sealed class Recorder : INetBackend
    {
        public readonly List<NetEndpoint> Connects = [];

        public INetConnection Connect(NetEndpoint remote, INetConnectionEvents events)
        {
            lock (Connects) Connects.Add(remote);
            events.OnClose(NetPolicyBackend.RefusedError());
            return new FakeConn(new FakeBackend(), remote);
        }

        public INetDatagramSocket? Udp(NetEndpoint remote, INetDatagramEvents events) => null;
        public Task<IReadOnlyList<string>> LookupAsync(string name, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
        public void Close() { }
    }

    internal sealed class ConnEvents : INetConnectionEvents
    {
        public readonly TaskCompletionSource<Exception?> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnConnect() { }
        public void OnData(ReadOnlyMemory<byte> data) { }
        public void OnEnd() { }
        public void OnDrain() { }
        public void OnClose(Exception? error) => Closed.TrySetResult(error);
    }

    /// <summary>Where a guest connection to <paramref name="dialled"/> (and, on port 80, a request naming <paramref name="hostHeader"/>) goes.</summary>
    static async Task<NetEndpoint?> Where(string[] allowed, string dialled, int port, string? hostHeader = null, bool hostLoopback = false, Func<NetPolicyInfo, ValueTask<NetPolicyVerdict>>? policy = null)
    {
        var loop = new NetLoop(_ => { });
        var inner = new Recorder();
        var b = new NetPolicyBackend(inner, new NetworkOptions { AllowedHosts = allowed, HostLoopback = hostLoopback, Policy = policy }, loop, _ => { }, new NetStats());
        var ev = new ConnEvents();
        loop.Post(() =>
        {
            INetConnection c = b.Connect(new NetEndpoint(dialled, port), ev);
            if (hostHeader is not null) c.Write(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {hostHeader}\r\n\r\n"));
        });
        await ev.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (inner.Connects) return inner.Connects.Count == 0 ? null : Assert.Single(inner.Connects);
    }

    [Fact]
    public async Task TheWildcard_MeansThePublicInternet()
    {
        // A public address or a name: allowed, and the backend is told to keep the name public.
        Assert.Equal(new NetEndpoint("93.184.215.14", 22) { PublicOnly = true }, await Where(["*"], "93.184.215.14", 22));
        Assert.Equal(new NetEndpoint("internal.example", 80) { PublicOnly = true }, await Where(["*"], "93.184.215.14", 80, "internal.example"));
        // A private address, dialled or written in a Host header, and this host's loopback: not by "*".
        Assert.Null(await Where(["*"], "192.168.1.10", 22));
        Assert.Null(await Where(["*"], "10.0.0.5", 6379));
        Assert.Null(await Where(["*"], "93.184.215.14", 80, "172.17.0.1"));
        Assert.Null(await Where(["*"], "127.0.0.1", 8080, hostLoopback: true));
        Assert.Null(await Where(["*"], "93.184.215.14", 80, "10.0.2.2", hostLoopback: true));
        Assert.Null(await Where(["*"], "93.184.215.14", 80, "169.254.169.254"));
    }

    [Fact]
    public async Task APolicysAllowPublic_ReachesWhatTheWildcardReaches()
    {
        // A host's own rules with a "*" of their own (a policy, not AllowedHosts) ask for the same reach.
        Func<NetPolicyInfo, ValueTask<NetPolicyVerdict>> star = _ => ValueTask.FromResult(NetPolicyVerdict.AllowPublic);

        Assert.Equal(new NetEndpoint("93.184.215.14", 22) { PublicOnly = true }, await Where([], "93.184.215.14", 22, policy: star));
        Assert.Equal(new NetEndpoint("internal.example", 80) { PublicOnly = true }, await Where([], "93.184.215.14", 80, "internal.example", policy: star));
        Assert.Null(await Where([], "192.168.1.10", 22, policy: star));
        Assert.Null(await Where([], "10.0.0.5", 6379, policy: star));
        Assert.Null(await Where([], "93.184.215.14", 80, "172.17.0.1", policy: star));
        Assert.Null(await Where([], "127.0.0.1", 8080, hostLoopback: true, policy: star));
        Assert.Null(await Where([], "93.184.215.14", 80, "10.0.2.2", hostLoopback: true, policy: star));
        Assert.Null(await Where([], "93.184.215.14", 80, "169.254.169.254", policy: star));

        // Allow is the policy naming the host: a private address is reached, and nothing marks the name public.
        Func<NetPolicyInfo, ValueTask<NetPolicyVerdict>> named = _ => ValueTask.FromResult(NetPolicyVerdict.Allow);
        Assert.Equal(new NetEndpoint("192.168.1.10", 22), await Where([], "192.168.1.10", 22, policy: named));
        Assert.Equal(new NetEndpoint("db.corp.example", 80), await Where([], "93.184.215.14", 80, "db.corp.example", policy: named));
    }

    [Fact]
    public async Task APatternThatNamesTheHost_ReachesPrivateAddresses()
    {
        Assert.Equal(new NetEndpoint("192.168.1.10", 22), await Where(["192.168.1.10"], "192.168.1.10", 22));
        Assert.Equal(new NetEndpoint("127.0.0.1", 8080), await Where(["*", "127.0.0.1:8080"], "127.0.0.1", 8080, hostLoopback: true));
        Assert.Equal(new NetEndpoint("db.corp.example", 80), await Where(["*.corp.example"], "93.184.215.14", 80, "db.corp.example"));
        // Still never link-local or this host through a Host header.
        Assert.Null(await Where(["169.254.169.254"], "93.184.215.14", 80, "169.254.169.254"));
    }
}

public class SnifferTests
{
    static readonly string[] HttpCases =
    [
        "GET / HTTP/1.1\r\nHost: Example.ORG:8080\r\n\r\n",
        "GET / HTTP/1.0\r\n\r\n",
        "SSH-2.0-OpenSSH\r\n",
        "GET / HTTP/1.1\r\nAccept: */*\r\nhost: [::1]:80\r\n\r\n",
        "POST /x HTTP/1.1\r\nX: y\r\nHost:\ta.b\r\n\r\n",
        "GET  / HTTP/1.1\r\nHost: a\r\n\r\n",
        "GET\t/ HTTP/1.1\r\n",
        "ABCDEFGHIJKLMNOPQRSTU / HTTP/1.1\r\n",
        "GET / HTTP/1.1\rX\r\n",
        "GET / x HTTP/1.1\r\n",
        "\x16\x03\x01",
    ];

    [Fact]
    public void Http_FedAByteAtATime_SaysWhatItSaysFedWhole()
    {
        foreach (string text in HttpCases)
        {
            byte[] b = Encoding.Latin1.GetBytes(text);
            var inc = new NetPolicyBackend.HttpSniffer();
            for (int n = 1; n <= b.Length; n++)
            {
                Sniffed? whole = NetPolicyBackend.SniffHttp(b.AsSpan(0, n));
                Sniffed? reference = ReferenceSniffHttp(b.AsSpan(0, n));
                Sniffed? step = inc.Feed(b.AsSpan(0, n));
                Assert.True(whole == step && reference == step, $"{text.ReplaceLineEndings("|")} at {n}: {reference} / {whole} vs {step}");
                if (step is not null) break;
            }
        }
    }

    /// <summary>The sniffer as it was before it was incremental (re-reads everything), as the oracle.</summary>
    static Sniffed? ReferenceSniffHttp(ReadOnlySpan<byte> b)
    {
        string text = Encoding.Latin1.GetString(b);
        string[] lines = text.Split('\n');
        int complete = lines.Length - 1;
        if (complete == 0) return Regex.IsMatch(text, @"^[A-Z]{0,20}(?: \S*(?: \S*)?)?\r?\z", RegexOptions.CultureInvariant) ? null : new Sniffed();
        if (!Regex.IsMatch(lines[0].TrimEnd('\r'), @"^[A-Z]{1,20} \S+ HTTP/1\.[01]\z", RegexOptions.CultureInvariant)) return new Sniffed();
        for (int i = 1; i < complete; i++)
        {
            string line = lines[i].EndsWith('\r') ? lines[i][..^1] : lines[i];
            if (line.Length == 0) return new Sniffed(SniffProtocol.Http);
            Match m = Regex.Match(line, @"^host:[ \t]*(.*?)[ \t]*\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
            if (!m.Success) continue;
            string v = m.Groups[1].Value;
            string host = v.StartsWith('[') ? (v.IndexOf(']', StringComparison.Ordinal) is var close and >= 0 ? v[1..close] : v[1..^1]) : Regex.Replace(v, @":\d*\z", "");
            return new Sniffed(SniffProtocol.Http, NetPolicyBackend.NormHost(host));
        }
        return null;
    }

    [Fact]
    public void Http_ANeverEndingHead_IsLinear()
    {
        byte[] b = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n" + string.Concat(Enumerable.Repeat("X: y\r\n", 20000)));
        var inc = new NetPolicyBackend.HttpSniffer();
        var sw = Stopwatch.StartNew();
        for (int n = 1; n <= b.Length; n++) Assert.Null(inc.Feed(b.AsSpan(0, n)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"{sw.Elapsed}");
    }

    [Fact]
    public void Tls_ANeverEndingClientHello_IsLinear_AndARealOneIsFoundAtItsLastByte()
    {
        // A ClientHello announcing 16 MiB, in full records: nothing is decided, and nothing is re-read.
        var tls = new byte[128 * 1024];
        tls[0] = 22; tls[1] = 3; tls[2] = 1; tls[3] = 0x40; tls[4] = 0x00;
        tls[5] = 1; tls[6] = 0xff; tls[7] = 0xff; tls[8] = 0xff;
        for (int off = 5 + 16384; off + 5 < tls.Length; off += 5 + 16384)
        {
            tls[off] = 22; tls[off + 1] = 3; tls[off + 2] = 1; tls[off + 3] = 0x40;
        }
        var inc = new NetPolicyBackend.TlsSniffer();
        var sw = Stopwatch.StartNew();
        for (int n = 1; n <= tls.Length; n++) Assert.Null(inc.Feed(tls.AsSpan(0, n)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"{sw.Elapsed}");

        // A small ClientHello with an SNI, split over two records.
        byte[] hello = ClientHello("a.example");
        byte[] stream = [22, 3, 1, 0, 10, .. hello[..10], 22, 3, 1, (byte)((hello.Length - 10) >> 8), (byte)(hello.Length - 10), .. hello[10..]];
        var inc2 = new NetPolicyBackend.TlsSniffer();
        for (int n = 1; n < stream.Length; n++)
        {
            Assert.Null(inc2.Feed(stream.AsSpan(0, n)));
            Assert.Null(NetPolicyBackend.SniffTls(stream.AsSpan(0, n)));
        }
        Assert.Equal(new Sniffed(SniffProtocol.Tls, "a.example"), inc2.Feed(stream));
        Assert.Equal(new Sniffed(SniffProtocol.Tls, "a.example"), NetPolicyBackend.SniffTls(stream));
        Assert.Equal(new Sniffed(), new NetPolicyBackend.TlsSniffer().Feed("GET "u8));
    }

    /// <summary>A minimal ClientHello handshake message (type, length, body) naming <paramref name="sni"/>.</summary>
    static byte[] ClientHello(string sni)
    {
        byte[] name = Encoding.ASCII.GetBytes(sni);
        var ext = new List<byte> { 0, 0 };                                        // server_name
        int listLen = 3 + name.Length;
        ext.AddRange([(byte)((listLen + 2) >> 8), (byte)(listLen + 2), (byte)(listLen >> 8), (byte)listLen, 0, (byte)(name.Length >> 8), (byte)name.Length]);
        ext.AddRange(name);
        var body = new List<byte> { 3, 3 };
        body.AddRange(new byte[32]);                                              // random
        body.Add(0);                                                              // session id
        body.AddRange([0, 2, 0x13, 0x01]);                                        // one cipher suite
        body.AddRange([1, 0]);                                                    // null compression
        body.AddRange([(byte)(ext.Count >> 8), (byte)ext.Count]);
        body.AddRange(ext);
        return [1, (byte)(body.Count >> 16), (byte)(body.Count >> 8), (byte)body.Count, .. body];
    }
}

public class CanonicalPathTests
{
    [Theory]
    [InlineData("/admin", true)]
    [InlineData("/a/b/", true)]
    [InlineData("/admin;jsessionid=1", true)]
    [InlineData("/caf%C3%A9", true)]
    [InlineData("/a%20b", true)]
    [InlineData("/a%3Bb", true)]
    [InlineData("/%61dmin", true)]           // an escaped ordinary character is forwarded as written
    [InlineData("/ADMIN%2D1", true)]
    [InlineData("/%7euser", true)]
    [InlineData("/%30", true)]
    [InlineData("/%2e%2e/admin", true)]
    [InlineData("/public/..;/admin", false)]
    [InlineData("/public/.;x/admin", false)]
    [InlineData("/public/;/admin", false)]
    [InlineData("/..;", false)]
    [InlineData("/x/../admin", false)]
    [InlineData("/x//admin", false)]
    [InlineData("/x%2Fadmin", false)]
    public void DotSegmentsAndEncodedSeparators_AreNotCanonical(string path, bool canonical) =>
        Assert.Equal(canonical, HeadParser.CanonicalPath(Encoding.ASCII.GetBytes(path)));
}

public class HttpQueueTests
{
    /// <summary>A guest that opens HTTP/2 streams as fast as it may and never reads a byte.</summary>
    sealed class SilentGuest(int streams) : Stream
    {
        readonly ManualResetEventSlim _release = new();
        int _sid = 1, _phase;
        byte[] _cur = [];
        int _at;

        public void Release() => _release.Set();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => 0;
        public override void SetLength(long v) { }
        public override int Read(byte[] b, int o, int c) => Read(b.AsSpan(o, c));

        public override int Read(Span<byte> b)
        {
            if (_at == _cur.Length)
            {
                if (_phase == 0)
                {
                    _cur = [.. "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8, 0, 0, 0, 4, 0, 0, 0, 0, 0];
                    _phase = 1;
                }
                else if (_sid < streams * 2)
                {
                    if (_release.Wait(10)) return 0;
                    var l = new List<byte>();
                    for (int k = 0; k < 32 && _sid < streams * 2; k++, _sid += 2)
                    {
                        byte[] blk = _sid == 1 ? [0x82, 0x87, 0x84, 0x41, 6, (byte)'a', (byte)'.', (byte)'t', (byte)'e', (byte)'s', (byte)'t'] : [0x82, 0x87, 0x84, 0xBE];
                        var h = new byte[9];
                        Http2Session.FrameHeader(h, blk.Length, Http2Session.Headers, (byte)(Http2Session.EndStream | Http2Session.EndHeaders), _sid);
                        l.AddRange(h);
                        l.AddRange(blk);
                    }
                    _cur = [.. l];
                }
                else
                {
                    _release.Wait();
                    return 0;
                }
                _at = 0;
            }
            int n = Math.Min(b.Length, _cur.Length - _at);
            _cur.AsSpan(_at, n).CopyTo(b);
            _at += n;
            return n;
        }

        public override void Write(byte[] b, int o, int c)
        {
            _release.Wait();
            throw new IOException("closed");
        }
    }

    sealed class NoContent : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var m = new HttpResponseMessage(HttpStatusCode.NoContent);
            for (int i = 0; i < 8; i++) m.Headers.TryAddWithoutValidation("x-pad-" + i, new string('p', 100));
            return Task.FromResult(m);
        }
    }

    [Fact]
    public void Http2_ResponseHeaders_CountAgainstTheWritersQueue()
    {
        var guest = new SilentGuest(100_000);
        var session = new Http2Session(guest, new Http2Options
        {
            Rules = CompiledHttpRules.Compile(new HttpInterceptionOptions()),
            Host = "a.test",
            Port = 443,
            MaxStreams = 100,
            Upstream = new HttpMessageInvoker(new NoContent()),
            Record = _ => { },
            Log = _ => { },
            SecretTimeout = TimeSpan.FromSeconds(5),
            SetReadDeadline = _ => { },
            CloseGuestWrite = () => { },
        });
        var t = new Thread(session.Run) { IsBackground = true };
        t.Start();
        System.Reflection.FieldInfo queued = typeof(Http2Session).GetField("_outBytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        long max = 0;
        try
        {
            for (int i = 0; i < 30; i++)
            {
                Thread.Sleep(100);
                max = Math.Max(max, (long)queued.GetValue(session)!);
            }
        }
        finally
        {
            guest.Release();
        }
        Assert.True(t.Join(TimeSpan.FromSeconds(30)));
        // At most the cap, plus a frame for each stream that passed the check at once.
        Assert.True(max > 0);
        Assert.InRange(max, 0, Http2Session.MaxQueuedBytes + 100 * 2048);
    }

    sealed class Blocked : HttpMessageHandler
    {
        public int Calls;
        public readonly TaskCompletionSource<HttpResponseMessage> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Answer.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task HttpRoutes_PipelinedRequests_WaitUnparsed_AndCloseTheWindow()
    {
        var handler = new Blocked();
        var loop = new NetLoop(_ => { });
        var routes = new NetRoutes(new FakeBackend(), new NetworkOptions { HttpRoutes = new Dictionary<string, HttpMessageHandler> { ["api.test"] = handler } }, loop, _ => { });
        byte[] one = "GET / HTTP/1.1\r\nHost: api.test\r\n\r\n"u8.ToArray();
        byte[] all = [.. Enumerable.Range(0, 1000).SelectMany(_ => one)];
        var connected = new TaskCompletionSource<INetConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(() =>
        {
            INetConnection c = routes.Connect(new NetEndpoint("api.test", 80), new AddressPolicyTests.ConnEvents());
            c.Write(all);
            connected.SetResult(c);
        });
        INetConnection conn = await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await StackRig.Until(() => handler.Calls == 1, "the first request");
        // Only the queue's worth was parsed: the rest is buffered, which closes the guest's window.
        Assert.InRange(conn.Buffered, (1000 - NetRoutes.MaxPipelined - 2) * one.Length, all.Length);
        loop.Post(() => routes.Close());
    }
}
