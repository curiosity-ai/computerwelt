using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Wacs.Core.Runtime.Types;

namespace Computerwelt.Unkernel;

/// <summary>
/// The kernel's linear memory as the host reads and writes it (the
/// DataView/Uint8Array views of the JavaScript host). Fixed size: the kernel
/// sizes its RAM once at boot, and the memory is mapped (MappedMemory), so it
/// never moves; every access is checked against its length, since the
/// addresses come from the guest.
/// </summary>
internal sealed class GuestMemory(MemoryInstance memory)
{
    public readonly MemoryInstance Instance = memory;

    public long Length { get; } = (long)memory.ByteLength;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Span(long address, int length)
    {
        if ((ulong)address > (ulong)Length || (ulong)length > (ulong)(Length - address))
            throw new ArgumentOutOfRangeException(nameof(address), $"guest range {address}+{length} is outside memory ({Length} bytes)");
        return Instance.Span(address, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref int Word(long a)
    {
        if ((ulong)a > (ulong)(Length - 4) || (a & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(a), $"guest word {a} is outside memory or unaligned");
        return ref Unsafe.As<byte, int>(ref Unsafe.Add(ref Instance.Base, (nint)a));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint U32(long a) => BinaryPrimitives.ReadUInt32LittleEndian(Span(a, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort U16(long a) => BinaryPrimitives.ReadUInt16LittleEndian(Span(a, 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong U64(long a) => BinaryPrimitives.ReadUInt64LittleEndian(Span(a, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU32(long a, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Span(a, 4), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU16(long a, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Span(a, 2), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU64(long a, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Span(a, 8), v);

    /// <summary>Atomically reads the aligned 32-bit word at <paramref name="a"/> (Atomics.load).</summary>
    public int LoadU32(long a) => Volatile.Read(ref Word(a));

    /// <summary>
    /// Atomically ORs bits into the aligned 32-bit word at <paramref name="a"/>; the old value.
    /// Host threads raise IRQs with it at any time, the exit included: it holds a use of the
    /// mapped memory, and does nothing once the memory is gone.
    /// </summary>
    public int OrU32(long a, int bits)
    {
        MappedMemory? m = Instance.Mapping;
        if (m is null) return Interlocked.Or(ref Word(a), bits);
        if (!m.AddUser()) return 0;
        try
        {
            return Interlocked.Or(ref Word(a), bits);
        }
        finally
        {
            m.RemoveUser();
        }
    }

    /// <summary>Atomically clears bits in the aligned 32-bit word at <paramref name="a"/> (as <see cref="OrU32"/>, from any thread).</summary>
    public int AndU32(long a, int bits)
    {
        MappedMemory? m = Instance.Mapping;
        if (m is null) return Interlocked.And(ref Word(a), bits);
        if (!m.AddUser()) return 0;
        try
        {
            return Interlocked.And(ref Word(a), bits);
        }
        finally
        {
            m.RemoveUser();
        }
    }

    /// <summary>Reads the aligned 16-bit word at <paramref name="a"/> with acquire semantics (a virtqueue index the guest publishes).</summary>
    public ushort LoadU16(long a) => Volatile.Read(ref Half(a));

    /// <summary>Writes the aligned 16-bit word at <paramref name="a"/> with release semantics (a virtqueue index the host publishes).</summary>
    public void StoreU16(long a, ushort value) => Volatile.Write(ref Half(a), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref ushort Half(long a)
    {
        if ((ulong)a > (ulong)(Length - 2) || (a & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(a), $"guest half-word {a} is outside memory or unaligned");
        return ref Unsafe.As<byte, ushort>(ref Unsafe.Add(ref Instance.Base, (nint)a));
    }

    /// <summary>Atomically swaps the aligned 32-bit word at <paramref name="a"/>; the old value.</summary>
    public int ExchangeU32(long a, int value) => Interlocked.Exchange(ref Word(a), value);

    /// <summary>A NUL-terminated UTF-8 string of at most <paramref name="max"/> bytes.</summary>
    public string CString(long p, int max = 4096)
    {
        var s = Span(p, (int)Math.Min(max, Length - p));
        int end = s.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? s : s[..end]);
    }
}
