using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Computerwelt.Unkernel;

/// <summary>
/// The kernel's linear memory as the host reads and writes it (the
/// DataView/Uint8Array views of the JavaScript host). Fixed size: the kernel
/// sizes its RAM once at boot, so the array never moves.
/// </summary>
internal sealed class GuestMemory(byte[] data)
{
    public readonly byte[] Data = data;

    public int Length => Data.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<byte> Span(long address, int length) => Data.AsSpan(checked((int)address), length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint U32(long a) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan((int)a, 4));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ushort U16(long a) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)a, 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong U64(long a) => BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan((int)a, 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU32(long a, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan((int)a, 4), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU16(long a, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan((int)a, 2), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetU64(long a, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Data.AsSpan((int)a, 8), v);

    /// <summary>Atomically ORs bits into the aligned 32-bit word at <paramref name="a"/>.</summary>
    public void OrU32(long a, int bits) => Interlocked.Or(ref Unsafe.As<byte, int>(ref Data[(int)a]), bits);

    /// <summary>Atomically clears bits in the aligned 32-bit word at <paramref name="a"/>.</summary>
    public void AndU32(long a, int bits) => Interlocked.And(ref Unsafe.As<byte, int>(ref Data[(int)a]), bits);

    /// <summary>A NUL-terminated UTF-8 string of at most <paramref name="max"/> bytes.</summary>
    public string CString(long p, int max = 4096)
    {
        var s = Data.AsSpan((int)p, (int)Math.Min(max, Data.Length - p));
        int end = s.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? s : s[..end]);
    }
}
