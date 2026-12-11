// What a host command sees as its file system (HostCommandContext.FileSystem,
// and the BuiltinContext of a builtin run for the guest) when the guest's root
// is on a host file system (the opt-in; by default it is GuestFileSystem.cs):
// the guest's own namespace as far as it is made of host file systems. No upstream
// counterpart: commands.ts gives a handler the guest's cwd as a string and no
// file system at all.
//
// With a host root (KernelOptions.RootFileSystem, GuestRoot.cs) that is the
// guest's whole file system: the root at "/" and each mount (WithMount) at its
// guest path, read-only where the mount is, so a path, relative to the guest's
// cwd or absolute, names the same file for the command as for the guest, with
// no translation. /dev, /proc, /sys and /run are the kernel's and the guest's
// runtime state, not the host's: the view shows them as the empty directories
// they are in the root file system.
//
// Without one (the root is the initramfs in guest memory) the view would be
// the mounts alone at their guest paths, every other path absent (ENOENT,
// "not on a host file system mounted in the guest"), the directories above a
// mount point read-only and listing only the mount points; commands get the
// guest file system there instead.
//
// Either way it is exactly the file systems the host gave the guest, with the
// same read-only flags: paths are normalized lexically first ("/work/../etc"
// is "/etc"), and each IFileSystem answers within itself (a symbolic link
// inside one resolves inside that IFileSystem). The view notes whether it was
// changed through, so a command that wrote can have the guest's caches dropped
// before its process exits (CommandProcess).
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

internal sealed class GuestMountView : IFileSystem
{
    readonly (VPath Point, IFileSystem Fs)[] _mounts; // longest first
    volatile bool _mutated;

    /// <summary>Whether anything was changed (or tried to be) through this view.</summary>
    public bool Mutated => _mutated;

    /// <summary>Whether it shows any file system at all.</summary>
    public bool IsEmpty => _mounts.Length == 0;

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
        if (write) _mutated = true;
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
        _mutated = true;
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
        _mutated = true;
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
