using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Computerwelt.Emulation.Bash;

/// <summary>How much of the host directory a <see cref="RealFileSystem"/> lets a script change.</summary>
public enum RealFileSystemMode
{
    /// <summary>Reads only: every change is refused with <see cref="FileSystemErrorKind.ReadOnly"/>.</summary>
    ReadOnly,

    /// <summary>Reads and writes. The host directory changes: scope the root to what the script may touch.</summary>
    ReadWrite,
}

/// <summary>
/// A directory of the host's real filesystem, as an <see cref="IFileSystem"/> rooted there
/// (upstream <c>fs/realfs.rs</c>, <c>RealFs</c>). The one backend allowed to touch
/// <see cref="System.IO.File"/> and <see cref="System.IO.Directory"/>.
/// </summary>
/// <remarks>
/// <para>
/// Containment. Upstream canonicalizes each resolved host path and checks it still starts
/// with the root. This port never hands the host a path it has not walked: a virtual path is
/// resolved one name at a time, each directory on it is checked with <c>lstat</c> to be a
/// real directory (not a link), and a symbolic link met on the way is resolved here, against
/// this filesystem's own root, the way <see cref="InMemoryFileSystem"/> resolves one. So
/// <c>..</c>, an absolute link target, or a link to outside the root lands inside the root
/// (usually on a name that does not exist), never outside it. The host only ever resolves
/// the last name of a path, and only once this resolution has found it is not a link.
/// </para>
/// <para>
/// Links a script makes are restricted as upstream restricts them: the target must be
/// relative, must not contain <c>..</c>, and must not pass through a link already on the
/// host, because other host programs read the stored text
/// with the host's own resolution — a link made here must not point out of the root for them
/// either. A write, append or copy whose last name is a link is refused, whether the link
/// points out of the root or inside it (upstream issue #1575). A link is moved only where it could
/// have been made: one the host left here that points out of the root stays where it is, or is removed.
/// </para>
/// <para>
/// Checking a path and using it are two steps. So that nothing changes between them, every
/// instance over one host directory shares a lock (<see cref="HostRootLock"/>): a change holds
/// it alone, for the whole operation. Other programs on the host are not bound by it. One that
/// can write to the directory while a script uses it can swap a checked name for a link, so
/// give a script a directory that nothing less trusted than the host itself writes to.
/// </para>
/// <para>
/// Limits. A host directory has no virtual quota to account against, so — as upstream —
/// <see cref="GetUsage"/> reports zeros and the default <see cref="FsLimits"/> bound no
/// totals. The limits given are enforced where a single operation can check them: the size
/// of a file written (<see cref="FsLimits.MaxFileBytes"/>), the depth of a path created
/// (<see cref="FsLimits.MaxDepth"/>), the length of a name, and the links followed while
/// resolving one path.
/// </para>
/// <para>
/// Upstream routes host I/O through Tokio's blocking pool so a current-thread runtime is not
/// stalled; this port performs it on the calling thread and returns completed tasks.
/// </para>
/// </remarks>
public sealed class RealFileSystem : IRandomAccessFileSystem
{
    /// <summary>Limits that bound only what a host directory can be asked about: names, links and depth as Linux has them.</summary>
    public static FsLimits Unlimited { get; } = new()
    {
        MaxTotalBytes = long.MaxValue,
        MaxFileBytes = long.MaxValue,
        MaxFiles = int.MaxValue,
        MaxDirectories = int.MaxValue,
        MaxDepth = 4096,
    };

    private static long _tempSequence;

    private readonly ReaderWriterLockSlim _lock;

    /// <summary>
    /// Roots a filesystem at the host directory <paramref name="root"/>, which must exist.
    /// </summary>
    public RealFileSystem(string root, RealFileSystemMode mode = RealFileSystemMode.ReadOnly, FsLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);

        // The host path the host gave: host semantics are right here, and only here.
        var full = System.IO.Path.GetFullPath(root);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"realfs root is not a directory: {full}");
        }

        Root = full;
        _lock = HostRootLock.For(full);
        Mode = mode;
        Limits = limits ?? Unlimited;
    }

    /// <summary>Called once a path has been resolved and before the host is asked to use it: how a test holds an operation there.</summary>
    internal Action? Resolved { get; set; }

    /// <summary>The host directory this filesystem is rooted at.</summary>
    public string Root { get; }

    /// <summary>Whether a script may change the host directory.</summary>
    public RealFileSystemMode Mode { get; }

    /// <inheritdoc />
    public FsLimits Limits { get; }

    /// <inheritdoc />
    public string BackendKind => "realfs";

    /// <inheritdoc />
    public FsUsage GetUsage() => default;

    /// <inheritdoc />
    public ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Run(path, () =>
        {
            var host = ResolveExisting(path, followLeaf: true, out var kind);
            if (kind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(path);
            }

            return ReadCapped(path, host);
        });
    }

    /// <inheritdoc />
    public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            CheckFileSize(content.Length);
            var host = ResolveForWrite(path, out var kind);
            if (kind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(path);
            }

            WriteAtomically(host, content.Span, kind == Kind.File);
        });
    }

    /// <inheritdoc />
    public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            var host = ResolveForWrite(path, out var kind);
            if (kind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(path);
            }

            if (kind == Kind.File)
            {
                EnsureRegular(path, host);
            }
            else
            {
                // Before the open, which makes the file.
                CheckFileSize(content.Length);
            }

            using var stream = new FileStream(host, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            CheckFileSize(stream.Length + content.Length);
            stream.Write(content.Span);
        });
    }

    /// <inheritdoc />
    public ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            var abs = Absolute(path);
            if (abs.IsRoot)
            {
                if (!recursive)
                {
                    throw FsErrors.AlreadyExists(path);
                }

                return;
            }

            if (!recursive)
            {
                var host = ResolveForCreate(abs, followLeaf: false, out var kind);
                if (kind != Kind.Missing)
                {
                    throw FsErrors.AlreadyExists(path);
                }

                Directory.CreateDirectory(host);
                return;
            }

            // mkdir -p: each missing prefix in turn, each one resolved (and so contained) afresh.
            var segments = abs.Segments;
            var prefix = VPath.Root;
            for (var i = 0; i < segments.Length; i++)
            {
                prefix = prefix.Join(segments[i]);
                var host = ResolveForCreate(prefix, followLeaf: true, out var kind);
                if (kind == Kind.Missing)
                {
                    Directory.CreateDirectory(host);
                }
                else if (kind != Kind.Directory)
                {
                    throw FsErrors.NotADirectory(path);
                }
            }
        });
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            if (Absolute(path).IsRoot)
            {
                throw FsErrors.PermissionDenied(path);
            }

            // Upstream issue #1578: the last name is not followed, so removing a link removes
            // the link and never the tree it points at.
            var host = ResolveExisting(path, followLeaf: false, out var kind);
            if (kind != Kind.Directory)
            {
                File.Delete(host);
                return;
            }

            if (!recursive && Directory.EnumerateFileSystemEntries(host).Any())
            {
                throw FsErrors.DirectoryNotEmpty(path);
            }

            // A recursive delete removes links it meets, not their targets.
            Directory.Delete(host, recursive);
        });
    }

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Run(path, () => Metadata(ResolveExisting(path, followLeaf: true, out var kind), kind));
    }

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Run(path, () => Metadata(ResolveExisting(path, followLeaf: false, out var kind), kind));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Run<IReadOnlyList<DirectoryEntry>>(path, () =>
        {
            var host = ResolveExisting(path, followLeaf: true, out var kind);
            if (kind != Kind.Directory)
            {
                throw FsErrors.NotADirectory(path);
            }

            var entries = new List<DirectoryEntry>();
            foreach (var info in new DirectoryInfo(host).EnumerateFileSystemInfos())
            {
                entries.Add(new DirectoryEntry(info.Name, KindOf(info) switch
                {
                    Kind.Directory => FileType.Directory,
                    Kind.Symlink => FileType.Symlink,
                    _ => FileType.File,
                }));
            }

            // Sorted for deterministic output, as upstream sorts.
            entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return entries;
        });
    }

    /// <inheritdoc />
    public ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _lock.EnterReadLock();
        try
        {
            Resolve(Absolute(path), followLeaf: true, out var kind);
            return ValueTask.FromResult(kind != Kind.Missing);
        }
        catch (FileSystemException)
        {
            return ValueTask.FromResult(false);
        }
        catch (IOException)
        {
            return ValueTask.FromResult(false);
        }
        catch (UnauthorizedAccessException)
        {
            return ValueTask.FromResult(false);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <inheritdoc />
    public ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(from, () =>
        {
            CheckWritable(from);
            var fromAbs = Absolute(from);
            var toAbs = Absolute(to);
            if (fromAbs.IsRoot || toAbs.IsRoot)
            {
                throw FsErrors.PermissionDenied(fromAbs.IsRoot ? from : to);
            }

            var src = Resolve(fromAbs, followLeaf: false, out var srcKind, out var srcDepth);
            if (srcKind == Kind.Missing)
            {
                throw FsErrors.NotFound(from);
            }

            var dst = Resolve(toAbs, followLeaf: false, out var dstKind, out var dstDepth);
            if (string.Equals(src, dst, StringComparison.Ordinal))
            {
                return;
            }

            // Asked of the host paths, which no link is left in, rather than of the ones given.
            if (srcKind == Kind.Directory
                && dst.StartsWith(src + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                throw FsErrors.InvalidArgument(to, "Invalid argument");
            }

            CheckDepth(toAbs, Math.Max(toAbs.Segments.Length, dstDepth));
            if (srcKind == Kind.Directory && dstDepth > srcDepth)
            {
                CheckMovedDepth(toAbs, src, dstDepth);
            }

            if (srcKind == Kind.Symlink)
            {
                // Moved, a link must be one that could have been made where it goes: the host may
                // have left links here that point out of the root, and moving one would put it
                // where another program, or an operation already past its checks, follows it.
                CheckLinkTarget(to, new FileInfo(src).LinkTarget ?? string.Empty, dst);
            }

            if (srcKind == Kind.Directory)
            {
                if (dstKind == Kind.Directory)
                {
                    if (Directory.EnumerateFileSystemEntries(dst).Any())
                    {
                        throw FsErrors.DirectoryNotEmpty(to);
                    }

                    Directory.Delete(dst);
                }
                else if (dstKind != Kind.Missing)
                {
                    throw FsErrors.NotADirectory(to);
                }

                Directory.Move(src, dst);
                return;
            }

            if (dstKind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(to);
            }

            File.Move(src, dst, overwrite: true);
        });
    }

    /// <inheritdoc />
    public ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(from, () =>
        {
            CheckWritable(to);
            var src = ResolveExisting(from, followLeaf: true, out var srcKind);
            if (srcKind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(from);
            }

            var dst = ResolveForWrite(to, out var dstKind);
            if (dstKind == Kind.Directory)
            {
                throw FsErrors.IsADirectory(to);
            }

            var temp = TemporarySibling(dst);
            try
            {
                CopyCapped(from, src, temp, cancellationToken);
                File.Move(temp, dst, overwrite: true);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        });
    }

    /// <inheritdoc />
    public ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(target);
        return Change(link, () =>
        {
            CheckWritable(link);

            CheckLinkText(link, target);

            var host = ResolveForCreate(link, followLeaf: false, out var kind);
            if (kind != Kind.Missing)
            {
                throw FsErrors.AlreadyExists(link);
            }

            CheckLinkTarget(link, target, host);
            File.CreateSymbolicLink(host, target);
        });
    }

    /// <summary>Refuses a target whose text alone leads out of the link's own directory.</summary>
    private static void CheckLinkText(VPath link, string target)
    {
        // THREAT[TM-ESC-003] upstream: the host resolves a stored target with its own rules
        // whenever another program follows the link, so only a target that stays below the
        // link's own directory is safe to store: no absolute target, no `..`.
        if (target.Length == 0 || target[0] == '/' || target.Contains('\0', StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && (target.Contains('\\', StringComparison.Ordinal) || target.Contains(':', StringComparison.Ordinal))))
        {
            throw new FileSystemException(FileSystemErrorKind.PermissionDenied,
                $"{link}: symlink with absolute or drive-relative target not allowed in RealFs (sandbox security)");
        }

        foreach (var part in target.Split('/'))
        {
            if (part == "..")
            {
                throw new FileSystemException(FileSystemErrorKind.PermissionDenied,
                    $"{link}: symlink target with parent components not allowed in RealFs (sandbox security)");
            }
        }
    }

    /// <summary>Refuses a target that a link at <paramref name="host"/> must not hold: by its text, or for a link it runs through.</summary>
    private void CheckLinkTarget(VPath link, string target, string host)
    {
        CheckLinkText(link, target);

        // A target through a link that exists on the host (one this filesystem did not make)
        // would be resolved by the host's other programs through that link: refused.
        var walk = System.IO.Path.GetDirectoryName(host) ?? Root;
        foreach (var part in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            walk = System.IO.Path.Join(walk, part);
            var partKind = LStat(walk);
            if (partKind == Kind.Symlink)
            {
                throw new FileSystemException(FileSystemErrorKind.PermissionDenied,
                    $"{link}: symlink target escapes realfs root (sandbox security)");
            }

            if (partKind != Kind.Directory)
            {
                break;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Run(path, () =>
        {
            var host = ResolveExisting(path, followLeaf: false, out var kind);
            if (kind != Kind.Symlink)
            {
                throw FsErrors.InvalidArgument(path, "Invalid argument");
            }

            return new FileInfo(host).LinkTarget ?? throw FsErrors.InvalidArgument(path, "Invalid argument");
        });
    }

    /// <summary>The permission bits alone: what a copy takes from its source.</summary>
    const int PermissionMask = 0x1FF;

    /// <summary>The mode bits a script may set on a host file: permissions and the sticky bit, never set-user-ID or set-group-ID.</summary>
    const int HostModeMask = 0x3FF;

    /// <inheritdoc />
    public ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            var host = ResolveExisting(path, followLeaf: true, out _);
            if (!OperatingSystem.IsWindows())
            {
                // Never set-user-ID or set-group-ID on the host: a file a script wrote would run as
                // this process's user for anyone on the host who can execute it.
                File.SetUnixFileMode(host, (UnixFileMode)(mode & HostModeMask));
            }
        });
    }

    /// <inheritdoc />
    public ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Change(path, () =>
        {
            CheckWritable(path);
            var host = ResolveExisting(path, followLeaf: true, out var kind);
            if (kind == Kind.Directory)
            {
                Directory.SetLastWriteTimeUtc(host, time.UtcDateTime);
            }
            else
            {
                File.SetLastWriteTimeUtc(host, time.UtcDateTime);
            }
        });
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Run(path, () =>
        {
            using var handle = OpenFile(path, FileAccess.Read);
            return RandomAccess.Read(handle, buffer.Span, offset);
        });
    }

    /// <inheritdoc />
    public ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        return Change(path, () =>
        {
            CheckWritable(path);

            // An offset near long.MaxValue must not wrap the sum past the check.
            CheckFileSize(offset > long.MaxValue - data.Length ? long.MaxValue : offset + data.Length);
            using var handle = OpenFile(path, FileAccess.Write);
            RandomAccess.Write(handle, data.Span, offset);
        });
    }

    /// <inheritdoc />
    public ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return Change(path, () =>
        {
            CheckWritable(path);
            CheckFileSize(length);
            using var handle = OpenFile(path, FileAccess.Write);
            RandomAccess.SetLength(handle, length);
        });
    }

    private SafeFileHandle OpenFile(VPath path, FileAccess access)
    {
        string host;
        Kind kind;
        if (access == FileAccess.Read)
        {
            host = ResolveExisting(path, followLeaf: true, out kind);
        }
        else
        {
            host = ResolveForWrite(path, out kind);
            if (kind == Kind.Missing)
            {
                throw FsErrors.NotFound(path);
            }
        }

        if (kind == Kind.Directory)
        {
            throw FsErrors.IsADirectory(path);
        }

        EnsureRegular(path, host);
        return File.OpenHandle(host, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>
    /// Reads a whole file, refusing one that is not a regular file or is larger than
    /// <see cref="FsLimits.MaxFileBytes"/>.
    /// </summary>
    /// <remarks>
    /// The size is checked as the bytes arrive, not only against what the host reports,
    /// because a file can grow while it is read and some report no size at all — the
    /// sandbox's limit is on what it is handed, whatever the host said beforehand.
    /// </remarks>
    private byte[] ReadCapped(VPath path, string host)
    {
        EnsureRegular(path, host);

        var cap = Math.Min(Limits.MaxFileBytes, Array.MaxLength);

        using var handle = File.OpenHandle(host, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var reported = RandomAccess.GetLength(handle);

        if (reported > cap)
        {
            throw FsErrors.QuotaExceeded($"file exceeds {cap} bytes");
        }

        using var content = new MemoryStream((int)Math.Max(reported, 0));
        var buffer = new byte[64 * 1024];
        long offset = 0;

        while (true)
        {
            var read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0)
            {
                break;
            }

            offset += read;
            if (offset > cap)
            {
                throw FsErrors.QuotaExceeded($"file exceeds {cap} bytes");
            }

            content.Write(buffer, 0, read);
        }

        return content.ToArray();
    }

    /// <summary>
    /// Copies a host file with its permissions and time, held to what <see cref="ReadCapped"/>
    /// holds a read to: a regular file, no larger than the limit however it is reported.
    /// </summary>
    private void CopyCapped(VPath path, string source, string destination, CancellationToken cancellationToken)
    {
        EnsureRegular(path, source);

        using (var from = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            CheckFileSize(RandomAccess.GetLength(from));

            using var to = File.OpenHandle(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            long offset = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(from, buffer, offset);
                if (read == 0)
                {
                    break;
                }

                CheckFileSize(offset + read);
                RandomAccess.Write(to, buffer.AsSpan(0, read), offset);
                offset += read;
            }
        }

        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(destination, File.GetUnixFileMode(source) & (UnixFileMode)PermissionMask);
        }
    }

    /// <summary>
    /// Refuses a host path that is not a regular file — a FIFO, a socket, a device.
    /// </summary>
    /// <remarks>
    /// .NET reports all of those as ordinary files, and opening one is not harmless: a FIFO
    /// blocks the open until a writer appears, which is forever, and a device such as
    /// <c>/dev/zero</c> never ends. A script must not be able to hang or flood the host by
    /// naming one it found under the root, so the type is asked of the host directly.
    /// </remarks>
    private static void EnsureRegular(VPath path, string host)
    {
        if (HostFileType.Of(host) is { } type && type != HostFileType.Regular)
        {
            throw FsErrors.InvalidArgument(path, "not a regular file");
        }
    }

    private enum Kind
    {
        Missing,
        File,
        Directory,
        Symlink,
    }

    private static VPath Absolute(VPath path) => path.IsAbsolute ? path : VPath.Parse("/" + path.Value);

    /// <summary>What a host path is, without following it when it is a link.</summary>
    private static Kind KindOf(FileSystemInfo info)
    {
        var attributes = info.Attributes;
        if ((int)attributes == -1)
        {
            return Kind.Missing;
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null)
        {
            return Kind.Symlink;
        }

        return (attributes & FileAttributes.Directory) != 0 ? Kind.Directory : Kind.File;
    }

    private static Kind LStat(string host) => KindOf(new FileInfo(host));

    private string ResolveExisting(VPath path, bool followLeaf, out Kind kind)
    {
        var host = Resolve(Absolute(path), followLeaf, out kind);
        return kind == Kind.Missing ? throw FsErrors.NotFound(path) : host;
    }

    /// <summary>A path a change will create or replace: its name and depth are checked against the limits.</summary>
    private string ResolveForCreate(VPath path, bool followLeaf, out Kind kind)
    {
        var abs = Absolute(path);
        var host = Resolve(abs, followLeaf, out kind, out var depth);
        if (kind == Kind.Missing)
        {
            // Both as it was written and where it lands: a link on the way hides the levels
            // behind it.
            CheckDepth(abs, Math.Max(abs.Segments.Length, depth));
        }

        return host;
    }

    /// <summary>
    /// A path a write replaces or creates (upstream issue #1575): a last name that is a link —
    /// dangling or not, pointing out of the root or inside it — is refused rather than written
    /// through, so one link cannot redirect a write to another file.
    /// </summary>
    private string ResolveForWrite(VPath path, out Kind kind)
    {
        var host = ResolveForCreate(path, followLeaf: false, out kind);
        if (kind == Kind.Symlink)
        {
            throw new FileSystemException(FileSystemErrorKind.PermissionDenied,
                $"{path}: refusing to create or write through a symlink (sandbox security)");
        }

        return host;
    }

    /// <summary>
    /// The host path of <paramref name="path"/>: every directory on the way checked to be a
    /// real directory under the root, links on the way (and the last one, with
    /// <paramref name="followLeaf"/>) resolved here against the root.
    /// </summary>
    private string Resolve(VPath path, bool followLeaf, out Kind kind) => Resolve(path, followLeaf, out kind, out _);

    /// <summary>As <see cref="Resolve(VPath, bool, out Kind)"/>, and how many names below the root the result lies.</summary>
    private string Resolve(VPath path, bool followLeaf, out Kind kind, out int depth)
    {
        var pending = new List<string>(path.Segments);
        pending.Reverse(); // a stack: the next name is last
        var resolved = new List<string>();
        var host = Root;
        var hops = 0;
        kind = Kind.Directory;

        while (pending.Count > 0)
        {
            var name = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            if (name is "." or "")
            {
                continue;
            }

            if (name == "..")
            {
                // Every name in `resolved` is a real directory, so its parent is the lexical one;
                // the root's parent is the root.
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                host = HostPath(resolved);
                kind = Kind.Directory;
                continue;
            }

            CheckName(path, name);
            var candidate = System.IO.Path.Join(host, name);
            var candidateKind = LStat(candidate);
            var last = pending.Count == 0;

            if (candidateKind == Kind.Symlink && (!last || followLeaf))
            {
                if (++hops > Limits.MaxSymlinkHops)
                {
                    throw FsErrors.TooManySymlinks(path);
                }

                var target = new FileInfo(candidate).LinkTarget ?? string.Empty;
                if (target.StartsWith('/'))
                {
                    resolved.Clear();
                    host = Root;
                }

                var parts = target.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var i = parts.Length - 1; i >= 0; i--)
                {
                    pending.Add(parts[i]);
                }

                kind = Kind.Directory;
                continue;
            }

            if (!last)
            {
                if (candidateKind == Kind.Missing)
                {
                    throw FsErrors.NotFound(path);
                }

                if (candidateKind != Kind.Directory)
                {
                    throw FsErrors.NotADirectory(path);
                }
            }

            resolved.Add(name);
            host = candidate;
            kind = candidateKind;
        }

        depth = resolved.Count;
        Resolved?.Invoke();
        return host;
    }

    private string HostPath(List<string> names)
    {
        var host = Root;
        foreach (var name in names)
        {
            host = System.IO.Path.Join(host, name);
        }

        return host;
    }

    /// <summary>
    /// A name the host would read as more than one name, or as a drive or device, is refused:
    /// it would be a path the walk above did not check.
    /// </summary>
    private void CheckName(VPath path, string name)
    {
        if (name.Contains('\0', StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && (name.Contains('\\', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal)
                || IsReinterpretedByWindows(name))))
        {
            throw FsErrors.InvalidArgument(path, "Invalid argument");
        }

        if (name.Length > Limits.MaxNameLength || Encoding.UTF8.GetByteCount(name) > 255)
        {
            throw FsErrors.NameTooLong(name);
        }
    }

    /// <summary>
    /// Whether Windows reads <paramref name="name"/> as something other than a file of that name: a device
    /// (<c>NUL</c>, <c>com1.txt</c>), or a name whose trailing dots and spaces it drops.
    /// </summary>
    internal static bool IsReinterpretedByWindows(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            return true;
        }

        // A device is one whatever extension follows it.
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();

        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4
                && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && stem[3] is (>= '0' and <= '9') or '\u00b9' or '\u00b2' or '\u00b3');
    }


    private void CheckDepth(VPath abs, long depth)
    {
        if (depth > Limits.MaxDepth)
        {
            throw FsErrors.InvalidArgument(abs, "Directory nesting too deep");
        }
    }

    /// <summary>Refuses moving the directory <paramref name="source"/> to <paramref name="depth"/> when anything in it would pass the limit.</summary>
    private void CheckMovedDepth(VPath to, string source, int depth)
    {
        var pending = new Stack<(string Path, long Depth)>([(source, depth)]);
        while (pending.TryPop(out var next))
        {
            foreach (var info in new DirectoryInfo(next.Path).EnumerateFileSystemInfos())
            {
                CheckDepth(to, next.Depth + 1);
                if (KindOf(info) == Kind.Directory)
                {
                    pending.Push((info.FullName, next.Depth + 1));
                }
            }
        }
    }

    private void CheckFileSize(long size)
    {
        // Sizes are summed by callers from values a script chose; a negative one wrapped.
        if (size < 0)
        {
            throw FsErrors.QuotaExceeded($"file exceeds {Limits.MaxFileBytes} bytes");
        }

        if (size > Limits.MaxFileBytes)
        {
            throw FsErrors.QuotaExceeded($"file exceeds {Limits.MaxFileBytes} bytes");
        }
    }

    private void CheckWritable(VPath path)
    {
        if (Mode == RealFileSystemMode.ReadOnly)
        {
            throw FsErrors.ReadOnly(path);
        }
    }

    private static FileMetadata Metadata(string host, Kind kind)
    {
        FileSystemInfo info = kind == Kind.Directory ? new DirectoryInfo(host) : new FileInfo(host);
        var type = kind switch
        {
            Kind.Directory => FileType.Directory,
            Kind.Symlink => FileType.Symlink,
            _ => FileType.File,
        };
        long size = kind switch
        {
            Kind.Directory => 4096,
            Kind.Symlink => Encoding.UTF8.GetByteCount(info.LinkTarget ?? string.Empty),
            _ => ((FileInfo)info).Length,
        };
        var mode = kind == Kind.Symlink ? 0b111_111_111
            : OperatingSystem.IsWindows() ? ((info.Attributes & FileAttributes.ReadOnly) != 0 ? 0b100_100_100 : 0b110_100_100) | (kind == Kind.Directory ? 0b001_001_001 : 0)
            : (int)info.UnixFileMode & 0xFFF;
        return new FileMetadata
        {
            Type = type,
            Size = size,
            Mode = mode,
            ModifiedAt = info.LastWriteTimeUtc,
            CreatedAt = info.CreationTimeUtc,
            AccessedAt = info.LastAccessTimeUtc,
            LinkCount = kind == Kind.Directory ? 2 : 1,
        };
    }

    /// <summary>
    /// THREAT[TM-FS-014] upstream: a replacing write is staged beside the target and renamed
    /// over it only once complete, so a failure leaves the old content.
    /// </summary>
    private static void WriteAtomically(string host, ReadOnlySpan<byte> content, bool exists)
    {
        UnixFileMode? mode = exists && !OperatingSystem.IsWindows() ? File.GetUnixFileMode(host) : null;
        var temp = TemporarySibling(host);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            if (mode is { } m && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, m & (UnixFileMode)HostModeMask);
            }

            File.Move(temp, host, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static string TemporarySibling(string host)
    {
        var dir = System.IO.Path.GetDirectoryName(host) ?? throw new IOException("path has no parent");
        var sequence = Interlocked.Increment(ref _tempSequence);
        return System.IO.Path.Join(dir, $".computerwelt-tmp-{sequence:x16}-{Random.Shared.NextInt64():x16}");
    }

    private static void TryDelete(string host)
    {
        try
        {
            File.Delete(host);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Runs a change, alone among the operations on this root.</summary>
    private ValueTask Change(VPath path, Action body)
    {
        _lock.EnterWriteLock();
        try
        {
            body();
            return ValueTask.CompletedTask;
        }
        catch (Exception e) when (Translate(path, e) is { } translated)
        {
            return ValueTask.FromException(translated);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>Runs a read, with nothing on this root changing meanwhile.</summary>
    private ValueTask<T> Run<T>(VPath path, Func<T> body)
    {
        _lock.EnterReadLock();
        try
        {
            return ValueTask.FromResult(body());
        }
        catch (Exception e) when (Translate(path, e) is { } translated)
        {
            return ValueTask.FromException<T>(translated);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>A host failure as the filesystem error a script (or a 9p client) understands.</summary>
    /// <remarks>
    /// Never in the host's own words: .NET's messages name the file by its host path, which is
    /// not a script's to know.
    /// </remarks>
    private static FileSystemException? Translate(VPath path, Exception e) => e switch
    {
        FileSystemException fs => fs,
        FileNotFoundException or DirectoryNotFoundException => FsErrors.NotFound(path),
        UnauthorizedAccessException => FsErrors.PermissionDenied(path),
        PathTooLongException => FsErrors.NameTooLong(path.Value),
        IOException io => (io.HResult & 0xFFFF) switch
        {
            // On Unix the runtime puts errno in HResult's low bits.
            17 => FsErrors.AlreadyExists(path),
            20 => FsErrors.NotADirectory(path),
            21 => FsErrors.IsADirectory(path),
            27 => FsErrors.QuotaExceeded("file too large for the host"),
            28 or 122 => FsErrors.QuotaExceeded("the host's disk or quota is full"),
            30 => FsErrors.ReadOnly(path),
            39 => FsErrors.DirectoryNotEmpty(path),
            40 => FsErrors.TooManySymlinks(path),
            _ => new FileSystemException(FileSystemErrorKind.InvalidArgument, $"{path}: Input/output error"),
        },

        // What .NET refuses before asking the host: a length or a time it cannot express.
        ArgumentException or NotSupportedException => FsErrors.InvalidArgument(path, "Invalid argument"),
        _ => null,
    };
}
