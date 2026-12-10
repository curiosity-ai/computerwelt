// What a host command sees as its file system (HostCommandContext.FileSystem,
// and the BuiltinContext of a builtin run for the guest): the host file
// systems the guest has mounted from this host, each at its guest path. No
// upstream counterpart: commands.ts gives a handler the guest's cwd as a
// string and no file system at all.
//
// The view is the guest's namespace restricted to the mounts, so a path means
// the same on both sides: a guest process in /work/src that runs `tool a.txt`
// or `tool /work/src/a.txt` gives the builtin /work/src/a.txt either way, which
// the view answers from the IFileSystem mounted at /work, at /src/a.txt. Paths
// are normalized lexically first ("/work/../etc" is "/etc"), and a path under
// no mount is absent (ENOENT), as is everything of the guest's own: a builtin
// reaches exactly the file systems the host already gave the guest, with the
// same read-only flag, and each of those answers within itself (a symbolic
// link inside a mount resolves inside that IFileSystem, never in the guest).
// The ancestors of mount points ("/" for /work) are read-only, empty but for
// the mount points below them.
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

internal sealed class GuestMountView : IFileSystem
{
    readonly (VPath Point, IFileSystem Fs)[] _mounts; // longest first

    GuestMountView((VPath, IFileSystem)[] mounts)
    {
        Array.Sort(mounts, static (a, b) => b.Item1.Value.Length.CompareTo(a.Item1.Value.Length));
        _mounts = mounts;
    }

    /// <summary>The kernel's mounts as they stand now.</summary>
    public static GuestMountView Of(Kernel kernel)
    {
        var list = new List<(VPath, IFileSystem)>();
        foreach ((string path, Mount m) in kernel.Mounts)
        {
            if (!m.IsMounted) continue;
            list.Add((VPath.Parse(path), m.ReadOnly ? new ReadOnlyFileSystem(m.FileSystem) : m.FileSystem));
        }
        return new GuestMountView([.. list]);
    }

    /// <summary>The guest paths of the mounts in view.</summary>
    public IEnumerable<VPath> MountPoints
    {
        get
        {
            foreach ((VPath p, _) in _mounts) yield return p;
        }
    }

    enum Where { Mounted, Above, Outside }

    static VPath Norm(VPath path) => VPath.Parse(path.IsAbsolute ? path.Value : "/" + path.Value);

    Where Find(VPath path, out VPath norm, out IFileSystem? fs, out VPath inner, out VPath point)
    {
        norm = Norm(path);
        foreach ((VPath p, IFileSystem f) in _mounts)
        {
            if (!norm.IsUnder(p)) continue;
            fs = f;
            point = p;
            VPath rel = norm.RelativeTo(p)!.Value;
            inner = rel.Value == "." ? VPath.Root : VPath.Parse("/" + rel.Value);
            return Where.Mounted;
        }
        fs = null;
        inner = point = default;
        foreach ((VPath p, _) in _mounts)
            if (p.IsUnder(norm)) return Where.Above;
        return Where.Outside;
    }

    static FileSystemException NotShared(VPath path) =>
        new(FileSystemErrorKind.NotFound, $"{path}: No such file or directory (not on a host file system mounted in the guest)");

    /// <summary>A mapped path, or the error for one that is not (a directory above a mount, or outside them all).</summary>
    (IFileSystem Fs, VPath Inner) Map(VPath path, bool write)
    {
        switch (Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _))
        {
            case Where.Mounted:
                return (fs!, inner);
            case Where.Above:
                throw write ? FsErrors.ReadOnly(norm) : FsErrors.IsADirectory(norm);
            default:
                throw NotShared(norm);
        }
    }

    /// <summary>A path that must not be a mount point itself (removing or renaming one).</summary>
    (IFileSystem Fs, VPath Inner) MapBelowPoint(VPath path)
    {
        Where w = Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _);
        if (w == Where.Mounted && !inner.IsRoot) return (fs!, inner);
        if (w == Where.Outside) throw NotShared(norm);
        throw new FileSystemException(FileSystemErrorKind.PermissionDenied, $"{norm}: Device or resource busy");
    }

    static readonly FileMetadata AboveDir = new() { Type = FileType.Directory, Mode = 0b101_101_101 };

    /// <summary>The names of mount points directly below <paramref name="dir"/>.</summary>
    List<string> ChildPoints(VPath dir)
    {
        var names = new List<string>();
        foreach ((VPath p, _) in _mounts)
        {
            if (p == dir || !p.IsUnder(dir)) continue;
            string rel = p.RelativeTo(dir)!.Value.Value;
            int slash = rel.IndexOf('/', StringComparison.Ordinal);
            string first = slash < 0 ? rel : rel[..slash];
            if (!names.Contains(first)) names.Add(first);
        }
        return names;
    }

    public ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, false);
        return fs.ReadFileAsync(p, cancellationToken);
    }

    public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, true);
        return fs.WriteFileAsync(p, content, cancellationToken);
    }

    public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, true);
        return fs.AppendFileAsync(p, content, cancellationToken);
    }

    public ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        Where w = Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _);
        if (w == Where.Mounted) return inner.IsRoot ? (recursive ? ValueTask.CompletedTask : throw FsErrors.AlreadyExists(norm)) : fs!.CreateDirectoryAsync(inner, recursive, cancellationToken);
        if (w == Where.Above) return recursive ? ValueTask.CompletedTask : throw FsErrors.AlreadyExists(norm);
        throw NotShared(norm);
    }

    public ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = MapBelowPoint(path);
        return fs.RemoveAsync(p, recursive, cancellationToken);
    }

    public ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default)
    {
        Where w = Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _);
        return w switch
        {
            Where.Mounted => fs!.StatAsync(inner, cancellationToken),
            Where.Above => ValueTask.FromResult(AboveDir),
            _ => throw NotShared(norm),
        };
    }

    public ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        Where w = Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _);
        return w switch
        {
            Where.Mounted => fs!.StatLinkAsync(inner, cancellationToken),
            Where.Above => ValueTask.FromResult(AboveDir),
            _ => throw NotShared(norm),
        };
    }

    public async ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default)
    {
        Where w = Find(path, out VPath norm, out IFileSystem? fs, out VPath inner, out _);
        if (w == Where.Outside) throw NotShared(norm);
        var list = new List<DirectoryEntry>();
        if (w == Where.Mounted) list.AddRange(await fs!.ReadDirectoryAsync(inner, cancellationToken).ConfigureAwait(false));
        foreach (string name in ChildPoints(norm))
        {
            int i = list.FindIndex(e => e.Name == name);
            if (i >= 0) list[i] = new DirectoryEntry(name, FileType.Directory);
            else list.Add(new DirectoryEntry(name, FileType.Directory));
        }
        return list;
    }

    public ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default)
    {
        Where w = Find(path, out _, out IFileSystem? fs, out VPath inner, out _);
        return w switch
        {
            Where.Mounted => fs!.ExistsAsync(inner, cancellationToken),
            Where.Above => ValueTask.FromResult(true),
            _ => ValueTask.FromResult(false),
        };
    }

    /// <summary>Both paths in one mount; across two it is EXDEV, as rename(2) answers.</summary>
    (IFileSystem Fs, VPath From, VPath To) Pair(VPath from, VPath to, bool moveFrom)
    {
        (IFileSystem f1, VPath p1) = moveFrom ? MapBelowPoint(from) : Map(from, false);
        (IFileSystem f2, VPath p2) = MapBelowPoint(to);
        if (!ReferenceEquals(f1, f2))
            throw new FileSystemException(FileSystemErrorKind.InvalidArgument, $"{Norm(to)}: Invalid cross-device link");
        return (f1, p1, p2);
    }

    public ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath a, VPath b) = Pair(from, to, true);
        return fs.RenameAsync(a, b, cancellationToken);
    }

    public async ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        (IFileSystem f1, VPath p1) = Map(from, false);
        (IFileSystem f2, VPath p2) = Map(to, true);
        if (ReferenceEquals(f1, f2)) await f1.CopyAsync(p1, p2, cancellationToken).ConfigureAwait(false);
        else await f2.WriteFileAsync(p2, await f1.ReadFileAsync(p1, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(link, true);
        return fs.CreateSymlinkAsync(target, p, cancellationToken);
    }

    public ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, false);
        return fs.ReadSymlinkAsync(p, cancellationToken);
    }

    public ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, true);
        return fs.ChangeModeAsync(p, mode, cancellationToken);
    }

    public ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default)
    {
        (IFileSystem fs, VPath p) = Map(path, true);
        return fs.SetModifiedTimeAsync(p, time, cancellationToken);
    }

    public FsUsage GetUsage()
    {
        long bytes = 0;
        int files = 0, dirs = 0;
        foreach ((_, IFileSystem fs) in _mounts)
        {
            FsUsage u = fs.GetUsage();
            bytes += u.TotalBytes;
            files += u.FileCount;
            dirs += u.DirectoryCount;
        }
        return new FsUsage(bytes, files, dirs);
    }

    public FsLimits Limits => _mounts.Length == 1 ? _mounts[0].Fs.Limits : FsLimits.Default;

    public string BackendKind => "guest-mounts";
}
