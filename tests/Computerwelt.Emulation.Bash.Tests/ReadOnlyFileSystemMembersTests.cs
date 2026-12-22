using System.Reflection;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>Every change <see cref="ReadOnlyFileSystem"/> can be asked for is refused, members added later included.</summary>
public sealed class ReadOnlyFileSystemMembersTests
{
    /// <summary>The members that change something: a change answers nothing, so it returns a bare <see cref="ValueTask"/>.</summary>
    public static TheoryData<string> Changes() =>
        [.. typeof(IFileSystem).GetMethods().Concat(typeof(IRandomAccessFileSystem).GetMethods())
            .Where(static m => m.ReturnType == typeof(ValueTask))
            .Select(static m => m.Name)];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task A_change_is_refused_and_reaches_nothing(string member)
    {
        var inner = new InMemoryFileSystem();
        await inner.WriteFileAsync("/f", "content"u8.ToArray());
        var before = inner.GetUsage();
        IRandomAccessFileSystem fs = new ReadOnlyFileSystem(inner);

        var method = typeof(IFileSystem).GetMethod(member) ?? typeof(IRandomAccessFileSystem).GetMethod(member)!;
        var arguments = method.GetParameters().Select(static p => p.ParameterType switch
        {
            var t when t == typeof(VPath) => VPath.Parse("/f"),
            var t when t == typeof(string) => "target",
            var t when t == typeof(bool) => true,
            var t when t == typeof(ReadOnlyMemory<byte>) => new ReadOnlyMemory<byte>([1]),
            var t => (object?)Activator.CreateInstance(t),
        }).ToArray();

        var error = await Assert.ThrowsAsync<FileSystemException>(async () => await (ValueTask)method.Invoke(fs, arguments)!);
        Assert.Equal(FileSystemErrorKind.ReadOnly, error.FsKind);
        Assert.Equal("content"u8.ToArray(), await inner.ReadFileAsync("/f"));
        Assert.Equal(before, inner.GetUsage());
    }

    [Fact]
    public void The_changes_are_the_ones_known() => Assert.Equal(11, Changes().Count);
}
