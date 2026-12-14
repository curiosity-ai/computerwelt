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
}
