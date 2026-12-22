using System.Reflection;
using Computerwelt.Emulation.Bash;
using Computerwelt.Containers.Docker;

namespace Computerwelt.Containers.Tests;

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
    public async Task AWriteWhoseEndWraps_IsRefusedAsTooBig()
    {
        var memory = new InMemoryFileSystem();
        await memory.CreateDirectoryAsync("/work", false);
        await memory.WriteFileAsync("/work/f", new byte[] { 1, 2, 3 });
        var view = new SubtreeFileSystem(WholeFiles.Over(memory), VPath.Parse("/work"));

        var e = await Assert.ThrowsAsync<FileSystemException>(async () => await view.WriteAtAsync("/f", long.MaxValue - 1, new byte[16]));

        Assert.Equal(FileSystemErrorKind.QuotaExceeded, e.FsKind);
        Assert.Equal([1, 2, 3], await memory.ReadFileAsync("/work/f"));
    }

    /// <summary>An image is unpacked under the store's limits, not the shell's: a real one holds more directories than a script may make.</summary>
    [Fact]
    public async Task AnImageMayHoldMoreDirectoriesThanAScript()
    {
        string dir = Directory.CreateTempSubdirectory("cw-dirs-").FullName;
        try
        {
            var fs = new InMemoryFileSystem(new ImageStore(dir).RootFileSystemLimits);
            for (int i = 0; i <= FsLimits.Default.MaxDirectories; i++) await fs.CreateDirectoryAsync($"/d{i}", false);
            Assert.True(fs.GetUsage().DirectoryCount > FsLimits.Default.MaxDirectories);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
