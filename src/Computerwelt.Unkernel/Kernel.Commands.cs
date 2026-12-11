namespace Computerwelt.Unkernel;

// Host commands (Commands.cs): the kernel's half of commands.ts, as
// instance.ts wires it (createKernel({ commands }), vm.addCommand(),
// vm.removeCommand(), vm.commands).
public sealed partial class Kernel
{
    HostCommandTable? _commandTable;
    GuestFileServers? _guestFileServers;

    /// <summary>The kwwasi file servers host commands reach the guest's files through (GuestFileSystem.cs).</summary>
    internal GuestFileServers GuestFileServers
    {
        get
        {
            GuestFileServers? s = Volatile.Read(ref _guestFileServers);
            if (s is not null) return s;
            if (Interlocked.CompareExchange(ref _guestFileServers, new GuestFileServers(this), null) is null)
                _ = Exited.ContinueWith(_ => _guestFileServers!.Shutdown(), TaskScheduler.Default);
            return _guestFileServers!;
        }
    }

    internal HostCommandTable CommandTable
    {
        get
        {
            HostCommandTable? t = Volatile.Read(ref _commandTable);
            if (t is not null) return t;
            Interlocked.CompareExchange(ref _commandTable, new HostCommandTable(this), null);
            return _commandTable!;
        }
    }

    /// <summary>The host commands the guest has now, by name.</summary>
    public IReadOnlyDictionary<string, HostCommand> Commands => _commandTable?.Commands ?? new Dictionary<string, HostCommand>();

    /// <summary>
    /// Adds a host command: from now on a guest process that runs <paramref name="name"/> (a
    /// link in <c>/run/kw/bin</c>, first on PATH) calls <paramref name="handler"/>. Completes once
    /// the guest has the link (<c>kwbox cmd sync</c>, run as root through kwtty); a name already
    /// there just gets the new handler. Throws a <see cref="HostCommandException"/> (EINVAL for a
    /// bad name, ENODEV without vsock, ENOENT without kwbox in the guest, ETIMEDOUT).
    /// </summary>
    public Task AddCommandAsync(string name, HostCommand handler, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        CommandTable.AddAsync(name, handler, timeout, cancellationToken);

    /// <summary>Removes a host command and its link in the guest. A guest process running it goes on.</summary>
    public Task RemoveCommandAsync(string name, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _commandTable is { } t ? t.RemoveAsync(name, timeout, cancellationToken) : Task.CompletedTask;

    /// <summary>
    /// <see cref="KernelOptions.Commands"/>, once the kernel runs (instance.ts startCommands()).
    /// With a restore, the snapshot's links are replaced by these: commands are host state,
    /// which a snapshot does not carry.
    /// </summary>
    void StartBootCommands()
    {
        if (_opts.Commands.Count > 0) CommandTable.AddAll(_opts.Commands, _mountTable?.Boot);
    }
}
