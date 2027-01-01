// What a host command sees as its file system when the guest's root is in guest
// memory (the default): the guest's own files, read and written by the guest
// itself, as the guest process that runs the command. No upstream counterpart:
// commands.ts gives a handler the guest's cwd as a string and no file system.
//
// The file server is kwwasi (guest/src/kwwasi.c, host side js/core/wasi-exec.ts),
// the guest's runner for WASI programs: a guest process that connects to vsock
// port 1021 and then performs every file operation the host asks for (openat,
// read, write, getdents, fstatat, mkdirat, unlinkat, renameat, symlinkat,
// readlinkat, ftruncate, utimensat, ...) itself, with its own descriptors and
// credentials. Here the host is the "program": it answers START with MODULE
// ("the host has the module") and then sends the requests of IFileSystem
// calls itself; no wasm module is involved. Its module argument is /dev/null.
//
// On a command's first file access the host takes a server for the guest
// process that ran it (GuestFileServers.AcquireAsync):
//   1. a root control server (one per kernel, kwwasi started as root through
//      kwtty) reads the process from the guest kernel: /proc/PID/exe must be
//      kwbox (the pid the command's connection claims is a process running a
//      host command, not any process), and /proc/PID/status gives its
//      file-system uid and gid and its umask (the uid and gid kwcmd sent are a
//      claim and are not used), /proc/PID/root and /proc/PID/ns/mnt its root
//      directory and mount namespace: its identity;
//   2. an idle server of that identity is taken, or one is started: through
//      kwtty as root, `umask M; exec nsenter -t PID -m -r -F -S UID -G GID
//      kwwasi /dev/null kwfs` enters its mount namespace and its root (a
//      chroot), drops the supplementary groups and takes its ids; KWWASI_CWD=off
//      makes descriptor 3 that root, every path from it. The control server
//      then reads the new server's own /proc entry and refuses it unless it
//      has exactly that identity and no supplementary groups.
// A server's connection is matched to its start by a random token in kwwasi's
// environment (readable only by root and the process's own user), so a
// connection that brings no token the host issued gets nothing. One server
// serves every call of the command, one request at a time; when the command
// ends it goes back to the idle ones (up to IdlePerIdentity per identity), so
// the next command of the same user, root and namespace starts nothing. A
// server whose call was cut off, that was revoked, or whose process is gone
// is ended instead (EXIT 0, then the hangup).
//
// What follows: a path means what it means to the guest process (absolute
// from its root; the command's working directory is the guest's, unchanged),
// permissions are the guest kernel's for that process, host mounts are
// reached as the guest reaches them (9p), and nothing is cached on either
// side beyond what the guest kernel caches for itself, so what a command
// writes is what the guest reads next. Not carried: supplementary groups (a
// file reachable only through one is refused), capabilities beyond the uid
// (a root process that dropped some still gets a root server), a user
// namespace. Not offered by the protocol: owners in stat (Uid and Gid read
// 0), statfs (GetUsage is zero). chmod, which WASI lacks, runs as a separate
// guest process (`chmod` under the same nsenter), one per call.
//
// The pid is still a claim: a guest process that names another kwcmd process
// would get that one's view. Two defences: a server is refused while more
// than one live command connection claims the pid (checked before and after
// the server is taken), and a server in use is revoked when another
// connection claims its pid (HostCommandTable.Claim). A genuine kwcmd
// connects right after its exec, and the server is taken after that exec was
// seen, so a forged claim and the genuine one overlap there.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

/// <summary>
/// The guest's files as one guest process sees them, through a kwwasi file server running
/// as that process (see the top of this file). Safe for concurrent use: calls are
/// serialized on the one connection.
/// </summary>
internal sealed class GuestFileSystem : IRandomAccessFileSystem, IAsyncDisposable
{
    // kwwasi.c's ops (protocol version 12, of which a file server uses what version 3 had).
    const uint OpModule = 4;
    const uint RRead = 16, RPread = 17, RWrite = 18, RPwrite = 19, RClose = 21, RFstat = 22, ROpenat = 25, RStatat = 26, RReaddir = 27,
        RMkdirat = 28, RUnlinkat = 29, RRenameat = 30, RReadlinkat = 31, RSymlinkat = 32, RFtruncate = 33, RUtimens = 35;

    // Open flags on the wire (asm-generic), and the at-flags.
    const uint ORdonly = 0, OWronly = 1, OCreat = 0x40, OTrunc = 0x200, OAppend = 0x400, ODirectory = 0x10000;
    const uint AtSymlinkNofollow = 0x100, AtRemovedir = 0x200;

    /// <summary>The preopened root (KWWASI_CWD=off: the process's "/").</summary>
    const uint RootFd = 3;

    /// <summary>
    /// The most one request carries: kwwasi keeps buffers up to 4 MiB between requests
    /// (KEEP), and a frame is its 8-byte header, the errno and the arguments besides the data.
    /// </summary>
    internal const int Chunk = (4 << 20) - 64;

    static readonly FsLimits s_limits = new()
    {
        MaxTotalBytes = long.MaxValue,
        MaxFileBytes = Array.MaxLength,
        MaxFiles = int.MaxValue,
        MaxDirectories = int.MaxValue,
        MaxDepth = 1024,
    };

    readonly Kernel _kernel;
    readonly uint _pid;
    readonly string _name;
    readonly SemaphoreSlim _start = new(1, 1);
    readonly CancellationTokenSource _closing = new();
    readonly bool _owned;
    KwwasiServer? _server;
    string? _broken;
    bool _closed;

    /// <summary>The view of guest process <paramref name="pid"/>, which runs host command <paramref name="commandName"/>.</summary>
    public GuestFileSystem(Kernel kernel, uint pid, string commandName)
    {
        _kernel = kernel;
        _pid = pid;
        _name = commandName;
        _owned = true;
    }

    /// <summary>Calls on a server the caller holds (the root control server).</summary>
    internal GuestFileSystem(Kernel kernel, KwwasiServer server)
    {
        _kernel = kernel;
        _name = "guest file system";
        _server = server;
    }

    /// <summary>The guest pid whose view this is.</summary>
    public uint Pid => _pid;

    /// <summary>Whether a server was taken (started or from the idle ones).</summary>
    public bool Started => _server is not null;

    public FsLimits Limits => s_limits;

    public string BackendKind => "guest";

    public FsUsage GetUsage() => default;

    /// <summary>Ends the server, refusing every later call; for a pid another connection claims too.</summary>
    public void Revoke(string why)
    {
        _broken ??= why;
        _closing.Cancel();
        _ = DisposeAsync().AsTask();
    }

    // ---- the connection ----

    async ValueTask<KwwasiServer> ServerAsync(CancellationToken ct)
    {
        if (_server is { } s0) return s0;
        await _start.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_broken is not null) throw Broken();
            if (_closed) throw Closed();
            return _server ??= await _kernel.GuestFileServers.AcquireAsync(_pid, _name, ct).ConfigureAwait(false);
        }
        finally
        {
            _start.Release();
        }
    }

    FileSystemException Broken() => new(FileSystemErrorKind.PermissionDenied, $"{_name}: the guest file system: {_broken}");

    FileSystemException Closed() => new(FileSystemErrorKind.InvalidArgument, $"{_name}: the guest file system is closed (the command ended)");

    /// <summary>One request and its reply: the errno and the result (valid until the next request on the server).</summary>
    async ValueTask<(int Errno, ReadOnlyMemory<byte> Result)> CallAsync(uint op, byte[] frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_broken is not null) throw Broken();
        if (_closed && _owned) throw Closed();
        KwwasiServer server = await ServerAsync(ct).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closing.Token);
        try
        {
            return await server.CallAsync(op, frame, linked.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or VsockException)
        {
            _broken ??= e is OperationCanceledException ? "a call was cancelled while the guest was answering it" : "the connection to the file server was lost: " + e.Message;
            if (_owned) _ = DisposeAsync().AsTask();
            if (e is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw Broken();
        }
    }

    /// <summary>A request frame: 8 bytes of header, then what <paramref name="size"/> holds.</summary>
    static byte[] Frame(int size) => new byte[8 + size];

    static byte[] PathBytes(VPath path)
    {
        string v = path.Value;
        if (v.Length == 0 || v == "/") return "."u8.ToArray();
        return Encoding.UTF8.GetBytes(v[0] == '/' ? v[1..] : v);
    }

    static VPath Abs(VPath path) => path.IsAbsolute ? path : VPath.Parse("/" + path.Value);

    async ValueTask<uint> OpenAsync(VPath path, uint flags, CancellationToken ct)
    {
        byte[] p = PathBytes(path);
        byte[] f = Frame(8 + p.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), RootFd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), flags);
        p.CopyTo(f, 16);
        (int e, ReadOnlyMemory<byte> r) = await CallAsync(ROpenat, f, ct).ConfigureAwait(false);
        Check(e, path);
        return U32(r, path);
    }

    /// <summary>A reply's leading u32: the guest's server is the guest's, so a short reply is its error, not the host's.</summary>
    static uint U32(ReadOnlyMemory<byte> r, VPath path) =>
        r.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(r.Span) : throw FsErrors.InvalidArgument(path, "a short reply from the guest's file server");

    async ValueTask CloseAsync(uint fd)
    {
        byte[] f = Frame(4);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
        try
        {
            await CallAsync(RClose, f, CancellationToken.None).ConfigureAwait(false);
        }
        catch (FileSystemException)
        {
            // The connection is gone, and the descriptor with it.
        }
    }

    async ValueTask<FileMetadata> FstatAsync(uint fd, VPath path, CancellationToken ct)
    {
        byte[] f = Frame(4);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
        (int e, ReadOnlyMemory<byte> r) = await CallAsync(RFstat, f, ct).ConfigureAwait(false);
        Check(e, path);
        return Stat(r.Span);
    }

    /// <summary>READ (offset &lt; 0) or PREAD into <paramref name="into"/>: the count, 0 at the end.</summary>
    async ValueTask<int> ReadAsync(uint fd, long offset, Memory<byte> into, VPath path, CancellationToken ct)
    {
        int len = Math.Min(into.Length, Chunk);
        byte[] f = Frame(offset < 0 ? 8 : 16);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), (uint)len);
        if (offset >= 0) BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(16), offset);
        (int e, ReadOnlyMemory<byte> r) = await CallAsync(offset < 0 ? RRead : RPread, f, ct).ConfigureAwait(false);
        Check(e, path);
        int n = Math.Min(r.Length, len);
        r[..n].CopyTo(into);
        return n;
    }

    /// <summary>WRITE (offset &lt; 0) or PWRITE of all of <paramref name="data"/>.</summary>
    async ValueTask WriteAllAsync(uint fd, long offset, ReadOnlyMemory<byte> data, VPath path, CancellationToken ct)
    {
        int head = offset < 0 ? 4 : 12;
        while (!data.IsEmpty)
        {
            int len = Math.Min(data.Length, Chunk);
            byte[] f = Frame(head + len);
            BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
            if (offset >= 0) BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(12), offset);
            data.Span[..len].CopyTo(f.AsSpan(8 + head));
            (int e, ReadOnlyMemory<byte> r) = await CallAsync(offset < 0 ? RWrite : RPwrite, f, ct).ConfigureAwait(false);
            Check(e, path);
            uint wrote = U32(r, path);
            if (wrote == 0) throw FsErrors.QuotaExceeded($"{path}: the guest wrote nothing");
            if (wrote > (uint)len) throw FsErrors.InvalidArgument(path, "the guest's file server says it wrote more than it was sent");
            int n = (int)wrote;
            data = data[n..];
            if (offset >= 0) offset += n;
        }
    }

    async ValueTask<(int Errno, ReadOnlyMemory<byte> Result)> PathCallAsync(uint op, uint flags, VPath path, CancellationToken ct, bool withFlags = true)
    {
        byte[] p = PathBytes(path);
        int head = withFlags ? 8 : 4;
        byte[] f = Frame(head + p.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), RootFd);
        if (withFlags) BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), flags);
        p.CopyTo(f, 8 + head);
        return await CallAsync(op, f, ct).ConfigureAwait(false);
    }

    async ValueTask<(int Errno, FileMetadata? Meta)> TryStatAsync(VPath path, bool follow, CancellationToken ct)
    {
        (int e, ReadOnlyMemory<byte> r) = await PathCallAsync(RStatat, follow ? 0 : AtSymlinkNofollow, path, ct).ConfigureAwait(false);
        return e == 0 ? (0, Stat(r.Span)) : (e, null);
    }

    // ---- IFileSystem ----

    public async ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        uint fd = await OpenAsync(path, ORdonly, cancellationToken).ConfigureAwait(false);
        try
        {
            FileMetadata m = await FstatAsync(fd, path, cancellationToken).ConfigureAwait(false);
            if (m.IsDirectory) throw FsErrors.IsADirectory(path);
            // A regular file's short read is its end; anything else (a /proc file says it has 0
            // bytes, a FIFO has none) is read until a read returns nothing.
            bool regular = m.Type == FileType.File && m.Size > 0;
            long want = regular ? m.Size + 1 : 64 * 1024;
            var buf = new byte[(int)Math.Min(Math.Min(want, Chunk), Limits.MaxFileBytes)];
            int have = 0;
            for (;;)
            {
                if (have == buf.Length)
                {
                    if (buf.Length >= Limits.MaxFileBytes) throw FsErrors.QuotaExceeded($"{path}: larger than {Limits.MaxFileBytes} bytes");
                    Array.Resize(ref buf, (int)Math.Min((long)buf.Length * 2, Limits.MaxFileBytes));
                }
                int ask = Math.Min(buf.Length - have, Chunk);
                int n = await ReadAsync(fd, -1, buf.AsMemory(have, ask), path, cancellationToken).ConfigureAwait(false);
                have += n;
                if (n == 0 || (regular && n < ask)) break;
            }
            if (have != buf.Length) Array.Resize(ref buf, have);
            return buf;
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
        WriteWholeAsync(path, OWronly | OCreat | OTrunc, content, cancellationToken);

    public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
        WriteWholeAsync(path, OWronly | OCreat | OAppend, content, cancellationToken);

    async ValueTask WriteWholeAsync(VPath path, uint flags, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        path = Abs(path);
        uint fd = await OpenAsync(path, flags, ct).ConfigureAwait(false);
        try
        {
            await WriteAllAsync(fd, -1, content, path, ct).ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    public async ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        if (!recursive)
        {
            (int e, _) = await PathCallAsync(RMkdirat, 0, path, cancellationToken, withFlags: false).ConfigureAwait(false);
            Check(e, path);
            return;
        }
        if (path.IsRoot) return;
        (int err, _) = await PathCallAsync(RMkdirat, 0, path, cancellationToken, withFlags: false).ConfigureAwait(false);
        if (err == 0) return;
        if (err == Errno.ENOENT && path.Parent is { } parent)
        {
            await CreateDirectoryAsync(parent, true, cancellationToken).ConfigureAwait(false);
            (err, _) = await PathCallAsync(RMkdirat, 0, path, cancellationToken, withFlags: false).ConfigureAwait(false);
        }
        if (err == Errno.EEXIST && (await TryStatAsync(path, true, cancellationToken).ConfigureAwait(false)).Meta is { IsDirectory: true }) return;
        Check(err, path);
    }

    public async ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        await RemoveAsync(path, recursive, 0, cancellationToken).ConfigureAwait(false);
    }

    async ValueTask RemoveAsync(VPath path, bool recursive, int depth, CancellationToken ct)
    {
        (int e, FileMetadata? m) = await TryStatAsync(path, false, ct).ConfigureAwait(false);
        Check(e, path);
        if (!m!.IsDirectory)
        {
            (e, _) = await PathCallAsync(RUnlinkat, 0, path, ct).ConfigureAwait(false);
            Check(e, path);
            return;
        }
        if (recursive)
        {
            if (depth >= Limits.MaxDepth) throw FsErrors.InvalidArgument(path, $"more than {Limits.MaxDepth} directories deep (FsLimits.MaxDepth)");
            foreach (DirectoryEntry child in await ReadDirectoryAsync(path, ct).ConfigureAwait(false))
                await RemoveAsync(path.Join(child.Name), true, depth + 1, ct).ConfigureAwait(false);
        }
        (e, _) = await PathCallAsync(RUnlinkat, AtRemovedir, path, ct).ConfigureAwait(false);
        Check(e, path);
    }

    public async ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        (int e, FileMetadata? m) = await TryStatAsync(path, true, cancellationToken).ConfigureAwait(false);
        Check(e, path);
        return m!;
    }

    public async ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        (int e, FileMetadata? m) = await TryStatAsync(path, false, cancellationToken).ConfigureAwait(false);
        Check(e, path);
        return m!;
    }

    public async ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        uint fd = await OpenAsync(path, ORdonly | ODirectory, cancellationToken).ConfigureAwait(false);
        var list = new List<DirectoryEntry>();
        var unknown = new List<int>();
        try
        {
            ulong cookie = 0;
            uint len = 64 * 1024;
            for (;;)
            {
                byte[] f = Frame(16);
                BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
                BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), len);
                BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(16), cookie);
                (int e, ReadOnlyMemory<byte> r) = await CallAsync(RReaddir, f, cancellationToken).ConfigureAwait(false);
                Check(e, path);
                // WASI dirents: u64 d_next, u64 d_ino, u32 d_namlen, u8 d_type, 3 bytes padding, name; the last may be cut.
                ReadOnlySpan<byte> s = r.Span;
                int at = 0, whole = 0;
                while (at + 24 <= s.Length)
                {
                    uint nl32 = BinaryPrimitives.ReadUInt32LittleEndian(s[(at + 16)..]);
                    if (nl32 > (uint)(s.Length - at - 24)) break;
                    int nl = (int)nl32;
                    cookie = BinaryPrimitives.ReadUInt64LittleEndian(s[at..]);
                    string name = Encoding.UTF8.GetString(s.Slice(at + 24, nl));
                    if (name is not ("." or ".."))
                    {
                        FileType? t = s[at + 20] switch
                        {
                            3 => FileType.Directory,
                            4 => FileType.File,
                            7 => FileType.Symlink,
                            1 or 2 or 6 => FileType.File,
                            _ => null,
                        };
                        if (t is null) unknown.Add(list.Count);
                        list.Add(new DirectoryEntry(name, t ?? FileType.File));
                    }
                    at += 24 + nl;
                    whole++;
                }
                if (s.Length < len) break; // the directory's end
                if (whole == 0) len *= 2; // one name longer than the buffer
            }
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
        // DT_UNKNOWN, and what WASI has no type for (a FIFO): ask.
        foreach (int i in unknown)
        {
            (int e, FileMetadata? m) = await TryStatAsync(path.Join(list[i].Name), false, cancellationToken).ConfigureAwait(false);
            if (e == 0) list[i] = list[i] with { Type = m!.Type };
        }
        return list;
    }

    public async ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        (int e, _) = await TryStatAsync(path, true, cancellationToken).ConfigureAwait(false);
        if (e is Errno.ENOENT or Errno.ENOTDIR or Errno.ELOOP or Errno.ENAMETOOLONG) return false;
        Check(e, path);
        return true;
    }

    public async ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        from = Abs(from);
        to = Abs(to);
        byte[] a = PathBytes(from), b = PathBytes(to);
        byte[] f = Frame(16 + a.Length + b.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), RootFd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), RootFd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(16), (uint)a.Length);
        a.CopyTo(f, 20);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(20 + a.Length), (uint)b.Length);
        b.CopyTo(f, 24 + a.Length);
        (int e, _) = await CallAsync(RRenameat, f, cancellationToken).ConfigureAwait(false);
        Check(e, e == Errno.EEXIST || e == Errno.ENOTEMPTY ? to : from);
    }

    public async ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        from = Abs(from);
        to = Abs(to);
        uint src = await OpenAsync(from, ORdonly, cancellationToken).ConfigureAwait(false);
        try
        {
            if ((await FstatAsync(src, from, cancellationToken).ConfigureAwait(false)).IsDirectory) throw FsErrors.IsADirectory(from);
            uint dst = await OpenAsync(to, OWronly | OCreat | OTrunc, cancellationToken).ConfigureAwait(false);
            try
            {
                byte[] buf = new byte[Chunk];
                for (;;)
                {
                    int n = await ReadAsync(src, -1, buf, from, cancellationToken).ConfigureAwait(false);
                    if (n == 0) break;
                    await WriteAllAsync(dst, -1, buf.AsMemory(0, n), to, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                await CloseAsync(dst).ConfigureAwait(false);
            }
        }
        finally
        {
            await CloseAsync(src).ConfigureAwait(false);
        }
    }

    public async ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        link = Abs(link);
        byte[] t = Encoding.UTF8.GetBytes(target), p = PathBytes(link);
        byte[] f = Frame(12 + t.Length + p.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), RootFd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), (uint)t.Length);
        t.CopyTo(f, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(16 + t.Length), (uint)p.Length);
        p.CopyTo(f, 20 + t.Length);
        (int e, _) = await CallAsync(RSymlinkat, f, cancellationToken).ConfigureAwait(false);
        Check(e, link);
    }

    public async ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        (int e, ReadOnlyMemory<byte> r) = await PathCallAsync(RReadlinkat, 0, path, cancellationToken, withFlags: false).ConfigureAwait(false);
        Check(e, path);
        return Encoding.UTF8.GetString(r.Span);
    }

    /// <summary>
    /// WASI has no chmod, so kwwasi has none: this runs <c>chmod</c> as the same process would
    /// (a helper of its own, verified and entered as the server is), one guest process per call.
    /// </summary>
    public async ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        if (_broken is not null) throw Broken();
        if (_closed) throw Closed();
        string octal = Convert.ToString(mode & 0xFFF, 8);
        string err = await _kernel.GuestFileServers.RunAsync(_pid, _name, ["/bin/chmod", octal, path.Value], cancellationToken).ConfigureAwait(false);
        if (err.Length == 0) return;
        // busybox: "chmod: PATH: Message".
        FileSystemErrorKind kind = err.Contains("No such file", StringComparison.Ordinal) ? FileSystemErrorKind.NotFound
            : err.Contains("Read-only", StringComparison.Ordinal) ? FileSystemErrorKind.ReadOnly
            : FileSystemErrorKind.PermissionDenied;
        int at = err.LastIndexOf(": ", StringComparison.Ordinal);
        throw new FileSystemException(kind, $"{path}: {(at >= 0 ? err[(at + 2)..] : err)}");
    }

    public async ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default)
    {
        path = Abs(path);
        byte[] p = PathBytes(path);
        byte[] f = Frame(24 + p.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), RootFd);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(12), 0);
        BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(16), -2); // atime: as it is
        BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(24), (time - DateTimeOffset.UnixEpoch).Ticks * 100);
        p.CopyTo(f, 32);
        (int e, _) = await CallAsync(RUtimens, f, cancellationToken).ConfigureAwait(false);
        Check(e, path);
    }

    // ---- IRandomAccessFileSystem ----

    public async ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        path = Abs(path);
        uint fd = await OpenAsync(path, ORdonly, cancellationToken).ConfigureAwait(false);
        try
        {
            int have = 0;
            while (have < buffer.Length)
            {
                int n = await ReadAsync(fd, offset + have, buffer[have..], path, cancellationToken).ConfigureAwait(false);
                if (n == 0) break;
                have += n;
            }
            return have;
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    public async ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        path = Abs(path);
        uint fd = await OpenAsync(path, OWronly, cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAllAsync(fd, offset, data, path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    public async ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        path = Abs(path);
        uint fd = await OpenAsync(path, OWronly, cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] f = Frame(12);
            BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(8), fd);
            BinaryPrimitives.WriteInt64LittleEndian(f.AsSpan(12), length);
            (int e, _) = await CallAsync(RFtruncate, f, cancellationToken).ConfigureAwait(false);
            Check(e, path);
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    // ---- results ----

    /// <summary>kwwasi's stat: u64 dev, ino, nlink, size, atime, mtime, ctime (ns), u32 mode.</summary>
    static FileMetadata Stat(ReadOnlySpan<byte> s)
    {
        if (s.Length < 60) throw new FileSystemException(FileSystemErrorKind.InvalidArgument, "the guest's file server sent a short stat");
        uint mode = BinaryPrimitives.ReadUInt32LittleEndian(s[56..]);
        return new FileMetadata
        {
            Type = (mode & 0xF000) switch
            {
                0x4000 => FileType.Directory,
                0xA000 => FileType.Symlink,
                0x1000 => FileType.Fifo,
                _ => FileType.File,
            },
            LinkCount = (int)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(s[16..]), int.MaxValue),
            Size = (long)BinaryPrimitives.ReadUInt64LittleEndian(s[24..]),
            AccessedAt = Time(BinaryPrimitives.ReadInt64LittleEndian(s[32..])),
            ModifiedAt = Time(BinaryPrimitives.ReadInt64LittleEndian(s[40..])),
            CreatedAt = Time(BinaryPrimitives.ReadInt64LittleEndian(s[48..])),
            Mode = (int)(mode & 0xFFF),
        };
    }

    static DateTimeOffset Time(long ns) => DateTimeOffset.UnixEpoch.AddTicks(ns / 100);

    /// <summary>Linux errno values the guest answers with.</summary>
    internal static class Errno
    {
        public const int EPERM = 1, ENOENT = 2, EIO = 5, EBADF = 9, EAGAIN = 11, ENOMEM = 12, EACCES = 13, EBUSY = 16, EEXIST = 17, EXDEV = 18, ENOTDIR = 20,
            EISDIR = 21, EINVAL = 22, EMFILE = 24, ETXTBSY = 26, EFBIG = 27, ENOSPC = 28, EROFS = 30, EMLINK = 31, ENAMETOOLONG = 36, ENOSYS = 38,
            ENOTEMPTY = 39, ELOOP = 40, EOPNOTSUPP = 95, EDQUOT = 122;
    }

    static void Check(int errno, VPath path)
    {
        if (errno != 0) throw Error(errno, path);
    }

    internal static FileSystemException Error(int errno, VPath path) => errno switch
    {
        Errno.ENOENT => FsErrors.NotFound(path),
        Errno.EEXIST => FsErrors.AlreadyExists(path),
        Errno.EISDIR => FsErrors.IsADirectory(path),
        Errno.ENOTDIR => FsErrors.NotADirectory(path),
        Errno.ENOTEMPTY => FsErrors.DirectoryNotEmpty(path),
        Errno.EACCES => FsErrors.PermissionDenied(path),
        Errno.EPERM => new FileSystemException(FileSystemErrorKind.PermissionDenied, $"{path}: Operation not permitted"),
        Errno.ELOOP => FsErrors.TooManySymlinks(path),
        Errno.EROFS => FsErrors.ReadOnly(path),
        Errno.ENOSPC => FsErrors.QuotaExceeded($"{path}"),
        Errno.EDQUOT => FsErrors.QuotaExceeded($"{path}: Disk quota exceeded"),
        Errno.EFBIG => FsErrors.QuotaExceeded($"{path}: File too large"),
        Errno.ENAMETOOLONG => FsErrors.NameTooLong(path.Value),
        Errno.EXDEV => FsErrors.InvalidArgument(path, "Invalid cross-device link"),
        Errno.EBUSY => FsErrors.InvalidArgument(path, "Resource busy"),
        Errno.ETXTBSY => FsErrors.InvalidArgument(path, "Text file busy"),
        Errno.EMLINK => FsErrors.InvalidArgument(path, "Too many links"),
        Errno.EMFILE => FsErrors.InvalidArgument(path, "No file descriptors available"),
        Errno.EIO => FsErrors.InvalidArgument(path, "I/O error"),
        Errno.ENOMEM => FsErrors.QuotaExceeded($"{path}: Out of memory"),
        Errno.EOPNOTSUPP or Errno.ENOSYS => FsErrors.InvalidArgument(path, "Not supported"),
        _ => FsErrors.InvalidArgument(path, $"Invalid argument (errno {errno})"),
    };

    // ---- the end ----

    /// <summary>
    /// The command ended: its server goes back to the idle ones when it is sound (no call in
    /// flight, not revoked), else it ends (EXIT, then the hangup). Later calls fail.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        KwwasiServer? server;
        lock (_closing)
        {
            if (_closed || !_owned) return ValueTask.CompletedTask;
            _closed = true;
            server = _server;
        }
        if (server is null) return ValueTask.CompletedTask;
        if (_broken is null) _kernel.GuestFileServers.Release(server);
        else server.Close();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// One read of up to 64 KiB of <paramref name="path"/>: for a /proc file, which a single
    /// read returns whole (a seq_file), without the stat and the read of its end.
    /// </summary>
    internal async ValueTask<byte[]> ReadOnceAsync(string path, CancellationToken ct)
    {
        VPath p = VPath.Parse(path);
        uint fd = await OpenAsync(p, ORdonly, ct).ConfigureAwait(false);
        try
        {
            byte[] buf = new byte[64 * 1024];
            int n = await ReadAsync(fd, -1, buf, p, ct).ConfigureAwait(false);
            return buf[..n];
        }
        finally
        {
            await CloseAsync(fd).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// stat of <paramref name="path"/> with the device and inode, which FileMetadata has not:
    /// the errno, then dev, ino, mode.
    /// </summary>
    internal async ValueTask<(int Errno, ulong Dev, ulong Ino, uint Mode)> StatRawAsync(string path, CancellationToken ct)
    {
        (int e, ReadOnlyMemory<byte> r) = await PathCallAsync(RStatat, 0, VPath.Parse(path), ct).ConfigureAwait(false);
        if (e != 0 || r.Length < 60) return (e != 0 ? e : Errno.EIO, 0, 0, 0);
        ReadOnlySpan<byte> sp = r.Span;
        return (0, BinaryPrimitives.ReadUInt64LittleEndian(sp), BinaryPrimitives.ReadUInt64LittleEndian(sp[8..]), BinaryPrimitives.ReadUInt32LittleEndian(sp[56..]));
    }

    /// <summary>The module identity and token kwwasi's MODULE carries: "the host has it".</summary>
    internal static byte[] ModuleFrame()
    {
        byte[] f = new byte[8 + 4 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(f, OpModule);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), 20);
        return f; // u32 0: do not send it; the token: zeros (no threads)
    }

    /// <summary>A token for one server: 128 random bits.</summary>
    internal static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}

/// <summary>kwwasi's framing from the host's side: u32 op, u32 length, payload.</summary>
internal sealed class KwwasiChannel(VsockConnection conn)
{
    /// <summary>kwwasi.c MAX_FRAME.</summary>
    const int MaxFrame = 64 << 20;

    byte[] _rx = new byte[64 * 1024];
    int _start, _end;

    public VsockConnection Connection => conn;

    public Task SendAsync(byte[] frame, CancellationToken ct)
    {
        Task t = conn.Write(frame);
        return ct.CanBeCanceled && !t.IsCompleted ? t.WaitAsync(ct) : t;
    }

    /// <summary>The next frame; its payload is valid until the next call.</summary>
    public async ValueTask<(uint Op, ReadOnlyMemory<byte> Payload)> ReadFrameAsync(CancellationToken ct, int maxFrame = MaxFrame)
    {
        await FillAsync(8, ct).ConfigureAwait(false);
        uint op = BinaryPrimitives.ReadUInt32LittleEndian(_rx.AsSpan(_start));
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(_rx.AsSpan(_start + 4));
        if (len > (uint)maxFrame) throw new IOException($"an oversized frame from the guest ({len} bytes)");
        await FillAsync(8 + (int)len, ct).ConfigureAwait(false);
        var payload = new ReadOnlyMemory<byte>(_rx, _start + 8, (int)len);
        _start += 8 + (int)len;
        return (op, payload);
    }

    /// <summary>Until <paramref name="want"/> bytes from _start are in.</summary>
    async ValueTask FillAsync(int want, CancellationToken ct)
    {
        if (_end - _start >= want) return;
        if (_rx.Length - _start < want)
        {
            // Move what is left to the front, growing for a large frame and shrinking after one.
            byte[] to = want > _rx.Length || (_rx.Length > GuestFileSystem.Chunk + 4096 && want <= 64 * 1024)
                ? new byte[Math.Max(want, 64 * 1024)] : _rx;
            Buffer.BlockCopy(_rx, _start, to, 0, _end - _start);
            _end -= _start;
            _start = 0;
            _rx = to;
        }
        while (_end - _start < want)
        {
            int n = await conn.ReadAsync(_rx.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("the guest's file server closed the connection");
            _end += n;
        }
    }

    public void Close() => conn.Close();
}

/// <summary>Who a server runs as: everything that decides what a guest process's file calls reach.</summary>
internal readonly record struct GuestIdentity(uint Uid, uint Gid, uint Umask, ulong RootDev, ulong RootIno, ulong MountNs);

/// <summary>One kwwasi file server: its connection, its guest process, and who it runs as.</summary>
internal sealed class KwwasiServer(KwwasiChannel channel, GuestSubprocess helper, GuestIdentity identity)
{
    const uint OpReply = 2, OpExit = 3;

    readonly SemaphoreSlim _gate = new(1, 1);
    volatile bool _broken;

    public GuestIdentity Identity => identity;

    public int GuestPid => helper.Pid;

    /// <summary>Whether it can take requests: not broken, its connection and process alive.</summary>
    public bool Sound => !_broken && !helper.HasEnded && !channel.Connection.Closed.IsCompleted;

    /// <summary>Whether a request is in flight.</summary>
    public bool Busy => _gate.CurrentCount == 0;

    /// <summary>One request and its reply: errno and result, valid until the next request.</summary>
    public async ValueTask<(int Errno, ReadOnlyMemory<byte> Result)> CallAsync(uint op, byte[] frame, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_broken) throw new IOException("the file server is gone");
            BinaryPrimitives.WriteUInt32LittleEndian(frame, op);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4), (uint)(frame.Length - 8));
            try
            {
                await channel.SendAsync(frame, ct).ConfigureAwait(false);
                for (;;)
                {
                    (uint rop, ReadOnlyMemory<byte> p) = await channel.ReadFrameAsync(ct).ConfigureAwait(false);
                    if (rop == OpReply && p.Length >= 4) return (BinaryPrimitives.ReadInt32LittleEndian(p.Span), p[4..]);
                    if (rop == OpReply) throw new IOException("a short reply");
                    // Nothing else is expected; a frame of another kind is skipped.
                }
            }
            catch
            {
                // A request cut off mid-way leaves the connection out of step: no more requests on it.
                _broken = true;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends it: EXIT 0 (kwwasi exits) unless a request is stuck in the guest, then the hangup.</summary>
    public void Close()
    {
        _broken = true;
        if (_gate.Wait(0))
        {
            byte[] exit = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(exit, OpExit);
            BinaryPrimitives.WriteUInt32LittleEndian(exit.AsSpan(4), 4);
            _ = channel.SendAsync(exit, CancellationToken.None).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            _gate.Release();
        }
        channel.Close();
        helper.Dispose();
    }
}

/// <summary>
/// The kernel's kwwasi file servers (see the top of GuestFileSystem.cs): the listener on
/// vsock port 1021, the root control server that reads who a guest process is, and the idle
/// servers, kept by identity so that the next command of the same identity takes one
/// instead of starting a guest process.
/// </summary>
internal sealed class GuestFileServers(Kernel kernel)
{
    /// <summary>kwwasi.c KWWASI_PORT.</summary>
    internal const uint Port = 1021;

    /// <summary>The kwwasi link in the base's kw layer.</summary>
    const string Kwwasi = "/usr/lib/kw/kwwasi";

    /// <summary>Idle servers kept per identity, and in all.</summary>
    internal const int IdlePerIdentity = 4, IdleTotal = 16;

    const string TokenVariable = "KW_GUESTFS";
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Run as root through kwtty with PID UID GID UMASK and then the program: takes those ids
    /// (no supplementary groups) and that umask, in PID's mount namespace and root, and execs
    /// the program, which keeps this pid.
    /// </summary>
    const string Script = """
        p=$1 u=$2 g=$3; umask $4; shift 4
        exec nsenter -t $p -m -r -F -S $u -G $g "$@"
        """;

    readonly object _gate = new();
    readonly Dictionary<string, TaskCompletionSource<KwwasiChannel>> _pending = new(StringComparer.Ordinal);
    readonly Dictionary<GuestIdentity, Stack<KwwasiServer>> _idle = [];
    readonly SemaphoreSlim _controlLock = new(1, 1);
    int _idleCount;
    VsockListener? _listener;
    GuestFileSystem? _control;
    (ulong Dev, ulong Ino)? _kwbox;
    bool _down;

    /// <summary>Server starts so far (the rest came from the idle ones).</summary>
    public long Started;

    /// <summary>
    /// A server for guest process <paramref name="pid"/>: an idle one of its identity, or a new
    /// one. The pid must run kwbox (a host command's process) and be claimed by one command
    /// connection only.
    /// </summary>
    public async Task<KwwasiServer> AcquireAsync(uint pid, string name, CancellationToken ct)
    {
        CheckClaim(pid, name);
        GuestIdentity id = await IdentityOfAsync(pid, name, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (_down) throw Refused(name, "the kernel exited");
            if (_idle.TryGetValue(id, out Stack<KwwasiServer>? stack))
                while (stack.TryPop(out KwwasiServer? s))
                {
                    _idleCount--;
                    if (s.Sound) return s;
                    s.Close();
                }
        }
        KwwasiServer server = await StartAsync(pid, id, name, [Kwwasi, "/dev/null", "kwfs"], ct).ConfigureAwait(false);
        // The claim again, now that the process was seen running kwbox: a genuine kwcmd has
        // connected by now, so a forged claim of its pid is two claims.
        try
        {
            CheckClaim(pid, name);
        }
        catch
        {
            server.Close();
            throw;
        }
        return server;
    }

    /// <summary>A command is done with <paramref name="server"/>: kept idle when sound and there is room, else ended.</summary>
    public void Release(KwwasiServer server)
    {
        if (server.Sound && !server.Busy)
        {
            lock (_gate)
            {
                if (!_down && _idleCount < IdleTotal)
                {
                    if (!_idle.TryGetValue(server.Identity, out Stack<KwwasiServer>? stack)) _idle[server.Identity] = stack = new();
                    if (stack.Count < IdlePerIdentity)
                    {
                        stack.Push(server);
                        _idleCount++;
                        return;
                    }
                }
            }
        }
        server.Close();
    }

    /// <summary>
    /// Runs <paramref name="program"/> to its end as guest process <paramref name="pid"/> would:
    /// "" when it exited 0, else what it said on stderr.
    /// </summary>
    public async Task<string> RunAsync(uint pid, string name, string[] program, CancellationToken ct)
    {
        CheckClaim(pid, name);
        GuestIdentity id = await IdentityOfAsync(pid, name, ct).ConfigureAwait(false);
        await using GuestSubprocess helper = await SpawnAsync(pid, id, program, "", ct).ConfigureAwait(false);
        Task<string> err = ReadErrorsAsync(helper);
        TtyEnd end = await helper.WaitForExitAsync(ct).ConfigureAwait(false);
        string text = (await err.ConfigureAwait(false)).Trim();
        return end.Status == 0 ? "" : text.Length > 0 ? text : $"{program[0]} exited with {end.Status}";
    }

    void CheckClaim(uint pid, string name)
    {
        if (kernel.CommandTable.ClaimCount(pid) != 1) throw Refused(name, $"more than one host command connection claims pid {pid}");
    }

    /// <summary>
    /// Who guest process <paramref name="pid"/> is, read by the root control server from the
    /// guest kernel (/proc/PID): it must run kwbox; its file-system uid and gid, umask, root
    /// directory and mount namespace.
    /// </summary>
    async Task<GuestIdentity> IdentityOfAsync(uint pid, string name, CancellationToken ct)
    {
        if (pid <= 1) throw Refused(name, $"pid {pid} is not a host command's process");
        GuestFileSystem control = await ControlAsync(name, ct).ConfigureAwait(false);
        string dir = "/proc/" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        (int e, ulong dev, ulong ino, _) = await control.StatRawAsync(dir + "/exe", ct).ConfigureAwait(false);
        if (e != 0 || (dev, ino) != _kwbox) throw Refused(name, $"process {pid} is not running a host command");
        byte[] status;
        try
        {
            status = await control.ReadOnceAsync(dir + "/status", ct).ConfigureAwait(false);
        }
        catch (FileSystemException)
        {
            throw Refused(name, $"process {pid} is gone");
        }
        uint? uid = null, gid = null, umask = null;
        foreach (string line in Encoding.ASCII.GetString(status).Split('\n'))
        {
            string[] f = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0) continue;
            // Uid: and Gid: are real, effective, saved, file-system; access checks use the last.
            if (f[0] == "Uid:" && f.Length >= 5) uid = uint.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture);
            else if (f[0] == "Gid:" && f.Length >= 5) gid = uint.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture);
            else if (f[0] == "Umask:" && f.Length >= 2) umask = Convert.ToUInt32(f[1], 8);
        }
        if (uid is null || gid is null) throw Refused(name, $"process {pid}: no Uid or Gid in its status");
        (int e1, ulong rdev, ulong rino, _) = await control.StatRawAsync(dir + "/root", ct).ConfigureAwait(false);
        (int e2, _, ulong mnt, _) = await control.StatRawAsync(dir + "/ns/mnt", ct).ConfigureAwait(false);
        if (e1 != 0 || e2 != 0) throw Refused(name, $"process {pid} is gone");
        return new GuestIdentity(uid.Value, gid.Value, umask ?? 0x12, rdev, rino, mnt);
    }

    /// <summary>
    /// Whether guest process <paramref name="pid"/> is root (file-system uid 0) in init's root
    /// directory and mount namespace: the one process whose view a host root's own files are
    /// (GuestMountView). Any other is served by the guest as itself.
    /// </summary>
    public async Task<(bool InitialRoot, GuestUser User)> IsInitialRootAsync(uint pid, string name, CancellationToken ct)
    {
        CheckClaim(pid, name);
        GuestIdentity id = await IdentityOfAsync(pid, name, ct).ConfigureAwait(false);
        var user = new GuestUser(id.Uid, id.Gid);
        if (id.Uid != 0) return (false, user);
        GuestFileSystem control = await ControlAsync(name, ct).ConfigureAwait(false);
        (int e1, ulong rdev, ulong rino, _) = await control.StatRawAsync("/proc/1/root", ct).ConfigureAwait(false);
        (int e2, _, ulong mnt, _) = await control.StatRawAsync("/proc/1/ns/mnt", ct).ConfigureAwait(false);
        return (e1 == 0 && e2 == 0 && (rdev, rino) == (id.RootDev, id.RootIno) && mnt == id.MountNs, user);
    }

    /// <summary>The user guest process <paramref name="pid"/> runs as (<see cref="HostCommandContext.GetUserAsync"/>).</summary>
    public async Task<GuestUser> UserOfAsync(uint pid, string name, CancellationToken ct)
    {
        CheckClaim(pid, name);
        GuestIdentity id = await IdentityOfAsync(pid, name, ct).ConfigureAwait(false);
        return new GuestUser(id.Uid, id.Gid);
    }

    /// <summary>The root control server, started once (and again when it is gone).</summary>
    async Task<GuestFileSystem> ControlAsync(string name, CancellationToken ct)
    {
        await _controlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_control is { } c && _controlServer is { Sound: true }) return c;
            _controlServer?.Close();
            Listen();
            string token = GuestFileSystem.NewToken();
            var tcs = Expect(token);
            try
            {
                GuestSubprocess helper = await kernel.SpawnAsync(Kwwasi, ["/dev/null", "kwfs"], Options(token), ct).ConfigureAwait(false);
                KwwasiChannel ch = await ConnectedAsync(tcs, helper, name, ct).ConfigureAwait(false);
                Interlocked.Increment(ref Started);
                _controlServer = new KwwasiServer(ch, helper, default);
            }
            finally
            {
                lock (_gate) _pending.Remove(token);
            }
            _control = new GuestFileSystem(kernel, _controlServer);
            (int e, ulong dev, ulong ino, _) = await _control.StatRawAsync("/usr/bin/kwbox", ct).ConfigureAwait(false);
            if (e != 0) throw Refused(name, "the guest has no /usr/bin/kwbox");
            _kwbox = (dev, ino);
            return _control;
        }
        finally
        {
            _controlLock.Release();
        }
    }

    KwwasiServer? _controlServer;

    /// <summary>Starts <paramref name="program"/> (kwwasi) as <paramref name="id"/>, in <paramref name="pid"/>'s root, and checks it runs so.</summary>
    async Task<KwwasiServer> StartAsync(uint pid, GuestIdentity id, string name, string[] program, CancellationToken ct)
    {
        Listen();
        string token = GuestFileSystem.NewToken();
        TaskCompletionSource<KwwasiChannel> tcs = Expect(token);
        GuestSubprocess? helper = null;
        try
        {
            helper = await SpawnAsync(pid, id, program, token, ct).ConfigureAwait(false);
            KwwasiChannel ch = await ConnectedAsync(tcs, helper, name, ct).ConfigureAwait(false);
            Interlocked.Increment(ref Started);
            var server = new KwwasiServer(ch, helper, id);
            // It is who it was meant to be: pid reuse between the reading and the nsenter would show here.
            GuestIdentity got;
            try
            {
                got = await ServerIdentityAsync(server.GuestPid, name, ct).ConfigureAwait(false);
            }
            catch
            {
                server.Close();
                throw;
            }
            if (got != id)
            {
                server.Close();
                throw Refused(name, $"the file server for process {pid} does not run as that process");
            }
            return server;
        }
        catch
        {
            helper?.Dispose();
            throw;
        }
        finally
        {
            lock (_gate) _pending.Remove(token);
        }
    }

    /// <summary>The identity of a server's own process, with its supplementary groups required empty.</summary>
    async Task<GuestIdentity> ServerIdentityAsync(int serverPid, string name, CancellationToken ct)
    {
        GuestFileSystem control = await ControlAsync(name, ct).ConfigureAwait(false);
        string dir = "/proc/" + serverPid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string status = Encoding.ASCII.GetString(await control.ReadOnceAsync(dir + "/status", ct).ConfigureAwait(false));
        uint? uid = null, gid = null, umask = null;
        bool groups = false;
        foreach (string line in status.Split('\n'))
        {
            string[] f = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0) continue;
            if (f[0] == "Uid:" && f.Length == 5 && f[1] == f[4] && f[2] == f[4] && f[3] == f[4]) uid = uint.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture);
            else if (f[0] == "Gid:" && f.Length == 5 && f[1] == f[4] && f[2] == f[4] && f[3] == f[4]) gid = uint.Parse(f[4], System.Globalization.CultureInfo.InvariantCulture);
            else if (f[0] == "Umask:" && f.Length >= 2) umask = Convert.ToUInt32(f[1], 8);
            else if (f[0] == "Groups:") groups = f.Length > 1 && f[1].Trim().Length > 0;
        }
        (int e1, ulong rdev, ulong rino, _) = await control.StatRawAsync(dir + "/root", ct).ConfigureAwait(false);
        (int e2, _, ulong mnt, _) = await control.StatRawAsync(dir + "/ns/mnt", ct).ConfigureAwait(false);
        if (uid is null || gid is null || groups || e1 != 0 || e2 != 0) return default;
        return new GuestIdentity(uid.Value, gid.Value, umask ?? 0x12, rdev, rino, mnt);
    }

    Task<GuestSubprocess> SpawnAsync(uint pid, GuestIdentity id, string[] program, string token, CancellationToken ct)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string[] args = new string[6 + program.Length];
        args[0] = "-c";
        args[1] = Script;
        args[2] = "kwfs";
        args[3] = pid.ToString(inv);
        args[4] = id.Uid.ToString(inv);
        args[5] = id.Gid.ToString(inv);
        args = [.. args[..6], Convert.ToString(id.Umask, 8), .. program];
        return kernel.SpawnAsync("/bin/sh", args, Options(token), ct);
    }

    /// <summary>Root (it enters the process's root and takes its ids), the token in the environment.</summary>
    static GuestSpawnOptions Options(string token)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["KWWASI_CWD"] = "off" };
        if (token.Length > 0) env[TokenVariable] = token;
        return new GuestSpawnOptions { User = null, WorkingDirectory = "/", Environment = env, ConnectTimeout = StartTimeout };
    }

    TaskCompletionSource<KwwasiChannel> Expect(string token)
    {
        var tcs = new TaskCompletionSource<KwwasiChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[token] = tcs;
        return tcs;
    }

    /// <summary>The server's connection once its START came, or why it did not.</summary>
    static async Task<KwwasiChannel> ConnectedAsync(TaskCompletionSource<KwwasiChannel> tcs, GuestSubprocess helper, string name, CancellationToken ct)
    {
        Task<string> err = ReadErrorsAsync(helper);
        Task exited = helper.WaitForExitAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StartTimeout);
        Task done = await Task.WhenAny(tcs.Task, exited, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
        if (done == tcs.Task) return await tcs.Task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (done == exited)
        {
            string why = (await err.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)).Trim();
            throw Refused(name, why.Length > 0 ? why : $"the file server exited ({helper.End?.Status})");
        }
        throw Refused(name, $"the file server did not connect within {StartTimeout.TotalSeconds} s");
    }

    static async Task<string> ReadErrorsAsync(GuestSubprocess p)
    {
        p.DiscardStandardOutput();
        var sb = new StringBuilder();
        try
        {
            await foreach (ReadOnlyMemory<byte> chunk in p.ReadStandardErrorAsync().ConfigureAwait(false))
                if (sb.Length < 4096) sb.Append(Encoding.UTF8.GetString(chunk.Span));
        }
        catch (GuestProcessException)
        {
        }
        return sb.ToString();
    }

    static FileSystemException Refused(string name, string why) =>
        new(FileSystemErrorKind.PermissionDenied, $"{name}: the guest file system: {why}");

    void Listen()
    {
        lock (_gate)
        {
            if (_down) throw new FileSystemException(FileSystemErrorKind.PermissionDenied, "the guest file system: the kernel exited");
            if (_listener is not null) return;
            try
            {
                _listener = kernel.Vsock.Listen(Port);
            }
            catch (VsockException e)
            {
                throw new FileSystemException(FileSystemErrorKind.PermissionDenied, $"the guest file system: cannot listen on vsock port {Port}: {e.Message}");
            }
        }
        _ = AcceptLoop(_listener);
    }

    async Task AcceptLoop(VsockListener listener)
    {
        for (;;)
        {
            VsockConnection? conn = await listener.AcceptAsync().ConfigureAwait(false);
            if (conn is null) return;
            if (!kernel.HostWork.TryRun(() => Task.Run(() => HandshakeAsync(conn)), out _)) conn.Reset();
        }
    }

    /// <summary>START: the token in kwwasi's environment names the server; MODULE answers it.</summary>
    async Task HandshakeAsync(VsockConnection conn)
    {
        // Any guest process can connect before it shows a token: few handshakes at once, and a
        // START frame no larger than one needs, so a connection costs the host little until then.
        if (Interlocked.Increment(ref _handshakes) > MaxHandshakes)
        {
            Interlocked.Decrement(ref _handshakes);
            conn.Reset();
            return;
        }
        var ch = new KwwasiChannel(conn);
        try
        {
            using var cts = new CancellationTokenSource(StartTimeout);
            (uint op, ReadOnlyMemory<byte> p) = await ch.ReadFrameAsync(cts.Token, MaxStartFrame).ConfigureAwait(false);
            string? token = op == 1 ? TokenOf(p.Span) : null;
            TaskCompletionSource<KwwasiChannel>? tcs = null;
            lock (_gate)
                if (token is not null && _pending.Remove(token, out tcs)) { }
            if (tcs is null)
            {
                // No server the host started: a WASI program (this host runs none), or a guess.
                conn.Reset();
                return;
            }
            await ch.SendAsync(GuestFileSystem.ModuleFrame(), cts.Token).ConfigureAwait(false);
            if (!tcs.TrySetResult(ch)) conn.Reset();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or VsockException)
        {
            conn.Reset();
        }
        finally
        {
            Interlocked.Decrement(ref _handshakes);
        }
    }

    int _handshakes;

    /// <summary>Handshakes in progress at once; more are reset.</summary>
    const int MaxHandshakes = 64;

    /// <summary>The largest START frame taken: its arguments and environment (which hold the token), as an exec's are bounded.</summary>
    const int MaxStartFrame = 1 << 20;

    /// <summary>kwwasi.c's VERSION: the only one it speaks, and it ships in the base with the kernel.</summary>
    internal const uint KwwasiVersion = 12;

    /// <summary>The token among START's environment strings, if any.</summary>
    internal static string? TokenOf(ReadOnlySpan<byte> s)
    {
        // u32 version, argc, envc, preopens, the module's identity (6 x u64), two clocks (u64),
        // u32 pid, ppid, uid, euid, gid, egid, then strings.
        const int Strings = 104;
        if (s.Length < Strings || BinaryPrimitives.ReadUInt32LittleEndian(s) != KwwasiVersion) return null;
        uint argc = BinaryPrimitives.ReadUInt32LittleEndian(s[4..]), envc = BinaryPrimitives.ReadUInt32LittleEndian(s[8..]);
        int at = Strings;
        for (ulong i = 0; i < (ulong)argc + envc; i++)
        {
            if (at + 4 > s.Length) return null;
            uint n32 = BinaryPrimitives.ReadUInt32LittleEndian(s[at..]);
            if (n32 > (uint)(s.Length - at - 4)) return null;
            int n = (int)n32;
            ReadOnlySpan<byte> str = s.Slice(at + 4, n);
            at += 4 + n;
            if (i >= argc && str.StartsWith("KW_GUESTFS="u8)) return Encoding.ASCII.GetString(str[(TokenVariable.Length + 1)..]);
        }
        return null;
    }

    /// <summary>The kernel exited: no more servers; the idle ones and the control server end.</summary>
    public void Shutdown()
    {
        List<KwwasiServer> all = [];
        lock (_gate)
        {
            _down = true;
            _listener?.Close();
            foreach (Stack<KwwasiServer> s in _idle.Values) all.AddRange(s);
            _idle.Clear();
            _idleCount = 0;
        }
        foreach (KwwasiServer s in all) s.Close();
        _controlServer?.Close();
    }
}
