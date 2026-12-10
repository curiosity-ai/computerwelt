namespace Computerwelt.Emulation.Bash;

/// <summary>
/// Denies every mutation while delegating reads (upstream <c>fs/readonly.rs</c>, <c>ReadOnlyFs</c>).
/// </summary>
/// <remarks>
/// Applied as the outer layer when a host wants a session that can inspect data but can
/// neither change it nor stage a change. Upstream answers a write with a permission error
/// whose text is "filesystem is read-only"; this port answers with
/// <see cref="FileSystemErrorKind.ReadOnly"/> (EROFS), which is what the condition is and what
/// a consumer translating to errno (the Linux sandbox's 9p server) must see.
/// </remarks>
public sealed class ReadOnlyFileSystem(IFileSystem inner) : IRandomAccessFileSystem
{
    private readonly IFileSystem _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <summary>The filesystem read through.</summary>
    public IFileSystem Inner => _inner;

    /// <inheritdoc />
    public FsLimits Limits => _inner.Limits;

    /// <inheritdoc />
    public string BackendKind => "readonly";

    /// <inheritdoc />
    public FsUsage GetUsage() => _inner.GetUsage();

    /// <inheritdoc />
    public ValueTask<byte[]> ReadFileAsync(VPath path, CancellationToken cancellationToken = default) => _inner.ReadFileAsync(path, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatAsync(VPath path, CancellationToken cancellationToken = default) => _inner.StatAsync(path, cancellationToken);

    /// <inheritdoc />
    public ValueTask<FileMetadata> StatLinkAsync(VPath path, CancellationToken cancellationToken = default) => _inner.StatLinkAsync(path, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DirectoryEntry>> ReadDirectoryAsync(VPath path, CancellationToken cancellationToken = default) =>
        _inner.ReadDirectoryAsync(path, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> ExistsAsync(VPath path, CancellationToken cancellationToken = default) => _inner.ExistsAsync(path, cancellationToken);

    /// <inheritdoc />
    public ValueTask<string> ReadSymlinkAsync(VPath path, CancellationToken cancellationToken = default) => _inner.ReadSymlinkAsync(path, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_inner is IRandomAccessFileSystem ra)
        {
            return await ra.ReadAtAsync(path, offset, buffer, cancellationToken).ConfigureAwait(false);
        }

        var all = await _inner.ReadFileAsync(path, cancellationToken).ConfigureAwait(false);
        if (offset >= all.Length)
        {
            return 0;
        }

        var n = (int)Math.Min(buffer.Length, all.Length - offset);
        all.AsSpan((int)offset, n).CopyTo(buffer.Span);
        return n;
    }

    /// <inheritdoc />
    public ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask WriteFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask AppendFileAsync(VPath path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask CreateDirectoryAsync(VPath path, bool recursive, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask RemoveAsync(VPath path, bool recursive, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask RenameAsync(VPath from, VPath to, CancellationToken cancellationToken = default) => Deny(from);

    /// <inheritdoc />
    public ValueTask CopyAsync(VPath from, VPath to, CancellationToken cancellationToken = default) => Deny(to);

    /// <inheritdoc />
    public ValueTask CreateSymlinkAsync(string target, VPath link, CancellationToken cancellationToken = default) => Deny(link);

    /// <inheritdoc />
    public ValueTask ChangeModeAsync(VPath path, int mode, CancellationToken cancellationToken = default) => Deny(path);

    /// <inheritdoc />
    public ValueTask SetModifiedTimeAsync(VPath path, DateTimeOffset time, CancellationToken cancellationToken = default) => Deny(path);

    private static ValueTask Deny(VPath path) => ValueTask.FromException(FsErrors.ReadOnly(path));
}
