using System.Buffers.Binary;
using System.Text;
using Computerwelt.Containers;
using Computerwelt.Unkernel;
using Xunit;

namespace Computerwelt.Containers.Tests;

/// <summary>A container snapshot is input: its header is bounded and checked before use.</summary>
public sealed class ContainerSnapshotTests
{
    static MemoryStream Header(uint length, byte[] body)
    {
        var s = new MemoryStream();
        s.Write(Encoding.ASCII.GetBytes("CWCSNAP1"));
        Span<byte> u32 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(u32, length);
        s.Write(u32);
        s.Write(body);
        s.Position = 0;
        return s;
    }

    [Fact]
    public void A_header_claiming_gigabytes_is_refused_before_anything_is_allocated()
    {
        var e = Assert.Throws<SnapshotException>(() => ContainerSnapshot.Decode(Header(uint.MaxValue, [])));
        Assert.Contains("at most", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_header_cut_short_is_a_snapshot_error()
    {
        Assert.Throws<SnapshotException>(() => ContainerSnapshot.Decode(Header(100, Encoding.UTF8.GetBytes("{}"))));
    }

    [Fact]
    public void A_header_that_is_not_json_is_a_snapshot_error()
    {
        byte[] body = Encoding.UTF8.GetBytes("{not json");
        Assert.Throws<SnapshotException>(() => ContainerSnapshot.Decode(Header((uint)body.Length, body)));
    }

    [Fact]
    public void A_host_name_is_not_an_option()
    {
        Assert.Throws<ArgumentException>(() => Container.Create("alpine").WithHostname("-F"));
        Container.Create("alpine").WithHostname("a-b.c");
    }
}
