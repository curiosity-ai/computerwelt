using System.Runtime.InteropServices;

namespace Computerwelt.Emulation.Bash;

/// <summary>
/// The type of a host file as the host's kernel reports it, for <see cref="RealFileSystem"/>.
/// </summary>
/// <remarks>
/// <para>
/// .NET folds FIFOs, sockets and devices into "a file", and nothing public tells them apart.
/// The difference matters to a sandbox: opening a FIFO blocks until a writer appears and a
/// device can be read forever. So the type is asked of the kernel: <c>statx</c> on Linux,
/// whose structure has one layout on every architecture, and <c>stat</c> on macOS, whose
/// mode sits at the same offset on both of its architectures.
/// </para>
/// <para>
/// Elsewhere — Windows, which has no such files under a directory, and platforms not
/// listed — the answer is unknown and the caller proceeds as before.
/// </para>
/// </remarks>
internal static class HostFileType
{
    /// <summary>The <c>S_IFMT</c> value of a regular file.</summary>
    public const int Regular = 0x8000;

    private const int TypeMask = 0xF000;
    private const int AtCurrentDirectory = -100;
    private const uint StatxType = 0x1;
    private const int StatxModeOffset = 28;
    private const int MacModeOffset = 4;

    /// <summary>The file type bits of <paramref name="hostPath"/>'s mode, following links; null when unknown.</summary>
    public static int? Of(string hostPath)
    {
        try
        {
            var buffer = new byte[256];

            if (OperatingSystem.IsLinux())
            {
                return statx(AtCurrentDirectory, hostPath, 0, StatxType, buffer) == 0
                    ? BitConverter.ToUInt16(buffer, StatxModeOffset) & TypeMask
                    : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                return stat(hostPath, buffer) == 0
                    ? BitConverter.ToUInt16(buffer, MacModeOffset) & TypeMask
                    : null;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // A libc without the call: unknown, as on any other platform.
        }

        return null;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int statx(
        int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "stat")]
    private static extern int stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer);
}
