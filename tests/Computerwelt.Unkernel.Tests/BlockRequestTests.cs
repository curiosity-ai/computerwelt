using System.Runtime.CompilerServices;
using Wacs.Core.Runtime;

namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// kwblk requests are the guest's numbers: a request lies within its disk, and its segments add
/// up to exactly it. A segment longer than the request once moved the write offset past the end of
/// the disk (a host file grown to a terabyte; blocks stored outside a copy-on-write disk).
/// </summary>
public class BlockRequestTests
{
    static (GuestMemory Memory, HostImports Imports) Host(params IBlockDevice[] disks)
    {
        var type = new Wacs.Core.Types.MemoryType(new Wacs.Core.Types.Limits(Wacs.Core.Types.Defs.AddrType.I32, 64u, 64u));
        var mem = new GuestMemory(new Wacs.Core.Runtime.Types.MemoryInstance(type));
        var k = (Kernel)RuntimeHelpers.GetUninitializedObject(typeof(Kernel));
        typeof(Kernel).GetProperty("Memory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(k, mem);
        var imports = new HostImports();
        new BlockHost(k, disks).Register(imports);
        return (mem, imports);
    }

    static int Submit(GuestMemory mem, HostImports imports, int op, ulong sector, ulong bytes, params ulong[] segLengths)
    {
        const long p = 0x1000;
        mem.SetU32(p, 0);
        mem.SetU32(p + 4, (uint)op);
        mem.SetU64(p + 8, sector);
        mem.SetU64(p + 16, bytes);
        mem.SetU32(p + 24, (uint)segLengths.Length);
        for (int i = 0; i < segLengths.Length; i++)
        {
            mem.SetU64(p + 32 + 16 * i, 0x10000);
            mem.SetU64(p + 40 + 16 * i, segLengths[i]);
        }
        var r = new Value[1];
        imports.Get("unkernel", "wasm_driver_block_submit")([new Value(p)], r);
        return r[0].Data.Int32;
    }

    [Fact]
    public void A_request_and_its_segments_stay_within_the_disk()
    {
        var cow = new CowDisk(new MemoryDisk(new byte[1 << 20], readOnly: true));
        (GuestMemory mem, HostImports imports) = Host(cow);
        const int Write = 1, Read = 0, Eio = -5;
        // Within the disk: fine.
        Assert.Equal(0, Submit(mem, imports, Write, 0, 8192, 4096, 4096));
        Assert.Equal(0, Submit(mem, imports, Read, 2040, 4096, 4096));
        // A segment longer than the request (the offset would skip 2^40 bytes).
        Assert.Equal(Eio, Submit(mem, imports, Write, 0, 4096, 4096, (1UL << 40) + 4096, 4096));
        // Segments that do not add up to the request, either way.
        Assert.Equal(Eio, Submit(mem, imports, Write, 0, 8192, 4096));
        Assert.Equal(Eio, Submit(mem, imports, Write, 0, 4096, 4096, 4096));
        // Past the end, and a sector whose byte offset overflows.
        Assert.Equal(Eio, Submit(mem, imports, Write, 2048, 512, 512));
        Assert.Equal(Eio, Submit(mem, imports, Write, ulong.MaxValue / 256, 512, 512));
        Assert.True(cow.OverlayBytes <= 1 << 20, $"{cow.OverlayBytes} bytes stored for a 1 MiB disk");
    }

    /// <summary>Another CPU's write while the host serves a request, on one thread: a disk whose first transfer runs <paramref name="during"/>.</summary>
    sealed class RacedDisk(IBlockDevice inner, Action during) : IBlockDevice
    {
        public readonly List<(long Offset, int Length)> Transfers = [];
        public long Size => inner.Size;
        public bool ReadOnly => false;

        public void Read(long offset, Span<byte> destination)
        {
            inner.Read(offset, destination);
            Moved(offset, destination.Length);
        }

        public void Write(long offset, ReadOnlySpan<byte> source)
        {
            inner.Write(offset, source);
            Moved(offset, source.Length);
        }

        public void Flush() { }

        void Moved(long offset, int length)
        {
            Transfers.Add((offset, length));
            if (Transfers.Count == 1) during();
        }
    }

    /// <summary>
    /// The segments transferred are the ones that were checked: the request is in the guest's memory,
    /// which it can write while the host serves it.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_request_rewritten_while_it_is_served_is_served_as_it_was_checked(int op)
    {
        GuestMemory mem = null!;
        var disk = new RacedDisk(new MemoryDisk(new byte[1 << 16]), () =>
        {
            mem.SetU64(0x1000 + 32 + 16, 0x30000);   // the second segment: elsewhere, and longer
            mem.SetU64(0x1000 + 40 + 16, 32768);
        });
        (mem, HostImports imports) = Host(disk);
        mem.Span(0x30000, 32768).Fill(0xaa);
        Assert.Equal(0, Submit(mem, imports, op, 0, 1024, 512, 512));
        Assert.Equal([(0L, 512), (512L, 512)], disk.Transfers);
        Assert.Equal(0xaa, mem.Span(0x30000, 1)[0]);
    }

    /// <summary>A disk's own writes stay within it, whoever asks: a file would grow, an overlay store what no read finds.</summary>
    [Fact]
    public void No_disk_writes_past_its_size()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, new byte[8192]);
            using (var file = new FileDisk(path, writable: true))
            {
                var cow = new CowDisk(new MemoryDisk(new byte[8192], readOnly: true));
                foreach (IBlockDevice d in new IBlockDevice[] { file, cow, new MemoryDisk(8192) })
                {
                    d.Write(8192 - 512, new byte[512]);
                    Assert.ThrowsAny<ArgumentException>(() => d.Write(8192, new byte[512]));
                    Assert.ThrowsAny<ArgumentException>(() => d.Write(8192 - 512, new byte[1024]));
                    Assert.ThrowsAny<ArgumentException>(() => d.Write(-512, new byte[512]));
                    // An offset whose low 32 bits are within it.
                    Assert.ThrowsAny<ArgumentException>(() => d.Write(1L << 32, new byte[512]));
                    Assert.ThrowsAny<ArgumentException>(() => d.Write(long.MaxValue - 100, new byte[512]));
                }
                Assert.Equal(4096, cow.OverlayBytes);
            }
            Assert.Equal(8192, new FileInfo(path).Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A disk need not be whole blocks of the overlay's: part of its last one is written like any other.</summary>
    [Fact]
    public void An_overlay_writes_into_a_short_last_block()
    {
        var cow = new CowDisk(new MemoryDisk([.. Enumerable.Repeat((byte)7, 4096 + 1024)], readOnly: true));
        cow.Write(4096, new byte[512]);
        var back = new byte[1024];
        cow.Read(4096, back);
        Assert.Equal(0, back[0]);
        Assert.Equal(7, back[512]);
    }
}
