using System.Buffers.Binary;
using System.Text;

namespace Computerwelt.Unkernel.Tests;

/// <summary>What the host reads in and adds to the kernel's command line, and kwwasi's START frame.</summary>
public class CmdlineTests
{
    [Theory]
    [InlineData("", 16, "kw.cache=16")]
    [InlineData("console=hvc0", null, "console=hvc0")]
    [InlineData("console=hvc0", 9, "console=hvc0 kw.cache=9")]
    [InlineData("console=hvc0 -- sh", 24, "console=hvc0 kw.cache=24 -- sh")]
    [InlineData("console=hvc0 --", 24, "console=hvc0 kw.cache=24 --")]
    [InlineData("-- sh", 24, "kw.cache=24 -- sh")]
    public void CodeCacheMiB_IsAddedBeforeInitsArguments(string cmdline, int? mib, string expected) =>
        Assert.Equal(expected, Kernel.WithCodeCache(cmdline, mib));

    [Theory]
    [InlineData(8)]
    [InlineData(25)]
    public void CodeCacheMiB_OutOfRange_IsRefused(int mib) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Kernel.WithCodeCache("", mib));

    [Theory]
    [InlineData("", 9)]
    [InlineData("kw.cache=16", 16)]
    [InlineData("kw.cache=16 kw.cache=12", 12)]
    [InlineData("kw.cache=16 kw.cache=99", 16)]
    [InlineData("kw.cache=x -- kw.cache=20", 9)]
    public void CodeCacheOf_IsTheLastTheKernelTakes(string cmdline, int mib) => Assert.Equal(mib, Kernel.CodeCacheOf(cmdline));

    [Theory]
    [InlineData("", int.MaxValue)]
    [InlineData("nosmp", 1)]
    [InlineData("maxcpus=2", 2)]
    [InlineData("maxcpus=0", 1)]
    [InlineData("maxcpus=4 nr_cpus=3", 3)]
    [InlineData("-- maxcpus=2", int.MaxValue)]
    public void CmdlineMaxCpus_ReadsWhatTheKernelWillStart(string cmdline, int cpus) => Assert.Equal(cpus, Kernel.CmdlineMaxCpus(cmdline));

    static byte[] Start(uint version, string[] argv, string[] env)
    {
        var b = new List<byte>();
        void U32(uint v)
        {
            Span<byte> x = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(x, v);
            b.AddRange(x);
        }
        U32(version);
        U32((uint)argv.Length);
        U32((uint)env.Length);
        while (b.Count < 104) b.Add(0);
        foreach (string s in argv.Concat(env))
        {
            U32((uint)Encoding.UTF8.GetByteCount(s));
            b.AddRange(Encoding.UTF8.GetBytes(s));
        }
        return [.. b];
    }

    [Fact]
    public void AStartFrame_GivesTheToken_FromItsEnvironmentAlone()
    {
        Assert.Equal("t0k", GuestFileServers.TokenOf(Start(12, ["/x", "KW_GUESTFS=argv"], ["A=b", "KW_GUESTFS=t0k"])));
        Assert.Null(GuestFileServers.TokenOf(Start(12, ["KW_GUESTFS=argv"], ["A=b"])));
        Assert.Null(GuestFileServers.TokenOf(Start(11, [], ["KW_GUESTFS=t0k"])));
        byte[] whole = Start(12, ["/x"], ["KW_GUESTFS=t0k"]);
        for (int n = 0; n < whole.Length; n++) Assert.Null(GuestFileServers.TokenOf(whole.AsSpan(0, n)));
        BinaryPrimitives.WriteUInt32LittleEndian(whole.AsSpan(104), uint.MaxValue);
        Assert.Null(GuestFileServers.TokenOf(whole));
    }
}
