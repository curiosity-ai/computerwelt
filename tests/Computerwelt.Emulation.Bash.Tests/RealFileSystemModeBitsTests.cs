using System.Text;
using Xunit;

namespace Computerwelt.Emulation.Bash.Tests;

/// <summary>
/// A script never makes a set-user-ID or set-group-ID file on the host: one it wrote and marked so
/// would run as this process's user for anyone on the host who can execute it.
/// </summary>
public sealed class RealFileSystemModeBitsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cw-realfs-mode-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Chmod_keeps_permissions_and_the_sticky_bit_but_never_setuid_or_setgid()
    {
        if (OperatingSystem.IsWindows()) return;
        var bash = Bash.CreateBuilder().WithFileSystem(new RealFileSystem(_root, RealFileSystemMode.ReadWrite)).Build();
        ExecResult r = await bash.ExecAsync("printf x > /x; chmod 6755 /x; mkdir /d; chmod 3777 /d");
        Assert.Equal(0, r.ExitCode);
        UnixFileMode file = File.GetUnixFileMode(Path.Combine(_root, "x"));
        UnixFileMode dir = File.GetUnixFileMode(Path.Combine(_root, "d"));
        Assert.False(file.HasFlag(UnixFileMode.SetUser) || file.HasFlag(UnixFileMode.SetGroup), file.ToString());
        Assert.True(file.HasFlag(UnixFileMode.UserExecute) && file.HasFlag(UnixFileMode.OtherRead), file.ToString());
        Assert.False(dir.HasFlag(UnixFileMode.SetGroup), dir.ToString());
        Assert.True(dir.HasFlag(UnixFileMode.StickyBit), dir.ToString());
        // An overwrite keeps the file's mode, still without the bits.
        Assert.Equal(0, (await bash.ExecAsync("printf y > /x")).ExitCode);
        Assert.False(File.GetUnixFileMode(Path.Combine(_root, "x")).HasFlag(UnixFileMode.SetUser));
        Assert.Equal("y", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(_root, "x"))));
    }
}
