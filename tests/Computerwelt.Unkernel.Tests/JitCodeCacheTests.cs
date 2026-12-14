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

    static byte[] Module(int size, int n)
    {
        byte[] b = new byte[size];
        BitConverter.TryWriteBytes(b, n);
        return b;
    }

    /// <summary>
    /// The cache is shared by every kernel in the process and fed the guest's bytes: it keeps at most
    /// MaxBytes and MaxEntries, and what goes first is what never passed validation.
    /// </summary>
    [Fact]
    public void The_cache_is_bounded_and_evicts_unvalidated_modules_first()
    {
        var cache = new JitCodeCache();
        byte[] kept = Module(4096, -1);
        Assert.NotNull(cache.Get(kept, out _));
        cache.MarkValidated(kept);

        // A guest writing modules it never runs (none validated): far more than the cap.
        for (int i = 0; i < 200; i++) Assert.NotNull(cache.Get(Module(1 << 20, i), out bool seen));
        Assert.True(cache.Bytes <= JitCodeCache.MaxBytes, cache.Bytes.ToString());
        // The validated module outlived them.
        Assert.NotNull(cache.Get((byte[])kept.Clone(), out bool keptSeen));
        Assert.True(keptSeen);

        // Validated modules are kept least recently used first: kept was used last, so it outlives older ones too.
        for (int i = 0; i < 70; i++)
        {
            byte[] m = Module(1 << 20, 1000 + i);
            cache.Get(m, out _);
            cache.MarkValidated(m);
            if (i % 8 == 0) cache.Get((byte[])kept.Clone(), out _);
        }
        Assert.True(cache.Bytes <= JitCodeCache.MaxBytes);
        cache.Get((byte[])kept.Clone(), out keptSeen);
        Assert.True(keptSeen);
        // The oldest of them is gone: its bytes must be validated again.
        cache.Get(Module(1 << 20, 1000), out bool oldSeen);
        Assert.False(oldSeen);

        // The count is capped as well.
        var small = new JitCodeCache();
        for (int i = 0; i < JitCodeCache.MaxEntries + 100; i++) small.Get(Module(16, i), out _);
        Assert.Equal(JitCodeCache.MaxEntries, small.Count);
        // A module larger than any the cache keeps is not kept.
        Assert.Null(small.Get(new byte[JitCodeCache.MaxBytes / 16 + 1], out _));
    }
}
