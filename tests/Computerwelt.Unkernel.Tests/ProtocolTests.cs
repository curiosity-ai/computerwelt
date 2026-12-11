using System.Buffers.Binary;
using System.Text;

namespace Computerwelt.Unkernel.Tests;

/// <summary>The wire formats, without a kernel: vsock packets (vsock.ts) and kwtty frames (tty.ts).</summary>
public class ProtocolTests
{
    [Fact]
    public void VsockHeader_RoundTrips()
    {
        var h = new VsockProtocol.Header(2, 3, 49152, 1022, 0, VsockProtocol.TypeStream, VsockProtocol.OpRw, 3, 262144, 77);
        byte[] pkt = VsockProtocol.Encode(h, "abc"u8);
        Assert.Equal(VsockProtocol.HeaderSize + 3, pkt.Length);
        VsockProtocol.Header d = VsockProtocol.Decode(pkt);
        Assert.Equal(h with { Len = 3 }, d);
        // Field offsets as struct virtio_vsock_hdr has them.
        Assert.Equal(1022u, BinaryPrimitives.ReadUInt32LittleEndian(pkt.AsSpan(20)));
        Assert.Equal((ushort)VsockProtocol.OpRw, BinaryPrimitives.ReadUInt16LittleEndian(pkt.AsSpan(30)));
        Assert.Equal("abc", Encoding.ASCII.GetString(pkt, 44, 3));
    }

    [Fact]
    public void VsockKnock_IsARefusedRequestToAPortNothingListensOn()
    {
        var host = new VsockHost(_ => { });
        int knocks = 0;
        byte[] Request(uint port) => VsockProtocol.Encode(
            new VsockProtocol.Header(VsockProtocol.GuestCid, VsockProtocol.HostCid, 50000, port, 0, VsockProtocol.TypeStream, VsockProtocol.OpRequest, 0, 4096, 0), default);
        using (host.OnKnock(1022, () => knocks++))
        {
            host.Receive(Request(1022));
            host.Receive(Request(1023));
            Assert.Equal(1, knocks);
            using (host.Listen(1022))
            {
                host.Receive(Request(1022));
                Assert.Equal(1, knocks);
            }
        }
        host.Receive(Request(1022));
        Assert.Equal(1, knocks);
        Assert.Equal(3, host.Stats.Refused);
    }

    [Fact]
    public void KwttyFrames_ParseHoweverChunked()
    {
        byte[] stream = [.. Kwtty.Frame(Kwtty.Data, "hello"u8), .. Kwtty.Frame(Kwtty.Stderr, "e"u8), .. Kwtty.Frame(Kwtty.Exit, [0, 3, 0], Kwtty.FlagCritical)];
        for (int chunk = 1; chunk <= stream.Length; chunk++)
        {
            var p = new Kwtty.FrameParser();
            var seen = new List<(byte, byte, string)>();
            for (int i = 0; i < stream.Length; i += chunk)
            {
                p.Push(stream.AsSpan(i, Math.Min(chunk, stream.Length - i)));
                while (p.Next(out byte t, out byte f, out ReadOnlyMemory<byte> payload)) seen.Add((t, f, Convert.ToHexString(payload.Span)));
            }
            Assert.Equal([(Kwtty.Data, (byte)0, "68656C6C6F"), (Kwtty.Stderr, (byte)0, "65"), (Kwtty.Exit, Kwtty.FlagCritical, "000300")], seen);
        }
    }

    [Fact]
    public void KwttyOpen_IsTtyTsLayout()
    {
        byte[] open = Kwtty.EncodeOpen("ls", ["-l"], new GuestExecOptions { WorkingDirectory = "/tmp", Environment = new Dictionary<string, string> { ["A"] = "b" } });
        // max_version, rows, cols, xpixel, ypixel
        Assert.Equal("0100" + "0000" + "0000" + "0000" + "0000", Convert.ToHexString(open, 0, 10));
        var opts = new List<(int Tag, string Value)>();
        for (int at = 10; at < open.Length;)
        {
            int n = open[at + 1] | (open[at + 2] << 8);
            opts.Add((open[at], Encoding.UTF8.GetString(open, at + 3, n)));
            at += 3 + n;
        }
        Assert.Equal([(Kwtty.OptEnv, "A=b"), (Kwtty.OptArg | 0x80, "ls"), (Kwtty.OptArg | 0x80, "-l"), (Kwtty.OptCwd | 0x80, "/tmp"), (Kwtty.OptPipes | 0x80, ""), (Kwtty.OptUser, "")], opts);
    }

    [Fact]
    public void KwttyOpen_RefusesWhatTheGuestWould()
    {
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("", [], new GuestExecOptions()));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("a\0b", [], new GuestExecOptions()));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("ls", [], new GuestExecOptions { Environment = new Dictionary<string, string> { ["A=B"] = "c" } }));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("ls", [], new GuestExecOptions { User = "a:b" }));
    }

    static List<(int Tag, string Value)> Options(byte[] open)
    {
        var opts = new List<(int Tag, string Value)>();
        for (int at = 10; at < open.Length;)
        {
            int n = open[at + 1] | (open[at + 2] << 8);
            opts.Add((open[at], Convert.ToHexString(open, at + 3, n)));
            at += 3 + n;
        }
        return opts;
    }

    static string Hex(string s) => Convert.ToHexString(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void KwttyPtyOpen_HasTheSizeTermAndDetach()
    {
        byte[] open = Kwtty.EncodeOpen(null, [], Kwtty.EncodeSize(100, 30, 7, 9), null, null, null, false, null, ("abc", TimeSpan.FromSeconds(2)));
        // max_version 1, then rows, cols, xpixel, ypixel (struct winsize order).
        Assert.Equal("0100" + "1E00" + "6400" + "0700" + "0900", Convert.ToHexString(open, 0, 10));
        // No ARG: a login shell. DETACH: u32 timeout ms, then the id, not critical.
        Assert.Equal([(Kwtty.OptTerm, Hex("xterm-256color")), (Kwtty.OptUser, ""), (Kwtty.OptDetach, "D0070000" + Hex("abc"))], Options(open));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("sh", [], new byte[8], null, null, null, true, null, ("abc", null)));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("sh", [], new byte[8], null, null, null, false, null, ("a b", null)));
        Assert.Throws<ArgumentException>(() => Kwtty.EncodeOpen("sh", [], new byte[8], "bad\nterm", null, null, false, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => Kwtty.EncodeSize(70000, 24, 0, 0));
    }

    [Fact]
    public void KwttyAttach_IsCriticalWithReplay()
    {
        byte[] open = Kwtty.EncodeAttach("s-1", Kwtty.EncodeSize(80, 24, 0, 0), true);
        Assert.Equal([(Kwtty.OptAttach | 0x80, Hex("s-1")), (Kwtty.OptReplay, "")], Options(open));
        Assert.Equal([(Kwtty.OptAttach | 0x80, Hex("s-1"))], Options(Kwtty.EncodeAttach("s-1", new byte[8], false)));
    }

    [Fact]
    public void KwttyStartFailures_AreTold()
    {
        Assert.Equal(("exec", "ENOENT"), Kwtty.StartFailure("exec nope: No such file or directory"));
        Assert.Equal(("chdir", "ENOTDIR"), Kwtty.StartFailure("chdir /etc/passwd: Not a directory"));
        Assert.Equal(("user", (string?)null), Kwtty.StartFailure("no user bob"));
        Assert.Equal(("exec", (string?)null), Kwtty.StartFailure("exec x: Something new"));
        Assert.Null(Kwtty.StartFailure("ENOENT: no session"));
    }

    [Fact]
    public void Disks_ReadWhatWasWritten()
    {
        var mem = new MemoryDisk(4096);
        mem.Write(512, "data"u8);
        var cow = new CowDisk(mem);
        cow.Write(514, "XY"u8);
        Span<byte> b = stackalloc byte[4];
        cow.Read(512, b);
        Assert.Equal("daXY", Encoding.ASCII.GetString(b));
        mem.Read(512, b);
        Assert.Equal("data", Encoding.ASCII.GetString(b)); // the base is untouched
    }
}
