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
}
