namespace Computerwelt.Emulation.Bash;

/// <summary>
/// A file's bytes kept outside an <see cref="InMemoryFileSystem"/>'s tree, read when the file is read: a region of a
/// file on disk that the host mapped, say. The tree holds the file's name, mode and times; the bytes stay where the host
/// keeps them, so a large read-only tree (a container image's files) costs metadata, not its size, in memory.
/// </summary>
/// <remarks>
/// The content must not change while a file refers to it, and must be safe to read from several threads at once. A
/// write to such a file (a write at an offset, an append, a truncate) first copies its bytes into the tree, as
/// copy-on-write: the external content itself is never written. A copy of the file shares the content.
/// </remarks>
public abstract class ExternalFileContent
{
    /// <summary>The file's length in bytes.</summary>
    public abstract int Length { get; }

    /// <summary>Copies <paramref name="destination"/>'s length of bytes from <paramref name="offset"/>, which the caller keeps within <see cref="Length"/>.</summary>
    public abstract void Read(long offset, Span<byte> destination);
}
