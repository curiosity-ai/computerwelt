using System.Security.Cryptography;
using System.Text;
using Computerwelt.Emulation.Bash;
using Computerwelt.Unkernel;

namespace Computerwelt.Containers;

/// <summary>How one process in a container runs (<c>docker exec</c>'s options).</summary>
public sealed record ContainerExecOptions
{
    /// <summary>Variables over the container's environment.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>The working directory, or the container's.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>The user (a name, uid, <c>uid:gid</c>, <c>name:group</c>), or the container's.</summary>
    public string? User { get; init; }

    /// <summary>Standard input.</summary>
    public ReadOnlyMemory<byte> Stdin { get; init; }
}

/// <summary>
/// A running container: an OCI image's files as the root of a set of namespaces (pid, mount,
/// uts, ipc) in a <see cref="LinuxSandbox"/> of its own. <see cref="ContainerBuilder"/> makes one
/// (<see cref="Create(string)"/>); <see cref="ExecAsync"/> and <see cref="RunAsync"/> run
/// processes in it, as <c>docker exec</c> does.
/// </summary>
/// <remarks>
/// <para>
/// How it is put together, in the guest (the base shell's busybox, run as root): the image's
/// files, built on the host from the cached layers, and each extra layer
/// (<see cref="ContainerBuilder.WithLayer"/>) are 9p mounts, read-only; an overlayfs stacks
/// them under a writable layer on a tmpfs; /dev is bound in, /proc and /sys mounted; a holder
/// process owns the namespaces, and every process of the container enters them with
/// <c>nsenter</c>, chrooted into the overlay, as the container's user. No program of the
/// image is needed for any of it, so an image with no shell runs too.
/// </para>
/// <para>
/// The containment is the sandbox's: the container is a set of processes in a guest that
/// reaches only what the kernel imports. The image's files are an <see cref="IFileSystem"/>,
/// which keeps no owners: every file of the image (and of each extra layer) is owned by the
/// container's user as the guest sees it (<see cref="ContainerBuilder.WithUser"/>, else the
/// image's; root for most images, as Docker shows them), and device nodes are not kept (/dev
/// is the guest's). Its writes go to guest memory and are gone when it stops, as with
/// <c>docker run --rm</c>; a volume is where files outlive it.
/// </para>
/// </remarks>
public sealed class Container : IAsyncDisposable
{
    internal const string LayersPath = "/cw/l";
    internal const string VolumesPath = "/cw/v";
    internal const string BasePath = "/cw/c";
    internal const string RootPath = BasePath + "/root";

    IReadOnlyList<IFileSystem> _lowers;
    readonly IReadOnlyList<ContainerVolume> _volumes;
    readonly Dictionary<string, string> _env;
    readonly HashSet<string> _secrets;
    readonly string? _user;
    readonly int _writableMiB;
    readonly ImageStore? _ownedStore;
    string _holder = "";
    bool _disposed;

    internal Container(ContainerImage image, LinuxSandbox sandbox, IReadOnlyList<IFileSystem> lowers, IReadOnlyList<ContainerVolume> volumes,
        Dictionary<string, string> env, IEnumerable<string> secrets, string workdir, string? user, string? hostname, int writableMiB, ImageStore? ownedStore, ContainerSnapshot? restored = null)
    {
        Image = image;
        Sandbox = sandbox;
        _lowers = lowers;
        _volumes = volumes;
        _env = env;
        _secrets = new HashSet<string>(secrets, StringComparer.Ordinal);
        WorkingDirectory = CheckPath(workdir, nameof(workdir));
        _user = user;
        Id = restored?.Id ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Hostname = restored?.Hostname ?? hostname ?? Id[..12];
        _writableMiB = writableMiB;
        _ownedStore = ownedStore;
        if (restored is not null) _holder = restored.Holder;
    }

    /// <summary>A builder for a container of <paramref name="image"/> (a reference such as <c>alpine:3.22</c>).</summary>
    public static ContainerBuilder Create(string image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        _ = ImageReference.Parse(image);
        return new ContainerBuilder(image);
    }

    /// <summary>A builder for a container of an image already pulled.</summary>
    public static ContainerBuilder Create(ContainerImage image) => new(image ?? throw new ArgumentNullException(nameof(image)));

    /// <summary>The image.</summary>
    public ContainerImage Image { get; }

    /// <summary>The Linux sandbox the container runs in.</summary>
    public LinuxSandbox Sandbox { get; }

    /// <summary>The container's id (64 hex digits).</summary>
    public string Id { get; }

    /// <summary>Its host name.</summary>
    public string Hostname { get; }

    /// <summary>The working directory processes start in.</summary>
    public string WorkingDirectory { get; }

    /// <summary>The volumes mounted in it.</summary>
    public IReadOnlyList<ContainerVolume> Volumes => _volumes;

    /// <summary>The environment every process gets: the image's, then the builder's.</summary>
    public IReadOnlyDictionary<string, string> Environment
    {
        get
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string kv in Image.Config.Env)
            {
                int eq = kv.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0) env[kv[..eq]] = kv[(eq + 1)..];
            }
            foreach ((string k, string v) in _env) env[k] = v;
            env.TryAdd("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin");
            env["HOSTNAME"] = Hostname;
            return env;
        }
    }

    internal async Task InitializeAsync(CancellationToken ct)
    {
        string lower = string.Join(':', Enumerable.Range(0, _lowers.Count).Reverse().Select(i => $"{LayersPath}/{i}"));
        var script = new StringBuilder();
        script.Append("set -e\n");
        script.Append($"B={BasePath}; R={RootPath}\n");
        script.Append("mkdir -p $B/rw $R\n");
        script.Append($"mount -t tmpfs -o size={_writableMiB}m,mode=755 tmpfs $B/rw\n");
        script.Append("mkdir -p $B/rw/upper $B/rw/work\n");
        script.Append($"mount -t overlay overlay -o lowerdir={lower},upperdir=$B/rw/upper,workdir=$B/rw/work $R\n");
        // This script runs outside the container's root: a link the image put at one of these
        // (/etc -> /etc, /dev -> /) would point it at the machine's own, so a link is replaced too.
        script.Append("for d in dev proc sys tmp etc; do if [ -L $R/$d ] || [ ! -d $R/$d ]; then rm -f $R/$d; mkdir -p $R/$d; fi; done\n");
        script.Append("chmod 1777 $R/tmp\n");
        script.Append("mount -o rbind /dev $R/dev\n");
        script.Append("mount -t sysfs -o ro,nosuid,nodev,noexec sysfs $R/sys || true\n");
        script.Append("[ ! -f /etc/resolv.conf ] || { rm -f $R/etc/resolv.conf; cp /etc/resolv.conf $R/etc/resolv.conf; }\n");
        script.Append("rm -f $R/etc/hostname $R/etc/hosts\n");
        script.Append("printf '%s\\n' \"$1\" > $R/etc/hostname\n");
        script.Append("printf '127.0.0.1\\tlocalhost\\n::1\\tlocalhost ip6-localhost ip6-loopback\\n127.0.1.1\\t%s\\n' \"$1\" > $R/etc/hosts\n");
        // The working directory is made only along a path with no link in the image (one would
        // resolve outside the container's root here); the container's own processes see the rest.
        if (await WorkingDirectoryIsPlainAsync(ct).ConfigureAwait(false)) script.Append("[ -d \"$R$2\" ] || mkdir -p \"$R$2\"\n");
        for (int i = 0; i < _volumes.Count; i++)
        {
            string p = Quote(_volumes[i].ContainerPath);
            // A link in the image was refused before this; one in a volume mounted by now would take
            // the mount outside the container's root, where this script runs.
            script.Append($"mkdir -p \"$R\"{p}; [ \"$(readlink -f \"$R\"{p})\" = \"$R\"{p} ] || {{ echo \"\"{p}': a symbolic link is on the way to this volume' >&2; exit 1; }}; mount -o bind {VolumesPath}/{i} \"$R\"{p}\n");
        }
        script.Append("setsid unshare --pid --uts --ipc --mount --fork /bin/sh -c 'mount -t proc proc \"$0/proc\"; hostname \"$1\"; exec sleep 2147483647' $R \"$1\" </dev/null >/dev/null 2>&1 &\n");
        script.Append("p=$!; c=\n");
        script.Append("for i in $(seq 200); do c=$(pgrep -P $p || true); [ -z \"$c\" ] || break; sleep 0.05; done\n");
        script.Append("[ -n \"$c\" ] || { echo 'the container did not start' >&2; exit 1; }\n");
        script.Append("echo $c\n");
        ExecResult r = await Sandbox.RunAsync("/bin/sh", ["-c", script.ToString(), "sh", Hostname, WorkingDirectory], cancellationToken: ct).ConfigureAwait(false);
        string holder = r.Stdout.ToString().Trim();
        if (r.ExitCode != 0 || holder.Length == 0 || !holder.All(char.IsAsciiDigit))
            throw new InvalidOperationException($"the container could not be set up (exit {r.ExitCode}): {r.Stderr.ToString().Trim()}");
        _holder = holder;
    }

    /// <summary>
    /// Saves the container (<see cref="LinuxSandbox.SnapshotAsync"/>), which runs on: its machine,
    /// with the writable layer and the processes running in it, and the state the host keeps for
    /// it. Resume it with <see cref="ContainerBuilder.FromSnapshot"/>, any number of times. Keep it
    /// as the secret it is: see <see cref="ContainerSnapshot"/>.
    /// </summary>
    public async Task<ContainerSnapshot> SnapshotAsync(SnapshotOptions? options = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        KernelSnapshot k = await Sandbox.SnapshotAsync(options, cancellationToken).ConfigureAwait(false);
        return new ContainerSnapshot(k, Image.ConfigDigest, _lowers.Count, [.. _volumes.Select(v => v.ContainerPath)], _holder, Id, Hostname,
            WorkingDirectory, _user, _env.Where(kv => !_secrets.Contains(kv.Key)).ToDictionary(StringComparer.Ordinal), [.. _secrets.Order(StringComparer.Ordinal)]);
    }

    /// <summary>
    /// A system monitor of this container: its file systems as it sees them (<c>/</c>, its
    /// volumes), its processes numbered as its pid namespace numbers them, read inside its
    /// mount namespace; CPU, memory and the host counters are the machine's, which is this
    /// container's alone. Keep one per container and sample it every few seconds.
    /// </summary>
    public SystemMonitor CreateSystemMonitor()
    {
        if (_holder.Length == 0) throw new InvalidOperationException("the container is not running");
        return new SystemMonitor(Sandbox, new SystemMonitorOptions
        {
            Root = RootPath,
            NamespaceHolderPid = int.Parse(_holder, System.Globalization.CultureInfo.InvariantCulture),
        });
    }

    /// <summary>Runs <paramref name="script"/> with the image's <c>/bin/sh -c</c>.</summary>
    public ValueTask<ExecResult> ExecAsync(string script, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        return RunAsync(["/bin/sh", "-c", script], options, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="command"/> (its first word looked up in the container's PATH) in the
    /// container, as <c>docker exec</c>: exit code 127 when it is not found, 126 when it cannot run.
    /// </summary>
    public async ValueTask<ExecResult> RunAsync(IReadOnlyList<string> command, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0) throw new ArgumentException("no command", nameof(command));
        List<string> argv = await ArgvAsync(command, options, terminal: null, cancellationToken).ConfigureAwait(false);
        return await Sandbox.RunAsync(argv[0], argv[1..], options?.Stdin ?? default, "/", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the image's own command (entrypoint and cmd), or the entrypoint with <paramref name="args"/> in place of cmd.</summary>
    public ValueTask<ExecResult> RunDefaultAsync(IReadOnlyList<string>? args = null, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        List<string> command = [.. Image.Config.Entrypoint, .. (args is { Count: > 0 } ? args : Image.Config.Cmd)];
        if (command.Count == 0) throw new InvalidOperationException($"{Image}: the image names no command (no Entrypoint or Cmd), and none was given");
        return RunAsync(command, options, cancellationToken);
    }

    /// <summary>Starts <paramref name="command"/> on pipes, streaming (<see cref="LinuxSandbox.SpawnAsync"/> in the container).</summary>
    public async Task<GuestSubprocess> SpawnAsync(IReadOnlyList<string> command, ContainerExecOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Count == 0) throw new ArgumentException("no command", nameof(command));
        List<string> argv = await ArgvAsync(command, options, terminal: null, cancellationToken).ConfigureAwait(false);
        return await Sandbox.SpawnAsync(argv[0], argv[1..], new GuestSpawnOptions { WorkingDirectory = "/" }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a terminal on <paramref name="command"/> (default <c>/bin/sh</c>) in the container (<c>docker exec -it</c>).</summary>
    public async Task<GuestPty> OpenTerminalAsync(IReadOnlyList<string>? command = null, ContainerExecOptions? options = null, GuestPtyOptions? terminal = null,
        CancellationToken cancellationToken = default)
    {
        terminal ??= new GuestPtyOptions();
        List<string> argv = await ArgvAsync(command is { Count: > 0 } ? command : ["/bin/sh"], options, terminal.Term ?? "xterm-256color", cancellationToken).ConfigureAwait(false);
        return await Sandbox.OpenTerminalAsync(argv[0], argv[1..], terminal with { WorkingDirectory = "/" }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies a tree of <paramref name="fileSystem"/> into the container at <paramref name="containerPath"/> (<c>docker cp</c>).</summary>
    public ValueTask CopyToAsync(IFileSystem fileSystem, VPath from, string containerPath, CancellationToken cancellationToken = default) =>
        Sandbox.ImportInAsync(fileSystem, from, CheckPath(containerPath, nameof(containerPath)), EnterArgv(), cancellationToken);

    /// <summary>Copies a tree of the container at <paramref name="containerPath"/> to <paramref name="fileSystem"/> (<c>docker cp</c>).</summary>
    public ValueTask CopyFromAsync(string containerPath, IFileSystem fileSystem, VPath to, CancellationToken cancellationToken = default) =>
        Sandbox.ExportInAsync(CheckPath(containerPath, nameof(containerPath)), fileSystem, to, EnterArgv(), cancellationToken);

    /// <summary>Writes one file in the container.</summary>
    public ValueTask WriteFileAsync(string containerPath, ReadOnlyMemory<byte> content, int mode = 0b110_100_100, CancellationToken cancellationToken = default) =>
        Sandbox.WriteFileInAsync(CheckPath(containerPath, nameof(containerPath)), content, mode, EnterArgv(), cancellationToken);

    /// <summary>Reads one file of the container.</summary>
    public ValueTask<byte[]> ReadFileAsync(string containerPath, CancellationToken cancellationToken = default) =>
        Sandbox.ReadFileInAsync(CheckPath(containerPath, nameof(containerPath)), EnterArgv(), cancellationToken);

    /// <summary>
    /// Sends <paramref name="signal"/> ("TERM", "SIGINT", "9") to every process in the container,
    /// as <c>docker stop</c> and <c>docker kill</c> do. A process started with <see cref="SpawnAsync"/>
    /// runs under the <c>nsenter</c> that put it in the container's pid namespace, so signalling the
    /// spawned process would reach that wrapper and not the program: this signals from inside.
    /// The guest's own <c>kill</c> does it, so an image need not have one.
    /// </summary>
    public async ValueTask<bool> SignalAllAsync(string signal = "TERM", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(signal);
        ObjectDisposedException.ThrowIf(_disposed, this);
        string name = signal.StartsWith("SIG", StringComparison.OrdinalIgnoreCase) ? signal[3..] : signal;
        if (!name.All(char.IsAsciiLetterOrDigit)) throw new ArgumentException($"not a signal: {signal}", nameof(signal));
        // kill(-1) in the namespace: every process there but its init (the holder) and the kill itself.
        ExecResult r = await Sandbox.RunAsync("/bin/nsenter", ["-t", _holder, "-p", "/bin/kill", "-" + name.ToUpperInvariant(), "-1"], default, "/", cancellationToken).ConfigureAwait(false);
        return r.ExitCode == 0;
    }

    /// <summary>
    /// What a program is run by to run in the container: its namespaces, then its root, and nothing after "--" an option.
    /// </summary>
    /// <remarks>
    /// Two steps: one nsenter opens the root directory before it enters the mount namespace, so the
    /// container would see the guest's tree under it (an empty /proc) rather than the holder's.
    /// </remarks>
    List<string> EnterArgv(string workdir = "/", int uid = 0, int gid = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        List<string> argv = ["/bin/nsenter", "-t", _holder, "-p", "-m", "-u", "-i", "/bin/nsenter", "-r" + RootPath, "-w" + RootPath + (workdir == "/" ? "" : workdir)];
        if (uid != 0 || gid != 0) argv.AddRange(["-S", uid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-G", gid.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        argv.Add("--");
        return argv;
    }

    async Task<List<string>> ArgvAsync(IReadOnlyList<string> command, ContainerExecOptions? options, string? terminal, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Dictionary<string, string> env = new(Environment, StringComparer.Ordinal);
        (int uid, int gid, string? home) = await ResolveUserAsync(options?.User ?? _user, ct).ConfigureAwait(false);
        if (!env.ContainsKey("HOME")) env["HOME"] = home ?? (uid == 0 ? "/root" : "/");
        if (terminal is not null) env.TryAdd("TERM", terminal);
        if (options?.Environment is { } extra)
            foreach ((string k, string v) in extra) env[k] = v;
        string wd = options?.WorkingDirectory is { } w ? CheckPath(w, "WorkingDirectory") : WorkingDirectory;
        var argv = new List<string> { "/bin/env", "-i" };
        foreach ((string k, string v) in env)
        {
            // A name starting with '-' would be an option to env, not a variable.
            if (k.Length == 0 || k[0] == '-' || k.Contains('=', StringComparison.Ordinal) || k.Contains('\0', StringComparison.Ordinal) || v.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException($"environment variable '{k}' cannot be passed to a process");
            argv.Add($"{k}={v}");
        }
        argv.AddRange(EnterArgv(wd, uid, gid));
        argv.AddRange(command);
        return argv;
    }

    /// <summary>The uid, gid and home of <paramref name="user"/>, read from the image's /etc/passwd and /etc/group as needed.</summary>
    internal Task<(int Uid, int Gid, string? Home)> ResolveUserAsync(string? user, CancellationToken ct) =>
        ResolveUserAsync(_lowers, Image, user, ct);

    /// <summary>The uid, gid and home of <paramref name="user"/> in an image's layers (the topmost /etc/passwd and /etc/group).</summary>
    internal static async Task<(int Uid, int Gid, string? Home)> ResolveUserAsync(IReadOnlyList<IFileSystem> lowers, ContainerImage image, string? user, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(user)) user = "0";
        string name = user, group = "";
        int colon = user.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0) (name, group) = (user[..colon], user[(colon + 1)..]);
        string[] passwd = (await ReadLayeredTextAsync(lowers, "/etc/passwd", ct).ConfigureAwait(false))?.Split('\n') ?? [];
        int uid, gid = -1;
        string? home = null;
        if (int.TryParse(name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid))
        {
            foreach (string line in passwd)
            {
                string[] f = line.Split(':');
                if (f.Length >= 6 && f[2] == name)
                {
                    if (!int.TryParse(f[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out gid)) gid = -1;
                    home = f[5];
                    break;
                }
            }
        }
        else
        {
            uid = -1;
            foreach (string line in passwd)
            {
                string[] f = line.Split(':');
                if (f.Length >= 6 && f[0] == name
                    && int.TryParse(f[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid)
                    && int.TryParse(f[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out gid))
                {
                    home = f[5];
                    break;
                }
                uid = -1;
            }
            if (uid < 0) throw new InvalidOperationException($"{image}: no user '{name}' in the image's /etc/passwd");
        }
        if (group.Length > 0)
        {
            if (!int.TryParse(group, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out gid))
            {
                gid = -1;
                foreach (string line in (await ReadLayeredTextAsync(lowers, "/etc/group", ct).ConfigureAwait(false))?.Split('\n') ?? [])
                {
                    string[] f = line.Split(':');
                    if (f.Length >= 3 && f[0] == group && int.TryParse(f[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out gid)) break;
                    gid = -1;
                }
                if (gid < 0) throw new InvalidOperationException($"{image}: no group '{group}' in the image's /etc/group");
            }
        }
        if (gid < 0) gid = uid;
        return (uid, gid, home);
    }

    /// <summary>A file of the image and its layers (the topmost that has it), as the container started; null when none has it.</summary>
    internal Task<string?> ReadLayeredTextAsync(string path, CancellationToken ct) => ReadLayeredTextAsync(_lowers, path, ct);

    /// <summary>The largest /etc/passwd or /etc/group read from an image.</summary>
    const int MaxDatabaseBytes = 1 << 20;

    static async Task<string?> ReadLayeredTextAsync(IReadOnlyList<IFileSystem> lowers, string path, CancellationToken ct)
    {
        for (int i = lowers.Count - 1; i >= 0; i--)
        {
            try
            {
                long size = (await lowers[i].StatAsync(path, ct).ConfigureAwait(false)).Size;
                if (size > MaxDatabaseBytes) throw new InvalidOperationException($"the image's {path} is {size} bytes (at most {MaxDatabaseBytes})");
                return Encoding.UTF8.GetString(await lowers[i].ReadFileAsync(path, ct).ConfigureAwait(false));
            }
            catch (FileSystemException)
            {
            }
        }
        return null;
    }

    async Task<bool> WorkingDirectoryIsPlainAsync(CancellationToken ct)
    {
        try
        {
            await CheckNoSymlinkAsync(_lowers, WorkingDirectory, ct).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    internal static async Task CheckNoSymlinkAsync(IReadOnlyList<IFileSystem> lowers, string path, CancellationToken ct)
    {
        VPath p = VPath.Parse(path);
        var prefix = VPath.Root;
        foreach (string segment in p.Segments)
        {
            prefix = prefix.Join(segment);
            foreach (IFileSystem fs in lowers)
            {
                try
                {
                    if ((await fs.StatLinkAsync(prefix, ct).ConfigureAwait(false)).IsSymlink)
                        throw new ArgumentException($"{path}: {prefix} is a symbolic link in the image; mount the volume at the path it points to");
                }
                catch (FileSystemException)
                {
                }
            }
        }
    }

    internal static string CheckPath(string path, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, name);
        if (path[0] != '/') throw new ArgumentException($"'{path}' is not an absolute path", name);
        if (path.Split('/').Any(s => s == "..")) throw new ArgumentException($"'{path}' has a '..' component", name);
        if (path.Any(c => c < ' ' || c is '"' or '`' or '$' or '\\')) throw new ArgumentException($"'{path}' has a character a container path cannot have here", name);
        return VPath.Parse(path).Value;
    }

    static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>Stops the container and its sandbox.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Sandbox.DisposeAsync().ConfigureAwait(false);
        // The image's files are the store's to keep or free; a disposed container a caller
        // still holds must not pin them.
        _lowers = [];
        _ownedStore?.Dispose();
    }
}
