using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

// Host file systems in the guest (Mounts.cs): the kernel's half of
// mounts.ts, as instance.ts wires it (vm.mount(), vm.mounts).
public sealed partial class Kernel
{
    MountTable? _mountTable;

    internal MountTable MountTable
    {
        get
        {
            MountTable? t = Volatile.Read(ref _mountTable);
            if (t is not null) return t;
            Interlocked.CompareExchange(ref _mountTable, new MountTable(this), null);
            return _mountTable!;
        }
    }

    /// <summary>The file systems the guest has mounted from this host now, by guest path.</summary>
    public IReadOnlyDictionary<string, Mount> Mounts => _mountTable?.Mounts ?? new Dictionary<string, Mount>();

    /// <summary>
    /// Mounts <paramref name="fileSystem"/> at the guest path <paramref name="path"/>: serves it
    /// over 9p on vsock and runs the guest's kw9p (as root, through kwtty). Completes once the
    /// guest has it mounted; throws a <see cref="MountException"/> otherwise.
    /// </summary>
    public Task<Mount> MountAsync(string path, IFileSystem fileSystem, MountOptions? options = null, CancellationToken cancellationToken = default) =>
        MountTable.MountAsync(path, fileSystem, options, cancellationToken);

    /// <summary>An exec waits for the boot mounts, and fails with the first that failed.</summary>
    Task<GuestExecResult> AfterMounts(Func<Task<GuestExecResult>> exec) => _mountTable is { } t ? t.Gate(exec) : exec();

    void StartBootMounts()
    {
        if (_opts.Mounts.Count > 0) MountTable.MountAll(_opts.Mounts);
    }
}
