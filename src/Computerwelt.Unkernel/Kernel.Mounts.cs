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

    /// <summary>The guest's root as a host file system (GuestRoot.cs): the configured one, or the restore's.</summary>
    IFileSystem? _root;

    /// <summary>A restore resumed a machine already on <see cref="_root"/>.</summary>
    bool _rootRestored;

    /// <summary>The initramfs the kernel booted, which seeds a host root.</summary>
    ReadOnlyMemory<byte>? _initrd;

    /// <summary>
    /// The guest's root file system, when it is a host file system (<see cref="KernelOptions.RootFileSystem"/>,
    /// or the copy a restore took from its snapshot): every file the guest has but /dev, /proc,
    /// /sys and /run. Null when the root is the initramfs in guest memory.
    /// </summary>
    public IFileSystem? RootFileSystem => _root;

    /// <summary>
    /// Drops the guest's cached names, attributes and file pages (<c>echo 2 &gt; /proc/sys/vm/drop_caches</c>,
    /// as root through kwtty), so a change the host made to a mounted or root file system shows at
    /// once instead of within kw9p's 1 s. Files a guest process holds open keep their cache.
    /// </summary>
    public Task DropGuestCachesAsync(CancellationToken cancellationToken = default) => MountTable.DropCachesAsync(cancellationToken);

    void StartBootMounts()
    {
        IReadOnlyList<MountSpec> list = _restMounts ?? _opts.Mounts;
        IFileSystem? root = _rootRestored ? null : _root;
        if (list.Count > 0 || root is not null) MountTable.MountAll(list, root, _initrd);
    }

    /// <summary>The constructor's part: the vsock device's snapshot hooks (instance.ts: vsock.onSave, vsock.hostBusy) and the restore.</summary>
    void InitMounts()
    {
        VsockDev.OnSave = () => _mountTable?.Save() is { } m ? MountTable.ToJson(m) : null;
        VsockDev.HostBusy = () => _mountTable?.SnapshotBusy() ?? "";
        OnRestore += RestoreMounts;
        _root = _opts.RootFileSystem;
        if (_root is not null && !_opts.Vsock) throw new ArgumentException("KernelOptions.RootFileSystem needs the vsock device (9p and kwtty run over it)", nameof(KernelOptions));
        // At the snapshot point (every guest task parked, the 9p server quiet): a copy of the root's files.
        OnSnapshot += snap =>
        {
            if (_mountTable?.Root is { } r) snap.HostRoot = GuestRoot.Copy(r.FileSystem);
        };
    }

    /// <summary>
    /// A restore, before the kernel runs (instance.ts restoreMounts()): serve the snapshot's
    /// mounts again from <see cref="KernelOptions.Mounts"/> and tell the kernel to keep their
    /// connections. Throws a <see cref="SnapshotException"/> when a saved mount is not given.
    /// </summary>
    void RestoreMounts(KernelSnapshot s)
    {
        MountsSnapshot? saved = MountTable.FromJson(s.Devices["vsock"]?["mounts"]);
        bool savedRoot = false;
        foreach (MountSnapshot m in saved?.Mounts ?? []) savedRoot |= m.Path == "/";
        IReadOnlyList<MountSpec> given = _opts.Mounts;
        if (savedRoot)
        {
            _root ??= s.HostRoot is { } copy ? GuestRoot.Copy(copy)
                : throw new SnapshotException("snapshot: the machine's root is a host file system, which this machine is not given (RootFileSystem), and the snapshot carries no copy of it (it was decoded)");
            _rootRestored = true;
            given = [.. given, new MountSpec("/", _root)];
        }
        else if (_root is not null)
            throw new SnapshotException("snapshot: the machine's root is in guest memory; a restore cannot move it to a host file system (RootFileSystem)");
        if (MountTable.Mismatch(saved, given) is { } why) throw new SnapshotException("snapshot: " + why);
        if (saved is not { Mounts.Count: > 0 }) return;
        try
        {
            // The file systems are in-process: serving the sessions again does not wait on the guest.
            (HashSet<(uint, uint)> keep, IReadOnlyList<MountSpec> rest) = MountTable.RestoreAsync(saved, given).GetAwaiter().GetResult();
            VsockDev.Keep = keep;
            _restMounts = rest;
        }
        catch (Exception e) when (e is MountException or VsockException)
        {
            throw new SnapshotException("snapshot: host file systems: " + e.Message);
        }
    }
}
