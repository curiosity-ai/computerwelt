// Port of js/core/9p.ts, class Session: the 9P2000.L requests of one mount,
// answered by its P9Backend. Requests reach it one at a time (P9Connection),
// so its fid table needs no lock of its own.
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.NineP;

/// <summary>
/// A fid as a snapshot keeps it (9p.ts P9FidSnapshot): an open regular file
/// with how it was opened, an orphaned one (unlinked or replaced while open,
/// or already stale), a path the guest removed, a directory listing being read.
/// </summary>
internal sealed record P9FidSnapshot(uint Fid, string Path, FileType Type, bool Open, bool Read, bool Write, bool Append, bool Orphan, bool Gone,
    IReadOnlyList<DirectoryEntry>? Dir = null);

/// <summary>An export's session as a snapshot keeps it (9p.ts P9ExportSnapshot): the vsock connection it runs on, msize, the fids.</summary>
internal sealed record P9ExportSnapshot(string Name, VsockConnSnapshot? Conn, int MSize, IReadOnlyList<P9FidSnapshot> Fids);

internal sealed class P9Session(P9Export exp, int msize)
{
    sealed class Fid(string path, FileType type)
    {
        public string Path = path;
        public FileType Type = type;

        /// <summary>The open file (Tlopen/Tlcreate of a regular file).</summary>
        public P9File? File;

        /// <summary>
        /// The guest removed or replaced this path or an ancestor since the fid was walked, so the name may
        /// now lead elsewhere (a directory swapped for a symlink). Operations that resolve by path answer ESTALE.
        /// </summary>
        public bool PathGone;

        /// <summary>Directory listing taken at readdir offset 0 (with . and ..).</summary>
        public List<DirectoryEntry>? Dir;
    }

    readonly Dictionary<uint, Fid> _fids = [];
    readonly P9Backend _fs = exp.Backend;
    int _msize = msize;
    bool _destroyed;

    public P9Export Export { get; } = exp;

    public int MSize => _msize;

    /// <summary>The fids, as a snapshot keeps them (at the snapshot point: nothing in flight).</summary>
    public IReadOnlyList<P9FidSnapshot> Save()
    {
        var list = new List<P9FidSnapshot>(_fids.Count);
        foreach ((uint n, Fid f) in _fids)
        {
            P9File? o = f.File;
            list.Add(new P9FidSnapshot(n, f.Path, f.Type, o is { Orphan: false }, o?.Read ?? false, o?.Write ?? false, o?.Append ?? false, o?.Orphan ?? false, f.PathGone,
                f.Dir is null ? null : [.. f.Dir]));
        }
        return list;
    }

    /// <summary>
    /// A restore, before the kernel runs: the saved fids, with open files opened again by path
    /// (9p.ts Session.restore()). A fid whose path the guest had removed stays so, and so does one
    /// with a directory on its path that is none now; an open file that is gone, is no regular
    /// file now, or was orphaned leaves its fid stale (its file operations answer ESTALE).
    /// </summary>
    /// <remarks>
    /// 9p.ts also checks that a reopened file is the same one by its inode number. An
    /// IFileSystem has none (qid.path is the hash of the path, P9.Inode), so a file put at the
    /// same path since is taken as the same file, as 9p.ts takes it for an export with
    /// <c>inodes: "path"</c>: the guest sees no difference either way. The given file system
    /// may therefore be a copy of the saved one's tree.
    /// </remarks>
    public async Task RestoreAsync(IReadOnlyList<P9FidSnapshot> saved)
    {
        var dirs = new Dictionary<string, bool>(StringComparer.Ordinal);
        async ValueTask<bool> IsDir(string path)
        {
            if (dirs.TryGetValue(path, out bool d)) return d;
            P9Attr? a = null;
            try
            {
                a = await _fs.TryGetAttr(path).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FileSystemException or IOException or P9Exception)
            {
            }
            return dirs[path] = a is { IsDir: true };
        }
        if (saved.Count > P9.MaxFids) throw new MountException("EINVAL", $"{Export.Name}: the snapshot has {saved.Count} fids (at most {P9.MaxFids})");
        foreach (P9FidSnapshot s in saved)
        {
            if (!P9.IsWalked(s.Path)) throw new MountException("EINVAL", $"{Export.Name}: the snapshot has a fid at a path that is not one from the root");
            var f = new Fid(s.Path, s.Type) { PathGone = s.Gone, Dir = s.Dir is null ? null : [.. s.Dir] };
            _fids[s.Fid] = f;
            if (!f.PathGone)
            {
                // The directories on its path, from the root down to its own (a directory) or its parent.
                int end = s.Type == FileType.Directory ? s.Path.Length : s.Path.LastIndexOf('/');
                bool ok = await IsDir("/").ConfigureAwait(false);
                for (int at = s.Path.IndexOf('/', 1); ok && at > 0 && at < end; at = s.Path.IndexOf('/', at + 1))
                    ok = await IsDir(s.Path[..at]).ConfigureAwait(false);
                if (ok && end > 0 && s.Path != "/") ok = await IsDir(s.Path[..end]).ConfigureAwait(false);
                f.PathGone = !ok;
            }
            if (!s.Open && !s.Orphan) continue;
            bool same = false;
            if (s.Open && !f.PathGone)
            {
                try
                {
                    same = await _fs.TryGetAttr(s.Path).ConfigureAwait(false) is { Type: FileType.File };
                }
                catch (Exception e) when (e is FileSystemException or IOException or P9Exception)
                {
                }
            }
            // Not opened again: an orphaned file, which answers ESTALE as a stale fid does.
            f.File = new P9File(s.Path, s.Read, s.Write, s.Append) { Orphan = !same };
        }
    }

    public void Destroy()
    {
        if (_destroyed) return;
        _destroyed = true;
        foreach (Fid f in _fids.Values) CloseFile(f);
        _fids.Clear();
    }

    void CloseFile(Fid f)
    {
        if (f.File is { } file) _fs.Close(file);
        f.File = null;
    }

    /// <summary>A new fid number: EMFILE once the session holds <see cref="P9.MaxFids"/>.</summary>
    void Room()
    {
        if (_fids.Count >= P9.MaxFids) throw new P9Exception(P9.EMFILE, $"more than {P9.MaxFids} fids");
    }

    Fid GetFid(uint n) => _fids.TryGetValue(n, out Fid? f) ? f : throw new P9Exception(P9.EBADF, $"unknown fid {n}");

    /// <summary>Throw ESTALE when the guest removed or replaced this fid's path or an ancestor since it was walked.</summary>
    static void Fresh(Fid f)
    {
        if (f.PathGone) throw new P9Exception(P9.ESTALE, $"{f.Path}: the directory it named is gone");
    }

    /// <summary>A fid that must be a directory the guest has not since removed (names are made below it, so never below a symlink).</summary>
    Fid GetDir(uint n)
    {
        Fid f = GetFid(n);
        Fresh(f);
        if (f.Type != FileType.Directory) throw new P9Exception(P9.ENOTDIR);
        return f;
    }

    /// <summary>The guest unlinked <paramref name="path"/> or put another file there: open files of it lose their name.</summary>
    void Orphan(string path)
    {
        foreach (Fid f in _fids.Values)
            if (f.File is { } file && file.Path == path) file.Orphan = true;
    }

    /// <summary>
    /// The guest removed <paramref name="path"/> or put something else there: every fid at that path or below
    /// it is marked, because the guest may now make it a symlink out of the tree.
    /// </summary>
    void Invalidate(string path)
    {
        foreach (Fid f in _fids.Values)
            if (P9.Under(f.Path, path)) f.PathGone = true;
    }

    /// <summary>A rename in this tree: fids (and their open files) below <paramref name="from"/> follow it.</summary>
    void Renamed(string from, string to)
    {
        foreach (Fid f in _fids.Values)
        {
            if (P9.Under(f.Path, from)) f.Path = to + f.Path[from.Length..];
            if (f.File is { Orphan: false } file && P9.Under(file.Path, from)) file.Path = to + file.Path[from.Length..];
        }
    }

    async ValueTask RemoveAsync(string path, bool isDir)
    {
        await _fs.Remove(path, isDir).ConfigureAwait(false);
        Orphan(path);
        Invalidate(path);
        Export.Changed(MountChangeKind.Remove, path);
    }

    /// <summary>Answers one request; <paramref name="dead"/> says whether it was flushed or timed out meanwhile.</summary>
    public async ValueTask<P9Writer> CallAsync(byte type, byte[] frame, Func<bool> dead)
    {
        if (_destroyed) throw new P9Exception(P9.EBADF);
        var r = new P9Reader(frame);
        if (Export.ReadOnly)
        {
            uint flags = type == P9.Tlopen && frame.Length >= P9.Hdr + 8 ? BitConverter.ToUInt32(frame, P9.Hdr + 4) : 0;
            if (P9.Mutating(type) || (type == P9.Tlopen && ((flags & P9.OAccMode) != 0 || (flags & P9.OTrunc) != 0))) throw new P9Exception(P9.EROFS);
            if (type == P9.Tremove)
            {
                // The fid goes away as Tremove's would, and the answer is EROFS.
                uint n = r.U32();
                Fid f = GetFid(n);
                _fids.Remove(n);
                CloseFile(f);
                throw new P9Exception(P9.EROFS);
            }
        }

        switch (type)
        {
            case P9.Tversion:
            {
                // A second Tversion: a new session on this connection.
                uint m = r.U32();
                string version = r.Str();
                _msize = (int)Math.Max(4096, Math.Min(m, (uint)_msize));
                foreach (Fid f in _fids.Values) CloseFile(f);
                _fids.Clear();
                return new P9Writer(32).U32((uint)_msize).Str(version.StartsWith(P9.Version, StringComparison.Ordinal) ? P9.Version : "unknown");
            }
            case P9.Tauth:
                throw new P9Exception(P9.EOPNOTSUPP);
            case P9.Tattach:
            {
                // The guest attaches again for each uid it acts as (access=client), naming the same file system.
                uint fid = r.U32();
                r.U32();
                r.Str();
                if (r.Str() != Export.Name) throw new P9Exception(P9.ENOENT, "an attach to another file system on this connection");
                P9Attr a = await _fs.GetAttr("/").ConfigureAwait(false);
                if (!a.IsDir) throw new P9Exception(P9.ENOTDIR, "the file system's root is not a directory");
                if (!dead())
                {
                    if (_fids.TryGetValue(fid, out Fid? old)) CloseFile(old);
                    else Room();
                    _fids[fid] = new Fid("/", FileType.Directory);
                }
                return new P9Writer(P9.Hdr + 13).Qid(a.Qid("/"));
            }
            case P9.Twalk:
            {
                uint fid = r.U32(), newfid = r.U32();
                int n = r.U16();
                Fid f = GetFid(fid);
                Fresh(f);
                string path = f.Path;
                FileType ftype = f.Type;
                var qids = new List<P9Qid>(n);
                for (int i = 0; i < n; i++)
                {
                    P9Attr a;
                    string next;
                    try
                    {
                        string name = r.Name();
                        if (ftype != FileType.Directory) throw new P9Exception(P9.ENOTDIR);
                        if (name == "..") next = P9.Parent(path);
                        else
                        {
                            P9.CheckName(name);
                            next = P9.Join(path, name);
                        }
                        a = await _fs.GetAttr(next).ConfigureAwait(false);
                    }
                    catch (Exception) when (i > 0)
                    {
                        break;
                    }
                    path = next;
                    qids.Add(a.Qid(path));
                    ftype = a.Type;
                }
                if (qids.Count == n && !dead())
                {
                    // A fid replaced here (newfid in use, or walked in place) closes its open file.
                    if (_fids.TryGetValue(newfid, out Fid? old)) CloseFile(old);
                    else Room();
                    _fids[newfid] = new Fid(path, ftype);
                }
                var w = new P9Writer(P9.Hdr + 2 + 13 * qids.Count).U16((ushort)qids.Count);
                foreach (P9Qid q in qids) w.Qid(q);
                return w;
            }
            case P9.Tclunk:
            case P9.Tremove:
            {
                uint n = r.U32();
                Fid f = GetFid(n);
                _fids.Remove(n);
                CloseFile(f);
                if (type == P9.Tremove)
                {
                    // The fid is already dropped (Tremove clunks it either way); refuse only the name resolution.
                    if (f.Path == "/") throw new P9Exception(P9.EBUSY);
                    Fresh(f);
                    await RemoveAsync(f.Path, f.Type == FileType.Directory).ConfigureAwait(false);
                }
                return new P9Writer(P9.Hdr);
            }
            case P9.Tstatfs:
            {
                GetFid(r.U32());
                (ulong blocks, ulong bfree, ulong files, ulong ffree, uint namelen) = _fs.StatFs();
                return new P9Writer(P9.Hdr + 60).U32(P9.V9fsMagic).U32(4096).U64(blocks).U64(bfree).U64(bfree)
                    .U64(files).U64(ffree).U64(0).U32(namelen);
            }
            case P9.Tlopen:
            {
                Fid f = GetFid(r.U32());
                Fresh(f);
                uint flags = r.U32();
                bool write = (flags & P9.OAccMode) != 0;
                P9Attr a = await _fs.GetAttr(f.Path).ConfigureAwait(false);
                // A fid is a directory from its walk on, or never: a name that changed between the two was changed on the host.
                if (a.IsDir != (f.Type == FileType.Directory))
                    throw new P9Exception(P9.ESTALE, $"{f.Path}: {(a.IsDir ? "a directory now" : "no longer a directory")}");
                f.Type = a.Type;
                if (a.Type == FileType.File)
                {
                    bool truncate = (flags & P9.OTrunc) != 0;
                    bool read = (flags & P9.OAccMode) != 1, append = (flags & P9.OAppend) != 0;
                    P9File file = await _fs.Open(f.Path, read, write, truncate, append).ConfigureAwait(false);
                    if (!dead())
                    {
                        CloseFile(f);
                        f.File = file;
                    }
                    if (truncate)
                    {
                        a = await _fs.GetAttr(f.Path).ConfigureAwait(false);
                        Export.Changed(MountChangeKind.Truncate, f.Path);
                    }
                }
                f.Dir = null;
                return new P9Writer(P9.Hdr + 17).Qid(a.Qid(f.Path)).U32(0);
            }
            case P9.Tlcreate:
            {
                Fid f = GetDir(r.U32());
                string name = r.Name();
                uint flags = r.U32(), mode = r.U32();
                P9.CheckName(name);
                string path = P9.Join(f.Path, name);
                P9File file;
                MountChangeKind change = MountChangeKind.Create;
                try
                {
                    // A new file is never set-user-ID or set-group-ID: every file shows one owner,
                    // so a user's new file would otherwise be a setuid program of that owner (root,
                    // under a host root). Setting the bits takes a chmod, which the guest kernel
                    // allows the owner only.
                    file = await _fs.Create(path, (int)(mode & 0x3FF), (flags & P9.OAppend) != 0).ConfigureAwait(false);
                }
                catch (P9Exception e) when (e.Errno == P9.EEXIST && (flags & P9.OExcl) == 0)
                {
                    // The guest sends Tlcreate for a name it believes missing; if it exists now (the host made
                    // it meanwhile), open(O_CREAT) without O_EXCL opens it, as on a local file system.
                    P9Attr existing = await _fs.GetAttr(path).ConfigureAwait(false);
                    if (existing.Type != FileType.File) throw new P9Exception(existing.IsDir ? P9.EISDIR : P9.EEXIST);
                    bool truncate = (flags & P9.OTrunc) != 0;
                    file = await _fs.Open(path, (flags & P9.OAccMode) != 1, true, truncate, (flags & P9.OAppend) != 0).ConfigureAwait(false);
                    change = truncate ? MountChangeKind.Truncate : MountChangeKind.Write;
                }
                P9Attr a = await _fs.GetAttr(path).ConfigureAwait(false);
                if (!dead())
                {
                    CloseFile(f);
                    f.File = file;
                    f.Path = path;
                    f.Type = FileType.File;
                    f.Dir = null;
                }
                if (change != MountChangeKind.Write) Export.Changed(change, path);
                return new P9Writer(P9.Hdr + 17).Qid(a.Qid(path)).U32(0);
            }
            case P9.Tmkdir:
            case P9.Tsymlink:
            {
                Fid f = GetDir(r.U32());
                string name = r.Name();
                P9.CheckName(name);
                string path = P9.Join(f.Path, name);
                if (type == P9.Tmkdir)
                {
                    await _fs.Mkdir(path, (int)(r.U32() & 0x3FF)).ConfigureAwait(false);
                    Export.Changed(MountChangeKind.Mkdir, path);
                }
                else
                {
                    string target = r.Name();
                    await _fs.Symlink(path, target).ConfigureAwait(false);
                    Export.Changed(MountChangeKind.Symlink, path, target);
                }
                P9Attr a = await _fs.GetAttr(path).ConfigureAwait(false);
                return new P9Writer(P9.Hdr + 13).Qid(a.Qid(path));
            }
            case P9.Tlink:
            {
                // Tlink dfid fid name: a new name in the directory dfid for the file fid.
                GetDir(r.U32());
                Fid f = GetFid(r.U32());
                P9.CheckName(r.Name());
                Fresh(f);
                // Regular files only, and an IFileSystem has no hard links: EPERM, fs.ts's answer without link().
                throw new P9Exception(P9.EPERM, f.Type == FileType.File ? "the file system has no hard links" : $"a hard link to a {f.Type}");
            }
            case P9.Tmknod:
                throw new P9Exception(P9.EOPNOTSUPP);
            case P9.Tunlinkat:
            {
                Fid f = GetDir(r.U32());
                string name = r.Name();
                uint flags = r.U32();
                P9.CheckName(name);
                await RemoveAsync(P9.Join(f.Path, name), (flags & P9.AtRemoveDir) != 0).ConfigureAwait(false);
                return new P9Writer(P9.Hdr);
            }
            case P9.Trenameat:
            case P9.Trename:
            {
                string from, to;
                if (type == P9.Trenameat)
                {
                    Fid od = GetDir(r.U32());
                    string oname = r.Name();
                    Fid nd = GetDir(r.U32());
                    string nname = r.Name();
                    P9.CheckName(oname);
                    P9.CheckName(nname);
                    from = P9.Join(od.Path, oname);
                    to = P9.Join(nd.Path, nname);
                }
                else
                {
                    Fid f = GetFid(r.U32());
                    Fid d = GetDir(r.U32());
                    string name = r.Name();
                    P9.CheckName(name);
                    Fresh(f);
                    from = f.Path;
                    to = P9.Join(d.Path, name);
                }
                if (from == "/" || (P9.Under(to, from) && to != from)) throw new P9Exception(from == "/" ? P9.EBUSY : P9.EINVAL);
                if (from != to)
                {
                    await _fs.Rename(from, to).ConfigureAwait(false);
                    Orphan(to);
                    Invalidate(to);
                    Renamed(from, to);
                    Export.Changed(MountChangeKind.Rename, from, to);
                }
                return new P9Writer(P9.Hdr);
            }
            case P9.Treadlink:
            {
                Fid f = GetFid(r.U32());
                Fresh(f);
                return new P9Writer().Str(await _fs.ReadLink(f.Path).ConfigureAwait(false));
            }
            case P9.Tgetattr:
            {
                Fid f = GetFid(r.U32());
                P9Attr a;
                if (f.File is { } file) a = await _fs.GetAttr(file).ConfigureAwait(false);
                else
                {
                    Fresh(f);
                    a = await _fs.GetAttr(f.Path).ConfigureAwait(false);
                }
                uint fmt = a.Type switch
                {
                    FileType.Directory => P9.SIfDir,
                    FileType.Symlink => P9.SIfLnk,
                    _ => P9.SIfReg,
                };
                long size = a.Size;
                var w = new P9Writer(P9.Hdr + 153).U64(P9.StatsBasic).Qid(a.Qid(f.Path)).U32(fmt | ((uint)a.Mode & 0xFFF))
                    .U32(Export.OwnerOf(f.Path)).U32(Export.OwnerOf(f.Path)).U64((ulong)(a.IsDir ? Math.Max(2, a.NLink) : a.NLink)).U64(0).U64((ulong)size).U64(4096)
                    .U64((ulong)((size + 511) / 512));
                Time(w, a.ATime);
                Time(w, a.MTime);
                Time(w, a.CTime);
                w.U64(0).U64(0);
                return w.U64(0).U64(0);
            }
            case P9.Tsetattr:
            {
                Fid f = GetFid(r.U32());
                uint valid = r.U32(), mode = r.U32();
                r.U32(); // uid
                r.U32(); // gid
                ulong size = r.U64();
                r.U64(); // atime
                r.U64();
                ulong ms = r.U64(), mn = r.U64();
                // Owners (2, 4) are accepted and ignored, as nodeFs does; an IFileSystem has none. So are access times (16).
                int? newMode = (valid & 1) != 0 ? (int)(mode & 0xFFF) : null;
                long? newSize = (valid & 8) != 0 ? (long)Math.Min(size, long.MaxValue) : null;
                DateTimeOffset? mtime = (valid & 32) == 0 ? null
                    : (valid & 256) != 0 ? DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(ms, 253402300799)).AddTicks((long)(mn / 100))
                    : DateTimeOffset.UtcNow;
                if (newMode is null && newSize is null && mtime is null) return new P9Writer(P9.Hdr);
                string path;
                if (f.File is { } file)
                {
                    if (file.Orphan) throw new P9Exception(P9.ESTALE, $"{file.Path}: unlinked or replaced while open");
                    path = file.Path;
                }
                else
                {
                    Fresh(f);
                    path = f.Path;
                }
                await _fs.SetAttr(path, newMode, newSize, mtime).ConfigureAwait(false);
                Export.Changed(newSize is not null ? MountChangeKind.Truncate : MountChangeKind.SetAttr, path);
                return new P9Writer(P9.Hdr);
            }
            case P9.Treaddir:
            {
                Fid f = GetFid(r.U32());
                ulong offset = r.U64();
                uint count = r.U32();
                if (f.Type != FileType.Directory) throw new P9Exception(P9.ENOTDIR);
                Fresh(f);
                if (offset == 0 || f.Dir is null)
                {
                    IReadOnlyList<DirectoryEntry> list = await _fs.ReadDir(f.Path).ConfigureAwait(false);
                    var dir = new List<DirectoryEntry>(list.Count + 2) { new(".", FileType.Directory), new("..", FileType.Directory) };
                    dir.AddRange(list);
                    f.Dir = dir;
                }
                int max = (int)Math.Min(count, (uint)(_msize - P9.Hdr - 4));
                var w = new P9Writer(Math.Min(max, 65536) + P9.Hdr + 4);
                w.U32(0);
                int start = w.Length;
                for (ulong i = offset; i < (ulong)f.Dir.Count; i++)
                {
                    DirectoryEntry e = f.Dir[(int)i];
                    int len = System.Text.Encoding.UTF8.GetByteCount(e.Name);
                    if (w.Length - start + 24 + len > max) break;
                    string path = e.Name == "." ? f.Path : e.Name == ".." ? P9.Parent(f.Path) : P9.Join(f.Path, e.Name);
                    w.U8(P9.QidType(e.Type)).U32(0).U64(P9.Inode(path));
                    w.U64(i + 1).U8(e.Type switch
                    {
                        FileType.Directory => P9.DtDir,
                        FileType.Symlink => P9.DtLnk,
                        _ => P9.DtReg,
                    });
                    w.Str(e.Name);
                }
                w.PatchU32(P9.Hdr, (uint)(w.Length - start));
                return w;
            }
            case P9.Tread:
            {
                Fid f = GetFid(r.U32());
                ulong offset = r.U64();
                int count = (int)Math.Min(r.U32(), (uint)(_msize - P9.Hdr - 4));
                P9File file = f.File ?? throw new P9Exception(f.Type == FileType.Directory ? P9.EISDIR : P9.EBADF);
                // The reply buffer is the one copy of the data on this side.
                var w = new P9Writer(P9.Hdr + 4 + count);
                w.U32(0);
                int n = offset > long.MaxValue ? 0 : await _fs.Read(file, (long)offset, w.Reserve(count)).ConfigureAwait(false);
                w.Advance(n);
                w.PatchU32(P9.Hdr, (uint)n);
                return w;
            }
            case P9.Twrite:
            {
                Fid f = GetFid(r.U32());
                ulong offset = r.U64();
                uint count = r.U32();
                ReadOnlyMemory<byte> data = r.Bytes((int)count);
                P9File file = f.File is { Write: true } wf ? wf : throw new P9Exception(f.Type == FileType.Directory ? P9.EISDIR : P9.EBADF);
                if (offset > long.MaxValue) throw new P9Exception(P9.EFBIG);
                Interlocked.Add(ref Export.Stats.BytesWritten, count);
                int written = await _fs.Write(file, (long)offset, data).ConfigureAwait(false);
                Export.Changed(MountChangeKind.Write, file.Path);
                return new P9Writer(P9.Hdr + 4).U32((uint)written);
            }
            case P9.Tfsync:
                // Every write reached the backend before it was answered: nothing to do on this side.
                GetFid(r.U32());
                return new P9Writer(P9.Hdr);
            case P9.Tlock:
                // Locks are the guest's own: its kernel checks conflicts before asking.
                GetFid(r.U32());
                return new P9Writer(P9.Hdr + 1).U8(0);
            case P9.Tgetlock:
            {
                GetFid(r.U32());
                r.U8();
                ulong start = r.U64(), length = r.U64();
                uint procId = r.U32();
                string client = r.Str();
                return new P9Writer().U8(2).U64(start).U64(length).U32(procId).Str(client);
            }
            case P9.Txattrwalk:
            case P9.Txattrcreate:
                // No extended attributes (kw9p mounts with noxattr, so the guest rarely asks).
                throw new P9Exception(P9.EOPNOTSUPP);
            default:
                throw new P9Exception(P9.EOPNOTSUPP, $"unknown message type {type}");
        }
    }

    static void Time(P9Writer w, DateTimeOffset t)
    {
        long ticks = t.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        if (ticks < 0) ticks = 0;
        w.U64((ulong)(ticks / TimeSpan.TicksPerSecond)).U64((ulong)(ticks % TimeSpan.TicksPerSecond * 100));
    }
}
