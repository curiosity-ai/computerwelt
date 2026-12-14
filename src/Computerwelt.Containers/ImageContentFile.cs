using System.IO.MemoryMappedFiles;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers;

/// <summary>
/// The bytes of one image's files, written once into a single file on disk while the image's layers are applied and read
/// afterwards through a read-only memory mapping. The image's tree (names, modes, times, links) stays in memory; its
/// files' bytes are pages the operating system reads from disk when a container reads them and can drop again under
/// memory pressure, so an image costs its metadata in memory rather than its size.
/// </summary>
/// <remarks>
/// The file has no name anyone can open: on Linux and macOS it is unlinked as soon as it is created (the open handle and
/// then the mapping keep its blocks), on Windows it is opened delete-on-close. Either way its disk space comes back when
/// the last file that refers to it is collected, and a process that dies leaves nothing behind on Linux and macOS.
/// </remarks>
internal sealed class ImageContentFile : IDisposable
{
    const int BufferSize = 1 << 20;

    readonly FileStream _stream;
    long _length;
    MemoryMappedFile? _map;
    MemoryMappedViewAccessor? _view;

    readonly long _maxLength;

    ImageContentFile(FileStream stream, long maxLength) => (_stream, _maxLength) = (stream, maxLength);

    /// <summary>
    /// A new, empty content file in <paramref name="directory"/>, refusing to grow past
    /// <paramref name="maxLength"/> bytes. Bytes a later layer replaced or removed still count:
    /// a small layer repeating one large file must not make the hidden file grow without bound
    /// while the image's own total stays small.
    /// </summary>
    public static ImageContentFile Create(string directory, long maxLength = long.MaxValue)
    {
        System.IO.Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".content");
        var options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
        // Owner-only from creation: an image pulled with credentials is not for other local users.
        var create = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read | FileShare.Delete,
            BufferSize = BufferSize,
            Options = options,
        };
        if (!OperatingSystem.IsWindows()) create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(path, create);
        if (!OperatingSystem.IsWindows()) File.Delete(path);
        return new ImageContentFile(stream, maxLength);
    }

    /// <summary>Bytes written so far: the image's files, with those a later layer replaced or removed still counted.</summary>
    public long Length => _length;

    /// <summary>Appends exactly <paramref name="length"/> bytes of <paramref name="data"/>, as the content of one file.</summary>
    public async ValueTask<ExternalFileContent> AppendAsync(Stream data, long length, CancellationToken cancellationToken)
    {
        if (_map is not null) throw new InvalidOperationException("The image's files are already mapped.");
        if (length > int.MaxValue) throw new IOException("A file in the image is larger than 2 GiB.");
        if (length > _maxLength - _length)
            throw new IOException($"The image's layers write more than {_maxLength} bytes of files (replaced files included).");

        long offset = _length;
        byte[] buffer = new byte[(int)Math.Min(BufferSize, Math.Max(length, 1))];
        long left = length;
        while (left > 0)
        {
            int read = await data.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new InvalidDataException($"A layer's file ended after {length - left} of its {length} bytes.");
            await _stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            left -= read;
        }

        _length += length;
        return new Region(this, offset, (int)length);
    }

    /// <summary>Ends writing and maps what was written, read-only: from here on the files can be read.</summary>
    public void Seal()
    {
        if (_map is not null) return;
        _stream.Flush(flushToDisk: false);
        if (_length == 0) return;

        _map = MemoryMappedFile.CreateFromFile(_stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
    }

    void Read(long offset, Span<byte> destination)
    {
        if (destination.IsEmpty) return;
        MemoryMappedViewAccessor view = _view ?? throw new InvalidOperationException("The image's files are read only once they are all written.");
        view.SafeMemoryMappedViewHandle.ReadSpan((ulong)(view.PointerOffset + offset), destination);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _view?.Dispose();
        _map?.Dispose();
        _stream.Dispose();
    }

    /// <summary>One file's bytes: a region of the content file.</summary>
    sealed class Region(ImageContentFile file, long offset, int length) : ExternalFileContent
    {
        public override int Length => length;

        public override void Read(long at, Span<byte> destination)
        {
            if (at < 0 || at + destination.Length > length) throw new ArgumentOutOfRangeException(nameof(at));
            file.Read(offset + at, destination);
        }
    }
}
