namespace Computerwelt.Containers;

/// <summary>
/// A tar stream with each header's owner ids made readable: a base-256 (GNU) uid or gid that does
/// not fit in 32 bits — npm tarballs carry them — is rewritten to zero and the checksum redone.
/// </summary>
/// <remarks>
/// <see cref="System.Formats.Tar.TarReader"/> before .NET 11 parses those fields as <c>int</c> and
/// overflows, failing an archive GNU tar reads; the rewrite keeps a layer readable whatever the
/// runtime does with them. Ownership is never taken from an archive here (files land
/// as whatever the file system makes them), so zero loses nothing. Every other byte passes
/// through as read; a header that cannot be parsed is passed on for the reader to refuse.
/// </remarks>
internal sealed class TarHeaderStream(Stream inner) : Stream
{
    const int Block = 512;
    readonly byte[] _block = new byte[Block];
    int _offset = Block, _length = Block;
    long _dataBlocks;
    bool _ended;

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

    public override int Read(Span<byte> buffer)
    {
        if (_offset == _length && !Fill(inner.ReadAtLeast(_block, Block, throwOnEndOfStream: false))) return 0;
        return Copy(buffer);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_offset == _length && !Fill(await inner.ReadAtLeastAsync(_block, Block, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false))) return 0;
        return Copy(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    int Copy(Span<byte> buffer)
    {
        int n = Math.Min(buffer.Length, _length - _offset);
        _block.AsSpan(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    bool Fill(int read)
    {
        _offset = 0;
        _length = read;
        if (read == 0) return false;
        if (read < Block || _ended) return true; // a truncated tail or trailing padding: the reader decides
        if (_dataBlocks > 0)
        {
            _dataBlocks--;
            return true;
        }
        if (_block.AsSpan().IndexOfAnyExcept((byte)0) < 0) return true; // end-of-archive marker
        Fix(_block);
        if (TryParseNumber(_block.AsSpan(124, 12), out long size) && size >= 0) _dataBlocks = (size + Block - 1) / Block;
        else _ended = true; // unparseable: stop interpreting, pass everything on
        return true;
    }

    /// <summary>Rewrites a base-256 uid or gid to octal zero, recomputing the checksum.</summary>
    internal static bool Fix(Span<byte> header)
    {
        bool changed = false;
        foreach (int at in (ReadOnlySpan<int>)[108, 116])
        {
            if ((header[at] & 0x80) == 0) continue;
            "0000000\0"u8.CopyTo(header.Slice(at, 8));
            changed = true;
        }
        if (!changed) return false;
        header.Slice(148, 8).Fill((byte)' ');
        int sum = 0;
        foreach (byte b in header[..Block]) sum += b;
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ", header.Slice(148, 8));
        return true;
    }

    static bool TryParseNumber(ReadOnlySpan<byte> field, out long value)
    {
        value = 0;
        if ((field[0] & 0x80) != 0)
        {
            if (field[0] == 0xff) return false; // negative
            foreach (byte b in field[1..])
            {
                if (value > (long.MaxValue >> 8)) return false;
                value = (value << 8) | b;
            }
            return true;
        }
        field = field.Trim((ReadOnlySpan<byte>)[0, (byte)' ']);
        foreach (byte b in field)
        {
            if (b is < (byte)'0' or > (byte)'7' || value > (long.MaxValue >> 3)) return false;
            value = (value << 3) | (long)(b - '0');
        }
        return true;
    }
}
