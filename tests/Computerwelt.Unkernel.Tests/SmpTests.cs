using System.Security.Cryptography;

namespace Computerwelt.Unkernel.Tests;

public class SmpModuleTests
{
    [Fact]
    public void BundledKernel_CarriesTheSmpKernel_AsUpstreamDerivesIt()
    {
        KernelModule up = KernelModules.Bundled;
        Assert.True(up.HasSmpPatch);
        Assert.False(up.IsSmp);
        KernelModule smp = up.Smp!;
        Assert.True(smp.IsSmp);
        Assert.True(smp.IsSharedMemory);
        Assert.False(smp.IsMemory64);
        Assert.Same(smp, up.Smp);
        Assert.Same(smp, smp.Smp);
        // What js/core/kpatch.ts smpKernelFromBundle makes of the pinned bundle (0.3.0-261208-e33fa0c).
        Assert.Equal("eb96c54d2a0bc77cf40681dd35ba35fab7f95b76a37b3678c8702f0ef27b05ea",
            Convert.ToHexStringLower(SHA256.HashData(smp.WireBytes)));
        Assert.Equal(up.BundledCmdline, smp.BundledCmdline);
    }
}
