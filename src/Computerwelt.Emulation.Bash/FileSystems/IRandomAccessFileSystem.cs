namespace Computerwelt.Emulation.Bash;

/// <summary>
/// A filesystem that can read and write part of a file in place, besides the whole-file
/// operations of <see cref="IFileSystem"/>.
/// </summary>
/// <remarks>
/// Optional. A consumer that works a block at a time — the Linux sandbox's 9p server, which
/// answers a guest's <c>read(2)</c> and <c>write(2)</c> — checks for it and falls back to
/// whole-file reads and writes without it, which is correct but copies the file once per
/// block. Every operation follows symlinks, as <see cref="IFileSystem.ReadFileAsync"/> does,
/// and is bounded by the same <see cref="IFileSystem.Limits"/>.
/// </remarks>
public interface IRandomAccessFileSystem : IFileSystem
{
    /// <summary>
    /// Reads up to <paramref name="buffer"/>'s length from <paramref name="offset"/>: the count,
    /// 0 at or past the end.
    /// </summary>
    ValueTask<int> ReadAtAsync(VPath path, long offset, Memory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="data"/> at <paramref name="offset"/> of an existing file, growing
    /// it (with zeros between the old end and <paramref name="offset"/>) when it ends past it.
    /// </summary>
    ValueTask WriteAtAsync(VPath path, long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    /// <summary>Cuts or zero-extends an existing file to <paramref name="length"/> bytes.</summary>
    ValueTask TruncateAsync(VPath path, long length, CancellationToken cancellationToken = default);
}
