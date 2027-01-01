using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.NineP;

namespace Computerwelt.Unkernel.Tests;

/// <summary>The 9p server without a kernel: framing (9p.ts P9FrameAssembler) and a session's answers.</summary>
public class NinePTests
{
    [Fact]
    public void Inode_IsUpstreamsHashOfThePath()
    {
        // Values from 9p.ts inode() under Node.
        Assert.Equal(15350039595508480136UL, P9.Inode("/"));
        Assert.Equal(16531633331177424814UL, P9.Inode("/dir/a.txt"));
    }

    [Fact]
    public void Frames_AreSplitHoweverTheStreamIsChunked()
    {
        byte[] a = new P9Writer().U32(1).Finish(P9.Tclunk, 1);
        byte[] b = new P9Writer().Str("hello").Finish(P9.Treadlink + 1, 2);
        byte[] stream = [.. a, .. b];
        for (int cut = 0; cut <= stream.Length; cut++)
        {
            var asm = new P9FrameAssembler(P9.MSize);
            asm.Push(stream.AsSpan(0, cut));
            var got = new List<byte[]>();
            for (byte[]? f = asm.Next(); f is not null; f = asm.Next()) got.Add(f);
            asm.Push(stream.AsSpan(cut));
            for (byte[]? f = asm.Next(); f is not null; f = asm.Next()) got.Add(f);
            Assert.Equal(2, got.Count);
            Assert.Equal(a, got[0]);
            Assert.Equal(b, got[1]);
            Assert.Equal(0, asm.Buffered);
        }
        var bad = new P9FrameAssembler(P9.MSize);
        bad.Push([3, 0, 0, 0, 1, 0, 0]);
        Assert.Throws<InvalidDataException>(() => bad.Next());
    }

    sealed class Client(P9Session s)
    {
        public P9Session S => s;

        public async Task<(byte Type, P9Reader R)> Call(byte type, Action<P9Writer> body)
        {
            var w = new P9Writer();
            body(w);
            byte[] frame = w.Finish(type, 7);
            byte[] reply;
            try
            {
                reply = (await s.CallAsync(type, frame, () => false)).Finish((byte)(type + 1), 7);
            }
            catch (Exception e)
            {
                reply = P9.ErrorReply(7, s.Export.Backend.Errno("test", e));
            }
            return (P9.TypeOf(reply), new P9Reader(reply));
        }

        public async Task Ok(byte type, Action<P9Writer> body)
        {
            (byte t, P9Reader r) = await Call(type, body);
            Assert.True(t == type + 1, t == P9.Rlerror ? P9.ErrnoName((int)r.U32()) : $"type {t}");
        }

        public async Task<int> Errno(byte type, Action<P9Writer> body)
        {
            (byte t, P9Reader r) = await Call(type, body);
            Assert.Equal(P9.Rlerror, t);
            return (int)r.U32();
        }
    }

    static (Client, P9Export) Session(IFileSystem fs, bool readOnly = false)
    {
        var server = (P9Server)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(P9Server));
        var exp = new P9Export(server, "fs1", new P9Backend(fs, _ => { }), readOnly, TimeSpan.Zero);
        return (new Client(new P9Session(exp, P9.MSize)), exp);
    }

    /// <summary>A file created with O_APPEND takes every write at its end, whatever offset the guest sends (upstream #468).</summary>
    [Fact]
    public async Task AFileCreatedToAppend_TakesWritesAtItsEnd()
    {
        var fs = new InMemoryFileSystem();
        (Client c, _) = Session(fs);
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1));
        await c.Ok(P9.Tlcreate, w => w.U32(1).Str("log").U32(0x402).U32(0x1a4).U32(0));   // O_RDWR | O_APPEND
        await c.Ok(P9.Twrite, w => w.U32(1).U64(0).U32(3).Bytes("one"u8));
        await fs.WriteFileAsync("/log", "one host "u8.ToArray());
        await c.Ok(P9.Twrite, w => w.U32(1).U64(3).U32(3).Bytes("two"u8));
        Assert.Equal("one host two", Encoding.UTF8.GetString(await fs.ReadFileAsync("/log")));
    }

    static Action<P9Writer> Attach(uint fid) => w => w.U32(fid).U32(uint.MaxValue).Str("root").Str("fs1").U32(0);

    static Action<P9Writer> Walk(uint fid, uint newfid, params string[] names) => w =>
    {
        w.U32(fid).U32(newfid).U16((ushort)names.Length);
        foreach (string n in names) w.Str(n);
    };

    [Fact]
    public async Task ASession_CreatesWritesReadsAndLists()
    {
        var fs = new InMemoryFileSystem();
        (Client c, P9Export exp) = Session(fs);
        var changes = new List<(MountChangeKind, string)>();
        exp.OnChange = (k, p, _) => changes.Add((k, p));
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1));
        await c.Ok(P9.Tlcreate, w => w.U32(1).Str("f.txt").U32(2).U32(0x1a4).U32(0));
        await c.Ok(P9.Twrite, w => w.U32(1).U64(0).U32(5).Bytes("hello"u8));
        await c.Ok(P9.Twrite, w => w.U32(1).U64(8).U32(2).Bytes("!!"u8));
        Assert.Equal("hello\0\0\0!!"u8.ToArray(), await fs.ReadFileAsync("/f.txt"));

        (byte t, P9Reader r) = await c.Call(P9.Tread, w => w.U32(1).U64(3).U32(100));
        Assert.Equal(P9.Tread + 1, t);
        Assert.Equal(7u, r.U32());

        // readdir by offset: ".", "..", then the names; offsets continue where the last reply stopped.
        await c.Ok(P9.Twalk, Walk(0, 2));
        await c.Ok(P9.Tlopen, w => w.U32(2).U32(0));
        var names = new List<string>();
        ulong offset = 0;
        for (;;)
        {
            (t, r) = await c.Call(P9.Treaddir, w => w.U32(2).U64(offset).U32(40));
            uint count = r.U32();
            if (count == 0) break;
            int used = 0;
            while (used < count)
            {
                r.U8();
                r.U32();
                r.U64();
                offset = r.U64();
                r.U8();
                string n = r.Str();
                names.Add(n);
                used += 24 + Encoding.UTF8.GetByteCount(n);
            }
        }
        Assert.Equal([".", "..", "f.txt", "tmp"], names);
        Assert.Contains((MountChangeKind.Create, "/f.txt"), changes);
        Assert.Contains((MountChangeKind.Write, "/f.txt"), changes);
    }

    [Fact]
    public async Task AFidWhosePathWasRemoved_IsStale_EvenIfTheNameComesBack()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/d", false);
        await fs.WriteFileAsync("/d/f", "x"u8.ToArray());
        (Client c, _) = Session(fs);
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1, "d"));
        await c.Ok(P9.Tunlinkat, w => w.U32(1).Str("f").U32(0));
        await c.Ok(P9.Tunlinkat, w => w.U32(0).Str("d").U32(P9.AtRemoveDir));
        await fs.CreateSymlinkAsync("/elsewhere", "/d");
        Assert.Equal(P9.ESTALE, await c.Errno(P9.Twalk, Walk(1, 2, "f")));
        Assert.Equal(P9.ESTALE, await c.Errno(P9.Tlcreate, w => w.U32(1).Str("g").U32(2).U32(0x1a4).U32(0)));
    }

    [Fact]
    public async Task NamesAreChecked_AndWalksNeverPassASymlink()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/real", false);
        await fs.WriteFileAsync("/real/f", "x"u8.ToArray());
        await fs.CreateSymlinkAsync("/real", "/link");
        (Client c, _) = Session(fs);
        await c.Ok(P9.Tattach, Attach(0));
        // A walk through the link stops at it: one qid of two, and newfid is not made.
        (byte t, P9Reader r) = await c.Call(P9.Twalk, Walk(0, 1, "link", "f"));
        Assert.Equal(P9.Twalk + 1, t);
        Assert.Equal(1, r.U16());
        Assert.Equal(P9.QtSymlink, r.U8());
        await c.Ok(P9.Twalk, Walk(0, 1, "link"));
        Assert.Equal(P9.ENOTDIR, await c.Errno(P9.Twalk, Walk(1, 2, "f")));
        Assert.Equal(P9.EINVAL, await c.Errno(P9.Twalk, Walk(0, 3, "a/b")));
        Assert.Equal(P9.ENAMETOOLONG, await c.Errno(P9.Twalk, Walk(0, 3, new string('n', 256))));
        // ".." at the export's root is the root.
        await c.Ok(P9.Twalk, Walk(0, 4, "..", "..", "real"));
        // A name that is not UTF-8.
        Assert.Equal(P9.EILSEQ, await c.Errno(P9.Twalk, w => w.U32(0).U32(5).U16(1).U16(2).Bytes([0xff, 0xfe])));
    }

    [Fact]
    public async Task AReadOnlyExport_RefusesChanges_WhateverTheGuestMounted()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/f", "x"u8.ToArray());
        (Client c, _) = Session(fs, readOnly: true);
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1, "f"));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Tlopen, w => w.U32(1).U32(1)));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Tlopen, w => w.U32(1).U32(P9.OTrunc)));
        await c.Ok(P9.Tlopen, w => w.U32(1).U32(0));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Twrite, w => w.U32(1).U64(0).U32(1).Bytes("y"u8)));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Tunlinkat, w => w.U32(0).Str("f").U32(0)));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Tmkdir, w => w.U32(0).Str("d").U32(0x1ed).U32(0)));
        Assert.Equal(P9.EROFS, await c.Errno(P9.Tremove, w => w.U32(1)));
        Assert.Equal("x"u8.ToArray(), await fs.ReadFileAsync("/f"));
        // Tremove clunked the fid anyway.
        Assert.Equal(P9.EBADF, await c.Errno(P9.Tclunk, w => w.U32(1)));
    }

    [Fact]
    public async Task Getattr_Answers160Bytes_WithTheDefaultOwner()
    {
        var fs = new InMemoryFileSystem();
        await fs.WriteFileAsync("/f", "12345"u8.ToArray());
        await fs.ChangeModeAsync("/f", 0x1ed);
        (Client c, _) = Session(fs);
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1, "f"));
        var w = new P9Writer();
        w.U32(1).U64(P9.StatsBasic);
        byte[] reply = (await c.S.CallAsync(P9.Tgetattr, w.Finish(P9.Tgetattr, 1), () => false)).Finish(P9.Tgetattr + 1, 1);
        Assert.Equal(160, reply.Length);
        var r = new P9Reader(reply);
        r.U64();
        r.U8();
        r.U32();
        r.U64();
        Assert.Equal(P9.SIfReg | 0x1ed, r.U32());
        Assert.Equal(P9.DefaultOwner, r.U32());
        Assert.Equal(P9.DefaultOwner, r.U32());
        r.U64();
        r.U64();
        Assert.Equal(5UL, r.U64());
    }

    /// <summary>With OwnerPaths, only those subtrees show as the owner; the rest is root's (a container's non-root user).</summary>
    [Fact]
    public async Task OwnerPaths_LimitTheOwnerToTheirSubtrees()
    {
        var fs = new InMemoryFileSystem();
        await fs.CreateDirectoryAsync("/home/app/.dotnet", recursive: true);
        await fs.CreateDirectoryAsync("/etc", false);
        await fs.WriteFileAsync("/etc/passwd", "x"u8.ToArray());
        await fs.CreateDirectoryAsync("/home/appx", false);
        var server = (P9Server)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(P9Server));
        var exp = new P9Export(server, "fs1", new P9Backend(fs, _ => { }), true, TimeSpan.Zero) { Owner = 1000, OwnerPaths = ["/home/app"] };
        var c = new Client(new P9Session(exp, P9.MSize));
        await c.Ok(P9.Tattach, Attach(0));
        async Task<uint> Uid(uint fid, params string[] names)
        {
            await c.Ok(P9.Twalk, Walk(0, fid, names));
            var w = new P9Writer();
            w.U32(fid).U64(P9.StatsBasic);
            var r = new P9Reader((await c.S.CallAsync(P9.Tgetattr, w.Finish(P9.Tgetattr, 1), () => false)).Finish(P9.Tgetattr + 1, 1));
            r.U64(); r.U8(); r.U32(); r.U64(); r.U32();
            return r.U32();
        }
        Assert.Equal(1000u, await Uid(1, "home", "app"));
        Assert.Equal(1000u, await Uid(2, "home", "app", ".dotnet"));
        Assert.Equal(0u, await Uid(3, "etc", "passwd"));
        Assert.Equal(0u, await Uid(4, "home"));
        Assert.Equal(0u, await Uid(5, "home", "appx"));
        Assert.Equal(0u, await Uid(6));
    }

    static async Task<ulong> QidPath(Client c, uint fid)
    {
        (byte t, P9Reader r) = await c.Call(P9.Tgetattr, w => w.U32(fid).U64(P9.StatsBasic));
        Assert.Equal(P9.Tgetattr + 1, t);
        r.U64();
        r.U8();
        r.U32();
        return r.U64();
    }

    /// <summary>
    /// 9p.ts with <c>inodes: "path"</c>, which every export here is: a session saved on one tree
    /// and restored onto a copy of it (another file system with the same files) gives the guest
    /// the same inode numbers for its directories, the root and its open files, in getattr and in
    /// readdir, and the open file is opened again on the copy (test/9p.test.ts, inodes: "path").
    /// </summary>
    [Fact]
    public async Task ASessionRestoredOntoACopyOfTheTree_KeepsItsInodeNumbers()
    {
        var a = new InMemoryFileSystem();
        await a.CreateDirectoryAsync("/sub", false);
        await a.WriteFileAsync("/sub/f.txt", "one"u8.ToArray());
        (Client c, _) = Session(a);
        await c.Ok(P9.Tattach, Attach(0));
        await c.Ok(P9.Twalk, Walk(0, 1, "sub"));                // a current directory, say
        await c.Ok(P9.Twalk, Walk(0, 2, "sub", "f.txt"));
        await c.Ok(P9.Tlopen, w => w.U32(2).U32(2));           // O_RDWR
        (ulong root, ulong sub, ulong f) = (await QidPath(c, 0), await QidPath(c, 1), await QidPath(c, 2));
        IReadOnlyList<P9FidSnapshot> saved = c.S.Save();

        // The tree comes back as a copy: another file system, the same paths.
        var b = new InMemoryFileSystem();
        await b.CreateDirectoryAsync("/sub", false);
        await b.WriteFileAsync("/sub/f.txt", "one"u8.ToArray());
        (_, P9Export exp) = Session(b);
        var restored = new P9Session(exp, P9.MSize);
        await restored.RestoreAsync(saved);
        var c2 = new Client(restored);
        Assert.Equal(root, await QidPath(c2, 0));
        Assert.Equal(sub, await QidPath(c2, 1));
        Assert.Equal(f, await QidPath(c2, 2));
        (byte t, P9Reader r) = await c2.Call(P9.Tread, w => w.U32(2).U64(0).U32(10));
        Assert.Equal(P9.Tread + 1, t);
        Assert.Equal("one", Encoding.UTF8.GetString(r.Bytes((int)r.U32()).Span));
        await c2.Ok(P9.Twrite, w => w.U32(2).U64(3).U32(4).Bytes("+two"u8));
        Assert.Equal("one+two"u8.ToArray(), await b.ReadFileAsync("/sub/f.txt"));
        Assert.Equal("one"u8.ToArray(), await a.ReadFileAsync("/sub/f.txt"));

        // readdir gives the same numbers.
        await c2.Ok(P9.Twalk, Walk(0, 3, "sub"));
        await c2.Ok(P9.Tlopen, w => w.U32(3).U32(0));
        (t, r) = await c2.Call(P9.Treaddir, w => w.U32(3).U64(0).U32(8192));
        Assert.Equal(P9.Treaddir + 1, t);
        uint count = r.U32();
        var inos = new Dictionary<string, ulong>();
        for (int used = 0; used < count;)
        {
            r.U8();
            r.U32();
            ulong ino = r.U64();
            r.U64();
            r.U8();
            string n = r.Str();
            inos[n] = ino;
            used += 24 + Encoding.UTF8.GetByteCount(n);
        }
        Assert.Equal(f, inos["f.txt"]);
        Assert.Equal(sub, inos["."]);
    }

    /// <summary>
    /// A snapshot's mounts in upstream's JSON say <c>inodes: "path"</c> (mounts.ts writes it for an
    /// export numbered by path); a mount without it (an older snapshot of this host) reads as such,
    /// and any other value is malformed.
    /// </summary>
    [Fact]
    public void SnapshotMounts_RecordThatTheirInodeNumbersAreByPath()
    {
        var conn = new VsockConnSnapshot(564, 1025, 1, 2, 3, 4, 5, 6);
        var snap = new MountsSnapshot(3, [new MountSnapshot("/mnt/a", false, new P9ExportSnapshot("fs2", conn, P9.MSize, []))]);
        System.Text.Json.Nodes.JsonObject json = MountTable.ToJson(snap);
        Assert.Equal("path", (string?)json["mounts"]![0]!["inodes"]);
        MountsSnapshot back = MountTable.FromJson(System.Text.Json.Nodes.JsonNode.Parse(json.ToJsonString()))!;
        Assert.Equal("/mnt/a", back.Mounts[0].Path);
        Assert.Equal("fs2", back.Mounts[0].Export.Name);

        json["mounts"]![0]!.AsObject().Remove("inodes");
        Assert.Single(MountTable.FromJson(System.Text.Json.Nodes.JsonNode.Parse(json.ToJsonString()))!.Mounts);

        json["mounts"]![0]!["inodes"] = "backend";
        Assert.Contains("inodes", Assert.Throws<SnapshotException>(() => MountTable.FromJson(System.Text.Json.Nodes.JsonNode.Parse(json.ToJsonString()))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASession_HoldsAtMostMaxFids_ThenAnswersEmfile()
    {
        (Client c, P9Export _) = Session(new InMemoryFileSystem());
        await c.Ok(P9.Tattach, Attach(0));
        for (uint f = 1; f < P9.MaxFids; f++) await c.Ok(P9.Twalk, Walk(0, f));
        Assert.Equal(P9.EMFILE, await c.Errno(P9.Twalk, Walk(0, P9.MaxFids)));
        Assert.Equal(P9.EMFILE, await c.Errno(P9.Tattach, Attach(P9.MaxFids + 1)));
        // A fid number in use may be walked to again; a clunk makes room.
        await c.Ok(P9.Twalk, Walk(0, 5));
        await c.Ok(P9.Tclunk, w => w.U32(7));
        await c.Ok(P9.Twalk, Walk(0, P9.MaxFids));
        Assert.Equal(P9.EMFILE, await c.Errno(P9.Twalk, Walk(0, P9.MaxFids + 2)));
    }

    [Fact]
    public async Task ARestoredSession_RefusesFidsAtRelativePaths()
    {
        (Client c, P9Export _) = Session(new InMemoryFileSystem());
        await Assert.ThrowsAsync<MountException>(() => c.S.RestoreAsync([new P9FidSnapshot(1, "tmp", FileType.Directory, false, false, false, false, false, false, null)]));
    }

    /// <summary>The guest's end of vsock for a kernel that never boots: packets in through the host, out through the device's queue.</summary>
    sealed class Guest : IDisposable
    {
        readonly Kernel _k;
        readonly GuestMemory _mem;
        readonly HostFunc _rxLen, _recv;
        readonly List<byte[]> _seen = [];

        public Guest()
        {
            _k = new Kernel(new KernelOptions { Log = _ => { } });
            var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, 16u, 16u));
            _mem = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type));
            typeof(Kernel).GetProperty("Memory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(_k, _mem);
            var imports = new HostImports();
            _k.VsockDev.Register(imports);
            _rxLen = imports.Get("unkernel", "wasm_driver_vsock_rx_len");
            _recv = imports.Get("unkernel", "wasm_driver_vsock_recv");
            var r = new Wacs.Core.Runtime.Value[1];
            imports.Get("unkernel", "wasm_driver_vsock_init")([new Wacs.Core.Runtime.Value(3), new Wacs.Core.Runtime.Value(65536 + 44)], r);
        }

        public VsockHost Host => _k.Vsock;

        public void Send(uint port, ushort op, ReadOnlySpan<byte> payload = default, uint flags = 0) =>
            Host.Receive(VsockProtocol.Encode(new VsockProtocol.Header(3, 2, port, P9.Port, 0, VsockProtocol.TypeStream, op, flags, 1 << 18, 0), payload));

        /// <summary>Connects from guest <paramref name="port"/>, as process <paramref name="pid"/> (the stamp kwvsock puts on the request).</summary>
        public void Connect(uint port, uint pid = 0)
        {
            Send(port, VsockProtocol.OpRequest, flags: pid);
            Send(port, VsockProtocol.OpRw, new P9Writer().U32(P9.MSize).Str(P9.Version).Finish(P9.Tversion, 1));
        }

        public void Attach(uint port, string aname) =>
            Send(port, VsockProtocol.OpRw, new P9Writer().U32(0).U32(uint.MaxValue).Str("root").Str(aname).U32(0).Finish(P9.Tattach, 2));

        /// <summary>The next packet to the guest's <paramref name="port"/> with operation <paramref name="op"/>.</summary>
        public async Task<byte[]> Next(uint port, ushort op)
        {
            for (int i = 0; i < 500; i++)
            {
                var r = new Wacs.Core.Runtime.Value[1];
                for (;;)
                {
                    _rxLen([], r);
                    int len = r[0].Data.Int32;
                    if (len == 0) break;
                    _recv([new Wacs.Core.Runtime.Value(0x1000), new Wacs.Core.Runtime.Value(len)], r);
                    _seen.Add(_mem.Span(0x1000, len).ToArray());
                }
                for (int j = 0; j < _seen.Count; j++)
                {
                    VsockProtocol.Header h = VsockProtocol.Decode(_seen[j]);
                    if (h.DstPort != port || h.Op != op) continue;
                    byte[] p = _seen[j];
                    _seen.RemoveAt(j);
                    return p;
                }
                await Task.Delay(10);
            }
            throw new TimeoutException($"no packet (op {op}) for guest port {port}");
        }

        /// <summary>The 9p reply to the attach on <paramref name="port"/>: 0, or the errno.</summary>
        public async Task<int> AttachReply(uint port)
        {
            for (;;)
            {
                byte[] pkt = await Next(port, VsockProtocol.OpRw);
                byte type = pkt[VsockProtocol.HeaderSize + 4];
                if (type == P9.Tversion + 1) continue;
                if (type == P9.Tattach + 1) return 0;
                Assert.Equal(P9.Rlerror, type);
                return (int)BitConverter.ToUInt32(pkt, VsockProtocol.HeaderSize + P9.Hdr);
            }
        }

        public void Dispose() => _k.Dispose();
    }

    /// <summary>
    /// Any guest program can connect to port 564, so an export's attach name is unguessable, its first
    /// attach owns it, and it is never attached again, even once that connection ends (its name is in the
    /// guest's /proc/mounts by then).
    /// </summary>
    [Fact]
    public async Task ExportNames_AreUnguessable_AndAnExportIsAttachedOnce()
    {
        using var g = new Guest();
        var server = new P9Server(g.Host, _ => { });
        P9Export a = server.Add(new InMemoryFileSystem(), false, TimeSpan.Zero);
        P9Export b = server.Add(new InMemoryFileSystem(), false, TimeSpan.Zero);
        Assert.Matches("^fs1-[0-9a-f]{32}$", a.Name);
        Assert.Matches("^fs2-[0-9a-f]{32}$", b.Name);
        Assert.NotEqual(a.Name[4..], b.Name[4..]);

        // Upstream's predictable name finds nothing.
        g.Connect(2000);
        g.Attach(2000, "fs1");
        Assert.Equal(P9.ENOENT, await g.AttachReply(2000));
        // The real one is attached by the first connection to name it.
        g.Attach(2000, a.Name);
        Assert.Equal(0, await g.AttachReply(2000));
        Assert.True(a.Connected);
        g.Connect(2001);
        g.Attach(2001, a.Name);
        Assert.Equal(P9.EBUSY, await g.AttachReply(2001));
        // Its connection ends: still never attached again.
        g.Send(2000, VsockProtocol.OpRst);
        for (int i = 0; i < 200 && a.Connected; i++) await Task.Delay(10);
        Assert.False(a.Connected);
        g.Attach(2001, a.Name);
        Assert.Equal(P9.EBUSY, await g.AttachReply(2001));
        server.Close();
    }

    /// <summary>
    /// The attach name reaches the guest on kw9p's command line, which any guest user can read in
    /// /proc: an export the host is mounting takes an attach only from the kw9p it started, as the
    /// guest kernel stamps each connection with the process that opened it.
    /// </summary>
    [Fact]
    public async Task AnExportBeingMounted_IsAttachedOnlyByTheProcessTheHostStarted()
    {
        using var g = new Guest();
        var server = new P9Server(g.Host, _ => { });
        P9Export a = server.Add(new InMemoryFileSystem(), false, TimeSpan.Zero);
        a.Attacher = new TaskCompletionSource<uint>();
        // Another process that read the name: refused (it waits for the host to learn its pid first).
        g.Connect(4000, pid: 50);
        g.Attach(4000, a.Name);
        a.Attacher.SetResult(77);
        Assert.Equal(P9.EPERM, await g.AttachReply(4000));
        Assert.False(a.Connected);
        // The host's kw9p: attached.
        g.Connect(4001, pid: 77);
        g.Attach(4001, a.Name);
        Assert.Equal(0, await g.AttachReply(4001));
        Assert.True(a.Connected);
        server.Close();
    }

    /// <summary>A flood of waiting connections never evicts the kw9p the host is waiting for.</summary>
    [Fact]
    public async Task TheExpectedKw9p_IsNeverEvicted()
    {
        using var g = new Guest();
        var server = new P9Server(g.Host, _ => { });
        P9Export a = server.Add(new InMemoryFileSystem(), false, TimeSpan.Zero);
        a.Attacher = new TaskCompletionSource<uint>();
        a.Attacher.SetResult(77);
        g.Connect(5000, pid: 77);
        for (uint p = 1; p <= P9.MaxUnattached + 4; p++) g.Connect(5000 + p, pid: 50);
        await g.Next(5001, VsockProtocol.OpRst);
        g.Attach(5000, a.Name);
        Assert.Equal(0, await g.AttachReply(5000));
        server.Close();
    }

    [Fact]
    public async Task ConnectionsWaitingToAttach_AreCapped_TheOldestReset()
    {
        using var g = new Guest();
        var server = new P9Server(g.Host, _ => { });
        P9Export a = server.Add(new InMemoryFileSystem(), false, TimeSpan.Zero);
        for (uint p = 0; p <= P9.MaxUnattached; p++) g.Connect(3000 + p);
        // The first is reset to make room for the last.
        await g.Next(3000, VsockProtocol.OpRst);
        Assert.Equal(P9.MaxUnattached, server.Unattached);
        // A mount still attaches, and stops waiting.
        g.Attach(3000 + P9.MaxUnattached, a.Name);
        Assert.Equal(0, await g.AttachReply(3000 + P9.MaxUnattached));
        Assert.Equal(P9.MaxUnattached - 1, server.Unattached);
        server.Close();
    }
}
