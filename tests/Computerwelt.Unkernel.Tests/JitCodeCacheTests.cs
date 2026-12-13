namespace Computerwelt.Unkernel.Tests;

/// <summary>
/// The JIT code cache lets a module skip validation only when one with the same bytes passed it:
/// its entry is made before the first is validated, so a module that failed must not make the
/// next one with its bytes go unvalidated (the bytes are the guest's, and the cache is process-wide).
/// </summary>
public class JitCodeCacheTests
{
    [Fact]
    public void Equal_bytes_skip_validation_only_after_a_module_of_them_passed_it()
    {
        var cache = new JitCodeCache();
        byte[] bytes = [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0xff];
        Assert.NotNull(cache.Get(bytes, out bool seen));
        Assert.False(seen);
        // Its validation failed (nothing marked it): the next copy is validated too.
        Assert.NotNull(cache.Get((byte[])bytes.Clone(), out seen));
        Assert.False(seen);
        cache.MarkValidated(bytes);
        Assert.NotNull(cache.Get((byte[])bytes.Clone(), out seen));
        Assert.True(seen);
        // Other bytes are not covered by it.
        byte[] other = [.. bytes[..^1], 0xfe];
        cache.Get(other, out seen);
        Assert.False(seen);
    }
}
