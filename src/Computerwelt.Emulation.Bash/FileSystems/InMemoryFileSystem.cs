using System.Diagnostics.CodeAnalysis;

namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The default backend: a complete POSIX-shaped tree held in memory.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here touches the host. That is the point — a fresh instance is a fresh, empty
/// world, which is what makes multi-tenant isolation trivially true and makes every test
/// hermetic.
/// </para>
/// <para>
/// The tree is a node graph rather than a flat path→bytes dictionary, because symlinks,
/// rename-a-directory and quota accounting all need real parent/child structure. A single
/// lock guards the whole tree: contention is irrelevant at sandbox scale, and coarse
/// locking removes a large class of ordering bugs.
/// </para>
/// </remarks>
public sealed class InMemoryFileSystem : IRandomAccessFileSystem
{
    private readonly Lock _gate = new();
    private readonly DirectoryNode _root;
    private readonly TimeProvider _time;
    private long _totalBytes;
    private int _fileCount;
    private int _directoryCount = 1;

    /// <summary>Creates an empty filesystem containing only <c>/</c>.</summary>
    public InMemoryFileSystem(FsLimits? limits = null, TimeProvider? timeProvider = null)
    {
        Limits = limits ?? FsLimits.Default;
        _time = timeProvider ?? TimeProvider.System;
        _root = new DirectoryNode(_time.GetUtcNow(), parent: null);

        // Every sandbox has somewhere to put a temporary file. A shell without one turns the
        // most ordinary line a script can contain — a redirect into /tmp — into "No such file
        // or directory", and nothing in the sandbox explains why. 1777 is what /tmp carries on
        // a real system: writable by anyone, with the sticky bit.
        // Made here rather than through a create, so that no limit a host chose refuses it.
        _root.Children[TempDirectory.FileName] =
            new DirectoryNode(_time.GetUtcNow(), _root) { Mode = (0b111_111_111 | StickyBit) & 0xFFF };
        _directoryCount++;
    }

    /// <summary>Where <c>TMPDIR</c> points, and the one directory a fresh filesystem has.</summary>
    public static readonly VPath TempDirectory = VPath.Parse("/tmp");

    /// <summary>The longest target a link may hold: Linux's <c>PATH_MAX</c>.</summary>
    private const int MaxLinkTargetBytes = 4096;

    /// <summary>The sticky bit, as `ls` reports it on /tmp.</summary>
    private const int StickyBit = 1 << 9;

    /// <inheritdoc />
    public FsLimits Limits { get; }

    /// <inheritdoc />
    public string BackendKind => "memory";

    /// <inheritdoc />
    public FsUsage GetUsage()
    {
        lock (_gate)
        {
            return new FsUsage(_totalBytes, _fileCount, _directoryCount);
        }
    }

    /// <summary>The bytes of memory the files' contents hold, room to grow included: what the quota is meant to bound.</summary>
    internal long RetainedBytes
    {
        get
        {
            lock (_gate)
            {
                long total = 0;
                var pending = new Stack<DirectoryNode>([_root]);

                while (pending.TryPop(out var directory))
                {
                    foreach (var child in directory.Children.Values)
                    {
                        if (child is DirectoryNode below)
                        {
                            pending.Push(below);
                        }
                        else if (child is FileNode file)
                        {
                            total += file.Capacity;
                        }
                    }
                }

                return total;
            }
        }
    }

    /// <summary>
    /// Seeds the tree from a path→content map, creating parents as needed. Convenience for
    /// tests and for hosts that want a starting world.
    /// </summary>
    public void Seed(IEnumerable<KeyValuePair<string, string>> files)
    {
        foreach (var (path, content) in files)
        {
            var vpath = VPath.Parse(path);
            if (vpath.Parent is { } parent)
            {
                CreateDirectoryCore(parent, recursive: true);
            }

            WriteFileCore(vpath, System.Text.Encoding.UTF8.GetBytes(content), append: false);
        }
    }

    /// <inheritdoc />
    public ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var node = ResolveExisting(path);
            return node switch
            {
                FileNode file => ValueTask.FromResult(file.ReadAll()),
                DirectoryNode => throw FsErrors.IsADirectory(path),
                _ => throw FsErrors.InvalidArgument(path, "Invalid argument"),
            };
        }
    }

    /// <inheritdoc />
    public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteFileCore(path, content.ToArray(), append: false);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Writes a file whose bytes stay in <paramref name="content"/> (<see cref="ExternalFileContent"/>), creating or
    /// replacing it as <see cref="WriteFileAsync"/> does and counting its length against the same limits.
    /// </summary>
    public ValueTask WriteExternalFileAsync(VPath path, ExternalFileContent content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            WriteExternalLocked(path, content, mode: null);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WriteFileCore(path, content.ToArray(), append: true);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CreateDirectoryCore(path, recursive);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (path.IsRoot)
            {
                throw FsErrors.PermissionDenied(path);
            }

            var (parent, name) = ResolveParent(path);
            if (!parent.Children.TryGetValue(name, out var node))
            {
                throw FsErrors.NotFound(path);
            }

            if (node is DirectoryNode dir && dir.Children.Count > 0 && !recursive)
            {
                throw FsErrors.DirectoryNotEmpty(path);
            }

            ReleaseAccounting(node);
            parent.Children.Remove(name);
            parent.Touch(_time.GetUtcNow());
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(ResolveExisting(path).ToMetadata());
        }
    }

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (path.IsRoot)
            {
                return ValueTask.FromResult(_root.ToMetadata());
            }

            var (parent, name) = ResolveParent(path);
            if (!parent.Children.TryGetValue(name, out var node))
            {
                throw FsErrors.NotFound(path);
            }

            return ValueTask.FromResult(node.ToMetadata());
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (ResolveExisting(path) is not DirectoryNode dir)
            {
                throw FsErrors.NotADirectory(path);
            }

            var entries = new List<DirectoryEntry>(dir.Children.Count);
            foreach (var (name, node) in dir.Children)
            {
                entries.Add(new DirectoryEntry(name, node.Type));
            }

            entries.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
            return ValueTask.FromResult<IReadOnlyList<DirectoryEntry>>(entries);
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            try
            {
                return ValueTask.FromResult(TryResolve(path, followFinalLink: true, out _));
            }
            catch (FileSystemException)
            {
                // A dangling link or a loop along the way: nothing there, as `test -e` says.
                return ValueTask.FromResult(false);
            }
        }
    }

    /// <inheritdoc />
    public ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var (fromParent, fromName) = ResolveParent(from);
            if (!fromParent.Children.TryGetValue(fromName, out var node))
            {
                throw FsErrors.NotFound(from);
            }

            var (toParent, toName) = ResolveParent(to);

            // Moving a directory into itself would detach the subtree from the root and
            // leak it, so reject it the way rename(2) does with EINVAL. Asked of the nodes and
            // not of the paths, which a link along the way makes look unrelated.
            if (node is DirectoryNode moved && moved.Contains(toParent))
            {
                throw FsErrors.InvalidArgument(to, "Invalid argument");
            }

            toParent.Children.TryGetValue(toName, out var existing);

            // One file by two names (`mv f f`, or by way of a linked directory): nothing to do,
            // as rename(2) does nothing. Replacing it would release what is still stored.
            if (ReferenceEquals(existing, node))
            {
                return ValueTask.CompletedTask;
            }

            if (existing is DirectoryNode { Children.Count: > 0 })
            {
                throw FsErrors.DirectoryNotEmpty(to);
            }

            EnsureNameLength(toName);
            EnsureDepth(to);
            EnsureMovedDepth(to, node, fromParent, toParent);

            if (existing is not null)
            {
                ReleaseAccounting(existing);
            }

            fromParent.Children.Remove(fromName);
            toParent.Children[toName] = node;
            if (node is DirectoryNode directory)
            {
                directory.Parent = toParent;
            }

            var now = _time.GetUtcNow();
            fromParent.Touch(now);
            toParent.Touch(now);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (ResolveExisting(from) is not FileNode source)
            {
                throw FsErrors.IsADirectory(from);
            }

            if (source.External is { } external)
            {
                WriteExternalLocked(to, external, source.Mode);
            }
            else
            {
                WriteFileLocked(to, source.Content.ToArray(), append: false, mode: source.Mode);
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var (parent, name) = ResolveParent(link);
            if (parent.Children.ContainsKey(name))
            {
                throw FsErrors.AlreadyExists(link);
            }

            EnsureNameLength(name);
            EnsureDepth(link);
            EnsureDepth(link, parent);

            // A link is a file whose content is its target, as upstream counts it: otherwise a
            // script could store any amount in links alone.
            var node = new SymlinkNode(target, _time.GetUtcNow());
            if (node.Size > MaxLinkTargetBytes)
            {
                throw FsErrors.InvalidArgument(link, "File name too long");
            }

            EnsureCapacity(node.Size, node.Size, newFile: true);
            parent.Children[name] = node;
            _totalBytes += node.Size;
            _fileCount++;
            parent.Touch(_time.GetUtcNow());
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var (parent, name) = ResolveParent(path);
            if (!parent.Children.TryGetValue(name, out var node))
            {
                throw FsErrors.NotFound(path);
            }

            return node is SymlinkNode link
                ? ValueTask.FromResult(link.Target)
                : throw FsErrors.InvalidArgument(path, "Invalid argument");
        }
    }

    /// <inheritdoc />
    public ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ResolveExisting(path).Mode = mode & 0xFFF;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ResolveExisting(path).ModifiedAt = time;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (_gate)
        {
            var file = ResolveFile(path);
            if (offset >= file.Length)
            {
                return ValueTask.FromResult(0);
            }

            var n = (int)Math.Min(buffer.Length, file.Length - offset);
            file.ReadAt(offset, buffer.Span[..n]);
            return ValueTask.FromResult(n);
        }
    }

    /// <inheritdoc />
    public ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        lock (_gate)
        {
            var file = ResolveFile(path);

            // An offset near long.MaxValue must not wrap the sum past the check.
            var end = offset > long.MaxValue - data.Length ? long.MaxValue : offset + data.Length;
            var length = Math.Max(file.Length, end);
            if (length > Limits.MaxFileBytes || length > Array.MaxLength)
            {
                throw FsErrors.QuotaExceeded($"file exceeds {Math.Min(Limits.MaxFileBytes, Array.MaxLength)} bytes");
            }

            var delta = length - file.Length;
            EnsureCapacity(length, delta, newFile: false);
            file.SetLength((int)length);
            data.Span.CopyTo(file.Data.AsSpan((int)offset));
            file.ModifiedAt = _time.GetUtcNow();
            _totalBytes += delta;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        lock (_gate)
        {
            var file = ResolveFile(path);
            if (length > Limits.MaxFileBytes || length > Array.MaxLength)
            {
                throw FsErrors.QuotaExceeded($"file exceeds {Math.Min(Limits.MaxFileBytes, Array.MaxLength)} bytes");
            }

            var delta = length - file.Length;
            EnsureCapacity(length, delta, newFile: false);
            file.SetLength((int)length);
            file.ModifiedAt = _time.GetUtcNow();
            _totalBytes += delta;
        }

        return ValueTask.CompletedTask;
    }

    private FileNode ResolveFile(VPath path) => ResolveExisting(path) switch
    {
        FileNode file => file,
        DirectoryNode => throw FsErrors.IsADirectory(path),
        _ => throw FsErrors.InvalidArgument(path, "Invalid argument"),
    };

    private void CreateDirectoryCore(VPath path, bool recursive)
    {
        lock (_gate)
        {
            if (path.IsRoot)
            {
                if (!recursive)
                {
                    throw FsErrors.AlreadyExists(path);
                }

                return;
            }

            var segments = path.Segments;
            var current = _root;
            var now = _time.GetUtcNow();
            var depth = -1;

            for (var i = 0; i < segments.Length; i++)
            {
                var last = i == segments.Length - 1;
                var name = segments[i];
                EnsureNameLength(name);

                if (current.Children.TryGetValue(name, out var child))
                {
                    child = Dereference(child, Prefix(segments, i));
                    if (child is not DirectoryNode existingDir)
                    {
                        throw last && !recursive ? FsErrors.AlreadyExists(path) : FsErrors.NotADirectory(path);
                    }

                    if (last && !recursive)
                    {
                        throw FsErrors.AlreadyExists(path);
                    }

                    current = existingDir;
                    continue;
                }

                if (!last && !recursive)
                {
                    throw FsErrors.NotFound(path);
                }

                // Everything past the first missing name is missing too, so where that one
                // really lands, below any link on the way, is all that has to be looked up.
                depth = depth < 0 ? current.Depth : depth + 1;
                if (i + 1 > Limits.MaxDepth || depth + 1 > Limits.MaxDepth)
                {
                    throw FsErrors.InvalidArgument(path, "Directory nesting too deep");
                }

                if (_directoryCount + 1 > Limits.MaxDirectories)
                {
                    throw FsErrors.QuotaExceeded($"more than {Limits.MaxDirectories} directories");
                }

                var created = new DirectoryNode(now, current);
                current.Children[name] = created;
                current.Touch(now);
                _directoryCount++;
                current = created;
            }
        }
    }

    private void WriteFileCore(VPath path, byte[] content, bool append)
    {
        lock (_gate)
        {
            WriteFileLocked(path, content, append, mode: null);
        }
    }

    private void WriteFileLocked(VPath path, byte[] content, bool append, int? mode)
    {
        var (parent, name) = ResolveParent(path);
        EnsureNameLength(name);
        EnsureDepth(path);

        byte[] final;
        long delta;

        if (parent.Children.TryGetValue(name, out var existing))
        {
            existing = Dereference(existing, path);
            if (existing is DirectoryNode)
            {
                throw FsErrors.IsADirectory(path);
            }

            var file = (FileNode)existing;
            var length = append ? (long)file.Length + content.Length : content.Length;
            delta = length - file.Length;

            // Checked before the bytes are put together, so what is refused is never allocated.
            EnsureCapacity(length, delta, newFile: false);

            if (append)
            {
                final = new byte[length];
                file.Content.CopyTo(final);
                content.CopyTo(final, file.Length);
            }
            else
            {
                final = content;
            }

            file.Replace(final);
            file.ModifiedAt = _time.GetUtcNow();
            if (mode is { } m)
            {
                file.Mode = m;
            }

            _totalBytes += delta;
            return;
        }

        EnsureDepth(path, parent);
        final = content;
        EnsureCapacity(final.Length, final.Length, newFile: true);

        var now = _time.GetUtcNow();
        parent.Children[name] = new FileNode(final, now) { Mode = mode ?? 0b110_100_100 };
        parent.Touch(now);
        _totalBytes += final.Length;
        _fileCount++;
    }

    private void WriteExternalLocked(VPath path, ExternalFileContent content, int? mode)
    {
        var (parent, name) = ResolveParent(path);
        EnsureNameLength(name);
        EnsureDepth(path);

        if (parent.Children.TryGetValue(name, out var existing))
        {
            existing = Dereference(existing, path);
            if (existing is DirectoryNode)
            {
                throw FsErrors.IsADirectory(path);
            }

            var file = (FileNode)existing;
            long delta = content.Length - file.Length;
            EnsureCapacity(content.Length, delta, newFile: false);
            file.ReplaceExternal(content);
            file.ModifiedAt = _time.GetUtcNow();
            if (mode is { } m)
            {
                file.Mode = m;
            }

            _totalBytes += delta;
            return;
        }

        EnsureDepth(path, parent);
        EnsureCapacity(content.Length, content.Length, newFile: true);

        var now = _time.GetUtcNow();
        parent.Children[name] = new FileNode(content, now) { Mode = mode ?? 0b110_100_100 };
        parent.Touch(now);
        _totalBytes += content.Length;
        _fileCount++;
    }

    private void EnsureCapacity(long fileSize, long delta, bool newFile)
    {
        if (fileSize > Limits.MaxFileBytes || fileSize > Array.MaxLength)
        {
            throw FsErrors.QuotaExceeded($"file exceeds {Math.Min(Limits.MaxFileBytes, Array.MaxLength)} bytes");
        }

        if (_totalBytes + delta > Limits.MaxTotalBytes)
        {
            throw FsErrors.QuotaExceeded($"filesystem exceeds {Limits.MaxTotalBytes} bytes");
        }

        if (newFile && _fileCount + 1 > Limits.MaxFiles)
        {
            throw FsErrors.QuotaExceeded($"more than {Limits.MaxFiles} files");
        }
    }

    private void EnsureNameLength(string name)
    {
        if (name.Length > Limits.MaxNameLength)
        {
            throw FsErrors.NameTooLong(name);
        }
    }

    /// <summary>
    /// Refuses a path with more components than the filesystem allows.
    /// </summary>
    /// <remarks>
    /// The cap is on the whole path, not just on how deep a <c>mkdir</c> reaches: a file
    /// sits one level below the directory holding it, so bounding directories alone would
    /// leave the deepest thing in the tree one past the limit. Making it a property of the
    /// path means anything that walks this filesystem — <c>find</c>, a glob, Python's
    /// <c>os.walk</c> — has a depth it can count on rather than one it has to guess.
    /// </remarks>
    private void EnsureDepth(VPath path)
    {
        if (path.Segments.Length > Limits.MaxDepth)
        {
            throw FsErrors.InvalidArgument(path, "Directory nesting too deep");
        }
    }

    /// <summary>
    /// Refuses a new entry of <paramref name="parent"/> that would lie deeper than the filesystem
    /// allows, however short the path that reached it: a link on the way hides the levels
    /// behind it from <see cref="EnsureDepth(VPath)"/>.
    /// </summary>
    private void EnsureDepth(VPath path, DirectoryNode parent)
    {
        if (parent.Depth + 1 > Limits.MaxDepth)
        {
            throw FsErrors.InvalidArgument(path, "Directory nesting too deep");
        }
    }

    /// <summary>Refuses a move that would take <paramref name="node"/>, or anything below it, past the depth limit.</summary>
    private void EnsureMovedDepth(VPath to, Node node, DirectoryNode fromParent, DirectoryNode toParent)
    {
        var depth = toParent.Depth;

        // A tree that goes no deeper than it was is within the limit already: only one that
        // does is walked.
        if (depth <= fromParent.Depth)
        {
            return;
        }

        var pending = new Stack<(Node Node, long Depth)>([(node, depth + 1L)]);
        while (pending.TryPop(out var next))
        {
            if (next.Depth > Limits.MaxDepth)
            {
                throw FsErrors.InvalidArgument(to, "Directory nesting too deep");
            }

            if (next.Node is DirectoryNode directory)
            {
                foreach (var child in directory.Children.Values)
                {
                    pending.Push((child, next.Depth + 1));
                }
            }
        }
    }

    /// <summary>
    /// Gives back what <paramref name="node"/> and everything below it was counted for. A loop,
    /// not a recursion: a tree's depth is a script's to choose within the limit a host set.
    /// </summary>
    private void ReleaseAccounting(Node node)
    {
        var pending = new Stack<Node>([node]);
        while (pending.TryPop(out var next))
        {
            if (next is DirectoryNode directory)
            {
                _directoryCount--;
                foreach (var child in directory.Children.Values)
                {
                    pending.Push(child);
                }
            }
            else
            {
                _totalBytes -= next.Size;
                _fileCount--;
            }
        }
    }

    private (DirectoryNode Parent, string Name) ResolveParent(VPath path)
    {
        if (path.IsRoot || path.IsEmpty)
        {
            throw FsErrors.InvalidArgument(path, "Invalid argument");
        }

        var segments = path.Segments;
        var current = _root;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (!current.Children.TryGetValue(segments[i], out var child))
            {
                throw FsErrors.NotFound(path);
            }

            child = Dereference(child, Prefix(segments, i));
            current = child as DirectoryNode ?? throw FsErrors.NotADirectory(path);
        }

        return (current, segments[^1]);
    }

    private Node ResolveExisting(VPath path) =>
        TryResolve(path, followFinalLink: true, out var node) ? node : throw FsErrors.NotFound(path);

    private bool TryResolve(VPath path, bool followFinalLink, [NotNullWhen(true)] out Node? result)
    {
        var hops = 0;
        return TryResolve(path, followFinalLink, ref hops, out result);
    }

    // One hop budget for the whole resolution, however deep the links nest: a link whose
    // target runs through itself is "too many links", never a stack overflow.
    private bool TryResolve(VPath path, bool followFinalLink, ref int hops, [NotNullWhen(true)] out Node? result)
    {
        result = null;
        var segments = path.Segments;
        Node current = _root;

        for (var i = 0; i < segments.Length; i++)
        {
            if (current is not DirectoryNode dir)
            {
                return false;
            }

            if (!dir.Children.TryGetValue(segments[i], out var child))
            {
                return false;
            }

            if (child is SymlinkNode && (i < segments.Length - 1 || followFinalLink))
            {
                child = Dereference(child, Prefix(segments, i), ref hops);
            }

            current = child;
        }

        result = current;
        return true;
    }

    /// <summary>The path of <paramref name="segments"/>' first <paramref name="last"/> + 1 components: where a link met along the way lives.</summary>
    private static VPath Prefix(string[] segments, int last) => VPath.Parse("/" + string.Join('/', segments, 0, last + 1));

    private Node Dereference(Node node, VPath linkPath)
    {
        var hops = 0;
        return Dereference(node, linkPath, ref hops);
    }

    /// <summary>
    /// Follows <paramref name="node"/>, the link at <paramref name="linkPath"/>, to what it names: a
    /// relative target resolves against the link's own directory.
    /// </summary>
    private Node Dereference(Node node, VPath linkPath, ref int hops)
    {
        var origin = linkPath;
        while (node is SymlinkNode link)
        {
            if (++hops > Limits.MaxSymlinkHops)
            {
                throw FsErrors.TooManySymlinks(origin);
            }

            var target = VPath.Parse(link.Target);
            if (!target.IsAbsolute)
            {
                target = (linkPath.Parent ?? VPath.Root).Join(link.Target);
            }

            if (!TryResolve(target, followFinalLink: false, ref hops, out var resolved))
            {
                throw FsErrors.NotFound(target);
            }

            node = resolved;
            linkPath = target;
        }

        return node;
    }

    private abstract class Node
    {
        protected Node(DateTimeOffset now)
        {
            CreatedAt = now;
            ModifiedAt = now;
            AccessedAt = now;
        }

        public abstract FileType Type { get; }

        public int Mode { get; set; } = 0b110_100_100;

        public DateTimeOffset CreatedAt { get; }

        public DateTimeOffset ModifiedAt { get; set; }

        public DateTimeOffset AccessedAt { get; set; }

        public abstract long Size { get; }

        public FileMetadata ToMetadata() => new()
        {
            Type = Type,
            Size = Size,
            Mode = Mode,
            CreatedAt = CreatedAt,
            ModifiedAt = ModifiedAt,
            AccessedAt = AccessedAt,
        };
    }

    private sealed class FileNode : Node
    {
        private byte[] _data;

        public FileNode(byte[] content, DateTimeOffset now) : base(now)
        {
            _data = content;
            Length = content.Length;
        }

        public FileNode(ExternalFileContent content, DateTimeOffset now) : base(now)
        {
            _data = [];
            External = content;
            Length = content.Length;
        }

        /// <summary>Where the bytes are while the file has not been written: outside the tree.</summary>
        public ExternalFileContent? External { get; private set; }

        /// <summary>
        /// The bytes, with room to grow: only the first <see cref="Length"/> are the file's. Reaching for them is what
        /// copies external content into the tree, so only a write does.
        /// </summary>
        public byte[] Data
        {
            get
            {
                if (External is { } external)
                {
                    var copy = new byte[Length];
                    external.Read(0, copy);
                    _data = copy;
                    External = null;
                }

                return _data;
            }
        }

        public int Length { get; private set; }

        /// <summary>The bytes held in the tree for this file, <see cref="Length"/> and the room past it.</summary>
        public int Capacity => _data.Length;

        public ReadOnlySpan<byte> Content => Data.AsSpan(0, Length);

        public override FileType Type => FileType.File;

        public override long Size => Length;

        /// <summary>The whole file, as a new array, without copying external content into the tree.</summary>
        public byte[] ReadAll()
        {
            if (External is not { } external)
            {
                return Content.ToArray();
            }

            var bytes = new byte[Length];
            external.Read(0, bytes);
            return bytes;
        }

        /// <summary>Bytes from <paramref name="offset"/>, which with the destination's length stays within <see cref="Length"/>.</summary>
        public void ReadAt(long offset, Span<byte> destination)
        {
            if (External is { } external)
            {
                external.Read(offset, destination);
            }
            else
            {
                _data.AsSpan((int)offset, destination.Length).CopyTo(destination);
            }
        }

        public void Replace(byte[] content)
        {
            _data = content;
            External = null;
            Length = content.Length;
        }

        public void ReplaceExternal(ExternalFileContent content)
        {
            _data = [];
            External = content;
            Length = content.Length;
        }

        /// <summary>
        /// Makes the file <paramref name="length"/> bytes long: new bytes read as zero. Room
        /// grows by doubling, so a file written a block at a time is not copied once per block.
        /// </summary>
        public void SetLength(int length)
        {
            var data = Data;
            if (length > data.Length)
            {
                var grown = new byte[Math.Max(length, (int)Math.Min(Array.MaxLength, (long)data.Length * 2))];
                Content.CopyTo(grown);
                _data = grown;
            }
            else if (length > Length)
            {
                // Bytes past the end may hold what a shrink left there.
                data.AsSpan(Length, length - Length).Clear();
            }
            else if (length < Length && length < data.Length / 2)
            {
                // The quota is given back for what was cut, so the memory has to be too.
                _data = data.AsSpan(0, length).ToArray();
            }

            Length = length;
        }
    }

    private sealed class DirectoryNode(DateTimeOffset now, DirectoryNode? parent) : Node(now)
    {
        /// <summary>The directory holding this one; null for the root.</summary>
        public DirectoryNode? Parent { get; set; } = parent;

        /// <summary>How many directories lie above this one: 0 for the root.</summary>
        public int Depth
        {
            get
            {
                var depth = 0;
                for (var above = Parent; above is not null; above = above.Parent)
                {
                    depth++;
                }

                return depth;
            }
        }

        /// <summary>Whether <paramref name="other"/> is this directory or lies below it.</summary>
        public bool Contains(DirectoryNode other)
        {
            for (var at = other; at is not null; at = at.Parent)
            {
                if (ReferenceEquals(at, this))
                {
                    return true;
                }
            }

            return false;
        }

        public Dictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);

        public override FileType Type => FileType.Directory;

        public override long Size => 4096;

        public void Touch(DateTimeOffset now) => ModifiedAt = now;
    }

    private sealed class SymlinkNode(string target, DateTimeOffset now) : Node(now)
    {
        public string Target { get; } = target;

        public override FileType Type => FileType.Symlink;

        public override long Size { get; } = System.Text.Encoding.UTF8.GetByteCount(target);
    }
}
