// The Fs interface of js/core/fs.ts over a Computerwelt IFileSystem: what the
// 9p server asks (getattr, readdir, open, create, mkdir, symlink, readlink,
// remove, rename, setattr, statfs) answered by the virtual filesystem, and
// its errors answered as Linux errnos.
//
// What an IFileSystem has not, and how it is answered:
// - inode numbers: none; qid.path is 9p.ts's hash of the path (as for any
//   backend without them, and for every backend with `inodes: "path"`), so
//   a renamed file is a new inode to the guest, and a snapshot restores onto
//   a copy of the tree (MountSnapshots.cs).
// - owners: none; every file shows uid and gid 1000, and chown is accepted
//   and ignored, as upstream's nodeFs does.
// - hard links (Tlink): EPERM, fs.ts's answer for a backend without link().
// - access times: shown as the backend reports them; a change is ignored.
// - extended attributes, device nodes: EOPNOTSUPP, as 9p.ts answers.
// - an open file is a path, not a node: it follows the guest's renames
//   (the server updates it), but once the guest unlinks or replaces its name
//   it answers ESTALE where upstream's MemoryFs keeps the orphaned node.
using System.Diagnostics.CodeAnalysis;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel.NineP;

/// <summary>A path's attributes, as 9p.ts FsAttr holds them.</summary>
internal readonly record struct P9Attr(FileType Type, int Mode, long Size, DateTimeOffset ATime, DateTimeOffset MTime, DateTimeOffset CTime, int NLink)
{
    public bool IsDir => Type == FileType.Directory;

    public P9Qid Qid(string path) => new(P9.QidType(Type), P9.QidVersion(MTime, Size), P9.Inode(path));

    public static P9Attr From(FileMetadata m) => new(m.Type == FileType.Fifo ? FileType.File : m.Type, m.Mode & 0xFFF, m.Size,
        m.AccessedAt == default ? m.ModifiedAt : m.AccessedAt, m.ModifiedAt, m.ModifiedAt, Math.Max(1, m.LinkCount));
}

/// <summary>An open regular file of the backend: a path the server keeps current across the guest's renames.</summary>
internal sealed class P9File(string path, bool read, bool write, bool append)
{
    public string Path { get; set; } = path;
    public bool Read { get; } = read;
    public bool Write { get; } = write;
    public bool Append { get; } = append;

    /// <summary>The guest unlinked or replaced its name: there is no file to reach by it any more.</summary>
    public bool Orphan { get; set; }

    // Without random access: the content last read, and the attributes it was read at.
    public byte[]? Cache;
    public (DateTimeOffset MTime, long Size) CacheKey;
}

internal sealed class P9Backend(IFileSystem fs, Action<string> log)
{
    readonly IRandomAccessFileSystem? _ra = fs as IRandomAccessFileSystem;

    public IFileSystem FileSystem => fs;

    // --- Errors -----------------------------------------------------------------

    /// <summary>The errno of a backend failure; anything unknown is EIO, and logged (as 9p.ts #failed).</summary>
    public int Errno(string what, Exception e)
    {
        switch (e)
        {
            case P9Exception p:
                return p.Errno;
            case FileSystemException f:
                return f.FsKind switch
                {
                    FileSystemErrorKind.NotFound => P9.ENOENT,
                    FileSystemErrorKind.AlreadyExists => P9.EEXIST,
                    FileSystemErrorKind.IsADirectory => P9.EISDIR,
                    FileSystemErrorKind.NotADirectory => P9.ENOTDIR,
                    FileSystemErrorKind.DirectoryNotEmpty => P9.ENOTEMPTY,
                    FileSystemErrorKind.PermissionDenied => P9.EACCES,
                    FileSystemErrorKind.TooManySymlinks => P9.ELOOP,
                    FileSystemErrorKind.ReadOnly => P9.EROFS,
                    // The backend's limits: one file past MaxFileBytes is EFBIG, the rest (total
                    // bytes, file count) ENOSPC, as Linux reports a full disk or inode table.
                    FileSystemErrorKind.QuotaExceeded => f.Message.Contains("file exceeds", StringComparison.Ordinal) ? P9.EFBIG : P9.ENOSPC,
                    // InMemoryFileSystem reports its name-length and depth limits as invalid
                    // arguments; the guest sees what Linux says of a path too long.
                    FileSystemErrorKind.InvalidArgument when f.Message.Contains("too long", StringComparison.Ordinal)
                        || f.Message.Contains("too deep", StringComparison.Ordinal) => P9.ENAMETOOLONG,
                    _ => P9.EINVAL,
                };
            case OperationCanceledException:
                return P9.EINTR;
            default:
                log($"{what}: {e.GetType().Name}: {e.Message}");
                return P9.EIO;
        }
    }

    // --- Limits checked before a change ---------------------------------------------

    /// <summary>A name the backend's limits refuse, or a path deeper than they allow: ENAMETOOLONG before anything changes.</summary>
    void CheckCreate(string path)
    {
        FsLimits l = fs.Limits;
        int depth = 0;
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            depth++;
            if (part.Length > l.MaxNameLength) throw new P9Exception(P9.ENAMETOOLONG, $"{part}: longer than the file system's {l.MaxNameLength}");
        }
        if (depth > l.MaxDepth) throw new P9Exception(P9.ENAMETOOLONG, $"{path}: deeper than the file system's {l.MaxDepth} levels");
    }

    /// <summary>Where a write ends; an offset near long.MaxValue must not wrap the sum past the check.</summary>
    static long End(long offset, int length) => offset > long.MaxValue - length ? long.MaxValue : offset + length;

    void CheckSize(long size)
    {
        if (size > fs.Limits.MaxFileBytes) throw new P9Exception(P9.EFBIG, $"a file past the file system's {fs.Limits.MaxFileBytes} bytes");
    }

    // --- Fs ---------------------------------------------------------------------

    public async ValueTask<P9Attr> GetAttr(string path) => P9Attr.From(await fs.StatLinkAsync(path).ConfigureAwait(false));

    public async ValueTask<P9Attr?> TryGetAttr(string path)
    {
        try
        {
            return await GetAttr(path).ConfigureAwait(false);
        }
        catch (FileSystemException)
        {
            return null;
        }
    }

    public ValueTask<IReadOnlyList<DirectoryEntry>> ReadDir(string path) => fs.ReadDirectoryAsync(path);

    public async ValueTask<P9File> Open(string path, bool read, bool write, bool truncate, bool append)
    {
        if (truncate)
        {
            if (_ra is not null) await _ra.TruncateAsync(path, 0).ConfigureAwait(false);
            else await fs.WriteFileAsync(path, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
        }
        return new P9File(path, read, write, append);
    }

    /// <summary>Creates a regular file (EEXIST if the name exists) and returns it open for reading and writing.</summary>
    public async ValueTask<P9File> Create(string path, int mode, bool append)
    {
        CheckCreate(path);
        if (await TryGetAttr(path).ConfigureAwait(false) is not null) throw new P9Exception(P9.EEXIST);
        await fs.WriteFileAsync(path, ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
        await fs.ChangeModeAsync(path, mode & 0xFFF).ConfigureAwait(false);
        return new P9File(path, true, true, append);
    }

    public async ValueTask Mkdir(string path, int mode)
    {
        CheckCreate(path);
        await fs.CreateDirectoryAsync(path, false).ConfigureAwait(false);
        await fs.ChangeModeAsync(path, mode & 0xFFF).ConfigureAwait(false);
    }

    public ValueTask Symlink(string path, string target)
    {
        CheckCreate(path);
        return fs.CreateSymlinkAsync(target, path);
    }

    public ValueTask<string> ReadLink(string path) => fs.ReadSymlinkAsync(path);

    /// <summary><paramref name="dir"/>: rmdir (ENOTEMPTY unless empty), else unlink.</summary>
    public async ValueTask Remove(string path, bool dir)
    {
        P9Attr a = await GetAttr(path).ConfigureAwait(false);
        if (dir && !a.IsDir) throw new P9Exception(P9.ENOTDIR);
        if (!dir && a.IsDir) throw new P9Exception(P9.EISDIR);
        await fs.RemoveAsync(path, false).ConfigureAwait(false);
    }

    /// <summary>rename(2): replaces <paramref name="to"/> if it exists (an empty directory, or a non-directory over a non-directory).</summary>
    public async ValueTask Rename(string from, string to)
    {
        CheckCreate(to);
        P9Attr src = await GetAttr(from).ConfigureAwait(false);
        if (await TryGetAttr(to).ConfigureAwait(false) is P9Attr dst)
        {
            if (src.IsDir && !dst.IsDir) throw new P9Exception(P9.ENOTDIR);
            if (!src.IsDir && dst.IsDir) throw new P9Exception(P9.EISDIR);
        }
        await fs.RenameAsync(from, to).ConfigureAwait(false);
    }

    /// <summary>chmod, truncate, utimes by name (or of an open file, which is the same here).</summary>
    public async ValueTask SetAttr(string path, int? mode, long? size, DateTimeOffset? mtime)
    {
        if (size is long n) await Truncate(path, n).ConfigureAwait(false);
        if (mode is int m) await fs.ChangeModeAsync(path, m & 0xFFF).ConfigureAwait(false);
        if (mtime is DateTimeOffset t) await fs.SetModifiedTimeAsync(path, t).ConfigureAwait(false);
    }

    async ValueTask Truncate(string path, long size)
    {
        CheckSize(size);
        if (_ra is not null)
        {
            await _ra.TruncateAsync(path, size).ConfigureAwait(false);
            return;
        }
        byte[] all = await fs.ReadFileAsync(path).ConfigureAwait(false);
        if (all.Length == size) return;
        byte[] cut = new byte[size];
        all.AsSpan(0, (int)Math.Min(all.Length, size)).CopyTo(cut);
        await fs.WriteFileAsync(path, cut).ConfigureAwait(false);
    }

    public (ulong Blocks, ulong BFree, ulong Files, ulong FFree, uint NameLen) StatFs()
    {
        FsLimits l = fs.Limits;
        FsUsage u = fs.GetUsage();
        const long bs = 4096;
        ulong blocks = (ulong)(l.MaxTotalBytes / bs);
        ulong used = (ulong)((u.TotalBytes + bs - 1) / bs);
        ulong files = (ulong)Math.Max(0, l.MaxFiles);
        ulong inUse = (ulong)Math.Max(0, u.FileCount + u.DirectoryCount);
        return (blocks, blocks > used ? blocks - used : 0, files, files > inUse ? files - inUse : 0, (uint)Math.Min(255, l.MaxNameLength));
    }

    // --- An open file -------------------------------------------------------------

    static void Fresh(P9File f)
    {
        if (f.Orphan) throw new P9Exception(P9.ESTALE, $"{f.Path}: unlinked or replaced while open");
    }

    /// <summary>Reads into <paramref name="dst"/> at <paramref name="offset"/>: the count.</summary>
    public async ValueTask<int> Read(P9File f, long offset, Memory<byte> dst)
    {
        Fresh(f);
        if (_ra is not null) return await _ra.ReadAtAsync(f.Path, offset, dst).ConfigureAwait(false);
        // Whole-file backend: read it once per change rather than once per block.
        FileMetadata m = await fs.StatAsync(f.Path).ConfigureAwait(false);
        if (f.Cache is null || f.CacheKey != (m.ModifiedAt, m.Size))
        {
            f.Cache = await fs.ReadFileAsync(f.Path).ConfigureAwait(false);
            f.CacheKey = (m.ModifiedAt, m.Size);
        }
        if (offset >= f.Cache.Length) return 0;
        int n = (int)Math.Min(dst.Length, f.Cache.Length - offset);
        f.Cache.AsSpan((int)offset, n).CopyTo(dst.Span);
        return n;
    }

    /// <summary>Writes <paramref name="data"/> at <paramref name="offset"/> (at the end for a file opened to append).</summary>
    public async ValueTask<int> Write(P9File f, long offset, ReadOnlyMemory<byte> data)
    {
        Fresh(f);
        f.Cache = null;
        if (f.Append || _ra is null)
        {
            FileMetadata m = await fs.StatAsync(f.Path).ConfigureAwait(false);
            if (f.Append) offset = m.Size;
            CheckSize(End(offset, data.Length));
            if (offset == m.Size)
            {
                await fs.AppendFileAsync(f.Path, data).ConfigureAwait(false);
                return data.Length;
            }
        }
        CheckSize(End(offset, data.Length));
        if (_ra is not null)
        {
            await _ra.WriteAtAsync(f.Path, offset, data).ConfigureAwait(false);
            return data.Length;
        }
        byte[] all = await fs.ReadFileAsync(f.Path).ConfigureAwait(false);
        byte[] next = new byte[Math.Max(all.Length, offset + data.Length)];
        all.CopyTo(next, 0);
        data.Span.CopyTo(next.AsSpan((int)offset));
        await fs.WriteFileAsync(f.Path, next).ConfigureAwait(false);
        return data.Length;
    }

    public async ValueTask<P9Attr> GetAttr(P9File f)
    {
        Fresh(f);
        return P9Attr.From(await fs.StatAsync(f.Path).ConfigureAwait(false));
    }

    [SuppressMessage("Performance", "CA1822", Justification = "an instance operation of the backend, as the others")]
    public void Close(P9File f) => f.Cache = null;
}
