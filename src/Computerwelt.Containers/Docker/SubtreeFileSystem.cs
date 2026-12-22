using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers.Docker;

/// <summary>
/// A directory of another <see cref="IFileSystem"/> as a file system of its own: what
/// <c>docker run -v /work:/src</c> mounts, a part of the shell's files.
/// </summary>
/// <remarks>
/// Paths are resolved here, a component at a time, before the inner file system sees them,
/// as a chroot resolves them: an absolute link target starts at this view's root and
/// <c>..</c> stops there. So a link written inside the view (by the container, say) never
/// names a file outside it, and the inner file system is only ever handed paths with no
/// links left in them but, where the operation takes the link itself, the last.
/// </remarks>
internal sealed class SubtreeFileSystem : IRandomAccessFileSystem
{
    readonly IFileSystem _inner;
    readonly VPath _root;

    public SubtreeFileSystem(IFileSystem inner, VPath root)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!root.IsAbsolute) throw new ArgumentException("an absolute path", nameof(root));
        _inner = inner;
        _root = root;
    }

    /// <summary>The directory of the inner file system this view shows.</summary>
    public VPath Root => _root;

    public FsLimits Limits => _inner.Limits;

    /// <summary>The usage of the whole file system this is a view of: its quotas are shared, not divided.</summary>
    public FsUsage GetUsage() => _inner.GetUsage();

    public string BackendKind => "subtree(" + _inner.BackendKind + ")";

    /// <summary>
    /// The inner path for <paramref name="path"/> (a path of this view): every link resolved
    /// within the view, the last one too when <paramref name="followLast"/>.
    /// </summary>
    internal async ValueTask<VPath> MapAsync(VPath path, bool followLast, CancellationToken ct)
    {
        var done = new List<string>();
        var todo = new Queue<string>(VPath.Parse("/" + path.Value).Segments);
        int hops = 0;
        bool missing = false;
        while (todo.Count > 0)
        {
            string name = todo.Dequeue();
            if (name is "." or "") continue;
            if (name == "..")
            {
                if (done.Count > 0) done.RemoveAt(done.Count - 1);
                continue;
            }
            done.Add(name);
            bool last = todo.Count == 0;
            // Below a name that is not there, nothing is a link: the operation fails, or creates it.
            if (missing || (last && !followLast)) continue;
            FileMetadata meta;
            VPath inner = Inner(done);
            try
            {
                meta = await _inner.StatLinkAsync(inner, ct).ConfigureAwait(false);
            }
            catch (FileSystemException e) when (e.FsKind == FileSystemErrorKind.NotFound)
            {
                missing = true;
                continue;
            }
            if (!meta.IsSymlink) continue;
            if (++hops > Limits.MaxSymlinkHops) throw FsErrors.TooManySymlinks(path);
            string target = await _inner.ReadSymlinkAsync(inner, ct).ConfigureAwait(false);
            done.RemoveAt(done.Count - 1);
            // The rest of the path goes after the link's target, which starts at this view's root
            // when absolute and at the link's directory otherwise.
            var rest = todo.ToArray();
            todo.Clear();
            if (target.StartsWith('/')) done.Clear();
            foreach (string s in target.Split('/')) todo.Enqueue(s);
            foreach (string s in rest) todo.Enqueue(s);
        }
        return Inner(done);
    }

    /// <summary>
    /// One operation at a time: a path is resolved (every link followed within the view) and then
    /// used, and a container writing through a view could otherwise swap a directory for a link
    /// between the two, which the inner file system would follow outside the subtree. The lock is
    /// the inner file system's, shared by every view of it: two volumes over overlapping
    /// directories (or two containers sharing one) could swap a directory under each other.
    /// </summary>
    SemaphoreSlim Gate => s_gates.GetValue(_inner, _ => new SemaphoreSlim(1, 1));

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IFileSystem, SemaphoreSlim> s_gates = new();

    async ValueTask<Release> LockAsync(CancellationToken ct)
    {
        SemaphoreSlim gate = Gate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Release(gate);
    }

    readonly struct Release(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    VPath Inner(List<string> segments) => segments.Count == 0 ? _root : _root.Join(string.Join('/', segments));

    ValueTask<VPath> Follow(VPath path, CancellationToken ct) => MapAsync(path, followLast: true, ct);

    ValueTask<VPath> NoFollow(VPath path, CancellationToken ct) => MapAsync(path, followLast: false, ct);

    public async ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.ReadFileAsync(await Follow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.WriteFileAsync(await Follow(path, cancellationToken).ConfigureAwait(false), content, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.AppendFileAsync(await Follow(path, cancellationToken).ConfigureAwait(false), content, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.CreateDirectoryAsync(await Follow(path, cancellationToken).ConfigureAwait(false), recursive, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        VPath inner = await NoFollow(path, cancellationToken).ConfigureAwait(false);
        if (inner == _root) throw FsErrors.PermissionDenied(path);
        await _inner.RemoveAsync(inner, recursive, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.StatAsync(await Follow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.StatLinkAsync(await NoFollow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.ReadDirectoryAsync(await Follow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _inner.ExistsAsync(await Follow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemException)
        {
            return false;
        }
    }

    public async ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        VPath a = await NoFollow(from, cancellationToken).ConfigureAwait(false);
        VPath b = await NoFollow(to, cancellationToken).ConfigureAwait(false);
        if (a == _root || b == _root) throw FsErrors.PermissionDenied(a == _root ? from : to);
        await _inner.RenameAsync(a, b, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.CopyAsync(await Follow(from, cancellationToken).ConfigureAwait(false), await Follow(to, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    // The target is stored as written: it is resolved, within this view, when it is followed.
    public async ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.CreateSymlinkAsync(target, await NoFollow(link, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.ReadSymlinkAsync(await NoFollow(path, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.ChangeModeAsync(await Follow(path, cancellationToken).ConfigureAwait(false), mode, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        await _inner.SetModifiedTimeAsync(await Follow(path, cancellationToken).ConfigureAwait(false), time, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        VPath inner = await Follow(path, cancellationToken).ConfigureAwait(false);
        if (_inner is IRandomAccessFileSystem random) return await random.ReadAtAsync(inner, offset, buffer, cancellationToken).ConfigureAwait(false);
        byte[] all = await _inner.ReadFileAsync(inner, cancellationToken).ConfigureAwait(false);
        if (offset >= all.Length) return 0;
        int n = (int)Math.Min(buffer.Length, all.Length - offset);
        all.AsMemory((int)offset, n).CopyTo(buffer);
        return n;
    }

    public async ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        VPath inner = await Follow(path, cancellationToken).ConfigureAwait(false);
        if (_inner is IRandomAccessFileSystem random)
        {
            await random.WriteAtAsync(inner, offset, data, cancellationToken).ConfigureAwait(false);
            return;
        }
        byte[] all = await _inner.ExistsAsync(inner, cancellationToken).ConfigureAwait(false) ? await _inner.ReadFileAsync(inner, cancellationToken).ConfigureAwait(false) : [];
        long end = offset > long.MaxValue - data.Length ? long.MaxValue : offset + data.Length;
        if (end > Limits.MaxFileBytes) throw FsErrors.QuotaExceeded($"{path}: a file of {end} bytes is over the limit");
        byte[] next = new byte[Math.Max(all.Length, end)];
        all.CopyTo(next, 0);
        data.CopyTo(next.AsMemory((int)offset));
        await _inner.WriteFileAsync(inner, next, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default)
    {
        using Release held = await LockAsync(cancellationToken).ConfigureAwait(false);
        VPath inner = await Follow(path, cancellationToken).ConfigureAwait(false);
        if (_inner is IRandomAccessFileSystem random)
        {
            await random.TruncateAsync(inner, length, cancellationToken).ConfigureAwait(false);
            return;
        }
        byte[] all = await _inner.ReadFileAsync(inner, cancellationToken).ConfigureAwait(false);
        if (length > Limits.MaxFileBytes) throw FsErrors.QuotaExceeded($"{path}: a file of {length} bytes is over the limit");
        byte[] next = new byte[length];
        all.AsSpan(0, (int)Math.Min(all.Length, length)).CopyTo(next);
        await _inner.WriteFileAsync(inner, next, cancellationToken).ConfigureAwait(false);
    }
}
