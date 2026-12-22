using Computerwelt.Emulation.Bash;

namespace Computerwelt.Containers;

/// <summary>
/// What the archives of one tree (an image's layers, one after the other) may still make this
/// process read: their entries, and their decompressed bytes. A file system's own limits see only
/// what ends up in it; an archive also costs what it skips, replaces and removes.
/// </summary>
internal sealed class ArchiveBudget
{
    readonly long _maxEntries, _maxBytes;
    long _entries, _bytes;

    ArchiveBudget(long entries, long bytes) => (_maxEntries, _maxBytes) = (entries, bytes);

    /// <summary>
    /// The budget of a tree under <paramref name="limits"/>: twice as many entries as it may hold
    /// files (directories are entries too), and as many bytes, with room for each entry's own headers.
    /// </summary>
    public static ArchiveBudget For(FsLimits limits)
    {
        const long headers = 2048;
        long entries = 2L * limits.MaxFiles, own = entries * headers;
        return new ArchiveBudget(entries, limits.MaxTotalBytes > long.MaxValue - own ? long.MaxValue : limits.MaxTotalBytes + own);
    }

    /// <summary>Counts one entry; throws when it is one too many.</summary>
    public void TakeEntry()
    {
        if (++_entries > _maxEntries) throw new InvalidDataException($"the archive has more than {_maxEntries} entries (those that add nothing included)");
    }

    /// <summary>A stream over the decompressed archive that counts what is read from it, and throws once it is too much.</summary>
    public Stream Count(Stream tar) => new Counting(tar, this);

    int Take(int n)
    {
        if ((_bytes += n) > _maxBytes) throw new InvalidDataException($"the archive unpacks to more than {_maxBytes} bytes");
        return n;
    }

    sealed class Counting(Stream inner, ArchiveBudget budget) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer) => budget.Take(inner.Read(buffer));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            budget.Take(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
