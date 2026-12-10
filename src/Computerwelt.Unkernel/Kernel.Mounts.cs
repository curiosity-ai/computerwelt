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

    /// <summary>An exec waits for the boot mounts and the boot commands, and fails with the first that failed.</summary>
    Task<GuestExecResult> AfterMounts(Func<Task<GuestExecResult>> exec)
    {
        Func<Task<GuestExecResult>> run = _commandTable is { } c ? () => c.Gate(exec) : exec;
        return _mountTable is { } t ? t.Gate(run) : run();
    }

    /// <summary>The boot mounts a restore left to mount (those not in the snapshot); null without a restore.</summary>
    IReadOnlyList<MountSpec>? _restMounts;

    void StartBootMounts()
    {
        IReadOnlyList<MountSpec> list = _restMounts ?? _opts.Mounts;
        if (list.Count > 0) MountTable.MountAll(list);
    }

    /// <summary>The constructor's part: the vsock device's snapshot hooks (instance.ts: vsock.onSave, vsock.hostBusy) and the restore.</summary>
    void InitMounts()
    {
        VsockDev.OnSave = () => _mountTable?.Save() is { } m ? MountTable.ToJson(m) : null;
        VsockDev.HostBusy = () => _mountTable?.SnapshotBusy() ?? "";
        OnRestore += RestoreMounts;
    }

    /// <summary>
    /// A restore, before the kernel runs (instance.ts restoreMounts()): serve the snapshot's
    /// mounts again from <see cref="KernelOptions.Mounts"/> and tell the kernel to keep their
    /// connections. Throws a <see cref="SnapshotException"/> when a saved mount is not given.
    /// </summary>
    void RestoreMounts(KernelSnapshot s)
    {
        MountsSnapshot? saved = MountTable.FromJson(s.Devices["vsock"]?["mounts"]);
        if (MountTable.Mismatch(saved, _opts.Mounts) is { } why) throw new SnapshotException("snapshot: " + why);
        if (saved is not { Mounts.Count: > 0 }) return;
        try
        {
            // The file systems are in-process: serving the sessions again does not wait on the guest.
            (HashSet<(uint, uint)> keep, IReadOnlyList<MountSpec> rest) = MountTable.RestoreAsync(saved, _opts.Mounts).GetAwaiter().GetResult();
            VsockDev.Keep = keep;
            _restMounts = rest;
        }
        catch (Exception e) when (e is MountException or VsockException)
        {
            throw new SnapshotException("snapshot: host file systems: " + e.Message);
        }
    }
}
