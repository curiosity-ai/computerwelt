// The snapshot part of the facade: save the machine, resume it, fork it
// (KernelSnapshots.cs, Snapshot.cs).
namespace Computerwelt.Unkernel;

public sealed partial class LinuxSandbox
{
    /// <summary>
    /// Saves the machine (<see cref="Kernel.SnapshotAsync"/>), booting it
    /// first if it has not booted. Without <see cref="SnapshotOptions.Stop"/>
    /// or a commit it runs on; resume the snapshot with
    /// <see cref="LinuxSandboxBuilder.FromSnapshot"/> or <see cref="Fork"/>.
    /// Programs running at the snapshot point are saved too, but their
    /// connections to this host (an exec in progress) are reset in a restored machine.
    /// A refusal for packets still in flight at the snapshot point (an exec
    /// that just ended) is retried a few times.
    /// </summary>
    public async Task<KernelSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await k.SnapshotAsync(options, cancellationToken).ConfigureAwait(false);
            }
            catch (SnapshotException e) when (e.InFlight && attempt < 5)
            {
                await Task.Delay(20 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// <paramref name="count"/> machines resumed from <paramref name="snapshot"/>,
    /// with this sandbox's limits, environment, working directory and user:
    /// each with its own memory and its own copy-on-write disks
    /// (<see cref="KernelSnapshot.ForkDisks"/>). They boot on first use.
    /// </summary>
    public LinuxSandbox[] Fork(KernelSnapshot snapshot, int count)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var forks = new LinuxSandbox[count];
        // Host commands are host state, not in the snapshot: a fork gets this sandbox's as they are now.
        // A host root is not shared: each fork takes a copy of the one the snapshot carries.
        IReadOnlyDictionary<string, HostCommand> commands = _kernel is { Result: null } k ? k.Commands : _kernelOptions.Commands;
        for (int i = 0; i < count; i++)
            forks[i] = new LinuxSandbox(_kernelOptions with { Restore = snapshot, Cpus = 0, Disks = snapshot.ForkDisks(), Commands = commands, RootFileSystem = null }, _limits, _env, _cwd, _user, []);
        return forks;
    }

    /// <summary>
    /// Snapshots this machine, which runs on, and returns <paramref name="count"/>
    /// machines resumed from that point (<see cref="Fork(KernelSnapshot, int)"/>).
    /// </summary>
    public async Task<LinuxSandbox[]> ForkAsync(int count, CancellationToken cancellationToken = default)
    {
        KernelSnapshot snap = await SnapshotAsync(null, cancellationToken).ConfigureAwait(false);
        return Fork(snap, count);
    }

    /// <summary>
    /// Takes over a detachable terminal as a snapshot recorded it
    /// (<see cref="KernelSnapshot.Ttys"/>), typically in a machine resumed
    /// from that snapshot, at its saved size unless the options give one.
    /// Under the sandbox's limits, as <see cref="OpenTerminalAsync"/>.
    /// </summary>
    public async Task<GuestPty> AttachTerminalAsync(TtySessionSnapshot session, GuestAttachOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        Kernel k = await Ready(cancellationToken).ConfigureAwait(false);
        options ??= new GuestAttachOptions();
        options = options with { MaxOutputBytes = MinOutput(options.MaxOutputBytes), Timeout = MinTimeout(options.Timeout) };
        return await Kwtty.AttachPtyAsync(k.Vsock, session, options, cancellationToken).ConfigureAwait(false);
    }
}
