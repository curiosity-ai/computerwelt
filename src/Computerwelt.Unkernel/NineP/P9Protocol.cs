// Port of js/core/9p.ts, the wire half: 9P2000.L framing, the message types,
// the encoder and decoder, the frame assembler, and qids (inode numbers and
// versions). The server is P9Server.cs; the backend adapter P9Backend.cs.
//
// Framing: size u32 (whole message), type u8, tag u16, then the body;
// integers little-endian, strings u16 length + UTF-8, a qid is u8 type,
// u32 version, u64 path.
using System.Buffers.Binary;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.NineP;

/// <summary>A request answered with an errno (9p.ts's FsError): Rlerror carries <see cref="Errno"/>.</summary>
internal sealed class P9Exception(int errno, string? message = null) : Exception(message ?? P9.ErrnoName(errno))
{
    public int Errno { get; } = errno;
}

internal static class P9
{
    /// <summary>The 9p server's vsock port (the 9P well-known port; kw9p's).</summary>
    public const uint Port = 564;

    /// <summary>The msize the server offers: the largest message, header included (kw9p asks for the same).</summary>
    public const int MSize = 128 * 1024;

    public const string Version = "9P2000.L";
    public const int Hdr = 7;

    /// <summary>Requests waiting parsed before the connection stops reading (9p.ts WINDOW + QUEUE).</summary>
    public const int Queue = 32;

    /// <summary>Replies sent and not yet taken by the guest before the server waits for them (9p.ts WINDOW).</summary>
    public const int Window = 16;

    // Message types (9P2000.L); a reply is the request's type + 1.
    public const byte Rlerror = 7, Tstatfs = 8, Tlopen = 12, Tlcreate = 14, Tsymlink = 16, Tmknod = 18, Trename = 20,
        Treadlink = 22, Tgetattr = 24, Tsetattr = 26, Txattrwalk = 30, Txattrcreate = 32, Treaddir = 40,
        Tfsync = 50, Tlock = 52, Tgetlock = 54, Tlink = 70, Tmkdir = 72, Trenameat = 74, Tunlinkat = 76,
        Tversion = 100, Tauth = 102, Tattach = 104, Tflush = 108, Twalk = 110, Tread = 116, Twrite = 118,
        Tclunk = 120, Tremove = 122;

    public const byte QtDir = 0x80, QtSymlink = 0x02, QtFile = 0;
    public const uint SIfDir = 0x4000, SIfReg = 0x8000, SIfLnk = 0xA000; // 0o040000, 0o100000, 0o120000
    public const byte DtDir = 4, DtReg = 8, DtLnk = 10;
    public const uint AtRemoveDir = 0x200;
    public const uint OAccMode = 3, OExcl = 0x80, OTrunc = 0x200, OAppend = 0x400; // 0o200, 0o1000, 0o2000
    public const ulong StatsBasic = 0x7ff;
    public const uint V9fsMagic = 0x01021997;

    /// <summary>
    /// The most fids one session holds. The kernel's 9p client keeps one per open file and cached dentry, far
    /// fewer than this; a fid past it (a new number in Tattach or Twalk) is answered EMFILE, so a guest cannot
    /// make the host keep a fid table of its choosing.
    /// </summary>
    public const int MaxFids = 16384;

    /// <summary>
    /// The most connections a server keeps that have not attached yet. kw9p attaches as soon as it has
    /// connected; past this the oldest waiting one is reset, so a guest program holding connections open
    /// cannot keep a mount from being made.
    /// </summary>
    public const int MaxUnattached = 64;

    /// <summary>How long a connection may wait before its first Tattach; then it is reset.</summary>
    public static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The uid and gid the guest sees (fs.ts FS_DEFAULT_OWNER): an IFileSystem has no owners.</summary>
    public const uint DefaultOwner = 1000;

    // Linux (asm-generic) errno values: fs.ts ERRNO.
    public const int EPERM = 1, ENOENT = 2, EINTR = 4, EIO = 5, EBADF = 9, EACCES = 13, EBUSY = 16, EEXIST = 17, EXDEV = 18,
        ENODEV = 19, ENOTDIR = 20, EISDIR = 21, EINVAL = 22, ENFILE = 23, EMFILE = 24, EFBIG = 27, ENOSPC = 28, EROFS = 30, ENAMETOOLONG = 36,
        ENOTEMPTY = 39, ELOOP = 40, EPROTO = 71, EILSEQ = 84, EOPNOTSUPP = 95, ETIMEDOUT = 110, ESTALE = 116;

    public static string ErrnoName(int errno) => errno switch
    {
        EPERM => "EPERM", ENOENT => "ENOENT", EINTR => "EINTR", EIO => "EIO", EBADF => "EBADF", EACCES => "EACCES",
        EBUSY => "EBUSY", EEXIST => "EEXIST", EXDEV => "EXDEV", ENODEV => "ENODEV", ENOTDIR => "ENOTDIR", EISDIR => "EISDIR",
        EINVAL => "EINVAL", ENFILE => "ENFILE", EMFILE => "EMFILE", EFBIG => "EFBIG", ENOSPC => "ENOSPC", EROFS => "EROFS", ENAMETOOLONG => "ENAMETOOLONG",
        ENOTEMPTY => "ENOTEMPTY", ELOOP => "ELOOP", EPROTO => "EPROTO", EILSEQ => "EILSEQ", EOPNOTSUPP => "EOPNOTSUPP",
        ETIMEDOUT => "ETIMEDOUT", ESTALE => "ESTALE", _ => $"errno {errno}",
    };

    public static string MessageName(byte type) => type switch
    {
        Tstatfs => "statfs", Tlopen => "lopen", Tlcreate => "lcreate", Tsymlink => "symlink", Tmknod => "mknod",
        Trename => "rename", Treadlink => "readlink", Tgetattr => "getattr", Tsetattr => "setattr",
        Treaddir => "readdir", Tfsync => "fsync", Tlink => "link", Tmkdir => "mkdir", Trenameat => "renameat",
        Tunlinkat => "unlinkat", Tattach => "attach", Twalk => "walk", Tread => "read", Twrite => "write",
        Tclunk => "clunk", Tremove => "remove", _ => type.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Requests a read-only export answers with EROFS (Tlopen only with write or truncate flags; Tremove apart).</summary>
    public static bool Mutating(byte type) => type is Tlcreate or Tsymlink or Tmknod or Trename or Tsetattr or Txattrcreate
        or Tlink or Tmkdir or Trenameat or Tunlinkat or Twrite;

    public static byte TypeOf(byte[] frame) => frame[4];

    public static ushort TagOf(byte[] frame) => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(5));

    public static byte[] ErrorReply(ushort tag, int errno) => new P9Writer(Hdr + 4).U32((uint)errno).Finish(Rlerror, tag);

    public static readonly UTF8Encoding Strict = new(false, true);

    public static string Join(string dir, string name) => dir == "/" ? "/" + name : dir + "/" + name;

    public static string Parent(string path)
    {
        int i = path.LastIndexOf('/');
        return i <= 0 ? "/" : path[..i];
    }

    /// <summary>
    /// Whether <paramref name="path"/> is one a walk makes: "/", or names from it, none of them empty,
    /// "." or "..". A path from a snapshot file has to be checked; a walk never makes another.
    /// </summary>
    public static bool IsWalked(string path)
    {
        if (path == "/") return true;
        if (!path.StartsWith('/')) return false;
        foreach (Range name in path.AsSpan(1).Split('/'))
            if (path.AsSpan(1)[name] is "" or "." or "..") return false;
        return true;
    }

    /// <summary><paramref name="path"/> is <paramref name="prefix"/> or inside it.</summary>
    public static bool Under(string path, string prefix) =>
        prefix == "/" || path == prefix || (path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length && path[prefix.Length] == '/');

    public static void CheckName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/', StringComparison.Ordinal) || name.Contains('\0', StringComparison.Ordinal))
            throw new P9Exception(EINVAL, $"bad name \"{name}\"");
        if (Encoding.UTF8.GetByteCount(name) > 255) throw new P9Exception(ENAMETOOLONG);
    }

    /// <summary>
    /// qid.path: a 63-bit hash of the path with the top bit set (two FNV-1a), 9p.ts inode()
    /// for a backend without inode numbers, which an IFileSystem is.
    /// </summary>
    public static ulong Inode(string path)
    {
        uint a = 0x811c9dc5, b = 0x050c5d1f;
        foreach (char c in path)
        {
            a = unchecked((a ^ c) * 0x01000193);
            b = unchecked(((b ^ c) * 0x01000193) ^ (b >> 15));
        }
        return (1UL << 63) | ((ulong)((a >> 1) | 0x40000000) << 32) | b;
    }

    public static byte QidType(FileType t) => t switch
    {
        FileType.Directory => QtDir,
        FileType.Symlink => QtSymlink,
        _ => QtFile,
    };

    /// <summary>qid.version from mtime (in microseconds) and size, as 9p.ts qidOf() derives it without a backend version.</summary>
    public static uint QidVersion(DateTimeOffset mtime, long size)
    {
        long us = (mtime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / 10;
        uint t = unchecked((uint)us);
        uint v = t ^ unchecked((uint)size * 0x9e3779b1);
        return v == 0 ? 1 : v;
    }
}

/// <summary>A message being built: the header is filled in by <see cref="Finish"/>.</summary>
internal sealed class P9Writer
{
    byte[] _buf;
    int _n = P9.Hdr;

    public P9Writer(int size = 64) => _buf = new byte[Math.Max(size, P9.Hdr)];

    public int Length => _n;

    void Room(int k)
    {
        if (_n + k <= _buf.Length) return;
        Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _n + k));
    }

    public P9Writer U8(byte v)
    {
        Room(1);
        _buf[_n++] = v;
        return this;
    }

    public P9Writer U16(ushort v)
    {
        Room(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_n), v);
        _n += 2;
        return this;
    }

    public P9Writer U32(uint v)
    {
        Room(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_n), v);
        _n += 4;
        return this;
    }

    public P9Writer U64(ulong v)
    {
        Room(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(_n), v);
        _n += 8;
        return this;
    }

    public P9Writer Str(string s)
    {
        int len = Encoding.UTF8.GetByteCount(s);
        U16((ushort)len);
        Room(len);
        Encoding.UTF8.GetBytes(s, _buf.AsSpan(_n));
        _n += len;
        return this;
    }

    public P9Writer Bytes(ReadOnlySpan<byte> b)
    {
        Room(b.Length);
        b.CopyTo(_buf.AsSpan(_n));
        _n += b.Length;
        return this;
    }

    public P9Writer Qid(in P9Qid q) => U8(q.Type).U32(q.Version).U64(q.Path);

    /// <summary>Room for <paramref name="n"/> bytes the caller fills in place (a read's data).</summary>
    public Memory<byte> Reserve(int n)
    {
        Room(n);
        return _buf.AsMemory(_n, n);
    }

    /// <summary>Takes <paramref name="n"/> bytes of the last <see cref="Reserve"/>.</summary>
    public void Advance(int n) => _n += n;

    public void PatchU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v);

    /// <summary>The message, exactly its size (a vsock write takes the whole array).</summary>
    public byte[] Finish(byte type, ushort tag)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_buf, (uint)_n);
        _buf[4] = type;
        BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(5), tag);
        if (_buf.Length != _n) Array.Resize(ref _buf, _n);
        return _buf;
    }
}

/// <summary>A message being read, after its header.</summary>
internal sealed class P9Reader(byte[] buf)
{
    int _at = P9.Hdr;

    public byte U8()
    {
        Need(1);
        return buf[_at++];
    }

    public ushort U16()
    {
        Need(2);
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(_at));
        _at += 2;
        return v;
    }

    public uint U32()
    {
        Need(4);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(_at));
        _at += 4;
        return v;
    }

    public ulong U64()
    {
        Need(8);
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(_at));
        _at += 8;
        return v;
    }

    /// <summary>A string where bad UTF-8 does no harm (user and attach names).</summary>
    public string Str() => Encoding.UTF8.GetString(Bytes(U16()).Span);

    /// <summary>A file name or link target: EILSEQ unless valid UTF-8, so two names cannot alias.</summary>
    public string Name()
    {
        ReadOnlyMemory<byte> b = Bytes(U16());
        try
        {
            return P9.Strict.GetString(b.Span);
        }
        catch (DecoderFallbackException)
        {
            throw new P9Exception(P9.EILSEQ, "a name that is not UTF-8");
        }
    }

    public ReadOnlyMemory<byte> Bytes(int n)
    {
        Need(n);
        var b = new ReadOnlyMemory<byte>(buf, _at, n);
        _at += n;
        return b;
    }

    void Need(int n)
    {
        if (n < 0 || _at + n > buf.Length) throw new P9Exception(P9.EPROTO, "a message shorter than its fields");
    }
}

internal readonly record struct P9Qid(byte Type, uint Version, ulong Path);

/// <summary>Splits a byte stream into 9p messages however it is chunked (9p.ts P9FrameAssembler); each message is its own array.</summary>
internal sealed class P9FrameAssembler(int maxSize)
{
    byte[] _buf = new byte[64 * 1024];
    int _start, _end;

    /// <summary>Bytes received and not yet taken as messages.</summary>
    public int Buffered => _end - _start;

    /// <summary>Where the next read goes: at least <paramref name="min"/> bytes of room.</summary>
    public Memory<byte> Room(int min)
    {
        if (_buf.Length - _end < min)
        {
            int have = _end - _start;
            if (have + min > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, have + min));
            if (_start > 0)
            {
                Buffer.BlockCopy(_buf, _start, _buf, 0, have);
                _start = 0;
                _end = have;
            }
        }
        return _buf.AsMemory(_end);
    }

    public void Commit(int n) => _end += n;

    public void Push(ReadOnlySpan<byte> data)
    {
        data.CopyTo(Room(data.Length).Span);
        Commit(data.Length);
    }

    /// <summary>The next whole message, or null. Throws on a size outside 7..maxSize.</summary>
    public byte[]? Next()
    {
        int have = _end - _start;
        if (have < 4) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(_buf.AsSpan(_start));
        if (size < P9.Hdr || size > maxSize) throw new InvalidDataException($"a 9p message of {size} bytes (at most {maxSize})");
        if (have < size) return null;
        byte[] msg = _buf.AsSpan(_start, (int)size).ToArray();
        _start += (int)size;
        if (_start == _end) _start = _end = 0;
        return msg;
    }
}
