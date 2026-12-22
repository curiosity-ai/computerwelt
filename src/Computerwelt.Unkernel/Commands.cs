// Port of js/core/commands.ts: host commands, functions of the host that the
// guest runs as programs (KernelOptions.Commands, Kernel.AddCommandAsync,
// LinuxSandboxBuilder.WithBuiltin). The reverse of kwtty (Tty.cs), where the
// host runs a guest program.
//
// In the guest each command is a link /run/kw/bin/NAME to kwbox, which runs
// kwcmd under any name but its own (guest/src/kwcmd.c, kwbox.c; the
// directory is first on PATH), made by `kwbox cmd sync NAME...`, which this
// runs through kwtty (as root) whenever the commands change. A guest process
// that runs NAME is kwcmd under that name: a normal process with its own pid,
// arguments, stdio and exit status, which connects to vsock port 1020 here
// and relays. The handler runs on the thread pool, once per guest process.
//
// Wire format: kwtty's frames (u8 type, u8 flags, u16 length, payload;
// little-endian). Guest -> host: ARG (10: one argument, the name first),
// ENV (11: KEY=VALUE), then START (1: u16 version, u16 ttys (bit 0 stdin, 1
// stdout, 2 stderr), u16 rows, cols, u32 pid, uid, gid, the working
// directory), DATA (2: stdin) or EOF (7: stdin ended), one per STDIN. Host
// -> guest: STDIN (9: read stdin once), DATA (2: stdout), STDERR (8),
// EXIT (4: u8 how (0 exit, 1 signal), u8 status, a signal's name without
// "SIG"), ERROR (5: a message; the guest exits 127). kwcmd catches no
// signal: when the guest process is killed the connection ends, and the
// handler's cancellation token fires.
//
// What the guest sends is a claim, not a credential: any guest process can
// connect to port 1020 and say any name, arguments, cwd, pid or uid (the pid
// and the user come from the guest kernel instead). What it
// cannot do is make the host run anything the host did not register: a name
// not in the table is answered with ERROR, and the links `kwbox cmd sync`
// makes are only a convenience (a guest that makes its own runs nothing new).
using System.Buffers.Binary;
using System.Text;
using Computerwelt.Emulation.Bash;

namespace Computerwelt.Unkernel;

/// <summary>
/// A host command (commands.ts HostCommand): called once per guest process that runs it.
/// What it returns ends that process (<see cref="HostCommandResult"/>: an exit status, or
/// a signal). A throw prints <c>NAME: message</c> on the process's stderr and exits 1.
/// </summary>
public delegate ValueTask<HostCommandResult> HostCommand(HostCommandContext context);

/// <summary>How a host command ends its guest process: an exit status (0 to 255), or death by a signal.</summary>
public readonly record struct HostCommandResult
{
    HostCommandResult(int exitCode, string? signal)
    {
        ExitCode = exitCode;
        Signal = signal;
    }

    /// <summary>The exit status (0 to 255; a larger number is taken modulo 256, as a process's).</summary>
    public int ExitCode { get; }

    /// <summary>The signal the process dies by ("TERM", one of <see cref="Kwtty.Signals"/>), or null for an exit.</summary>
    public string? Signal { get; }

    /// <summary>Status 0.</summary>
    public static HostCommandResult Success => default;

    /// <summary>Exit with <paramref name="exitCode"/> (modulo 256).</summary>
    public static HostCommandResult Exit(int exitCode) => new(exitCode & 0xff, null);

    /// <summary>
    /// Die by <paramref name="signal"/> ("SIGTERM" or "TERM"), as the parent then sees it (a
    /// shell's <c>$?</c> is 128 + its number).
    /// </summary>
    public static HostCommandResult Killed(string signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        string s = signal.StartsWith("SIG", StringComparison.Ordinal) ? signal[3..] : signal;
        if (Array.IndexOf(Kwtty.Signals, s) < 0) throw new ArgumentException($"unknown signal \"{signal}\"", nameof(signal));
        return new(0, s);
    }

    /// <summary>Exit with <paramref name="exitCode"/> (modulo 256).</summary>
    public static implicit operator HostCommandResult(int exitCode) => Exit(exitCode);
}

/// <summary>The user a guest process runs as, read from the guest kernel (<see cref="HostCommandContext.GetUserAsync"/>).</summary>
/// <param name="Uid">Its file-system uid: the effective one, unless the process set another.</param>
/// <param name="Gid">Its file-system gid.</param>
public readonly record struct GuestUser(uint Uid, uint Gid);

/// <summary>What a host command gets: the guest process that runs it (commands.ts HostCommandContext).</summary>
/// <remarks>
/// The pid, the user (<see cref="GetUserAsync"/>) and the file system are the guest kernel's word
/// about the process that opened the connection. The rest is what the process said about itself: a
/// guest program can connect to the command port and claim any argument, environment, directory
/// or terminal. Treat that as input, not as identity.
/// </remarks>
public sealed class HostCommandContext
{
    readonly Kernel _kernel;
    IFileSystem? _fs;

    internal HostCommandContext(Kernel kernel, string name, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, string cwd,
        uint pid, int ttys, int rows, int cols, Stream stdin, Stream stdout, Stream stderr, CancellationToken cancellationToken)
    {
        _kernel = kernel;
        Name = name;
        Arguments = args;
        Environment = env;
        WorkingDirectory = cwd;
        Pid = pid;
        StdinIsTerminal = (ttys & 1) != 0;
        StdoutIsTerminal = (ttys & 2) != 0;
        StderrIsTerminal = (ttys & 4) != 0;
        Rows = rows;
        Columns = cols;
        Stdin = stdin;
        Stdout = stdout;
        Stderr = stderr;
        CancellationToken = cancellationToken;
    }

    /// <summary>The name the command was run by.</summary>
    public string Name { get; }

    /// <summary>Its arguments, without the name.</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>The guest process's environment.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>The guest process's working directory (a guest path).</summary>
    public string WorkingDirectory { get; }

    /// <summary>The guest process's pid, in the guest's initial pid namespace: the one the guest kernel says opened the connection.</summary>
    public uint Pid { get; }

    Task<GuestUser>? _user;
    readonly object _userLock = new();

    /// <summary>
    /// The user the guest process runs as, read from the guest kernel (its /proc entry, by a
    /// file server that runs as root there): never what the process said, which upstream hands on
    /// as <c>uid</c> and <c>gid</c>. Looked up when first asked for, and once: a few round trips to
    /// the guest, and the start of that server for the first command of a kernel that needs it.
    /// Throws a <see cref="HostCommandException"/> (EREMOTE) when it cannot be told: decide nothing by it then.
    /// </summary>
    public Task<GuestUser> GetUserAsync(CancellationToken cancellationToken = default)
    {
        Task<GuestUser> user;
        // The lookup serves every caller: it ends with the guest process, not with one of them.
        lock (_userLock) user = _user ??= LookUpUserAsync();
        return user.WaitAsync(cancellationToken);
    }

    async Task<GuestUser> LookUpUserAsync()
    {
        try
        {
            GuestUser user = await _kernel.GuestFileServers.UserOfAsync(Pid, Name, CancellationToken).ConfigureAwait(false);
            // Gone meanwhile, its pid may have been another process's when it was read.
            CancellationToken.ThrowIfCancellationRequested();
            return user;
        }
        catch (Exception e) when (e is FileSystemException or GuestProcessException or VsockException or IOException)
        {
            throw new HostCommandException("EREMOTE", $"{Name}: the guest process's user is not known: {e.Message}", e);
        }
    }

    /// <summary>The user, where the caller read it already.</summary>
    internal void SetUser(GuestUser user)
    {
        lock (_userLock) _user = Task.FromResult(user);
    }

    /// <summary>Whether the guest process's stdin is a terminal.</summary>
    public bool StdinIsTerminal { get; }

    /// <summary>Whether the guest process's stdout is a terminal.</summary>
    public bool StdoutIsTerminal { get; }

    /// <summary>Whether the guest process's stderr is a terminal.</summary>
    public bool StderrIsTerminal { get; }

    /// <summary>The terminal's rows when the command started (0 without a terminal).</summary>
    public int Rows { get; }

    /// <summary>The terminal's columns when the command started (0 without a terminal).</summary>
    public int Columns { get; }

    /// <summary>
    /// The guest process's stdin, read on demand: the guest reads its stdin once for each read
    /// here (up to 16 KiB), so a command leaves alone what it does not read (a terminal's
    /// typeahead, the rest of a pipe). Reads 0 at end of file, or once the guest process is gone.
    /// </summary>
    public Stream Stdin { get; }

    /// <summary>The guest process's stdout. A write completes once the guest took it, and throws once the process is gone.</summary>
    public Stream Stdout { get; }

    /// <summary>The guest process's stderr, as <see cref="Stdout"/>.</summary>
    public Stream Stderr { get; }

    /// <summary>Cancelled when the guest process is gone before the handler returned (killed, Ctrl-C, a closed pipe, the kernel exited).</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// The guest's files as the guest process sees them. By default (the root in guest memory)
    /// they are reached through the guest itself: on the first access a file server starts in
    /// the guest as that process (its uid, gid, umask, root and mount namespace, read from the
    /// guest kernel rather than taken from the claim), and every call is a system call there,
    /// so permissions are the guest's, any path names what it names for the process (the cwd
    /// is <see cref="WorkingDirectory"/>), and what the command writes the guest reads next.
    /// It ends with the command. With a host root (<see cref="KernelOptions.RootFileSystem"/>)
    /// it is that file system and the mounts at their guest paths instead, read and written on
    /// the host; the guest's caches are dropped before the process exits when it was written.
    /// </summary>
    public IFileSystem FileSystem => _fs ??= _kernel.RootFileSystem is null || !HostRootView ? new GuestFileSystem(_kernel, Pid, Name) : GuestMountView.Of(_kernel);

    /// <summary>
    /// Set before the handler runs, with a host root: the invoking process is root in init's root
    /// and mount namespace, so the host root's own view is what it sees. Any other process (another
    /// user, a chroot, a container) is served by the guest as itself, as without a host root.
    /// </summary>
    internal bool HostRootView { get; set; }

    internal IFileSystem? FileSystemIfOpened => _fs;

    /// <summary>Reads stdin to its end, failing with an <see cref="IOException"/> past <paramref name="maxBytes"/>.</summary>
    public async Task<byte[]> ReadAllStdinAsync(long maxBytes, CancellationToken cancellationToken = default)
    {
        using var all = new MemoryStream();
        byte[] buf = new byte[HostCommandTable.MaxWrite];
        for (;;)
        {
            int n = await Stdin.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
            if (n == 0) return all.ToArray();
            if (all.Length + n > maxBytes) throw new IOException($"standard input is longer than {maxBytes} bytes");
            all.Write(buf, 0, n);
        }
    }
}

/// <summary>A host command that could not be added or removed, with commands.ts's CommandErrorCode.</summary>
public sealed class HostCommandException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>
    /// ENODEV (no vsock device), ENOENT (no kwbox in the guest), EINVAL (not a command name),
    /// EADDRINUSE (vsock port 1020 taken), ETIMEDOUT, ECONNABORTED (the kernel exited),
    /// EREMOTE (the guest failed otherwise).
    /// </summary>
    public string Code { get; } = code;
}

/// <summary>The host commands of one kernel (commands.ts CommandTable).</summary>
internal sealed class HostCommandTable
{
    /// <summary>The host port kwcmd connects to (guest/src/kwcmd.c KWCMD_PORT).</summary>
    internal const uint Port = 1020;

    /// <summary>The protocol version this host speaks.</summary>
    internal const ushort Version = 1;

    internal const byte Start = 1, Data = 2, Exit = 4, Error = 5, Eof = 7, Stderr = 8, Stdin = 9, Arg = 10, Env = 11;
    const int StartSize = 20;

    /// <summary>The most the host puts in one DATA or STDERR frame.</summary>
    internal const int MaxWrite = 16384;

    static readonly TimeSpan BootTimeout = TimeSpan.FromSeconds(120);
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    readonly Kernel _kernel;
    readonly object _gate = new();
    readonly Dictionary<string, HostCommand> _commands = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _syncing = new(1, 1);
    VsockListener? _listener;
    Task? _boot;
    volatile bool _down;

    public HostCommandTable(Kernel kernel)
    {
        _kernel = kernel;
        _ = kernel.Exited.ContinueWith(_ => Shutdown(), TaskScheduler.Default);
    }

    public IReadOnlyDictionary<string, HostCommand> Commands
    {
        get
        {
            lock (_gate) return new Dictionary<string, HostCommand>(_commands, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// A command's name (kwcmd.c valid_name()): a file name of letters, digits and ". _ + -",
    /// not starting with "." or "-", at most 64 bytes, not "kwcmd" or "kwbox" (the guest runs
    /// those names itself).
    /// </summary>
    internal static string CheckName(string name)
    {
        bool ok = name is { Length: > 0 and <= 64 } && name[0] is not ('.' or '-') && name is not ("kwcmd" or "kwbox");
        for (int i = 0; ok && i < name!.Length; i++)
            ok = char.IsAsciiLetterOrDigit(name[i]) || name[i] is '.' or '_' or '+' or '-';
        if (!ok)
            throw new HostCommandException("EINVAL",
                $"command name \"{name}\": 1 to 64 letters, digits, \".\", \"_\", \"+\" or \"-\", not starting with \".\" or \"-\", and not \"kwcmd\" or \"kwbox\"");
        return name!;
    }

    /// <summary><see cref="KernelOptions.Commands"/>, checked before boot (commands.ts parseCommands()).</summary>
    internal static void Check(IReadOnlyDictionary<string, HostCommand> commands, bool vsock)
    {
        foreach ((string name, HostCommand fn) in commands)
        {
            CheckName(name);
            if (fn is null) throw new HostCommandException("EINVAL", $"command {name}: the handler is null");
        }
        if (commands.Count > 0 && !vsock)
            throw new HostCommandException("ENODEV", "KernelOptions.Commands needs the vsock device (kwcmd and kwtty run over it); it was turned off (Vsock = false)");
    }

    /// <summary>Run <paramref name="fn"/> once the boot commands are linked in the guest; throws the <see cref="HostCommandException"/> if that failed.</summary>
    public Task<T> Gate<T>(Func<Task<T>> fn)
    {
        Task? boot = _boot;
        return boot is null || boot.IsCompletedSuccessfully ? fn() : After(boot, fn);

        static async Task<T> After(Task boot, Func<Task<T>> fn)
        {
            await boot.ConfigureAwait(false);
            return await fn().ConfigureAwait(false);
        }
    }

    /// <summary><see cref="KernelOptions.Commands"/> (already checked), once the kernel runs.</summary>
    public void AddAll(IReadOnlyDictionary<string, HostCommand> list, Task? after = null)
    {
        if (list.Count == 0) return;
        Listen();
        lock (_gate)
            foreach ((string name, HostCommand fn) in list) _commands[name] = fn;
        Task boot = after is null ? SyncAsync(BootTimeout, CancellationToken.None) : SyncAfter(after);
        _boot = boot;
        boot.ContinueWith(t => _kernel.Log("[host] " + t.Exception!.InnerException!.Message), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // also given to the execs that waited
    }

    /// <summary>After the boot mounts (the root's pivot moves /run, where the links are): a failed mount is the boot's failure.</summary>
    async Task SyncAfter(Task mounts)
    {
        await mounts.ConfigureAwait(false);
        await SyncAsync(BootTimeout, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task AddAsync(string name, HostCommand handler, TimeSpan? timeout, CancellationToken ct)
    {
        CheckName(name);
        ArgumentNullException.ThrowIfNull(handler);
        Listen();
        bool had;
        lock (_gate)
        {
            had = _commands.ContainsKey(name);
            _commands[name] = handler;
        }
        if (had) return; // the guest has the link already
        try
        {
            await SyncAsync(timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
                if (_commands.TryGetValue(name, out HostCommand? h) && h == handler) _commands.Remove(name);
            throw;
        }
    }

    public async Task RemoveAsync(string name, TimeSpan? timeout, CancellationToken ct)
    {
        lock (_gate)
            if (!_commands.Remove(name) || _down) return;
        await SyncAsync(timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
    }

    void Listen()
    {
        if (!_kernel.VsockDev.Enabled)
            throw new HostCommandException("ENODEV", "host commands need the vsock device, which this kernel has not: it was created with Vsock = false");
        if (_down) throw new HostCommandException("ECONNABORTED", "the kernel exited");
        lock (_gate)
        {
            if (_listener is not null) return;
            try
            {
                _listener = _kernel.Vsock.Listen(Port);
            }
            catch (VsockException e)
            {
                throw new HostCommandException("EADDRINUSE", $"cannot serve host commands on vsock port {Port}: {e.Message}", e);
            }
        }
        _ = AcceptLoop(_listener);
    }

    int _serving;

    /// <summary>Host commands running at once; another connection is reset.</summary>
    const int MaxServing = 256;

    async Task AcceptLoop(VsockListener listener)
    {
        for (;;)
        {
            VsockConnection? conn = await listener.AcceptAsync().ConfigureAwait(false);
            if (conn is null) return;
            if (Interlocked.Increment(ref _serving) > MaxServing)
            {
                Interlocked.Decrement(ref _serving);
                conn.Reset();
                continue;
            }
            // Counted (Kernel.DisposeAsync waits for it), and on the thread pool: this loop goes on.
            bool counted = _kernel.HostWork.TryRun(() => Task.Run(async () =>
            {
                try
                {
                    await new CommandProcess(this, conn).ServeAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _kernel.Log("[host] host command: " + e.Message);
                    conn.Reset();
                }
                finally
                {
                    Interlocked.Decrement(ref _serving);
                }
            }), out _);
            if (!counted) conn.Reset();
        }
    }

    internal Kernel Kernel => _kernel;

    // The pid each live command connection claims, and the processes claiming it.
    readonly Dictionary<uint, List<CommandProcess>> _claims = [];

    /// <summary>
    /// Records that a live connection claims <paramref name="pid"/>. A second claim of a pid
    /// with a guest file server running revokes that server: one of the two is not that process.
    /// </summary>
    internal void Claim(uint pid, CommandProcess p)
    {
        List<CommandProcess> others;
        lock (_claims)
        {
            if (!_claims.TryGetValue(pid, out List<CommandProcess>? list)) _claims[pid] = list = [];
            others = [.. list];
            list.Add(p);
        }
        foreach (CommandProcess o in others) o.RevokeFileSystem($"another host command connection claims pid {pid} too");
    }

    internal void Unclaim(uint pid, CommandProcess p)
    {
        lock (_claims)
            if (_claims.TryGetValue(pid, out List<CommandProcess>? list) && list.Remove(p) && list.Count == 0) _claims.Remove(pid);
    }

    /// <summary>How many live connections claim <paramref name="pid"/>.</summary>
    internal int ClaimCount(uint pid)
    {
        lock (_claims) return _claims.TryGetValue(pid, out List<CommandProcess>? list) ? list.Count : 0;
    }

    internal bool TryGet(string name, out HostCommand handler)
    {
        lock (_gate) return _commands.TryGetValue(name, out handler!);
    }

    /// <summary>Make the guest's links match the table as it is when this sync's turn comes.</summary>
    async Task SyncAsync(TimeSpan timeout, CancellationToken ct)
    {
        await _syncing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_down) throw new HostCommandException("ECONNABORTED", "the kernel exited");
            string[] args;
            lock (_gate)
            {
                args = new string[_commands.Count + 2];
                args[0] = "cmd";
                args[1] = "sync";
                int i = 2;
                foreach (string n in _commands.Keys) args[i++] = n;
            }
            GuestExecResult r;
            try
            {
                r = await Kwtty.ExecAsync(_kernel.Vsock, MountTable.Kwbox, args,
                    new GuestExecOptions { User = "root", WorkingDirectory = "/", ConnectTimeout = timeout, Timeout = timeout }, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                string msg = e.Message;
                string code = (e as GuestProcessException)?.Code ?? "";
                if (_down || code is "ECONNABORTED" or "ECONNRESET") throw new HostCommandException("ECONNABORTED", "host commands: the kernel exited", e);
                if (code == "ETIMEDOUT")
                    throw new HostCommandException("ETIMEDOUT", "host commands: " + (msg.Contains("timeout", StringComparison.Ordinal) ? msg
                        : $"no answer from the guest's kwtty within {timeout.TotalMilliseconds} ms (an image without kwtty, or still booting?)"), e);
                if (code == "EREMOTE" && msg.Contains($"exec {MountTable.Kwbox}: No such file", StringComparison.Ordinal))
                    throw new HostCommandException("ENOENT", $"host commands: the guest has no {MountTable.Kwbox} (a base from before kwbox)", e);
                throw new HostCommandException("EREMOTE", "host commands: " + msg, e);
            }
            if (r.ExitCode != 0)
            {
                // kwcmd's last line is "kwcmd: what: text (errno N)".
                string text = (r.Stderr.Length > 0 ? r.Stderr : r.Stdout).Trim();
                int nl = text.LastIndexOf('\n');
                if (nl >= 0) text = text[(nl + 1)..];
                if (text.StartsWith("kwcmd: ", StringComparison.Ordinal)) text = text[7..];
                int at = text.LastIndexOf(" (errno ", StringComparison.Ordinal);
                if (at >= 0 && text.EndsWith(')')) text = text[..at];
                throw new HostCommandException("EREMOTE", "host commands: " + (text.Length > 0 ? text
                    : $"kwbox cmd sync exited with {r.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? $"signal {r.Signal}"}"));
            }
        }
        finally
        {
            _syncing.Release();
        }
    }

    /// <summary>The kernel exited.</summary>
    public void Shutdown()
    {
        VsockListener? l;
        lock (_gate)
        {
            if (_down) return;
            _down = true;
            l = _listener;
            _commands.Clear();
        }
        l?.Close();
    }
}

/// <summary>One guest process running a command (commands.ts serve()): read START, call the handler, relay, send EXIT.</summary>
internal sealed class CommandProcess(HostCommandTable table, VsockConnection conn)
{
    readonly Kwtty.FrameParser _parser = new();
    readonly byte[] _buf = new byte[64 * 1024];
    readonly CancellationTokenSource _gone = new();
    string _name = "";

    /// <summary>The next frame, or false once the connection ended.</summary>
    async ValueTask<(bool Ok, byte Type, byte Flags, byte[] Payload)> NextAsync()
    {
        for (;;)
        {
            if (_parser.Next(out byte type, out byte flags, out ReadOnlyMemory<byte> payload)) return (true, type, flags, payload.ToArray());
            int n;
            try
            {
                n = await conn.ReadAsync(_buf).ConfigureAwait(false);
            }
            catch (VsockException)
            {
                return default;
            }
            if (n == 0) return default;
            _parser.Push(_buf.AsSpan(0, n));
        }
    }

    Task Send(byte type, ReadOnlySpan<byte> payload) => conn.Write(Kwtty.Frame(type, payload));

    /// <summary>The most bytes of arguments and environment a command takes (Linux's ARG_MAX is 2 MiB at most).</summary>
    const long MaxArgBytes = 2 << 20;

    /// <summary>The most arguments and environment strings together.</summary>
    const int MaxArgs = 65536;

    public async Task ServeAsync()
    {
        var argv = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        byte[]? start = null;
        long taken = 0;
        for (;;)
        {
            (bool ok, byte type, byte flags, byte[] p) = await NextAsync().ConfigureAwait(false);
            if (!ok) break;
            // Arguments and environment are bounded as an exec's are (any guest user can connect).
            taken += p.Length + 16;
            if (taken > MaxArgBytes || argv.Count + env.Count >= MaxArgs)
            {
                conn.Reset();
                return;
            }
            if (type == HostCommandTable.Arg) argv.Add(Encoding.UTF8.GetString(p));
            else if (type == HostCommandTable.Env)
            {
                string kv = Encoding.UTF8.GetString(p);
                int eq = kv.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0) env[kv[..eq]] = kv[(eq + 1)..];
            }
            else if (type == HostCommandTable.Start)
            {
                start = p;
                break;
            }
            else if ((flags & Kwtty.FlagCritical) != 0) break;
        }
        if (start is not { Length: >= 20 } || argv.Count == 0)
        {
            conn.Reset();
            return;
        }
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(start);
        if (version < 1)
        {
            await Refuse("kwcmd speaks no protocol version of this host").ConfigureAwait(false);
            return;
        }
        _name = argv[0];
        if (!table.TryGet(_name, out HostCommand handler))
        {
            await Refuse("the host does not provide this command").ConfigureAwait(false);
            return;
        }
        // The process is the one the guest kernel says opened this connection (kwvsock's stamp, a
        // pid in init's namespace), not the one the command names: any user could otherwise name a
        // root daemon's pid (one that also runs kwbox) and have the command run as it, and a process
        // in a pid namespace knows only its own number there.
        uint pid = conn.PeerPid;
        if (pid == 0)
        {
            await Refuse("this kernel does not say which process opened the connection (it lacks kwvsock's stamp)").ConfigureAwait(false);
            return;
        }
        table.Claim(pid, this);
        try
        {
            await RunAsync(handler, start, pid, argv, env).ConfigureAwait(false);
        }
        finally
        {
            table.Unclaim(pid, this);
        }
    }

    HostCommandContext? _ctx;

    /// <summary>Ends this command's guest file server, if it has one.</summary>
    internal void RevokeFileSystem(string why)
    {
        if (_ctx?.FileSystemIfOpened is GuestFileSystem g) g.Revoke(why);
    }

    async Task RunAsync(HostCommand handler, byte[] start, uint pid, List<string> argv, Dictionary<string, string> env)
    {
        ushort ttys = BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(2));
        _ = conn.Closed.ContinueWith(_ => _gone.Cancel(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        string cwd = Encoding.UTF8.GetString(start.AsSpan(20));
        var ctx = new HostCommandContext(table.Kernel, _name, argv.GetRange(1, argv.Count - 1), env, cwd.Length > 0 ? cwd : "/",
            pid, ttys, // not START's uid and gid (at 12 and 16), a claim: HostCommandContext.GetUserAsync
            BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(start.AsSpan(6)),
            new StdinStream(this), new OutputStream(this, HostCommandTable.Data), new OutputStream(this, HostCommandTable.Stderr), _gone.Token);
        if (table.Kernel.RootFileSystem is not null)
        {
            (ctx.HostRootView, GuestUser user) = await table.Kernel.GuestFileServers.IsInitialRootAsync(pid, _name, _gone.Token).ConfigureAwait(false);
            ctx.SetUser(user);
        }
        _ctx = ctx;
        // A guest file server ends with the guest process, even while the handler runs on.
        using CancellationTokenRegistration onGone = _gone.Token.Register(static c =>
        {
            if (((HostCommandContext)c!).FileSystemIfOpened is GuestFileSystem g) _ = g.DisposeAsync().AsTask();
        }, ctx);

        byte[] exit;
        try
        {
            HostCommandResult r = await handler(ctx).ConfigureAwait(false);
            exit = r.Signal is { } sig ? [1, 0, .. Encoding.ASCII.GetBytes(sig)] : [0, (byte)r.ExitCode];
        }
        catch (Exception e)
        {
            exit = [0, 1];
            if (!_gone.IsCancellationRequested)
            {
                WriteDirect(HostCommandTable.Stderr, Encoding.UTF8.GetBytes($"{_name}: {e.Message}\n"));
                table.Kernel.Log($"[host] command {_name} failed: {e}");
            }
        }
        // The guest file server's work is done in the guest: nothing to drop, and it ends here.
        if (ctx.FileSystemIfOpened is GuestFileSystem gfs) await gfs.DisposeAsync().ConfigureAwait(false);
        // With a host root, a change the command made through its file system shows in the guest at once, not
        // within kw9p's 1 s: the guest's caches are dropped before its process can go on.
        if (ctx.FileSystemIfOpened is GuestMountView { Mutated: true, IsEmpty: false } && !_gone.IsCancellationRequested)
        {
            try
            {
                await table.Kernel.DropGuestCachesAsync(_gone.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                table.Kernel.Log($"[host] command {_name}: dropping the guest's caches: {e.Message}");
            }
            catch (OperationCanceledException)
            {
            }
        }
        // Frames go out in the order they were written: EXIT is behind everything the handler wrote.
        _ = Send(HostCommandTable.Exit, exit).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        conn.Close();
    }

    async Task Refuse(string msg)
    {
        try
        {
            await Send(HostCommandTable.Error, Encoding.UTF8.GetBytes(msg)).ConfigureAwait(false);
        }
        catch (VsockException)
        {
        }
        conn.Close();
    }

    void WriteDirect(byte type, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i += HostCommandTable.MaxWrite)
            _ = Send(type, bytes.Slice(i, Math.Min(HostCommandTable.MaxWrite, bytes.Length - i))).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
    }

    IOException Gone() => new($"{_name}: the guest process is gone");

    async ValueTask WriteAsync(byte type, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (_gone.IsCancellationRequested) throw Gone();
        Task last = Task.CompletedTask;
        try
        {
            for (int i = 0; i < bytes.Length; i += HostCommandTable.MaxWrite)
                last = Send(type, bytes.Span.Slice(i, Math.Min(HostCommandTable.MaxWrite, bytes.Length - i)));
            await last.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (VsockException)
        {
            throw Gone();
        }
    }

    // Stdin: the rest of the last DATA frame, and whether EOF came.
    byte[] _in = [];
    int _inAt;
    bool _ended;

    async ValueTask<int> ReadStdinAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (buffer.Length == 0) return 0;
        while (_inAt == _in.Length)
        {
            if (_ended || _gone.IsCancellationRequested) return 0;
            try
            {
                await Send(HostCommandTable.Stdin, []).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (VsockException)
            {
                _ended = true;
                return 0;
            }
            for (;;)
            {
                (bool ok, byte type, _, byte[] p) = await NextAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
                if (!ok || type == HostCommandTable.Eof)
                {
                    _ended = true;
                    return 0;
                }
                if (type == HostCommandTable.Data && p.Length > 0)
                {
                    _in = p;
                    _inAt = 0;
                    break;
                }
            }
        }
        int n = Math.Min(buffer.Length, _in.Length - _inAt);
        _in.AsSpan(_inAt, n).CopyTo(buffer.Span);
        _inAt += n;
        return n;
    }

    sealed class StdinStream(CommandProcess p) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => p.ReadStdinAsync(buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => p.ReadStdinAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            p.ReadStdinAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    sealed class OutputStream(CommandProcess p, byte type) : Stream
    {
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => p.WriteAsync(type, buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => p.WriteAsync(type, buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            p.WriteAsync(type, buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
