using System.Reflection;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel.NineP;

namespace Computerwelt.Unkernel.Tests;

/// <summary>Writes through a file system that only takes files whole, at offsets chosen so that their end wraps.</summary>
public class WholeFileWriteTests
{
    /// <summary>An <see cref="IFileSystem"/> and nothing more: block operations are the caller's to make.</summary>
    public class WholeFiles : DispatchProxy
    {
        IFileSystem _inner = null!;

        public static IFileSystem Over(IFileSystem inner)
        {
            IFileSystem fs = Create<IFileSystem, WholeFiles>();
            ((WholeFiles)(object)fs)._inner = inner;
            return fs;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Invoke(_inner, args);
    }

    [Fact]
    public async Task AWriteWhoseEndWraps_IsTooBig()
    {
        var memory = new InMemoryFileSystem();
        await memory.WriteFileAsync("/f", new byte[] { 1, 2, 3 });
        foreach (IFileSystem fs in new[] { memory, WholeFiles.Over(memory) })
        {
            var backend = new P9Backend(fs, _ => { });
            P9File f = await backend.Open("/f", read: true, write: true, truncate: false, append: false);
            var e = await Assert.ThrowsAsync<P9Exception>(async () => await backend.Write(f, long.MaxValue - 1, new byte[16]));
            Assert.Equal(P9.EFBIG, backend.Errno("write", e));
        }
        Assert.Equal([1, 2, 3], await memory.ReadFileAsync("/f"));
    }
}
